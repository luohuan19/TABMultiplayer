"""Compare the staged path scheduler against the original Mod implementation."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_paths


class PathQueueTests(TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.path = Path(tmp.name) / 'Paths.cs'
        original = Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2/TABMP.Sim/Paths.cs'
        shutil.copyfile(original, self.path)

    def test_locks_and_solver_untouched(self):
        original = self.path.read_text(encoding='utf-8')
        prepare_paths.apply(self.path)
        code = self.path.read_text(encoding='utf-8')
        self.assertEqual(code.count('.Dequeue();'), 2)
        self.assertNotIn('.RemoveAt(0)', code)
        for lock in ('lock (_lock)', 'lock (_cache)'):
            self.assertEqual(original.count(lock), code.count(lock))
        def predicate(text):
            start = text.index('if (item.CellSize')
            end = text.index('pathFindingRequest = item;', text.index('if (num3 < num2)', start))
            return text[start:end + len('pathFindingRequest = item;')].split()
        self.assertEqual(predicate(original), predicate(code))
        self.assertEqual(original.split('if (pathFindingRequest != null)')[1].split('_cache.AddLast')[0],
                         code.split('if (pathFindingRequest != null)')[1].split('_cache.AddLast')[0])

    def test_drift_leaves_source_intact(self):
        changed = self.path.read_text(encoding='utf-8').replace('_cache.Count > 2000', '_cache.Count > 2001')
        self.path.write_text(changed, encoding='utf-8')
        with self.assertRaises(ValueError):
            prepare_paths.apply(self.path)
        self.assertEqual(self.path.read_text(encoding='utf-8'), changed)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_reseed_cancellation_nested_requests_and_route_cache(self):
        root = self.path.parent
        checkpoint = Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2/TABMP.Sim/CheckpointPaths.cs'
        shutil.copyfile(checkpoint, root / checkpoint.name)
        for path in (self.path, checkpoint):
            old = path.read_text(encoding='utf-8').replace('class Paths', 'class Original')
            (root / ('Original' + path.name)).write_text(old, encoding='utf-8')
        prepare_paths.apply(self.path)
        (root / 'Program.cs').write_text(HARNESS, encoding='utf-8')
        (root / 'Tests.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Linq;
using TABMP.Sim;
using Request = DXVision.DXWorldGrid.PathFindingRequest;
using Cell = DXVision.Cell;

namespace Algorithms { public class PathFinderFast { public void ResetSearchState() { } } }
namespace DXVision
{
    using Algorithms;
    public static class DXMath { public static int Limit(int lo, int n, int hi) => Math.Clamp(n, lo, hi); }
    public struct Cell
    {
        public int X;
        public Cell(int x) { X = x; }
        public int DistanceFast(Cell other) => Math.Abs(X - other.X);
        public bool InRange(Cell other, int n) => DistanceFast(other) <= n;
    }
    public static class DXWorldGrid
    {
        private static Dictionary<int, PathFinderFast[]> PathFinders = new() { [1] = new[] { new PathFinderFast() } };
        public class PathFindingRequest
        {
            public enum TStatus { Queued, Cancelled, Computing, Computed, Finished }
            public TStatus Status;
            public int CellSize = 1, MaxNodes;
            public Cell Origin, Destiny;
            public uint Mask;
            public bool Cancel, NearPath, UseCache;
            public object UserData;
            public int[] Path;
            public Action<Request> OnPathFound;
            public PathFindingRequest() { }
            public PathFindingRequest(int size, Cell origin, Cell dest, uint mask,
                                      bool near, object x, object y, object z, bool cache)
            {
                CellSize = size; Origin = origin; Destiny = dest; Mask = mask;
            }
        }
        public static int[] FindPath(int size, PathFinderFast pf, Cell a, Cell b, uint mask,
                                     bool near, int max, bool cache) => new[] { a.X };
    }
}

namespace TABMP.Sim
{
    static class StateSync { public static bool IsPlain(Type type) => type == typeof(int); }
    public static partial class Paths
    {
        public static int LiveSlots => _cache.Rows.Count(request => request != null);
    }
}

static class Log
{
    public static void Error(string message, Exception e) => throw new Exception(message, e);
    public static void Warn(string message) => throw new Exception(message);
    public static void Info(string message) { }
}
static class SimContext
{
    public static bool InSim => true;
    public static ulong Sequence;
    public static void Reseed(ulong a, ulong b) => Sequence = a - 10122240UL;
}
static class TilePhase
{
    public static List<Action> Writes;
    public static bool InTile => Writes != null;
    public static bool Capture(Action a) { Writes?.Add(a); return Writes != null; }
}
static class Test
{
    static List<(int, ulong, int)> Run(Action<Request, bool> add, Action<object> cancel,
                                       Func<int> pending, Action process, Action clear)
    {
        var log = new List<(int, ulong, int)>();
        var requests = new List<Request>();
        object owner = new();
        void Push(int id, bool high, object key = null)
        {
            var req = new Request { UserData = key, OnPathFound = r => {
                if (r.Status != Request.TStatus.Computed) throw new Exception("premature callback");
                log.Add((id, SimContext.Sequence, pending()));
                if (id == 2) { cancel(owner); Push(5, false); Push(6, true); }
                if (id == 1) Push(7, true);
            }};
            add(req, high);
            requests.Add(req);
        }
        Push(-1, true);
        Push(-2, false);
        clear();
        requests.Clear();
        var writes = TilePhase.Writes = new List<Action>();
        Push(1, false);
        Push(2, true);
        Push(3, true, owner);
        Push(4, false, owner);
        if (pending() != 0) throw new Exception("tile capture or clear failed");
        TilePhase.Writes = null;
        foreach (var write in writes) write();
        process();
        if (!log.SequenceEqual(new (int, ulong, int)[] { (2,1,3), (6,3,3), (1,4,2), (7,5,2), (5,7,0) }))
            throw new Exception("priority, cancellation or random stream changed");
        for (int i = 0; i < 4096; i++) Push(10 + i, i % 3 == 0, i % 7 == 0 ? owner : null);
        cancel(owner);
        process();
        foreach (var r in requests)
            if (r.Status != (r.UserData == owner ? Request.TStatus.Cancelled : Request.TStatus.Finished))
                throw new Exception("wrong final status");
        if (pending() != 0) throw new Exception("left pending work");
        return log;
    }

    static Request[] CheckRoutes()
    {
        var a = Original.CaptureRoutes(out long oldSize);
        var b = Paths.CaptureRoutes(out long size);
        if (a.Length != b.Length || size != oldSize || Paths.LiveSlots != b.Length ||
            Original.CacheHits != Paths.CacheHits) throw new Exception("cache size, hit count or stale reference");
        for (int i = 0; i < a.Length; i++)
            if (a[i].Origin.X != b[i].Origin.X || a[i].Destiny.X != b[i].Destiny.X ||
                a[i].Mask != b[i].Mask || !a[i].Path.SequenceEqual(b[i].Path))
                throw new Exception("wrong checkpoint order");
        return b;
    }

    static void Routes()
    {
        Original.Clear();
        Paths.Clear();
        Request New(int x, uint mask, bool lookup) => new Request {
            Origin = new Cell(x), Destiny = new Cell(5000), Mask = mask, UseCache = lookup };
        Request[] Submit(int x, uint mask, bool lookup = false)
        {
            var pair = new[] { New(x, mask, lookup), New(x, mask, lookup) };
            Original.Enqueue(pair[0], false);
            Paths.Enqueue(pair[1], false);
            return pair;
        }
        void Process() { Original.Process(); Paths.Process(); }
        void Reset(uint mask, bool all = false)
        {
            Original.OnCacheReset(mask, all);
            Paths.OnCacheReset(mask, all);
            CheckRoutes();
        }
        // Put the oldest and newest entries on opposite sides of the wrap.
        for (int i = 0; i < 3791; i++) Submit(i, 1);
        var first = Submit(3791, 2);
        for (int i = 3792; i < 5790; i++) Submit(i, (uint)(1 << (i % 3)));
        var last = Submit(5790, 2);
        Process();
        if (CheckRoutes().Length != 2000) throw new Exception("capacity");
        // Requests can change in place. Equal-distance hits favor the oldest.
        foreach (var r in first.Concat(last)) { r.Origin = new Cell(100); r.Mask = 8; }
        var tie = Submit(104, 8, true);
        Process();
        for (int i = 0; i < 2; i++)
        {
            if (tie[i].Path != first[i].Path) throw new Exception("tie");
            last[i].Origin = new Cell(101);
        }
        // The oldest match within one cell ends the entire search, even
        // if the wrapped range contains an exact match.
        var close = Submit(101, 8, true);
        Process();
        for (int i = 0; i < 2; i++)
        {
            if (close[i].Path != first[i].Path) throw new Exception("early exit across wrap");
            first[i].Destiny = new Cell(0);
        }
        var changed = Submit(100, 8, true);
        Process();
        for (int i = 0; i < 2; i++)
            if (changed[i].Path != last[i].Path) throw new Exception("stale destination");
        Reset(0);
        Reset(1 | 4);
        for (int i = 0; i < 1800; i++) Submit(i, 1);
        Process();
        var checkpoint = CheckRoutes();
        Reset(0, true);
        Original.RestoreRoutes(checkpoint);
        Paths.RestoreRoutes(checkpoint);
        checkpoint[0].Path[0] = -1;
        if (CheckRoutes()[0].Path[0] == -1) throw new Exception("checkpoint alias");
        Reset(uint.MaxValue);
        Submit(42, 1);
        Process();
        if (Original.ClearCache() != Paths.ClearCache() || CheckRoutes().Length != 0)
            throw new Exception("clear failed");
    }

    static void DeferredWrites()
    {
        Paths.Clear();
        var owner = new object();
        var req = new Request { UserData = owner };
        long before = Paths.CacheResets;
        var writes = TilePhase.Writes = new List<Action>();
        Paths.Enqueue(req, false);
        Paths.Cancel(owner);
        Paths.OnCacheReset(1, false);
        if (writes.Count != 3 || Paths.Pending != 0 || req.Cancel || Paths.CacheResets != before)
            throw new Exception("tile write executed before flush");
        TilePhase.Writes = null;
        writes[0]();
        if (Paths.Pending != 1 || req.Cancel) throw new Exception("wrong enqueue");
        writes[1]();
        if (!req.Cancel || Paths.CacheResets != before) throw new Exception("wrong cancellation");
        writes[2]();
        if (Paths.CacheResets != before + 1) throw new Exception("wrong invalidation");
        Paths.Process();
        // The queues have retained capacity. Non-tile calls should not
        // allocate closures, even when flushing captured work.
        for (int pass = 0; pass < 2; pass++)
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 128; i++)
            {
                Paths.Enqueue(req, false);
                Paths.Cancel(owner);
                Paths.OnCacheReset(1, false);
            }
            if (pass > 0 && GC.GetAllocatedBytesForCurrentThread() != bytes)
                throw new Exception("non-tile closure allocation");
            Paths.Clear();
        }
    }

    static void Main()
    {
        var before = Run(Original.Enqueue, Original.Cancel, () => Original.Pending, Original.Process, Original.Clear);
        var after = Run(Paths.Enqueue, Paths.Cancel, () => Paths.Pending, Paths.Process, Paths.Clear);
        if (!before.SequenceEqual(after)) throw new Exception("different queue trace");
        Routes();
        DeferredWrites();
    }
}
'''
