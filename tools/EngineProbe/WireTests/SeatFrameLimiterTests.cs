using System;
using TABMP.MP;

internal static class SeatFrameLimiterTests
{
    static void Check(bool ok, string reason)
    {
        if (!ok) throw new Exception("Seat frame cap: " + reason);
    }

    static void Cadence(int fps)
    {
        const double origin = 9500000.0;
        double now = origin, period = 1000.0 / fps;
        int sleeps = 0;
        using var limit = new SeatFrameLimiter(fps, () => now, ms =>
        {
            Check(ms > 0 && ms <= period + 0.001, "out-of-range wait");
            // Simulate a coarse timer rounding every delay up to a millisecond.
            now += Math.Ceiling(ms);
            sleeps++;
        });
        Check(limit.Wait() == 0 && sleeps == 0, "first frame delayed");
        for (int frame = 1; frame <= fps * 120; frame++)
        {
            now += 1.2 + (frame % 5);
            double before = now;
            double waited = limit.Wait();
            Check(waited == now - before && waited > 0, "incorrect actual wait");
            double error = now - (origin + frame * period);
            Check(error >= -0.001 && error <= 1.001, "deadline drift at " + fps);
        }
        Check(sleeps == fps * 120, "unexpected number of sleeps");
    }

    static void Stall(int fps)
    {
        double now = 0, late = 0;
        double period = 1000.0 / fps;
        using var limit = new SeatFrameLimiter(fps, () => now, ms => now += ms + late);
        limit.Wait();
        now += 1100;
        Check(limit.Wait() == 0, "wait after long frame");
        Check(Math.Abs(limit.Wait() - period) < 0.001, "burst after long frame");
        late = 50;
        Check(Math.Abs(limit.Wait() - period - late) < 0.001, "lost oversleep");
        late = 0;
        now += 4;
        Check(Math.Abs(limit.Wait() - (period - 4)) < 0.001, "burst after late wake");
        for (int i = 0; i < 60; i++)
        {
            now += 1000.0 / 43;
            Check(limit.Wait() == 0, "throttled a display running below its cap");
        }
    }

    internal static void Run()
    {
        using var unlimited = new SeatFrameLimiter(0, () => throw new Exception("clock read while off"),
            ms => throw new Exception("slept while off"));
        Check(unlimited.Wait() == 0, "unlimited returned a wait");
        foreach (int fps in new[] { 60, 80, 90, 120 })
        {
            Cadence(fps);
            Stall(fps);
        }
        foreach (int fps in new[] { -1, 30, 75, 144 })
        {
            try { using var invalid = new SeatFrameLimiter(fps); }
            catch (ArgumentOutOfRangeException) { continue; }
            throw new Exception("Unexpected cap " + fps);
        }
    }
}
