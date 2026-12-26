using System;

namespace TABMP.MP;

// A display clock for already received desktop frames. Never blocks the render
// thread, invents an order or advances the simulation without a server frame.
internal sealed class SeatPacing
{
    const double Period = 1000.0 / 30;
    const double Tolerance = 1.0;
    const int Backlog = 3;
    const double JoinBudgetMs = Period / 2;
    double due;

    // Usually let the engine draw in parallel with just one logic task.
    // Extra tasks force a join on this same frame. Reserve them for recovery.
    internal static int Budget(int buffered) =>
        buffered >= 20 ? 6 : buffered >= 7 ? 3 : buffered > Backlog ? 2 : 1;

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
        if (alreadyStarted == 1 && buffered >= 7) return true;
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
