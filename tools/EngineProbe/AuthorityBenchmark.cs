using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using DXVision;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

// Options apply only to a private server test or to its recorded command journal.
internal static class AuthorityBenchmark
{
    internal static bool Baseline { get; private set; }
    internal static bool Paced { get; private set; }
    internal static bool ExportView { get; private set; }
    internal static int LiveSeats { get; private set; }
    internal static int NativeSeats { get; private set; }
    internal static int RoundTripMs { get; private set; }
    internal static bool Spectator { get; private set; }
    internal static bool RoomTiming { get; private set; }
    internal static bool Cold { get; private set; }
    internal static bool Smooth { get; private set; }
    internal static int Workers { get; private set; }
    internal static ProbeSnapshots Snapshots { get; private set; }
    internal static long Sorted, Skipped;

    static int Option(string name, int max)
    {
        string value = Environment.GetEnvironmentVariable("TABMP_PROBE_" + name) ?? "0";
        if (value.Length != 1 || value[0] < '0' || value[0] > '0' + max)
            throw new InvalidDataException("Invalid benchmark option " + name);
        return value[0] - '0';
    }

    internal static void Configure(Config cfg, bool benchmark)
    {
        Snapshots = ReplayClock.Extending ? null : ProbeSnapshots.Open(cfg.MaxTicks);
        Workers = Option("WORKERS", 4);
        Baseline = Option("BASELINE", 1) == 1;
        Paced = benchmark && Option("PACED", 1) == 1;
        Cold = benchmark && Option("COLD", 1) == 1;
        ExportView = benchmark && Option("VIEW", 1) == 1;
        LiveSeats = benchmark ? Option("LIVE", 6) : 0;
        NativeSeats = benchmark ? Option("NATIVE_SEATS", AuthorityWire.MaxPlayers) : 0;
        if (NativeSeats > 0)
        {
            string setting = Environment.GetEnvironmentVariable("TABMP_PROBE_RTT_MS") ?? "40";
            if (!ReplayClock.Native || !Paced || Cold || Baseline || !int.TryParse(setting,
                    System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                    out int latency) || latency < 0 || latency > 1000)
                throw new InvalidDataException("Native seat benchmark requires pacing and 0-1000 ms RTT");
            RoundTripMs = latency;
        }
        Spectator = benchmark && Option("SPECTATOR", 1) == 1;
        RoomTiming = benchmark && !ReplayClock.Extending && Option("ROOM_TIMING", 1) == 1;
        if (RoomTiming && !Paced) throw new InvalidDataException("Room timing requires pacing");
        if (Spectator && (!Paced || Cold || Baseline || ExportView || LiveSeats > 0))
            throw new InvalidDataException("Spectator requires a dedicated paced optimized benchmark");
        if (LiveSeats > 0 && (!Paced || Cold || Baseline || ExportView))
            throw new InvalidDataException("Live readers require a paced optimized benchmark without capture");
        if (ExportView && (Cold || Baseline))
            throw new InvalidDataException("View export requires the optimized benchmark");
        Smooth = Option("SMOOTH", 1) == 1;
        if (Smooth && (Baseline || (benchmark && !Paced)))
            throw new InvalidDataException("Smoothing requires a paced optimized server");
        // --parallel can change the update order. Only change the number of
        // workers available to maps that already use the tiled algorithm.
        if (Workers > 0) cfg.Parallel = Workers;
        else if (!Baseline && cfg.Parallel == 0 && Environment.ProcessorCount == 4)
            cfg.Parallel = 3; // Four-core headless server: no rendering thread to reserve.
        if (benchmark) cfg.Profile = true;
    }

    internal static bool NeedsSort(Checksum.Row[] rows, int count)
    {
        if ((ReplayClock.Optimize || ReplayClock.SmoothSeat) && EntityChecks.StrictlyOrdered(rows, count))
        {
            Skipped++;
            return false;
        }
        Sorted++;
        return true;
    }
}

public sealed partial class Session
{
    // Map loading can leave a large transient graph for the first full GC.
    // Only run at the boundary before admission, never in a simulation tick.
    static void CollectAfterNativeLoad()
    {
        if (!ReplayClock.Native || !ReplayClock.Optimize) return;
        if (Environment.GetEnvironmentVariable("TABMP_PROBE_SERVER_GC") == "1")
            Log.Info($"LOAD GC server={System.Runtime.GCSettings.IsServerGC}");
        if (Environment.GetEnvironmentVariable("TABMP_PROBE_COLLECT_LOAD") != "1") return;
        const long MiB = 1024L * 1024;
        long before = GC.GetTotalMemory(false) / MiB;
        if (before < 1024) return;
        long start = Stopwatch.GetTimestamp();
        GC.Collect();
        long elapsed = (Stopwatch.GetTimestamp() - start) * 1000 / Stopwatch.Frequency;
        Log.Info($"LOAD GC beforeMiB={before} afterMiB={GC.GetTotalMemory(false) / MiB} elapsedMs={elapsed}");
    }

    // Use the same unpaced Driver and the two frame calls used by the server.
    // Only the transport and the arrival schedule are replaced by the journal.
    internal void RunAuthorityBenchmark(DXGame game, long limit)
    {
        if (!Replaying || Coop || Lock.NextTick != 0 || _lastTick != limit - 1 ||
            _refHashes.Count != limit || _refCmds.Count == 0 || EndGame.Active ||
            _refCmds.Any(kv => kv.Key <= 0 || kv.Key >= limit || kv.Value.Skip(1).Any(l => l.Count > 0)))
            throw new InvalidDataException("Expected a complete authority journal starting at tick zero");
        var empty = new List<NetCommand>();
        var work = new long[limit];
        var elapsed = new long[limit];
        int workers = AuthorityBenchmark.Workers;
        int baseline = AuthorityBenchmark.Baseline ? 1 : 0;
        int paced = AuthorityBenchmark.Paced ? 1 : 0;
        AuthorityBenchmark.Sorted = AuthorityBenchmark.Skipped = 0;
        var view = AuthorityBenchmark.ExportView ? new ViewTrace() : null;
        using var live = AuthorityBenchmark.LiveSeats > 0 ? new ViewLive(_runDir, AuthorityBenchmark.LiveSeats, 6) : null;
        live?.Start();
        using var spectator = AuthorityBenchmark.Spectator ? new SpectatorFeed(_runDir, limit) : null;
        if (ReplayClock.Native)
        {
            if (view != null || live != null || spectator != null || baseline != 0)
                throw new InvalidOperationException("Native publication needs a dedicated optimized run");
            nativeWorld = new NativeWorld(game, Checksum.Take(-1), true);
            CollectAfterNativeLoad();
            AuthorityBenchmark.Sorted = AuthorityBenchmark.Skipped = 0; // timed ticks only
        }
        using var fanout = AuthorityBenchmark.NativeSeats > 0
            ? new NativeFanout(AuthorityBenchmark.NativeSeats, AuthorityBenchmark.RoundTripMs) : null;
        var publishUs = live == null && spectator == null && nativeWorld == null ? null : new long[limit];
        OrderTrace.Start();
        Log.Info($"BENCH START workers={workers} baseline={baseline} paced={paced}");
        if (AuthorityBenchmark.RoomTiming) Log.Info("BENCH ROOM TIMING periodicSnapshots=0");
        double due = 0;
        var pacing = AuthorityBenchmark.Smooth ? new AuthorityPacing() : null;
        if (ReplayClock.Native) FireClock.Begin(_recDir, _runDir);
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < limit; i++)
        {
            bool physics = pacing != null && Driver.AuthorityPhysicsDue(i);
            if (paced != 0) PaceAuthority(clock, ref due, pacing, i, physics);
            long start = clock.ElapsedTicks;
            var orders = _refCmds.TryGetValue(i, out var phases) ? phases[0] : empty;
            if (nativeWorld != null) NativeDispatch.Begin(i, orders);
            ulong hash = AuthorityStep(game, i, orders);
            if (!_refHashes.TryGetValue(i, out var expected) || expected.Hash != hash)
                throw new InvalidDataException($"Authority benchmark mismatch at tick {i}");
            var packet = AuthorityWire.Complete(i, hash, orders);
            view?.Record(i);
            if (publishUs != null)
            {
                long copyStart = clock.ElapsedTicks;
                if (nativeWorld != null)
                    packet = nativeWorld.Write(i, hash, packet, NativeDispatch.Receipts(i, orders));
                fanout?.Publish(i, hash, packet);
                live?.Publish(Checksum.Get(i));
                spectator?.Publish(game, i);
                publishUs[i] = (clock.ElapsedTicks - copyStart) * 1000000 / Stopwatch.Frequency;
            }
            long end = clock.ElapsedTicks;
            pacing?.Observe(i, physics, orders.Count != 0, (end - start) * 1000.0 / Stopwatch.Frequency);
            elapsed[i] = end * 1000000 / Stopwatch.Frequency;
            work[i] = elapsed[i] - start * 1000000 / Stopwatch.Frequency;
            // The live server reanchors after first-frame admission. Here
            // there is no network wait, but keep the same first interval.
            if (i == 0 && paced != 0) due = clock.Elapsed.TotalMilliseconds + 1000.0 / 30;
        }
        clock.Stop();
        if (ReplayClock.Native) FireClock.Finish();
        Paths.ReportRoutes();
        if (fanout != null)
        {
            fanout.Finish();
            Log.Info("NATIVE FANOUT " + fanout.Summary);
        }
        live?.Finish();
        spectator?.Dispose();
        if (publishUs != null)
        {
            Array.Sort(publishUs);
            string name = nativeWorld != null ? "NATIVE BENCH" : (spectator == null ? "VIEW" : "SPECTATOR");
            if (nativeWorld != null) Log.Info("NATIVE SOURCE " + nativeWorld.Summary);
            Log.Info($"{name} PUBLISH ticks={limit} p95Us={publishUs[(95 * limit - 1) / 100]} maxUs={publishUs[limit-1]}");
        }
        if (pacing != null) Log.Info(pacing.Report);
        ReportElapsed(clock, limit);
        Log.Info($"BENCH END tileWorkers={TilePhase.Threads} sorted={AuthorityBenchmark.Sorted} skipped={AuthorityBenchmark.Skipped}");
        NullPlatform.Report();
        ProbeRecording.Replayed(this);
        // Avoid per-tick disk I/O for the benchmark itself. The normal run
        // writer keeps every checksum and bucket, plus periodic snapshots
        // unless room timing has explicitly disabled that diagnostic.
        using (var file = new StreamWriter(Path.Combine(_runDir, "benchmark.csv")))
        {
            file.WriteLine("tick,work_us,elapsed_us");
            for (int i = 0; i < limit; i++) file.WriteLine($"{i},{work[i]},{elapsed[i]}");
        }
        OrderTrace.Write(_runDir);
        view?.Write(_runDir);
        FinishReplay("single-engine authority benchmark");
    }
}
