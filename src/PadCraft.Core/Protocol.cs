using System.Buffers.Binary;
using System.Text.Json;
using PadCraft.Contracts;

namespace PadCraft.Core;

public static class Protocol
{
    public const int FrameSize = 42;
    public static JsonSerializerOptions Json => InputJson.Options;

    public static bool Newer(uint seq, uint? last) => last is null || unchecked(seq - last.Value) is > 0 and < 0x80000000;

    public static PadState Decode(ReadOnlySpan<byte> frame, Guid session, int slot)
    {
        if (frame.Length != FrameSize || frame[0] != 1 || frame[1] != 1 ||
            new Guid(frame.Slice(2, 16), bigEndian: true) != session)
            throw new InvalidDataException("Invalid input frame or session");
        static float AxisAt(ReadOnlySpan<byte> bytes, int offset) => Math.Max(-1, BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(offset, 2)) / 32767f);
        return new(
            Seq: BinaryPrimitives.ReadUInt32LittleEndian(frame.Slice(18, 4)), PlayerId: slot,
            Buttons: BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(30, 2)),
            LeftStick: new(AxisAt(frame, 32), AxisAt(frame, 34)),
            RightStick: new(AxisAt(frame, 36), AxisAt(frame, 38)),
            LeftTrigger: frame[40] / 255f, RightTrigger: frame[41] / 255f);
    }
}
