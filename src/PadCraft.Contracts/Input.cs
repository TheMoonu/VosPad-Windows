using System.Text.Json;
using System.Text.Json.Serialization;

namespace PadCraft.Contracts;

public sealed record Axis(float X = 0, float Y = 0);

public sealed record PadState(
    int Version = 1, string Type = "gamepad_state", uint Seq = 0, int PlayerId = 1,
    ushort Buttons = 0, Axis? LeftStick = null, Axis? RightStick = null,
    float LeftTrigger = 0, float RightTrigger = 0)
{
    [JsonIgnore] public Axis Left => LeftStick ?? new();
    [JsonIgnore] public Axis Right => RightStick ?? new();
    public static PadState Neutral(int slot) => new(PlayerId: slot);
    public bool Valid(int slot) => Version == 1 && Type == "gamepad_state" && PlayerId == slot &&
        (Buttons & ~0xF3FF) == 0 && ValidAxis(Left.X) && ValidAxis(Left.Y) &&
        ValidAxis(Right.X) && ValidAxis(Right.Y) && ValidTrigger(LeftTrigger) && ValidTrigger(RightTrigger);
    private static bool ValidAxis(float value) => float.IsFinite(value) && value is >= -1 and <= 1;
    private static bool ValidTrigger(float value) => float.IsFinite(value) && value is >= 0 and <= 1;
}

public sealed record Rumble(int Slot, byte Left, byte Right);

public static class InputJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
    };
}
