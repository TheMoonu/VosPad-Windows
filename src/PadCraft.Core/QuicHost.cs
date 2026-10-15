using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using VosPad.Localization;

namespace PadCraft.Core;

internal sealed class QuicHost : IAsyncDisposable
{
    internal const string Alpn = "padcraft-input-v2";
    private readonly Sessions sessions;
    private readonly ConcurrentDictionary<nint, Peer> peers = new();
    private readonly ConcurrentDictionary<Peer, byte> workers = new();
    private readonly RateLimit attempts = new(32, TimeSpan.FromMinutes(1));
    private readonly QuicNative.Callback listenerCallback;
    private readonly QuicNative.Callback connectionCallback;
    private QuicNative? api;
    private nint listener;
    private int stopping;
    private int connectionCount;
    internal bool Available => listener != 0 && Volatile.Read(ref stopping) == 0;

    private QuicHost(Sessions sessions)
    {
        this.sessions = sessions;
        listenerCallback = ListenEvent; connectionCallback = ConnectionEvent;
    }
    internal static async Task<QuicHost?> Start(Sessions sessions, X509Certificate2 cert, IPAddress address, int port)
    {
        var host = new QuicHost(sessions);
        try
        {
            host.api = new QuicNative(cert);
            QuicNative.Check(host.api.ListenerOpen(host.api.RegistrationHandle, host.listenerCallback, 0, out host.listener));
            host.api.Listen(host.listener, address, port);
            sessions.Log(L10n.Text("QUIC DATAGRAM 已启动"));
            return host;
        }
        catch (Exception error) when (error is IOException or PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or CryptographicException)
        {
            await host.DisposeAsync();
            sessions.Log(L10n.Text("QUIC 不可用，输入使用 WSS。") + error.Message, true);
            return null;
        }
    }
    private int ListenEvent(nint handle, nint context, nint evt)
    {
        Peer? accepted = null;
        nint connection = 0;
        var reserved = false;
        try
        {
            if (Marshal.ReadInt32(evt) != 0) return 0;
            var info = Marshal.ReadIntPtr(evt, 8);
            var remote = Marshal.ReadIntPtr(info, 16);
            var address = ReadAddress(remote);
            if (address is null) return QuicNative.Refused;
            if (Volatile.Read(ref stopping) != 0 || !Tls.IsLocal(address) || !attempts.Allow(address.ToString())) return QuicNative.Refused;
            if (Interlocked.Increment(ref connectionCount) > 16) { Interlocked.Decrement(ref connectionCount); return QuicNative.Refused; }
            reserved = true;
            connection = Marshal.ReadIntPtr(evt, 16);
            var peer = new Peer(this, connection, address);
            if (!peers.TryAdd(connection, peer)) { Interlocked.Decrement(ref connectionCount); reserved = false; return QuicNative.Refused; }
            accepted = peer;
            api!.SetCallback(connection, connectionCallback, 0);
            var status = api.ConnectionSetConfig(connection, api.ConfigHandle);
            if (status < 0)
            {
                peers.TryRemove(connection, out _);
                Interlocked.Decrement(ref connectionCount); reserved = false;
                peer.Rejected(); // MsQuic retains ownership when the listener rejects.
                return status;
            }
            peer.Run();
            return 0;
        }
        catch (Exception)
        {
            if (accepted is not null) { peers.TryRemove(connection, out _); accepted.Rejected(); }
            if (reserved) Interlocked.Decrement(ref connectionCount);
            return QuicNative.Refused;
        } // Never unwind through a native callback.
    }
    private int ConnectionEvent(nint handle, nint context, nint evt)
    {
        try
        {
            if (!peers.TryGetValue(handle, out var peer)) return 0;
            switch (Marshal.ReadInt32(evt))
            {
                case 3:
                    peer.Closed();
                    if (peers.TryRemove(handle, out _)) Interlocked.Decrement(ref connectionCount);
                    break;
                case 6: peer.Shutdown(); break; // This endpoint only permits datagrams.
                case 5:
                    var remote = Marshal.ReadIntPtr(evt, 8);
                    var address = ReadAddress(remote);
                    if (address is null || !Tls.IsLocal(address)) peer.Shutdown();
                    break;
                case 11:
                    if ((Marshal.ReadInt32(evt, 16) & 1) != 0) break; // Reject any 0-RTT input.
                    var buffer = Marshal.PtrToStructure<QuicNative.Buffer>(Marshal.ReadIntPtr(evt, 8));
                    if (buffer.Length is < 2 or > InputPacket.Size) break;
                    if (!peer.AllowPacket()) break;
                    var data = new byte[buffer.Length];
                    Marshal.Copy(buffer.Data, data, 0, data.Length);
                    peer.Enqueue(data);
                    break;
                case 12:
                    if (Marshal.ReadInt32(evt, 16) >= 3) peer.FreeSend(Marshal.ReadIntPtr(evt, 8));
                    break;
            }
        }
        catch (Exception) { if (peers.TryGetValue(handle, out var peer)) peer.Shutdown(); }
        return 0;
    }
    private static IPAddress? ReadAddress(nint pointer)
    {
        var family = Marshal.ReadInt16(pointer);
        if (family == 2)
        {
            var bytes = new byte[4]; Marshal.Copy(pointer + 4, bytes, 0, 4);
            return new IPAddress(bytes);
        }
        if (family == 23) // Winsock may represent IPv4 using an IPv4-mapped IPv6 address.
        {
            var bytes = new byte[16]; Marshal.Copy(pointer + 8, bytes, 0, 16);
            var address = new IPAddress(bytes);
            return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : null;
        }
        return null;
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref stopping, 1) != 0) return;
        if (listener != 0) { api!.ListenerClose(listener); listener = 0; }
        var pending = peers.Values.ToArray();
        foreach (var peer in pending) peer.Shutdown();
        await Task.WhenAll(pending.Select(p => p.Done.Task));
        await Task.WhenAll(workers.Keys.Select(p => p.Work));
        api?.Dispose(); api = null;
        GC.KeepAlive(listenerCallback); GC.KeepAlive(connectionCallback);
    }

    private sealed class Peer(QuicHost host, nint handle, IPAddress address)
    {
        private readonly object nativeGate = new();
        private readonly Guid id = Guid.NewGuid();
        private readonly Channel<(byte[] Data, long At)> inbox = Channel.CreateBounded<(byte[], long)>(new BoundedChannelOptions(1)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
        private bool closed;
        private Player? player;
        private long lastFeedback;
        private readonly HashSet<nint> sendBuffers = [];
        private readonly RateLimit incoming = new(180, TimeSpan.FromSeconds(1));
        internal TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Work { get; private set; } = Task.CompletedTask;
        internal void Run() { host.workers.TryAdd(this, 0); Work = Pump(); }
        internal void Enqueue(byte[] data) => inbox.Writer.TryWrite((data, Stopwatch.GetTimestamp()));
        internal bool AllowPacket() => incoming.Allow("packet");
        internal void Rejected() { lock (nativeGate) closed = true; inbox.Writer.TryComplete(); Done.TrySetResult(); }
        internal void Closed()
        {
            lock (nativeGate)
            {
                if (closed) return;
                closed = true; inbox.Writer.TryComplete();
                host.api!.ConnectionClose(handle);
                foreach (var buffer in sendBuffers) Marshal.FreeHGlobal(buffer);
                sendBuffers.Clear();
                Done.TrySetResult();
            }
        }
        internal void Shutdown()
        {
            lock (nativeGate) if (!closed) host.api!.ConnectionShutdown(handle, 0, 4008);
        }
        private async Task Pump()
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                while (await inbox.Reader.WaitToReadAsync(player is null ? deadline.Token : player.Ended.Token))
                {
                    while (inbox.Reader.TryRead(out var item))
                    {
                        if (player?.Ended.IsCancellationRequested == true) return;
                        if (Stopwatch.GetElapsedTime(item.At).TotalMilliseconds > InputPacket.MaxAgeMs) continue;
                        if (item.Data.Length == 50 && item.Data[0] == 2 && item.Data[1] == 2)
                        {
                            var session = new Guid(item.Data.AsSpan(2, 16), bigEndian: true);
                            var bound = await host.sessions.Bind(session, item.Data.AsMemory(18, 32), address, id);
                            if (bound is null || player is not null && bound != player) { Shutdown(); return; }
                            player = bound;
                            Feedback(4, player.SessionId, null);
                            continue;
                        }
                        if (player is null) { Shutdown(); return; }
                        var packet = InputPacket.Decode(item.Data, player.SessionId, player.Slot);
                        if (await host.sessions.ApplyPacket(player, packet, item.At, datagram: true, channel: id))
                            Feedback(3, player.SessionId, packet);
                    }
                }
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or InvalidDataException or InvalidOperationException)
            { /* A bad/expired datagram channel falls back without terminating the authenticated WSS session. */ }
            finally
            {
                if (player is not null) await host.sessions.Unbind(player, id);
                Shutdown();
                host.workers.TryRemove(this, out _);
            }
        }
        internal void FreeSend(nint pointer)
        {
            lock (nativeGate)
                if (sendBuffers.Remove(pointer)) Marshal.FreeHGlobal(pointer);
        }
        private void Feedback(byte type, Guid session, InputPacket? packet)
        {
            lock (nativeGate)
            {
                if (closed || sendBuffers.Count >= 4 || Stopwatch.GetElapsedTime(lastFeedback).TotalMilliseconds < 100) return;
                var data = new byte[packet is null ? 18 : 30];
                data[0] = 2; data[1] = type;
                session.TryWriteBytes(data.AsSpan(2, 16), bigEndian: true, out _);
                if (packet is not null)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(18, 4), packet.State.Seq);
                    BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(22, 8), packet.SampleUs);
                }
                // At most four feedback datagrams per connection, so one lost ACK does
                // not prevent newer feedback. Descriptors and bytes
                // remain allocated until MsQuic reports a terminal send state or closes.
                var sendBuffer = Marshal.AllocHGlobal(16 + data.Length);
                sendBuffers.Add(sendBuffer);
                Marshal.Copy(data, 0, sendBuffer + 16, data.Length);
                Marshal.StructureToPtr(new QuicNative.Buffer { Length = (uint)data.Length, Data = sendBuffer + 16 }, sendBuffer, false);
                var status = host.api!.DatagramSend(handle, sendBuffer, 1, 8, sendBuffer);
                if (status < 0) FreeSend(sendBuffer);
                else lastFeedback = Stopwatch.GetTimestamp();
            }
        }
    }
}
