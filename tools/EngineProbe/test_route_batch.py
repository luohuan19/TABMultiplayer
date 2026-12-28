"""Exercise the staged FIFO and the raw-finder patch with a reusable scratch list."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_paths


class RouteBatchTests(TestCase):
    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_callbacks_cache_stale_jobs_and_audit(self):
        here = Path(__file__).resolve().parent
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            paths = root / 'Paths.cs'
            shutil.copyfile(here.parents[1] / 'mod/TABMP.LS2/TABMP.Sim/Paths.cs', paths)
            prepare_paths.apply(paths)
            prepare_paths.install_batches(paths)
            shutil.copyfile(here / 'RouteBatch.cs', root / 'RouteBatch.cs')
            (root / 'Program.cs').write_text(HARNESS, encoding='utf-8')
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
        public void Patch(MethodInfo m, HarmonyMethod prefix, HarmonyMethod postfix)
        {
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
    public static int Threads => 4;
    public static bool InTile => false;
    public static bool Capture(Action a) => false;
    // Complete jobs backwards on one worker so scratch reuse is deterministic.
    public static void ParallelFor(int n, Action<int> body, int threads) =>
        System.Threading.Tasks.Task.Run(() => { while (n > 0) body(--n); }).GetAwaiter().GetResult();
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
    public static void Info(string s) { }
    public static void Warn(string s) { }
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
        public static bool Corrupt;
        public HeuristicFormula Formula;
        public bool ModeAvailableCellsAreZero, Diagonals, HeavyDiagonals, PunishChangeDirection,
                    TieBreaker, DebugProgress, DebugFoundPath;
        public int HeuristicEstimate = 3, SearchLimit = 1000;
        readonly uint[,] mGrid;
        readonly List<PathFinderNode> scratch = new();
        public PathFinderFast(uint[,] cells) => mGrid = cells;
        public List<PathFinderNode> FindPath(Point a, Point b, uint mask, bool near) =>
            Paths.Patched(this, a, b, mask, near);
        public List<PathFinderNode> Search(Point a, Point b)
        {
            bool live = mGrid == Map;
            if (live) Live++; else Workers++;
            if (!live && a.X == 50) throw new InvalidOperationException("worker failed");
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
    public static partial class Paths
    {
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
        public static List<Point> FindPath(int size, PathFinderFast pf, Point a, Point b,
                                            uint mask, bool near, int? max, bool cache) =>
            pf.FindPath(a, b, mask, near)?.Select(n => new Point(n.X, n.Y)).ToList();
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
        PathFinderFast.Corrupt = true; // Only the middle node's parent differs.
        Add(0); Add(40);
        Paths.Process();
        bool detected = false;
        try { Paths.ReportRoutes(); }
        catch (InvalidOperationException e) when (e.Message.Contains("Route comparison")) { detected = true; }
        Require(detected, "audit accepted changed parent");

        PathFinderFast.Corrupt = false;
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
    }
}
'''
