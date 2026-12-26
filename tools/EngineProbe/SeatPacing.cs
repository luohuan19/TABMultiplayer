using System;

namespace TABMP.MP;

// WinForms can dispatch many input messages before it services WM_PAINT.
// Offer the window one paint opportunity after the current input returns.
// The normal frame limiter still controls actual renders.
internal sealed class SeatPaintPacing
{
    // A request has to wait for the next input message and for its callback
    // to run. Leave some headroom for both on high-refresh displays.
    const double BurstGap = 25;
    readonly double period;
    readonly bool highRefresh;
    double lastInput = double.NegativeInfinity;
    double renderStart;
    bool hadInput, bridge;
    double due = double.PositiveInfinity;
    int events;
    bool posted, stale;

    internal SeatPaintPacing(int fpsLimit)
    {
        highRefresh = fpsLimit != 60;
        period = 1000.0 / (highRefresh ? 120 : 60);
    }

    internal void RenderStarted(double now)
    {
        // A mouse message cannot be delivered while the UI thread is drawing.
        // Only bridge the one draw immediately following an actual input.
        bridge = hadInput && now - lastInput <= BurstGap;
        hadInput = false;
        renderStart = now;
        due = now + period;
        events = 0;
        stale = posted;
    }

    internal void RenderFinished(double now)
    {
        double occupied = now - renderStart;
        if (bridge && occupied > 0 && occupied <= 100)
            lastInput += occupied;
        bridge = false;
    }

    internal bool Input(double now)
    {
        if (double.IsPositiveInfinity(due)) return false;
        // At 80+ FPS the draw itself may leave room for just one input
        // message per frame. Remember the burst across adjacent renders.
        bool sustained = now - lastInput <= BurstGap;
        if (!highRefresh && ++events >= 2) sustained = true;
        hadInput = true;
        lastInput = now;
        if (!sustained || posted || now < due) return false;
        posted = true;
        stale = false;
        return true;
    }

    internal bool Take(double now)
    {
        if (!posted) return false;
        posted = false;
        if (stale) return false;
        due = now + period;
        return true;
    }
}

// A display clock for already received desktop frames. Never blocks the render
// thread, invents an order or advances the simulation without a server frame.
internal sealed class SeatPacing
{
    const double Period = 1000.0 / 30;
    const double Tolerance = 1.0;
    const int Backlog = 3;
    const int Recovery = 7;
    const int Urgent = 60;
    const double FastDisplayMs = 1000.0 / 40;
    const double JoinBudgetMs = Period / 2;
    double due;
    double previousFrame = -1, averageFrameMs = Period / 2;
    // Estimate the time between actual poses, including synchronous physics.
    // This state is display-only. Never use it to decide when to take a tick.
    readonly double[] poseIntervals = new double[6];
    double lastPose = double.NaN;
    int observed, writeAt;
    internal double PosePeriodMs { get; private set; } = Period;

    internal double StartPose(double nowMs, bool reset)
    {
        double interval = nowMs - lastPose;
        lastPose = nowMs;
        if (reset || !(interval > 0 && interval < 250))
        {
            observed = writeAt = 0;
            PosePeriodMs = Period;
        }
        else
        {
            poseIntervals[writeAt] = interval;
            writeAt = (writeAt + 1) % poseIntervals.Length;
            if (observed < poseIntervals.Length) observed++;
            if (observed == poseIntervals.Length)
            {
                // Trim one hitch and one short recovery interval. A single
                // late packet should not slow the next several animations.
                double sum = 0, shortest = double.MaxValue, longest = 0;
                foreach (double dt in poseIntervals)
                {
                    sum += dt;
                    shortest = Math.Min(shortest, dt);
                    longest = Math.Max(longest, dt);
                }
                double mean = (sum - shortest - longest) / (observed - 2);
                // Leave the original phase correction intact near 30 Hz.
                PosePeriodMs = mean > (PosePeriodMs > Period ? 36 : 39)
                    ? Math.Min(150, mean) : Period;
            }
        }
        return PosePeriodMs > Period ? nowMs : VisualStart(nowMs);
    }

    internal double PoseElapsed(double elapsedMs) =>
        PosePeriodMs > Period ? elapsedMs * (Period / PosePeriodMs) : elapsedMs;

    // Ready releases one tick on each draw while the queue is long. Above
    // 30 FPS this drains short bursts without waiting for a second logic task.
    internal static int Budget(int buffered, bool slow = false) =>
        buffered >= 20 ? 6 : buffered >= Recovery ? 3 : slow && buffered > Backlog ? 2 : 1;

    internal int FrameBudget(int buffered, double nowMs)
    {
        // At >40 FPS, a single verified step per render drains a 30 Hz
        // stream. Avoid serial joins after a hitch while this still holds.
        // Keep the original recovery path for slow displays and deep queues.
        if (previousFrame >= 0)
        {
            double interval = Math.Min(nowMs - previousFrame, averageFrameMs < FastDisplayMs ? Period : Period * 1.5);
            averageFrameMs += (interval - averageFrameMs) * 0.25;
        }
        previousFrame = nowMs;
        if (buffered >= Recovery && buffered < Urgent && averageFrameMs < FastDisplayMs) return 1;
        return Budget(buffered, averageFrameMs >= Period - Tolerance);
    }

    // Called before joining an in-flight tick. Count only packets still queued.
    // Ready must be able to release the next tick even if the join is immediate.
    internal static bool AllowExtra(int alreadyStarted, int buffered, double elapsedMs, double lastTickMs)
    {
        if (buffered < Backlog) return false;
        // At two seconds behind, use the full batch to protect the 180-tick
        // verification window on slow displays. Budget still caps it at six.
        if (buffered >= Urgent) return true;
        if (elapsedMs >= JoinBudgetMs) return false;
        // A single expensive sample is a poor predictor after a stall. Give
        // a growing queue one join before using the last tick as an estimate.
        if (alreadyStarted == 1 && buffered >= Recovery) return true;
        return elapsedMs + lastTickMs <= JoinBudgetMs;
    }

    // Tick zero and the first tick after all seats have verified it are
    // separate barriers. The lobby may last minutes, never charge it as debt.
    internal bool Ready(long tick, double nowMs, int buffered) =>
        tick <= 1 || buffered >= Backlog || nowMs + Tolerance >= due;

    internal void Took(long tick, double nowMs)
    {
        // An early burst or a long pause must not leave the schedule many
        // ticks ahead or behind. Keep fractional time on normal monitor frames.
        if (tick <= 1 || nowMs - due > 100.0 || nowMs + Tolerance < due)
            due = nowMs;
        due += Period;
    }

    // Start the interpolated pose at the scheduled time when a packet was
    // slightly late, but never jump far ahead on the first frame after a stall.
    internal double VisualStart(double nowMs) =>
        Math.Max(nowMs - 20.0, Math.Min(nowMs, due - Period));
}
