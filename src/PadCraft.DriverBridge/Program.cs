using System.Diagnostics;
using System.Text.Json;
using PadCraft.Contracts;
#if WITH_HIDMAESTRO
using HIDMaestro;
#endif

// This process never installs a driver or trusts certificates. The parent uses redirected
// stdin/stdout only. No sockets, global named pipes, or administrator control endpoints.
#if WITH_HIDMAESTRO
using var context = new HMContext();
if (!context.IsDriverInstalled) throw new InvalidOperationException("HIDMaestro driver is not installed; installation requires a separate reviewed step");
context.LoadDefaultProfiles();
var profile = context.GetProfile("xbox-360-wired") ?? throw new InvalidOperationException("Xbox profile unavailable");
var pads = new Dictionary<int, HMController>();
var touched = new Dictionary<int, long>();
var stateGate = new object();
var outputGate = new object();
var feedbackGate = new object();
var feedback = new Rumble?[4];
using var lifetime = new CancellationTokenSource();
var reporter = Task.Run(async () =>
{
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
    try
    {
        while (await timer.WaitForNextTickAsync(lifetime.Token))
        {
            Rumble?[] latest;
            lock (feedbackGate) { latest = (Rumble?[])feedback.Clone(); Array.Clear(feedback); }
            foreach (var value in latest)
                if (value is not null)
                    lock (outputGate) Console.WriteLine(JsonSerializer.Serialize(new { type = "rumble", slot = value.Slot, left = value.Left, right = value.Right }));
        }
    }
    catch (OperationCanceledException) { }
    catch (IOException) { Environment.FailFast("PadCraft feedback pipe failed"); }
});
var watchdog = Task.Run(async () =>
{
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
    try
    {
        while (await timer.WaitForNextTickAsync(lifetime.Token))
        {
            lock (stateGate)
            {
                foreach (var (slot, pad) in pads)
                    if (touched.TryGetValue(slot, out var stamp) && Stopwatch.GetElapsedTime(stamp).TotalMilliseconds >= 300)
                    { pad.SubmitState(ConvertState(PadState.Neutral(slot), pad)); touched.Remove(slot); }
            }
        }
    }
    catch (OperationCanceledException) { }
    catch (Exception) { Environment.FailFast("PadCraft driver watchdog failed"); }
});
try
{
    while (await Console.In.ReadLineAsync() is { } line)
    {
        var id = 0;
        try
        {
            if (line.Length > 4096) throw new InvalidDataException("Command too large");
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement; id = root.GetProperty("id").GetInt32();
            var op = root.GetProperty("op").GetString();
            if (op == "status") { Reply(id, true); continue; }
            var slot = root.GetProperty("slot").GetInt32();
            if (slot is < 1 or > 4) throw new InvalidDataException("Invalid slot");
            if (op == "create")
            {
                // Device creation does not hold the watchdog gate: existing pads still release.
                var pad = context.CreateControllerAt(slot - 1, profile, $"padcraft-p{slot}");
                pad.OutputReceived += (_, packet) =>
                {
                    // Current Xbox-360 profile: XUSB cmd,size,low,high,reserved.
                    // Copy scalar values now; the SDK reuses its packet buffer.
                    var data = packet.Data.Span;
                    if (packet.Source != HMOutputSource.XInput || data.Length != 5) return;
                    lock (feedbackGate) feedback[slot - 1] = new(slot, data[2], data[3]);
                };
                lock (stateGate) { pads.Add(slot, pad); pad.SubmitState(ConvertState(PadState.Neutral(slot), pad)); }
            }
            else if (op == "state")
            {
                var state = root.GetProperty("state").Deserialize<PadState>(InputJson.Options) ?? throw new InvalidDataException("Missing state");
                if (!state.Valid(slot)) throw new InvalidDataException("Invalid state");
                lock (stateGate)
                {
                    var pad = pads[slot]; pad.SubmitState(ConvertState(state, pad)); touched[slot] = Stopwatch.GetTimestamp();
                }
            }
            else if (op == "remove")
            {
                lock (stateGate) { if (pads.Remove(slot, out var pad)) { pad.SubmitState(ConvertState(PadState.Neutral(slot), pad)); pad.Dispose(); touched.Remove(slot); } }
            }
            else throw new InvalidDataException("Unknown command");
            Reply(id, true);
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException or ArgumentException or KeyNotFoundException)
        { Reply(id, false); }
    }
}
finally
{
    await lifetime.CancelAsync(); await Task.WhenAll(watchdog, reporter);
    lock (stateGate)
    {
        foreach (var pad in pads.Values)
            try { pad.SubmitState(ConvertState(PadState.Neutral(1), pad)); } finally { pad.Dispose(); }
        pads.Clear();
    }
}
void Reply(int id, bool ok) { lock (outputGate) Console.WriteLine(JsonSerializer.Serialize(new { id, ok })); }
static HMGamepadState ConvertState(PadState state, HMController pad)
{
    HMButton buttons = HMButton.None;
    foreach (var (bit, button) in new (int, HMButton)[] { (4096, HMButton.A), (8192, HMButton.B), (16384, HMButton.X), (32768, HMButton.Y), (256, HMButton.LeftBumper), (512, HMButton.RightBumper), (16, HMButton.Start), (32, HMButton.Back), (64, HMButton.LeftStick), (128, HMButton.RightStick) })
        if ((state.Buttons & bit) != 0) buttons |= button;
    var bits = state.Buttons & 15;
    if ((bits & 3) == 3) bits &= ~3;
    if ((bits & 12) == 12) bits &= ~12;
    var hat = bits switch { 1 => HMHat.North, 9 => HMHat.NorthEast, 8 => HMHat.East, 10 => HMHat.SouthEast, 2 => HMHat.South, 6 => HMHat.SouthWest, 4 => HMHat.West, 5 => HMHat.NorthWest, _ => HMHat.None };
    return new HMGamepadState { Buttons = buttons, Hat = hat, Axes = HMGamepadStateHelpers.StandardAxes(pad.Profile,
        leftStickX: (state.Left.X + 1) / 2, leftStickY: (1 - state.Left.Y) / 2,
        rightStickX: (state.Right.X + 1) / 2, rightStickY: (1 - state.Right.Y) / 2,
        leftTrigger: state.LeftTrigger, rightTrigger: state.RightTrigger) };
}
#else
// Missing SDK cannot silently produce fake devices. The receiver visibly rejects this backend.
if (await Console.In.ReadLineAsync() is { } line)
{
    using var doc = JsonDocument.Parse(line);
    Console.WriteLine(JsonSerializer.Serialize(new { id = doc.RootElement.GetProperty("id").GetInt32(), ok = false, error = "HIDMaestro SDK is absent; see docs/drivers.md" }));
}
#endif
