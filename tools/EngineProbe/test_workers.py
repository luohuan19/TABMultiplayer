"""Check the isolated worker barrier and its fallback."""

from pathlib import Path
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
        self.assertIn('if (Interlocked.Decrement(ref _pending) == 0 && (ReplayClock.Optimize || ReplayClock.SmoothSeat))', code)
        self.assertIn('if (++num == 32 && (ReplayClock.Optimize || ReplayClock.SmoothSeat))', code)
        self.assertIn('while (Volatile.Read(ref _pending) > 0) Monitor.Wait(_completed);', code)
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
        (self.lab / 'Test.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        (self.lab / 'Test.cs').write_text(HARNESS)
        subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=self.lab, check=True, timeout=90)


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
    class Log { public static void Info(string msg) {} public static void Error(string msg, Exception e) {} }
    class ReplayClock { public static bool Optimize, SmoothSeat; }
    class SimContext {
        public static long NextId;
        [ThreadStatic] public static bool Entered;
        public static void Enter() => Entered = true;
    }
    class Test {
        static void Main() {
            ReplayClock.Optimize = true;
            for (int phase = 0; phase < 5000; phase++) {
                ReplayClock.Optimize = phase < 2500;
                ReplayClock.SmoothSeat = !ReplayClock.Optimize;
                int[] calls = new int[phase % 65 + 1];
                TilePhase.ParallelFor(calls.Length, i => {
                    if (!SimContext.Entered) throw new Exception("work left the worker pool");
                    if (i == 0 && phase % 100 == 0) Thread.Sleep(2);
                    Interlocked.Increment(ref calls[i]);
                }, 3);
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
