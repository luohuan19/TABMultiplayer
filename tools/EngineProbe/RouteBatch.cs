using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using Algorithms;
using DXVision;
using HarmonyLib;
using TABMP.MP;
using Request = DXVision.DXWorldGrid.PathFindingRequest;

namespace TABMP.Sim;

// Only the raw finder can run ahead. The live FIFO, random streams, callbacks,
// cache and conversion to world points always run once on the coordinator.
public static partial class Paths
{
    [ThreadStatic] static Request current;
    static FieldInfo grid;
    static FieldInfo threadResult;
    static bool assistRoutes;
    static int assistedBatches;
    static bool batch, audit, allowMixed, mixedRoutes, dedupRoutes, allowBurst, burstRoutes;
    static bool peakRoutes;
    static int peakBatches, peakReordered;
    static int offered, used, errors, rejected, duplicates, saved;
    static int auditRequested, auditMatched;

    internal static void InstallRoutes(Harmony h)
    {
        string mode = Environment.GetEnvironmentVariable("TABMP_PROBE_BATCH_ROUTES");
        if (mode != "1" && mode != "audit") return;
        batch = false;
        audit = mode == "audit";
        allowMixed = Environment.GetEnvironmentVariable("TABMP_PROBE_MIXED_ROUTES") == "1";
        allowBurst = Environment.GetEnvironmentVariable("TABMP_PROBE_ROUTE_BURST") == "1";
        peakRoutes = Environment.GetEnvironmentVariable("TABMP_PROBE_ROUTE_PEAK") == "1";
        dedupRoutes = Environment.GetEnvironmentVariable("TABMP_PROBE_ROUTE_DEDUP") == "1" &&
                      typeof(PathFinderNode).IsValueType;
        try
        {
            // Copying the path after FindPath returns cannot protect a shared
            // scratch list from another worker clearing it during the search.
            var result = typeof(PathFinderFast).GetField("_Result", BindingFlags.DeclaredOnly |
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);
            if (result?.FieldType != typeof(List<PathFinderNode>) ||
                (result.IsStatic && !result.IsDefined(typeof(ThreadStaticAttribute), false)))
                throw new InvalidOperationException("Unknown or shared PathFinderFast._Result storage");
            threadResult = result.IsStatic ? result : null;
            assistRoutes = Environment.GetEnvironmentVariable("TABMP_PROBE_ROUTE_ASSIST") == "1" &&
                           (threadResult == null || !threadResult.IsInitOnly);
            grid = AccessTools.Field(typeof(PathFinderFast), "mGrid");
            if (grid?.FieldType != typeof(uint[,]))
                throw new InvalidOperationException("Unknown PathFinderFast.mGrid storage");
            var method = AccessTools.Method(typeof(PathFinderFast), nameof(PathFinderFast.FindPath),
                new[] { typeof(Point), typeof(Point), typeof(uint), typeof(bool) });
            h.Patch(method, prefix: new HarmonyMethod(typeof(Paths), nameof(Offer)),
                postfix: audit ? new HarmonyMethod(typeof(Paths), nameof(Check)) : null);
            batch = true;
        }
        catch (Exception e)
        {
            if (audit) throw;
            Log.Warn("Route batching unavailable: " + e.GetType().Name + " " + e.Message);
        }
    }

    internal static void ReportRoutes()
    {
        if (!batch) return;
        Log.Info($"NATIVE ROUTES audit={audit} searched={offered} accepted={used} stale={rejected} errors={errors}");
        if (RouteHeap.StepsEnabled)
        {
            Log.Info($"NATIVE ROUTE STEPS hits={RouteHeap.StepHits}");
            if (audit && RouteHeap.StepHits == 0) throw new InvalidOperationException("No step table samples");
        }
        if (dedupRoutes) Log.Info($"NATIVE ROUTE DEDUP duplicates={duplicates} saved={saved}");
        if (assistRoutes) Log.Info($"NATIVE ROUTE ASSIST batches={assistedBatches}");
        if (peakRoutes) Log.Info($"NATIVE ROUTE PEAK batches={peakBatches} reordered={peakReordered}");
        if (audit)
        {
            Log.Info($"NATIVE ROUTE AUDIT requested={auditRequested} matched={auditMatched}");
            if (errors != 0 || auditRequested == 0 || auditMatched != auditRequested)
                throw new InvalidOperationException("Route comparison failed, incomplete or no samples");
        }
    }

    static List<Point> SearchRoute(Request pr, PathFinderFast pf)
    {
        if (batch) current = pr;
        try
        {
            return DXWorldGrid.FindPath(pr.CellSize, pf, pr.Origin, pr.Destiny, pr.Mask, pr.NearPath, pr.MaxNodes, pr.UseCache);
        }
        finally
        {
            current = null;
            if (owner == pf && pf != null) expectedEstimate = pf.HeuristicEstimate;
        }
    }

    // One snapshot per batch. Workers touch private finder scratch only. A
    // callback can cancel, replace or enqueue a request, or alter the map.
    // Match every input again when the live wrapper reaches the raw search.
    sealed class Job
    {
        internal Request Request;
        internal Point Start, End;
        internal uint Mask;
        internal List<PathFinderNode> Nodes;
        internal int Estimate;
        internal int DuplicateOf;
        internal bool Ready;

        internal void Set(Request r)
        {
            Request = r;
            Start = r.Origin;
            End = r.Destiny;
            Mask = r.Mask;
            DuplicateOf = -1;
            Ready = false;
        }
    }

    const int Capacity = 16, Lookahead = 48;
    static readonly Job[] jobs = new Job[Lookahead];
    static readonly int[] uniqueRoutes = new int[Capacity];
    static int count;
    static uint[,] copy;
    static PathFinderFast owner;
    static int limit, estimate, expectedEstimate;
    static bool zero, diagonals, heavy, punish, ties;
    [ThreadStatic] static PathFinderFast worker;
    [ThreadStatic] static uint[,] bound;

    // Audit must recognize the private finder even on the coordinator,
    // which can run a job inside the live finder's prefix.
    internal static bool IsRouteWorker(PathFinderFast pf) => pf != null && ReferenceEquals(worker, pf);

    static void BeginRoutes()
    {
        ClearRoutes();
        // Only long routes can start a burst batch. Keep that decision
        // for the entire drain, even as the backlog shrinks.
        int pending = batch && (allowMixed || allowBurst) ? Pending : 0;
        mixedRoutes = batch && allowMixed && pending <= Capacity;
        burstRoutes = batch && allowBurst && pending > Capacity;
    }

    static void ClearRoutes()
    {
        while (count > 0)
        {
            var job = jobs[--count];
            job.Request = null;
            job.Nodes = null;
        }
        owner = null;
    }

    static bool Eligible(Request r, bool joining = false)
    {
        if (r.Cancel || r.CellSize != 1 || !r.NearPath || r.MaxNodes.HasValue) return false;
        // Short cached requests usually never reach the finder. The busiest
        // wave also sends uncached requests to many different nearby cells.
        int minimum = (mixedRoutes || joining && peakRoutes && burstRoutes) && !r.UseCache ? 10 : 80;
        long x = Math.Abs((long)r.Origin.X - r.Destiny.X);
        long y = Math.Abs((long)r.Origin.Y - r.Destiny.Y);
        if (x >= minimum || y >= minimum) return true;
        // A diagonal approach may be long despite both axes falling short.
        // Both operands are now below minimum, so the square is safe.
        return burstRoutes && r.UseCache && x * x + y * y >= minimum * minimum;
    }

    static void AddRoute(Request r)
    {
        var job = jobs[count] ??= new Job();
        count++;
        job.Set(r);
    }

    static void Collect(Queue<Request> queue)
    {
        int scanned = 0, candidates = burstRoutes ? Lookahead : Capacity;
        foreach (var r in queue)
        {
            if (count == candidates || ++scanned > Lookahead) break;
            if (!Eligible(r, true)) continue;
            if (!peakRoutes || !(mixedRoutes || burstRoutes))
            {
                if (r.Mask != current.Mask || (!mixedRoutes && r.Destiny != current.Destiny)) continue;
            }
            AddRoute(r);
        }
    }

    // The live cache still decides every hit, including the nearest origin
    // and tie order. This read-only check only declines speculative work.
    // Do not hold the queue lock while walking the cache.
    static bool LikelyHit(Request r, int pending)
    {
        if (!r.UseCache) return false;
        int radius = DXMath.Limit(1, r.Origin.DistanceFast(r.Destiny) / 10, 12);
        // Earlier jobs share the cell size but can have different masks.
        for (int i = 0; i < pending; i++)
            if (jobs[i].Mask == r.Mask && jobs[i].End.InRange(r.Destiny, radius) &&
                jobs[i].Start.DistanceFast(r.Origin) < radius) return true;
        for (int i = _cache.First, n = _cache.Count; n > 0; n--)
        {
            var route = _cache.Rows[i];
            if (route.CellSize == r.CellSize && route.Mask == r.Mask &&
                route.Destiny.InRange(r.Destiny, radius) &&
                route.Origin.DistanceFast(r.Origin) < radius) return true;
            if (++i == _cache.Rows.Length) i = 0;
        }
        return false;
    }

    // The coordinator filters the FIFO and cache first. Only the raw searches
    // share a snapshot. Every original job still reaches the live guards.
    static int SelectRoutes()
    {
        int unique = 0;
        for (int i = 0; i < count; i++)
        {
            var job = jobs[i];
            for (int j = 0; j < unique; j++)
            {
                int index = uniqueRoutes[j];
                var other = jobs[index];
                if (job.Start != other.Start || job.End != other.End || job.Mask != other.Mask) continue;
                job.DuplicateOf = index;
                break;
            }
            if (job.DuplicateOf < 0) uniqueRoutes[unique++] = i;
        }
        return unique;
    }

    // Move only indices for the worker pool. The longest routes usually
    // visit more cells. Dispatch them first to avoid a long final job
    // holding up the whole batch. Equal distances retain FIFO order.
    static long DistanceSquared(Job job)
    {
        long x = (long)job.End.X - job.Start.X, y = (long)job.End.Y - job.Start.Y;
        if (Math.Abs(x) > int.MaxValue || Math.Abs(y) > int.MaxValue) return long.MaxValue;
        return x * x + y * y;
    }

    static void OrderSearches(int searches)
    {
        if (!dedupRoutes)
            for (int i = 0; i < searches; i++) uniqueRoutes[i] = i;
        peakBatches++;
        if (searches <= TilePhase.Threads || (assistRoutes && TilePhase.Threads == 3 && searches == 4)) return;
        bool moved = false;
        for (int i = 1; i < searches; i++)
        {
            int index = uniqueRoutes[i], j = i;
            long distance = DistanceSquared(jobs[index]);
            while (j > 0 && DistanceSquared(jobs[uniqueRoutes[j - 1]]) < distance)
            {
                uniqueRoutes[j] = uniqueRoutes[j - 1];
                j--;
            }
            uniqueRoutes[j] = index;
            if (i != j) moved = true;
        }
        if (moved) peakReordered++;
    }

    static void Search(int i)
    {
        var job = jobs[dedupRoutes || peakRoutes ? uniqueRoutes[i] : i];
        try
        {
            if (bound != copy)
            {
                worker = new PathFinderFast(copy);
                bound = copy;
            }
            worker.ModeAvailableCellsAreZero = zero;
            worker.Formula = HeuristicFormula.Fast;
            worker.Diagonals = diagonals;
            worker.HeavyDiagonals = heavy;
            worker.PunishChangeDirection = punish;
            worker.TieBreaker = ties;
            worker.HeuristicEstimate = estimate;
            worker.SearchLimit = limit;
            // The list belongs to the engine's thread and is reused.
            var path = worker.FindPath(job.Start, job.End, job.Mask, true);
            job.Nodes = path == null ? null : new List<PathFinderNode>(path);
            job.Estimate = worker.HeuristicEstimate;
            job.Ready = true;
        }
        catch (Exception)
        {
            worker = null;
            bound = null;
            // The live call will do its own search, including error handling.
        }
    }

    // The coordinator is inside the live finder's prefix. Use its fourth
    // core only for raw jobs on a separate finder. A thread-static result
    // list may still belong to the previous live call, so detach it before
    // the workers start and restore the original on every exit.
    static void RunSearches(int searches)
    {
        if (!assistRoutes || searches < 4 || TilePhase.Threads != 3)
        {
            TilePhase.ParallelFor(searches, Search, TilePhase.Threads);
            return;
        }
        var original = threadResult?.GetValue(null);
        threadResult?.SetValue(null, new List<PathFinderNode>());
        try
        {
            TilePhase.ParallelFor(searches, Search, TilePhase.Threads, TilePhase.WaitPhase.Routes);
            assistedBatches++;
        }
        finally { threadResult?.SetValue(null, original); }
    }

    static void StartBatch(PathFinderFast pf)
    {
        ClearRoutes();
        AddRoute(current);
        lock (_lock)
        {
            Collect(_high);
            Collect(_normal);
        }
        if (count < 2) return;
        lock (_cache)
        {
            int keep = 1;
            // Only selected misses occupy one of the 16 search slots. A
            // dense prefix of cache hits can otherwise strand a long tail.
            for (int i = 1; i < count && keep < Capacity; i++)
            {
                if (LikelyHit(jobs[i].Request, keep)) continue;
                var next = jobs[i];
                jobs[i] = jobs[keep];
                jobs[keep++] = next;
            }
            while (count > keep) jobs[--count].Request = null;
        }
        if (count < 2) return;
        var cells = grid.GetValue(pf) as uint[,];
        if (cells == null || cells.Length == 0 || cells.Length > 1024 * 1024) return;
        if (copy == null || cells.GetLength(0) != copy.GetLength(0) || cells.GetLength(1) != copy.GetLength(1))
            copy = (uint[,])cells.Clone();
        else Array.Copy(cells, copy, cells.Length);
        owner = pf;
        zero = pf.ModeAvailableCellsAreZero;
        diagonals = pf.Diagonals;
        heavy = pf.HeavyDiagonals;
        punish = pf.PunishChangeDirection;
        ties = pf.TieBreaker;
        estimate = expectedEstimate = pf.HeuristicEstimate;
        limit = pf.SearchLimit;
        int searches = dedupRoutes ? SelectRoutes() : count;
        if (peakRoutes) OrderSearches(searches);
        bool prepare = RouteHeap.StepsEnabled && burstRoutes && !zero && diagonals && !punish && searches >= 4;
        for (int i = 1; prepare && i < count; ++i)
            if (jobs[i].Mask != jobs[0].Mask) prepare = false;
        if (prepare) RouteHeap.PrepareSteps(copy, jobs[0].Mask);
        try { RunSearches(searches); }
        finally { if (prepare) RouteHeap.EndSteps(); }
        offered += searches;
        duplicates += count - searches;
        // Copy before returning the first result. A live consumer can mutate
        // its list, and a failed search must leave every dependent job unready.
        for (int i = 0; i < count; i++)
        {
            var job = jobs[i];
            if (job.DuplicateOf < 0)
            {
                if (!job.Ready) errors++;
                continue;
            }
            var first = jobs[job.DuplicateOf];
            if (!first.Ready) continue;
            job.Nodes = first.Nodes == null ? null : new List<PathFinderNode>(first.Nodes);
            job.Estimate = first.Estimate;
            job.Ready = true;
        }
    }

    static unsafe bool SameGrid(PathFinderFast pf)
    {
        var cells = grid.GetValue(pf) as uint[,];
        if (cells == null || cells.GetLength(0) != copy.GetLength(0) ||
            cells.GetLength(1) != copy.GetLength(1)) return false;
        fixed (uint* a = cells, b = copy)
            return NativeCells.FirstChange(a, b, 0, cells.Length) == cells.Length;
    }

    static bool Offer(PathFinderFast __instance, Point __0, Point __1, uint __2, bool __3,
        ref List<PathFinderNode> __result, out Job __state)
    {
        __state = null;
        if (current == null || __instance == worker || TilePhase.Threads < 2 || TilePhase.InTile) return true;
        try
        {
            return TryOffer(__instance, __0, __1, __2, __3, ref __result, ref __state);
        }
        catch (Exception e)
        {
            ClearRoutes();
            copy = null;
            if (++errors <= 3) Log.Warn("Route fallback: " + e.GetType().Name);
            return true;
        }
    }

    static bool TryOffer(PathFinderFast pf, Point start, Point end, uint mask, bool near,
        ref List<PathFinderNode> nodes, ref Job check)
    {
        var r = current;
        if (!Eligible(r, true) || !near || start != r.Origin || end != r.Destiny || mask != r.Mask) return true;
        if (pf.DebugProgress || pf.DebugFoundPath || pf.Formula != HeuristicFormula.Fast) return true;
        int at = 0;
        bool outstanding = false;
        while (at < count && jobs[at].Request != r)
        {
            var job = jobs[at++];
            var queued = job.Request;
            if ((burstRoutes || peakRoutes) && job.Ready && queued != null && !queued.Cancel &&
                queued.Status != Request.TStatus.Finished) outstanding = true;
        }
        if (at == count)
        {
            // A newly inserted priority request, a different mask or an
            // unexpected cache miss runs live without restarting the batch.
            // Cancelled requests and completed cache hits never call Offer.
            // A shorter cross-mask route can join a burst already in flight,
            // but cannot initiate speculative work on its own.
            if (outstanding || !Eligible(r)) return true;
            StartBatch(pf);
            at = 0;
        }
        var result = jobs[at];
        result.Request = null;
        if (!result.Ready) return true;
        // GOG Fast uses the incoming estimate as the only open node's F,
        // then replaces it on expansion. Carry the outgoing value forward,
        // but never assume an intervening callback left it alone. A search
        // without an expansion may still carry its original estimate.
        if (owner != pf || result.Start != start || result.End != end || result.Mask != mask ||
            pf.HeuristicEstimate != expectedEstimate ||
            (pf.HeuristicEstimate != estimate && (result.Nodes == null || result.Nodes.Count < 2)) ||
            pf.SearchLimit != limit || pf.ModeAvailableCellsAreZero != zero ||
            pf.Diagonals != diagonals || pf.HeavyDiagonals != heavy ||
            pf.PunishChangeDirection != punish || pf.TieBreaker != ties || !SameGrid(pf))
        {
            rejected++;
            return true;
        }
        used++;
        if (result.DuplicateOf >= 0) saved++;
        if (audit)
        {
            // A throw in the original finder can skip the Harmony postfix
            // even if the game later handles the exception and keeps playing.
            auditRequested++;
            check = result;
            return true;
        }
        pf.HeuristicEstimate = result.Estimate;
        nodes = result.Nodes;
        return false;
    }

    static void Check(PathFinderFast __instance, List<PathFinderNode> __result, Job __state)
    {
        if (__state == null) return;
        var expected = __state.Nodes;
        if (__state.Estimate == __instance.HeuristicEstimate && expected?.Count == __result?.Count)
        {
            if (expected == null) { auditMatched++; return; }
            int i = 0;
            for (; i < expected.Count; i++)
                if (expected[i].X != __result[i].X || expected[i].Y != __result[i].Y ||
                    expected[i].PX != __result[i].PX || expected[i].PY != __result[i].PY) break;
            if (i == expected.Count) { auditMatched++; return; }
        }
        if (++errors <= 5) Log.Warn($"Route mismatch tick={SimContext.Tick} points={expected?.Count}/{__result?.Count} estimate={__state.Estimate}/{__instance.HeuristicEstimate}");
    }
}
