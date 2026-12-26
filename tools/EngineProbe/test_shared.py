"""Verify the prepared cloud tile dispatch against the ordinary fast path."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_handlers
import prepare_shared


class SharedHooks(TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.lab = Path(temp.name)
        root = Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2'
        names = ('TABMP.Game/Engine.cs', 'TABMP.Sim/Driver.cs', 'TABMP.Sim/SimContext.cs')
        self.engine, self.driver, self.context = paths = [self.lab / name for name in names]
        for name, path in zip(names, paths):
            path.parent.mkdir(exist_ok=True)
            shutil.copyfile(root / name, path)
        prepare_handlers.apply(self.lab)

    def test_tile_only_and_one_dispatch_body(self):
        before = self.engine.read_text()
        driver = self.driver.read_text()
        context = self.context.read_text()
        prepare_shared.apply(self.lab)
        after = self.engine.read_text()
        self.assertEqual(before.split('if (tInfo.IsZX)', 1)[1], after.split('if (isZX)', 1)[1])
        self.assertIn('DispatchUpdate(e, action, tInfo.IsZX);', after)
        self.assertIn('DispatchUpdate(e, _eventOnUpdateEnt(e), true);', after)
        self.assertIn('if (Fast && (ReplayClock.Optimize || ReplayClock.SmoothSeat))', after)
        self.assertEqual(driver.replace('Engine.EntityUpdate(e);', 'Engine.UpdateSharedTile(e);', 1),
                         self.driver.read_text())
        self.assertEqual(context.replace('Trace.Context(a, b);', 'if (Trace.Enabled) Trace.Context(a, b);'),
                         self.context.read_text())

    def test_check_all_hooks_before_writing(self):
        self.context.write_text(self.context.read_text().replace('Trace.Context(a, b);', ''))
        before = [path.read_text() for path in (self.engine, self.driver)]
        with self.assertRaises(ValueError):
            prepare_shared.apply(self.lab)
        self.assertEqual(before, [path.read_text() for path in (self.engine, self.driver)])

    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_event_snapshot_and_reseed_order(self):
        prepare_shared.apply(self.lab)
        engine = self.engine.read_text()
        body = engine[engine.index('public static void EntityUpdateFast('):
                      engine.index('/// <summary>The same with timing')]
        project = self.lab / 'test'
        project.mkdir()
        (project / 'Test.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        (project / 'Test.cs').write_text(HARNESS.replace('// GENERATED', body))
        subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=project, check=True, timeout=90)


HARNESS = r'''
using System;
class ReplayClock { public static bool Optimize, SmoothSeat; }
class Test {
    public class DXEntity { public ulong ID; public Action Ev; public int LastH; }
    class TInfo { public bool Plain, IsZX; }
    class HEntry { public Action[] List; public ulong[] Keys; }
    static bool Fast = true;
    static int PlainSkipped, lookups;
    static string log;
    static TInfo Info(Type t) { lookups++; return new TInfo { Plain = false, IsZX = true }; }
    static Action _eventOnUpdateEnt(DXEntity e) { log += "read "; return e.Ev; }
    static void SpriteProgressZX(DXEntity e) { log += "sprite "; e.Ev = null; }
    static void _onUpdate(DXEntity e) { log += "update "; e.ID = 9; }
    static class SimContext {
        public static void Reseed(ulong id, ulong key) { log += $"{id}:{key} "; }
    }
    static HEntry Handlers(DXEntity e, Action action) => new HEntry {
        List = new[] {action, action}, Keys = new ulong[] { 4, 5 }
    };
    static int _h(DXEntity e) { log += "height"; return 7; }
    static void EntityUpdate(DXEntity e) {
        if (Fast) EntityUpdateFast(e);
        else log += "original";
    }
    // GENERATED
    static void Check(bool server, bool smooth, bool handlers) {
        ReplayClock.Optimize = server;
        ReplayClock.SmoothSeat = smooth;
        lookups = 0;
        log = "";
        var e = new DXEntity { ID = 2 };
        if (handlers) e.Ev = () => { log += "event "; e.ID++; };
        UpdateSharedTile(e);
        var expected = "read sprite 2:0 update " + (handlers ? "9:4 event 10:5 event " : "") + "height";
        if (log != expected || e.LastH != 7 || lookups != (server || smooth ? 0 : 1))
            throw new Exception($"Unexpected calls {log}, lookups {lookups}");
    }
    static void Main() {
        foreach (bool handlers in new[] {false, true}) {
            Check(false, false, handlers);
            Check(true, false, handlers);
            Check(false, true, handlers);
        }
        Fast = false;
        log = "";
        UpdateSharedTile(new DXEntity());
        if (log != "original") throw new Exception("Lost non-fast update");
    }
}
'''
