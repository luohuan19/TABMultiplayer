"""Exercise the generated parallel classifier and checksum without game resources."""

import os
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_localperf


class SceneryHooks(TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.lab = Path(temp.name)
        root = Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2'
        names = ('TABMP.Game/Engine.cs', 'TABMP.Sim/Driver.cs', 'TABMP.Sim/Profiler.cs', 'TABMP.Sim/Checksum.cs')
        self.engine, self.driver, self.profiler, self.checksum = paths = [self.lab / name for name in names]
        for name, path in zip(names, paths):
            path.parent.mkdir(exist_ok=True)
            shutil.copyfile(root / name, path)

    def test_unmodified_fallback_and_dynamic_event_check(self):
        before = self.driver.read_text()
        prepare_localperf.apply(self.lab)
        driver = self.driver.read_text()
        engine = self.engine.read_text()
        self.assertIn('bool CacheScenery => ReplayClock.Optimize || ReplayClock.SmoothSeat;', driver)
        self.assertIn('Type[] PlainTypes => CacheScenery ? _plainTypes : null;', driver)
        self.assertIn('i < cached && dXEntity != null && ReferenceEquals(plain[i], dXEntity.GetType())',
                      self.checksum.read_text())
        self.assertLess(driver.index('!Engine.FreeingToPool(dXEntity)'), driver.index('ReferenceEquals(known[j]'))
        self.assertEqual(driver.count('Hud.ZXEntityType.IsInstanceOfType(dXEntity)'), 2)
        # The original merge and serial callback loop remain the fallback.
        fallback = 'for (int j = 0; j < num2; j++)\n'
        self.assertEqual(before[before.index(fallback):], driver[driver.index(fallback):])
        self.assertIn('Info(e.GetType()).Plain && UpdateKnownPlain(e)', engine)
        self.assertIn('if (_eventOnUpdateEnt(e) != null)', engine)
        self.assertIn('parallel scenery cached=', self.profiler.read_text())

    def test_merge_is_private_and_has_one_successful_drain(self):
        prepare_localperf.apply(self.lab)
        driver = self.driver.read_text()
        self.assertIn('ReuseLocalBuffers && ReplayClock.Optimize', driver)
        self.assertIn('Append(_shared, source, count);', driver)
        self.assertNotIn('Append(ents,', driver)
        start = driver.index('if (reuseLocalBuffers && num2 >= 32)')
        body = driver[start:driver.index('continue;', start)]
        self.assertLess(body.index('if (!SharedMerge.TryAppend'), body.index('_shared.AddRange(run)'))
        self.assertEqual(body.count('Array.Clear(array, 0, num2)'), 1)
        self.assertLess(body.index('_shared.AddRange(run)'), body.index('Array.Clear('))

    def test_failed_patch_does_not_change_other_files(self):
        before = (self.engine.read_bytes(), self.driver.read_bytes())
        self.profiler.write_text('')
        with self.assertRaises(ValueError):
            prepare_localperf.apply(self.lab)
        self.assertEqual(before, (self.engine.read_bytes(), self.driver.read_bytes()))

    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_slot_reuse_and_order(self):
        prepare_localperf.apply(self.lab)
        engine = self.engine.read_text()
        driver = self.driver.read_text()
        plain = engine[engine.index('public static bool TryPlainUpdate'):engine.index('/// <summary>One entity')]
        classifier = driver[driver.index('private const int Chunk'):driver.index('public static double WallMs')]
        merge = driver[driver.index('private static void LocalPassParallel'):driver.index('/// <summary>The tick whose physics')]
        checksum = self.checksum.read_text()
        row = checksum[checksum.index('public struct Row'):checksum.index('/// <summary>One tick')]
        fill = checksum[checksum.index('private const int FillChunk'):checksum.index('/// <summary>A float')]
        project = self.lab / 'test'
        project.mkdir()
        (project / 'Test.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        # .NET 8 exercises the regular fallback. Test the CLR 4 implementation
        # on its matching field layout too, plus a deliberately missing field.
        gate = 'Environment.Version.Major != 4 || type.Assembly.GetName().Name != "mscorlib"'
        self.assertIn(gate, classifier)
        classifier = classifier.replace(gate, 'Mode == "runtime" && (' + gate + ')').replace(
            'type.GetField("_items", flags)', 'type.GetField(Mode == "missing" ? "_missing" : "_items", flags)')
        (project / 'Test.cs').write_text(HARNESS.replace('// PLAIN', plain).replace('// PASS', classifier + merge)
                                        .replace('// CHECKSUM', row + fill))
        for flag, mode in (('0', 'runtime'), ('1', 'runtime'), ('1', 'missing'), ('1', 'bulk')):
            env = dict(os.environ, TABMP_PROBE_LOCAL_MERGE=flag, TEST_MERGE=mode)
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=project,
                           env=env, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
class DXEntity {
    public bool Disposed, Freeing;
    public ulong ID;
    public PointF Position;
    public int LastH, Height;
    public Action Handlers;
}
class Army : DXEntity {}
class Effect : DXEntity {}
static class Hud { public static readonly Type ZXEntityType = typeof(Army); }
static class SimContext { public static bool IsPrivate(ulong id) => id == 99; }
static class ReplayClock { public static bool Optimize, SmoothSeat, Benchmark = true; }
static class TilePhase {
    public static void ParallelFor(int count, Action<int> job, int threads) => Parallel.For(0, count, job);
}
static class Engine {
    class TInfo { public bool Plain; }
    static TInfo Info(Type t) => new TInfo { Plain = t == typeof(DXEntity) };
    static Action _eventOnUpdateEnt(DXEntity e) => e.Handlers;
    static int _h(DXEntity e) => e.Height;
    public static bool FreeingToPool(DXEntity e) => e.Freeing;
    // PLAIN
}
static class Checksum {
    // CHECKSUM
    static int checks;
    static int TypeHash(Type t) => t.GetHashCode();
    static uint Bits(float x) => BitConverter.SingleToUInt32Bits(x);
    static bool IsLocal(DXEntity e) {
        Interlocked.Increment(ref checks);
        return SimContext.IsPrivate(e.ID);
    }
    public static Row[] Fill(List<DXEntity> world, int expectedChecks) {
        checks = 0;
        _fillList = world;
        int chunks = (world.Count + FillChunk - 1) / FillChunk;
        _chunkN = new int[chunks];
        _chunkRows = new Row[chunks][];
        Parallel.For(0, chunks, _fillChunk);
        if (checks != expectedChecks) throw new Exception("Unexpected checksum filter count");
        return _chunkRows.SelectMany((rows, i) => rows.Take(_chunkN[i])).ToArray();
    }
}
class Driver {
    const int ThreadsWanted = 4;
    static List<DXEntity> _shared = new(), local = new();
    static void Update(DXEntity e) { local.Add(e); e.Handlers?.Invoke(); }
    // PASS
    static void Check(bool condition) { if (!condition) throw new Exception("Wrong scenery update"); }
    static void Run(List<DXEntity> world) {
        local.Clear(); _shared.Clear(); LocalPassParallel(world, world.Count);
    }
    static string Mode => Environment.GetEnvironmentVariable("TEST_MERGE");
    static void CheckMerge() {
        var original = _shared;
        _shared = new List<DXEntity>(4) { new Army() };
        var chunk = new DXEntity[] { new Army(), new Army(), new Army(), new Army() };
        var first = _shared[0];
        var iterator = _shared.GetEnumerator();
        Check(!SharedMerge.TryAppend(chunk, 4)); // insufficient capacity
        Check(_shared.Count == 1 && _shared[0] == first && iterator.MoveNext());
        bool bulk = Mode == "bulk";
        Check(SharedMerge.TryAppend(chunk, 3) == bulk);
        if (bulk) {
            Check(_shared.Count == 4 && _shared[0] == first && _shared.Skip(1).SequenceEqual(chunk.Take(3)));
            bool invalidated = false;
            try { iterator.MoveNext(); } catch (InvalidOperationException) { invalidated = true; }
            Check(invalidated);
            _shared.Clear();
            // Invalid input must propagate. Never retry after a partial write.
            bool failed = false;
            try { SharedMerge.TryAppend(Array.Empty<DXEntity>(), 1); }
            catch (ArgumentException) { failed = true; }
            Check(failed && _shared.Count == 0);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int k = 0; k < 1024; k++) {
                _shared.Clear();
                Check(SharedMerge.TryAppend(chunk, chunk.Length));
            }
            Check(GC.GetAllocatedBytesForCurrentThread() == before);
            Check(_shared.SequenceEqual(chunk));
        } else Check(_shared.Count == 1 && _shared[0] == first && !iterator.MoveNext());
        _shared = original;
    }
    static void Main() {
        CheckMerge();
        var list = Enumerable.Range(0, 4130).Select(i => new DXEntity { Height = i }).ToList();
        Run(list);
        Check(_plainTypes == null && list[4100].LastH == 4100);
        ReplayClock.Optimize = true;
        Run(list);
        Check(PlainMisses == list.Count && PlainHits == 0);
        // The checksum observes a different list after the scenery pass. Test
        // stale slots, a cross-chunk swap, and growth beyond the cache itself.
        var changed = list.ToList();
        changed[0] = new Army { ID = 8, Position = new PointF(1.5f, -7f) };
        (changed[0], changed[4100]) = (changed[4100], changed[0]);
        changed[1] = new Army { ID = 7 };
        changed[2] = new Army { ID = 99 };
        changed[3] = new Army { ID = 9, Disposed = true };
        changed[4] = new Effect();
        changed[5] = null;
        while (changed.Count < PlainTypes.Length) changed.Add(null);
        changed.Add(new Army { ID = 10 });
        var rows = Checksum.Fill(changed, 5);
        Check(rows.Select(r => r.Id).SequenceEqual(new ulong[] { 7, 8, 10 }));
        ReplayClock.Optimize = false;
        Check(rows.SequenceEqual(Checksum.Fill(changed, changed.Count(e => e != null && !e.Disposed))));
        ReplayClock.SmoothSeat = true;
        Check(rows.SequenceEqual(Checksum.Fill(changed, 5)));
        int calls = 0;
        list[0].Handlers = () => calls++;
        list[1].Disposed = true; list[2].Freeing = true;
        list[1].Height = list[2].Height = 1234;
        list[10] = new Army(); list[11] = new Army { ID = 99 };
        list[2050] = new Effect(); list[2090] = null;
        list[4020] = new Army(); list[4100] = new DXEntity { Height = 42 };
        Run(list);
        Check(calls == 1 && local.SequenceEqual(new[] {list[0], list[11], list[2050]}));
        Check(_shared.SequenceEqual(new[] {list[10], list[4020]}));
        Check(list[4100].LastH == 42 && list[1].LastH == 1 && list[2].LastH == 2);
        Check(PlainHits == list.Count - 8 && DeferredLocals == 3);
        list[0].Handlers = null; list[0].Height = 456; list[11].ID = 9;
        Run(list);
        Check(calls == 1 && list[0].LastH == 456 && _shared.Count == 3 && local.Count == 1);
        ReplayClock.SmoothSeat = false;
        long before = PlainHits; Run(list);
        Check(PlainHits == before && _shared.Count == 3 && local.Count == 1);
        ReplayClock.Optimize = true;
        var wave = Enumerable.Range(0, 3 * Chunk).Select(i => new DXEntity()).ToList();
        Run(wave);
        before = PlainHits;
        wave[1] = new Army();
        wave[Chunk] = new Army { ID = 99 };
        wave[0].Handlers = () => { wave[2].Freeing = true; wave[2*Chunk].Disposed = true; };
        wave[2].Handlers = wave[2*Chunk].Handlers = () => throw new Exception("Stale lifecycle");
        wave.AddRange(Enumerable.Range(0, Chunk + 31).Select(i => new Army()));
        Run(wave);
        bool reuse = Environment.GetEnvironmentVariable("TABMP_PROBE_LOCAL_MERGE") == "1";
        Check(PlainHits - before == (reuse ? 3 * Chunk - 5 : 0));
        Check(local.SequenceEqual(new[] { wave[0], wave[Chunk] }));
        Check((_sharedRuns != null) == reuse);
        var fullRun = _sharedRuns?[3];
        // Exercise the dense/sparse merge boundary and a later empty chunk.
        foreach (int tail in new[] {31, 32, 33, 0}) {
            while (wave.Count < 4 * Chunk + tail) wave.Add(new Army());
            wave.RemoveRange(4 * Chunk + tail, wave.Count - 4 * Chunk - tail);
            Run(wave);
            if (reuse) Check(ReferenceEquals(fullRun, _sharedRuns[3]));
            Check(_shared.SequenceEqual(wave.Where(e => e is Army && e.ID != 99)));
            Check(_chunkShared.All(chunk => chunk.All(e => e == null)));
            Check(_chunkLocal.All(chunk => chunk.All(e => e == null)));
        }
        // Growth uses AddRange and caches its segment. A warmed bulk merge
        // ignores stale segments and reads the current worker array directly.
        _chunkShared[3] = null;
        Run(wave);
        if (reuse) Check(ReferenceEquals(fullRun, _sharedRuns[3]) == (Mode == "bulk"));
        Check(_shared.SequenceEqual(wave.Where(e => e is Army && e.ID != 99)));
    }
}
'''
