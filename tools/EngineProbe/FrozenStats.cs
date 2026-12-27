using System;
using System.Globalization;

namespace TABMP.MP;

// One instance per frozen world. Both methods run on the drawing thread.
internal sealed class FrozenStats
{
    // Nearest 0.1 ms through 200 ms. Each subsequent band covers ten times
    // the range with one less decimal place, up to 2,000,000 ms. The five
    // bands fit in a single 80 KB histogram even during a long session.
    const int Band = 2001, Bands = 5;
    readonly long[] histogram = new long[Band * Bands];
    long frames, unfocusedFrames, focusLosses, intervals, over50;
    double previous, elapsedMs, focusedMs, peak;
    bool previousFocused;

    // An inactive window can stop drawing altogether. Break the interval
    // without fabricating a draw or discarding genuine long foreground frames.
    internal void Interrupt()
    {
        if (previousFocused) focusLosses++;
        previousFocused = false;
    }

    internal void Frame(double nowMs, bool focused)
    {
        if (double.IsNaN(nowMs) || double.IsInfinity(nowMs) || nowMs < 0)
        {
            previousFocused = false;
            return;
        }
        if (frames != 0)
        {
            double gap = nowMs - previous;
            if (gap > 0)
            {
                elapsedMs += gap;
                if (focused && previousFocused)
                {
                    intervals++;
                    focusedMs += gap;
                    if (gap > 50) over50++;
                    if (gap > peak) peak = gap;
                    int offset = 0;
                    double units = gap * 10;
                    while (units > Band - 1 && offset < histogram.Length - Band)
                    {
                        units /= 10;
                        offset += Band;
                    }
                    histogram[offset + (int)(Math.Min(units, Band - 1) + 0.5)]++;
                }
            }
            if (previousFocused && !focused) focusLosses++;
        }
        frames++;
        if (!focused) unfocusedFrames++;
        previousFocused = focused;
        previous = nowMs;
    }

    double FrameAtRank(long rank)
    {
        if (rank == 0) return 0;
        if (rank == intervals) return peak;
        for (int i = 0; i < histogram.Length; i++)
            if ((rank -= histogram[i]) <= 0)
                return (i % Band) * Math.Pow(10, i / Band - 1);
        return peak;
    }

    internal string Report()
    {
        // Weight focus runs by their measured durations. The first frame of
        // each run supplies a starting timestamp but contributes no interval.
        double fps = focusedMs > 0 ? intervals * 1000.0 / focusedMs : 0;
        return string.Format(CultureInfo.InvariantCulture,
            "frames={0} focusedFrames={1} unfocusedFrames={2} focusLosses={3} intervals={4} " +
            "elapsedMs={5:F1} focusedMs={6:F1} fps={7:F2} p95FrameMs={8:F1} p99FrameMs={9:F1} " +
            "over50ms={10} maxFrameMs={11:F1}",
            frames, frames - unfocusedFrames, unfocusedFrames, focusLosses, intervals,
            elapsedMs, focusedMs, fps, FrameAtRank(intervals - intervals / 20),
            FrameAtRank(intervals - intervals / 100), over50, peak);
    }
}
