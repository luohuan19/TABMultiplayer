"""Compare generated and stock queues. Set TABMP_BENCH_DEFERRED=1 to time both."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_deferred


class DeferredTests(TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.path = Path(tmp.name) / 'Deferred.cs'
        src = Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2/TABMP.Sim/Deferred.cs'
        self.original = src.read_text(encoding='utf-8')
        self.path.write_text(self.original, encoding='utf-8')

    def test_preserve_dispatch_and_reset(self):
        prepare_deferred.apply(self.path)
        code = self.path.read_text(encoding='utf-8')
        self.assertEqual(code.split('if (item.Visual)')[1], self.original.split('if (item.Visual)')[1])
        self.assertIn('_items.RemoveAt(count)', code)
        self.assertNotIn('_items.RemoveAt(num)', code)

    def test_drift_does_not_overwrite(self):
        changed = self.original.replace('item2.Seq < item.Seq', 'item2.Seq > item.Seq')
        self.path.write_text(changed, encoding='utf-8')
        with self.assertRaises(ValueError):
            prepare_deferred.apply(self.path)
        self.assertEqual(changed, self.path.read_text(encoding='utf-8'))

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_equivalence(self):
        root = self.path.parent
        prepare_deferred.apply(self.path)
        (root / 'Original.cs').write_text(self.original.replace('class Deferred', 'class Original'), encoding='utf-8')
        (root / 'Program.cs').write_text(HARNESS, encoding='utf-8')
        (root / 'Test.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        subprocess.run(['dotnet', 'run', '-c', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TABMP.Sim;

namespace DXVision {
    public class DXEntity { public ulong ID; }
    public class DXComponent { public DXEntity Entity; }
}
namespace TABMP.Game {
    static class G { public static ulong NeutralMethodKey(System.Reflection.MethodInfo m) => 37; }
}
static class Log {
    public static List<string> Lines;
    public static void Error(string message, Exception e) => Lines.Add(message + e.Message);
}
static class TilePhase {
    public static bool InTile;
    public static List<Action> Captured = new();
    public static void Capture(Action action) => Captured.Add(action);
}
static class SimContext {
    public static int Visual, Depth;
    public static bool InVisual => Visual != 0;
    public static void EnterVisual() => Visual++;
    public static void ExitVisual() => Visual--;
    public struct Scope : IDisposable { public void Dispose() => Depth--; }
    public static Scope Enter() { Depth++; return default; }
    public static void Reseed(ulong a, ulong b) => Log.Lines?.Add($"seed {a} {b}");
}
static class Test {
    static List<string> Run(Action<Action,long> add, Action<long> drain, Func<int> count, Action clear) {
        var trace = Log.Lines = new();
        void Push(int id, long tick) {
            add(() => {
                trace.Add($"id {id} {SimContext.Visual} {SimContext.Depth} {count()}");
                if (id == 1) { Push(10, 5); Push(11, 3); drain(3); Push(12, 2); }
                if (id == 2) { Push(13, 5); throw new Exception("visual"); }
                if (id == 3) throw new Exception("logic");
                if (id == 4) { clear(); Push(14, 7); }
            }, tick);
        }
        Push(1, 5);
        TilePhase.InTile = true;
        SimContext.EnterVisual();
        Push(2, 5);
        SimContext.ExitVisual();
        TilePhase.InTile = false;
        foreach (var a in TilePhase.Captured) a();
        TilePhase.Captured.Clear();
        Push(3, 5); Push(4, 7); Push(5, 7); Push(6, long.MaxValue);
        drain(4); drain(5); drain(7);
        if (count() != 0 || SimContext.Depth != 0 || SimContext.Visual != 0) throw new Exception();
        Push(7, long.MaxValue);
        Push(8, long.MinValue);
        var rng = new Random(1357);
        for (int i = 0; i < 4096; i++) {
            Push(100 + i, rng.Next(-20, 101));
            if (i % 200 == 0) drain(i / 100);
        }
        drain(long.MaxValue);
        if (count() != 0) throw new Exception();
        clear();
        return trace;
    }
    static double Time(int n, Action<Action,long> add, Action<long> drain) {
        Action callback = () => {};
        var ms = new double[7];
        for (int r = -2; r < ms.Length; r++) {
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < n; i++) add(callback, (i * 17) % 64);
            for (int i = 0; i < 64; i++) drain(i);
            if (r >= 0) ms[r] = sw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(ms);
        return ms[3];
    }
    public static void Main() {
        var stock = Run(Original.Add, Original.RunDue, () => Original.Count, Original.Clear);
        var heap = Run(Deferred.Add, Deferred.RunDue, () => Deferred.Count, Deferred.Clear);
        if (!stock.SequenceEqual(heap)) throw new Exception("Dispatch trace changed");
        Log.Lines = null;
        if (Environment.GetEnvironmentVariable("TABMP_BENCH_DEFERRED") == "1")
            foreach (int n in new[] { 64, 512, 4096 })
                Console.WriteLine($"n={n} scanMs={Time(n,Original.Add,Original.RunDue):F3} heapMs={Time(n,Deferred.Add,Deferred.RunDue):F3}");
    }
}
'''
