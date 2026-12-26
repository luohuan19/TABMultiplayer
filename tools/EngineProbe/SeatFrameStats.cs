using System;
using System.Diagnostics;
using System.Globalization;

namespace TABMP.MP;

// One sample per outer frame, on the game thread. Keep the breakdown of
// the SAME interval as the peak, not a sum of unrelated per-phase peaks.
internal sealed class SeatFrameStats
{
    internal enum Part { Join, Physics, Deferred, Orders, Draw, LogicWait, Capture, Restore }

    // The interval runs from one seat budget check to the next, crossing
    // OnRender's return and the next invocation. These are the previously
    // unmeasured spans. Neither an interval nor a phase implies a cause.
    internal enum Phase { None, BeforeDraw, Finish, Between, Start, Camera, Setup, Input }

    internal struct Spans
    {
        internal Phase Current;
        long since;
        internal double BeforeDraw, Finish, Between, Start, Camera, Setup, Input;
        internal int Windows, Inputs;

        internal void Mark(Phase phase, long now)
        {
            double ms = (now - since) * 1000.0 / Stopwatch.Frequency;
            switch (Current)
            {
                case Phase.BeforeDraw: BeforeDraw += ms; break;
                case Phase.Finish: Finish += ms; break;
                case Phase.Between: Between += ms; Windows++; break;
                case Phase.Start: Start += ms; break;
                case Phase.Camera: Camera += ms; break;
                case Phase.Setup: Setup += ms; break;
                case Phase.Input: Input += ms; Inputs++; break;
            }
            since = now;
            Current = phase;
        }

        internal string Text() => FormattableString.Invariant(
            $"preDrawMs={BeforeDraw:F1} finishMs={Finish:F1} betweenMs={Between:F1} startMs={Start:F1} cameraMs={Camera:F1} setupMs={Setup:F1} inputMs={Input:F1} loops={Windows} inputs={Inputs}");
    }

    // The engine can also wait from a worker or from the driver's catch-up
    // loop. Only measure view calls made between desktop driver invocations.
    [ThreadStatic] static SeatFrameStats viewing;
    long sceneStart;
    internal static Phase Mark(Phase phase)
    {
        if (viewing == null) return Phase.None;
        var previous = viewing.frame.View.Current;
        viewing.frame.View.Mark(phase, Stopwatch.GetTimestamp());
        return previous;
    }

    internal static void ObserveFocus(bool focused)
    {
        if (viewing == null) return;
        viewing.frame.HasFocusSample = true;
        if (!focused) viewing.frame.Unfocused = true;
    }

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
            if (part == Part.Draw || part == Part.LogicWait || part == Part.Capture)
                owner.frame.View.Mark(Phase.None, start);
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
                case Part.LogicWait:
                    owner.frame.LogicWait += ms;
                    owner.frame.Waits++;
                    owner.frame.View.Mark(Phase.Camera, end);
                    break;
                case Part.Draw:
                    owner.frame.Draw += ms;
                    owner.frame.Draws++;
                    owner.frame.View.Mark(Phase.Finish, end);
                    break;
                case Part.Capture: owner.frame.Smooth += ms; owner.sceneStart = end; break;
                case Part.Restore:
                    owner.frame.Smooth += ms;
                    owner.frame.View.Mark(Phase.Setup, end);
                    break;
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
        internal Spans View;
        internal bool HasFocusSample, Unfocused, Miss;
        internal string Focus => Unfocused ? "off" : HasFocusSample ? "on" : "unknown";

        internal string Detail() => FormattableString.Invariant(
            $"tick={Tick} queue={Before}->{After} steps={Steps} orders={Commands} driverMs={Driver:F1} joinMs={Join:F1} physicsMs={Physics:F1} deferredMs={Deferred:F1} ordersMs={Orders:F1} overlayMs={Overlay:F1} outsideMs={Math.Max(0, Gap - Driver - Overlay):F1} drawMs={Draw:F1} logicWaitMs={LogicWait:F1} smoothMs={Smooth:F1} sceneMs={Scene:F1} limitMs={Limit:F1} gc={Gen0}/{Gen1}/{Gen2} focus={Focus} emptyDue={Miss} {View.Text()}");
    }

    Interval frame, totals;
    int samples, misses, totalMisses, unfocusedLong;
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
        Mark(Phase.BeforeDraw);
    }
    internal void Limited(double ms) => frame.Limit += ms;
    internal void Stop()
    {
        if (viewing == this) viewing = null;
        start = -1;
    }
    internal void Took(int commands) { frame.Steps++; frame.Commands += commands; }
    internal void Missed() => frame.Miss = true;

    internal void Begin(double now, long nextTick, int queued)
    {
        Mark(Phase.None);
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
            if (frame.Miss) { misses++; totalMisses++; }
            if (frame.Unfocused && frame.Gap > 50) unfocusedLong++;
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
        misses = 0;
        totals = default;
    }

    internal string ViewAverages()
    {
        int n = Math.Max(samples, 1);
        return FormattableString.Invariant(
            $"drawAvgMs={totals.Draw / n:F2} logicWaitAvgMs={totals.LogicWait / n:F2} smoothAvgMs={totals.Smooth / n:F2} sceneAvgMs={totals.Scene / n:F2} limitAvgMs={totals.Limit / n:F2} calls={totals.Draws}/{totals.Waits}/{samples} emptyDueFrames={misses}");
    }

    internal string Summary() => string.Format(CultureInfo.InvariantCulture,
        "SEAT SUMMARY frames={0} maxFrameMs={1:F1} over50ms={2} over100ms={3} over250ms={4} {5} emptyDueFrames={6} unfocusedOver50={7}",
        Count, Worst.Gap, Total50, Total100, Total250, Worst.Detail(), totalMisses, unfocusedLong);
}
