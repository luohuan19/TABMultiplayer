using System;
using System.Diagnostics;
using TABMP.MP;

internal static class SeatFrameTests
{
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
        if (spans.Windows != 1 || spans.Inputs != 2 ||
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

    internal static void Run()
    {
        LongRenderGap();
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
