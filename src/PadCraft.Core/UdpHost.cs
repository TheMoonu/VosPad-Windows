using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;

namespace PadCraft.Core;

internal sealed class UdpHost : IBluetoothPeer
{
    private sealed record Cached(byte[] Data, IPEndPoint Remote, long At);
    private sealed record PairReply(Guid DeviceId, string? Key, string Name, string Request,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Secret);
    private sealed class Peer(Player player, IPEndPoint remote, byte[] input, byte[] output)
    {
        internal readonly Player Player = player;
        internal readonly IPEndPoint Remote = remote;
        internal readonly byte[] Input = input;
        internal readonly byte[] Output = output;
        internal uint Incoming;
        internal long Outgoing;
        internal long AckAt;
    }
    private readonly Store store;
    private readonly Sessions sessions;
    private readonly Func<string?> token;
    private readonly Func<string, string, Task<(TrustedDevice Device, string Secret)>> pair;
    private readonly Func<byte[], TrustedDevice, UdpSocket, IPAddress, Task<Player?>> attach;
    private readonly UdpClient? socket;
    private readonly BluetoothWrite? bluetooth;
    private static readonly IPEndPoint LocalPeer = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentDictionary<Guid, Peer> peers = new();
    private readonly Dictionary<string, Cached> cache = [];
    private readonly RateLimit handshakes = new(30, TimeSpan.FromMinutes(1));
    private readonly RateLimit traffic = new(240, TimeSpan.FromSeconds(1));
    private readonly RateLimit total = new(1200, TimeSpan.FromSeconds(1));
    private readonly Channel<(UdpReceiveResult Packet, long At)> inbox = Channel.CreateBounded<(UdpReceiveResult, long)>(
        new BoundedChannelOptions(32) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task receive;
    private readonly Task process;
    private int disposed;
    internal int Port { get; }
    internal bool Available => !stop.IsCancellationRequested && !receive.IsCompleted;
    public bool HasPlayer => peers.Values.Any(peer => !peer.Player.Ended.IsCancellationRequested);
    internal UdpHost(Store store, Sessions sessions, IPAddress address, int port, Func<string?> token,
        Func<string, string, Task<(TrustedDevice Device, string Secret)>> pair,
        Func<byte[], TrustedDevice, UdpSocket, IPAddress, Task<Player?>> attach)
    {
        this.store = store; this.sessions = sessions; this.token = token; this.pair = pair; this.attach = attach; Port = port;
        socket = new UdpClient(new IPEndPoint(address, port));
        socket.Client.ReceiveBufferSize = 65536;
        receive = Receive(); process = Process();
    }
    internal UdpHost(Store store, Sessions sessions, Func<string?> token,
        Func<string, string, Task<(TrustedDevice Device, string Secret)>> pair,
        Func<byte[], TrustedDevice, UdpSocket, IPAddress, Task<Player?>> attach, BluetoothWrite bluetooth)
    {
        this.store = store; this.sessions = sessions; this.token = token; this.pair = pair; this.attach = attach; this.bluetooth = bluetooth;
        receive = Task.CompletedTask;
        process = Task.Run(Process);
    }
    public void Submit(byte[] packet)
    {
        if (bluetooth is not null && !stop.IsCancellationRequested && UdpCrypto.Valid(packet) && traffic.Allow("ble"))
            inbox.Writer.TryWrite((new UdpReceiveResult(packet, LocalPeer), Stopwatch.GetTimestamp()));
    }
    private async Task Reply(byte[] data, IPEndPoint remote, CancellationToken cancellation, bool rumble = false)
    {
        if (bluetooth is not null) await bluetooth(data, rumble, cancellation);
        else await socket!.SendAsync(data, remote, cancellation);
    }
    private async Task Receive()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                UdpReceiveResult packet;
                try { packet = await socket!.ReceiveAsync(stop.Token); }
                catch (SocketException error) when (error.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused or SocketError.NetworkReset)
                {
                    // Windows can surface ICMP port-unreachable after a phone
                    // closes its UDP port. This must not terminate the listener.
                    continue;
                }
                if (!total.Allow("all")) continue;
                if (!Tls.IsLocal(packet.RemoteEndPoint.Address) || !UdpCrypto.Valid(packet.Buffer) || !traffic.Allow(packet.RemoteEndPoint.Address.ToString())) continue;
                inbox.Writer.TryWrite((packet, Stopwatch.GetTimestamp()));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { }
        finally { inbox.Writer.TryComplete(); }
    }
    private async Task Process()
    {
        try
        {
            await foreach (var item in inbox.Reader.ReadAllAsync(stop.Token))
            {
                if (Stopwatch.GetElapsedTime(item.At).TotalMilliseconds > 75) continue;
                foreach (var entry in peers.Where(p => p.Value.Player.Ended.IsCancellationRequested)) peers.TryRemove(entry.Key, out _);
                try
                {
                    var data = item.Packet.Buffer; var remote = item.Packet.RemoteEndPoint;
                    if (data[4] is 1 or 3) await Handshake(data, remote);
                    else if (peers.TryGetValue(UdpCrypto.Id(data), out var peer) && peer.Remote.Equals(remote) && !peer.Player.Ended.IsCancellationRequested)
                        await Packet(peer, data, item.At);
                }
                catch (Exception e) when (e is CryptographicException or JsonException or InvalidDataException or UnauthorizedAccessException
                    or FormatException or InvalidOperationException or KeyNotFoundException or IOException or SocketException or OperationCanceledException)
                { /* Invalid, replayed or unauthenticated datagrams never receive an oracle response. */ }
            }
        }
        catch (OperationCanceledException) { }
    }
    private async Task Handshake(byte[] data, IPEndPoint remote)
    {
        if (!handshakes.Allow(remote.Address.ToString())) return;
        foreach (var old in cache.Where(e => Stopwatch.GetElapsedTime(e.Value.At).TotalSeconds > 120).Select(e => e.Key).ToArray()) cache.Remove(old);
        var request = Convert.ToHexStringLower(data);
        if (cache.TryGetValue(request, out var cached))
        {
            if (cached.Remote.Equals(remote)) await Reply(cached.Data, remote, stop.Token);
            return;
        }
        if (cache.Count >= 128) return;
        var id = UdpCrypto.Id(data);
        var salt = id.ToByteArray(bigEndian: true);
        var pairing = data[4] == 1;
        var text = pairing ? token() : store.Data.Devices.FirstOrDefault(d => d.Id == id)?.UdpKey;
        if (text is null || text.Length != 64) return;
        var root = Convert.FromHexString(text);
        var context = pairing ? "pair" : "hello";
        var inputKey = UdpCrypto.Key(root, salt, context + "/c2s");
        var outputKey = UdpCrypto.Key(root, salt, context + "/s2c");
        try
        {
            using var doc = JsonDocument.Parse(UdpCrypto.Open(data, inputKey), new JsonDocumentOptions { MaxDepth = 4 });
            byte[] response;
            if (pairing)
            {
                var name = doc.RootElement.GetProperty("name").GetString() ?? "";
                var (device, secret) = await pair(text, name);
                response = UdpCrypto.Seal(2, id, RandomNumberGenerator.GetBytes(12), outputKey,
                    JsonSerializer.SerializeToUtf8Bytes(new PairReply(device.Id, device.UdpKey, store.Data.Config.Name,
                        Convert.ToHexStringLower(data.AsSpan(21, 12)), bluetooth is null ? null : secret), Protocol.Json));
            }
            else
            {
                var stamp = doc.RootElement.GetProperty("time").GetInt64();
                // Bounded validity prevents old handshakes being replayed after cache expiry.
                if (Math.Abs((double)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - stamp) > 90000) return;
                var device = store.Data.Devices.FirstOrDefault(d => d.Id == id) ?? throw new UnauthorizedAccessException();
                if (peers.Values.Any(p => p.Player.Device.Id == id && !p.Player.Ended.IsCancellationRequested)) return;
                var serverSalt = RandomNumberGenerator.GetBytes(32);
                var sessionSalt = data.AsSpan(21, 12).ToArray().Concat(serverSalt).ToArray();
                var incoming = UdpCrypto.Key(root, sessionSalt, "session/c2s");
                var outgoing = UdpCrypto.Key(root, sessionSalt, "session/s2c");
                Peer? peer = null;
                var output = new UdpSocket((bytes, cancellation) => Send(peer ?? throw new InvalidOperationException(), bytes, cancellation),
                    bluetooth is not null);
                var player = await attach(data, device, output, remote.Address);
                if (player is null) return;
                peer = new Peer(player, remote, incoming, outgoing);
                player.Transport = output.Transport;
                peers[player.SessionId] = peer;
                response = UdpCrypto.Seal(4, id, RandomNumberGenerator.GetBytes(12), outputKey,
                    JsonSerializer.SerializeToUtf8Bytes(new { sessionId = player.SessionId, playerId = player.Slot, salt = Convert.ToHexStringLower(serverSalt),
                        request = Convert.ToHexStringLower(data.AsSpan(21, 12)), driverReady = sessions.Backend.Ready,
                        rumbleVersion = sessions.RumbleAvailable ? 1 : 0, timeoutMs = store.Data.Preferences.TimeoutMs }, Protocol.Json));
            }
            cache[request] = new(response, remote, Stopwatch.GetTimestamp());
            await Reply(response, remote, stop.Token);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(root); CryptographicOperations.ZeroMemory(inputKey); CryptographicOperations.ZeroMemory(outputKey);
        }
    }
    private async Task Packet(Peer peer, byte[] data, long received)
    {
        var sequence = UdpCrypto.Sequence(data);
        if (sequence == 0 || sequence <= peer.Incoming || sequence >= uint.MaxValue - 1024) return;
        var plain = UdpCrypto.Open(data, peer.Input);
        peer.Incoming = sequence;
        var player = peer.Player;
        if (data[4] == 5)
        {
            if (!await sessions.ApplyPacket(player, InputPacket.Decode(plain, player.SessionId, player.Slot), received, datagram: false)) return;
            // ATT is ordered; the BLE client uses ping/pong to track liveness.
            if (bluetooth is not null) return;
            if (Stopwatch.GetElapsedTime(peer.AckAt).TotalMilliseconds < 100) return;
            peer.AckAt = Stopwatch.GetTimestamp();
            await Send(peer, JsonSerializer.SerializeToUtf8Bytes(new { type = "ack", seq = player.Sequence, sampleUs = player.SampleUs }, Protocol.Json), stop.Token);
            return;
        }
        if (data[4] != 6) return;
        using var doc = JsonDocument.Parse(plain, new JsonDocumentOptions { MaxDepth = 4 });
        var root = doc.RootElement;
        switch (root.GetProperty("type").GetString())
        {
            case "ping":
                var stamp = root.GetProperty("stamp").GetDouble();
                if (!double.IsFinite(stamp) || stamp is < 0 or > 9007199254740991) return;
                player.LastSeen = Stopwatch.GetTimestamp();
                if (root.TryGetProperty("rtt", out var rtt) && rtt.ValueKind == JsonValueKind.Number && rtt.TryGetSingle(out var value) && float.IsFinite(value) && value is >= 0 and <= 10000) player.Rtt = value;
                if (root.TryGetProperty("battery", out var battery) && battery.ValueKind == JsonValueKind.Number && battery.TryGetInt32(out var level) && level is >= 0 and <= 100) player.Battery = level;
                await Send(peer, JsonSerializer.SerializeToUtf8Bytes(new { type = "pong", stamp }, Protocol.Json), stop.Token);
                break;
            case "feedback":
                await sessions.EnableRumble(player, root.GetProperty("enabled").GetBoolean(), root.GetProperty("epoch").GetGuid(), root.GetProperty("seq").GetUInt64());
                break;
            case "bye": await sessions.Release(player); player.Socket.Abort(); break;
        }
    }
    private Task Send(Peer peer, byte[] data, CancellationToken cancellation)
    {
        bool rumble = false;
        if (bluetooth is not null)
        {
            using var doc = JsonDocument.Parse(data);
            rumble = doc.RootElement.GetProperty("type").ValueEquals("rumble");
        }
        lock (peer)
        {
            var sequence = ++peer.Outgoing;
            if (sequence >= uint.MaxValue - 1024) { peer.Player.Socket.Abort(); return Task.CompletedTask; }
            var packet = UdpCrypto.Seal(6, peer.Player.SessionId, UdpCrypto.Nonce((uint)sequence), peer.Output, data);
            return Reply(packet, peer.Remote, cancellation, rumble);
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await stop.CancelAsync(); inbox.Writer.TryComplete(); socket?.Dispose();
        await Task.WhenAll(receive, process);
        foreach (var peer in peers.Values)
        {
            await sessions.Release(peer.Player); peer.Player.Socket.Abort();
            CryptographicOperations.ZeroMemory(peer.Input); CryptographicOperations.ZeroMemory(peer.Output);
        }
        peers.Clear(); cache.Clear(); stop.Dispose();
    }
}
