using System;
using System.Diagnostics;
using System.Globalization;

namespace TABMP.MP;

// One sample per outer frame, on the game thread. Keep the breakdown of
// the SAME interval as the peak, not a sum of unrelated per-phase peaks.
internal sealed class SeatFrameStats
{
    internal enum Part { Join, Physics, Deferred, Orders, Draw, LogicWait, Capture, Restore,
        NativeCheck, NativeRead, NativePresent, NativeHud }

    // The interval runs from one seat budget check to the next, crossing
    // OnRender's return and the next invocation. These are the previously
    // unmeasured spans. Neither an interval nor a phase implies a cause.
    internal enum Phase { None, BeforeDraw, Finish, Between, Start, Camera, Setup, Input }

    internal struct Spans
    {
        internal Phase Current;
        long since;
        internal double BeforeDraw, Finish, Between, Start, Camera, Setup, Input;
        internal int Windows, Inputs, ExtraInputs, RenderStarts;

        internal void Mark(Phase phase, long now)
        {
            double ms = (now - since) * 1000.0 / Stopwatch.Frequency;
            switch (Current)
            {
                case Phase.BeforeDraw: BeforeDraw += ms; break;
                case Phase.Finish: Finish += ms; break;
                case Phase.Between:
                    // "loops" counts segments of time outside OnRender. Mouse
                    // and key events can split a single gap into many segments.
                    Between += ms;
                    Windows++;
                    if (phase == Phase.Input) ExtraInputs++;
                    break;
                case Phase.Start: Start += ms; break;
                case Phase.Camera: Camera += ms; break;
                case Phase.Setup: Setup += ms; break;
                case Phase.Input: Input += ms; Inputs++; break;
            }
            since = now;
            Current = phase;
        }

        internal string Text() => FormattableString.Invariant(
            $"preDrawMs={BeforeDraw:F1} finishMs={Finish:F1} betweenMs={Between:F1} startMs={Start:F1} cameraMs={Camera:F1} setupMs={Setup:F1} inputMs={Input:F1} loops={Windows} inputs={Inputs} extraInputs={ExtraInputs} renderStarts={RenderStarts}");
    }

    // The engine can also wait from a worker or from the driver's catch-up
    // loop. Only measure view calls made between desktop driver invocations.
    [ThreadStatic] static SeatFrameStats viewing;
    long sceneStart;
    internal static bool BetweenRenders => viewing != null && viewing.frame.View.Current == Phase.Between;

    // Begin() and view timers can also end a gap. Count actual render
    // entries only, independent of how many times the phase changed.
    internal static void RenderStarted()
    {
        if (viewing == null) return;
        viewing.frame.View.RenderStarts++;
        Mark(Phase.None);
    }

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
                case Part.NativeCheck: owner.frame.Native.Check += ms; break;
                case Part.NativeRead: owner.frame.Native.Read += ms; break;
                case Part.NativePresent: owner.frame.Native.Present += ms; break;
                case Part.NativeHud: owner.frame.Native.Hud += ms; break;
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

    internal struct NativeParts
    {
        internal double Check, Read, Present, Hud;
        internal long Poses, Models, World;
        internal int Changed, Moving, Draws;
        internal bool Interrupted;

        // Changed counts all records applied in one desktop interval. The
        // interpolator sees at most Moving actors after an individual update.
        internal void Add(in NativeParts value)
        {
            Check += value.Check;
            Read += value.Read;
            Present += value.Present;
            Hud += value.Hud;
            Poses += value.Poses;
            Models += value.Models;
            World += value.World;
            Changed = Math.Max(Changed, value.Changed);
            Moving = Math.Max(Moving, value.Moving);
        }

        internal string Detail() => Draws == 0 ? "" : FormattableString.Invariant(
            $" nativeCheckMs={Check:F2} nativeReadMs={Read:F2} nativePresentMs={Present:F2} nativeHudMs={Hud:F2} nativeChanged={Changed} nativeMoving={Moving}");
    }

    internal struct Interval
    {
        internal long Tick;
        internal int Before, After, Steps, Commands, Gen0, Gen1, Gen2;
        internal double Gap, Driver, Overlay, Join, Physics, Deferred, Orders;
        internal double Draw, LogicWait, Smooth, Scene, Limit;
        internal int Draws, Waits;
        internal Spans View;
        internal NativeParts Native;
        internal bool HasFocusSample, Unfocused, Miss;
        internal string Focus => Unfocused ? "off" : HasFocusSample ? "on" : "unknown";

        internal string Detail() => FormattableString.Invariant(
            $"tick={Tick} queue={Before}->{After} steps={Steps} orders={Commands} driverMs={Driver:F1} joinMs={Join:F1} physicsMs={Physics:F1} deferredMs={Deferred:F1} ordersMs={Orders:F1} overlayMs={Overlay:F1} outsideMs={Math.Max(0, Gap - Driver - Overlay):F1} drawMs={Draw:F1} logicWaitMs={LogicWait:F1} smoothMs={Smooth:F1} sceneMs={Scene:F1} limitMs={Limit:F1} gc={Gen0}/{Gen1}/{Gen2} focus={Focus} emptyDue={Miss} {View.Text()}") + Native.Detail();
    }

    // Keep the legacy segment count separate from actual render starts and
    // extra input polls. The busiest gap may be shorter than the longest.
    struct LoopStats
    {
        int over33, multiLoopFrames, maxLoops;
        long loops, inputs, extraInputs, renderStarts;

        internal void Add(in Interval sample)
        {
            int count = sample.View.Windows;
            loops += count;
            inputs += sample.View.Inputs;
            extraInputs += sample.View.ExtraInputs;
            renderStarts += sample.View.RenderStarts;
            if (count > 1) multiLoopFrames++;
            if (count > maxLoops) maxLoops = count;
            if (sample.Gap > 33) over33++;
        }

        internal string Text(int peakLoops) => FormattableString.Invariant(
            $"over33ms={over33} multiLoopFrames={multiLoopFrames} totalLoops={loops} totalInputs={inputs} maxLoops={maxLoops} peakLoops={peakLoops} totalExtraInputs={extraInputs} totalRenderStarts={renderStarts}");
    }

    Interval frame, totals;
    LoopStats windowLoops, sessionLoops;
    // Nearest 0.1 ms. Only the last interval of a two-second display window
    // can exceed 2000 ms, so use the actual peak for that rank.
    readonly int[] frameTimes = new int[20001];
    int samples, misses, totalMisses, unfocusedLong;
    int activeIntervals, maxSteps, maxQueue;
    bool previousPlaying;
    double lowestFps = double.PositiveInfinity;
    string slowWindow;
    double highestRtt = -1;
    string peakNetworkWindow;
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

    // Called only for successful draws of the current scene. Keep the
    // boundary across ResetWindow so that an interruption spanning a
    // reporting boundary cannot masquerade as a slow foreground interval.
    internal void NativeDrawn(bool playing, bool interrupted)
    {
        if (!playing || !previousPlaying || interrupted) frame.Native.Interrupted = true;
        previousPlaying = playing;
        frame.Native.Draws++;
    }

    internal void InterruptNative() => frame.Native.Interrupted = true;

    internal void NativeApplied(long poses, long models, long world, int changed, int moving)
    {
        if (start < 0) return;
        frame.Native.Poses += poses;
        frame.Native.Models += models;
        frame.Native.World += world;
        frame.Native.Changed += changed;
        frame.Native.Moving = Math.Max(frame.Native.Moving, moving);
    }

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
            if (frame.Gap >= 0 && frame.Gap <= 2000)
                frameTimes[(int)(frame.Gap * 10 + 0.5)]++;
            if (frame.Miss) { misses++; totalMisses++; }
            if (frame.Unfocused && frame.Gap > 50) unfocusedLong++;
            windowLoops.Add(in frame);
            sessionLoops.Add(in frame);
            totals.Gap += frame.Gap;
            totals.Driver += frame.Driver;
            totals.Join += frame.Join;
            totals.Physics += frame.Physics;
            totals.Deferred += frame.Deferred;
            totals.Orders += frame.Orders;
            totals.Commands += frame.Commands;
            if (frame.Native.Draws != 0)
            {
                if (!frame.Unfocused && !frame.Native.Interrupted) activeIntervals++;
                totals.Native.Add(in frame.Native);
                maxSteps = Math.Max(maxSteps, frame.Steps);
                maxQueue = Math.Max(maxQueue, Math.Max(frame.Before, queued));
            }
            totals.Overlay += frame.Overlay;
            totals.View.BeforeDraw += frame.View.BeforeDraw;
            totals.View.Finish += frame.View.Finish;
            totals.View.Between += frame.View.Between;
            totals.View.Start += frame.View.Start;
            totals.View.Camera += frame.View.Camera;
            totals.View.Setup += frame.View.Setup;
            totals.View.Input += frame.View.Input;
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
        Array.Clear(frameTimes, 0, frameTimes.Length);
        samples = 0;
        activeIntervals = maxSteps = maxQueue = 0;
        misses = 0;
        totals = default;
        windowLoops = default;
    }

    double FrameAtRank(int rank)
    {
        for (int i = 0; i < frameTimes.Length; i++)
            if ((rank -= frameTimes[i]) <= 0) return i / 10.0;
        return Peak.Gap;
    }

    internal string ViewAverages()
    {
        int n = Math.Max(samples, 1);
        double p95 = FrameAtRank(samples - samples / 20);
        double p99 = FrameAtRank(samples - samples / 100);
        // Average over all completed intervals, including those without a
        // command or draw. Join, physics, deferred and orders are within driver.
        return FormattableString.Invariant(
            $"drawAvgMs={totals.Draw / n:F2} logicWaitAvgMs={totals.LogicWait / n:F2} smoothAvgMs={totals.Smooth / n:F2} sceneAvgMs={totals.Scene / n:F2} limitAvgMs={totals.Limit / n:F2} calls={totals.Draws}/{totals.Waits}/{samples} emptyDueFrames={misses} ") +
            FormattableString.Invariant(
            $"driverAvgMs={totals.Driver / n:F2} joinAvgMs={totals.Join / n:F2} physicsAvgMs={totals.Physics / n:F2} deferredAvgMs={totals.Deferred / n:F2} ordersAvgMs={totals.Orders / n:F2} totalOrders={totals.Commands} overlayAvgMs={totals.Overlay / n:F2} ") +
            FormattableString.Invariant(
            $"preDrawAvgMs={totals.View.BeforeDraw / n:F2} finishAvgMs={totals.View.Finish / n:F2} betweenAvgMs={totals.View.Between / n:F2} startAvgMs={totals.View.Start / n:F2} cameraAvgMs={totals.View.Camera / n:F2} setupAvgMs={totals.View.Setup / n:F2} inputAvgMs={totals.View.Input / n:F2} ") +
            windowLoops.Text(Peak.View.Windows) +
            FormattableString.Invariant($" p95FrameMs={p95:F1} p99FrameMs={p99:F1}");
    }

    // Keep the complete window containing the highest echo, even after its
    // original log line rotates out of the launcher's bounded tail.
    internal string NetworkWindow(double peak, double receiveGap, int buffered)
    {
        if (peak > highestRtt)
        {
            highestRtt = peak;
            peakNetworkWindow = FormattableString.Invariant($" sessionRttPeak={peak:F1}/{receiveGap:F1}/{buffered}");
        }
        return FormattableString.Invariant($" rttPeakMs={peak:F1}") + peakNetworkWindow;
    }

    // The two-second threshold is checked on the next render. A stall can
    // make one window much longer. Retain the elapsed time and median with
    // that window, even after the original line leaves the log tail.
    internal string NativeWindow(double fps, double tps, double rtt, int limit, bool smooth)
    {
        bool eligible = samples > 0 && activeIntervals == samples && fps > 0 && tps > 0;
        int n = Math.Max(samples, 1);
        double scale = 1000.0 / Stopwatch.Frequency / n;
        ref NativeParts p = ref totals.Native;
        if (eligible && fps < lowestFps)
        {
            lowestFps = fps;
            double p50 = FrameAtRank((n + 1) / 2), p95 = FrameAtRank(n - n / 20), p99 = FrameAtRank(n - n / 100);
            slowWindow = FormattableString.Invariant(
                $" fgLow={fps:F1}/{tps:F1}/{rtt:F1}/{limit}/{(smooth ? 1 : 0)} fgWindow={totals.Gap:F1}/{n}/{p50:F1} fgFrame={p95:F1}/{p99:F1}/{Peak.Gap:F1}/{Over50}") +
                FormattableString.Invariant(
                $" fgWork={totals.Driver/n:F2}/{totals.Orders/n:F2}/{p.Check/n:F2}/{p.Read/n:F2}/{p.Present/n:F2}/{p.Hud/n:F2} fgRead={p.Poses*scale:F2}/{p.Models*scale:F2}/{p.World*scale:F2}") +
                FormattableString.Invariant(
                $" fgView={totals.Draw/n:F2}/{totals.View.BeforeDraw/n:F2}/{totals.Scene/n:F2}/{totals.View.Between/n:F2}/{totals.View.Input/n:F2}/{totals.Overlay/n:F2}/{totals.Limit/n:F2}/{totals.LogicWait/n:F2}/{totals.View.Camera/n:F2}") +
                FormattableString.Invariant(
                $" fgLoad={totals.Commands}/{maxSteps}/{maxQueue}/{p.Changed}/{p.Moving}");
        }
        return FormattableString.Invariant(
            $" nativeActive={(eligible ? 1 : 0)} nativeWindowMs={totals.Gap:F1} nativeCheckAvgMs={p.Check/n:F2} nativeReadAvgMs={p.Read/n:F2} nativePoseAvgMs={p.Poses*scale:F2} nativeModelAvgMs={p.Models*scale:F2} nativeWorldAvgMs={p.World*scale:F2} nativePresentAvgMs={p.Present/n:F2} nativeHudAvgMs={p.Hud/n:F2} nativeMaxChanged={p.Changed} nativeMaxMoving={p.Moving} nativeMaxSteps={maxSteps}") + slowWindow;
    }

    internal string Summary() => string.Format(CultureInfo.InvariantCulture,
        "SEAT SUMMARY frames={0} maxFrameMs={1:F1} over50ms={2} over100ms={3} over250ms={4} {5} emptyDueFrames={6} unfocusedOver50={7} {8}",
        Count, Worst.Gap, Total50, Total100, Total250, Worst.Detail(), totalMisses, unfocusedLong, sessionLoops.Text(Worst.View.Windows));
}
