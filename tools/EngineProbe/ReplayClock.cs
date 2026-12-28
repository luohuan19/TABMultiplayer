using System;
using System.Diagnostics;
using System.Threading;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.MP;
using TABMP.Sim;

namespace TABMP;

// Offline only. After loading, run the lockstep driver on the engine thread without
// returning to the window loop. Keep the original tick, physics, and checksum code.
internal static class ReplayClock
{
    static bool active;
    static long limit;
    static bool accelerated;
    static bool headless;
    static bool recording;
    static bool capture, resume, recover;
    static bool warmProjectile;
    internal static bool RestoringCheckpoint => resume;
    internal static bool Streaming { get; private set; }
    internal static bool Seat { get; private set; }
    internal static bool Display { get; private set; }
    internal static bool Native { get; private set; }
    internal static bool NativeSeat => Native && Seat;
    internal static bool MeasureNative { get; private set; }
    internal static bool TestSeat { get; private set; }
    internal static bool SmoothSeat { get; private set; }
    // The desktop scheduler stays active even with visual interpolation off.
    internal static bool PerformanceSeat { get; private set; }
    internal static bool Benchmark { get; private set; }
    internal static bool Extending { get; private set; }
    internal static bool Sampling { get; private set; }
    internal static bool Unlimited { get; private set; }
    internal static bool Optimize => Streaming && !Seat && !AuthorityBenchmark.Baseline;
    internal static Func<DXEntity, bool> IsUnit { get; private set; }

    public static void Install(Config cfg)
    {
        string mode = Environment.GetEnvironmentVariable("TABMP_ENGINE_PROBE");
        recording = mode == "headless-record";
        capture = mode == "headless-capture";
        resume = mode == "headless-resume";
        recover = mode == "headless-recover";
        warmProjectile = mode == "headless-warm-projectile";
        Sampling = mode == "headless-sample";
        Extending = mode == "headless-extend" || Sampling;
        Benchmark = mode == "headless-benchmark" || Extending;
        TestSeat = mode == "headless-seat";
        Display = mode == "desktop-frozen";
        Seat = TestSeat || Display || mode == "desktop-authority";
        Native = (mode == "headless-benchmark" && Environment.GetEnvironmentVariable("TABMP_PROBE_NATIVE") == "1") ||
                 (TestSeat || mode == "desktop-authority" || (mode == "headless-authority" &&
            Environment.GetEnvironmentVariable("TABMP_AUTHORITY_ROOM") == "1")) &&
            NativeRecall.Enabled;
        MeasureNative = NativeSeat && !TestSeat && Environment.GetEnvironmentVariable("TABMP_PROBE_VISUAL") == "1";
        SmoothSeat = Seat && !TestSeat && !Display && Environment.GetEnvironmentVariable("TABMP_SEAT_CLASSIC") != "1";
        PerformanceSeat = SmoothSeat && Environment.GetEnvironmentVariable("TABMP_SEAT_PERFORMANCE") == "1";
        Streaming = mode == "headless-authority" || Benchmark || Seat;
        headless = (Streaming && (!Seat || TestSeat)) || warmProjectile || recording || capture || resume || recover ||
                   mode == "headless" || mode == "headless-fast";
        if (!headless && !Seat && mode != "clock" && mode != "clock-fast") return;
        Unlimited = cfg.MaxTicks == 0 && (Seat || (mode == "headless-authority" &&
            Environment.GetEnvironmentVariable("TABMP_AUTHORITY_ROOM") == "1" &&
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TABMP_CLOUD_STORAGE"))));
        if (cfg.Mode != (recording || Display ? Mode.Record : Mode.Replay) || (!Unlimited && cfg.MaxTicks <= 0) || cfg.MaxTicks > 100000 ||
            cfg.LiveInput || cfg.CameraJitter != 0 || !cfg.QuitAtEnd || cfg.ResultDialog)
            throw new InvalidOperationException("The clock probe requires a bounded unattended offline run.");
        if (recording) ProbeRecording.Validate(cfg);
        if (Display) Session.ValidateDisplay(cfg);
        if (Streaming && ((!Benchmark && !Unlimited && !Display && cfg.MaxTicks < 240) || cfg.ChecksumInterval != 1 || cfg.Bot ||
                          cfg.TwoProcess || !string.IsNullOrEmpty(cfg.Reference)))
            throw new InvalidOperationException("Authority probe requires a fresh baseline and per-tick checksums.");
        if (Streaming && !Seat) AuthorityBenchmark.Configure(cfg, Benchmark);
        // The unattended launcher enables stack walks for transient IDs and
        // scene touches. These can run under the ID lock during combat. Keep
        // the actual tick checks, order log, and timing counters in all modes.
        if ((Optimize || SmoothSeat || Display || NativeSeat) && Environment.GetEnvironmentVariable("TABMP_ROOM_TRACE") != "1")
            cfg.Diagnostics = false;
        accelerated = Streaming || capture || resume || recover || mode == "clock-fast" || mode == "headless-fast";
        // Session.Pump can make the level ready in the middle of a desktop
        // frame. Keep pacing on there so Step only establishes its time anchor.
        // Enabling fast replay early lets that frame consume tick zero.
        cfg.Fast = false;
        cfg.TicksPerFrame = cfg.FramesPerTick = 1;
        limit = cfg.MaxTicks;
        var h = new Harmony("tabmp.diagnostics.clock");
        h.Patch(AccessTools.Method(typeof(Replay), nameof(Replay.Execute)),
            postfix: new HarmonyMethod(typeof(ProbeRecording), nameof(ProbeRecording.Dispatched)));
        if (headless) NullPlatform.Install();
        if (Native)
        {
            if (cfg.NoFog || cfg.ShowFullMap || !cfg.GridFix)
                throw new InvalidOperationException("Native rooms need shared fog and the original resource grid");
            NativeWorld.Install(h);
            if (!NativeSeat && !Unlimited) FireClock.Install(h);
            if (Optimize) RouteHeap.Install(h);
            if (Optimize) Paths.InstallRoutes(h);
            if (NativeSeat) NativeArmyCounters.Install(h);
            if (NativeSeat && SmoothSeat) NativeCamera.Install(h);
            NativeMinimap.Install(h);
            NativeEvents.Install(h, !NativeSeat);
            NativeMusic.Install(h, !NativeSeat);
            NativeEffects.Install(h, !NativeSeat);
        }
        if (Seat)
        {
            Session.InstallSeat(h, cfg);
            return; // Keep the ordinary window, input and render loop.
        }
        var render = AccessTools.Method(typeof(DXGame), "OnRender", Type.EmptyTypes)
            ?? throw new MissingMethodException("DXGame.OnRender");
        h.Patch(render, prefix: new HarmonyMethod(typeof(ReplayClock), nameof(BeforeRender)));
        Log.Info($"CLOCK PROBE armed, accelerated={accelerated}, limit={limit}");
    }

    // The desktop keeps its own render loop. Prepare once after loading the
    // world, before connecting, so the first orders don't pay all the JIT cost.
    internal static void PrepareDesktop()
    {
        if (!SmoothSeat) return;
        if (SimContext.InSim || Driver.TicksRun != 0)
            throw new InvalidOperationException("Desktop preparation requires an idle world at tick zero");
        IsUnit = EntityChecks.TypeTest<DXEntity>(Hud.ZXEntityType);
        OrderWarmup.Prepare(true);
        SeatInterpolation.Prepare();
    }

    static bool BeforeRender()
    {
        if (active) throw new InvalidOperationException("Unexpected nested render during clock test");
        if (!Session.LockstepRunning || !(DXScene.Current?.RootObject is DXIsometricGridObject))
            return true;
        active = true;
        try
        {
            Run(DXGame.Current);
        }
        catch (Exception ex)
        {
            Log.Error("CLOCK PROBE stopped", ex);
        }
        // Both completed recordings and FinishReplay exit explicitly.
        Environment.Exit(3);
        return false;
    }

    static void Run(DXGame game)
    {
        Engine.WaitForGameLogic.Invoke(game, null);
        Smooth.End();
        long first = Driver.TicksRun;
        if (first != 0)
            throw new InvalidOperationException($"Replay advanced {first} ticks before takeover");
        if (Optimize)
        {
            IsUnit = EntityChecks.TypeTest<DXEntity>(Hud.ZXEntityType);
            if (Native)
                TilePhase.IsColonist = EntityChecks.TypeTest<DXEntity>(G.T("ZX.Entities.Colonist"));
        }
        if (Streaming) OrderWarmup.Prepare(Optimize && !AuthorityBenchmark.Cold);
        if (warmProjectile)
        {
            // A template created on the first shot can consume a simulation ID
            // on a tile worker. Compare a cold process with one that already
            // has the template, without changing the recorded ID or commands.
            long nextId = SimContext.NextId;
            if (SimContext.InSim || Session.Instance.Coop ||
                !(G.M("ZX.Entities.Proyectile::smethod_0").Invoke(null, null) is DXEntityTemplate) ||
                SimContext.NextId != nextId)
                throw new InvalidOperationException("Unexpected projectile template initialization");
            Log.Info($"CLOCK PROBE projectile template ready before tick 0, NextId={nextId}");
        }
        if (accelerated) Session.Instance.Cfg.Fast = true;
        if (recording) ProbeRecording.Begin(Session.Instance);
        long handoff = -1;
        long proofEnd = -1;
        if (resume || recover)
        {
            handoff = Session.Instance.ArmContinuation(resume);
            first = Driver.TicksRun;
        }
        long previous = first;
        long progressAt = 0;
        bool reported = false;
        if (headless) NullPlatform.Report();
        var timer = Stopwatch.StartNew();
        Log.Info($"CLOCK PROBE took over at {first}, thread={Thread.CurrentThread.ManagedThreadId}");
        if (Extending)
        {
            Session.Instance.RunAuthorityExtension(game, limit);
            return;
        }
        if (Benchmark)
        {
            Session.Instance.RunAuthorityBenchmark(game, limit);
            return;
        }
        if (Streaming)
        {
            Session.Instance.RunAuthorityProbe(game, limit);
            return;
        }
        while (Session.LockstepRunning && ReferenceEquals(game, DXGame.Current))
        {
            Driver.OnFrame(game);
            Engine.WaitForGameLogic.Invoke(game, null);
            long tick = Driver.TicksRun;
            if (tick == previous)
            {
                if (tick == handoff && Driver.DeferredRanFor == tick)
                {
                    proofEnd = Session.Instance.BeginVerification(tick, resume);
                    handoff = -1;
                    progressAt = timer.ElapsedMilliseconds;
                    continue;
                }
                if (tick == proofEnd && Driver.DeferredRanFor == tick)
                {
                    Session.Instance.ReleaseContinuation(tick, resume);
                    proofEnd = -1;
                    progressAt = timer.ElapsedMilliseconds;
                    continue;
                }
                // One more driver call delivers the last deferred checksum.
                // The stock replay exits from Pump on the following call.
                if (headless && !recording && !reported && tick == limit && Driver.DeferredRanFor == tick)
                {
                    ProbeRecording.Replayed(Session.Instance);
                    if (capture) Session.Instance.CaptureContinuation(tick);
                    reported = true;
                    progressAt = timer.ElapsedMilliseconds;
                }
                if (timer.ElapsedMilliseconds - progressAt > 15000)
                    throw new TimeoutException($"No tick progress at {tick}");
                Thread.Sleep(1);
                continue;
            }
            if (tick != previous + 1 || tick > limit)
                throw new InvalidOperationException($"Unexpected tick advance from {previous} to {tick}");
            previous = tick;
            progressAt = timer.ElapsedMilliseconds;
            if (headless && tick == limit) NullPlatform.Report();
            if (tick == limit || (tick - first) % 300 == 0)
                Log.Info($"CLOCK PROBE tick={tick} advanced={tick-first} elapsedMs={progressAt} TPS={(tick-first)/timer.Elapsed.TotalSeconds:F3}");
            if (recording)
            {
                if (tick == limit) ProbeRecording.Finish(Session.Instance, game, tick);
                else ProbeRecording.Order(Session.Instance, tick);
            }
        }
    }
}
