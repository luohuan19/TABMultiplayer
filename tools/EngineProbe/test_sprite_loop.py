"""Compare the GOG sprite batch with per-entity dispatch on independent simulation threads."""

from pathlib import Path
import shutil
import subprocess
from unittest import TestCase, skipUnless

import prepare_sharedloop
import prepare_sprite_loop
import test_reseed
import test_sharedloop


class SpriteLoop(TestCase):
    def setUp(self):
        fixture = test_sharedloop.SharedLoop()
        self.addCleanup(fixture.doCleanups)
        fixture.setUp()
        self.lab = fixture.lab
        self.sprite = self.lab / 'TABMP.Sim/SpritePull.cs'
        shutil.copyfile(Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2/TABMP.Sim/SpritePull.cs', self.sprite)
        self.context = fixture.context
        self.tiles = fixture.tiles
        prepare_sharedloop.apply(self.lab)

    def test_preserves_commit_and_non_tile_pull(self):
        before = self.sprite.read_text().split('public static void Run(List<DXEntity>')[1]
        commit = self.tiles.read_text().split('public static void RunColour(')[1]
        prepare_sprite_loop.apply(self.lab)
        self.assertEqual(before, self.sprite.read_text().split('public static void Run(List<DXEntity>')[1])
        self.assertEqual(commit, self.tiles.read_text().split('public static void RunColour(')[1])
        self.assertIn('SimContext.BindUnitThread(Batch)', self.sprite.read_text())
        self.assertIn('internal static void SeedUpdate(', self.context.read_text())

    def test_reject_changed_pull_before_writing(self):
        self.sprite.write_text(self.sprite.read_text().replace('_fastPull(obj2);', 'Other(obj2);'))
        files = self.sprite, self.context, self.tiles
        original = [p.read_bytes() for p in files]
        with self.assertRaises(ValueError):
            prepare_sprite_loop.apply(self.lab)
        self.assertEqual(original, [p.read_bytes() for p in files])

    def program(self):
        prepare_sprite_loop.apply(self.lab)
        sim = test_sharedloop.part(self.context.read_text(), 'public static class SimContext',
                                   '/// <summary>Host and client use different local bands')
        sprite = self.sprite.read_text().split('namespace TABMP.Sim;')[1]
        sprite = sprite.replace('public static class SpritePull', 'internal static class SpritePull')
        prelude = test_reseed.HARNESS.split('static class Engine {')[0]
        prelude = (prelude.replace('// CONTEXT', sim)
                   .replace('class DXEntity { public ulong ID; public Action Event, Update; public float LastH; }', ENTITY)
                   .replace('public static Type T(string name) => typeof(int);', METHODS)
                   .replace('throw new Exception(s,e);', 'Trace.Values.Add(90000);'))
        return ('using System.Linq.Expressions;\nusing System.Linq;\n' + prelude + sprite + PROGRAM)

    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_live_entities_exceptions_and_rng(self):
        project = self.lab / 'test'
        project.mkdir()
        (project / 'Tests.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        (project / 'Program.cs').write_text(self.program())
        subprocess.run(['dotnet', 'run', '-c', 'Release'], cwd=project, check=True, timeout=90)


METHODS = r'''
    public static Type T(string name) => name == "ZX.ZXEntityDefaultParams" ? typeof(Params) : typeof(int);
    public static MethodInfo M(string name) => name switch {
        "ZX.Entities.ZXEntity::method_22" => typeof(DXEntity).GetMethod("Parameters"),
        "ZX.Entities.ZXEntity::method_4" => typeof(DXEntity).GetMethod("GetSprite"),
        "ZX.Components.CSprite::method_1" => typeof(Sprite).GetMethod("Pull"),
        _ => throw new Exception(name)
    };
'''

ENTITY = r'''
class Params { public bool CanBePulled { get; set; } }
class Sprite {
    public Action Next;
    public void Pull() { Next(); }
}
class StaticEntity : DXEntity {}
class DXEntity {
    public ulong ID;
    public bool Dead, Pool, FailFree, FailGet;
    public object Body = new();
    public Sprite Current;
    public Action OnGet;
    public bool Disposed { get { Trace.Values.Add(ID + 1000); return Dead; } }
    public bool FreeingToPool {
        get {
            Trace.Values.Add(ID + 2000);
            if (FailFree) throw new ApplicationException("pool");
            return Pool;
        }
    }
    public Params Parameters() => new() { CanBePulled = !(this is StaticEntity) };
    public Sprite GetSprite() {
        Trace.Values.Add(ID + 3000);
        if (FailGet) throw new ApplicationException("sprite");
        OnGet?.Invoke();
        return Current;
    }
}
'''

PROGRAM = r'''
static class Engine {
    public static bool Fast;
    public static bool FreeingToPool(DXEntity e) => e.FreeingToPool;
    public static void UpdateAndResolve(DXEntity e, Action a, out Action[] list, out ulong[] keys)
        => throw new Exception("unexpected entity update");
}
static class TilePhase {
    internal class Tile { internal int Start, Count; }
    public static DXEntity[] Units;
    internal static DXEntity SharedEntityAt(int i) => Units[i];
}
class Test {
    static void Check(bool yes) { if (!yes) throw new Exception("sprite batch mismatch"); }
    static List<ulong> Exercise(bool batch, int start) {
        Trace.Values = new List<ulong>();
        var world = TilePhase.Units;
        var native = new DXRandom();
        void Draw() {
            SimContext.Observe();
            Check(SimContext.TryNext(DXRandom.Global, out uint a));
            Check(SimContext.TryNext(native, out uint b));
            Trace.Values.Add(a);
            Trace.Values.Add(b);
        }
        DXEntity Unit(int id) {
            var e = new DXEntity { ID = (ulong)(id + start) };
            e.Current = new Sprite { Next = () => { Trace.Values.Add(5000 + e.ID); Draw(); } };
            return e;
        }
        for (int i=0; i<10; i++) world[start+i] = Unit(i+1);
        var first = world[start];
        first.OnGet = () => first.ID += 100;
        first.Current.Next = () => {
            Draw();
            using (SimContext.Enter()) SpritePull.OneAction(Unit(90));
            Draw();
            world[start+1].Dead = true;
            world[start+2].Pool = true;
            world[start+3] = Unit(80);
        };
        world[start+4].Body = null;
        world[start+5].Current = null;
        world[start+6] = new StaticEntity { ID = 70, Current = Unit(77).Current };
        world[start+7].Current.Next = () => { Draw(); throw new ApplicationException("pull"); };
        world[start+9].FailFree = true;
        using (SimContext.Enter()) {
            SimContext.MarkNative(native, -9);
            var tile = new TilePhase.Tile { Start=start, Count=10 };
            try {
                if (batch) SpritePull.RunFast(tile);
                else for (int i=start; i<start+10; i++) {
                    var e = world[i];
                    if (!e.Disposed && !Engine.FreeingToPool(e)) SpritePull.OneAction(e);
                }
                throw new Exception("lost lifecycle failure");
            }
            catch (ApplicationException ex) when (ex.Message == "pool") {}
            Draw();
        }
        Check(Trace.Values.Contains((ulong)(5080 + start)) && Trace.Values.Contains((ulong)(5009 + start)));
        Check(!Trace.Values.Contains((ulong)(5077 + start)) && !Trace.Values.Contains(90000UL));
        return Trace.Values;
    }

    static void Main() {
        SimContext.Tick = 83;
        SimContext.SessionSeed = 891;
        ReplayClock.Optimize = true;
        TilePhase.Units = new DXEntity[64];
        // Enter the generated path first with unbound delegates.
        Engine.Fast = true;
        var cold = Exercise(true, 1);
        Check(cold.SequenceEqual(Exercise(false, 1)));
        foreach (bool fast in new[] { true, false })
        foreach (bool trace in new[] { true, false }) {
            Engine.Fast = fast;
            Trace.Enabled = trace;
            var threads = Enumerable.Range(0,4).Select(i => new Thread(() => {
                int start = i*16+1;
                var expected = Exercise(false, start);
                Check(expected.SequenceEqual(Exercise(true, start)));
            })).ToArray();
            foreach (var t in threads) t.Start();
            foreach (var t in threads) t.Join();
        }
        // Unlike a failure inside Pull, an accessor failure disables the pass.
        Engine.Fast = true;
        Trace.Values = new();
        TilePhase.Units[0] = new DXEntity { ID=100, FailGet=true };
        TilePhase.Units[1] = new DXEntity { ID=101 };
        SpritePull.RunFast(new TilePhase.Tile { Start=0, Count=2 });
        Check(Trace.Values.Count(x => x == 90000) == 1 && !Trace.Values.Contains(3101UL));
    }
}
'''
