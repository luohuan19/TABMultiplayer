"""Exercise the prepared actor dispatch and random streams without the game."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_handlers
import prepare_shared
import prepare_reseed


class ReseedTests(TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.lab = Path(tmp.name)
        root = Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2'
        for name in ('TABMP.Game/Engine.cs', 'TABMP.Sim/SimContext.cs', 'TABMP.Sim/Driver.cs'):
            (self.lab / name).parent.mkdir(exist_ok=True)
            shutil.copyfile(root / name, self.lab / name)
        self.context = self.lab / 'TABMP.Sim/SimContext.cs'
        self.engine = self.lab / 'TABMP.Game/Engine.cs'
        prepare_handlers.apply(self.lab)
        prepare_shared.apply(self.lab)

    def test_default_paths_and_authority_guard(self):
        c = self.context.read_text()
        prepare_reseed.apply(self.lab)
        e = self.engine.read_text()
        patched = self.context.read_text()
        self.assertIn('if (!_seedOptionRead && ReplayClock.Optimize)', e)
        self.assertIn('if (action != null && _seedHandlers && ReplayClock.Optimize)', e)
        self.assertIn('Environment.GetEnvironmentVariable("TABMP_PROBE_RESEED") == "1"', e)
        self.assertIn('SimContext.Reseed(e.ID, keys[i]);', e)
        self.assertEqual(c.split('public static void SetShared')[1], patched.split('public static void SetShared')[1])
        self.assertIn(c.split('/// <summary>Sets the engine randoms')[0].rstrip(), patched)
        self.assertEqual(patched.count('if (Trace.Enabled) Trace.Context(a, b);'), 2)
        self.assertIn('ref ulong stream = ref _rngState;', patched)
        self.assertIn('ref ulong context = ref _ctxKey;', patched)

    def test_one_stream_lookup_per_entity_including_on_update(self):
        prepare_reseed.apply(self.lab)
        sim = self.context.read_text().split('internal static void InvokeSeededHandlers(')[1].split('\n\t}', 1)[0]
        for field in ('_installed', '_ctxKey', '_rngState'):
            self.assertEqual(sim.count('ref ' + field), 1)
        sequence = ['SeedUpdate(e.ID, 0uL,', 'Engine.UpdateAndResolve(e, snapshot,',
                    'SeedUpdate(e.ID, keys[i],', 'list[i]();']
        positions = [sim.index(item) for item in sequence]
        self.assertEqual(positions, sorted(positions))
        body = self.engine.read_text().split('internal static void UpdateAndResolve(')[1].split('\n\t}', 1)[0]
        self.assertLess(body.index('_onUpdate(e);'), body.index('Handlers(e, snapshot);'))

    def test_rejects_drift_before_writing(self):
        old = self.context.read_bytes()
        bad = self.engine.read_text().replace('list[i]();', 'Invoke(list[i]);')
        self.engine.write_text(bad)
        with self.assertRaises(ValueError):
            prepare_reseed.apply(self.lab)
        self.assertEqual(self.context.read_bytes(), old)
        self.assertEqual(self.engine.read_text(), bad)

    def source(self):
        prepare_reseed.apply(self.lab)
        c = self.context.read_text()
        e = self.engine.read_text()
        sim = c[c.index('public static class SimContext'):c.index('/// <summary>Host and client use different local bands')]
        handlers = e[e.index('private sealed class RefEq'):e.index('/// <summary>DXGame._Entities')]
        handlers += e[e.index('public static void FastTick'):e.index('/// <summary>A plain entity')]
        handlers += e[e.index('private static bool _seedOptionRead'):e.index('/// <summary>The same with timing')]
        return HARNESS.replace('// CONTEXT', sim).replace('// DISPATCH', handlers)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_streams_and_nested_callbacks(self):
        project = self.lab / 'test'
        project.mkdir()
        (project / 'Test.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        (project / 'Test.cs').write_text(self.source())
        subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=project, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

public class DXRandom {
    [ThreadStatic] static DXRandom _Global;
    public static DXRandom Global => _Global;
    public DXRandom(int seed = 12) {}
}
class DXBehaviour<T> { [ThreadStatic] public static DXRandom _GlobalRandom; }
class DXEntity { public ulong ID; public Action Event, Update; public float LastH; }
static class Patches { public static readonly DXRandom BehaviourRandom = new DXRandom(); }
static class G {
    public static Type T(string name) => typeof(int);
    public static ulong NeutralMethodKey(MethodInfo m) => (ulong)m.MetadataToken;
}
static class Log {
    public static void Info(string s) {}
    public static void Error(string s, Exception e) => throw new Exception(s,e);
}
static class ReplayClock { public static bool Optimize, SmoothSeat; }
static class Trace {
    public static bool Enabled;
    [ThreadStatic] public static List<ulong> Values;
    public static void Context(ulong a, ulong b) { Values.Add(a); Values.Add(b); }
    public static void NativeDraw() => Values.Add(1);
    public static void Draw(uint n) => Values.Add(n);
}
// CONTEXT
    public static void Observe() {
        Trace.Values.Add(_ctxKey);
        Trace.Values.Add(_rngState);
        Trace.Values.Add((ulong)(_visual * 100 + _depth));
    }
}
static class Engine {
    static ConcurrentDictionary<DXEntity,HEntry> _handlers = new(new RefEq());
    static int HandlerListsBuilt;
    static Action<DXEntity> _onUpdate = e => e.Update?.Invoke();
    static void SpriteProgressZX(DXEntity e) {}
    static float _h(DXEntity e) => 5;
    // DISPATCH
    public static bool Configured => _seedHandlers;
    public static void ResetOption() { _seedOptionRead = _seedHandlers = false; }
    public static void Run(DXEntity e) => DispatchUpdate(e, e.Event, true);
}
class Test {
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    static List<ulong> Exercise(int id, bool serial) {
        Trace.Values = new List<ulong>();
        var r = new Random(id);
        var own = new DXRandom();
        var secondary = new DXRandom();
        var e = new DXEntity {ID=unchecked(ulong.MaxValue - (ulong)id * 1000000)};
        int calls = 0;
        void Draw(DXRandom instance) {
            bool ok = SimContext.TryNext(instance, out uint value);
            Trace.Values.Add(ok ? value : ulong.MaxValue);
        }
        var nested = new DXEntity { ID = e.ID + 42 };
        nested.Event = () => { Draw(own); Draw(DXRandom.Global); nested.ID++; };
        nested.Event += () => { SimContext.Reseed(12, 34); Draw(own); };
        void Step() {
            // Observe both fields even if this handler makes no draws.
            SimContext.Observe();
            ++calls;
            e.ID++;
            if (serial) {
                SimContext.Tick += 311;
                SimContext.SessionSeed += 712351;
                SimContext.FastReseed = r.Next(3) != 0;
            }
            switch (r.Next(12)) {
                case 0: Draw(DXRandom.Global); break;
                case 1: Draw(own); Draw(own); break;
                case 2: Draw(Patches.BehaviourRandom); break;
                case 3: Draw(secondary); break;
                case 4: SimContext.MarkNative(own, r.Next()); break;
                case 5: Trace.Values.Add((uint)SimContext.NextSeed()); break;
                case 6: SimContext.EnterVisual(); Draw(own); SimContext.ExitVisual(); break;
                case 7: using (SimContext.Enter()) Engine.Run(nested); Draw(DXRandom.Global); break;
                case 8: SimContext.Reseed(0,0); Draw(own); SimContext.Reseed(0,0); Draw(own); break;
                case 9: throw new InvalidOperationException("interrupted callback");
            }
        }
        Action events = Step;
        events += Step; events += Step; events += Step;
        int updates = 0;
        e.Update = () => {
            SimContext.Observe();
            e.ID++;
            e.Event = null;
            Draw(own);
            if (++updates % 11 == 0) {
                using (SimContext.Enter()) Engine.Run(nested);
                SimContext.Observe();
            }
            if (updates % 13 == 0) throw new InvalidOperationException("interrupted callback");
        };
        using (SimContext.Enter()) {
            SimContext.MarkNative(own, -6);
            for (int i = 0; i < 3000; i++) {
                e.Event = i % 7 == 0 ? null : events;
                int before = calls;
                try { Engine.Run(e); }
                catch (InvalidOperationException error) when (error.Message == "interrupted callback") {}
                bool skipped = i % 7 == 0 || updates % 13 == 0;
                Check((before == calls) == skipped, "unexpected event dispatch after OnUpdate");
                SimContext.Observe();
                Draw(DXRandom.Global);
            }
        }
        Draw(DXRandom.Global);
        Check(updates == 3000 && calls > 6000, "lost update or event list");
        return Trace.Values;
    }
    static List<ulong>[] Round(int threads, bool fast) {
        SimContext.SessionSeed = 19027777;
        SimContext.Tick = long.MaxValue / 3;
        SimContext.FastReseed = true;
        ReplayClock.Optimize = fast;
        ReplayClock.SmoothSeat = !fast;
        Engine.FastTick(0, 0);
        var traces = new List<ulong>[threads];
        var jobs = new Thread[threads];
        for (int i=0; i<threads; i++) {
            int slot=i;
            jobs[i]=new Thread(()=>traces[slot]=Exercise(3411 + slot, threads==1));
            jobs[i].Start();
        }
        foreach (var job in jobs) job.Join();
        return traces;
    }
    static void Main() {
        SimContext.SetShared(new[] { Patches.BehaviourRandom });
        ReplayClock.Optimize = true;
        foreach (string setting in new string[] {null, "0", "2", "true", " 1"}) {
            Engine.ResetOption();
            Environment.SetEnvironmentVariable("TABMP_PROBE_RESEED", setting);
            Engine.FastTick(0, 0);
            Check(!Engine.Configured, "implicit reseed opt-in");
        }
        Engine.ResetOption();
        Environment.SetEnvironmentVariable("TABMP_PROBE_RESEED","1");
        foreach (bool tracing in new[] {false, true}) {
            Trace.Enabled = tracing;
            foreach (int threads in new[] {1,4}) {
                var original=Round(threads, false);
                if (!tracing && threads==1) Check(!Engine.Configured, "unexpected desktop opt-in");
                var fused=Round(threads, true);
                Check(Engine.Configured,"missing optimized branch");
                for(int i=0; i<threads; i++)
                    Check(System.Linq.Enumerable.SequenceEqual(original[i], fused[i]), "stream or trace changed");
            }
        }
        Console.WriteLine("Reseed matched all draws and TLS snapshots in nested and parallel traces");
    }
}
'''
