using System;
using System.Globalization;
using TABMP.MP;

internal static class FrozenStatsTests
{
    static void Expect(FrozenStats stats, params string[] fields)
    {
        string report = stats.Report();
        if (report.Contains('\n') || report.Contains('\r') || report != stats.Report())
            throw new Exception("Frozen stats changed between reports or used multiple lines");
        foreach (var field in fields)
            if (!(" " + report + " ").Contains(" " + field + " "))
                throw new Exception("Missing " + field + " in " + report);
    }

    static void Focus()
    {
        var s = new FrozenStats();
        Expect(s, "frames=0", "intervals=0", "fps=0.00", "p95FrameMs=0.0", "p99FrameMs=0.0");
        s.Frame(1000, false);
        s.Frame(1500, true);
        Expect(s, "intervals=0", "focusLosses=0", "elapsedMs=500.0");
        s.Frame(1510, true);
        s.Frame(1520, true);
        s.Frame(2500, false);
        s.Frame(5000, false);
        s.Frame(6000, true);
        s.Frame(6040, true);
        // Three intervals in 60 ms. Averaging each run's FPS would give 62.5.
        Expect(s, "frames=8", "focusedFrames=5", "unfocusedFrames=3", "focusLosses=1",
            "intervals=3", "elapsedMs=5040.0", "focusedMs=60.0", "fps=50.00",
            "p95FrameMs=40.0", "p99FrameMs=40.0", "over50ms=0", "maxFrameMs=40.0");
    }

    static void SuspendedWithoutDraws()
    {
        var s = new FrozenStats();
        s.Interrupt();
        s.Frame(0, true);
        s.Frame(12.5, true);
        s.Interrupt();
        s.Interrupt();
        s.Frame(1512.5, true);
        s.Frame(1525, true);
        Expect(s, "frames=4", "focusLosses=1", "intervals=2", "fps=80.00",
            "elapsedMs=1525.0", "focusedMs=25.0", "maxFrameMs=12.5");
        s.Frame(3025, true);
        Expect(s, "intervals=3", "over50ms=1", "maxFrameMs=1500.0");
    }

    static void Ranks()
    {
        var s = new FrozenStats();
        double now = 0;
        s.Frame(now, true);
        void Gap(double ms) => s.Frame(now += ms, true);
        Gap(1530);
        Gap(50.01);
        Gap(50);
        for (int i = 0; i < 3; i++) Gap(16.67);
        for (int i = 0; i < 94; i++) Gap(10);
        Expect(s, "intervals=100", "p95FrameMs=16.7", "p99FrameMs=50.0", "maxFrameMs=1530.0", "over50ms=2");
        Gap(5100);
        Expect(s, "intervals=101", "p95FrameMs=16.7", "p99FrameMs=1530.0", "over50ms=3", "maxFrameMs=5100.0");
        Gap(78000);
        Expect(s, "p99FrameMs=5100.0", "maxFrameMs=78000.0");
    }

    static void Clock()
    {
        var s = new FrozenStats();
        s.Frame(100, true);
        s.Frame(100, true);
        s.Frame(20, true);
        s.Frame(30, true);
        s.Frame(double.NaN, true);
        s.Frame(double.PositiveInfinity, true);
        s.Frame(500, true);
        s.Frame(515, true);
        Expect(s, "intervals=2", "focusedMs=25.0", "fps=80.00", "maxFrameMs=15.0");
    }

    static void NoFrameAllocations()
    {
        var s = new FrozenStats();
        s.Frame(0, true);
        s.Frame(12.5, true);
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 2; i <= 100000; i++) s.Frame(i * 12.5, true);
        if (GC.GetAllocatedBytesForCurrentThread() != bytes)
            throw new Exception("Frozen frame counter allocated while sampling");
        Expect(s, "intervals=100000", "fps=80.00", "p95FrameMs=12.5", "p99FrameMs=12.5");
    }

    internal static void Run()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            var comma = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            comma.NumberFormat.NumberDecimalSeparator = ",";
            CultureInfo.CurrentCulture = comma;
            Focus();
            SuspendedWithoutDraws();
            Ranks();
            Clock();
            NoFrameAllocations();
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }
}
