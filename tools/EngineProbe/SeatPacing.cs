using System;

namespace TABMP.MP;

// WinForms can dispatch many input messages before it services WM_PAINT.
// Offer the window one paint opportunity after the current input returns.
// The normal frame limiter still controls actual renders.
internal sealed class SeatPaintPacing
{
    const double Period = 1000.0 / 60;
    double due = double.PositiveInfinity;
    int events;
    bool posted, stale;

    internal void RenderStarted(double now)
    {
        due = now + Period;
        events = 0;
        stale = posted;
    }

    internal bool Input(double now)
    {
        if (++events < 2 || posted || now < due) return false;
        posted = true;
        stale = false;
        return true;
    }

    internal bool Take(double now)
    {
        if (!posted) return false;
        posted = false;
        if (stale) return false;
        due = now + Period;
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
    const double JoinBudgetMs = Period / 2;
    double due;
    double previousFrame = -1, averageFrameMs = Period / 2;

    // Ready releases one tick on each draw while the queue is long. Above
    // 30 FPS this drains short bursts without waiting for a second logic task.
    internal static int Budget(int buffered, bool slow = false) =>
        buffered >= 20 ? 6 : buffered >= Recovery ? 3 : slow && buffered > Backlog ? 2 : 1;

    internal int FrameBudget(int buffered, double nowMs)
    {
        // At sustained ~30 FPS or below, one tick per draw can't catch up.
        // Limit each sample so an isolated hitch on a fast display doesn't
        // immediately ask for more work on the next frame.
        if (previousFrame >= 0)
        {
            double interval = Math.Min(nowMs - previousFrame, Period * 1.5);
            averageFrameMs += (interval - averageFrameMs) * 0.25;
        }
        previousFrame = nowMs;
        return Budget(buffered, averageFrameMs >= Period - Tolerance);
    }

    // Called before joining an in-flight tick. Count only packets still queued.
    // Ready must be able to release the next tick even if the join is immediate.
    internal static bool AllowExtra(int alreadyStarted, int buffered, double elapsedMs, double lastTickMs)
    {
        if (buffered < Backlog) return false;
        // At two seconds behind, use the full batch to protect the 180-tick
        // verification window on slow displays. Budget still caps it at six.
        if (buffered >= 60) return true;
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
