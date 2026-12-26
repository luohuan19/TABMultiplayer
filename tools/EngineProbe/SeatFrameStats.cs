using System;
using System.Diagnostics;
using System.Globalization;

namespace TABMP.MP;

// One sample per outer frame, on the game thread. Keep the breakdown of
// the SAME interval as the peak, not a sum of unrelated per-phase peaks.
internal sealed class SeatFrameStats
{
    internal enum Part { Join, Physics, Deferred, Orders }

    internal readonly struct Timer : IDisposable
    {
        readonly SeatFrameStats owner;
        readonly Part part;
        readonly long start;

        internal Timer(SeatFrameStats owner, Part part)
        {
            this.owner = owner;
            this.part = part;
            start = Stopwatch.GetTimestamp();
        }

        public void Dispose()
        {
            if (owner == null) return;
            double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            switch (part)
            {
                case Part.Join: owner.frame.Join += ms; break;
                case Part.Physics: owner.frame.Physics += ms; break;
                case Part.Deferred: owner.frame.Deferred += ms; break;
                case Part.Orders: owner.frame.Orders += ms; break;
            }
        }
    }

    internal struct Interval
    {
        internal long Tick;
        internal int Before, After, Steps, Commands, Gen0, Gen1, Gen2;
        internal double Gap, Driver, Overlay, Join, Physics, Deferred, Orders;

        internal string Detail() => FormattableString.Invariant(
            $"tick={Tick} queue={Before}->{After} steps={Steps} orders={Commands} driverMs={Driver:F1} joinMs={Join:F1} physicsMs={Physics:F1} deferredMs={Deferred:F1} ordersMs={Orders:F1} overlayMs={Overlay:F1} outsideMs={Math.Max(0, Gap - Driver - Overlay):F1} gc={Gen0}/{Gen1}/{Gen2}");
    }

    Interval frame;
    double start = -1;
    internal Interval Peak { get; private set; }
    internal Interval Worst { get; private set; }
    internal int Over50 { get; private set; }
    internal int Total50 { get; private set; }
    internal int Total100 { get; private set; }
    internal int Total250 { get; private set; }
    internal int Count { get; private set; }

    internal Timer Measure(Part part) => start < 0 ? default : new Timer(this, part);
    internal double Elapsed(double now) => start < 0 ? 0 : now - start;
    internal void EndDriver(double now) => frame.Driver = Elapsed(now);
    internal void EndOverlay(double now) => frame.Overlay = Math.Max(0, Elapsed(now) - frame.Driver);
    internal void Took(int commands) { frame.Steps++; frame.Commands += commands; }

    internal void Begin(double now, long nextTick, int queued)
    {
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        if (start >= 0)
        {
            frame.Gap = now - start;
            frame.After = queued;
            frame.Gen0 = gen0 - frame.Gen0;
            frame.Gen1 = gen1 - frame.Gen1;
            frame.Gen2 = gen2 - frame.Gen2;
            Count++;
            if (frame.Gap > 50) { Over50++; Total50++; }
            if (frame.Gap > 100) Total100++;
            if (frame.Gap > 250) Total250++;
            if (frame.Gap > Peak.Gap) Peak = frame;
            if (frame.Gap > Worst.Gap) Worst = frame;
        }
        start = now;
        frame = new Interval { Tick = nextTick, Before = queued, Gen0 = gen0, Gen1 = gen1, Gen2 = gen2 };
    }

    internal void ResetWindow()
    {
        Peak = default;
        Over50 = 0;
    }

    internal string Summary() => string.Format(CultureInfo.InvariantCulture,
        "SEAT SUMMARY frames={0} maxFrameMs={1:F1} over50ms={2} over100ms={3} over250ms={4} {5}",
        Count, Worst.Gap, Total50, Total100, Total250, Worst.Detail());
}
