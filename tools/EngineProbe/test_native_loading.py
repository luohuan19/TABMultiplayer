"""Check the headless map loader against the actual patch with stand-in game methods."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent
PLATFORM = (HERE / 'NullPlatform.cs').read_text(encoding='utf-8')


class NativeLoadingTest(TestCase):
    def test_desktop_does_not_install_the_map_patch(self):
        clock = (HERE / 'ReplayClock.cs').read_text(encoding='utf-8')
        self.assertEqual(clock.count('NullPlatform.Install();'), 1)
        self.assertIn('if (headless) NullPlatform.Install();', clock)
        self.assertIn('headless = (Streaming && (!Seat || TestSeat))', clock)
        self.assertIn('HeadlessMapLoad.Install(h);', PLATFORM)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_headless_load_ranges(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / 'Program.cs').write_text(program(), encoding='utf-8')
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (root / 'NuGet.Config').write_text('<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(['dotnet', 'run', '-c', 'Release'], cwd=root, check=True, timeout=90)


def program():
    return HARNESS.replace('/* patch */', PLATFORM[PLATFORM.index('internal static class HeadlessMapLoad'):])


HARNESS = r'''
using System;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Sim;

namespace DXVision {
    static class DXHelper_Task {
        public static void For(int a, int b, Action<int> visit, int c, int d) {}
        public static void For(int a, int b, Action<int,int> visit, int c, int d) {}
    }
}
namespace HarmonyLib {
    static class AccessTools {
        public static MethodInfo Method(Type type, string name, Type[] args) => type.GetMethod(name, args);
    }
    class HarmonyMethod {
        internal MethodInfo method;
        public HarmonyMethod(Type type, string name) {
            method = type.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
        }
    }
    class Harmony {
        public Func<int,int,Action<int,int>,bool> RunOriginal;
        public void Patch(MethodInfo original, HarmonyMethod prefix) {
            if (RunOriginal != null || original.DeclaringType != typeof(DXHelper_Task) ||
                original.Name != "For" || original.GetParameters()[2].ParameterType != typeof(Action<int,int>))
                throw new Exception("Wrong task overload");
            RunOriginal = prefix.method.CreateDelegate<Func<int,int,Action<int,int>,bool>>();
        }
    }
}
namespace TABMP {
    /* patch */
    class ReplayClock { public static bool Native; }
    namespace MP { class CloudImport { public static bool Active; } }
    namespace Sim {
        class SimContext { public static bool InSim, Active; }
        class Driver { public static long TicksRun; }
    }
    namespace Game {
        class G {
            public static MethodInfo M(string name, Type first, Type second) {
                const string drawer = "ZX.GameSystems.ZXMapDrawer+<>c__DisplayClass58_0::";
                if (!name.StartsWith(drawer, StringComparison.Ordinal)) throw new MissingMethodException();
                return typeof(Drawer).GetMethod(name.Substring(drawer.Length), new[] {first, second})
                    ?? throw new MissingMethodException();
            }
        }
    }
    class Drawer {
        public int calls;
        public Exception failure;
        public (int, int, int) last;
        public void method_0(int lo, int hi) { if (failure != null) throw failure; calls++; last = (0, lo, hi); }
        public void method_1(int lo, int hi) { calls++; last = (1, lo, hi); }
        public void method_2(int lo, int hi) { calls++; last = (2, lo, hi); }
        public void method_3(int lo, int hi) { calls++; last = (3, lo, hi); }
        public void unrelated(int lo, int hi) => throw new Exception("Unrelated pass");
    }
    class Program {
        static void Check(bool ok) { if (!ok) throw new Exception("Unexpected map loading behavior"); }
        public static void method_0(int lo, int hi) => throw new Exception("Unrelated callback");
        static void Main() {
            var plain = new Harmony();
            HeadlessMapLoad.Install(plain);
            Check(plain.RunOriginal == null);
            foreach (bool import in new[]{false, true}) {
                ReplayClock.Native = !import;
                MP.CloudImport.Active = import;
                var hook = new Harmony();
                HeadlessMapLoad.Install(hook);
                var run = hook.RunOriginal;
                var d = new Drawer();
                Action<int,int>[] passes = {d.method_0, d.method_1, d.method_2, d.method_3};
                for (int i = 0; i < passes.Length; ++i) {
                    Check(!run(4, 127, passes[i]));
                    Check(d.calls == i+1 && d.last == (i, 4, 127));
                }
                Check(!run(20, 20, d.method_1) && d.calls == 5 && d.last == (1, 20, 20));
                Check(run(0, 1, d.unrelated) && run(0, 1, method_0) && run(0, 1, null));
                Check(run(0, 1, passes[0] + passes[1]));
                SimContext.InSim = true;
                Check(run(0, 1, d.method_0));
                SimContext.InSim = false;
                SimContext.Active = true;
                Check(run(0, 1, d.method_1));
                SimContext.Active = false;
                Driver.TicksRun = 1;
                Check(run(0, 1, d.method_2));
                Check(run(0, 1, d.method_3));
                Driver.TicksRun = 0;
                Check(d.calls == 5);
                d.failure = new InvalidOperationException("original loader failure");
                try {
                    run(0, 1, d.method_0);
                    throw new Exception("Loader exception suppressed");
                }
                catch (InvalidOperationException ex) { Check(ReferenceEquals(ex, d.failure)); }
            }
        }
    }
}
'''
