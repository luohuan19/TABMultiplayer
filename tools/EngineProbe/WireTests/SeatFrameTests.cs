using System;
using TABMP.MP;

internal static class SeatFrameTests
{
    internal static void Run()
    {
        var stats = new SeatFrameStats();
        // Loading and the tick-zero barrier must not appear as bad frames.
        stats.Begin(9000, 1, 1);
        if (stats.Count != 0) throw new Exception("Included time before first frame");
        stats.Took(0);
        stats.EndDriver(9002);
        stats.EndOverlay(9003);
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
        stats.ResetWindow();
        stats.Took(2);
        stats.Begin(10250, 5, 32);
        if (stats.Peak.Gap != 100 || stats.Peak.Before != 33 || stats.Peak.Commands != 2 ||
            stats.Worst.Gap != 1100 || stats.Over50 != 1 || stats.Total50 != 2 ||
            stats.Total100 != 1 || stats.Total250 != 1 ||
            !stats.Summary().StartsWith("SEAT SUMMARY frames=3 maxFrameMs=1100.0 over50ms=2 over100ms=1 over250ms=1 "))
            throw new Exception("Rolling and session frame summaries disagree");
    }
}
