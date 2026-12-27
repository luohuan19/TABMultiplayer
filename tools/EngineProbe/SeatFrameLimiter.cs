using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace TABMP.MP;

// Called once per desktop frame. Simulation ticks and socket threads keep
// their own clocks. A slow frame never earns a burst of catch-up renders.
internal sealed class SeatFrameLimiter : IDisposable
{
    readonly double periodMs;
    readonly Func<double> now;
    readonly Action<double> sleep;
    SafeWaitHandle timer;
    double nextMs = double.NaN;

    internal SeatFrameLimiter(int fps) : this(fps, ClockMs, null) { }

    internal SeatFrameLimiter(int fps, Func<double> clockMs, Action<double> sleepMs)
    {
        if (fps == 0) return;
        if (fps != 60 && fps != 80 && fps != 90 && fps != 120)
            throw new ArgumentOutOfRangeException(nameof(fps));
        periodMs = 1000.0 / fps;
        now = clockMs;
        sleep = sleepMs ?? Sleep;
        if (sleepMs == null && Environment.OSVersion.Platform == PlatformID.Win32NT)
            timer = OpenTimer();
    }

    static double ClockMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    internal double Wait()
    {
        if (periodMs == 0) return 0;
        double before = now();
        double after = before;
        if (before < nextMs)
        {
            sleep(nextMs - before);
            after = now();
        }
        // Advance the original deadline to preserve the fractional period
        // across normal wake-up jitter. Reset after a stall or a missed frame.
        nextMs = (after - nextMs <= 1.0 ? nextMs : after) + periodMs;
        return after - before;
    }

    // Private, auto-reset timer. No system-wide timer resolution changes
    // and no spin loop. Older Windows versions may reject the high-res flag.
    static SafeWaitHandle OpenTimer()
    {
        const uint HighResolution = 0x2, Synchronize = 0x100000, ModifyState = 0x2;
        try
        {
            var handle = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, HighResolution, Synchronize | ModifyState);
            if (!handle.IsInvalid) return handle;
            handle.Dispose();
        }
        catch (EntryPointNotFoundException) { }
        return null;
    }

    void Sleep(double ms)
    {
        if (timer != null)
        {
            // Negative relative due time in 100 ns units. Bound the wait even
            // if a platform's timer implementation fails to signal.
            long relative = -(long)Math.Ceiling(ms * 10000);
            if (SetWaitableTimer(timer, ref relative, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                uint result = WaitForSingleObject(timer, (uint)Math.Ceiling(ms) + 5);
                if (result == 0) return;
                Dispose();
                if (result == 0x102) return; // Already waited through the timeout.
            }
            else Dispose();
        }
        Thread.Sleep((int)Math.Ceiling(ms));
    }

    public void Dispose()
    {
        timer?.Dispose();
        timer = null;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint access);

    [DllImport("kernel32.dll")]
    static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long dueTime, int period,
        IntPtr completion, IntPtr argument, bool resume);

    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(SafeWaitHandle handle, uint timeoutMs);
}
