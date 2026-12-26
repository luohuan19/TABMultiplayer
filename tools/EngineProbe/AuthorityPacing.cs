using System;

namespace TABMP.MP;

// Estimate the extra work of an upcoming physics tick from recent completed
// ticks. This changes a single wake-up time, never the simulation clock.
internal sealed class AuthorityPacing
{
    const int MaxLeadUs = 8000;
    const int Window = 8;
    readonly double[] mean = new double[2];
    readonly int[] samples = new int[2];
    int advanced, largest;

    internal void Observe(long tick, bool physics, bool orders, double workMs)
    {
        // Ignore startup, user commands and exceptionally long stalls.
        if (tick < 10 || orders || !(workMs > 0 && workMs <= 60)) return;
        int i = physics ? 1 : 0;
        if (samples[i] < Window) samples[i]++;
        mean[i] += (workMs - mean[i]) / samples[i];
    }

    internal double WakeAt(long tick, bool physics, double due, double now)
    {
        if (!physics || tick < 30 || samples[0] < Window || samples[1] < Window || now >= due)
            return due;
        double extra = Math.Min(mean[1] - mean[0], due - now);
        if (extra <= 0) return due;
        int lead = Math.Min(MaxLeadUs, (int)(1000 * extra));
        if (lead == 0) return due;
        advanced++;
        largest = Math.Max(largest, lead);
        return due - lead / 1000.0;
    }

    internal string Report => $"PACE SMOOTH advanced={advanced} maxLeadUs={largest}";
}
