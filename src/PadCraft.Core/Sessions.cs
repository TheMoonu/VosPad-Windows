using System.Diagnostics;
using PadCraft.Contracts;
using System.Net.WebSockets;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using VosPad.Localization;

namespace PadCraft.Core;

public sealed class Player(TrustedDevice device, int slot, WebSocket socket)
{
    public Guid SessionId { get; } = Guid.NewGuid();
    public TrustedDevice Device { get; } = device;
    public int Slot { get; } = slot;
    public WebSocket Socket { get; } = socket;
    public IPAddress? Address { get; init; }
    internal byte[] QuicToken { get; } = RandomNumberGenerator.GetBytes(32);
    internal Guid? QuicId { get; set; }
    internal InputClock Clock { get; } = new();
    internal ushort[] Presses { get; } = new ushort[16];
    internal BluetoothButtons? BluetoothButtons { get; } = socket is UdpSocket { IsBluetooth: true } ? new() : null;
    internal ushort PulseButtons { get; set; }
    internal long PulseAt { get; set; }
    internal CancellationTokenSource Ended { get; } = new();
    internal bool RumbleEnabled { get; set; }
    internal Guid RumbleEpoch { get; set; }
    internal ulong FeedbackControl { get; set; }
    internal ulong RumbleSequence { get; set; }
    internal ulong SampleUs { get; set; }
    internal long RumbleAt { get; set; }
    internal Rumble? LastRumble { get; set; }
    public string Transport { get; internal set; } = "WSS";
    public PadState State { get; set; } = PadState.Neutral(slot);
    public uint? Sequence { get; set; }
    public long LastInput { get; set; } = Stopwatch.GetTimestamp();
    public long LastSeen { get; set; } = Stopwatch.GetTimestamp();
    public bool TimedOut { get; set; }
    public long Frames { get; set; }
    public long Gaps { get; set; }
    public float? Rtt { get; set; }
    public int? Battery { get; set; }
    public Queue<double> Costs { get; } = new(256);
    public double Budget { get; set; } = 16;
    public long Refill { get; set; } = Stopwatch.GetTimestamp();
    private readonly SemaphoreSlim outbox = new(1, 1);
    private int closeCode;
    public void MarkClosed(int code) => Interlocked.CompareExchange(ref closeCode, code, 0);
    public async Task Send(object message, CancellationToken token)
    {
        await outbox.WaitAsync(token);
        try { await Socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, Protocol.Json), WebSocketMessageType.Text, true, token); }
        finally { outbox.Release(); }
    }
    public async Task End(int code)
    {
        MarkClosed(code);
        using var timeout = new CancellationTokenSource(1000);
        var acquired = false;
        try
        {
            await outbox.WaitAsync(timeout.Token); acquired = true;
            if (Socket.State == WebSocketState.Open) await Socket.CloseOutputAsync((WebSocketCloseStatus)Volatile.Read(ref closeCode), "Receiver ended session", timeout.Token);
        }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException or ObjectDisposedException) { }
        finally { if (acquired) outbox.Release(); try { Socket.Abort(); } catch (ObjectDisposedException) { } }
    }
}
public sealed record PlayerView(int Slot, bool Connected, string? Name = null, Guid? DeviceId = null,
    PadState? State = null, long Frames = 0, long Gaps = 0, float? Rtt = null, int? Battery = null,
    bool TimedOut = false, double? DriverP95 = null, double InputAge = 0, string Transport = "WSS");
public sealed record LogEntry(DateTimeOffset At, string Message, bool Warning = false);

public sealed class Sessions(Store store, IVirtualControllerBackend backend) : IAsyncDisposable
{
    private readonly Dictionary<int, Player> players = [];
    private readonly Queue<LogEntry> events = new(80);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource stop = new();
    private Task? watcher;
    private Task? feedback;
    private readonly object rumbleGate = new();
    private readonly Rumble?[] motors = new Rumble?[4];
    public IVirtualControllerBackend Backend => backend;
    public bool RumbleAvailable => backend is IRumbleBackend && backend.Ready;
    public void Start()
    {
        if (backend is IRumbleBackend source) { source.Rumbled += Capture; feedback = Feedback(stop.Token); }
        watcher = Watch(stop.Token);
    }
    private void Capture(Rumble value)
    {
        if (value.Slot is < 1 or > 4) return;
        lock (rumbleGate) motors[value.Slot - 1] = value;
    }
    public async Task EnableRumble(Player player, bool enabled, Guid epoch, ulong sequence)
    {
        await gate.WaitAsync();
        try
        {
            if (!players.TryGetValue(player.Slot, out var current) || current != player) return;
            if (sequence <= player.FeedbackControl || sequence > 9_007_199_254_740_991) return;
            player.FeedbackControl = sequence;
            player.RumbleEnabled = enabled && RumbleAvailable;
            player.RumbleEpoch = epoch; player.RumbleSequence = 0;
            player.LastRumble = null; player.RumbleAt = 0;
        }
        finally { gate.Release(); }
    }
    private async Task Feedback(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        while (await timer.WaitForNextTickAsync(token))
        {
            List<(Player Player, object Message)> work = [];
            await gate.WaitAsync(token);
            try
            {
                foreach (var p in players.Values)
                {
                    if (!p.RumbleEnabled || p.Ended.IsCancellationRequested || p.SampleUs == 0) continue;
                    Rumble? value;
                    lock (rumbleGate) value = motors[p.Slot - 1];
                    var active = backend.Ready && !p.TimedOut && Stopwatch.GetElapsedTime(p.LastInput).TotalMilliseconds < 250;
                    value = active && value is not null ? value : new(p.Slot, 0, 0);
                    if (value == p.LastRumble && (value.Left == 0 && value.Right == 0 || Stopwatch.GetElapsedTime(p.RumbleAt).TotalMilliseconds < 100)) continue;
                    p.LastRumble = value; p.RumbleAt = Stopwatch.GetTimestamp();
                    work.Add((p, new { type = "rumble", version = 1, sessionId = p.SessionId, epoch = p.RumbleEpoch,
                        seq = ++p.RumbleSequence, sampleUs = p.SampleUs, left = value.Left / 255f, right = value.Right / 255f, durationMs = 200 }));
                }
            }
            finally { gate.Release(); }
            await Task.WhenAll(work.Select(async item =>
            {
                // Network writes never hold the input/driver gate. One bounded
                // send per player; stalled output cannot queue old rumble forever.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, item.Player.Ended.Token);
                timeout.CancelAfter(150);
                try { await item.Player.Send(item.Message, timeout.Token); }
                catch (Exception error) when (error is OperationCanceledException or WebSocketException or ObjectDisposedException or InvalidOperationException) { }
            }));
        }
    }
    public void Log(string message, bool warning = false)
    {
        lock (events)
        {
            if (events.Count == 80) events.Dequeue();
            events.Enqueue(new(DateTimeOffset.Now, message, warning));
        }
    }
    public IReadOnlyList<LogEntry> Events { get { lock (events) return events.Reverse().ToArray(); } }
    public async Task<Player> Attach(TrustedDevice device, WebSocket socket, IPAddress? address = null)
    {
        await gate.WaitAsync();
        try
        {
            if (!store.Data.Devices.Any(d => d.Id == device.Id)) throw new UnauthorizedAccessException(L10n.Text("设备授权已撤销。"));
            if (players.Values.Any(p => p.Device.Id == device.Id)) throw new InvalidDataException(L10n.Text("设备已经连接。"));
            var available = Enumerable.Range(1, 4).Where(n => !players.ContainsKey(n)).ToArray();
            if (available.Length == 0) throw new InvalidDataException(L10n.Text("四个玩家席位已满。"));
            var slot = device.LastSlot is int old && available.Contains(old) ? old : available[0];
            await backend.Create(slot);
            await store.Save(d => d with { Devices = d.Devices.Select(t => t.Id == device.Id ? t with { LastSlot = slot, SeenAt = DateTimeOffset.UtcNow } : t).ToList() });
            var player = new Player(device, slot, socket) { Address = address };
            lock (rumbleGate) motors[slot - 1] = null;
            players[slot] = player;
            Log(L10n.Text("{0} 已连接至 P{1}", device.Name, slot));
            return player;
        }
        finally { gate.Release(); }
    }
    public async Task Apply(Player player, PadState state)
    {
        await gate.WaitAsync();
        try
        {
            if (!players.TryGetValue(player.Slot, out var current) || current != player || !state.Valid(player.Slot) || !Protocol.Newer(state.Seq, player.Sequence))
                throw new InvalidDataException(L10n.Text("无效输入、席位或序号。"));
            player.Budget = Math.Min(16, player.Budget + Stopwatch.GetElapsedTime(player.Refill).TotalSeconds * 120);
            player.Refill = Stopwatch.GetTimestamp();
            if (player.Budget < 1) throw new InvalidDataException(L10n.Text("输入频率超限。"));
            player.Budget -= 1;
            var started = Stopwatch.GetTimestamp();
            await backend.Update(player.Slot, state);
            if (player.Costs.Count == 256) player.Costs.Dequeue();
            player.Costs.Enqueue(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (player.Sequence is uint seq) player.Gaps += Math.Min(10000, unchecked(state.Seq - seq) - 1);
            player.Sequence = state.Seq;
            player.State = state;
            player.LastInput = player.LastSeen = Stopwatch.GetTimestamp();
            player.TimedOut = false;
            player.Frames++;
        }
        finally { gate.Release(); }
    }
    internal async Task<Player?> Bind(Guid session, ReadOnlyMemory<byte> token, IPAddress address, Guid channel)
    {
        await gate.WaitAsync();
        try
        {
            var p = players.Values.FirstOrDefault(p => p.SessionId == session);
            if (p is null || p.Address is null || !p.Address.Equals(address) ||
                p.QuicId is Guid bound && bound != channel || !CryptographicOperations.FixedTimeEquals(p.QuicToken, token.Span)) return null;
            p.QuicId = channel;
            return p;
        }
        finally { gate.Release(); }
    }
    internal async Task Unbind(Player player, Guid channel)
    {
        await gate.WaitAsync();
        try { if (player.QuicId == channel) { player.QuicId = null; player.Transport = "WSS"; } }
        finally { gate.Release(); }
    }
    public async Task<bool> ApplyPacket(Player player, InputPacket packet, long received, bool datagram, Guid? channel = null)
    {
        await gate.WaitAsync();
        try
        {
            var state = packet.State;
            if (!players.TryGetValue(player.Slot, out var current) || current != player || !state.Valid(player.Slot) ||
                packet.Presses.Length != 16 || packet.Ages.Length != 16 || datagram && (channel is null || player.QuicId != channel) ||
                !Protocol.Newer(state.Seq, player.Sequence)) return false; // Datagram reordering is normal.
            if (!player.Clock.Accept(packet.SampleUs, received, Stopwatch.GetTimestamp())) return false;
            player.Budget = Math.Min(16, player.Budget + Stopwatch.GetElapsedTime(player.Refill).TotalSeconds * 120);
            player.Refill = Stopwatch.GetTimestamp();
            if (player.Budget < 1) return false; // Drop burst excess instead of disconnecting all input.
            player.Budget -= 1;
            ushort shortPress = 0;
            for (var i = 0; i < 16; i++)
            {
                var delta = unchecked((ushort)(packet.Presses[i] - player.Presses[i]));
                if (delta is > 0 and < 32768 && packet.Ages[i] + player.Clock.DelayMs <= InputPacket.MaxAgeMs && (state.Buttons & (1 << i)) == 0)
                    shortPress |= (ushort)(1 << i);
            }
            ushort buttons, startedPresses = 0;
            if (player.BluetoothButtons is { } bluetooth)
                buttons = bluetooth.Apply(player.State.Buttons, state.Buttons, shortPress, packet.Ages, Stopwatch.GetTimestamp(), out startedPresses);
            else
            {
                player.PulseButtons |= shortPress;
                if (shortPress != 0) player.PulseAt = Stopwatch.GetTimestamp();
                buttons = (ushort)(state.Buttons | player.PulseButtons);
                if ((buttons & 3) == 3) buttons &= unchecked((ushort)~3);
                if ((buttons & 12) == 12) buttons &= unchecked((ushort)~12);
            }
            var started = Stopwatch.GetTimestamp();
            await backend.Update(player.Slot, state with { Buttons = buttons });
            player.BluetoothButtons?.Commit(startedPresses, Stopwatch.GetTimestamp());
            if (player.Costs.Count == 256) player.Costs.Dequeue();
            player.Costs.Enqueue(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            for (var i = 0; i < 16; i++)
                if (unchecked((ushort)(packet.Presses[i] - player.Presses[i])) < 32768) player.Presses[i] = packet.Presses[i];
            if (player.Sequence is uint seq) player.Gaps += Math.Min(10000, unchecked(state.Seq - seq) - 1);
            player.Sequence = state.Seq; player.State = state;
            player.SampleUs = packet.SampleUs;
            player.LastInput = player.LastSeen = Stopwatch.GetTimestamp();
            player.TimedOut = false; player.Frames++;
            player.Transport = player.Socket is UdpSocket link ? link.Transport : datagram ? "QUIC DATAGRAM" : "WSS";
            return true;
        }
        finally { gate.Release(); }
    }
    public async Task Release(Player player)
    {
        await gate.WaitAsync();
        try
        {
            if (!players.TryGetValue(player.Slot, out var current) || current != player) return;
            try { await backend.Remove(player.Slot); }
            catch (IOException) { Log(L10n.Text("驱动失去响应；已终止驱动桥。"), true); }
            finally
            {
                players.Remove(player.Slot); player.Ended.Cancel(); player.PulseButtons = 0;
                player.BluetoothButtons?.Clear();
                player.RumbleEnabled = false;
                lock (rumbleGate) motors[player.Slot - 1] = null;
            }
            Log(L10n.Text("P{0} 已断开，输入已释放", player.Slot));
        }
        finally { gate.Release(); }
    }
    public Task Kick(int slot, int code = 4003) => Kick(slot, code, null);
    public async Task Kick(int slot, int code, Guid? expectedDevice)
    {
        Player? player;
        await gate.WaitAsync();
        try { player = players.GetValueOrDefault(slot); }
        finally { gate.Release(); }
        if (player is null || (expectedDevice.HasValue && player.Device.Id != expectedDevice.Value)) return;
        player.MarkClosed(code);
        await Release(player);
        await player.End(code);
    }
    public async Task Revoke(Guid id)
    {
        await store.Save(d => d with { Devices = d.Devices.Where(t => t.Id != id).ToList() });
        foreach (var p in await Snapshot()) if (p.DeviceId == id) await Kick(p.Slot, 4001);
        Log(L10n.Text("已撤销设备授权"));
    }
    public async Task<IReadOnlyList<PlayerView>> Snapshot()
    {
        await gate.WaitAsync();
        try
        {
            return Enumerable.Range(1, 4).Select(slot =>
            {
                if (!players.TryGetValue(slot, out var p)) return new PlayerView(slot, false);
                var costs = p.Costs.Order().ToArray();
                double? p95 = costs.Length > 0 ? costs[Math.Min(costs.Length - 1, (int)(costs.Length * .95))] : null;
                return new PlayerView(slot, true, p.Device.Name, p.Device.Id, p.State, p.Frames, p.Gaps, p.Rtt, p.Battery, p.TimedOut, p95, Stopwatch.GetElapsedTime(p.LastInput).TotalMilliseconds, p.Transport);
            }).ToArray();
        }
        finally { gate.Release(); }
    }
    private async Task Watch(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(8));
        while (await timer.WaitForNextTickAsync(token))
        {
            List<Player> expired = [];
            await gate.WaitAsync(token);
            try
            {
                foreach (var p in players.Values)
                {
                    if (Stopwatch.GetElapsedTime(p.LastSeen).TotalSeconds > 8) { expired.Add(p); continue; }
                    if (p.BluetoothButtons is { } bluetooth && bluetooth.Expire(p.State.Buttons, Stopwatch.GetTimestamp()))
                    {
                        try { await backend.Update(p.Slot, p.State with { Buttons = bluetooth.Output }); }
                        catch (IOException) { expired.Add(p); continue; }
                    }
                    if (p.PulseButtons != 0 && Stopwatch.GetElapsedTime(p.PulseAt).TotalMilliseconds >= 16)
                    {
                        p.PulseButtons = 0;
                        try { await backend.Update(p.Slot, p.State); }
                        catch (IOException) { expired.Add(p); continue; }
                    }
                    if (!p.TimedOut && Stopwatch.GetElapsedTime(p.LastInput).TotalMilliseconds >= store.Data.Preferences.TimeoutMs)
                    {
                        try { await backend.Update(p.Slot, PadState.Neutral(p.Slot)); }
                        catch (IOException) { expired.Add(p); }
                        p.State = PadState.Neutral(p.Slot);
                        p.PulseButtons = 0;
                        p.TimedOut = true;
                        p.BluetoothButtons?.Clear();
                        Log(L10n.Text("P{0} 输入超时，已归中", p.Slot), true);
                    }
                }
            }
            finally { gate.Release(); }
            foreach (var p in expired) { p.Socket.Abort(); await Release(p); }
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (backend is IRumbleBackend source) source.Rumbled -= Capture;
        await stop.CancelAsync();
        if (watcher is not null) try { await watcher; } catch (OperationCanceledException) { }
        if (feedback is not null) try { await feedback; } catch (OperationCanceledException) { }
        foreach (var p in await Snapshot()) await Kick(p.Slot, 4008);
        await backend.DisposeAsync();
        stop.Dispose();
        // Aborted WebSocket handlers may still call Release; let this managed gate
        // be collected with the manager after all handlers have returned.
    }
}
