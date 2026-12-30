"""Exercise the generated Pre with mutable bodies, absent hooks and invalid builds."""

import os
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
import unittest

import prepare_body_lookahead
import prepare_physops


class BodyLookahead(unittest.TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.lab = Path(tmp.name)
        self.path = self.lab / 'TABMP.Sim/PhysicsStep.cs'
        self.path.parent.mkdir()
        root = Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2'
        shutil.copyfile(root / 'TABMP.Sim/PhysicsStep.cs', self.path)
        prepare_physops.install_writeback(self.path.parent)

    def test_reject_drift(self):
        before = self.path.read_text().replace('_startUpdate(e);', 'Changed(e);')
        self.path.write_text(before)
        with self.assertRaises(ValueError):
            prepare_body_lookahead.apply(self.lab)
        self.assertEqual(before, self.path.read_text())

    def test_live_read_and_no_per_body_setup(self):
        old = self.path.read_text()
        prepare_body_lookahead.apply(self.lab)
        code = self.path.read_text()
        tail = 'private static void Native()'
        self.assertEqual(code.split(tail)[1], old.split(tail)[1])
        self.assertEqual(code.count('FieldRefAccess<DXEntity, Action>'), 1)
        self.assertEqual(code.count('GetEnvironmentVariable("TABMP_PROBE_BODY_READAHEAD")'), 1)
        pre = code.split('public static void Pre(')[1].split(tail)[0]
        self.assertNotIn('GetEnvironmentVariable', pre)
        self.assertNotIn('new ', pre)
        self.assertEqual(pre.count('_startUpdate(e);'), 2)
        self.assertEqual(pre.count('DXEntity e = bodies[i].GameEntity;'), 2)
        self.assertLess(pre.index('GC.KeepAlive(field(future)?.Target);'), pre.rindex('DXEntity e ='))
        with self.assertRaises(ValueError):
            prepare_body_lookahead.apply(self.lab)

    @unittest.skipUnless(shutil.which('dotnet'), 'requires .NET SDK')
    def test_live_mutation_fallback_and_exceptions(self):
        prepare_body_lookahead.apply(self.lab)
        code = self.path.read_text().split('public static class PhysicsStep')[1].split(
            '/// <summary>The native step (1/12 s).')[0]
        for missing in (False, True):
            d = self.lab / ('missing' if missing else 'present')
            d.mkdir()
            (d / 'Test.csproj').write_text('''<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework>
<NuGetAudit>false</NuGetAudit></PropertyGroup></Project>''')
            fixture = HARNESS.replace('@distance', str(prepare_body_lookahead.DISTANCE))
            if missing:
                fixture = fixture.replace('EventOnStartUpdatePhysics', 'OtherCallback')
            (d / 'Program.cs').write_text(fixture.replace('// PRE', code))
            for i, mode in enumerate(['missing'] if missing else ['off', 'bad', 'throw', 'null', 'on']):
                env = dict(os.environ, MODE=mode,
                           TABMP_PROBE_BODY_READAHEAD={'off': '0', 'bad': 'true'}.get(mode, '1'))
                subprocess.run(['dotnet', 'run', '-c', 'Release'] + (['--no-build'] if i else []),
                               cwd=d, env=env, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;

static class PhysicsStep // PRE
}
class DXGame { public void OnStartPhysics() {} }
class DXPhysicWorld {
    internal static bool Initialized = true, Enabled = true;
    internal static object Sync = new();
    internal static List<DXPhysicBody> Bodies = new();
    static Manager PostMethods = new();
    class Manager { public void ExecuteAll() {} }
}
class DXPhysicBody {
    internal DXEntity Unit;
    internal DXEntity GameEntity => Unit;
    internal DXPhysicBody(int id) { Unit = new DXEntity { Id = id }; }
}
class DXEntity {
    internal Action EventOnStartUpdatePhysics;
    internal int Id;
    internal void StartUpdatePhysics() {
        Program.Seen.Add(Id);
        EventOnStartUpdatePhysics?.Invoke();
    }
}
namespace HarmonyLib {
    static class AccessTools {
        public delegate ref F FieldRef<T,F>(T entity);
        public static int Binds, Reads;
        public static FieldRef<T,F> FieldRefAccess<T,F>(string name) {
            Binds++;
            if (Program.Mode == "throw") throw new MissingFieldException();
            if (Program.Mode == "null") return null;
            FieldRef<DXEntity,Action> read = Read;
            return (FieldRef<T,F>)(object)read;
        }
        static ref Action Read(DXEntity unit) {
            Reads++;
            return ref unit.EventOnStartUpdatePhysics;
        }
    }
}
class ModInfo {
    internal static ModInfo Build;
    internal string Id = "gog", Md5 = ExpectedExeMd5;
    internal const string ExpectedExeMd5 = "verified";
}
static class Log {
    public static int Calls;
    public static void Info(string s) {
        Program.Check(s == "BODY READAHEAD distance=@distance");
        Calls++;
    }
}
static class ReplayClock { public static bool Optimize = true; }
class Program {
    public static string Mode = Environment.GetEnvironmentVariable("MODE");
    public static List<int> Seen = new();
    public static void Check(bool ok) { if (!ok) throw new Exception("lookahead invariant " + Mode); }
    static void Main() {
        var game = new DXGame();
        var list = DXPhysicWorld.Bodies;
        const int d = @distance;
        for (int i=0; i<d+4; i++) list.Add(new DXPhysicBody(i));
        void Run() { Seen.Clear(); PhysicsStep.Pre(game); }
        Run();
        ModInfo.Build = new ModInfo { Id = "steam" };
        Run();
        ModInfo.Build = new ModInfo { Md5 = "other" };
        Run();
        ModInfo.Build = new ModInfo();
        ReplayClock.Optimize = false;
        Run();
        ReplayClock.Optimize = true;
        Check(AccessTools.Binds == 0 && Log.Calls == 0 && Seen.Count == list.Count);
        bool on = Mode == "on";
        Run();
        Check(AccessTools.Reads == (on ? 4 : 0));
        Environment.SetEnvironmentVariable("TABMP_PROBE_BODY_READAHEAD", on ? "0" : "1");
        int calls = 0;
        list[d].Unit.EventOnStartUpdatePhysics = () => throw new Exception("stale");
        list[d+1] = null;
        list[d+2].Unit = null;
        list[0].Unit.EventOnStartUpdatePhysics = () => {
            list[d] = new DXPhysicBody(70);
            list[d].Unit.EventOnStartUpdatePhysics = () => calls++;
            list.Add(new DXPhysicBody(71));
        };
        list[1].Unit.EventOnStartUpdatePhysics = () => list.RemoveAt(d+1);
        Run();
        Check(calls == 1 && Seen.Count == d+3 && Seen[d] == 70 && Seen[d+1] == d+3 && Seen[d+2] == 71);
        Check(AccessTools.Reads == (on ? 7 : 0));
        Check(Log.Calls == (on ? 1 : 0));
        Check(AccessTools.Binds == (on || Mode == "throw" || Mode == "null" ? 1 : 0));
        list[0].Unit.EventOnStartUpdatePhysics = () => throw new ApplicationException();
        try { Run(); throw new Exception("lost callback exception"); }
        catch (ApplicationException) { Check(Seen.Count == 1); }
    }
}
'''
