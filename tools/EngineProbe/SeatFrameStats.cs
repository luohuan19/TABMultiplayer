using System;
using System.Diagnostics;
using System.Globalization;

namespace TABMP.MP;

// One sample per outer frame, on the game thread. Keep the breakdown of
// the SAME interval as the peak, not a sum of unrelated per-phase peaks.
internal sealed class SeatFrameStats
{
    internal enum Part { Join, Physics, Deferred, Orders, Draw, LogicWait, Capture, Restore }

    // The engine can also wait from a worker or from the driver's catch-up
    // loop. Only measure view calls made between desktop driver invocations.
    [ThreadStatic] static SeatFrameStats viewing;
    long sceneStart;
    internal static Timer TimeView(Part part) =>
        viewing == null ? default : new Timer(viewing, part);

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
            if (part == Part.Restore && owner.sceneStart != 0)
            {
                owner.frame.Scene += (start - owner.sceneStart) * 1000.0 / Stopwatch.Frequency;
                owner.sceneStart = 0;
            }
        }

        public void Dispose()
        {
            if (owner == null) return;
            long end = Stopwatch.GetTimestamp();
            double ms = (end - start) * 1000.0 / Stopwatch.Frequency;
            switch (part)
            {
                case Part.Join: owner.frame.Join += ms; break;
                case Part.Physics: owner.frame.Physics += ms; break;
                case Part.Deferred: owner.frame.Deferred += ms; break;
                case Part.Orders: owner.frame.Orders += ms; break;
                case Part.LogicWait: owner.frame.LogicWait += ms; owner.frame.Waits++; break;
                case Part.Draw: owner.frame.Draw += ms; owner.frame.Draws++; break;
                case Part.Capture: owner.frame.Smooth += ms; owner.sceneStart = end; break;
                case Part.Restore: owner.frame.Smooth += ms; break;
            }
        }
    }

    internal struct Interval
    {
        internal long Tick;
        internal int Before, After, Steps, Commands, Gen0, Gen1, Gen2;
        internal double Gap, Driver, Overlay, Join, Physics, Deferred, Orders;
        internal double Draw, LogicWait, Smooth, Scene, Limit;
        internal int Draws, Waits;

        internal string Detail() => FormattableString.Invariant(
            $"tick={Tick} queue={Before}->{After} steps={Steps} orders={Commands} driverMs={Driver:F1} joinMs={Join:F1} physicsMs={Physics:F1} deferredMs={Deferred:F1} ordersMs={Orders:F1} overlayMs={Overlay:F1} outsideMs={Math.Max(0, Gap - Driver - Overlay):F1} drawMs={Draw:F1} logicWaitMs={LogicWait:F1} smoothMs={Smooth:F1} sceneMs={Scene:F1} limitMs={Limit:F1} gc={Gen0}/{Gen1}/{Gen2}");
    }

    Interval frame, totals;
    int samples;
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
    internal void EndOverlay(double now)
    {
        if (start < 0) return;
        frame.Overlay = Math.Max(0, Elapsed(now) - frame.Driver);
        viewing = this;
    }
    internal void Limited(double ms) => frame.Limit += ms;
    internal void Stop()
    {
        if (viewing == this) viewing = null;
        start = -1;
    }
    internal void Took(int commands) { frame.Steps++; frame.Commands += commands; }

    internal void Begin(double now, long nextTick, int queued)
    {
        viewing = null;
        sceneStart = 0;
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        if (start >= 0)
        {
            frame.Gap = now - start;
            frame.After = queued;
            frame.Gen0 = gen0 - frame.Gen0;
            frame.Gen1 = gen1 - frame.Gen1;
            frame.Gen2 = gen2 - frame.Gen2;
            Count++;
            samples++;
            totals.Draw += frame.Draw;
            totals.Draws += frame.Draws;
            totals.LogicWait += frame.LogicWait;
            totals.Waits += frame.Waits;
            totals.Smooth += frame.Smooth;
            totals.Scene += frame.Scene;
            totals.Limit += frame.Limit;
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
        samples = 0;
        totals = default;
    }

    internal string ViewAverages()
    {
        int n = Math.Max(samples, 1);
        return FormattableString.Invariant(
            $"drawAvgMs={totals.Draw / n:F2} logicWaitAvgMs={totals.LogicWait / n:F2} smoothAvgMs={totals.Smooth / n:F2} sceneAvgMs={totals.Scene / n:F2} limitAvgMs={totals.Limit / n:F2} calls={totals.Draws}/{totals.Waits}/{samples}");
    }

    internal string Summary() => string.Format(CultureInfo.InvariantCulture,
        "SEAT SUMMARY frames={0} maxFrameMs={1:F1} over50ms={2} over100ms={3} over250ms={4} {5}",
        Count, Worst.Gap, Total50, Total100, Total250, Worst.Detail());
}
