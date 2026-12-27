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

namespace DXVision { public class DXEntity { public Rectangle CellArea { get; set; } } }
class Building : DXVision.DXEntity
{
    public Rectangle EnhancerCellArea { get; set; }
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
        public static int Calls;
        public static object LevelState() { Calls++; return Current; }
    }
    static class G
    {
        public static int Lookups;
        public static bool Alternate;
        public static Type T(string name) { Lookups++; return typeof(Building); }
        public static MethodInfo M(string name) => typeof(Level).GetMethod(
            Alternate ? "Alternate" : "method_51", BindingFlags.NonPublic | BindingFlags.Instance);
    }
}
namespace TABMP { static class ReplayClock { public static bool Optimize, NativeSeat; } }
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
    static bool fast;

    static List<Building> Check(params Building[] expected)
    {
        var source = Hud.Current?.Items;
        var snapshot = source?.ToArray();
        int calls = Hud.Calls;
        long count = Original.FreshLists;
        object a = untouched, b = untouched;
        bool original = before.Call(target, ref a);
        int lookups = G.Lookups;
        bool staged = after.Call(target, ref b);
        bool bypass = !Session.LockstepRunning || (SimContext.InSim && SimContext.Active);
        if (staged != original || staged != bypass || Original.FreshLists != Enhancers.FreshLists ||
            Original.FreshLists != count + (bypass ? 0 : 1) || Hud.Calls != calls + (bypass ? 0 : 2))
            throw new Exception("simulation guard or list counter changed");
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

    static void Exercise(bool authority, bool seat, bool alternate = false)
    {
        ReplayClock.Optimize = authority;
        ReplayClock.NativeSeat = seat;
        G.Alternate = alternate;
        fast = (authority || seat) && !alternate;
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

    static void Main()
    {
        target.Cache.Add(sentinel);
        Exercise(false, false);
        Exercise(true, false);
        Exercise(false, true);
        Exercise(true, false, alternate: true);
    }
}
'''
