"""Compare original and staged building coverage prefixes without the game."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_enhancers


class EnhancerTests(TestCase):
    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_coverage_in_both_cloud_roles_and_fallback(self):
        original = Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2/TABMP.Sim/Enhancers.cs'
        with TemporaryDirectory() as directory:
            root = Path(directory)
            text = original.read_text(encoding='utf-8')
            reference = text.replace('class Enhancers', 'class Original').replace('typeof(Enhancers)', 'typeof(Original)')
            (root / 'Original.cs').write_text(reference, encoding='utf-8')
            staged = root / original.name
            shutil.copyfile(original, staged)
            prepare_enhancers.apply(staged)
            (root / 'Program.cs').write_text(HARNESS, encoding='utf-8')
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using TABMP;
using TABMP.Game;
using TABMP.MP;
using TABMP.Sim;

namespace DXVision
{
    public class DXEntity
    {
        public Rectangle CellArea { get; set; }
        public PointF Position;
        public SizeF Size;
    }
}
class Settings
{
    public bool CanEnhanceNearBuildings { get; set; }
    public int SameBuildingMargin { get; set; }
    public int ResourceCollectionRadius { get; set; }
}
class ModInfo
{
    public const string ExpectedExeMd5 = "verified";
    public static ModInfo Build = new ModInfo();
    public string Id = "gog", Md5 = ExpectedExeMd5;
}
class Building : DXVision.DXEntity
{
    public Settings Params;
    public Settings method_22() => Params;
    public static int Reads;
    Rectangle manual;
    public Rectangle EnhancerCellArea
    {
        get
        {
            Reads++;
            if (Params == null) return manual;
            var r = Rectangle.Round(new RectangleF(Position, Size));
            int d = Params.CanEnhanceNearBuildings ? Params.SameBuildingMargin :
                Math.Max(Params.ResourceCollectionRadius, 0);
            r.Inflate(d, d);
            return r;
        }
        set => manual = value;
    }
    public readonly List<Building> Cache = new();
    public IEnumerable<Building> UnderEnhancerBuilding => Cache;
}
class Market : Building { }
class Bank : Building { }
class UpgradedMarket : Market { }
class Level
{
    public List<Building> Items;
    private List<Building> method_51() => Items;
    private IList Alternate() => Items;
}
namespace TABMP.Game
{
    static class Hud
    {
        public static Level Current;
        public static int Calls, Reflections;
        public static readonly MethodInfo Accessor = typeof(Hud).GetMethod(nameof(GetLevel));
        public static MethodInfo LevelStateCurrent = Accessor;
        public static Level GetLevel() { Calls++; return Current; }
        public static object LevelState() { Reflections++; return Accessor.Invoke(null, null); }
    }
    static class G
    {
        public static int Lookups;
        public static bool Alternate;
        public static Type T(string name) { Lookups++; return typeof(Building); }
        public static MethodInfo M(string name) => name == "ZX.Entities.ZXEntity::method_22" ?
            typeof(Building).GetMethod("method_22") : typeof(Level).GetMethod(
            Alternate ? "Alternate" : "method_51", BindingFlags.NonPublic | BindingFlags.Instance);
    }
}
namespace TABMP { static class ReplayClock { public static bool Optimize, NativeSeat; } }
static class Log { public static void Info(string line) { } }
namespace TABMP.MP { static class Session { public static bool LockstepRunning; } }
namespace TABMP.Sim { static class SimContext { public static bool InSim, Active; } }

delegate bool Prefix(object target, ref object result);
namespace HarmonyLib
{
    static class AccessTools
    {
        public static MethodInfo PropertyGetter(Type type, string name) => type.GetProperty(name).GetMethod;
    }
    class HarmonyMethod
    {
        public readonly Prefix Call;
        public HarmonyMethod(Type type, string name) => Call = type.GetMethod(
            name, BindingFlags.Static | BindingFlags.NonPublic).CreateDelegate<Prefix>();
    }
    public class Harmony
    {
        internal Prefix Call;
        internal void Patch(MethodInfo getter, HarmonyMethod prefix)
        {
            if (getter.Name != "get_UnderEnhancerBuilding") throw new Exception("wrong getter");
            Call = prefix.Call;
        }
    }
}

static class Test
{
    static readonly Harmony before = new(), after = new();
    static readonly Building target = new();
    static readonly Building sentinel = new();
    static readonly object untouched = new();
    static bool fast, typed;

    static List<Building> Check(params Building[] expected)
    {
        var source = Hud.Current?.Items;
        var snapshot = source?.ToArray();
        int calls = Hud.Calls, reflections = Hud.Reflections;
        long count = Original.FreshLists;
        object a = untouched, b = untouched;
        bool original = before.Call(target, ref a);
        int lookups = G.Lookups;
        bool staged = after.Call(target, ref b);
        bool bypass = !Session.LockstepRunning || (SimContext.InSim && SimContext.Active);
        if (staged != original || staged != bypass || Original.FreshLists != Enhancers.FreshLists ||
            Original.FreshLists != count + (bypass ? 0 : 1) || Hud.Calls != calls + (bypass ? 0 : 2))
            throw new Exception("simulation guard or list counter changed");
        if (Hud.Reflections != reflections + (bypass ? 0 : typed ? 1 : 2))
            throw new Exception("typed coverage selected unexpectedly");
        if (bypass)
        {
            if (a != untouched || b != untouched) throw new Exception("overwrote simulation result");
            return null;
        }
        // The reflection fallback looks up the building type for each list.
        if ((G.Lookups == lookups) != fast) throw new Exception("unexpected dispatch path");
        if (b?.GetType() != typeof(List<Building>) || !((List<Building>)a).SequenceEqual(expected) ||
            !((List<Building>)b).SequenceEqual(expected)) throw new Exception("wrong coverage or order");
        if (source != Hud.Current?.Items || (source != null && !source.SequenceEqual(snapshot)) ||
            !target.Cache.SequenceEqual(new[] { sentinel }) || b == target.Cache || b == source)
            throw new Exception("modified scene or exposed a live list");
        return (List<Building>)b;
    }

    static void Exercise(bool authority, bool seat, bool alternate = false, bool enable = false, bool missing = false)
    {
        Environment.SetEnvironmentVariable("TABMP_PROBE_COVERAGE", enable ? "1" : null);
        Hud.LevelStateCurrent = missing ? null : Hud.Accessor;
        ReplayClock.Optimize = authority;
        ReplayClock.NativeSeat = seat;
        G.Alternate = alternate;
        fast = (authority || seat) && !alternate;
        typed = authority && fast && enable && !missing;
        Original.Patch(before);
        Enhancers.Patch(after);
        Hud.Current = null;
        Session.LockstepRunning = false;
        Check();
        Session.LockstepRunning = true;
        Check();
        Hud.Current = new Level();
        Check();
        Hud.Current.Items = new();
        var empty = Check();
        if (empty == Check()) throw new Exception("shared empty result");

        var exact = target.CellArea = new Rectangle(10, 15, 4, 3);
        var partial = new Market { EnhancerCellArea = new Rectangle(9, 14, 4, 4) };
        var first = new Market { EnhancerCellArea = exact };
        var second = new Market { EnhancerCellArea = exact };
        var upgraded = new UpgradedMarket { EnhancerCellArea = exact };
        var bank = new Bank { EnhancerCellArea = new Rectangle(0, 0, 14, 18) };
        Hud.Current.Items.AddRange(new Building[] { null, partial, first, upgraded, bank, second, first });
        var result = Check(first, upgraded, bank);
        result.Clear();
        if (result == Check(first, upgraded, bank)) throw new Exception("reused nonempty result");
        first.EnhancerCellArea = Rectangle.Empty;
        Check(upgraded, bank, second);
        target.CellArea = new Rectangle(10, 15, 4, 4);
        Check();
        target.CellArea = exact;
        Hud.Current.Items.Reverse();
        Check(second, bank, upgraded);
        Hud.Current = new Level { Items = new() { bank } };
        SimContext.Active = true;
        Check(bank);
        SimContext.InSim = true;
        Check();
        SimContext.Active = false;
        Check(bank);
        SimContext.InSim = false;
    }

    static void Geometry()
    {
        Environment.SetEnvironmentVariable("TABMP_PROBE_COVERAGE", "1");
        Environment.SetEnvironmentVariable("TABMP_PROBE_GEOMETRY", "1");
        ReplayClock.Optimize = Session.LockstepRunning = typed = fast = true;
        ReplayClock.NativeSeat = SimContext.InSim = SimContext.Active = G.Alternate = false;
        Hud.LevelStateCurrent = Hud.Accessor;
        Original.Patch(before);
        Enhancers.Patch(after);
        target.CellArea = new Rectangle(10, 10, 2, 2);
        var first = new Bank { Params = new Settings(), Position = new PointF(10, 10), Size = new SizeF(2, 2) };
        Hud.Current = new Level { Items = new() { first } };
        Check(first);
        int prior = Building.Reads;
        Check(first);
        if (Building.Reads != prior + 1) throw new Exception("identical geometry was recomputed");
        first.Position = new PointF(11, 10);
        Check();
        first.Params.ResourceCollectionRadius = 1;
        Check(first);
        first.Params.CanEnhanceNearBuildings = true;
        Check();
        first.Params.SameBuildingMargin = 1;
        Check(first);
        first.Position = new PointF(10, 10);
        first.Params.SameBuildingMargin = 0;
        first.Size = new SizeF(1, 2);
        Check();
        first.Size = new SizeF(2, 2);
        Check(first);
        var second = new Market { Params = new Settings(), Position = first.Position, Size = first.Size };
        Hud.Current.Items[0] = second;
        Check(second);
        Hud.Current.Items.Insert(0, null);
        for (int i = 0; i < 130; ++i) Hud.Current.Items.Add(second);
        Hud.Current.Items.Add(first);
        Check(second, first);
        Hud.Current.Items.Reverse();
        Check(first, second);
        first.Params = new Settings { ResourceCollectionRadius = -1 };
        target.CellArea = new Rectangle(9, 9, 4, 4);
        Check();
        first.Params.ResourceCollectionRadius = 1;
        Check(first);
        Hud.Current.Items = new() { first };
        ModInfo.Build.Md5 = "unknown";
        Enhancers.Patch(after);
        prior = Building.Reads;
        Check(first);
        Check(first);
        if (Building.Reads != prior + 4) throw new Exception("unexpected cache on unknown build");
        Environment.SetEnvironmentVariable("TABMP_PROBE_GEOMETRY", null);
    }

    static void Main()
    {
        Environment.SetEnvironmentVariable("TABMP_PROBE_GEOMETRY", null);
        target.Cache.Add(sentinel);
        Exercise(false, false);
        Exercise(true, false);
        Exercise(false, true);
        Exercise(true, false, alternate: true);
        Exercise(true, false, enable: true);
        Exercise(false, true, enable: true);
        Exercise(false, false, enable: true);
        Exercise(true, false, alternate: true, enable: true);
        Exercise(true, false, enable: true, missing: true);
        if (Environment.GetEnvironmentVariable("TABMP_COVERAGE_BENCH") == "1")
            foreach (int n in new[] { 0, 8, 32 }) Measure(n);
        Geometry();
    }

    // Optional isolated measurement. No wall-time threshold in correctness tests.
    static void Measure(int count)
    {
        ReplayClock.Optimize = Session.LockstepRunning = true;
        ReplayClock.NativeSeat = SimContext.InSim = SimContext.Active = G.Alternate = false;
        var rect = target.CellArea = new Rectangle(9, 11, 3, 3);
        Hud.Current = new Level { Items = new() };
        for (int i = 0; i < count; ++i)
        {
            Building b = i % 3 == 0 ? new Market() : i % 3 == 1 ? new Bank() : new UpgradedMarket();
            b.EnhancerCellArea = (i & 3) == 0 ? rect : Rectangle.Empty;
            Hud.Current.Items.Add(b);
        }
        Hud.LevelStateCurrent = Hud.Accessor;
        void MeasureBatch(bool enabled, int queries, bool report)
        {
            Environment.SetEnvironmentVariable("TABMP_PROBE_COVERAGE", enabled ? "1" : null);
            Enhancers.Patch(after);
            object result = null;
            int total = 0, calls = Hud.Reflections;
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int i = 0; i < queries; i++)
            {
                if (after.Call(target, ref result)) throw new Exception("unexpected bypass");
                total += ((List<Building>)result).Count;
            }
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
            if (total != queries * Math.Min(3, count / 4) || Hud.Reflections - calls != (enabled ? 0 : queries))
                throw new Exception("coverage measurement used different targets or path");
            if (report) Console.WriteLine($"COVERAGE buildings={count} typed={enabled} queries={queries} " +
                $"ms={elapsed.TotalMilliseconds:F3} bytes={allocated} hits={total}");
        }
        for (int i = -2; i < 6; i++)
        {
            MeasureBatch(i % 2 == 0, 204800, i >= 0);
            MeasureBatch(i % 2 != 0, 204800, i >= 0);
        }
    }
}
'''
