"""Differential tests against the existing prepared coverage getter."""

import os
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_coverage_scan
import prepare_enhancers
from test_probe_enhancers import HARNESS


class ScanTests(TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.lab = Path(temp.name)
        self.path = self.lab / 'TABMP.Sim/Enhancers.cs'
        self.path.parent.mkdir()
        mod = Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2'
        shutil.copyfile(mod / 'TABMP.Sim/Enhancers.cs', self.path)

    def test_requires_prepared_getter(self):
        original = self.path.read_text()
        with self.assertRaises(ValueError):
            prepare_coverage_scan.apply(self.lab)
        self.assertEqual(self.path.read_text(), original)
        prepare_enhancers.apply(self.path)
        prepare_coverage_scan.apply(self.lab)
        generated = self.path.read_text()
        # .NET Framework's reflection-only loader walks generic constraints
        # of the declaring class while inspecting Enhancers+Geometry.
        self.assertIn('typeof(DXEntity).IsAssignableFrom(building)', generated)
        self.assertIn('ScanCoverage<TState, T>() where TState : class where T : class', generated)
        self.assertNotIn('where T : DXEntity', generated)
        with self.assertRaises(ValueError):
            prepare_coverage_scan.apply(self.lab)
        self.assertEqual(self.path.read_text(), generated)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_gog_authority_scan(self):
        prepare_enhancers.apply(self.path)
        reference = self.path.read_text().replace('class Enhancers', 'class Original').replace(
            'typeof(Enhancers)', 'typeof(Original)')
        (self.lab / 'Original.cs').write_text(reference)
        prepare_coverage_scan.apply(self.lab)
        # Same independent building and Harmony fixtures as test_probe_enhancers.
        prefix, sep, _ = HARNESS.partition('    static void Main()')
        self.assertTrue(sep)
        (self.lab / 'Program.cs').write_text(prefix + CHECK)
        (self.lab / 'Tests.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><AllowUnsafeBlocks>true</AllowUnsafeBlocks><NuGetAudit>false</NuGetAudit>'
            '</PropertyGroup></Project>')
        for flag in ('1', '0'):
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=self.lab,
                           env=dict(os.environ, TABMP_PROBE_STATS_LISTS=flag), check=True, timeout=90)


CHECK = r'''
    static readonly FieldInfo cache = typeof(Enhancers).GetField("_bounds", BindingFlags.NonPublic | BindingFlags.Static);
    static void Bind(string option, string id, string hash, string geometry = "1")
    {
        Environment.SetEnvironmentVariable("TABMP_PROBE_COVERAGE", "1");
        Environment.SetEnvironmentVariable("TABMP_PROBE_GEOMETRY", geometry);
        Environment.SetEnvironmentVariable("TABMP_PROBE_COVERAGE_SCAN", option);
        ModInfo.Build.Id = id;
        ModInfo.Build.Md5 = hash;
        Original.Patch(before);
        Enhancers.Patch(after);
    }

    static List<Building> Query(Prefix method)
    {
        object result = null;
        if (method(target, ref result)) throw new Exception("unexpected simulation fallback");
        return (List<Building>)result;
    }

    static void Verify()
    {
        var a = Query(before.Call);
        var b = Query(after.Call);
        if (!a.SequenceEqual(b) || b == a || b == Hud.Current.Items || b == target.Cache)
            throw new Exception("changed coverage order, lifetime or list ownership");
        b.Clear();
        var second = Query(after.Call);
        if (b == second || !second.SequenceEqual(a)) throw new Exception("reused a result");
    }

    static List<Building> first, nested;
    static readonly MethodInfo run = typeof(Action).GetMethod("Invoke");
    static void Recompute(Action a) => Enhancers.RecomputeStats(run, a);

    static void CheckStatsPool()
    {
        bool pool = Environment.GetEnvironmentVariable("TABMP_PROBE_STATS_LISTS") == "1";
        var owned = Query(after.Call);
        if (owned.Count != 1) throw new Exception("test should have one building");
        Recompute(() => {
            first = Query(after.Call);
            var saved = Hud.Current.Items[0];
            Hud.Current.Items.Clear();
            Recompute(() => nested = Query(after.Call));
            if (first == nested || nested.Count != 0 || !first.SequenceEqual(owned))
                throw new Exception("stale or aliased resource query");
            Hud.Current.Items.Add(saved);
            if (!Query(after.Call).SequenceEqual(owned)) throw new Exception("lost building");
        });
        if (first.Count != (pool ? 0 : 1) || owned.Count != 1)
            throw new Exception("crossed the stats lifetime");
        try {
            Recompute(() => {
                var again = Query(after.Call);
                if ((again == first) != pool || !again.SequenceEqual(owned))
                    throw new Exception("wrong reuse policy");
                throw new FormatException();
            });
            throw new Exception("stats error swallowed");
        }
        catch (TargetInvocationException e) when (e.InnerException is FormatException) { }
        if (first.Count != (pool ? 0 : 1) || Query(after.Call) == first)
            throw new Exception("failed recompute left an active scope");
        ReplayClock.Optimize = false;
        Recompute(() => nested = Query(after.Call));
        if (nested.Count != 1 || first == nested) throw new Exception("pool active on a seat");
        ReplayClock.Optimize = true;
        Recompute(() => {
            for (int j = 0; j < 4097; ++j) nested = Query(after.Call);
            if (nested == first || !nested.SequenceEqual(owned)) throw new Exception("pool wrap");
        });
        if (nested.Count != 1) throw new Exception("overflow result retained");
    }

    static void Main()
    {
        Session.LockstepRunning = ReplayClock.Optimize = true;
        Hud.Current = new Level { Items = new() };
        var one = new Market { Params = new Settings(), Position = new PointF(1, 2), Size = new SizeF(3, 4) };
        Hud.Current.Items.Add(one);
        target.CellArea = new Rectangle(1, 2, 3, 4);
        foreach (var flag in new[] { null, "0", "yes" }) {
            Bind(flag, "gog", "verified");
            Verify();
        }
        Bind("1", "steam", "verified"); Verify();
        Bind("1", "gog", "other"); Verify();
        Bind("1", "gog", "verified", "0"); Verify();
        // During patch installation the replay role has not been set yet.
        ReplayClock.Optimize = false;
        Bind("1", "gog", "verified");
        Verify();
        ReplayClock.NativeSeat = true;
        Verify();
        ReplayClock.NativeSeat = false;
        ReplayClock.Optimize = SimContext.InSim = SimContext.Active = true;
        object result = untouched;
        if (!after.Call(target, ref result) || result != untouched || cache.GetValue(null) != null)
            throw new Exception("scan leaked outside authority getter");
        SimContext.InSim = SimContext.Active = false;
        Verify();
        if (!(cache.GetValue(null) is Array slots) || slots.Length != 128)
            throw new Exception("server scan not selected");
        CheckStatsPool();
        one.Position = new PointF(float.NaN, 0);
        int reads = Building.Reads;
        Query(after.Call); Query(after.Call);
        if (Building.Reads != reads + 2) throw new Exception("invalid position cached");

        var random = new Random(3007);
        var pool = new Building[177];
        for (int i = 0; i < pool.Length; ++i) {
            var b = pool[i] = i % 3 == 0 ? new Market() : i % 3 == 1 ? new Bank() : new UpgradedMarket();
            b.Params = new Settings();
            b.Position = new PointF(random.Next(-16, 17), random.Next(-16, 17));
            b.Size = new SizeF(random.Next(7), random.Next(7));
        }
        var items = Hud.Current.Items;
        items.Clear();
        items.AddRange(pool);
        for (int step = 0; step < 4000; ++step) {
            var b = pool[random.Next(pool.Length)];
            b.Params.CanEnhanceNearBuildings = (step & 1) == 0;
            b.Params.ResourceCollectionRadius = random.Next(-10, 20);
            b.Params.SameBuildingMargin = step % 32 == 0 ? int.MaxValue : random.Next(-5, 10);
            if (step % 3 == 0) b.Size = new SizeF(random.Next(7), random.Next(7));
            if (step % 5 == 0) b.Position = new PointF(random.Next(-16, 17) + .5f, random.Next(-16, 17));
            if (step % 7 == 0) items.Reverse();
            if (step % 11 == 0) items[random.Next(items.Count)] = step % 22 == 0 ? null : b;
            if (step % 23 == 0) items.RemoveAt(random.Next(items.Count));
            if (step % 29 == 0) items.Insert(0, b);
            target.CellArea = new Rectangle(step % 37 == 0 ? int.MaxValue : random.Next(-16, 17),
                random.Next(-16, 17), random.Next(-1, 8), random.Next(-1, 8));
            Verify();
        }
        Console.WriteLine("Coverage scan matches the prepared getter.");
    }
}
'''
