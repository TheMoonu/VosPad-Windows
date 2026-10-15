using System.Buffers.Binary;
using System.Diagnostics;

using PadCraft.Contracts;

namespace PadCraft.Core;

public sealed record InputPacket(PadState State, ulong SampleUs, ushort[] Presses, ushort[] Ages)
{
    public const int Size = 106;
    public const int MaxAgeMs = 75;
    public static InputPacket Decode(ReadOnlySpan<byte> data, Guid session, int slot)
    {
        if (data.Length != Size || data[0] != 2 || data[1] != 1 || new Guid(data.Slice(2, 16), bigEndian: true) != session)
            throw new InvalidDataException("Invalid v2 input packet");
        var baseFrame = data[..Protocol.FrameSize].ToArray();
        baseFrame[0] = 1;
        var state = Protocol.Decode(baseFrame, session, slot);
        if (!state.Valid(slot)) throw new InvalidDataException("Invalid input state");
        var sample = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(22, 8));
        if (sample > long.MaxValue) throw new InvalidDataException("Invalid input timestamp");
        var presses = new ushort[16]; var ages = new ushort[16];
        for (var i = 0; i < 16; i++)
        {
            presses[i] = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(42 + i * 2, 2));
            ages[i] = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(74 + i * 2, 2));
            if (((1 << i) & 0xF3FF) == 0 && presses[i] != 0) throw new InvalidDataException("Reserved button counter");
        }
        return new(state, sample, presses, ages);
    }
}

// Compare relative transit time with the best observed offset; clocks need not be synchronized.
// This does not claim an absolute, cross-device one-way latency measurement.
public sealed class InputClock
{
    private readonly long[] seconds = Enumerable.Repeat(long.MinValue, 30).ToArray();
    private readonly long[] offsets = new long[30];
    private ulong? sample;
    public double DelayMs { get; private set; }
    public bool Accept(ulong stamp, long received, long now)
    {
        if (stamp > long.MaxValue || sample is ulong old && stamp <= old ||
            now < received || Stopwatch.GetElapsedTime(received, now).TotalMilliseconds > InputPacket.MaxAgeMs) return false;
        var arrivalUs = (long)(received * (1_000_000.0 / Stopwatch.Frequency));
        var delta = arrivalUs - (long)stamp;
        var second = received / Stopwatch.Frequency;
        var bucket = (int)(second % seconds.Length);
        if (seconds[bucket] != second) { seconds[bucket] = second; offsets[bucket] = delta; }
        else offsets[bucket] = Math.Min(offsets[bucket], delta);
        var best = delta;
        for (var i = 0; i < seconds.Length; i++)
            if (seconds[i] <= second && seconds[i] > second - seconds.Length) best = Math.Min(best, offsets[i]);
        // A rolling offset also tolerates independent monotonic clock drift during long games.
        DelayMs = (delta - best) / 1000.0 + Stopwatch.GetElapsedTime(received, now).TotalMilliseconds;
        if (DelayMs > InputPacket.MaxAgeMs) return false;
        sample = stamp;
        return true;
    }
}
