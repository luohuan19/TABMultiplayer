using System;
using TABMP.MP;

// Use synthetic frame times. The tests exercise scheduling without sleeping,
// opening a window or running the game.
internal static class SeatPacingTests
{
    const double Step = 1000.0 / 30;

    static void Check(bool ok, string what)
    {
        if (!ok) throw new Exception("Seat pacing: " + what);
    }

    static SeatPacing Start(double first)
    {
        var pacing = new SeatPacing();
        Check(pacing.Ready(0, 0, 1), "tick zero delayed");
        pacing.Took(0, 0);
        Check(pacing.Ready(1, first, 1), "first live tick delayed");
        pacing.Took(1, first);
        return pacing;
    }

    static void Boundaries()
    {
        foreach (var (queued, budget) in new[] { (0, 1), (1, 1), (2, 1), (3, 1), (4, 1), (6, 1),
                     (7, 3), (19, 3), (20, 6), (180, 6) })
        {
            Check(SeatPacing.Budget(queued) == budget, "budget for " + queued);
            int slowBudget = queued >= 4 && queued <= 6 ? 2 : budget;
            Check(SeatPacing.Budget(queued, slow: true) == slowBudget, "slow budget for " + queued);
        }
        Check(!SeatPacing.AllowExtra(1, 2, 0, 0), "joined before a paced tick");
        Check(SeatPacing.AllowExtra(1, 3, 2, 10), "small batch rejected");
        Check(!SeatPacing.AllowExtra(1, 3, 2, 20), "ignored expensive tick");
        Check(SeatPacing.AllowExtra(1, 7, 2, 100), "stale slow tick blocked recovery");
        Check(!SeatPacing.AllowExtra(1, 33, 18, 1), "ignored elapsed time");
        Check(!SeatPacing.AllowExtra(2, 32, 10, 10), "predicted join exceeded budget");
        Check(SeatPacing.AllowExtra(5, 60, 80, 20), "failed to protect the verification window");

        const double first = 12000;
        var pacing = Start(first);
        Check(pacing.Ready(2, first + 2, 3), "backlog not released");
        Check(!pacing.Ready(2, first + 2, 2), "early release without backlog");
        Check(!pacing.Ready(2, first + Step - 1.1, 1), "outside early tolerance");
        Check(pacing.Ready(2, first + Step - 0.9, 1), "missed early tolerance");
        // No frame is taken during these polls, even after the deadline.
        for (int i = 34; i <= 48; i++) pacing.Ready(2, first + i, 0);
        Check(pacing.Ready(2, first + 49, 1), "empty polls moved the deadline");
        pacing.Took(2, first + 49);
        Check(Math.Abs(pacing.VisualStart(first + 49) - (first + Step)) < 0.001,
            "moderately late packet discarded the visual phase");
        Check(!pacing.Ready(3, first + 2 * Step - 2, 1), "next tick too early");
        double early = first + 2 * Step - 0.5;
        Check(pacing.Ready(3, early, 1), "small delay shifted the clock");
        pacing.Took(3, early);
        Check(pacing.VisualStart(early) == early, "visual phase starts in the future");

        foreach (int late in new[] { 99, 101 })
        {
            var clock = Start(0);
            double now = Step + late;
            Check(clock.Ready(2, now, 1), "delayed tick did not run");
            clock.Took(2, now);
            double expected = late < 100 ? now - 20 : now;
            Check(Math.Abs(clock.VisualStart(now) - expected) < 0.001, "visual jump after a stall");
            Check(clock.Ready(3, now, 1) == (late < 100), "unexpected reset at +" + late);
            Check(clock.Ready(3, now + Step, 1), "reset did not resume");
        }
    }

    static void Cadence(int fps)
    {
        // A slightly early render occasionally misses the tick. The next
        // deadline must stay on the original 30 Hz clock over two minutes.
        var pacing = Start(0);
        int taken = 0;
        for (int frame = 1; frame <= fps * 120; frame++)
        {
            double jitter = frame % 7 == 1 ? 2 : frame % 7 == 2 ? -2 : 0;
            double now = frame * 1000.0 / fps + jitter;
            if (!pacing.Ready(taken + 2, now, 1)) continue;
            double late = now - (taken + 1) * Step;
            Check(late >= -1.001 && late <= 1000.0 / fps + 4.001, "clock drift at " + fps + " Hz");
            pacing.Took(taken + 2, now);
            taken++;
        }
        Check(taken == 3600, "lost ticks at " + fps + " Hz");
    }

    static void ShortBurst(int fps, int burst)
    {
        // An isolated render hitch queues several ticks. Regular 30 Hz
        // delivery continues while the display consumes the burst.
        var pacing = Start(0);
        pacing.FrameBudget(0, 0);
        int taken = 0, total = burst + 30;
        for (int frame = 0; frame <= fps * 2; frame++)
        {
            double now = burst * Step + frame * 1000.0 / fps;
            int queued = Math.Min(total, burst + frame * 30 / fps) - taken;
            Check(pacing.FrameBudget(queued, now) == 1, "short burst forced a join at " + fps);
            if (queued > 0 && pacing.Ready(taken + 2, now, queued))
            {
                pacing.Took(taken + 2, now);
                taken++;
                queued--;
            }
            if (frame >= 8) Check(queued <= 2, "short burst did not drain at " + fps);
        }
        Check(taken == total, "short burst lost its tail");
    }

    static void NetworkBurst(int fps, int pauseMs, double tickMs)
    {
        // Ordered TCP delivery, including a gap and a burst,
        // then exactly paced traffic. The last packet has no successor.
        int[] delays = { 0, 9, 25, 1, 39, 0 };
        var arrivals = new double[150];
        for (int i = 0; i < arrivals.Length; i++)
        {
            double due = (i + 1) * Step;
            double arrive = due < 1000 ? due + delays[i % delays.Length] : Math.Max(1000 + pauseMs, due);
            arrivals[i] = i == 0 ? arrive : Math.Max(arrive, arrivals[i - 1]);
        }
        var pacing = Start(0);
        int delivered = 0, taken = 0, peak = 0, largestBatch = 0;
        int joins = 0, emptyJoins = 0;
        for (int frame = 1; frame <= fps * 5.15; frame++)
        {
            double now = frame * 1000.0 / fps;
            while (delivered < arrivals.Length && arrivals[delivered] <= now) delivered++;
            int buffered = delivered - taken;
            peak = Math.Max(peak, buffered);
            int budget = pacing.FrameBudget(buffered, now);
            int batch = 0;
            double elapsed = 0;
            while (batch < budget)
            {
                // The driver joins the task before the next Step checks Ready.
                if (batch > 0)
                {
                    if (!SeatPacing.AllowExtra(batch, delivered - taken, elapsed, tickMs)) break;
                    joins++;
                    elapsed += tickMs;
                }
                if (delivered == taken || !pacing.Ready(taken + 2, now + elapsed, delivered - taken))
                {
                    if (batch > 0) emptyJoins++;
                    break;
                }
                pacing.Took(taken + 2, now + elapsed);
                taken++;
                batch++;
            }
            Check(batch * tickMs <= 1000.0 / fps, "batch exceeded synthetic render interval");
            largestBatch = Math.Max(largestBatch, batch);
            // With three frames buffered the clock must release at least one.
            if (now >= 1000 + 2 * pauseMs) Check(delivered - taken <= 2, "backlog persisted after network recovered");
        }
        Check(emptyJoins == 0, "joined without starting another tick");
        if (pauseMs == 500)
            Check(peak >= 15 && joins == 0 && largestBatch == 1, "fast display blocked on a half-second burst");
        else
            Check(peak == 34 && joins > 0 && largestBatch == 2, "34 queued ticks were not spread across renders");
        Check(taken == arrivals.Length, "last queued ticks did not drain");
    }

    static void SlowDisplay()
    {
        // A display that drops to 30 FPS must not retain a small backlog
        // indefinitely. Return to single steps when rendering speeds up.
        var pacing = Start(0);
        int pending = 6;
        for (int i = 0; i < 20; i++)
        {
            int budget = pacing.FrameBudget(pending, i * Step);
            int consumed = budget == 2 && SeatPacing.AllowExtra(1, pending - 1, 1, 10) ? 2 : 1;
            pending += 1 - consumed;
        }
        Check(pending == 3, "30 Hz queue did not recover");
        Check(pacing.FrameBudget(6, 19.5 * Step) == 1, "slow budget persisted on a fast display");

        // Four new ticks per render (7.5 FPS), 12 ms of work per tick.
        // A strict time budget alone would leave the seat further behind.
        pacing = Start(0);
        int queued = 34, peak = queued;
        for (int frame = 0; frame < 120; frame++)
        {
            int budget = pacing.FrameBudget(queued, frame * 4 * Step);
            int batch = 1;
            while (batch < budget &&
                   SeatPacing.AllowExtra(batch, queued - batch, (batch - 1) * 12, 12))
                batch++;
            queued += 4 - batch;
            peak = Math.Max(peak, queued);
        }
        Check(peak >= 60 && peak < AuthorityWire.Window, "slow display exhausted verification window");
    }

    static void PaintDuringInput()
    {
        var clock = new SeatPaintPacing(60);
        Check(!clock.Input(200) && !clock.Input(300), "scheduled before first paint");
        clock.RenderStarted(500);
        Check(!clock.Input(520), "one isolated keyboard or mouse message forced a paint");
        Check(clock.Input(521), "missed sustained input");
        for (int i = 0; i < 38; i++)
            Check(!clock.Input(522 + i * 3), "posted multiple callbacks during a burst");
        Check(clock.Take(638) && !clock.Take(638), "posted request was not one-shot");
        Check(!clock.Input(639), "busy retry after unsuccessful paint");
        Check(clock.Input(655), "suppressed a later attempt");
        clock.RenderStarted(656);
        Check(!clock.Take(658), "stale callback repainted a fresh frame");
        Check(!clock.Input(659) && !clock.Input(672), "advanced the paint target");
        Check(clock.Input(673) && clock.Take(674), "missed next deadline");

        // Replay the 39 extra input polls observed over ~120 ms. Emulate
        // servicing the posted paint just after the message handler returns.
        clock.RenderStarted(1000);
        int paints = 0;
        for (int i = 1; i <= 39; i++)
        {
            double t = 1000 + 3 * i;
            if (!clock.Input(t)) continue;
            Check(clock.Take(t + .1), "lost paint on a busy message queue");
            clock.RenderStarted(t + .2);
            paints++;
        }
        Check(paints == 6, "lost render opportunities or scheduled an input-rate paint loop");
    }

    static void FastInput(int fps)
    {
        var clock = new SeatPaintPacing(fps);
        clock.RenderStarted(0);
        Check(!clock.Input(7) && !clock.Input(8), "requested too early");
        Check(clock.Input(9) && !clock.Input(10) && clock.Take(10), "failed to coalesce inputs");
        clock.RenderStarted(11);
        Check(clock.Input(22), "missed a continuing burst spanning two renders");
        clock.RenderStarted(23);
        Check(!clock.Take(24), "stale paint after a natural render");
        Check(!clock.Input(60) && !clock.Input(100), "isolated inputs formed a burst");
        Check(clock.Input(103) && clock.Take(104), "did not resume after idle");
        Check(!clock.Input(110) && clock.Input(113), "unbounded retry without a render");

        // Include 8 ms of non-input work after every render. Model the
        // first extra poll 3 ms later, with the normal limiter still active.
        double now = 0;
        using var limiter = new SeatFrameLimiter(fps, () => now, ms => now += ms);
        clock = new SeatPaintPacing(fps);
        limiter.Wait();
        clock.RenderStarted(0);
        for (int frame = 0; frame < 180; ++frame)
        {
            double start = now;
            now += 11;
            if (frame == 0)
            {
                Check(!clock.Input(now), "first isolated event forced paint");
                now += 3;
            }
            Check(clock.Input(now) && clock.Take(now), "waited for a second event on every frame");
            limiter.Wait();
            Check(now - start >= (fps == 0 ? 0 : 1000.0 / fps) - .001, "bypassed the limiter");
            clock.RenderStarted(now);
        }
        // The first isolated input costs 14 ms even at a 12.5 ms cap.
        // Every subsequent paint should meet that cap without drift.
        if (fps == 80) Check(Math.Abs(now - (14 + 179 * 12.5)) < .001, "80 FPS input cadence drifted");
        else Check(180000 / now >= 80, "lost high-refresh request cadence");
    }

    static void AfterHitch(int fps)
    {
        var pacing = new SeatPacing();
        double now = 0;
        for (int i = 0; i < fps; ++i) pacing.FrameBudget(2, now += 1000.0 / fps);
        now += 1633;
        int pending = 51;
        for (int i = 0; i < fps * 3 && pending > 2; i++)
        {
            Check(pacing.FrameBudget(pending, now) == 1, "forced a join after a stall");
            pending += (i + 1) * 30 / fps - i * 30 / fps - 1;
            now += 1000.0 / fps;
        }
        Check(pending == 2, "failed to drain a 51-tick backlog");
        Check(pacing.FrameBudget(60, now) == 6, "ignored urgent backlog");
        for (int i = 0; i < 10; ++i) pacing.FrameBudget(15, now += 40);
        Check(pacing.FrameBudget(15, now + 40) == 3, "did not resume multi-step recovery when slow");
    }

    static void ContinuousDrag(int fps)
    {
        var clock = new SeatPaintPacing(fps);
        clock.RenderStarted(0);
        clock.RenderFinished(32);
        Check(!clock.Input(33), "isolated input started an extra render");
        for (int i = 1; i <= 30; i++)
        {
            double start = i * 34;
            clock.RenderStarted(start);
            clock.RenderFinished(start + 32);
            Check(clock.Input(start + 33), "lost one-poll drag over a slow render");
            Check(clock.Take(start + 33), "failed to service one-poll drag");
        }
        clock.RenderStarted(1054);
        clock.RenderFinished(1086);
        Check(!clock.Input(1187), "bridged an idle input gap");
        clock.RenderStarted(1188);
        clock.RenderFinished(1450);
        Check(!clock.Input(1451), "bridged a long stall");
    }

    // Replay an ordered stream at a fixed display cadence. Only the visual
    // clock may change: the control must admit every packet on the same draw.
    static void SlowPoses(int fps, int tps)
    {
        var control = Start(0);
        var clock = Start(0);
        int taken = 0, legacyHeld = 0, held = 0;
        double anchor = clock.StartPose(0, true), previous = 0, previousLegacy = 0, legacyAnchor = 0;
        for (int frame = 1; frame <= fps * 10; frame++)
        {
            double now = frame * 1000.0 / fps;
            double delta = clock.PoseElapsed(now - anchor);
            double pose = taken * Step + Math.Clamp(delta, 0, Step);
            double old = taken * Step + Math.Clamp(now - legacyAnchor, 0, Step);
            Check(pose >= previous - .0001 && pose <= (taken + 1) * Step + .0001,
                "pose rewound or went beyond the next tick");
            if (frame > fps * 2)
            {
                if (pose - previous < .01) held++;
                if (old - previousLegacy < .01) legacyHeld++;
            }
            previous = pose;
            previousLegacy = old;
            int queued = frame * tps / fps - taken;
            long next = taken + 2;
            Check(clock.Ready(next, now, queued) == control.Ready(next, now, queued),
                "visual clock changed gameplay timing");
            if (queued == 0 || !clock.Ready(next, now, queued)) continue;
            clock.Took(next, now);
            control.Took(next, now);
            anchor = clock.StartPose(now, queued >= 3);
            legacyAnchor = control.VisualStart(now);
            taken++;
        }
        Check(taken == 10 * tps, "delayed a packet");
        if (tps == 30)
            Check(held == legacyHeld && clock.PosePeriodMs == Step, "normal cadence changed");
        else
            Check(legacyHeld > 0 && held * 2 < legacyHeld, "slow presentation still stalls");
        Console.WriteLine($"POSE fps={fps} tps={tps} samples={8 * fps} oldHeld={legacyHeld} held={held}");
        clock.StartPose(11000, false);
        Check(clock.PosePeriodMs == Step, "pause treated as a tick interval");
        for (int i = 1; i <= 9; i++) clock.StartPose(11000 + 90 * i, false);
        Check(Math.Abs(clock.PoseElapsed(45) - Step / 2) < .001, "wrong animation speed");
        clock.StartPose(11820, true);
        Check(clock.PosePeriodMs == Step, "kept slow pose during catch-up");
    }

    static void UnevenPoses()
    {
        var clock = Start(0);
        double now = 0;
        clock.StartPose(now, true);
        foreach (double dt in new[] { Step, Step, 120, 9, Step, Step, Step, Step, Step, Step, Step, Step })
        {
            clock.StartPose(now += dt, false);
            Check(clock.PosePeriodMs == Step, "isolated hitch slowed normal motion");
        }
        for (int i = 0; i < 24; ++i)
        {
            double start = clock.StartPose(now += i % 2 == 0 ? 75 : 105, false);
            if (i < 5) continue;
            Check(start == now && Math.Abs(clock.PosePeriodMs - 90) < .001,
                "uneven slow arrival lost the measured pace");
        }
        for (int i = 0; i < 6; ++i) clock.StartPose(now += Step, false);
        Check(clock.PosePeriodMs == Step, "kept slow pace after delivery recovered");
    }

    // Synthetic 32 FPS / 11 TPS. Draws can stall and packets can arrive
    // together. Compare display times before admitting the next tick.
    static void IrregularSlowPoses()
    {
        int[] draws = { 21, 26, 37, 19, 31, 43, 20, 20, 22, 19, 25, 28, 17, 29, 90, 53 };
        int[] gaps = { 83, 65, 97, 125, 77, 85, 60, 150, 83, 93, 82 };
        var clock = Start(0);
        var control = Start(0);
        int now = 0, arrival = gaps[0], delivered = 0, taken = 0, held = 0, oldHeld = 0;
        double anchor = clock.StartPose(0, true), oldAnchor = 0, previous = 0, oldPrevious = 0;
        for (int i = 0; i < 320; ++i)
        {
            now += draws[i % draws.Length];
            double pose = taken * Step + Math.Clamp(clock.PoseElapsed(now - anchor), 0, Step);
            double old = taken * Step + Math.Clamp(now - oldAnchor, 0, Step);
            Check(pose >= previous - .0001, "irregular display went backwards");
            if (now > 2000 && pose - previous < .01) held++;
            if (now > 2000 && old - oldPrevious < .01) oldHeld++;
            previous = pose;
            oldPrevious = old;
            while (arrival <= now) arrival += gaps[++delivered % gaps.Length];
            int queued = delivered - taken;
            int next = taken + 2;
            bool ready = clock.Ready(next, now, queued);
            Check(ready == control.Ready(next, now, queued), "irregular display changed tick admission");
            if (!ready || queued == 0) continue;
            clock.Took(next, now);
            control.Took(next, now);
            anchor = clock.StartPose(now, queued >= 3);
            oldAnchor = control.VisualStart(now);
            taken++;
        }
        Check(now == 10000 && taken == 110, "irregular stream lost a tick");
        Check(oldHeld > 0 && held * 2 < oldHeld, "irregular slow presentation still stalls");
        Console.WriteLine($"POSE synthetic irregular samples=256 oldHeld={oldHeld} held={held}");
    }

    internal static void Run()
    {
        IrregularSlowPoses();
        UnevenPoses();
        foreach (int fps in new[] { 0, 60, 80, 90, 120 }) ContinuousDrag(fps);
        foreach (int fps in new[] { 30, 60, 90 })
            foreach (int tps in new[] { 11, 15, 22, 30 }) SlowPoses(fps, tps);
        PaintDuringInput();
        foreach (int fps in new[] { 0, 80, 90, 120 }) FastInput(fps);
        foreach (int fps in new[] { 50, 80, 120 }) AfterHitch(fps);
        Boundaries();
        foreach (int fps in new[] { 60, 75, 80, 90, 120, 144 })
        {
            Cadence(fps);
            for (int burst = 4; burst <= 6; burst++) ShortBurst(fps, burst);
            NetworkBurst(fps, 500, 0);
        }
        NetworkBurst(30, 1100, 10);
        SlowDisplay();
    }
}
