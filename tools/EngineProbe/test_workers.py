"""Check the isolated worker barrier and its fallback."""

from pathlib import Path
import os
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_workers


class WorkerHooks(TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.lab = Path(temp.name)
        source = Path('TABMP.Sim/TilePhase.cs')
        self.original = (Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2' / source).read_text()
        self.path = self.lab / source
        self.path.parent.mkdir()
        self.path.write_text(self.original)

    def test_only_optimized_server_and_smooth_desktop_wait(self):
        prepare_workers.apply(self.lab)
        code = self.path.read_text()
        self.assertIn('if (Interlocked.Decrement(ref _pending) == 0 && _canPark)', code)
        self.assertIn('num == 32 && _canPark', code)
        self.assertLess(code.index('_canPark = authority || ReplayClock.SmoothSeat;'),
                        code.index('Interlocked.Increment(ref _gen)'))
        self.assertIn('while (Volatile.Read(ref _pending) > 0)\n\t\t\t\t\t{\n\t\t\t\t\t\twaited = true;', code)
        self.assertIn('Monitor.Wait(_completed);', code)
        self.assertIn('if (ReplayClock.Optimize) ConfigureWorkers(n);', code)
        self.assertIn('SpinOption("TABMP_PROBE_SPIN_US", 500)', code)
        self.assertIn('SpinOption("TABMP_PROBE_COORD_US", 0)', code)
        self.assertIn('SpinOption("TABMP_PROBE_NEAR_COORD_US", coordinator)', code)
        self.assertIn('SpinOption("TABMP_PROBE_SHARED_COORD_US", coordinator)', code)
        self.assertIn('SpinOption("TABMP_PROBE_CAPTURE_SPIN_US", worker)', code)
        self.assertIn('ParallelFor(count, _tileJob, threads, near ? WaitPhase.Near : WaitPhase.Shared);', code)
        self.assertIn('!authority ? 0 : phase == WaitPhase.Near ? _nearCoordinatorTicks', code)
        self.assertIn('phase == WaitPhase.Shared ? _sharedCoordinatorTicks : _coordinatorTicks;', code)
        self.assertLess(code.index('_roundSpinTicks = authority'), code.index('Interlocked.Increment(ref _gen)'))
        self.assertLess(code.index('!JoinRound(num)'), code.index('nextSpin = _roundSpinTicks;'))
        self.assertLess(code.index('nextSpin = _roundSpinTicks;'), code.index('!LeaveRound()'))
        self.assertIn('Stopwatch.GetTimestamp() + nextSpin;', code)
        self.assertIn('budget == 0 ? 0 : Stopwatch.GetTimestamp() + budget', code)
        self.assertLess(code.index('!JoinRound(num)'), code.index('_job(num4)'))
        self.assertLess(code.index('!LeaveRound()'), code.index('Interlocked.Decrement(ref _pending)'))
        self.assertLess(code.index('timing.Marks[me].End'), code.index('Interlocked.Decrement(ref _pending)'))
        self.assertLess(code.index('timing.Record('), code.index('_job = null;'))
        self.assertEqual(code.split('private static void RunTile')[1].split('public static void ParallelFor')[0],
                         self.original.split('private static void RunTile')[1].split('public static void ParallelFor')[0])

    def test_partial_patch_is_not_written(self):
        changed = self.original.replace('Thread.SpinWait(20);', 'Thread.SpinWait(50);')
        self.path.write_text(changed)
        with self.assertRaises(ValueError):
            prepare_workers.apply(self.lab)
        self.assertEqual(self.path.read_text(), changed)

    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_back_to_back_generations_and_failure(self):
        prepare_workers.apply(self.lab)
        # Delay exactly one not-yet-admitted worker across many complete
        # batches. It must not participate in a previous generation on wake.
        source = self.path.read_text()
        anchor = 'if (_elastic && !JoinRound(num)) continue;'
        self.assertEqual(source.count(anchor), 1)
        self.path.write_text(source.replace(anchor,
            'if (me == 2 && num == 1 && Test.Hold != null) Test.Hold.Wait(3000);\n' + anchor).replace(
                'nextSpin = _roundSpinTicks;',
                'nextSpin = _roundSpinTicks; Test.WorkerSpin = nextSpin;'))
        (self.lab / 'Test.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        (self.lab / 'Test.cs').write_text(HARNESS)
        subprocess.run(['dotnet', 'build', '--configuration', 'Release'], cwd=self.lab, check=True, timeout=90)
        executable = self.lab / 'bin/Release/net8.0/Test.dll'

        def run(mode, **options):
            env = {k: v for k, v in os.environ.items() if not k.startswith("TABMP_PROBE_")}
            env.update({'TABMP_PROBE_' + k: v for k, v in options.items()})
            return subprocess.run(['dotnet', executable, mode], cwd=self.lab, check=True, timeout=90,
                                  env=env, text=True, stdout=subprocess.PIPE).stdout

        self.assertEqual(run('standard'), '')
        for elastic in ('0', '1'):
            run('capture', CLASSIFY='1', ELASTIC=elastic)
            run('capture', CHECK_ASSIST='1', ELASTIC=elastic)
            run('check3-off', CAPTURE_ASSIST='1', ELASTIC=elastic)
            both = dict(CAPTURE_ASSIST='1', CHECK_ASSIST='1', ELASTIC=elastic)
            self.assertIn('BARRIER assist checksum=1 capture=1', run('capture3', **both))
            run('check3', **both)
            run('check3', CHECK_ASSIST='1', ELASTIC=elastic)
            run('capture3', CAPTURE_ASSIST='1', ELASTIC=elastic)
            run('classify', CLASSIFY='1', ELASTIC=elastic)
            run('classify3', CLASSIFY='1', ELASTIC=elastic)
            run('cells3', TILE_BALANCE='1', ELASTIC=elastic)
            for mode in ('routes3', 'routes2', 'routes4'):
                run(mode, CLASSIFY='1', ELASTIC=elastic)
        run('cells3-off', CLASSIFY='1', ELASTIC='1')
        run('cells4', TILE_BALANCE='1', ELASTIC='1')
        run('check3-off', ELASTIC='1')
        run('check4', CHECK_ASSIST='1', ELASTIC='1')
        run('capture4', CAPTURE_ASSIST='1', ELASTIC='1')
        run('classify-off', CLASSIFY='0', ELASTIC='1')
        run('classify3-off', CLASSIFY='0', ELASTIC='1')
        run('classify2', CLASSIFY='1', ELASTIC='1')
        self.assertEqual(run('desktop', SPIN_US='bad', COORD_US='bad', NEAR_COORD_US='bad',
                             SHARED_COORD_US='bad', CAPTURE_SPIN_US='bad', BARRIER='1'), '')
        self.assertEqual(run('reject', SPIN_US='-1'), '')
        self.assertEqual(run('reject', COORD_US='50.0'), '')
        self.assertEqual(run('reject', NEAR_COORD_US='-1'), '')
        self.assertEqual(run('reject', NEAR_COORD_US='50.0'), '')
        self.assertEqual(run('reject', SHARED_COORD_US='-1'), '')
        self.assertEqual(run('reject', CAPTURE_SPIN_US='50000'), '')
        self.assertEqual(run('reject', BARRIER='true'), '')
        self.assertEqual(run('reject', ELASTIC='yes'), '')
        self.assertEqual(run('late', ELASTIC='1'), '')
        switched = run('switch', COORD_US='500', NEAR_COORD_US='50', ELASTIC='1',
                       SHARED_COORD_US='50', CAPTURE_SPIN_US='50')
        self.assertIn('nearCoordUs=50', switched)
        self.assertIn('sharedCoordUs=50 captureSpinUs=50', switched)
        for worker, coord, elastic, near in (('50', '500', '0', ''), ('200', '200', '0', '1000'),
                                             ('500', '50', '1', ''), ('2000', '1000', '1', ''),
                                             ('2000', '500', '1', '50')):
            shared = '50' if near else ''
            result = run('measure', SPIN_US=worker, COORD_US=coord, BARRIER='1', ELASTIC=elastic,
                         NEAR_COORD_US=near, SHARED_COORD_US=shared, CAPTURE_SPIN_US=shared)
            self.assertIn(f'workerUs={worker} coordUs={coord} coordLoops=0 measure=1', result)
            self.assertIn(f'nearCoordUs={near or coord} nearCoordLoops=0', result)
            self.assertIn(f'sharedCoordUs={shared or coord} captureSpinUs={shared or worker}', result)
            self.assertIn('part=checksum calls=100 jobs=', result)
            self.assertIn('part=local calls=100 jobs=', result)
            self.assertIn('part=sort calls=100 jobs=', result)
            self.assertIn('part=shared calls=100 jobs=', result)
            self.assertIn('part=sprite calls=100 jobs=', result)
            self.assertIn('part=pose calls=100 jobs=', result)
            for line in result.splitlines():
                if ' part=' not in line:
                    continue
                fields = dict(pair.split('=') for pair in line.split()[1:])
                is_near = fields['part'] in ('sprite', 'pose')
                self.assertEqual(int(fields['nearCalls']), int(fields['calls']) if is_near else 0)
                budget = near if near and is_near else coord
                if fields['part'] == 'shared' and shared:
                    budget = shared
                if fields['part'] != 'other':
                    self.assertAlmostEqual(float(fields['coordBudgetUs']), int(budget), delta=1)
                self.assertLessEqual(float(fields['firstUs']), float(fields['lastUs']))
                for key in ('firstUs', 'lastUs', 'workUs', 'tailUs', 'wallUs'):
                    self.assertGreaterEqual(float(fields[key]), 0)
                observed = sum(float(fields[k]) for k in ('firstUs', 'workUs', 'tailUs'))
                self.assertAlmostEqual(observed, float(fields['wallUs']), delta=0.03)
        default = run('measure', BARRIER='1')
        self.assertIn('workerUs=500 coordUs=0 coordLoops=32', default)
        self.assertIn('nearCoordUs=0 nearCoordLoops=32', default)
        near_only = run('measure', NEAR_COORD_US='50')
        self.assertIn('coordUs=0 coordLoops=32 measure=0', near_only)
        self.assertIn('nearCoordUs=50 nearCoordLoops=0', near_only)
        self.assertNotIn(' part=', near_only)


# Compile the actual patched TilePhase with just its game dependencies stubbed.
HARNESS = r'''
using System;
using System.Threading;
using TABMP.Sim;
namespace DXVision {
    class DXPhysicWorld { public static void Invoke(Action action) => action(); }
    public class DXEntity { public bool Disposed; }
}
namespace HarmonyLib {
    public class Harmony { public void Patch(object m, object p) {} }
    class HarmonyMethod { public HarmonyMethod(Type t, string n) {} }
    class AccessTools { public static object Method(Type t, string n, Type[] a) => null; }
}
namespace TABMP.Game {
    class Engine { public static bool FreeingToPool(DXVision.DXEntity e) => false; }
}
namespace TABMP {
    class Log {
        public static void Info(string msg) { if (msg.StartsWith("BARRIER ")) Console.WriteLine(msg); }
        public static void Error(string msg, Exception e) {}
    }
    class ReplayClock { public static bool Optimize, SmoothSeat; }
    class SimContext {
        public static long NextId;
        [ThreadStatic] public static bool Entered;
        public static void Enter() => Entered = true;
    }
    class Test {
        internal static ManualResetEventSlim Hold;
        [ThreadStatic] internal static long WorkerSpin;
        static void FillParallel() => TilePhase.ParallelFor(4, i => {}, 3);
        static void LocalPassParallel() => TilePhase.ParallelFor(5, i => {}, 3);
        static void BuildTiles() => TilePhase.ParallelFor(2, i => {}, 3);
        static void Shared(DXVision.DXEntity e) {}
        static void One(DXVision.DXEntity e) {}
        static void InterpolateOne(DXVision.DXEntity e) {}

        static void Main(string[] args) {
            ReplayClock.Optimize = args[0] != "desktop";
            if (args[0] == "late") Hold = new ManualResetEventSlim(false);
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            if (args[0] == "capture") {
                Thread owner = Thread.CurrentThread;
                var phase = TilePhase.WaitPhase.Capture;
                int calls = 0, done = 0;
                try {
                    TilePhase.ParallelFor(8, i => {}, 3, TilePhase.WaitPhase.Classify,
                        captureOwner: () => calls++);
                    throw new Exception("Capture owner accepted in simulation");
                } catch (ArgumentException) {}
                using var started = new ManualResetEventSlim(false);
                using var release = new ManualResetEventSlim(false);
                for (int round = 0; round < 3; round++) {
                    started.Reset();
                    release.Reset();
                    try {
                        TilePhase.ParallelFor(17, i => {
                            if (Thread.CurrentThread == owner) throw new Exception("Owner took visual job");
                            if (i == 0) {
                                started.Set();
                                if (!release.Wait(5000)) throw new Exception("Owner did not overlap");
                                if (round == 2) throw new ApplicationException("worker");
                            }
                            Interlocked.Increment(ref done);
                        }, 3, phase, captureOwner: () => {
                            if (Thread.CurrentThread != owner || !started.Wait(5000))
                                throw new Exception("Wrong capture coordinator");
                            calls++;
                            release.Set();
                            if (round == 1) throw new ApplicationException("owner");
                        });
                        if (round != 0) throw new Exception("Capture failure swallowed");
                    } catch (InvalidOperationException e) when (
                        (round == 1 && e.InnerException?.Message == "owner") ||
                        (round == 2 && e.InnerException?.Message == "worker")) {}
                    if (calls != round + 1 || (round < 2 && done != (round + 1) * 17))
                        throw new Exception("Missing owner or premature exit");
                }
                int prior = done;
                TilePhase.ParallelFor(5, i => Interlocked.Increment(ref done), 3, phase);
                if (done != prior + 5 || calls != 3) throw new Exception("Owner leaked into later generation");
                return;
            }
            if (args[0] == "capture3" || args[0] == "capture4") {
                int workers = args[0] == "capture3" ? 3 : 4;
                Thread owner = Thread.CurrentThread;
                var phase = TilePhase.WaitPhase.Capture;
                for (int round = 0; round < 5; round++) {
                    ReplayClock.Optimize = round != 3;
                    int count = round == 2 ? 7 : 8;
                    bool enabled = workers == 3 && count >= 8 && ReplayClock.Optimize;
                    bool fail = enabled && round == 1;
                    var blocks = new int[count];
                    int assisted = 0, writes = 0;
                    using var ready = new CountdownEvent(workers);
                    using var release = new ManualResetEventSlim(false);
                    try {
                        TilePhase.ParallelFor(count, i => {
                            if (Interlocked.Increment(ref blocks[i]) != 1)
                                throw new Exception("Duplicate visual job");
                            if (Thread.CurrentThread == owner) {
                                if (!enabled || writes != 1 || i < workers)
                                    throw new Exception("Owner claimed too early");
                                assisted++;
                                release.Set();
                                if (fail) throw new ApplicationException("visual");
                            } else if (i < workers) {
                                // Hold the first job on each worker so the owner
                                // always has a remaining block after writing.
                                ready.Signal();
                                if (!release.Wait(5000)) throw new Exception("Workers stuck");
                            }
                        }, workers, phase, captureOwner: () => {
                            if (!ready.Wait(5000)) throw new Exception("Workers missed overlap");
                            writes++;
                            if (!enabled) release.Set();
                        });
                        if (fail) throw new Exception("Visual failure swallowed");
                    } catch (InvalidOperationException e) when (fail && e.InnerException?.Message == "visual") {}
                    if (writes != 1 || (assisted > 0) != enabled) throw new Exception("Incorrect owner work");
                    foreach (int n in blocks) if (n != 1) throw new Exception("Unfinished visual job");
                }
                TilePhase.ParallelFor(17, i => {
                    if (Thread.CurrentThread == owner) throw new Exception("Assisted without overlap");
                }, workers, phase);
                return;
            }
            if (args[0].StartsWith("classify") || args[0].StartsWith("routes") ||
                args[0].StartsWith("cells") || args[0].StartsWith("check")) {
                bool routes = args[0].StartsWith("routes");
                bool cells = args[0].StartsWith("cells");
                bool check = args[0].StartsWith("check");
                int workers = args[0].Contains("3") ? 3 : args[0].Contains("2") ? 2 : 4;
                bool enabled = routes ? workers == 3 : cells ? args[0] == "cells3" :
                    check ? args[0] == "check3" : args[0] == "classify" || args[0] == "classify3";
                var selected = routes ? TilePhase.WaitPhase.Routes :
                    cells ? TilePhase.WaitPhase.Cells : check ? TilePhase.WaitPhase.Checksum : TilePhase.WaitPhase.Classify;
                int threshold = routes || cells ? 4 : 8;
                Thread owner = Thread.CurrentThread;
                for (int round = 0; round < 200; round++) {
                    ReplayClock.Optimize = round % 5 != 4;
                    int count = round % 2 == 0 ? 31 : threshold - 1;
                    var part = round % 3 == 0 ? TilePhase.WaitPhase.Shared : selected;
                    bool assists = enabled && count >= threshold && ReplayClock.Optimize && part == selected;
                    var blocks = new int[count];
                    TilePhase.ParallelFor(count, i => {
                        bool coordinator = Thread.CurrentThread == owner;
                        if ((i == 0 && coordinator != assists) || (!assists && coordinator))
                            throw new Exception("Unapproved owner job");
                        Interlocked.Increment(ref blocks[i]);
                    }, workers, part);
                    foreach (var n in blocks) if (n != 1) throw new Exception("Missing or duplicate block");
                }
                if (!enabled) return;
                ReplayClock.Optimize = true;
                int drained = 0;
                try {
                    TilePhase.ParallelFor(31, i => {
                        if (i == 0) throw new ApplicationException("owner");
                        Thread.SpinWait(200);
                        Interlocked.Increment(ref drained);
                    }, workers, selected);
                    throw new Exception("Owner exception swallowed");
                } catch (InvalidOperationException e) when (e.InnerException?.Message == "owner") {}
                if (drained != 30) throw new Exception("Owner escaped before worker fence");
                TilePhase.ParallelFor(16, i => Interlocked.Increment(ref drained), workers, selected);
                if (drained != 46) throw new Exception("Failed generation leaked");
                return;
            }
            if (args[0] == "reject") {
                try { FillParallel(); }
                catch (InvalidOperationException) { return; }
                throw new Exception("Bad timing setting accepted");
            }
            if (args[0] == "switch") {
                FillParallel();
                // Check the actual budget observed by the worker inside an
                // admitted round, without measuring wall time on a busy CI host.
                void CheckSpin(TilePhase.WaitPhase pass, int micros) {
                    long expected = System.Diagnostics.Stopwatch.Frequency * micros / 1000000;
                    TilePhase.ParallelFor(50, i => {
                        if (WorkerSpin != expected) throw new Exception("wrong worker spin");
                    }, 3, pass);
                }
                CheckSpin(TilePhase.WaitPhase.Capture, 50);
                CheckSpin(TilePhase.WaitPhase.Default, 500);
                ReplayClock.Optimize = false;
                // The previous authority left nonzero budgets in the pool.
                // A normal caller spins and the workers do not send a pulse.
                var check = System.Threading.Tasks.Task.Run(() => {
                    foreach (TilePhase.WaitPhase pass in Enum.GetValues(typeof(TilePhase.WaitPhase)))
                    {
                        CheckSpin(pass, 500);
                        TilePhase.ParallelFor(1, i => Thread.Sleep(10), 3, pass);
                    }
                });
                if (!check.Wait(3000)) throw new Exception("stale coordinator wait");
                return;
            }
            if (args[0] == "measure") {
                var tiles = new[] { new TilePhase.Tile { Count = 1 } };
                var list = new[] { new DXVision.DXEntity() };
                var order = new[] { 0 };
                for (int i = 0; i < 100; i++) {
                    LocalPassParallel();
                    BuildTiles();
                    TilePhase.RunColour(tiles, 1, order, list, Shared, 3);
                    TilePhase.RunColour(tiles, 1, order, list, One, 3, near: true);
                    TilePhase.RunColour(tiles, 1, order, list, InterpolateOne, 3, near: true);
                    FillParallel();
                }
            }
            for (int phase = 0; phase < 5000; phase++) {
                if (phase == 100 && Hold != null) {
                    if (elapsed.ElapsedMilliseconds > 2500) throw new Exception("waited for unregistered worker");
                    Hold.Set();
                }
                ReplayClock.Optimize = args[0] != "desktop" && phase < 2500;
                ReplayClock.SmoothSeat = !ReplayClock.Optimize;
                int[] calls = new int[phase % 65 + 1];
                var pass = phase % 2 == 0 ? TilePhase.WaitPhase.Capture : TilePhase.WaitPhase.Default;
                TilePhase.ParallelFor(calls.Length, i => {
                    if (!SimContext.Entered) throw new Exception("work left the worker pool");
                    if (i == 0 && phase % 100 == 0) Thread.Sleep(2);
                    Interlocked.Increment(ref calls[i]);
                }, 3, pass);
                foreach (int n in calls) if (n != 1) throw new Exception("missed or duplicate work");
            }
            try {
                TilePhase.ParallelFor(6, i => throw new ApplicationException(), 3);
                throw new Exception("missed worker failure");
            } catch (InvalidOperationException e) when (e.InnerException is ApplicationException) {}
            int seen = 0;
            TilePhase.ParallelFor(15, i => Interlocked.Increment(ref seen), 3);
            if (seen != 15) throw new Exception("failed to resume");
        }
    }
}
'''
