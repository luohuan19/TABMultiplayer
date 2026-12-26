using System;
using System.Diagnostics;

namespace TABMP.MP;

// Drive a virtual 80 Hz display clock over a fixed-rate recording. The CPU
// time below excludes packet decoding, all engine work and actual drawing.
internal sealed class PoseTiming
{
    const int Hz = 80;
    readonly ViewPoses poses = new();
    readonly int tps;
    readonly double[] acceptUs, sampleUs;
    int frame;

    internal PoseTiming(int ticks, int tps)
    {
        this.tps = tps;
        acceptUs = new double[ticks];
        sampleUs = new double[(ticks * Hz + tps - 1) / tps];
    }

    internal void Measure(ViewDelta.Reader view)
    {
        long start = Stopwatch.GetTimestamp();
        poses.Accept(view);
        acceptUs[view.Tick] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        long boundary = view.Tick * Hz;
        while (frame * (long)tps < boundary + Hz)
        {
            double fraction = (frame * (long)tps - boundary) / (double)Hz;
            start = Stopwatch.GetTimestamp();
            var points = poses.Sample(fraction);
            sampleUs[frame++] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            if (points.Length != view.Count) throw new InvalidOperationException("Incomplete pose sample");
        }
    }

    static double P95(double[] values)
    {
        Array.Sort(values);
        return values[(95 * values.Length - 1) / 100];
    }

    internal void Report()
    {
        if (frame != sampleUs.Length) throw new InvalidOperationException("Incomplete display clock");
        Console.WriteLine($"POSE virtualHz={Hz} inputTps={tps} samples={frame} acceptP95Us={P95(acceptUs):F2} sampleP95Us={P95(sampleUs):F2}");
    }
}
