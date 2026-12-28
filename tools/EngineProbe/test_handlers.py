"""Exercise the cloud event index without game assets."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_handlers


class HandlerHooks(TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.lab = Path(temp.name)
        source = Path('TABMP.Game/Engine.cs')
        self.original = (Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2' / source).read_text()
        self.path = self.lab / source
        self.path.parent.mkdir()
        self.path.write_text(self.original)

    def test_keys_dispatch_and_fallback_are_preserved(self):
        prepare_handlers.apply(self.lab)
        code = self.path.read_text()
        self.assertIn('if (ReplayClock.Optimize || ReplayClock.SmoothSeat)', code)
        self.assertIn('ReferenceEquals(entry.Owner, e)', code)
        self.assertIn('ReferenceEquals(entry.Ev, ev)', code)
        self.assertIn('_handlers.TryGetValue(e, out var value)', code)
        self.assertIn(self.original.split('private static ulong HandlerKey')[1].split(
            'private static HEntry Handlers')[0], code)
        self.assertIn('if (shared == null) array2[i] = HandlerKey(invocationList, i);', code)
        self.assertIn('array[i] = (Action)invocationList[i];', code)
        self.assertEqual(self.original.split('public static bool TryPlainUpdate')[1],
                         code.split('public static bool TryPlainUpdate')[1])

    def test_partial_patch_is_not_written(self):
        changed = self.original.replace('HandlerListsBuilt++;', 'return value;')
        self.path.write_text(changed)
        with self.assertRaises(ValueError):
            prepare_handlers.apply(self.lab)
        self.assertEqual(self.path.read_text(), changed)

    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_identity_concurrency_and_idle_eviction(self):
        prepare_handlers.apply(self.lab)
        code = self.path.read_text()
        parts = [code[code.index(start):code.index(end)] for start, end in (
            ('private sealed class RefEq', '/// <summary>DXGame._Entities'),
            ('private static readonly ConcurrentDictionary<DXEntity', 'public static long PlainSkipped'),
            ('public static void FastTick', '/// <summary>A plain entity'))]
        project = self.lab / 'test'
        project.mkdir()
        (project / 'Test.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        (project / 'Test.cs').write_text(HARNESS.replace('// GENERATED', '\n'.join(parts)))
        subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=project, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Reflection;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
class DXEntity { public ulong ID; }
class ReplayClock { public static bool Optimize, SmoothSeat; }
class G {
    [ThreadStatic] public static int Reads;
    public static ulong NeutralMethodKey(MethodInfo m) { Reads++; return m.Name == "A" ? 1UL : 2UL; }
}
class Test {
    // GENERATED
    static void A() {}
    static void B() {}
    static void Check(bool ok) { if (!ok) throw new Exception("Invalid handler index"); }
    sealed class Unit {
        public int Calls;
        public void A() { Calls++; }
        public void B() { Calls *= 10; }
        public Action Update => new Action(A) + B + A;
    }
    static void CheckPatterns() {
        var x = new Unit();
        var y = new Unit();
        var first = BuildHandlers(new DXEntity(), x.Update);
        var reads = G.Reads;
        var next = BuildHandlers(new DXEntity(), y.Update);
        Check(ReferenceEquals(first.Keys, next.Keys) && G.Reads == reads);
        Check(!ReferenceEquals(first.List, next.List));
        foreach (var handler in next.List) handler();
        Check(y.Calls == 11 && x.Calls == 0);
        var swapped = BuildHandlers(new DXEntity(), new Action(x.A) + x.A + x.B);
        Check(!ReferenceEquals(first.Keys, swapped.Keys));
        Check(swapped.Keys[0] == 32 && swapped.Keys[1] == 33 && swapped.Keys[2] == 63);
        Check(first.Keys[0] == 32 && first.Keys[1] == 63 && first.Keys[2] == 33);
        Check(ReferenceEquals(first.Keys, BuildHandlers(new DXEntity(), y.Update).Keys));
        var third = BuildHandlers(new DXEntity(), new Action(y.B) + y.A + y.A);
        Check(third.Keys[0] == 63 && third.Keys[1] == 32 && third.Keys[2] == 33);
        Check(first.Keys[0] == 32 && first.Keys[1] == 63 && first.Keys[2] == 33);
    }
    static void Main() {
        const string option = "TABMP_PROBE_HANDLER_KEYS";
        Environment.SetEnvironmentVariable(option, null);
        var e = new DXEntity { ID = 3 };
        var other = new DXEntity { ID = 3 };
        Action a = new Action(A), b = new Action(B), ab = a + b + a;
        FastTick(0, 0);
        Check(_handlerIndex == null);
        ReplayClock.Optimize = true;
        FastTick(0, 2);
        var original = Handlers(e, ab);
        Check(!ReferenceEquals(original.Keys, BuildHandlers(other, ab).Keys));
        Check(original.List.Length == 3 && original.List[0] == a && original.List[1] == b && original.List[2] == a);
        Check(original.Keys[0] == 32 && original.Keys[1] == 63 && original.Keys[2] == 33);
        Check(Handlers(e, ab) == original && Handlers(other, ab) != original);
        Check(Handlers(other, b).Ev == b && Handlers(e, ab) == original);
        var changed = Handlers(e, a);
        Check(changed != original && Handlers(e, new Action(A)) != changed);
        var active = Handlers(e, ab);
        for (int tick = 1; tick <= 1800; tick++) {
            FastTick(tick, 2);
            Check(Handlers(e, ab) == active);
        }
        for (int tick = 1801; tick <= 3600; tick++) FastTick(tick, 2);
        Check(_handlerIndex[3] == null && Handlers(e, ab) != active);
        Environment.SetEnvironmentVariable(option, "1");
        FastTick(0, 2);
        Check(_handlerIndex[3] == null);
        CheckPatterns();
        Parallel.For(0, 1000, i => CheckPatterns());
        Action large = null;
        for (int i = 0; i <= MaxPatternLength; i++) large += a;
        Check(!ReferenceEquals(BuildHandlers(e, large).Keys, BuildHandlers(other, large).Keys));
        ReplayClock.Optimize = false;
        ReplayClock.SmoothSeat = true;
        FastTick(0, 2);
        Check(!ReferenceEquals(BuildHandlers(e, ab).Keys, BuildHandlers(other, ab).Keys));
        Parallel.For(0, 5000, i => {
            var owner = (i & 1) == 0 ? e : other;
            var ev = (i & 2) == 0 ? a : b;
            var entry = Handlers(owner, ev);
            Check(ReferenceEquals(entry.Owner, owner) && ReferenceEquals(entry.Ev, ev));
        });
        e.ID = ulong.MaxValue;
        Check(Handlers(e, ab).Ev == ab);
        ReplayClock.SmoothSeat = false;
        FastTick(0, 2);
        Check(_handlerIndex == null && Handlers(e, ab).Ev == ab);
    }
}
'''
