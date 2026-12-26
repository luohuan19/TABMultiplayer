using System;

namespace TABMP.MP;

// Offline, single-consumer display state. Never retain a pooled snapshot or
// expose a display position to the simulation. Matching is done once per
// update, so sampling at the monitor rate is a linear pass with no lookups.
internal sealed class ViewPoses
{
    internal readonly struct Point
    {
        internal readonly ulong Id;
        internal readonly int Type;
        internal readonly float X, Y;
        internal Point(ulong id, int type, float x, float y) =>
            (Id, Type, X, Y) = (id, type, x, y);
    }

    struct Motion
    {
        internal Point Target;
        internal float StartX, StartY;
    }

    Motion[] current = Array.Empty<Motion>(), next = Array.Empty<Motion>();
    Point[] display = Array.Empty<Point>();
    int count;
    long tick = -1;

    internal void Accept(ViewDelta.Reader view)
    {
        if (view.Tick <= tick) throw new InvalidOperationException("Expected a newer decoded view");
        // Growth in small steps (training, swarms) must not allocate a
        // full-world buffer each tick. Both outputs are overwritten in full.
        if (display.Length < view.Count)
            display = new Point[Math.Max(view.Count, display.Length * 2)];
        if (next.Length < view.Count) next = new Motion[display.Length];
        bool continuous = tick >= 0 && !view.IsKeyframe && view.Tick == tick + 1;
        int source = 0;
        for (int i = 0; i < view.Count; ++i)
        {
            ref readonly var row = ref view.Rows[i];
            float x = BitConverter.UInt32BitsToSingle(row.X);
            float y = BitConverter.UInt32BitsToSingle(row.Y);
            ref Motion motion = ref next[i];
            motion.Target = new Point(row.Id, row.Type, x, y);
            motion.StartX = x;
            motion.StartY = y;
            if (!continuous) continue;
            while (source < count && current[source].Target.Id < row.Id) ++source;
            if (source == count || current[source].Target.Id != row.Id) continue;
            var before = current[source++].Target;
            if (before.Type != row.Type) continue;
            motion.StartX = before.X;
            motion.StartY = before.Y;
        }
        (current, next) = (next, current);
        tick = view.Tick;
        count = view.Count;
    }

    // Borrowed only until the next Sample or Accept. The caller supplies the
    // display clock. Holding at 1 prevents drift when the next update is late.
    internal ReadOnlySpan<Point> Sample(double fraction)
    {
        if (!double.IsFinite(fraction)) throw new ArgumentOutOfRangeException(nameof(fraction));
        for (int i = 0; i < count; ++i)
        {
            ref readonly Motion m = ref current[i];
            var to = m.Target;
            display[i] = fraction >= 1 ? to :
                fraction <= 0 ? new Point(to.Id, to.Type, m.StartX, m.StartY) :
                new Point(to.Id, to.Type,
                    (float)(m.StartX + ((double)to.X - m.StartX) * fraction),
                    (float)(m.StartY + ((double)to.Y - m.StartY) * fraction));
        }
        return display.AsSpan(0, count);
    }
}
