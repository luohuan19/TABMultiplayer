"""Compare generated shared tiles with the original callback, draw and lifecycle order."""

from pathlib import Path
import shutil
import subprocess
from unittest import TestCase, skipUnless

import prepare_reseed
import prepare_sharedloop
import test_reseed


def part(text, left, right):
    return text[text.index(left):text.index(right, text.index(left))]


class SharedLoop(TestCase):
    def setUp(self):
        fixture = test_reseed.ReseedTests()
        self.addCleanup(fixture.doCleanups)
        fixture.setUp()
        self.lab = fixture.lab
        self.driver = self.lab / 'TABMP.Sim/Driver.cs'
        self.engine = fixture.engine
        self.context = fixture.context
        self.tiles = self.lab / 'TABMP.Sim/TilePhase.cs'
        shutil.copyfile(Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2/TABMP.Sim/TilePhase.cs', self.tiles)
        prepare_reseed.apply(self.lab)

    def test_refuse_source_drift_atomically(self):
        self.tiles.write_text(self.tiles.read_text().replace('_update(dXEntity);', 'Other(dXEntity);'))
        self.assert_rejected()

    def test_refuse_new_side_effect_before_aliases(self):
        self.context.write_text(self.context.read_text().replace(
            'ref bool installed = ref _installed;', 'Observe();\n\t\tref bool installed = ref _installed;'))
        self.assert_rejected()

    def assert_rejected(self):
        files = [self.tiles, self.driver, self.engine, self.context]
        before = [p.read_bytes() for p in files]
        with self.assertRaises(ValueError):
            prepare_sharedloop.apply(self.lab)
        self.assertEqual(before, [p.read_bytes() for p in files])

    def test_preserve_ordinary_dispatch_and_commit(self):
        engine = self.engine.read_text()
        tiles = self.tiles.read_text()
        context = self.context.read_text()
        prepare_sharedloop.apply(self.lab)
        for old, new, anchor in ((engine, self.engine.read_text(), 'private static void DispatchUpdate('),
                                 (tiles, self.tiles.read_text(), 'public static void RunColour(')):
            self.assertEqual(old[old.index(anchor):], new[new.index(anchor):])
        patched = self.context.read_text()
        extra = part(patched, 'internal delegate void UnitLoop(', 'internal static void InvokeSeededHandlers(')
        self.assertEqual(context, patched.replace(extra, ''))
        self.assertIn('loop(tile, ref _installed, ref _ctxKey, ref _rngState)', extra)
        body = extra.split('internal static void InvokeUnitHandlers(')[1]
        for field in ('_installed', '_ctxKey', '_rngState'):
            self.assertNotIn(field, body)
        self.assertIn(body.split('\n\t{\n')[1].strip(), context)

    def program(self):
        prepare_sharedloop.apply(self.lab)
        e, c, d, t = (p.read_text() for p in (self.engine, self.context, self.driver, self.tiles))
        sim = part(c, 'public static class SimContext', '/// <summary>Host and client use different local bands')
        sim = sim.replace('=> tile => loop(tile, ref _installed, ref _ctxKey, ref _rngState);',
                          '''=> AccessTools.NoByRef ? throw new NotSupportedException() : tile => {
                              Interlocked.Increment(ref Engine.UnitTiles);
                              loop(tile, ref _installed, ref _ctxKey, ref _rngState);
                          };''')
        engine = part(e, 'private sealed class RefEq', '/// <summary>DXGame._Entities')
        engine += part(e, 'public static void FastTick', '/// <summary>A plain entity')
        engine += part(e, 'internal static void UpdateSharedTile', '/// <summary>The same with timing')
        driver = part(d, 'private static readonly Action<DXEntity> _tileUpdate', 'private static readonly Action<DXEntity> _tileInterp')
        tile = part(t, 'private static DXEntity[] _ents;', 'private static Action<int> _job;')
        tile += part(t, 'private static void RunTile(Tile t)', '/// <summary>Runs body(')
        prelude = test_reseed.HARNESS.split('static class Engine {')[0]
        prelude = (prelude.replace('// CONTEXT', sim)
                   .replace('class DXEntity { public ulong ID; public Action Event, Update; public float LastH; }', ENTITY)
                   .replace('throw new Exception(s,e);', 'Trace.Values.Add(40000);'))
        return ('using System.Linq.Expressions;\n' + prelude +
                CHECK.replace('// ENGINE', engine).replace('// DRIVER', driver).replace('// TILE', tile))

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_order_lifecycle_ownership_exceptions_and_streams(self):
        project = self.lab / 'test'
        project.mkdir()
        (project / 'Tests.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        (project / 'Program.cs').write_text(self.program())
        subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=project, check=True, timeout=90)


ENTITY = r'''
class DXEntity {
    public ulong ID;
    public bool Dead, Returning, FailFree, FailSetter;
    public Action Update, EventOnUpdate, Sprite;
    public bool Disposed { get { Trace.Values.Add(ID + 1000); return Dead; } }
    public bool FreeingToPool {
        get {
            Trace.Values.Add(ID + 2000);
            if (FailFree) throw new InvalidOperationException("free");
            return Returning;
        }
    }
    public float _H;
    public float LastH {
        set {
            Trace.Values.Add(3000 + ID);
            Trace.Values.Add(BitConverter.SingleToUInt32Bits(value));
            if (FailSetter) throw new Exception("setter");
        }
    }
}
'''


CHECK = r'''
static class ModInfo {
    public const string ExpectedExeMd5 = "verified";
    public class BuildInfo { public string Id = "gog", Md5 = ExpectedExeMd5; }
    public static BuildInfo Build = new();
}
static class AccessTools {
    public static bool Bad, NoByRef;
    public static MethodInfo PropertyGetter(Type type, string name) =>
        Bad ? null : type.GetProperty(name).GetMethod;
}
static class Engine {
    static ConcurrentDictionary<DXEntity,HEntry> _handlers = new(new RefEq());
    static int HandlerListsBuilt;
    public static bool Fast = true;
    static Action<DXEntity> _onUpdate = e => e.Update?.Invoke();
    static float _h(DXEntity e) => e._H;
    static Action _eventOnUpdateEnt(DXEntity e) => e.EventOnUpdate;
    static void SpriteProgressZX(DXEntity e) { Trace.Values.Add(6000 + e.ID); e.Sprite?.Invoke(); }
    public static bool FreeingToPool(DXEntity e) => e.FreeingToPool;
    static void EntityUpdate(DXEntity e) => Trace.Values.Add(7000 + e.ID);
    // ENGINE
    public static int LoopCalls, UnitTiles;
    public static bool Seeded => _seedHandlers;
    public static void Reset() {
        SharedLoop = null;
        _sharedLoopChecked = _seedOptionRead = false;
        FastTick(0, 100);
        LoopCalls = UnitTiles = 0;
        var bound = SharedLoop;
        if (bound != null) SharedLoop = t => { Interlocked.Increment(ref LoopCalls); bound(t); };
    }
}
static class Ownership {
    public static volatile bool On;
    [ThreadStatic] public static int Current;
    public static int EnterEntity(DXEntity e) {
        Trace.Values.Add(8000 + e.ID);
        int prev = Current;
        Current = (int)e.ID;
        return prev;
    }
    public static void Restore(int prev) { Trace.Values.Add(9000 + (uint)Current); Current = prev; }
}
static class Driver {
    public static long TicksRun;
    // DRIVER
    public static Action<DXEntity> Shared => _tileUpdate;
}
static class TilePhase {
    public class Tile { public int Start, Count; }
    [ThreadStatic] static Tile _cur;
    public static bool Active => _cur != null;
    static long TilesRun;
    // TILE
    public static void Setup(DXEntity[] world, Action<DXEntity> body) { _ents = world; _update = body; }
    public static void Run(int start, int count) => RunTile(new Tile { Start=start, Count=count });
}
class Test {
    const string Setting = "TABMP_PROBE_SHARED_LOOP";
    const string UnitSetting = "TABMP_PROBE_UNIT_LOOP";
    static void Check(bool ok) { if (!ok) throw new Exception("shared tile dispatch mismatch"); }
    static List<ulong>[] Round(bool optimize, bool trace, bool own, bool fast) {
        Environment.SetEnvironmentVariable(Setting, optimize ? "1" : "0");
        ReplayClock.Optimize = true;
        Trace.Enabled = trace;
        SimContext.SessionSeed = 441;
        SimContext.Tick = 82;
        Ownership.On = own;
        Engine.Fast = fast;
        Engine.Reset();
        Check((Engine.SharedLoop != null) == optimize);
        const int threads = 4, spacing = 10;
        var entities = new DXEntity[threads * spacing];
        for (int i=0; i<entities.Length; i++) entities[i] = new DXEntity { ID=(ulong)i + 41 };
        TilePhase.Setup(entities, Driver.Shared);
        var output = new List<ulong>[threads];
        var workers = new Thread[threads];
        for (int s=0; s<threads; s++) {
            int slot=s;
            workers[s] = new Thread(() => {
                output[slot] = Trace.Values = new List<ulong>();
                int first = slot*spacing + 1;
                var a = entities[first];
                var native = new DXRandom();
                a.Sprite = () => a.EventOnUpdate = () => Trace.Values.Add(17500);
                a.Update = () => {
                    Trace.Values.Add((ulong)Ownership.Current);
                    SimContext.Observe();
                    a.ID += 100;
                    a._H = -0.0f;
                    entities[first+1].Dead = true;
                    entities[first+2].Returning = true;
                    entities[first+3] = new DXEntity { ID = a.ID + 123, Update = () => Trace.Values.Add(16000) };
                    entities[first+4].EventOnUpdate = () => throw new Exception("handler");
                };
                a.EventOnUpdate = () => {
                    SimContext.Observe();
                    Trace.Values.Add(15000);
                    a.ID++;
                    Check(SimContext.TryNext(native, out var draw));
                    Trace.Values.Add(draw);
                    using (SimContext.Enter()) {
                        Engine.UpdateSharedTile(new DXEntity {
                            ID=a.ID+1000, EventOnUpdate=() => {
                                SimContext.Observe();
                                Check(SimContext.TryNext(DXRandom.Global, out var nested));
                                Trace.Values.Add(nested);
                            }
                        });
                    }
                    SimContext.Observe();
                };
                a.EventOnUpdate += () => {
                    SimContext.Observe();
                    a._H = BitConverter.UInt32BitsToSingle(0x7fc00123);
                    Trace.Values.Add(15500);
                };
                entities[first+5].FailSetter = true;
                entities[first+6].Update = () => throw new Exception("update");
                entities[first+7].EventOnUpdate = () => Trace.Values.Add(17000);
                using (SimContext.Enter()) {
                    SimContext.MarkNative(native, -9);
                    TilePhase.Run(first, 8);
                    SimContext.Observe();
                    if (fast) {
                        Check(Trace.Values.Contains(15000) && Trace.Values.Contains(15500) &&
                            Trace.Values.Contains(16000) && !Trace.Values.Contains(17500) &&
                            Trace.Values.Contains(17000) && Trace.Values.Contains(0x7fc00123));
                    }
                    Check(!TilePhase.Active && Ownership.Current == 0);
                    entities[first].FailFree = true;
                    try { TilePhase.Run(first, 1); throw new Exception("missing lifecycle exception"); }
                    catch (InvalidOperationException ex) when (ex.Message == "free") {}
                    Check(!TilePhase.Active && Ownership.Current == 0);
                }
            });
            workers[s].Start();
        }
        foreach (var worker in workers) worker.Join();
        Check(Engine.LoopCalls == (optimize ? 2 * threads : 0));
        bool units = optimize && Engine.Seeded && !AccessTools.NoByRef &&
            Environment.GetEnvironmentVariable(UnitSetting) == "1";
        Check(Engine.UnitTiles == (units ? 2 * threads : 0));
        return output;
    }
    static void Main() {
        Environment.SetEnvironmentVariable(Setting, "1");
        Environment.SetEnvironmentVariable(UnitSetting, "1");
        Environment.SetEnvironmentVariable("TABMP_PROBE_RESEED", "1");
        ReplayClock.Optimize = false; Engine.Reset(); Check(Engine.SharedLoop == null);
        ReplayClock.Optimize = true;
        ModInfo.Build.Id = "steam"; Engine.Reset(); Check(Engine.SharedLoop == null);
        ModInfo.Build.Id = "gog"; ModInfo.Build.Md5 = "other"; Engine.Reset(); Check(Engine.SharedLoop == null);
        ModInfo.Build.Md5 = ModInfo.ExpectedExeMd5;
        AccessTools.Bad = true; Engine.Reset(); Check(Engine.SharedLoop == null);
        AccessTools.Bad = false;
        AccessTools.NoByRef = true;
        Round(true, false, false, true); // Fall back to the existing compiled tile.
        AccessTools.NoByRef = false;
        foreach (string invalid in new[] { "0", "true", " 1" }) {
            Environment.SetEnvironmentVariable(UnitSetting, invalid);
            Round(true, false, false, true);
        }
        foreach (string unit in new string[] { null, "1" })
        foreach (bool trace in new[] { false, true })
        foreach (bool owner in new[] { false, true })
        foreach (bool fast in new[] { true, false }) {
            // Use the ordinary event loop as the reference for both reseed
            // modes. Round checks that both original subscriptions fired,
            // despite the sprite replacing the event before OnUpdate.
            Environment.SetEnvironmentVariable(UnitSetting, unit);
            Environment.SetEnvironmentVariable("TABMP_PROBE_RESEED", "0");
            var old = Round(false, trace, owner, fast);
            Check(!Engine.Seeded);
            foreach (bool seeded in new[] { false, true }) {
                Environment.SetEnvironmentVariable("TABMP_PROBE_RESEED", seeded ? "1" : "0");
                foreach (bool loop in new[] { false, true }) {
                    if (!loop && !seeded) continue;
                    var next = Round(loop, trace, owner, fast);
                    Check(Engine.Seeded == seeded);
                    for (int i=0; i<old.Length; i++) Check(System.Linq.Enumerable.SequenceEqual(old[i], next[i]));
                }
            }
        }
        Trace.Values = new List<ulong>();
        int calls = 0;
        int previous = Engine.LoopCalls;
        TilePhase.Setup(new[] { new DXEntity(), new DXEntity { Dead=true } }, e => calls++);
        TilePhase.Run(0,2);
        Check(calls==1 && Engine.LoopCalls==previous);
    }
}
'''
