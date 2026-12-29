"""Exercise the staged FIFO and the raw-finder patch with a reusable scratch list."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_paths


@skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
class RouteBatchTests(TestCase):
    def test_callbacks_cache_stale_jobs_and_audit(self):
        self.run_finder(HARNESS)

    def test_reference_nodes_disable_deduplication(self):
        self.run_finder(HARNESS.replace('record struct PathFinderNode', 'record class PathFinderNode'))

    def test_instance_scratch_permits_batching(self):
        self.run_finder(HARNESS.replace('[ThreadStatic] static List<PathFinderNode> _Result;',
                                        'List<PathFinderNode> _Result;'))

    def test_shared_or_unknown_scratch_falls_back_and_rejects_audit(self):
        for kind, source in (
                ('shared', HARNESS.replace('[ThreadStatic] static List<PathFinderNode> _Result;',
                                           'static List<PathFinderNode> _Result;')),
                ('unknown', HARNESS.replace('List<PathFinderNode> _Result;', 'object _Result;')),
                ('missing', HARNESS.replace(' _Result;', ' _Other;').replace('(_Result ??=', '(_Other ??='))):
            with self.subTest(kind=kind):
                self.run_finder('#define UNSAFE_SCRATCH\n' + source)

    def run_finder(self, source):
        here = Path(__file__).resolve().parent
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            paths = root / 'Paths.cs'
            shutil.copyfile(here.parents[1] / 'mod/TABMP.LS2/TABMP.Sim/Paths.cs', paths)
            prepare_paths.apply(paths)
            prepare_paths.install_batches(paths)
            shutil.copyfile(here / 'RouteBatch.cs', root / 'RouteBatch.cs')
            (root / 'Program.cs').write_text(source, encoding='utf-8')
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<AllowUnsafeBlocks>true</AllowUnsafeBlocks><OutputType>Exe</OutputType>'
                '<NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using Algorithms;
using HarmonyLib;
using TABMP.Sim;
using Request = DXVision.DXWorldGrid.PathFindingRequest;

namespace HarmonyLib
{
    public record HarmonyMethod(Type Type, string Name);
    public static class AccessTools
    {
        public static FieldInfo Field(Type t, string n) => t.GetField(n, BindingFlags.NonPublic | BindingFlags.Instance);
        public static MethodInfo Method(Type t, string n, Type[] args) => t.GetMethod(n, args);
    }
    public class Harmony
    {
        public static bool Compare;
        public static int Patches;
        public void Patch(MethodInfo m, HarmonyMethod prefix, HarmonyMethod postfix)
        {
            Patches++;
            if (m == null || prefix.Name != "Offer") throw new Exception("wrong patch");
            Compare = postfix?.Name == "Check";
        }
    }
}
namespace TABMP.MP
{
    static class NativeCells
    {
        public static unsafe int FirstChange(uint* a, uint* b, int i, int end)
        { while (i < end && a[i] == b[i]) i++; return i; }
    }
}
static class TilePhase
{
    public enum WaitPhase { Default, Routes }
    public static int Threads = 4;
    public static Action AfterOwner;
    public static bool InTile => false;
    public static bool Capture(Action a) => false;
    public static void ParallelFor(int n, Action<int> body, int threads, WaitPhase phase = WaitPhase.Default)
    {
        if (phase == WaitPhase.Default)
        {
            // Complete jobs backwards on one worker so scratch reuse is deterministic.
            System.Threading.Tasks.Task.Run(() => { while (n > 0) body(--n); }).GetAwaiter().GetResult();
            return;
        }
        // Reserve the first search for the caller inside the live finder prefix.
        var workers = Enumerable.Range(1, threads).Select(first => new System.Threading.Thread(() => {
            for (int i = first; i < n; i += threads) body(i);
        })).ToArray();
        foreach (var worker in workers) worker.Start();
        try { body(0); }
        finally { foreach (var worker in workers) worker.Join(); }
        AfterOwner?.Invoke();
    }
}
static class SimContext
{
    public static bool InSim => true;
    public static int Tick => 1;
    public static ulong Sequence;
    public static void Reseed(ulong a, ulong b) => Sequence = a - 10122240UL;
}
static class Log
{
    public static List<string> Lines = new();
    public static void Info(string s) => Lines.Add(s);
    public static void Warn(string s) => Lines.Add(s);
    public static void Error(string s, Exception e) => throw new Exception(s, e);
}
namespace Algorithms
{
    public enum HeuristicFormula { Fast }
    public record struct PathFinderNode(int X, int Y, int PX, int PY);
    public class PathFinderFast
    {
        public static uint[,] Map = new uint[256, 256];
        public static int Live, Workers;
        public static List<int> WorkerTrace;
        public static bool Corrupt;
        public HeuristicFormula Formula;
        public bool ModeAvailableCellsAreZero, Diagonals, HeavyDiagonals, PunishChangeDirection,
                    TieBreaker, DebugProgress, DebugFoundPath;
        public int HeuristicEstimate = 3, SearchLimit = 1000;
        readonly uint[,] mGrid;
        [ThreadStatic] static List<PathFinderNode> _Result;
        public PathFinderFast(uint[,] cells) => mGrid = cells;
        public List<PathFinderNode> FindPath(Point a, Point b, uint mask, bool near) =>
            Paths.Patched(this, a, b, mask, near);
        public List<PathFinderNode> Search(Point a, Point b)
        {
            bool live = mGrid == Map;
            if (Paths.IsRouteWorker(this) == live) throw new Exception("wrong audit finder");
            if (live) Live++; else System.Threading.Interlocked.Increment(ref Workers);
            if (!live) WorkerTrace?.Add(a.X);
            if (!live && a.X == 50) throw new InvalidOperationException("worker failed");
            var scratch = (List<PathFinderNode>)(_Result ??= new List<PathFinderNode>());
            scratch.Clear();
            if (a.X == 60) return null;
            if (a.X == 80) return scratch;
            scratch.Add(new(a.X, 0, 0, 0));
            scratch.Add(new(a.X + 1, (int)mGrid[255,255], a.X, live && Corrupt ? 1 : 0));
            scratch.Add(new(b.X, 0, a.X + 1, 0));
            return scratch;
        }
    }
}
namespace TABMP.Sim
{
    static class RouteHeap
    {
        public static bool StepsEnabled => false;
        public static int StepHits => 0;
        public static void PrepareSteps(uint[,] cells, uint mask) { }
        public static void EndSteps() { }
    }
    public static partial class Paths
    {
        internal static (int Searched, int Accepted, int Stale, int Errors, int Duplicates, int Saved) Counts =>
            (offered, used, rejected, errors, duplicates, saved);
        internal static void RestoreAudit() => auditRequested = auditMatched;
        public static List<PathFinderNode> Patched(PathFinderFast pf, Point a, Point b, uint mask, bool near)
        {
            List<PathFinderNode> result = null;
            if (Offer(pf, a, b, mask, near, ref result, out var state)) result = pf.Search(a, b);
            if (Harmony.Compare) Check(pf, result, state);
            return result;
        }
    }
}
namespace DXVision
{
    public static class DXMath
    {
        public static int DistanceFast(this Point a, Point b) => Math.Abs(a.X - b.X);
        public static bool InRange(this Point a, Point b, int n) => a.DistanceFast(b) <= n;
        public static int Limit(int lo, int n, int hi) => Math.Clamp(n, lo, hi);
    }
    public static class DXWorldGrid
    {
        static Dictionary<int, PathFinderFast[]> PathFinders = new() { [1] = new[] { new PathFinderFast(PathFinderFast.Map) } };
        public static PathFinderFast LiveFinder => PathFinders[1][0];
        public class PathFindingRequest
        {
            public enum TStatus { Queued, Cancelled, Computing, Computed, Finished }
            public TStatus Status;
            public int CellSize = 1;
            public int? MaxNodes;
            public uint Mask = 1;
            public Point Origin, Destiny = new(255, 0);
            public bool Cancel, UseCache, NearPath = true;
            public object UserData = new();
            public List<Point> Path;
            public Action<Request> OnPathFound;
        }
        public static readonly List<List<PathFinderNode>> Raw = new();
        public static List<Point> FindPath(int size, PathFinderFast pf, Point a, Point b,
                                            uint mask, bool near, int? max, bool cache)
        {
            var path = pf.FindPath(a, b, mask, near);
            Raw.Add(path);
            return path?.Select(n => new Point(n.X, n.Y)).ToList();
        }
    }
}
static class Test
{
    static void Require(bool ok, string label) { if (!ok) throw new Exception(label); }
    static void Main()
    {
        void Install(string mode)
        {
            Environment.SetEnvironmentVariable("TABMP_PROBE_BATCH_ROUTES", mode);
            Paths.InstallRoutes(new Harmony());
        }
        var trace = new List<string>();
        int coordinator = Environment.CurrentManagedThreadId;
        Request Add(int x, bool high = false)
        {
            var request = new Request { Origin = new(x, 0), OnPathFound = r => {
                Require(r.Status == Request.TStatus.Computed && Environment.CurrentManagedThreadId == coordinator, "callback");
                trace.Add($"{x}/{SimContext.Sequence}");
            }};
            Paths.Enqueue(request, high);
            return request;
        }
        Environment.SetEnvironmentVariable("TABMP_PROBE_MIXED_ROUTES", "0");
        const string Assist = "TABMP_PROBE_ROUTE_ASSIST";
        Environment.SetEnvironmentVariable(Assist, null);
        const string Burst = "TABMP_PROBE_ROUTE_BURST";
        Environment.SetEnvironmentVariable(Burst, null);
        const string Peak = "TABMP_PROBE_ROUTE_PEAK";
        Environment.SetEnvironmentVariable(Peak, null);
        const string Dedup = "TABMP_PROBE_ROUTE_DEDUP";
#if UNSAFE_SCRATCH
        Environment.SetEnvironmentVariable(Dedup, "1");
        Install("1");
        Add(11); Add(11); Add(22);
        Paths.Process();
        Require(Harmony.Patches == 0 && PathFinderFast.Workers == 0 && PathFinderFast.Live == 3 &&
                string.Join(",", trace) == "11/1,11/2,22/3" &&
                Log.Lines.Any(s => s.Contains("PathFinderFast._Result")), "unsafe scratch batched");
        try {
            Install("audit");
            throw new Exception("unsafe scratch accepted in audit");
        } catch (InvalidOperationException error) when (error.Message.Contains("PathFinderFast._Result")) {}
        Require(Harmony.Patches == 0, "unsafe audit installed a patch");
        return;
#endif
        if (!typeof(PathFinderNode).IsValueType) {
            Environment.SetEnvironmentVariable(Dedup, "1");
            Install("1");
            Add(10); Add(10);
            Paths.Process();
            Require(PathFinderFast.Workers == 2 && Paths.Counts.Duplicates == 0, "reference node alias");
            return;
        }
        Environment.SetEnvironmentVariable(Dedup, null);
        Install("1");
        var second = Add(40);
        var first = Add(0, true);
        var cached = Add(1, true);
        cached.UseCache = true;
        var missing = Add(60);
        var empty = Add(80);
        Paths.Process();
        Require(string.Join(",", trace) == "0/1,1/2,40/3,60/4,80/5", "priority or reseed");
        Require(PathFinderFast.Live == 0 && PathFinderFast.Workers == 4, "unexpected solver calls");
        Require(cached.Path == first.Path && Paths.CacheHits == 1, "live cache");
        Require(second.Path.SequenceEqual(new Point[] { new(40,0), new(41,0), new(255,0) }) &&
                first.Path[1].X == 1 && missing.Path == null && empty.Path.Count == 0, "scratch or empty path");

        trace.Clear();
        var start = Add(0, true);
        var cancelled = Add(20, true);
        var changed = Add(40);
        start.OnPathFound += _ => {
            Paths.Cancel(cancelled.UserData);
            changed.Destiny = new(200, 0);
            Add(200, true); // Short route leaves the old batch intact.
        };
        Paths.Process();
        Require(string.Join(",", trace) == "0/1,200/3,40/4" && cancelled.Status == Request.TStatus.Cancelled &&
                changed.Path.Last().X == 200 && Paths.Pending == 0, "live queue mutations");

        int live = PathFinderFast.Live, workers = PathFinderFast.Workers;
        Add(0).OnPathFound += _ => PathFinderFast.Map[255,255] = 9;
        var stale = Add(40);
        Paths.Process();
        Require(PathFinderFast.Workers == workers + 2 && PathFinderFast.Live == live + 1 &&
                stale.Path[1].Y == 9, "stale grid accepted");

        live = PathFinderFast.Live;
        Add(0).OnPathFound += _ => DXVision.DXWorldGrid.LiveFinder.HeuristicEstimate++;
        Add(40);
        Paths.Process();
        Require(PathFinderFast.Live == live + 1, "callback changed finder settings");

        Install("audit");
        live = PathFinderFast.Live;
        workers = PathFinderFast.Workers;
        Add(0); Add(40); Add(60); Add(80);
        Paths.Process();
        Paths.ReportRoutes();
        Require(PathFinderFast.Live == live + 4 && PathFinderFast.Workers == workers + 4, "audit skipped a solver");
        workers = PathFinderFast.Workers;
        Add(8); Add(8);
        Paths.Process();
        Require(PathFinderFast.Workers == workers + 2 && Paths.Counts.Duplicates == 0, "dedup default");

        Environment.SetEnvironmentVariable(Dedup, "1");
        Install("audit");
        live = PathFinderFast.Live;
        workers = PathFinderFast.Workers;
        Add(8); Add(8);
        Paths.Process();
        Paths.ReportRoutes();
        Require(PathFinderFast.Live == live + 2 && PathFinderFast.Workers == workers + 1 &&
                Log.Lines.Contains("NATIVE ROUTE DEDUP duplicates=1 saved=1"), "duplicate skipped live audit");
        // A failed original lookup can skip the postfix. Exercise the gap
        // separately so a later mismatch cannot mask it.
        Harmony.Compare = false;
        Add(0); Add(10); Paths.Process();
        try { Paths.ReportRoutes(); throw new Exception("audit accepted missing postfix"); }
        catch (InvalidOperationException error) when (error.Message.Contains("incomplete")) {}
        Harmony.Compare = true;
        Paths.RestoreAudit();
        Paths.ReportRoutes();
        // Only the duplicate's live middle node has a different parent.
        Add(0).OnPathFound += _ => PathFinderFast.Corrupt = true;
        Add(0);
        Paths.Process();
        bool detected = false;
        try { Paths.ReportRoutes(); }
        catch (InvalidOperationException e) when (e.Message.Contains("Route comparison")) { detected = true; }
        Require(detected, "audit accepted changed parent");

        PathFinderFast.Corrupt = false;
        Environment.SetEnvironmentVariable(Dedup, "0");
        Install("1");
        trace.Clear();
        live = PathFinderFast.Live;
        Add(0); var failed = Add(50); Add(90);
        Paths.Process();
        Require(PathFinderFast.Live == live + 1 && failed.Path.Count == 3 &&
                string.Join(",", trace) == "0/1,50/2,90/3", "lost callback after worker failure");

        // Short searches with disjoint targets and adjacent origins should
        // share a snapshot but never inherit each other's cached path.
        Paths.Clear();
        trace.Clear();
        Environment.SetEnvironmentVariable("TABMP_PROBE_MIXED_ROUTES", "1");
        Install("1");
        live = PathFinderFast.Live;
        workers = PathFinderFast.Workers;
        var a = Add(1); a.Destiny = new(11, 0);
        var b = Add(2); b.Destiny = new(192, 0); b.UseCache = true;
        var c = Add(3); c.Destiny = new(191, 0); c.UseCache = true;
        var d = Add(4); d.Destiny = new(13, 0);
        var limited = Add(5); limited.Destiny = new(40, 0); limited.MaxNodes = 25;
        var f = Add(6); f.Destiny = new(41, 0); f.NearPath = false;
        var g = Add(7); g.Destiny = new(42, 0); g.Mask = 2;
        Paths.Process();
        Require(PathFinderFast.Workers == workers + 2 && PathFinderFast.Live == live + 4,
                "mixed batch included a short, limited, different-mask or exact search");
        Require(a.Path.Last().X == 11 && b.Path.Last().X == 192 && ReferenceEquals(b.Path, c.Path) &&
                string.Join(",", trace) == "1/1,2/2,3/3,4/4,5/5,6/6,7/7", "mixed cache or FIFO");
        Paths.Clear();
        trace.Clear();
        var left = Add(11); left.Destiny = new(33, 0);
        var right = Add(22); right.Destiny = new(45, 0);
        var gone = Add(33); gone.Destiny = new(54, 0);
        left.OnPathFound += _ => {
            right.Destiny = new(122, 0);
            Paths.Cancel(gone.UserData);
            Add(42, true).Destiny = new(58, 0);
        };
        Paths.Process();
        Require(right.Path.Last().X == 122 && gone.Status == Request.TStatus.Cancelled &&
                string.Join(",", trace) == "11/1,42/2,22/3", "mixed stale route, priority or cancel");

        // The burst decision is stable even when few jobs remain. A fresh
        // drain can immediately batch short requests again.
        foreach (int size in new[] { 16, 17, 31, 32, 47, 2 })
        {
            Paths.Clear();
            trace.Clear();
            live = PathFinderFast.Live;
            workers = PathFinderFast.Workers;
            for (int i = 0; i < size; i++)
                Add(i, i < 5).Destiny = new(i + 20, 0);
            Paths.Process();
            Require(trace.Count == size && Paths.Pending == 0, "burst lost callbacks");
            for (int i = 0; i < size; i++) Require(trace[i] == $"{i}/{i + 1}", "burst reordered");
            Require(PathFinderFast.Workers - workers == (size <= 16 ? size : 0) &&
                    PathFinderFast.Live - live == (size <= 16 ? 0 : size), "mixed burst limit");
        }
        Paths.Clear();
        trace.Clear();
        workers = PathFinderFast.Workers;
        for (int i = 0; i < 32; i++) Add(i);
        Paths.Process();
        Require(PathFinderFast.Workers == workers + 32 && trace.Count == 32, "lost long batch");

        Paths.Clear();
        trace.Clear();
        Environment.SetEnvironmentVariable("TABMP_PROBE_MIXED_ROUTES", "0");
        Environment.SetEnvironmentVariable(Dedup, "1");
        Install("1");
        var raw = DXVision.DXWorldGrid.Raw;
        raw.Clear();
        var before = Paths.Counts;
        live = PathFinderFast.Live;
        workers = PathFinderFast.Workers;
        var same = Enumerable.Range(0, 8).Select(_ => Add(10)).ToArray();
        var leader = Add(10, true);
        leader.OnPathFound += r => {
            Require(raw.Count == 1, "leader callback delayed");
            raw[0][1] = new PathFinderNode(-1, -1, -1, -1);
            raw[0].Clear();
            r.Path.Clear();
        };
        Paths.Process();
        var after = Paths.Counts;
        Require(PathFinderFast.Workers == workers + 1 && PathFinderFast.Live == live &&
                after.Searched == before.Searched + 1 && after.Accepted == before.Accepted + 9 &&
                after.Duplicates == before.Duplicates + 8 && after.Saved == before.Saved + 8, "nine searches");
        Require(raw.Count == 9 && raw.Distinct().Count() == 9 && same.Select(r => r.Path).Distinct().Count() == 8 &&
                same.All(r => r.Path.Count == 3 && r.Path[1].X == 11) &&
                trace.SequenceEqual(Enumerable.Range(1, 9).Select(i => $"10/{i}")), "shared result or lost reseed");

        Paths.Clear();
        before = Paths.Counts;
        var original = Add(22);
        var hit = Add(22); hit.UseCache = true;
        Add(22);
        var removed = Add(22);
        original.OnPathFound += _ => Paths.Cancel(removed.UserData);
        Paths.Process();
        Require(hit.Path == original.Path && removed.Status == Request.TStatus.Cancelled &&
                Paths.Counts.Duplicates == before.Duplicates + 2 && Paths.Counts.Saved == before.Saved + 1,
                "cache filter, cancellation or duplicate accounting");

        live = PathFinderFast.Live;
        before = Paths.Counts;
        Add(12).OnPathFound += _ => PathFinderFast.Map[255,255] = 17;
        var staleCopy = Add(12);
        Paths.Process();
        Require(PathFinderFast.Live == live + 1 && staleCopy.Path[1].Y == 17 &&
                Paths.Counts.Stale == before.Stale + 1 && Paths.Counts.Saved == before.Saved, "duplicate stale grid");
        Add(10).OnPathFound += _ => DXVision.DXWorldGrid.LiveFinder.SearchLimit++;
        Add(10);
        Paths.Process();
        Require(PathFinderFast.Live == live + 2, "duplicate stale finder settings");

        live = PathFinderFast.Live;
        before = Paths.Counts;
        var failedA = Add(50);
        var failedB = Add(50);
        var emptyA = Add(80);
        var nullA = Add(60);
        var emptyB = Add(80);
        var nullB = Add(60);
        Paths.Process();
        Require(PathFinderFast.Live == live + 2 && Paths.Counts.Errors == before.Errors + 1 &&
                Paths.Counts.Searched == before.Searched + 3 && failedA.Path.Count == 3 && failedB.Path.Count == 3 &&
                emptyA.Path.Count == 0 && emptyB.Path.Count == 0 && nullA.Path == null && nullB.Path == null,
                "duplicate failure, empty or null");

        Environment.SetEnvironmentVariable("TABMP_PROBE_MIXED_ROUTES", "1");
        Install("1");
        before = Paths.Counts;
        live = PathFinderFast.Live;
        Add(1).Destiny = new(20, 0);
        Add(1).Destiny = new(20, 0);
        var y = Add(1); y.Origin = new(1, 2); y.Destiny = new(20, 0);
        Add(1).Destiny = new(20, 3);
        Add(1).Destiny = new(20, 0);
        var otherMask = Add(1); otherMask.Destiny = new(20, 0); otherMask.Mask = 2;
        Paths.Process();
        Require(Paths.Counts.Searched == before.Searched + 3 && Paths.Counts.Accepted == before.Accepted + 5 &&
                Paths.Counts.Saved == before.Saved + 2 && PathFinderFast.Live == live + 1,
                "mixed key or batch threshold");

        // Do not extend the 16-request batch or carry a result to its successor.
        before = Paths.Counts;
        live = PathFinderFast.Live;
        for (int i = 0; i < 17; i++) Add(10);
        Paths.Process();
        Require(Paths.Counts.Searched == before.Searched + 1 && Paths.Counts.Accepted == before.Accepted + 16 &&
                Paths.Counts.Duplicates == before.Duplicates + 15 && PathFinderFast.Live == live + 1,
                "duplicate crossed the snapshot boundary");

        // A cache-heavy prefix must not strand the long tail. A cached
        // diagonal can cross the distance threshold on neither axis.
        foreach (string flag in new[] { "0", "1" })
        {
            Paths.Clear();
            trace.Clear();
            Environment.SetEnvironmentVariable(Burst, flag);
            Install("1");
            before = Paths.Counts;
            live = PathFinderFast.Live;
            var head = Add(0);
            var hits = Enumerable.Range(1, 24).Select(i => Add(1)).ToArray();
            foreach (var request in hits) request.UseCache = true;
            var diagonal = Add(180);
            diagonal.Origin = new(180, 73);
            diagonal.UseCache = true;
            Add(181).Origin = new(181, 73); // uncached: keep the old cutoff
            Add(110).Mask = 2;
            Add(100); Add(132);
            Paths.Process();
            int selected = flag == "1" ? 4 : 2;
            Require(Paths.Counts.Searched == before.Searched + selected &&
                    Paths.Counts.Accepted == before.Accepted + selected &&
                    PathFinderFast.Live == live + 6 - selected && trace.Count == 30 &&
                    hits.All(r => r.Path == head.Path), "cache hits occupied burst slots or changed the live cache");
        }

        // One high-priority search inserted after dispatch must run immediately
        // without invalidating or rescheduling the rest of the first batch.
        Environment.SetEnvironmentVariable(Burst, "1");
        foreach (string mode in new[] { "1", "audit" })
        {
            Paths.Clear();
            trace.Clear();
            Install(mode);
            before = Paths.Counts;
            live = PathFinderFast.Live;
            for (int i = 0; i < 32; i++)
            {
                var next = Add(i);
                if (i == 0) next.OnPathFound += _ => Add(42, true);
            }
            Paths.Process();
            after = Paths.Counts;
            Require(after.Searched - before.Searched == 32 && after.Accepted - before.Accepted == 32 &&
                    after.Errors == before.Errors && PathFinderFast.Live - live == (mode == "audit" ? 33 : 1),
                    "burst repeated work or skipped live solver");
            Require(trace.Count == 33 && trace[0] == "0/1" && trace[1] == "42/2" &&
                    trace.Skip(2).SequenceEqual(Enumerable.Range(1, 31).Select(i => $"{i}/{i + 2}")),
                    "burst reordered priority callbacks or reseeds");
        }

        // Cancelled and live-cache hit requests never reach the finder.
        // Neither should pin a previous snapshot across the next batch.
        Paths.Clear();
        Install("1");
        trace.Clear();
        before = Paths.Counts;
        var burst = Enumerable.Range(0, 32).Select(i => Add(i)).ToArray();
        burst[0].OnPathFound += r => {
            Paths.Cancel(burst[1].UserData);
            burst[2].UseCache = true;
            burst[3].Destiny = new(178, 0);
        };
        Paths.Process();
        after = Paths.Counts;
        Require(burst[1].Status == Request.TStatus.Cancelled && burst[2].Path == burst[0].Path &&
                burst[3].Path.Last().X == 178 && trace.Count == 31 && trace[1] == "2/3" &&
                after.Searched == before.Searched + 32 && after.Accepted == before.Accepted + 29 &&
                after.Stale == before.Stale + 1, "burst ignored cancel, live cache hit or stale target");

        // Alternating masks used to trigger 270 searches for 32 requests.
        // Keep the first mask's batch and solve the interleaved requests live.
        Paths.Clear();
        trace.Clear();
        before = Paths.Counts;
        live = PathFinderFast.Live;
        for (int i = 0; i < 32; i++) Add(i).Mask = (uint)(1 + i % 2);
        Paths.Process();
        Require(Paths.Counts.Searched == before.Searched + 16 &&
                Paths.Counts.Accepted == before.Accepted + 16 && PathFinderFast.Live == live + 16 &&
                trace.Count == 32, "alternating masks restarted live batches");

        // Different masks, including two adjacent cacheable requests, share a
        // snapshot. Only the worker indices move, never callbacks or reseeds.
        Environment.SetEnvironmentVariable(Peak, "1");
        foreach (string dedup in new[] { "0", "1" })
        {
            Paths.Clear();
            trace.Clear();
            Environment.SetEnvironmentVariable(Dedup, dedup);
            Install("1");
            before = Paths.Counts;
            live = PathFinderFast.Live;
            PathFinderFast.WorkerTrace = new();
            var firstMask = Add(110, true); firstMask.UseCache = true;
            var other = Add(111); other.UseCache = true; other.Mask = 2;
            var fromCache = Add(112); fromCache.UseCache = true; fromCache.Mask = 2;
            Add(7); Add(17); Add(7);
            Add(97).Destiny = new(245, 0); // Same length as the 148-cell route below.
            Add(107);
            var shortOne = Add(25); shortOne.Mask = 2; shortOne.Destiny = new(55, 0);
            for (int i = 0; i < 9; i++) Add(200 + i).Destiny = new(205 + i, 0);
            Paths.Process();
            int[] expected = dedup == "1" ? new[] { 7, 17, 97, 107, 110, 111, 25 }
                                          : new[] { 7, 7, 17, 97, 107, 110, 111, 25 };
            // The harness drains worker indexes in reverse to exercise scratch reuse.
            Require(PathFinderFast.WorkerTrace.SequenceEqual(expected.Reverse()), "peak dispatch order");
            PathFinderFast.WorkerTrace = null;
            Require(trace.Count == 18 && string.Join(",", trace.Take(9)) ==
                "110/1,111/2,112/3,7/4,17/5,7/6,97/7,107/8,25/9" && Paths.Pending == 0,
                "peak reordered callbacks or reseeds");
            Require(Paths.Counts.Searched == before.Searched + expected.Length &&
                    Paths.Counts.Accepted == before.Accepted + 8 && PathFinderFast.Live == live + 9 &&
                    !ReferenceEquals(firstMask.Path, other.Path) && ReferenceEquals(other.Path, fromCache.Path),
                    "peak merged different masks, lost a cache hit or ran a tiny route");
        }

        // A short-only burst cannot start a speculative batch. The same
        // request can join an existing one, subject to all the live guards.
        Paths.Clear();
        before = Paths.Counts;
        for (int i = 0; i < 22; i++) Add(i).Destiny = new(i + 35, 0);
        Paths.Process();
        Require(Paths.Counts.Searched == before.Searched, "peak started a short-only burst");
        Paths.Clear();
        trace.Clear();
        before = Paths.Counts;
        live = PathFinderFast.Live;
        var leading = Add(3);
        var changedGrid = Add(42); changedGrid.Destiny = new(71,0); changedGrid.Mask = 2;
        var changedMask = Add(32);
        var stopped = Add(13);
        for (int i = 0; i < 13; i++) Add(200 + i).Destiny = new(205 + i, 0);
        leading.OnPathFound += _ => {
            PathFinderFast.Map[255,255]++;
            changedMask.Mask = 2;
            Paths.Cancel(stopped.UserData);
            Add(21, true);
        };
        Paths.Process();
        Require(Paths.Counts.Searched == before.Searched + 4 && Paths.Counts.Stale == before.Stale + 2 &&
                Paths.Counts.Accepted == before.Accepted + 1 && PathFinderFast.Live == live + 16 &&
                changedGrid.Path[1].Y == PathFinderFast.Map[255,255] &&
                stopped.Status == Request.TStatus.Cancelled && trace.Count == 17 &&
                string.Join(",", trace.Take(5)) == "3/1,21/2,42/3,32/4,200/6",
                "peak accepted stale map/mask or lost priority/cancellation");

        // An inserted priority request must not repeatedly discard the
        // remaining mixed batch on a smaller drain either.
        foreach (string mode in new[] { "1", "audit" })
        {
            Paths.Clear();
            trace.Clear();
            Install(mode);
            before = Paths.Counts;
            live = PathFinderFast.Live;
            Add(11).OnPathFound += _ => Add(12, true);
            Add(13).Mask = 2;
            Add(14); Add(15); Add(16); Add(17);
            Paths.Process();
            Require(Paths.Counts.Searched == before.Searched + 6 && Paths.Counts.Accepted == before.Accepted + 6 &&
                    Paths.Counts.Errors == before.Errors && PathFinderFast.Live == live + (mode == "audit" ? 7 : 1) &&
                    string.Join(",", trace) == "11/1,12/2,13/3,14/4,15/5,16/6,17/7",
                    "peak restarted a mixed batch or failed audit");
        }
        Environment.SetEnvironmentVariable(Peak, "0");

        // Run for both the thread-static and the per-instance finder variants.
        var finder = DXVision.DXWorldGrid.LiveFinder;
        var scratch = typeof(PathFinderFast).GetField("_Result",
            BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);
        void CheckOwner(string flag, int threads, bool expect, bool interrupt = false, bool duplicate = false)
        {
            Paths.Clear();
            trace.Clear();
            raw.Clear();
            TilePhase.Threads = threads;
            Environment.SetEnvironmentVariable(Assist, flag);
            Install("1");
            var original = finder.Search(new(41, 0), new(190, 0));
            var saved = original.ToArray();
            int entered = 0, failures = Paths.Counts.Errors, oldLive = PathFinderFast.Live;
            bool intact = false;
            TilePhase.AfterOwner = () => {
                entered++;
                intact = original.SequenceEqual(saved);
                if (interrupt) throw new InvalidOperationException("interrupted barrier");
            };
            int[] starts = { 11, 12, 13, duplicate ? 13 : 14 };
            foreach (int x in starts) Add(x);
            Paths.Process();
            TilePhase.AfterOwner = null;
            Require(entered == (expect ? 1 : 0) && (!expect || intact), "owner used live result storage");
            Require(ReferenceEquals(scratch.GetValue(finder), original), "live scratch not restored");
            Require(Paths.Counts.Errors - failures == (interrupt ? 1 : 0) &&
                    PathFinderFast.Live - oldLive == (interrupt ? 1 : 0), "owner failure did not fall back");
            Require(interrupt ? ReferenceEquals(raw[0], original) : original.SequenceEqual(saved),
                    "lost or damaged live scratch");
            Require(raw.Select(path => path[0].X).SequenceEqual(starts) &&
                    trace.SequenceEqual(starts.Select((x, i) => $"{x}/{i + 1}")), "owner lost results or callbacks");
        }
        CheckOwner(null, 3, false);
        CheckOwner("1", 3, true);
        CheckOwner("0", 3, false);
        CheckOwner("1", 4, false);
        CheckOwner("1", 3, false, duplicate: true); // only three unique searches
        CheckOwner("1", 3, true, interrupt: true);
        Environment.SetEnvironmentVariable(Peak, "1");
        CheckOwner("1", 3, true);

        scratch.SetValue(finder, null);
        Add(11); Add(12); Add(13); Add(14);
        Paths.Process();
        Require(scratch.GetValue(finder) == null, "null live scratch was not restored");
    }
}
'''
