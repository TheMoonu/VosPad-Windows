using System.Diagnostics;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("PadCraft.Tests")]

namespace PadCraft.Core;

// BLE can deliver both edges in one radio event, between two game polls.
internal sealed class BluetoothButtons
{
    private static readonly long HoldTicks = (Stopwatch.Frequency * 17 + 999) / 1000;
    private readonly long[] until = new long[16];
    internal ushort Output { get; private set; }

    internal ushort Apply(ushort previous, ushort buttons, ushort missed, ReadOnlySpan<ushort> ages, long now, out ushort started)
    {
        // A physical direction wins over a reconstructed tap in the opposite direction.
        missed &= (ushort)~Opposite(buttons);
        var cancel = Opposite((ushort)(buttons | missed));
        started = (ushort)(((buttons & ~previous) | missed) & ~cancel);
        for (var i = 0; i < until.Length; i++)
        {
            var bit = (ushort)(1 << i);
            // A forced neutral invalidates every press age. The client also invalidates
            // the affected D-pad ages when opposing directions cancel.
            if (ages[i] == ushort.MaxValue || (cancel & bit) != 0)
            {
                until[i] = 0;
                started &= (ushort)~bit;
            }
        }
        return Output = (ushort)(Read(buttons, now) | started);
    }

    // Start the hold after the virtual driver actually accepted the press.
    internal void Commit(ushort started, long now)
    {
        for (var i = 0; started != 0; i++, started >>= 1)
            if ((started & 1) != 0) until[i] = now + HoldTicks;
    }

    internal bool Expire(ushort buttons, long now)
    {
        if (Output == buttons) return false;
        var next = Read(buttons, now);
        if (next == Output) return false;
        Output = next;
        return true;
    }

    internal void Clear()
    {
        Array.Clear(until);
        Output = 0;
    }

    private ushort Read(ushort buttons, long now)
    {
        var result = (ushort)(buttons & ~Opposite(buttons));
        for (var i = 0; i < until.Length; i++)
            if (until[i] > now) result |= (ushort)(1 << i);
        return result;
    }

    private static ushort Opposite(ushort buttons) =>
        (ushort)(((buttons & 0b0101) << 1) | ((buttons & 0b1010) >> 1));
}
