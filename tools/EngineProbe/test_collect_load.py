"""Check the optional one-time native server collection without loading the game."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent
BENCH = (HERE / 'AuthorityBenchmark.cs').read_text(encoding='utf-8')


class CollectLoad(TestCase):
    def test_before_ready_and_outside_timed_loops(self):
        probe = (HERE / 'AuthorityProbe.cs').read_text(encoding='utf-8')
        call = 'CollectAfterNativeLoad();'
        for source, start, guard, ready, run in (
            (probe, 'void RunAuthorityProbe(', 'if (slot == 0 && PlayerRoom) ' + call,
             'AUTH READY', 'limit = Serve('),
            (BENCH, 'void RunAuthorityBenchmark(', call, 'BENCH START', 'var clock = Stopwatch.StartNew()'),
        ):
            self.assertEqual(source.count(call), 1)
            body = source[source.index(start):]
            order = [body.index(token) for token in ('new NativeWorld(', guard, ready, run)]
            self.assertEqual(order, sorted(order))
            self.assertNotIn('GC.Collect(', body)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_server_flag_and_heap_threshold(self):
        start = BENCH.index('static void CollectAfterNativeLoad()')
        method = BENCH[start:BENCH.index('\n    }', start) + 6]
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / 'Program.cs').write_text(HARNESS.replace('// METHOD', method), encoding='utf-8')
            (root / 'Test.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (root / 'NuGet.Config').write_text(
                '<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(['dotnet', 'run', '-c', 'Release'], cwd=root, check=True, timeout=60)


HARNESS = r'''
using System;
using System.Diagnostics;

class Session {
    static class ReplayClock { public static bool Native, Optimize; }
    static class Log { public static int Calls; public static void Info(string line) => Calls++; }
    static class GC {
        public static long Bytes;
        public static int Calls, Reads;
        public static long GetTotalMemory(bool force) {
            if (force) throw new Exception("unexpected forced measurement");
            Reads++;
            return Bytes;
        }
        public static void Collect() => Calls++;
    }
    // METHOD
    static void Main() {
        const long threshold = 1L << 30;
        foreach (bool native in new[] {false, true})
        foreach (bool optimize in new[] {false, true})
        foreach (string flag in new[] {null, "0", "true", " 1", "1"})
        foreach (long bytes in new[] {threshold-1, threshold, 3*threshold}) {
            ReplayClock.Native = native;
            ReplayClock.Optimize = optimize;
            Environment.SetEnvironmentVariable("TABMP_PROBE_COLLECT_LOAD", flag);
            GC.Bytes = bytes;
            GC.Calls = GC.Reads = Log.Calls = 0;
            CollectAfterNativeLoad();
            bool enabled = native && optimize && flag == "1";
            int expected = enabled && bytes >= threshold ? 1 : 0;
            if (GC.Calls != expected || Log.Calls != expected || GC.Reads != (enabled ? 1+expected : 0))
                throw new Exception($"{native} {optimize} {flag} {bytes}");
        }
    }
}
'''
