"""Replay identical arrival traces through the original and paced native display."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class NativePacingTests(TestCase):
    @staticmethod
    def desktop_hooks():
        # Compile the actual focus handlers, HUD pump and marker filter. The
        # recorder below counts entry into the expensive deserialization.
        native = Path(__file__).with_name("NativeSeat.cs").read_text(encoding="utf-8")
        desktop = Path(__file__).with_name("DesktopSeat.cs").read_text(encoding="utf-8")
        watch = desktop[desktop.index("void WatchNativeFocus()"):desktop.index("void MeasureDisplay(")]
        leave = native[native.index("bool leaveKey;"):native.index("void LeaveNative(")]
        feedback = native[native.index("static IEnumerable<DXEntity> NativeOwners("):native.index("int markerFailures;")]
        notices = native[native.index("internal static class NativeNotices"):]
        hud = native.index("SeatFrameStats.Part.NativeHud")
        present = native[native.index("if (!ReplayClock.TestSeat", hud):native.index("NativeWonder.Update", hud)]
        return (HOOKS.replace("/* watch */", watch).replace("/* leave */", leave).replace("/* feedback */", feedback)
                .replace("/* notices */", notices).replace("/* present */", present))

    def test_notices_run_once_outside_the_packet_loop(self):
        native = Path(__file__).with_name("NativeSeat.cs").read_text(encoding="utf-8")
        self.assertEqual(native.count("NativeNotices.Update();"), 1)
        self.assertLess(native.index("nativeWorld.EndDecodeBatch();"), native.index("NativeNotices.Update();"))
        self.assertLess(native.index("NativeNotices.Update();"), native.index("OrderMarkers.Frame();"))

    @skipUnless(shutil.which("dotnet"), "Requires a .NET SDK")
    def test_display_cadence(self):
        with TemporaryDirectory() as folder:
            root = Path(folder)
            for name in ("NativePacing.cs", "FrozenStats.cs", "SeatFrameStats.cs", "SeatFrameLimiter.cs"):
                shutil.copyfile(Path(__file__).with_name(name), root / name)
            (root / "DesktopHooks.cs").write_text(self.desktop_hooks(), encoding="utf-8")
            (root / "Program.cs").write_text(HARNESS.replace("/* desktop */", "new DesktopHooks().Run();"), encoding="utf-8")
            (root / "Test.csproj").write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (root / "NuGet.Config").write_text(
                '<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(["dotnet", "run", "--configuration", "Release"], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Globalization;
using TABMP.MP;

class Test
{
    const double Fast = 1000.0 / 30;
    static void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); }

    // Tick time may vary independently of packet delay. Include one pair
    // every 29 updates, one triple every 153, and repeated TPS transitions.
    const int Count = 2100;
    static readonly double[] sent = new double[Count], arrived = new double[Count];
    static void Network(int tps)
    {
        int[] rates = {30, 20, 10, 15, 30, 13, 25};
        Random r = new Random(70734);
        double now = 0;
        for (int i = 0; i < Count; i++)
        {
            int hz = tps > 0 ? tps : rates[i / 120 % rates.Length];
            sent[i] = now += 1000.0 / hz + 6 * r.NextDouble() - 3;
            arrived[i] = now + 10 + 20 * r.NextDouble();
            if (i % 29 == 7) arrived[i - 1] = arrived[i];
            if (i % 153 == 35) arrived[i - 2] = arrived[i - 1] = arrived[i];
        }
    }

    static (double Holds, double Jumps, double Lag) Run(int fps, bool smooth)
    {
        var clock = new NativePacing();
        double start = 0, period = Fast, now = 0, previous = 0, previousTime = 0, lag = 0;
        int received = -1, applied = -1, holds = 0, jumps = 0, samples = 0;
        while (applied < Count - 1)
        {
            now += 1000.0 / fps;
            Check(now < arrived[Count - 1] + 500, "queue never drained");
            while (received + 1 < Count && arrived[received + 1] <= now) received++;
            int queued = received - applied;
            int budget = smooth ? clock.Budget(applied, queued, now, true) : 2;
            for (int i = 0; i < budget && applied < received; i++)
            {
                applied++;
                Check(now >= arrived[applied], "read before arrival");
                if (smooth) clock.Applied(applied, now, true);
                else
                {
                    // Prior Read updated the interval only on a 15..150 ms
                    // gap, and started a new pose on every decoded packet.
                    double gap = now - start;
                    if (start > 0 && gap > 15 && gap < 150) period += (gap - period) * 0.2;
                    if (gap >= 200) period = Fast;
                    start = now;
                }
            }
            double t = smooth ? clock.Sample(now, false) :
                applied < received ? 1 : Math.Min(1, (now - start) / period);
            if (applied < 1) continue;
            double position = applied - 1 + t;
            Check(t >= 0 && t <= 1 && position >= previous && position <= received, "extrapolation or reversal");
            double displayed = sent[applied - 1] + t * (sent[applied] - sent[applied - 1]);
            if (applied > 10)
            {
                // Compare a constant-speed target across variable server
                // intervals, including draws that cross a TPS transition.
                double ratio = (displayed - previousTime) * fps / 1000;
                if (ratio < 0.03) holds++;
                if (ratio > 1.75) jumps++;
                lag += now - displayed - 20;
                samples++;
            }
            previous = position;
            previousTime = displayed;
        }
        return (100.0 * holds / samples, 100.0 * jumps / samples, lag / samples);
    }

    static void Compare(int fps, int tps)
    {
        Network(tps);
        var before = Run(fps, false);
        var after = Run(fps, true);
        Console.WriteLine("fps={0} tps={1} holds={2:F2}->{3:F2}% jumps={4:F2}->{5:F2}% addedMs={6:F2}",
            fps, tps == 0 ? "mixed" : tps.ToString(), before.Holds, after.Holds,
            before.Jumps, after.Jumps, after.Lag - before.Lag);
        Check(after.Holds < before.Holds * 0.6, "too many holds");
        Check(after.Jumps < before.Jumps * 0.2, "too many jumps");
        Check(after.Lag < before.Lag + 25, "excess latency");
    }

    static void Boundaries()
    {
        var c = new NativePacing();
        Check(c.Budget(-1, 1, 0, true) == 1, "checkpoint barrier");
        c.Applied(123456, 0, false);
        Check(c.Sample(1, false) == 1, "return should snap");
        c.Applied(123457, 1000, true);
        Check(c.Sample(1010, false) > 0 && c.Sample(1010, false) < 1, "initial motion");
        Check(c.Sample(1011, true) == 1, "pause");
        Check(c.Budget(123457, 2, 90000, true) == 1, "pause debt");
        c.Applied(123458, 90000, true);
        Check(c.Sample(90000, false) == 0, "resume");
        Check(c.Budget(123458, 1, 90008, true) == 0, "premature advance");
        Check(c.Sample(90008, false) > 0, "motion while buffered");
        Check(c.Budget(123458, 1, 90009, false) == 2 && c.Sample(90009, true) == 1, "hotkey off");
        Check(c.Budget(123458, 6, 90010, true) == 6 && c.Budget(123458, 80, 90011, true) == 12,
            "bounded catch-up");
        c.Applied(123459, 90012, true);
        Check(c.Budget(123459, 1, 99000, true) == 1, "long stall accumulated debt");
        c.Applied(123460, 99000, true);
        Check(c.Sample(100000, false) == 1, "unbounded motion");
    }

    static void PresentationBoundaries()
    {
        var c = new NativePacing();
        c.Applied(1, 0, true);
        Check(c.Sample(0, false) == 0, "initial pose");
        Check(c.Budget(1, 0, 8, true) == 0, "unexpected advance");
        Check(Math.Abs(c.Sample(12, false, true) - 8 / Fast) < 1e-6, "VSync used decode time");
        c.Budget(1, 0, 16, true);
        float shown = c.Sample(20, false);
        Check(Math.Abs(shown - 20 / Fast) < 1e-6, "omitted time before drawing");
        // A late sample is held back by the scheduler. Even when the next
        // frame switches to VSync, the visual cursor cannot go backwards.
        c.Budget(1, 0, 26, true);
        shown = c.Sample(34, false);
        Check(shown == 1, "extrapolated a late pose");
        c.Budget(1, 0, 34.01, true);
        Check(c.Sample(35, false, true) == shown, "rewound at VSync change");
        Check(c.Budget(1, 1, 39, true) == 1, "lost confirmed frame");
        c.Applied(2, 40, true);
        Check(c.Sample(40, false) < .3f, "previous pose clamped the next one");
        c.Budget(2, 0, 41, true);
        Check(c.Sample(2000, false) == 1, "stalled decode exceeded the endpoint");
    }

    // Compare the same packet sequence on the existing frame-start sample
    // (VSync path) and at immediate presentation. The latter's frame interval
    // includes decoding, scene work and, when selected, the real FPS limiter.
    // A constant-speed actor lets us measure motion relative to elapsed time.
    static void DecodeCost(int fps, int cap, int tps, int cost)
    {
        Network(tps);
        var previous = new NativePacing();
        var immediate = new NativePacing();
        var recovery = new NativeCatchUp();
        var random = new Random(73001);
        double now = 0, lastDraw = 0, prevOld = 0, prevNew = 0;
        int received = -1, applied = -1, n = 0, jumpsOld = 0, jumpsNew = 0;
        double errorOld = 0, errorNew = 0, gain = 0;
        // Uncapped: target the nominal *average* FPS. A draw that processed
        // one or more packets finishes later than an otherwise idle draw.
        double render = cap == 0 ? 1000.0 / fps - cost * Count / sent[Count - 1] : 400.0 / cap;
        using var limiter = new SeatFrameLimiter(cap, () => now, wait => now += wait);
        while (applied < Count - 1)
        {
            limiter.Wait();
            Check(now < arrived[Count - 1] + 500, "decode backlog");
            while (received + 1 < Count && arrived[received + 1] <= now) received++;
            int depth = received - applied;
            double start = now;
            bool snap = recovery.Begin(depth, start);
            int Budget(NativePacing clock) => snap ? Math.Min(depth, NativePacing.MaxBatch) :
                clock.Budget(applied, depth, start, true);
            int budget = Budget(previous);
            Check(Budget(immediate) == budget, "presentation changed packet budget");
            for (int i = 0; i < budget && applied < received; i++)
            {
                if (i != 0 && !recovery.AllowExtra(i, now - start)) break;
                now += cost * (0.5 + random.NextDouble());
                previous.Applied(++applied, now, !snap);
                immediate.Applied(applied, now, !snap);
            }
            recovery.End(now);
            float a = previous.Sample(now, snap, true), b = immediate.Sample(now, snap, false);
            Check(a >= 0 && a <= b && b <= 1 && applied <= received, "invalid sample or extrapolation");
            if (cost == 0) Check(a == b, "changed zero-cost cadence");
            now += render * (0.72 + random.NextDouble() * 0.56);
            if (applied < 1) continue;
            double startTime = sent[applied - 1], span = sent[applied] - startTime;
            double oldPose = startTime + a * span, newPose = startTime + b * span;
            Check(oldPose >= prevOld && newPose >= prevNew, "reversed confirmed motion");
            if (applied > 30)
            {
                double oldSpeed = (oldPose - prevOld) / (now - lastDraw);
                double newSpeed = (newPose - prevNew) / (now - lastDraw);
                errorOld += Math.Abs(1 - oldSpeed);
                errorNew += Math.Abs(1 - newSpeed);
                if (oldSpeed > 1.75) jumpsOld++;
                if (newSpeed > 1.75) jumpsNew++;
                gain += newPose - oldPose;
                n++;
            }
            prevOld = oldPose;
            prevNew = newPose;
            lastDraw = now;
        }
        if (tps == 30 && cost > 0)
            Console.WriteLine("fps={0} limit={1} decode={2} speedError={3:F2}->{4:F2}% jumps={5:F2}->{6:F2}% earlierMs={7:F2}",
                fps, cap, cost, 100 * errorOld / n, 100 * errorNew / n, 100.0 * jumpsOld / n, 100.0 * jumpsNew / n, gain / n);
        Check(n > Count && errorNew <= errorOld + .005 * n, "presentation jitter increased");
        if (tps == 30 && cost >= 4)
            Check(errorNew < errorOld * .85 && jumpsNew < jumpsOld && gain > 0, "no gain after costly updates");
    }

    // One unit advances one cell per simulation tick. Coarse/fine ticks
    // complete at different times, even with a steady network and renderer.
    static void UnevenTicks(int fps, int tps)
    {
        var clock = new NativePacing();
        var rng = new Random(31231);
        double stepMs = 1000.0 / tps;
        for (int tick = 0; tick < Count; tick++)
        {
            double offset = tick % 5 == 1 || tick % 5 == 3 ? 10 : -6;
            arrived[tick] = (1 + tick) * stepMs + offset + 12 * rng.NextDouble();
            if (tick % 67 == 15) arrived[tick - 1] = arrived[tick];
        }
        int received = -1, applied = -1, draws = 0, held = 0;
        double now = 0, lastPose = 0, lastDraw = 0, error = 0, maxQueueMs = 0, delay = 0;
        while (applied < Count - 1)
        {
            Check(now < arrived[Count - 1] + 500, "failed to drain uneven ticks");
            while (received + 1 < Count && arrived[received + 1] <= now) received++;
            int budget = clock.Budget(applied, received - applied, now, true);
            for (int i = 0; i < budget && applied < received; i++)
            {
                now += 2;
                clock.Applied(++applied, now, true);
                maxQueueMs = Math.Max(maxQueueMs, now - arrived[applied]);
                delay += now - arrived[applied];
            }
            double pose = applied - 1 + (double)clock.Sample(now, false);
            if (applied > 16)
            {
                double speed = stepMs * (pose - lastPose) / (now - lastDraw);
                Check(speed >= 0 && pose <= applied && applied <= received, "invalid cursor");
                if (speed < .03) held++;
                error += Math.Abs(1 - speed);
                draws++;
            }
            lastPose = pose;
            lastDraw = now;
            now += 1000.0 / fps;
        }
        // Both speeds and the wait to apply the command must stay bounded.
        Check(error < .09 * draws && held < .007 * draws, "uneven tick motion");
        Check(delay < 23 * Count && maxQueueMs < 60, "excess arrival-to-apply delay");
        Console.WriteLine("uneven fps={0} tps={1} speedError={2:F2}% held={3:F2}% input={4:F1} max={5:F1}",
            fps, tps, 100 * error / draws, 100.0 * held / draws, delay / Count, maxQueueMs);
    }

    static void LongRoom(int fps, int tps)
    {
        var clock = new NativePacing();
        // Begin late in a long match. Test fractional carry and steady
        // latency for one hour of near-regular traffic with zero sleeps.
        long at = 20000000;
        double previous = at;
        for (int f = 0; f < fps * 3600; f++)
        {
            double now = 86400000 + 1000.0 * f / fps;
            long through = 20000000 + (long)f * tps / fps;
            int depth = (int)(through - at);
            Check(depth >= 0 && depth <= 2, "drifting queue");
            int budget = clock.Budget(at, depth, now, true);
            for (int i = 0; i < budget; i++) clock.Applied(++at, now, true);
            float t = clock.Sample(now, false);
            Check(t >= 0 && t <= 1 && at <= through, "unsent position");
            double position = at - 1 + (double)t;
            if (f > 600 && fps % tps == 0)
                Check(Math.Abs((position - previous) * fps / tps - 1) < 0.001, "speed ripple at constant TPS");
            previous = position;
        }
    }

    // Whole display frames including the work done by the game thread.
    sealed class Desktop
    {
        readonly NativePacing clock = new NativePacing();
        readonly NativeCatchUp service = new NativeCatchUp();
        public int applied;
        public bool Paced { get; private set; }
        public double Pose { get; private set; }
        public double Draw(double now, int through, double cost, bool smooth = true,
                           bool playing = true, bool vSync = false, bool draining = false)
        {
            int pending = through - applied;
            Check(pending >= 0, "received sequence reversed");
            int budget = clock.DesktopBudget(applied, pending, now, smooth, service, playing, out bool paced, draining);
            Paced = paced;
            Check(budget <= 64, "unbounded batch");
            double work = 0;
            for (int i = 0; i < budget && applied < through; i++)
            {
                if (i > 0 && !service.AllowExtra(i, work)) break;
                work += cost;
                clock.Applied(++applied, now + work, paced);
            }
            service.End(now + work);
            double pose = applied - 1 + (double)clock.Sample(now + work, !paced, vSync);
            Check(pose >= Pose && pose <= applied && applied <= through, "invalid display cursor");
            Pose = pose;
            return work;
        }
    }

    // A clean 30 TPS server. Every three seconds the transport withholds
    // updates, then hands the desktop a contiguous burst. The camera keeps
    // rendering throughout. Compare with the ordinary hard recovery path.
    static void ShortBursts(int fps, int gap, int cost, bool vSync, int first = 0)
    {
        (double Peak, double Delay) Run(bool protect)
        {
            var d = new Desktop();
            int through = 0, depth = 0;
            var seen = new double[31 * 30];
            double lastDraw = 0, peak = 0, waits = 0;
            for (int i = 0; i < fps * 31; i++)
            {
                double now = i * 1000.0 / fps, phase = (i % (fps * 3)) * 1000.0 / fps;
                if (i < fps * 3 || phase >= gap)
                {
                    int latest = i * 30 / fps;
                    if (first > 0 && i >= fps * 3 && phase == gap)
                        latest = Math.Min(latest, through + first);
                    while (through < latest) seen[++through] = now;
                }
                int before = d.applied;
                depth = Math.Max(depth, through - before);
                double pose = d.Pose;
                double work = d.Draw(now, through, cost, playing: protect, vSync: vSync);
                double draw = vSync ? now : now + work;
                if (i >= fps * 3)
                    peak = Math.Max(peak, (d.Pose - pose) * Fast / (draw - lastDraw));
                lastDraw = draw;
                for (int j = before + 1; j <= d.applied; j++)
                    waits += now + work - seen[j];
                if (phase >= 650) Check(through - d.applied <= 2, "burst left a backlog");
            }
            Check(depth >= 6 && depth <= 9, "missed brief delivery gap");
            return (peak, waits / d.applied);
        }
        var baseline = Run(false);
        var result = Run(true);
        Check(result.Peak < 1.75 && baseline.Peak > 2.5, "abrupt jump after a brief gap");
        Check(result.Delay < 31 && result.Delay < baseline.Delay + 15, "excess burst input delay");
        if (!vSync && cost == 2)
            Console.WriteLine("burst fps={0} gap={1} peak={2:F2}->{3:F2} waitMs={4:F2}->{5:F2} split={6}",
                fps, gap, baseline.Peak, result.Peak, baseline.Delay, result.Delay, first);
    }

    static void LongBursts(int fps, int gap, int cost, bool split)
    {
        (int first, int peak, double drain) Run(bool protect)
        {
            var d = new Desktop();
            int through = 0, first = 0, peak = 0;
            double released = -1, drain = -1;
            for (int i = 0; i < fps * 10; i++)
            {
                double now = i * 1000.0 / fps;
                if (now < 3000 || now >= 3000 + gap)
                {
                    bool head = released < 0 && now >= 3000;
                    if (head) released = now;
                    through = head && split ? through + 2 : i * 30 / fps;
                }
                int before = d.applied;
                double work = d.Draw(now, through, cost, playing:protect);
                if (released < 0) continue;
                Check(work <= 4, "burst exceeded CPU slice");
                if (now == released && !split) first = d.applied - before;
                peak = Math.Max(peak, d.applied - before);
                if (drain < 0 && now > released + 20 && through - d.applied <= 1)
                    drain = now + work - released;
                double deadline = Math.Max(1300, gap * 30.0 / (fps - 30) + 200);
                if (now >= released + deadline) Check(through - d.applied <= 2, "long recovery stuck");
            }
            Check(drain >= 0, "undrained long burst");
            return (first, peak, drain);
        }
        var before = Run(false);
        var after = Run(true);
        if (!split) Check(after.first == 1, "large first step after network gap");
        Check(after.drain <= before.drain + 210, "excess recovery delay");
        if (cost == 0)
        {
            int bound = gap <= 1000 ? 5 : (int)Math.Ceiling((1000.0 / fps) * (1 / Fast + 96 / 180.0));
            Check(after.peak <= bound && after.peak < before.peak, "unbounded catch-up");
            if (!split) Console.WriteLine("long burst fps={0} gap={1} peakTicks={2}->{3} drainMs={4:F1}->{5:F1}",
                fps, gap, before.peak, after.peak, before.drain, after.drain);
        }
    }

    // Repeated delivery gaps while a focused client keeps
    // painting. The first recovery resets the pose clock, and subsequent
    // gaps arrive too soon for twelve new samples or a one-second timer.
    static void RepeatedBursts()
    {
        foreach (int fps in new[] { 60, 80, 120 })
        foreach (int cost in new[] { 0, 1, 2, 4 })
        {
            var d = new Desktop();
            int through = 0, starts = 0, peak = 0;
            for (int i = 0; i < fps * 7; i++)
            {
                double now = i * 1000.0 / fps;
                double phase = (now - 2000) % 750;
                if (now < 2000 || phase >= 450)
                    through = i * 30 / fps;
                int before = d.applied;
                double work = d.Draw(now, through, cost);
                Check(work <= 4, "repeated burst exceeded CPU budget");
                if (now < 2000) continue;
                if (phase == 450)
                {
                    Check(through - before >= 12 && d.applied == before + 1, "lost repeat protection");
                    starts++;
                }
                peak = Math.Max(peak, d.applied - before);
                // At 60 FPS a four millisecond decode fits only once per
                // paint. Give the real CPU budget time to drain 23 updates.
                if (phase >= 125 && phase < 450)
                    Check(through == d.applied, "debt accumulated across bursts");
            }
            Check(starts == 7 && peak <= 3, "missed repeated delivery");
        }
    }

    static void DeepBurstBoundaries()
    {
        Desktop Warm(bool interrupt = false)
        {
            var d = new Desktop();
            for (int i = 0; i < 400; i++)
                d.Draw(i * 12.5, Math.Min(89, i * 30 / 80), 0, playing:!interrupt || i != 345);
            return d;
        }
        foreach (string reason in new[] { "pause", "unfocused", "interrupted", "draining", "renderer", "depth", "stale" })
        {
            var d = Warm(reason == "interrupted");
            int before = d.applied;
            if (reason == "stale")
                for (int i = 400; i < 560; i++) d.Draw(i * 12.5, before, 0);
            double now = reason == "renderer" ? 5050 : reason == "stale" ? 7000 : 5000;
            d.Draw(now, before + (reason == "depth" ? 97 : 60), 0, reason != "pause",
                reason != "unfocused", draining:reason == "draining");
            Check(!d.Paced && d.applied - before == NativePacing.MaxBatch, "delayed hard recovery " + reason);
        }
        var split = Warm();
        for (int i = 0; i < 5; i++)
            split.Draw(5000 + i * 12.5, 91, 0);
        int first = split.applied;
        split.Draw(5062.5, 151, 0);
        Check(split.applied == first + 1, "lost fragmented release");
    }

    static void BurstBoundaries()
    {
        // Ten slots are queued only for the large-backlog test. Otherwise
        // the gap releases ticks 90..96 as the clock passes 3200 ms.
        Desktop Warm(int fps = 80)
        {
            var d = new Desktop();
            for (int i = 0; i < fps * 32 / 10; i++)
                d.Draw(i * 1000.0 / fps, Math.Min(89, i * 30 / fps), 2);
            Check(d.applied == 89 && d.Pose == 89, "not at the last received endpoint");
            return d;
        }
        void Hard(Desktop d, int through = 96, double now = 3200, bool playing = true, bool smooth = true)
        {
            int before = d.applied;
            d.Draw(now, through, 2, smooth, playing);
            Check(!d.Paced && d.applied - before >= 2, "deferred hard recovery");
        }
        Hard(new Desktop(), 7); // cold start or checkpoint
        Hard(Warm(), 99);
        Hard(Warm(40));
        Hard(Warm(50));
        Hard(Warm(), now: 3250); // the render loop stalled as well
        Hard(Warm(), playing: false);
        Hard(Warm(), smooth: false);
        var deferred = Warm();
        deferred.Draw(3200, 93, 2);
        deferred.Draw(3212.5, 93, 2);
        Hard(deferred, deferred.applied + 6, 3225); // no stale gap credit on a third draw
        var interrupted = Warm();
        interrupted.Draw(3200, 96, 2);
        Check(interrupted.Paced && interrupted.applied == 90, "burst did not start");
        Hard(interrupted, now: 3212.5, playing: false);
        var repeated = Warm();
        for (int i = 256; i < 320; i++)
            repeated.Draw(i * 12.5, Math.Min(113, i * 30 / 80), 2);
        Hard(repeated, 120, 4000); // another burst inside the cooldown
        var saturated = Warm();
        for (int i = 0; i <= 24; i++)
            saturated.Draw(3200 + i * 12.5, saturated.applied + 7, 2);
        Hard(saturated, saturated.applied + 7, 3512.5);
    }

    static void CatchUp(int fps, double cost, bool smooth)
    {
        var desktop = new Desktop();
        double now = 0, stall = 3000, maximum = 0;
        int peak = 0, after = 0, stalls = 0;
        while (now < 40000)
        {
            if (now >= stall) { stalls++; stall += 7000; now += 1500; }
            int through = (int)(now / Fast);
            double work = desktop.Draw(now, through, cost, smooth);
            maximum = Math.Max(maximum, work);
            peak = Math.Max(peak, through - desktop.applied);
            if (stall - now < 500)
                after = Math.Max(after, through - desktop.applied);
            // Measured work delays *the next render*, which can itself add
            // new packets to the queue. Never assume the target FPS is met.
            now += Math.Max(1000.0 / fps, 1000.0 / fps - 3 + work);
        }
        Check(stalls >= 5 && peak >= 40 && after <= 2, "undrained periodic stall");
        if (fps >= 60 && cost <= 6.8)
            Check(maximum <= Math.Max(4, cost), "burst monopolised fast display");
    }

    static void LowToHigh()
    {
        // The initial renderer cannot sustain 30 updates/s even with the
        // maximum 12 updates per paint. Keep all updates and drain in order.
        var d = new Desktop();
        double now = 0;
        while (now < 8000)
        {
            double work = d.Draw(now, (int)(now / Fast), 32);
            now += 100 + work;
        }
        int peak = (int)(now / Fast) - d.applied;
        Console.WriteLine("unserviceable 10 FPS, cost 32ms, backlog=" + peak);
        Check(peak >= 30, "overload not exercised");
        double resume = now;
        while (now - resume < 6500)
        {
            double work = d.Draw(now, (int)(now / Fast), 4);
            Check(work <= 20, "old decode time charged again");
            if (now > resume + 50) Check(work <= 4, "slow budget stuck");
            now += Math.Max(12.5, 9.5 + work);
        }
        Check((int)(now / Fast) - d.applied <= 2, "did not drain after recovery");
    }

    // At one render per second, processing exactly twelve updates before
    // returning to the graphics driver cannot service a normal room. Charge
    // the decoding time to the next frame and include those arrivals too.
    static void RepeatedLongRenders()
    {
        var meter = new NativeCatchUp();
        foreach (int depth in new[]{ 0, 6, 9, 29, 4 })
        {
            meter.Begin(depth, 0);
            Check(!meter.Backlogged, "flashing meter on short burst");
        }
        foreach (int depth in new[]{ 30, 64, 21, 6 })
        {
            meter.Begin(depth, 0);
            Check(meter.Backlogged, "missing backlog indication");
        }
        meter.Begin(5, 0);
        Check(!meter.Backlogged, "stale backlog indication");
        foreach (bool smooth in new[]{true, false})
        foreach (int gap in new[]{400, 600, 1000})
        foreach (int cost in new[]{1, 3, 6})
        {
            var d = new Desktop();
            double now = 0;
            int peak = 0;
            for (int i = 0; i < 100; i++)
            {
                int through = (int)(now / Fast);
                double work = d.Draw(now, through, cost, smooth);
                Check(work <= 240, "excessive background slice");
                peak = Math.Max(peak, through - d.applied);
                if (i == 1) Check(work <= 4 || work <= cost, "one slow render expanded the slice");
                now += gap + work;
            }
            Check(peak <= 40 && ((int)(now / Fast) - d.applied) <= 45,
                  $"sustained render delay lost ground gap={gap} cost={cost} peak={peak}");
            // Resume foreground drawing while packets are still buffered.
            now -= gap - 8;
            for (int i = 0; i < 170; i++)
            {
                double work = d.Draw(now, (int)(now / Fast), cost, smooth);
                Check(work <= Math.Max(4, cost), "charged old render to foreground");
                now += 8 + work;
            }
            Check((int)(now / Fast) - d.applied <= 2, "did not resume foreground");
        }
        Console.WriteLine("PASS repeated long draws, timed catch-up and foreground resume");
    }

    // At end of stream no fresh inputs or arrivals need pacing. Use a
    // synthetic tail like the overloaded software display, with 1402 queued
    // updates and three long graphics stalls inside the 90 second drain.
    static void FinalDraws()
    {
        foreach (bool draining in new[]{false, true})
        {
            var d = new Desktop();
            double now = 0;
            d.Draw(now, 0, 5);
            int stalls = 0;
            for (int i = 0; d.applied < 1402 && i < 1000; i++)
            {
                double gap = i == 1 ? 32400 : i == 8 ? 16550 : i == 16 ? 16200 : 150;
                if (gap > 1000) stalls++;
                now += gap;
                double work = d.Draw(now, 1402, 5, smooth:false, playing:false, draining:draining);
                Check(work <= (draining ? 150 : 60), "excessive work following long render");
                now += work;
            }
            Check(stalls == 3 && d.applied == 1402 && (!draining || now < 90000),
                  $"terminal workload deadline mismatch {draining} {now}");
            Console.WriteLine($"draining={draining} completeMs={now}");
        }
        // A busy room or a single alt-tab must not buy time on a normal
        // foreground window, even if the final marker is already in hand.
        var normal = new Desktop();
        double t = 0;
        for (int i = 0; i < 100; i++)
        {
            t += i == 25 ? 2200 : 8;
            double work = normal.Draw(t, 1402, 2, draining:true);
            Check(work <= 4, "terminal catch-up blocked normal drawing");
            t += work;
        }
    }

    static void RecoveryBoundaries()
    {
        var r = new NativeCatchUp();
        Check(!r.Begin(5, 0), "early recovery");
        r.End(0);
        for (int i = 1; i <= 80; i++)
        {
            Check(r.Begin(5 + i % 2, i * 12.5), "5/6 recovery oscillation");
            Check(!r.AllowExtra(1, 4), "expensive second update");
            Check(r.AllowExtra(1, 2) && !r.AllowExtra(2, 4), "measured decode slice");
            r.End(i * 12.5 + 4);
        }
        Check(!r.Begin(1, 1012.5) && !r.Begin(5, 1025), "no exit from recovery");
        Check(r.Begin(63, 2525) && !r.AllowExtra(1, 4), "one hitch bought another long frame");
        Check(r.Begin(63, 2625) && !r.AllowExtra(1, 1500), "second decode after long checkpoint");

        // A vote holds the stream at the offered tick. Even if arriving
        // in recovery, consume it once, then wait for a real result.
        var d = new Desktop();
        for (int i = 0; i < 100; i++)
            d.Draw(12.5 * i, 30, 4, false);
        Check(d.applied == 30 && d.Draw(60000, 30, 4, false) == 0, "advanced during vote");
        Check(d.Draw(60012.5, 31, 4, false) == 4 && d.applied == 31, "vote result");
        Check(d.Draw(60025, 32, 4) == 4 && d.applied == 32, "failed to restart after vote");
    }

    static void Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        /* desktop */
        Boundaries();
        RecoveryBoundaries();
        RepeatedLongRenders();
        FinalDraws();
        BurstBoundaries();
        DeepBurstBoundaries();
        RepeatedBursts();
        PresentationBoundaries();
        foreach (int cost in new[]{0, 1, 2, 4, 6, 9})
            foreach (int tps in new[]{30, 20, 10, 0})
            {
                foreach (int fps in new[]{80, 120}) DecodeCost(fps, 0, tps, cost);
                foreach (int cap in new[]{60, 80, 90, 120}) DecodeCost(cap, cap, tps, cost);
            }
        LowToHigh();
        foreach (int fps in new[]{10, 30, 60, 80, 120})
            foreach (double cost in new[]{2, 4, 6.8, 13})
                foreach (bool smooth in new[]{true, false}) CatchUp(fps, cost, smooth);
        foreach (int fps in new[]{60, 80, 120})
            foreach (int gap in new[]{1300, 2000, 3000})
                foreach (int cost in new[]{0, 1, 2, 4})
                    foreach (bool split in new[]{false, true}) LongBursts(fps, gap, cost, split);
        foreach (int fps in new[]{80, 120})
        {
            foreach (int gap in new[]{400, 700, 1000})
                foreach (int cost in new[]{0, 1, 2, 4})
                    foreach (bool split in new[]{false, true}) LongBursts(fps, gap, cost, split);
            foreach (int gap in new[]{180, 200, 240})
                foreach (int cost in new[]{2, 4})
                    foreach (bool vSync in new[]{false, true}) ShortBursts(fps, gap, cost, vSync);
            foreach (int first in new[]{1, 4})
                foreach (int cost in new[]{2, 4})
                    foreach (bool vSync in new[]{false, true}) ShortBursts(fps, 200, cost, vSync, first);
            foreach (int tps in new[]{30, 20, 10, 0}) Compare(fps, tps);
            UnevenTicks(fps, 30);
            UnevenTicks(fps, 23);
            LongRoom(fps, 30);
            LongRoom(fps, 10);
        }
    }
}
'''


HOOKS = r'''
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using TABMP.MP;

class DesktopHooks
{
    class Form
    {
        public bool IsDisposed;
        public Form WindowHandle => this;
        public event EventHandler Deactivate;
        public int Subscribers => Deactivate?.GetInvocationList().Length ?? 0;
        public void Blur() => Deactivate?.Invoke(this, EventArgs.Empty);
    }

    static class ReplayClock { public static bool NativeSeat, TestSeat; }
    static class Log { public static void Warn(string message) { } }
    static class DXPlatform { public static Form Current; }
    static class Control { public static object FromHandle(Form form) => form; }
    internal class DXScene { public static DXScene Current = new DXScene(); }
    static class Mayors { public static int RoomRound; }
    class Status
    {
        public bool Focused = true, HostPaused, Saving, Voting, Reconnecting;
        public int Recoveries;
        public Status Elapsed => this;
        public double TotalMilliseconds;
        public bool ShowMoveMarkers, ShowBuildMarkers, OrderMarkers;
        public bool Releasable, Leaving, Released, Draining;
        public bool Leave() => Leaving = true;
        public int Slot;
    }
    Form seatWindow = new Form(), nativeFocusWindow;
    int checkedTick, nativeFocusLost, sampledRecoveries;
    Status seatClock = new Status(), seat = new Status(), Cfg = new Status(), ticket = new Status();
    FrozenStats nativeFrames;
    readonly SeatFrameStats SeatStats = new SeatFrameStats();

    /* watch */

    enum DXKeys { L, ControlKey, ShiftKey }
    static class Driver { public static double WallMs; }
    static class Replay
    {
        public static bool Down;
        public static bool IsRealKeyDown(DXKeys key) => Down;
    }
    bool? released;
    void LeaveNative(bool giveUpSeat) => released = giveUpSeat;
    void ShowNotice(string text, int duration) { }
    /* leave */
    void DepartureKeys()
    {
        var game = new DXGame();
        bool Key(bool down)
        {
            Driver.WallMs += 20;
            Replay.Down = down;
            return CheckNativeLeave(game);
        }
        // Holding the chord, a timeout or a focus change cannot release a seat.
        Check(!Key(true) && !Key(true) && !Key(false));
        Driver.WallMs += 5000;
        Check(!Key(true) && !Key(false));
        game.Focused = false;
        Check(!Key(false));
        game.Focused = true;
        Check(!Key(true) && !Key(false) && released == null);
        Check(Key(true) && released == false && !seat.Leaving);
        released = null;
        seat.Releasable = true;
        Check(!Key(false) && !Key(true) && !Key(false));
        Check(Key(true) && seat.Leaving && released == null);
        Check(Key(false) && released == null);
        seat.Released = true;
        Check(Key(false) && released == true);
    }

    class MessageQueue
    {
        public int Advances;
        public bool Fail;
        public void Advance() { if (Fail) throw new Exception(); Advances++; }
    }
    class Screen
    {
        public MessageQueue Notices;
        public static Screen Live;
        public static Screen Current() => Live;
    }
    static class G
    {
        public static FieldInfo F(string key) => key == "Class54::omessageQueue_0" ?
            typeof(Screen).GetField("Notices") : throw new Exception(key);
        public static MethodInfo M(string key) => key switch {
            "Class54::smethod_1" => typeof(Screen).GetMethod("Current"),
            "ZX.GUI.OMessageQueue::method_1" => typeof(MessageQueue).GetMethod("Advance"),
            _ => throw new Exception(key)
        };
    }
    /* notices */
    void NoticeFrames()
    {
        void PresentMusic() { }
        void Frame(bool paused = false) { /* present */ }
        Frame();
        Screen.Live = new Screen();
        Frame();
        var first = Screen.Live.Notices = new MessageQueue();
        checkedTick = -1;
        Frame();
        checkedTick = 0;
        ReplayClock.TestSeat = true;
        Frame();
        ReplayClock.TestSeat = false;
        Frame(paused: true);
        Check(first.Advances == 0);
        // Frames without fresh packets still have to separate stacked rows.
        Frame(); Frame(); Frame();
        Check(first.Advances == 3);
        first.Fail = true;
        Frame();
        var second = Screen.Live.Notices = new MessageQueue();
        Frame();
        Screen.Live = new Screen { Notices = new MessageQueue() };
        Frame();
        Check(second.Advances == 1 && Screen.Live.Notices.Advances == 1);
    }

    enum CmdKind { Other, HudExecute, HudRightClick }
    class NetCommand { public int Player; public CmdKind Kind; public HudSnapshot Data = new(); }
    class HudSnapshot
    {
        public ulong[] Selection = Array.Empty<ulong>();
        public int CommandId = 42;
        public static int Reads;
        public static HudSnapshot Deserialize(HudSnapshot data) { Reads++; return data; }
    }
    class DXEntity
    {
        public bool Disposed;
        public int CommandId;
    }
    class DXGame
    {
        public static Status Current = new Status();
        public bool Focused = true;
        public readonly Dictionary<ulong, DXEntity> Scene = new();
        public readonly List<ulong> Lookups = new();
        public DXEntity GetEntityByID(ulong id)
        {
            Lookups.Add(id);
            return Scene.TryGetValue(id, out var actor) ? actor : null;
        }
    }
    static class Hud
    {
        public static object Global;
        public static int Calls;
        public static object CommandFromId(int id, IEnumerable<DXEntity> owners)
        {
            Calls++;
            foreach (var actor in owners) {
                Check(!actor.Disposed);
                if (actor.CommandId == id) return actor;
            }
            return Global;
        }
    }
    static class OrderMarkers
    {
        public static object Last;
        public static void OnRightClick(int i, HudSnapshot input, DXGame game) => Last = input;
        public static void OnCommand(int i, object cmd, HudSnapshot input, DXGame game)
        {
            Check(i == 0 && input.CommandId == 42);
            Last = cmd;
        }
    }
    /* feedback */
    bool Parses(NetCommand command)
    {
        int old = HudSnapshot.Reads;
        NativeFeedback(command, new DXGame());
        return HudSnapshot.Reads > old;
    }
    void OwnerLookup()
    {
        Cfg.OrderMarkers = Cfg.ShowMoveMarkers = Cfg.ShowBuildMarkers = true;
        var game = new DXGame();
        var order = new NetCommand { Player = 1, Kind = CmdKind.HudExecute };
        Hud.Global = new object();
        game.Scene.Add(2, new DXEntity { Disposed = true, CommandId = 42 });
        game.Scene.Add(3, new DXEntity());
        game.Scene.Add(4, new DXEntity { CommandId = 42 });
        game.Scene.Add(5, new DXEntity { CommandId = 42 });
        void Apply(ulong[] ids, object expected, string lookups) {
            order.Data.Selection = ids;
            game.Lookups.Clear();
            OrderMarkers.Last = null;
            NativeFeedback(order, game);
            Check(ReferenceEquals(OrderMarkers.Last, expected) && string.Join(",", game.Lookups) == lookups);
        }
        Hud.Calls = 0;
        Apply(Array.Empty<ulong>(), null, "");
        Apply(new ulong[]{1,2}, null, "1,2");
        Check(Hud.Calls == 0);
        Apply(new ulong[]{1,2,3,2,1,3,5,4}, game.Scene[5], "1,2,3,2,1,3,5");
        Apply(new ulong[]{1,2,3,3}, Hud.Global, "1,2,3,3");
        Hud.Global = null;
        Apply(new ulong[]{3,1}, null, "3,1");
        var large = new ulong[4096];
        large[0] = 4;
        Apply(large, game.Scene[4], "4");
        order.Kind = CmdKind.HudRightClick;
        Apply(large, order.Data, "");
        Check(Hud.Calls == 4);
    }

    static void Check(bool ok) { if (!ok) throw new Exception("Unexpected desktop state"); }
    public void Run()
    {
        for (int flags = 0; flags < 8; flags++)
        {
            Cfg.OrderMarkers = (flags & 1) != 0;
            Cfg.ShowBuildMarkers = (flags & 2) != 0;
            Cfg.ShowMoveMarkers = (flags & 4) != 0;
            foreach (var kind in new[] { CmdKind.Other, CmdKind.HudRightClick, CmdKind.HudExecute })
            {
                Check(!Parses(new NetCommand { Player = ticket.Slot, Kind = kind }));
                bool need = Cfg.OrderMarkers && (kind == CmdKind.HudRightClick ? Cfg.ShowMoveMarkers :
                    kind == CmdKind.HudExecute && (Cfg.ShowMoveMarkers || Cfg.ShowBuildMarkers));
                Check(Parses(new NetCommand { Player = ticket.Slot + 1, Kind = kind }) == need);
            }
        }
        OwnerLookup();
        NoticeFrames();
        WatchNativeFocus();
        ReplayClock.NativeSeat = ReplayClock.TestSeat = true;
        WatchNativeFocus();
        Check(seatWindow.Subscribers == 0);
        ReplayClock.TestSeat = false;
        WatchNativeFocus();
        WatchNativeFocus();
        Check(seatWindow.Subscribers == 1);
        double frameTime = 0;
        SeatStats.Begin(frameTime, 0, 1);
        void Draw(double gap = 10)
        {
            SeatStats.ResetWindow();
            seatClock.TotalMilliseconds += gap;
            NativeDrawn(DXScene.Current);
            SeatStats.Begin(frameTime += gap, 0, 1);
        }
        Draw(); Draw();
        bool Active() => SeatStats.NativeWindow(100, 30, 22, 0, true).Contains("nativeActive=1 ");
        Check(Active());
        // Alt-tab can stop all paints before the driver closes the sample.
        // Even when the next OnRender already sees focus again, the previous
        // interval must be rejected and the draw interrupt preserved.
        SeatStats.ResetWindow();
        SeatStats.NativeDrawn(true, false);
        seatWindow.Blur();
        Check(NativeInterrupted());
        if (NativeInterrupted()) SeatStats.InterruptNative();
        SeatStats.Begin(frameTime += 1000, 0, 1);
        Check(!Active() && NativeInterrupted());
        Draw(1000);
        Check(!Active());
        seat.Recoveries++; Draw(2000);
        Check(!Active());
        seat.Voting = true; Draw(); Check(!Active()); seat.Voting = false; Draw(); Check(!Active());
        seat.Saving = true; Draw(); Check(!Active()); seat.Saving = false; Draw(); Check(!Active());
        seat.HostPaused = true; Draw(); Check(!Active()); seat.HostPaused = false; Draw(); Check(!Active());
        seat.Reconnecting = true; Draw(); Check(!Active()); seat.Reconnecting = false; Draw(); Check(!Active());
        Mayors.RoomRound = 1; Draw(); Check(!Active()); Mayors.RoomRound = 0; Draw(); Check(!Active());
        Draw(1500);
        Check(Active());
        string result = nativeFrames.Report();
        Check(result.Contains(" intervals=2 ") && result.Contains(" maxFrameMs=1500.0") &&
              result.Contains(" focusedMs=1510.0 "));
        StopNativeFocus();
        StopNativeFocus();
        Check(seatWindow.Subscribers == 0);
        DepartureKeys();
    }
}
'''
