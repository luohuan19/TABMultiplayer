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
    static bool batch, audit, mixedRoutes;
    static int offered, used, errors, rejected;

    internal static void InstallRoutes(Harmony h)
    {
        string mode = Environment.GetEnvironmentVariable("TABMP_PROBE_BATCH_ROUTES");
        if (mode != "1" && mode != "audit") return;
        audit = mode == "audit";
        mixedRoutes = Environment.GetEnvironmentVariable("TABMP_PROBE_MIXED_ROUTES") == "1";
        grid = AccessTools.Field(typeof(PathFinderFast), "mGrid");
        if (grid?.FieldType != typeof(uint[,])) return;
        var method = AccessTools.Method(typeof(PathFinderFast), nameof(PathFinderFast.FindPath),
            new[] { typeof(Point), typeof(Point), typeof(uint), typeof(bool) });
        try
        {
            h.Patch(method, prefix: new HarmonyMethod(typeof(Paths), nameof(Offer)),
                postfix: audit ? new HarmonyMethod(typeof(Paths), nameof(Check)) : null);
            batch = true;
        }
        catch (Exception e)
        {
            if (audit) throw;
            Log.Warn("Route batching unavailable: " + e.GetType().Name);
        }
    }

    internal static void ReportRoutes()
    {
        if (!batch) return;
        Log.Info($"NATIVE ROUTES audit={audit} searched={offered} accepted={used} stale={rejected} errors={errors}");
        if (audit && (errors != 0 || used == 0)) throw new InvalidOperationException("Route comparison failed or no samples");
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
        internal bool Ready;

        internal void Set(Request r)
        {
            Request = r;
            Start = r.Origin;
            End = r.Destiny;
            Mask = r.Mask;
            Ready = false;
        }
    }

    const int Capacity = 16;
    static readonly Job[] jobs = new Job[Capacity];
    static int count;
    static uint[,] copy;
    static PathFinderFast owner;
    static int limit, estimate, expectedEstimate;
    static bool zero, diagonals, heavy, punish, ties;
    [ThreadStatic] static PathFinderFast worker;
    [ThreadStatic] static uint[,] bound;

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

    static bool Eligible(Request r)
    {
        if (r.Cancel || r.CellSize != 1 || !r.NearPath || r.MaxNodes.HasValue) return false;
        // Short cached requests usually never reach the finder. The busiest
        // wave also sends uncached requests to many different nearby cells.
        int minimum = mixedRoutes && !r.UseCache ? 10 : 80;
        return Math.Abs((long)r.Origin.X - r.Destiny.X) >= minimum ||
               Math.Abs((long)r.Origin.Y - r.Destiny.Y) >= minimum;
    }

    static void AddRoute(Request r)
    {
        var job = jobs[count] ??= new Job();
        count++;
        job.Set(r);
    }

    static void Collect(Queue<Request> queue)
    {
        int scanned = 0;
        foreach (var r in queue)
        {
            if (count == Capacity || ++scanned > 48) break;
            if (!Eligible(r) || r.Mask != current.Mask || (!mixedRoutes && r.Destiny != current.Destiny)) continue;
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
        // Earlier jobs share the cell size and mask, but not necessarily
        // the destination. Apply the live destination test to those too.
        for (int i = 0; i < pending; i++)
            if (jobs[i].End.InRange(r.Destiny, radius) && jobs[i].Start.DistanceFast(r.Origin) < radius) return true;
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

    static void Search(int i)
    {
        var job = jobs[i];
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
            for (int i = 1; i < count; i++)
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
        TilePhase.ParallelFor(count, Search, TilePhase.Threads);
        offered += count;
        for (int i = 0; i < count; i++)
            if (!jobs[i].Ready) errors++;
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
        if (!Eligible(r) || !near || start != r.Origin || end != r.Destiny || mask != r.Mask) return true;
        if (pf.DebugProgress || pf.DebugFoundPath || pf.Formula != HeuristicFormula.Fast) return true;
        int at = 0;
        while (at < count && jobs[at].Request != r) at++;
        if (at == count)
        {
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
        if (audit)
        {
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
            if (expected == null) return;
            int i = 0;
            for (; i < expected.Count; i++)
                if (expected[i].X != __result[i].X || expected[i].Y != __result[i].Y ||
                    expected[i].PX != __result[i].PX || expected[i].PY != __result[i].PY) break;
            if (i == expected.Count) return;
        }
        if (++errors <= 5) Log.Warn($"Route mismatch tick={SimContext.Tick} points={expected?.Count}/{__result?.Count} estimate={__state.Estimate}/{__instance.HeuristicEstimate}");
    }
}
