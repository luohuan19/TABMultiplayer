"""Exercise prepared tile writes and the live physics diagnostics gate."""

import os
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_physops
import prepare_tileperf
import prepare_workers


class PhysicsWriteTests(TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.lab = Path(tmp.name)
        source = Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2/TABMP.Sim'
        dest = self.lab / 'TABMP.Sim'
        dest.mkdir()
        for name in ('Driver.cs', 'TilePhase.cs', 'SimHooks.cs'):
            shutil.copyfile(source / name, dest / name)
        prepare_workers.apply(self.lab)
        prepare_tileperf.apply(self.lab)
        self.phase = dest / 'TilePhase.cs'
        self.hooks = dest / 'SimHooks.cs'

    def test_unknown_replay_leaves_source_intact(self):
        broken = self.phase.read_text().replace('ops[l]();', 'ops[l].Invoke();')
        self.phase.write_text(broken)
        hooks = self.hooks.read_bytes()
        with self.assertRaises(ValueError):
            prepare_physops.apply(self.lab)
        self.assertEqual(self.phase.read_text(), broken)
        self.assertEqual(self.hooks.read_bytes(), hooks)

    def test_unknown_touch_leaves_both_files_intact(self):
        broken = self.hooks.read_text().replace('OutsideTouch.Outside;', 'SomethingElse.Outside;')
        self.hooks.write_text(broken)
        phase = self.phase.read_bytes()
        with self.assertRaises(ValueError):
            prepare_physops.apply(self.lab)
        self.assertEqual(self.phase.read_bytes(), phase)
        self.assertEqual(self.hooks.read_text(), broken)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_rank_order_mixed_writes_and_reuse(self):
        project = self.lab / 'test'
        project.mkdir()
        (project / 'Test.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        env = {k: v for k, v in os.environ.items() if not k.startswith('TABMP_PROBE_')}
        for mode in ('original', 'prepared'):
            if mode == 'prepared':
                prepare_physops.apply(self.lab)
            shutil.copyfile(self.phase, project / 'TilePhase.cs')
            hooks = self.hooks.read_text()
            start = hooks.index('public override bool OutsideSimulation')
            end = hooks.index('public override bool UpdateGameLogic', start)
            (project / 'Test.cs').write_text(HARNESS.replace('// TOUCH GETTER', hooks[start:end]))
            subprocess.run(['dotnet', 'build', '--configuration', 'Release'], cwd=project,
                           check=True, env=env, timeout=90)
            for role in ('standard', 'optimized'):
                subprocess.run(['dotnet', project / 'bin/Release/net8.0/Test.dll', role, mode],
                               cwd=project, check=True, env=env, timeout=90)


HARNESS = r'''
using System;
using System.Reflection;
using System.Text;
using DXVision;
using TABMP.Sim;

namespace HarmonyLib {
    public class Harmony { public void Patch(object m, object p) {} }
    class HarmonyMethod { public HarmonyMethod(Type t, string n) {} }
    class AccessTools { public static object Method(Type t, string n, Type[] a) => null; }
}
namespace DXVision {
    abstract class DXSimHooks { public abstract bool OutsideSimulation { get; } }
    public class DXEntity { public bool Disposed; public int Index; }
    class DXPhysicWorld {
        public static void Invoke(Action action) {
            // Simulate the Harmony prefix on both entry and replay.
            if (!TilePhase.PhysicsInvoke_Prefix(action)) return;
            TABMP.Test.Mark(action == null ? "null " : "P");
            action?.Invoke();
        }
    }
}
namespace TABMP.Game {
    class Engine { public static bool FreeingToPool(DXEntity e) => false; }
}
namespace TABMP.Sim {
    static class OutsideTouch {
        [ThreadStatic] public static bool Value;
        [ThreadStatic] public static int Reads;
        public static bool Outside { get { Reads++; return Value; } }
    }
    sealed class SimHooks : DXSimHooks {
        // TOUCH GETTER
    }
}
namespace TABMP {
    class Config { public static Config Current; public bool Diagnostics; }
    class ReplayClock { public static bool Optimize, SmoothSeat, Native; }
    class SimContext { public static long NextId; public static void Enter() {} }
    class Log {
        public static void Info(string msg) {}
        public static void Error(string msg, Exception e) => Test.Mark("!" + e.GetType().Name + " ");
    }
    class Test {
        static readonly StringBuilder trace = new();
        static int coordinator;
        static void Check(bool ok) { if (!ok) throw new Exception("Unexpected tile writes: " + trace); }
        static void CheckTouches(bool prepared) {
            DXSimHooks hooks = new SimHooks();
            void Probe() {
                bool read = !prepared || Config.Current == null || Config.Current.Diagnostics;
                foreach (bool outside in new[] { true, false }) {
                    OutsideTouch.Value = outside;
                    int before = OutsideTouch.Reads;
                    if (hooks.OutsideSimulation != (read && outside) ||
                        OutsideTouch.Reads != before + (read ? 1 : 0))
                        throw new Exception("Unexpected outside-simulation check or TLS read");
                }
            }
            Probe(); // Startup before config initialization.
            Config.Current = new Config { Diagnostics = true };
            Probe();
            Config.Current.Diagnostics = false;
            Probe();
            Config.Current.Diagnostics = true;
            Probe();
            Config.Current = new Config { Diagnostics = false };
            Probe();
            Config.Current = null;
            Probe();
        }
        public static void Mark(string label) {
            Check(!TilePhase.InTile && Environment.CurrentManagedThreadId == coordinator);
            trace.Append(label);
        }
        static void Mixed(DXEntity entity) {
            int n = entity.Index;
            Check(TilePhase.Capture(() => Mark("A" + n + " ")));
            DXPhysicWorld.Invoke(() => Mark(n + " "));
            Check(TilePhase.Capture(null));
            DXPhysicWorld.Invoke(null);
            DXPhysicWorld.Invoke(() => throw new InvalidOperationException());
            Check(TilePhase.Capture(() => DXPhysicWorld.Invoke(() => Mark("Z" + n + " "))));
        }

        static readonly Action noop = () => {};
        static long bytes;
        static void Burst(DXEntity entity) {
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1024; i++) Check(!TilePhase.PhysicsInvoke_Prefix(noop));
            bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        }

        // A spare slot in a retained list must not keep the action's target alive.
        static void Empty(TilePhase.Tile tile) {
            var ops = tile.Ops;
            Check(ops.Count == 0);
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var slots = (Array)ops.GetType().GetField("_items", flags).GetValue(ops);
            foreach (object entry in slots)
                if (entry != null) Check(entry.GetType().GetField("action", flags).GetValue(entry) == null);
        }

        static void Main(string[] args) {
            ReplayClock.Native = true;
            ReplayClock.Optimize = args[0] == "optimized";
            CheckTouches(args[1] == "prepared");
            coordinator = Environment.CurrentManagedThreadId;
            Check(!TilePhase.Capture(noop) && TilePhase.PhysicsInvoke_Prefix(noop));
            Check(TilePhase.PhysicsInvoke_Prefix(null) && TilePhase.OpsCaptured == 0);
            var tiles = new TilePhase.Tile[8];
            var units = new DXEntity[16];
            var order = new int[tiles.Length];
            for (int i = 0; i < tiles.Length; i++) {
                tiles[i] = new TilePhase.Tile { Start = 2*i, Count = 2 };
                order[i] = tiles.Length - 1 - i;
            }
            var expected = new StringBuilder();
            for (int i = 0; i < units.Length; i++) {
                units[i] = new DXEntity { Index = i };
                expected.Append($"A{i} P{i} !NullReferenceException null P!InvalidOperationException PZ{i} ");
            }
            for (int pass = 1; pass <= 4; pass++) {
                trace.Clear();
                TilePhase.RunColour(tiles, tiles.Length, order, units, Mixed, 3);
                Check(trace.ToString() == expected.ToString());
                Check(TilePhase.OpsCaptured == 6 * units.Length * pass);
                foreach (var tile in tiles) Empty(tile);
            }
            // Grow once, then capture an existing delegate without allocating wrappers.
            tiles[0].Count = 1;
            order[0] = 0;
            for (int i = 0; i < 2; i++) {
                trace.Clear();
                TilePhase.RunColour(tiles, 1, order, units, Burst, 3);
                Check(trace.ToString() == new string('P', 1024));
                Empty(tiles[0]);
            }
            Check(TilePhase.OpsCaptured == 24 * units.Length + 2048);
            // The physics world enters the prefix a second time on the
            // coordinator. Measure that pass without the test trace writer.
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1024; i++) Check(TilePhase.PhysicsInvoke_Prefix(noop));
            long replayBytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Console.WriteLine($"{args[0]} {args[1]} 1024 callbacks capture={bytes} replay={replayBytes}");
            if (args[1] == "prepared") Check(bytes == 0 && replayBytes == 0);
        }
    }
}
'''
