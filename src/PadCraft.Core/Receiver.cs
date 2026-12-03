using System.Net;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PadCraft.Contracts;
using Makaretu.Dns;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using VosPad.Localization;

namespace PadCraft.Core;

public sealed record UdpOffer(int Version, int Port, string Cipher = "AES-256-GCM");
public sealed record BluetoothOffer(int Version, string Service);
public interface IBluetoothPeer : IAsyncDisposable
{
    bool HasPlayer { get; }
    void Submit(byte[] packet);
}
public interface IBluetoothHost : IAsyncDisposable
{
    BluetoothOffer? Offer { get; }
    string Status { get; }
    Task Start();
}
public delegate Task BluetoothWrite(byte[] packet, bool rumble, CancellationToken cancellation);
public delegate IBluetoothHost BluetoothFactory(Guid service, Func<BluetoothWrite, IBluetoothPeer> open);
public sealed record PairCode(int Version, string Host, int Port, string Token, string Fingerprint, string Name, UdpOffer? Udp = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BluetoothOffer? Bluetooth = null);
public sealed record PairRequest(string Token, string Name);
public sealed record Hello(string Type, int Version, Guid DeviceId, string Secret);

public sealed class Receiver(Store store, BluetoothFactory? bluetoothFactory = null) : IAsyncDisposable
{
    private sealed record PairReply(Guid DeviceId, string Secret, string Name, int Version,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key);
    private WebApplication? app;
    private X509Certificate2? cert;
    private ServiceDiscovery? discovery;
    private QuicHost? quic;
    private UdpHost? udp;
    private IBluetoothHost? bluetooth;
    private string? bluetoothError;
    public string BluetoothStatus => bluetooth?.Status ?? bluetoothError ?? L10n.Text("蓝牙已关闭");
    private readonly SemaphoreSlim pairGate = new(1, 1);
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly Pairing pairing = new();
    private readonly Dictionary<string, long?> recentHello = [];
    private readonly RateLimit attempts = new(12, TimeSpan.FromMinutes(1));
    private int connections;
    public Sessions? Sessions { get; private set; }
    public bool Running => app is not null;
    public bool PairActive => pairing.Active;

    public static IReadOnlyList<string> Addresses() => System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(n => n.Address)
        .Where(a => Tls.IsLocal(a) && !IPAddress.IsLoopback(a)).Select(a => a.ToString()).Distinct().ToArray();

    public async Task Start()
    {
        await lifecycle.WaitAsync();
        try { await StartCore(); }
        finally { lifecycle.Release(); }
    }
    private async Task StartCore()
    {
        if (Running) return;
        var config = store.Data.Config;
        if (!IPAddress.TryParse(config.Address, out var address) || !Tls.IsLocal(address) || config.Port is < 1024 or > 65535) throw new InvalidDataException(L10n.Text("请选择本机局域网 IPv4 和有效端口。"));
        if (!IPAddress.IsLoopback(address) && !Addresses().Contains(config.Address)) throw new InvalidDataException(L10n.Text("所选地址不属于本机活动网卡。"));
        try
        {
            cert = Tls.Load(store);
            IVirtualControllerBackend backend = config.Backend switch
            {
                "diagnostic" => new DiagnosticBackend(),
                "hidmaestro" when config.BridgePath is { Length: > 0 } bridge => new BridgeBackend(bridge),
                _ => throw new InvalidDataException(L10n.Text("驱动设置无效，请检查驱动桥路径。")),
            };
            Sessions = new(store, backend);
            await backend.Start();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders(); // no request bodies, pairing codes or credentials in logs
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Limits.MaxRequestBodySize = 4096;
                options.Limits.MaxConcurrentConnections = 32;
                options.Limits.MaxConcurrentUpgradedConnections = 24;
                options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
                options.Listen(address, config.Port, listen => { listen.Protocols = HttpProtocols.Http1; listen.UseHttps(cert); });
            });
            var service = builder.Build();
            service.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(5) });
            service.Use(async (context, next) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (context.Connection.RemoteIpAddress is not { } remote || !Tls.IsLocal(remote)) { context.Response.StatusCode = 403; return; }
                await next(context);
            });
            service.MapPost("/v1/pair", Pair);
            service.MapGet("/v1/input", Socket);
            app = service;
            await service.StartAsync();
            quic = await QuicHost.Start(Sessions, cert, address, config.Port);
            try
            {
                udp = new UdpHost(store, Sessions, address, config.Port == 65535 ? 65534 : config.Port + 1,
                    () => pairing.Current, PairUdp, AttachHello);
            }
            catch (System.Net.Sockets.SocketException error)
            {
                Sessions.Log("Encrypted UDP unavailable: " + error.SocketErrorCode, true);
            }
            Sessions.Start();
            if (config.Bluetooth) await StartBluetooth();
            if (!IPAddress.IsLoopback(address))
            {
                discovery = new ServiceDiscovery();
                var profile = new ServiceProfile("VosPad-" + Environment.MachineName, "_padcraft._tcp", (ushort)config.Port, [address]);
                profile.AddProperty("version", "1");
                profile.AddProperty("name", config.Name);
                discovery.Advertise(profile);
                discovery.Announce(profile);
            }
            Sessions.Log(L10n.Text("TLS 接收服务已启动"));
        }
        catch { await StopCore(); throw; }
    }
    public async Task<PairCode> Issue()
    {
        if (cert is null || app is null) throw new InvalidOperationException(L10n.Text("请先启动接收器。"));
        await pairGate.WaitAsync();
        try { return new(1, store.Data.Config.Address, store.Data.Config.Port, pairing.Issue(), Tls.Fingerprint(cert), store.Data.Config.Name,
            udp?.Available == true ? new UdpOffer(1, udp.Port) : null, bluetooth?.Offer); }
        finally { pairGate.Release(); }
    }
    public async Task SetBluetooth(bool enabled)
    {
        await lifecycle.WaitAsync();
        try
        {
            await store.Save(d => d with { Config = d.Config with { Bluetooth = enabled } });
            if (bluetooth is not null) { await bluetooth.DisposeAsync(); bluetooth = null; }
            bluetoothError = null;
            if (enabled && Running) await StartBluetooth();
        }
        finally { lifecycle.Release(); }
    }
    private async Task StartBluetooth()
    {
        if (bluetoothFactory is null || Sessions is not { } sessions || cert is null) { bluetoothError = L10n.Text("蓝牙不可用"); return; }
        var id = Guid.ParseExact(Tls.Fingerprint(cert)[..32], "N");
        IBluetoothHost? host = null;
        try
        {
            host = bluetoothFactory(id, send => new UdpHost(store, sessions, () => pairing.Current, PairUdp, AttachHello, send));
            await host.Start(); bluetooth = host; bluetoothError = null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (host is not null) await host.DisposeAsync();
            var unavailable = L10n.Text("蓝牙不可用");
            bluetoothError = ex.Message == unavailable ? unavailable : unavailable + " · " + ex.Message;
            sessions.Log(bluetoothError, true);
        }
    }
    // A valid hello from one radio link may not acquire a new player on another.
    // Duplicate requests on the original link receive its cached response.
    private async Task<Player?> AttachHello(byte[] packet, TrustedDevice device, UdpSocket socket, IPAddress address)
    {
        var sessions = Sessions ?? throw new InvalidOperationException("Receiver unavailable");
        var key = Convert.ToHexString(packet.AsSpan(5, 28)); // device ID and handshake nonce
        lock (recentHello)
        {
            foreach (var item in recentHello.Where(p => p.Value is long at && Stopwatch.GetElapsedTime(at).TotalSeconds > 185).ToArray())
                recentHello.Remove(item.Key);
            if (recentHello.Count >= 512 || !recentHello.TryAdd(key, null)) return null;
        }
        try
        {
            var player = await sessions.Attach(device, socket, address);
            lock (recentHello) recentHello[key] = Stopwatch.GetTimestamp();
            return player;
        }
        catch
        {
            lock (recentHello) recentHello.Remove(key);
            throw;
        }
    }
    private async Task<(TrustedDevice Device, string Secret)> PairUdp(string token, string name)
    {
        await pairGate.WaitAsync();
        try
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > 64 || name.Any(char.IsControl) || store.Data.Devices.Count >= 64 || !pairing.Consume(token))
                throw new UnauthorizedAccessException("Pairing expired or unavailable");
            var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var device = new TrustedDevice(Guid.NewGuid(), name.Trim(), Store.Hash(secret), null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
            await store.Save(d => d with { Devices = [.. d.Devices, device] });
            Sessions?.Log(L10n.Text("已授权 {0}", device.Name));
            return (device, secret);
        }
        finally { pairGate.Release(); }
    }
    private async Task Pair(HttpContext context)
    {
        var source = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (!attempts.Allow("pair:" + source)) { context.Response.StatusCode = 429; return; }
        PairRequest? body;
        try { body = await JsonSerializer.DeserializeAsync<PairRequest>(context.Request.Body, Protocol.Json, context.RequestAborted); }
        catch (JsonException) { context.Response.StatusCode = 422; return; }
        if (body is null || string.IsNullOrWhiteSpace(body.Name) || body.Name.Length > 64 || body.Token is null || body.Token.Length is < 40 or > 128) { context.Response.StatusCode = 422; return; }
        await pairGate.WaitAsync(context.RequestAborted);
        try
        {
            if (!pairing.Consume(body.Token)) { context.Response.StatusCode = 401; return; }
            if (store.Data.Devices.Count >= 64) { context.Response.StatusCode = 409; return; }
            var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var key = bluetooth?.Offer is null ? null : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var device = new TrustedDevice(Guid.NewGuid(), body.Name.Trim(), Store.Hash(secret), null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, key);
            await store.Save(d => d with { Devices = [.. d.Devices, device] });
            await context.Response.WriteAsJsonAsync(new PairReply(device.Id, secret, store.Data.Config.Name, 1, key), Protocol.Json, context.RequestAborted);
            Sessions?.Log(L10n.Text("已授权 {0}", device.Name));
        }
        finally { pairGate.Release(); }
    }
    private static async Task<(byte[] Data, WebSocketMessageType Kind)> Read(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[4096];
        var count = 0;
        WebSocketReceiveResult result;
        do
        {
            if (count == buffer.Length) throw new InvalidDataException("Message too large");
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, count, buffer.Length - count), token);
            if (result.MessageType == WebSocketMessageType.Close) throw new WebSocketException("Peer closed");
            count += result.Count;
        } while (!result.EndOfMessage);
        return (buffer[..count], result.MessageType);
    }
    private async Task Socket(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest || context.Request.Headers.ContainsKey("Origin") ||
            !attempts.Allow("ws:" + context.Connection.RemoteIpAddress)) { context.Response.StatusCode = 403; return; }
        if (Interlocked.Increment(ref connections) > 24) { Interlocked.Decrement(ref connections); context.Response.StatusCode = 429; return; }
        Player? player = null;
        WebSocket? socket = null;
        using var life = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var sessions = Sessions;
        try
        {
            if (sessions is null) throw new InvalidOperationException("Receiver unavailable");
            socket = await context.WebSockets.AcceptWebSocketAsync();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var first = await Read(socket, deadline.Token);
            if (first.Kind != WebSocketMessageType.Text) throw new InvalidDataException("Expected hello");
            var hello = JsonSerializer.Deserialize<Hello>(first.Data, Protocol.Json);
            if (hello is null || hello.Type != "hello" || hello.Version != 1 || hello.Secret is null || hello.Secret.Length is < 40 or > 128) throw new InvalidDataException("Invalid hello");
            var device = store.Data.Devices.FirstOrDefault(d => d.Id == hello.DeviceId);
            if (device is null || !Store.Same(device.SecretHash, Store.Hash(hello.Secret))) throw new UnauthorizedAccessException("Device is not trusted");
            player = await sessions.Attach(device, socket, context.Connection.RemoteIpAddress);
            await player.Send(new { type = "welcome", version = 1, inputVersion = 2, rumbleVersion = sessions.RumbleAvailable ? 1 : 0, sessionId = player.SessionId, playerId = player.Slot, driverReady = sessions.Backend.Ready, timeoutMs = store.Data.Preferences.TimeoutMs,
                quic = quic?.Available == true ? new { port = store.Data.Config.Port, alpn = QuicHost.Alpn, token = Convert.ToHexStringLower(player.QuicToken) } : null }, life.Token);
            var healthLimit = new RateLimit(8, TimeSpan.FromSeconds(1));
            while (socket.State == WebSocketState.Open)
            {
                var frame = await Read(socket, life.Token);
                if (frame.Kind == WebSocketMessageType.Binary)
                {
                    if (frame.Data.Length == InputPacket.Size && frame.Data[0] == 2)
                        await sessions.ApplyPacket(player, InputPacket.Decode(frame.Data, player.SessionId, player.Slot), System.Diagnostics.Stopwatch.GetTimestamp(), datagram: false);
                    else await sessions.Apply(player, Protocol.Decode(frame.Data, player.SessionId, player.Slot));
                    continue;
                }
                using var doc = JsonDocument.Parse(frame.Data, new JsonDocumentOptions { MaxDepth = 8 });
                var root = doc.RootElement;
                var type = root.GetProperty("type").GetString();
                switch (type)
                {
                    case "gamepad_state":
                        await sessions.Apply(player, JsonSerializer.Deserialize<PadState>(frame.Data, Protocol.Json) ?? throw new InvalidDataException("Invalid state"));
                        break;
                    case "ping" when healthLimit.Allow("ping"):
                        var stamp = root.GetProperty("stamp").GetInt64();
                        if (stamp is < 0 or > 9007199254740992) throw new InvalidDataException("Invalid ping");
                        player.LastSeen = System.Diagnostics.Stopwatch.GetTimestamp();
                        await player.Send(new { type = "pong", stamp }, life.Token);
                        break;
                    case "health" when healthLimit.Allow("health"):
                        var rtt = root.GetProperty("rtt").GetSingle();
                        int? battery = root.TryGetProperty("battery", out var b) && b.ValueKind != JsonValueKind.Null ? b.GetInt32() : null;
                        if (!float.IsFinite(rtt) || rtt is < 0 or > 10000 || battery is < 0 or > 100) throw new InvalidDataException("Invalid health");
                        player.Rtt = rtt; player.Battery = battery;
                        break;
                    case "feedback" when healthLimit.Allow("feedback"):
                        var enabled = root.GetProperty("enabled").GetBoolean();
                        var feedbackSequence = root.GetProperty("seq").GetUInt64();
                        if (!Guid.TryParse(root.GetProperty("epoch").GetString(), out var epoch) || epoch == Guid.Empty)
                            throw new InvalidDataException("Invalid feedback epoch");
                        await sessions.EnableRumble(player, enabled, epoch, feedbackSequence);
                        break;
                    default: throw new InvalidDataException("Unsupported message");
                }
            }
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or UnauthorizedAccessException or IOException or OperationCanceledException or WebSocketException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            if (player is not null) await player.End(e is UnauthorizedAccessException ? 4001 : 4002);
            else if (socket?.State == WebSocketState.Open)
            {
                using var closing = new CancellationTokenSource(1000);
                try { await socket.CloseOutputAsync(e is UnauthorizedAccessException ? (WebSocketCloseStatus)4001 : (WebSocketCloseStatus)4002, "Session ended; check receiver", closing.Token); }
                catch (Exception close) when (close is WebSocketException or OperationCanceledException) { socket.Abort(); }
            }
        }
        finally { Interlocked.Decrement(ref connections); if (player is not null && sessions is not null) await sessions.Release(player); socket?.Dispose(); }
    }
    public async ValueTask DisposeAsync()
    {
        await lifecycle.WaitAsync();
        try { await StopCore(); }
        finally { lifecycle.Release(); }
    }
    private async Task StopCore()
    {
        if (bluetooth is not null) { await bluetooth.DisposeAsync(); bluetooth = null; }
        discovery?.Dispose(); discovery = null;
        if (udp is not null) { await udp.DisposeAsync(); udp = null; }
        if (quic is not null) { await quic.DisposeAsync(); quic = null; }
        if (Sessions is not null) { await Sessions.DisposeAsync(); Sessions = null; }
        if (app is not null) { await app.StopAsync(); await app.DisposeAsync(); app = null; }
        cert?.Dispose(); cert = null;
    }
}
