using System;
using System.Diagnostics;
using TABMP.MP;

internal static class SeatFrameTests
{
    static void FramePercentiles()
    {
        var stats = new SeatFrameStats();
        double now = 5000;
        stats.Begin(now, 0, 0);
        void Gap(double ms) => stats.Begin(now += ms, 0, 0);
        void Expect(string pair)
        {
            if (!stats.ViewAverages().Contains(pair))
                throw new Exception("Unexpected frame-time percentiles: " + stats.ViewAverages());
        }

        Expect("p95FrameMs=0.0 p99FrameMs=0.0");
        Gap(120.12);
        Gap(33.31);
        for (int i = 0; i < 4; i++) Gap(16.67);
        for (int i = 0; i < 94; i++) Gap(10);
        // Nearest ranks 95 and 99, independent of insertion order.
        Expect("p95FrameMs=16.7 p99FrameMs=33.3");
        Gap(2150);
        // With 101 intervals the ranks round up to 96 and 100.
        Expect("p95FrameMs=16.7 p99FrameMs=120.1");
        stats.ResetWindow();
        Expect("p95FrameMs=0.0 p99FrameMs=0.0");
        Gap(2000);
        Expect("p95FrameMs=2000.0 p99FrameMs=2000.0");
        stats.ResetWindow();
        Gap(2834.5);
        Expect("p95FrameMs=2834.5 p99FrameMs=2834.5");
        stats.Stop();
    }

    static void LongRenderGap()
    {
        var spans = new SeatFrameStats.Spans();
        long ms = Stopwatch.Frequency / 1000;
        spans.Mark(SeatFrameStats.Phase.BeforeDraw, 0);
        spans.Mark(SeatFrameStats.Phase.None, 2 * ms);
        spans.Mark(SeatFrameStats.Phase.Finish, 5 * ms);
        spans.Mark(SeatFrameStats.Phase.Input, 7 * ms);
        spans.Mark(SeatFrameStats.Phase.Finish, 8 * ms);
        spans.Mark(SeatFrameStats.Phase.Between, 9 * ms);
        spans.Mark(SeatFrameStats.Phase.None, 1509 * ms);
        spans.Mark(SeatFrameStats.Phase.Start, 1512 * ms);
        spans.Mark(SeatFrameStats.Phase.Input, 1513 * ms);
        spans.Mark(SeatFrameStats.Phase.Start, 1515 * ms);
        spans.Mark(SeatFrameStats.Phase.None, 1517 * ms);
        double scale = 1000.0 * ms / Stopwatch.Frequency;
        // Phase transitions alone never signal an actual OnRender entry.
        // InputBetweenRenders exercises the explicit RenderStarted hook.
        if (spans.Windows != 1 || spans.Inputs != 2 || spans.ExtraInputs != 0 || spans.RenderStarts != 0 ||
            Math.Abs(spans.Between - 1500 * scale) > .001 ||
            Math.Abs(spans.Finish - 3 * scale) > .001 ||
            Math.Abs(spans.Input - 3 * scale) > .001 ||
            Math.Abs(spans.Start - 3 * scale) > .001)
            throw new Exception("Input, limiter or platform time counted in the wrong interval");

        var stats = new SeatFrameStats();
        stats.Begin(5000, 1297, 2);
        stats.Took(0);
        stats.EndDriver(5004);
        stats.EndOverlay(5004);
        SeatFrameStats.ObserveFocus(false);
        SeatFrameStats.ObserveFocus(true);
        stats.Begin(6517, 1298, 46);
        stats.Missed();
        stats.Missed();
        stats.EndDriver(6518);
        stats.EndOverlay(6518);
        SeatFrameStats.ObserveFocus(true);
        stats.Begin(6530, 1298, 1);
        if (!stats.Summary().Contains("focus=off emptyDue=False") ||
            !stats.Summary().Contains("emptyDueFrames=1 unfocusedOver50=1") ||
            !stats.ViewAverages().Contains("emptyDueFrames=1"))
            throw new Exception("Attributed a later packet miss to an earlier display stall");
        stats.ResetWindow();
        if (!stats.ViewAverages().Contains("emptyDueFrames=0")) throw new Exception("Stale empty polls");
        stats.Stop();
    }

    static void InputBetweenRenders()
    {
        var stats = new SeatFrameStats();
        void Poll()
        {
            var previous = SeatFrameStats.Mark(SeatFrameStats.Phase.Input);
            if (SeatFrameStats.BetweenRenders) throw new Exception("Reentrant poll counted as a new event");
            SeatFrameStats.Mark(previous);
        }
        void RenderGap(int events)
        {
            // Regular end-of-frame poll, platform events, next OnRender
            // entry and regular start-of-frame poll.
            SeatFrameStats.Mark(SeatFrameStats.Phase.Finish);
            Poll();
            SeatFrameStats.Mark(SeatFrameStats.Phase.Between);
            for (int i = 0; i < events; i++)
            {
                if (!SeatFrameStats.BetweenRenders) throw new Exception("Lost the event phase after input");
                Poll();
            }
            SeatFrameStats.RenderStarted();
            if (SeatFrameStats.BetweenRenders) throw new Exception("Render start treated as platform input");
            SeatFrameStats.Mark(SeatFrameStats.Phase.Start);
            Poll();
        }

        if (SeatFrameStats.BetweenRenders) throw new Exception("Idle driver treated as a render gap");
        stats.Begin(0, 20, 1);
        stats.Took(3);
        using (stats.Measure(SeatFrameStats.Part.Orders)) { }
        stats.EndDriver(6);
        stats.EndOverlay(8);
        RenderGap(39);
        stats.Begin(140, 21, 4);
        // Exactly 33 ms doesn't count. Include this quiet interval in the
        // averages even though it contains no polls or commands.
        stats.Begin(173, 21, 5);
        var peak = stats.Peak;
        string averages = stats.ViewAverages();
        if (!peak.Detail().Contains("loops=40 inputs=41 extraInputs=39 renderStarts=1") ||
            !averages.Contains("over33ms=1 multiLoopFrames=1 totalLoops=40 totalInputs=41 maxLoops=40 peakLoops=40 totalExtraInputs=39 totalRenderStarts=1") ||
            !averages.Contains("driverAvgMs=3.00") || !averages.Contains("overlayAvgMs=1.00") ||
            !averages.Contains("totalOrders=3 ") ||
            !averages.Contains(FormattableString.Invariant($"betweenAvgMs={peak.View.Between / 2:F2} ")) ||
            !averages.Contains(FormattableString.Invariant($"inputAvgMs={peak.View.Input / 2:F2} ")) ||
            !averages.Contains(FormattableString.Invariant($"ordersAvgMs={peak.Orders / 2:F2} ")))
            throw new Exception("Extra input polls counted as separate renders or driver intervals");

        stats.ResetWindow();
        if (!stats.ViewAverages().Contains("over33ms=0 multiLoopFrames=0 totalLoops=0 totalInputs=0 maxLoops=0 peakLoops=0 totalExtraInputs=0 totalRenderStarts=0"))
            throw new Exception("Stale render or input counters");
        stats.EndDriver(174);
        stats.EndOverlay(174);
        RenderGap(0);
        stats.Begin(219, 22, 2);
        stats.EndDriver(220);
        stats.EndOverlay(220);
        RenderGap(41);
        stats.Begin(253, 23, 2);
        if (stats.Over50 != 0 ||
            !stats.ViewAverages().Contains("over33ms=2 multiLoopFrames=1 totalLoops=43 totalInputs=45 maxLoops=42 peakLoops=1 totalExtraInputs=41 totalRenderStarts=2") ||
            !stats.Summary().Contains("over33ms=3 multiLoopFrames=2 totalLoops=83 totalInputs=86 maxLoops=42 peakLoops=40 totalExtraInputs=80 totalRenderStarts=3"))
            throw new Exception("Conflated busiest input interval with longest frame or lost previous window");
        stats.ResetWindow();
        stats.EndDriver(254);
        stats.EndOverlay(254);
        SeatFrameStats.Mark(SeatFrameStats.Phase.Between);
        stats.Begin(260, 23, 1);
        if (!stats.ViewAverages().Contains("totalRenderStarts=0"))
            throw new Exception("Closing a sample counted as a render");
        stats.Stop();
    }

    static void NativeTimings()
    {
        var stats = new SeatFrameStats();
        double now = 0;
        stats.NativeDrawn(true, false);
        stats.Begin(now, 0, 0);
        void Frame(bool focused = true)
        {
            using (stats.Measure(SeatFrameStats.Part.NativeCheck)) { }
            using (stats.Measure(SeatFrameStats.Part.NativeRead)) { }
            using (stats.Measure(SeatFrameStats.Part.NativePresent)) { }
            using (stats.Measure(SeatFrameStats.Part.NativeHud)) { }
            stats.Took(2);
            stats.NativeApplied(100, 200, 300, 12, 16);
            stats.Took(1);
            stats.NativeApplied(200, 300, 400, 8, 20);
            stats.EndDriver(now + 3);
            stats.EndOverlay(now + 4);
            stats.NativeDrawn(true, false);
            SeatFrameStats.ObserveFocus(focused);
            stats.Begin(now += 20, 0, 4);
        }
        for (int i = 0; i < 128; i++) Frame();
        stats.ResetWindow();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) Frame();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        if (bytes != 0) throw new Exception("Native frame timers allocated " + bytes + " bytes");
        var peak = stats.Peak.Native;
        if (peak.Changed != 20 || peak.Moving != 20 || peak.Poses != 300 ||
            peak.Models != 500 || peak.World != 700 || peak.Check < 0 || peak.Read < 0 ||
            !stats.Peak.Detail().Contains("nativeChanged=20 nativeMoving=20"))
            throw new Exception("Lost native timings across a multi-tick desktop interval");
        string Active(double fps = 50) => stats.NativeWindow(fps, 30, 42.2, 0, true);
        var first = Active();
        if (!first.Contains("nativeActive=1 ") || !first.Contains("fgLow=50.0/30.0/42.2/0/1 ") ||
            !first.Contains("nativeWindowMs=2000.0 ") || !first.Contains("fgWindow=2000.0/100/20.0 ") ||
            !first.Contains("fgLoad=300/2/4/20/20"))
            throw new Exception("Incomplete foreground diagnostics: " + first);
        stats.ResetWindow();
        Frame(false);
        Frame();
        if (!Active(12).Contains("nativeActive=0 ") || !Active(12).Contains("fgLow=50.0/"))
            throw new Exception("Lost-focus frame entered active statistics");
        stats.ResetWindow();
        stats.Begin(now += 100, 0, 3);
        Frame();
        if (!Active(10).Contains("nativeActive=0 ") || !Active(10).Contains("fgLow=50.0/"))
            throw new Exception("Skipped draw counted as foreground");
        stats.ResetWindow();
        stats.NativeDrawn(true, false);
        stats.Begin(now += 12.5, 0, 2);
        if (!Active(80).Contains("nativeMaxChanged=0 nativeMaxMoving=0 nativeMaxSteps=0") ||
            !Active(80).Contains("nativeWindowMs=12.5 ") || !Active(80).Contains("fgWindow=2000.0/100/20.0 ") ||
            !Active(80).Contains("fgLow=50.0/"))
            throw new Exception("Frame window survived reset or slow window was discarded");
        stats.ResetWindow();
        foreach (var dt in new[] { 10.0, 13.0, 11.0, 12.0, 1400.0 })
        {
            stats.NativeDrawn(true, false);
            stats.Begin(now += dt, 0, 0);
        }
        if (!Active(3.5).Contains("fgWindow=1446.0/5/12.0 fgFrame=1400.0/1400.0/1400.0/1"))
            throw new Exception("An isolated stall hid the typical frame interval");
        stats.Stop();
    }

    internal static void Run()
    {
        FramePercentiles();
        LongRenderGap();
        InputBetweenRenders();
        NativeTimings();
        var stats = new SeatFrameStats();
        // Loading and the tick-zero barrier must not appear as bad frames.
        stats.Begin(9000, 1, 1);
        if (stats.Count != 0) throw new Exception("Included time before first frame");
        // Joining a tick inside the driver must not be counted as a second
        // wait by the engine hooks.
        using (SeatFrameStats.TimeView(SeatFrameStats.Part.LogicWait)) { }
        stats.Took(0);
        stats.EndDriver(9002);
        stats.EndOverlay(9003);
        using (SeatFrameStats.TimeView(SeatFrameStats.Part.Draw)) { }
        using (SeatFrameStats.TimeView(SeatFrameStats.Part.LogicWait)) { }
        using (SeatFrameStats.TimeView(SeatFrameStats.Part.Capture)) { }
        using (SeatFrameStats.TimeView(SeatFrameStats.Part.Restore)) { }
        stats.Limited(4);
        stats.Begin(10100, 2, 34);
        stats.Took(0);
        stats.Took(1);
        stats.EndDriver(10118);
        stats.EndOverlay(10122);
        stats.Begin(10150, 4, 33);
        var worst = stats.Peak;
        if (worst.Before != 1 || worst.After != 34 || worst.Gap != 1100 ||
            worst.Steps != 1 || worst.Commands != 0 || worst.Overlay != 1 || worst.Driver != 2 ||
            stats.Count != 2 || stats.Over50 != 1 || !worst.Detail().Contains("outsideMs=1097.0"))
            throw new Exception("Conflated the initial gap with the subsequent catch-up");
        var view = stats.ViewAverages();
        if (worst.Draws != 1 || worst.Waits != 1 || worst.Limit != 4 ||
            !view.Contains("limitAvgMs=2.00") || !view.Contains("calls=1/1/2"))
            throw new Exception("Desktop frame cost included a nested wait or missed its draw");
        stats.ResetWindow();
        if (!stats.ViewAverages().Contains("calls=0/0/0")) throw new Exception("Stale draw counters");
        stats.Took(2);
        stats.Begin(10250, 5, 32);
        if (stats.Peak.Gap != 100 || stats.Peak.Before != 33 || stats.Peak.Commands != 2 ||
            stats.Worst.Gap != 1100 || stats.Over50 != 1 || stats.Total50 != 2 ||
            stats.Total100 != 1 || stats.Total250 != 1 ||
            !stats.Summary().StartsWith("SEAT SUMMARY frames=3 maxFrameMs=1100.0 over50ms=2 over100ms=1 over250ms=1 "))
            throw new Exception("Rolling and session frame summaries disagree");
        stats.Stop();
    }
}
