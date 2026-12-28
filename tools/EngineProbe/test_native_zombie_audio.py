"""Check zombie cues in a disposable desktop scene without advancing any game logic."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class NativeZombieAudioTests(TestCase):
    def test_bindings(self):
        mod = Path(__file__).resolve().parents[2] / "mod" / "TABMP.LS2"
        for suffix in ("", ".steam"):
            with self.subTest(suffix=suffix):
                rows = (mod / f"TABMP.namemap{suffix}.tsv").read_text(encoding="utf-8-sig").splitlines()
                entries = {(kind, name): value for kind, name, value in
                           (row.split("\t", 2) for row in rows if row.count("\t") >= 2)}
                for name in ("ZX.Entities.Zombie", "ZX.ZXSoundCategory"):
                    self.assertIn(("T", name), entries)
                for name in ("Class51::class51_0", "Class52::class52_0"):
                    self.assertIn(("F", name), entries)
                for name in ("ZX.Entities.ZXEntity::get_Enabled", "ZX.Entities.ZXEntity::method_4",
                             "ZX.Entities.ZXEntity::method_22", "ZX.Components.CSprite::get_CurrentAnimationType",
                             "ZX.ZXEntityDefaultParams::get_SoundsOnSelected"):
                    self.assertEqual(entries["S", name], "")
                # The two entity sound overloads share a runtime name. Only
                # this one delegates to the weighted, rate-limited list player.
                self.assertEqual(entries["S", "Class51::method_16"], "ZX.ZXSoundCategory|DXVision.DXEntity|"
                                 "System.Collections.Generic.List`1<System.String>|System.Boolean")
                self.assertEqual(entries["S", "Class52::method_16"], "System.Drawing.Point")

    @skipUnless(shutil.which("dotnet"), "Requires a .NET SDK")
    def test_local_zombie_audio(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            source = Path(__file__).with_name("NativeZombieAudio.cs")
            shutil.copyfile(source, root / source.name)
            (root / "Program.cs").write_text(HARNESS, encoding="utf-8")
            (root / "Tests.csproj").write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (root / "NuGet.Config").write_text(
                '<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(["dotnet", "run", "--configuration", "Release"], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using DXVision;
using TABMP.MP;
using TABMP.Sim;
using ZX;
using ZX.Entities;

namespace DXVision
{
    static class DXWorldGrid
    {
        public static bool[,] VisibleCells;
        public static bool ExistCell(Point p) => (uint)p.X < 4 && (uint)p.Y < 4;
    }
    class DXEntity
    {
        public ulong ID;
        public int HashCode;
        public bool Disposed, InScene = true;
        public Point Cell = new(1, 3);
        public PointF Position = new(1.2f, 3.5f);
    }
}
namespace ZX
{
    enum ZXSoundCategory { Effects = 3 }
    enum ZXAnimationType { Normal = 1, Special = 2, Run = 16 }
    class ZXEntityDefaultParams
    {
        public List<string> SoundsOnSelected { get; set; } = new() { "one", "two", "two" };
    }
}
namespace ZX.Components
{
    class CSprite { public ZXAnimationType CurrentAnimationType { get; set; } = ZXAnimationType.Special; }
}
namespace ZX.Entities
{
    class ZXEntity : DXEntity
    {
        public bool Enabled { get; set; } = true;
        public Components.CSprite Sprite = new();
        public ZXEntityDefaultParams Params = new();
        public Components.CSprite method_4() => Sprite;
        public ZXEntityDefaultParams method_22() => Params;
    }
    class Zombie : ZXEntity {}
    class Runner : Zombie {}
}
class Class52
{
    public static Class52 class52_0 = new();
    public bool Watched = true;
    public bool method_16(Point cell) => Watched;
}
class Class51
{
    public static Class51 class51_0 = new();
    public static List<DXEntity> Calls = new();
    public static List<string> LastGroup;
    public static bool Invalid, Fail, Accept;
    public int method_16(ZXSoundCategory category, DXEntity entity, List<string> sounds, bool limited)
    {
        Calls.Add(entity);
        Invalid |= category != ZXSoundCategory.Effects || !limited || SimContext.Depth <= 0 ||
            SimContext.InSim || Driver.InTick || sounds == null ||
            !sounds.OrderBy(s => s).SequenceEqual(new[] { "one", "two", "two" });
        // The original mixer can shuffle its input even if playback is declined.
        sounds.Reverse();
        LastGroup = sounds;
        if (Fail) throw new InvalidOperationException("unavailable device");
        return Accept ? 17 : 0;
    }
}
namespace TABMP.Game
{
    static class Log
    {
        public static List<string> Reports = new();
        public static void Info(string text)
        {
            if (text.StartsWith("NATIVE AUDIO zombies=")) Reports.Add(text);
        }
        public static void Warn(string text) {}
    }
    static class G
    {
        public const BindingFlags All = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        public static Type T(string name) => typeof(G).Assembly.GetType(name, true);
        public static MethodInfo M(string spec) => T(spec.Split("::")[0]).GetMethod(spec.Split("::")[1], All);
        public static FieldInfo F(string spec) => T(spec.Split("::")[0]).GetField(spec.Split("::")[1], All);
    }
}
namespace TABMP.Sim
{
    static class SimContext
    {
        public static bool InSim;
        public static int Depth;
        public static void EnterVisual() => Depth++;
        public static void ExitVisual() => Depth--;
    }
    static class Driver { public static bool InTick; }
}
namespace TABMP.MP
{
    static class ReplayClock { public static bool NativeSeat = true, TestSeat; }
    static class EntityChecks
    {
        internal static Func<T, bool> TypeTest<T>(Type type) where T : class => value => type.IsInstanceOfType(value);
    }
    internal sealed partial class NativeWorld
    {
        partial void TrackZombie(DXEntity entity, bool retired);
        partial void PlayZombies(int iteration, int time, bool returning);
        internal void Track(DXEntity entity, bool retire = false) => TrackZombie(entity, retire);
        internal void Frame(int iteration, int time, bool returning = false) => PlayZombies(iteration, time, returning);
    }
}

static class Program
{
    static void Expect(string stage, params DXEntity[] actors)
    {
        if (Class51.Invalid || SimContext.Depth != 0 || !Class51.Calls.SequenceEqual(actors))
            throw new Exception(stage + " observed " + string.Join(",", Class51.Calls.Select(e => e.ID)));
        Class51.Calls.Clear();
    }

    static void Cadence()
    {
        var world = new NativeWorld();
        var z = new Zombie { ID = 100, HashCode = 7 };
        world.Track(z);
        world.Track(new ZXEntity { ID = 101, HashCode = 7 });
        // The scene receives the iteration after the engine increments it.
        // IsIAFrameModule(60) tests (previous iteration + hash) modulo 30.
        world.Frame(24, 2999);
        world.Frame(53, 3966);
        Expect("initial cooldown and preceding frame");
        world.Frame(54, 3999);
        Expect("first eligible frame", z);
        if (!z.Params.SoundsOnSelected.SequenceEqual(new[] { "one", "two", "two" }))
            throw new Exception("the mixer shuffled the template's shared list");
        world.Frame(84, 4999);
        world.Frame(114, 5999);
        Expect("declined request still starts the native cooldown");
        world.Frame(144, 6999);
        Expect("cooldown includes exactly 3000 ms", z);
        z.Sprite.CurrentAnimationType = ZXAnimationType.Normal;
        world.Frame(234, 9999);
        Expect("normal animation");
        z.Sprite.CurrentAnimationType = ZXAnimationType.Run;
        world.Frame(264, 10999);
        world.Frame(293, 11966);
        Expect("run only at the longer period");
        world.Frame(294, 11999);
        Expect("IsIAFrameModule(300)", z);
    }

    static void Visibility()
    {
        var world = new NativeWorld();
        var z = new Zombie { ID = 7, HashCode = 0 };
        world.Track(z);
        var cells = DXWorldGrid.VisibleCells;
        DXWorldGrid.VisibleCells = null;
        world.Frame(1, 3000);
        DXWorldGrid.VisibleCells = new bool[1, 3];
        world.Frame(31, 4000);
        DXWorldGrid.VisibleCells = cells;
        cells[1,3] = false;
        world.Frame(61, 5000);
        cells[1,3] = true;
        Class52.class52_0.Watched = false;
        world.Frame(91, 6000);
        Class52.class52_0.Watched = true;
        z.Enabled = false;
        world.Frame(121, 7000);
        z.Enabled = true;
        world.Frame(151, 8000, returning: true);
        Expect("no camera, off-screen, fog, disabled or checkpoint");
        world.Frame(181, 9000);
        Expect("ordinary frame after rejoin", z);
    }

    static void Lifetime()
    {
        var world = new NativeWorld();
        var old = new Zombie { ID = 5, HashCode = 9 };
        world.Track(old);
        world.Frame(22, 5000);
        Expect("original occupant", old);
        world.Track(old, retire: true);
        var next = new Runner { ID = old.ID, HashCode = 9 };
        world.Track(next);
        world.Frame(52, 6000);
        Expect("reused ID gets its own cooldown", next);
        world.Track(next, retire: true);
        world.Frame(142, 9000);
        Expect("no retired actor");
        next.HashCode = 4;
        world.Track(next);
        world.Frame(172, 10000);
        Expect("old bucket after object reuse");
        world.Frame(177, 10166);
        Expect("new bucket after object reuse", next);
    }

    static void InvalidSources()
    {
        var world = new NativeWorld();
        world.Track(new Zombie { ID = 10, Disposed = true });
        world.Track(new Zombie { ID = 11, InScene = false });
        world.Track(new Zombie { ID = 12, Cell = new Point(-1, 3) });
        DXWorldGrid.VisibleCells[1,4] = true;
        world.Track(new Zombie { ID = 13, Cell = new Point(1, 4) });
        world.Track(new Zombie { ID = 14, Params = new() { SoundsOnSelected = null } });
        var late = new Zombie { ID = 15, Params = new() { SoundsOnSelected = new() } };
        world.Track(late);
        world.Track(new Zombie { ID = 17, Sprite = null });
        world.Track(new Zombie { ID = 18, Params = null });
        var reused = new Zombie { ID = 19 };
        world.Track(reused);
        reused.ID = 20;
        var good = new Zombie { ID = 16 };
        world.Track(good);
        world.Frame(1, 3000);
        Expect("skip invalid entries without losing other cues", good);
        world.Track(good, retire: true);
        late.Params.SoundsOnSelected.AddRange(new[] { "one", "two", "two" });
        world.Frame(31, 4000);
        Expect("an empty group consumed the native cooldown");
        world.Frame(91, 6000);
        Expect("late group available", late);
    }

    static void Mixer()
    {
        var world = new NativeWorld();
        var a = new Zombie { ID = 21, HashCode = -1 };
        var b = new Zombie { ID = 22, HashCode = -2, Params = a.Params };
        world.Track(a);
        world.Track(b);
        SimContext.InSim = true;
        world.Frame(2, 5000);
        SimContext.InSim = false;
        Driver.InTick = true;
        world.Frame(3, 5033);
        Driver.InTick = false;
        Class51.class51_0 = null;
        world.Frame(32, 6000);
        Class51.class51_0 = new();
        Expect("no simulation playback or mixer");
        Class51.Fail = true;
        world.Frame(33, 6033);
        Class51.Fail = false;
        Expect("mixer exception cannot leak into simulation", b);
        var group = Class51.LastGroup;
        world.Frame(62, 7000);
        Expect("playback resumes on the next eligible actor", a);
        if (group != Class51.LastGroup || group == a.Params.SoundsOnSelected)
            throw new Exception("preserve mixer cooldown by reusing one private list per template group");
        world.Frame(63, 7033);
        Expect("a thrown call did not consume the actor cooldown", b);
    }

    static void Reports()
    {
        var world = new NativeWorld();
        var actor = new Zombie { ID = 23 };
        var reports = TABMP.Game.Log.Reports;
        Class51.Accept = true;
        world.Track(actor);
        world.Frame(1, 3000);
        world.Frame(300, 12966);
        Expect("empty report bucket", actor);
        world.Track(new Zombie { ID = 24, HashCode = 1 });
        Class51.class51_0 = null;
        world.Frame(600, 22966);
        Class51.class51_0 = new();
        if (reports.Count != 2 || reports.Any(r => !r.Contains("zombies=1 accepted=1 errors=0")))
            throw new Exception("empty or muted bucket suppressed earlier playback statistics");
    }

    static void Main()
    {
        DXWorldGrid.VisibleCells = new bool[2,5];
        DXWorldGrid.VisibleCells[1,3] = true;
        Cadence();
        Visibility();
        Lifetime();
        InvalidSources();
        Mixer();
        Reports();
        ReplayClock.TestSeat = true;
        var headless = new NativeWorld();
        headless.Track(new Zombie { ID = 30 });
        headless.Frame(1, 3000);
        ReplayClock.TestSeat = false;
        ReplayClock.NativeSeat = false;
        var server = new NativeWorld();
        server.Track(new Zombie { ID = 31 });
        server.Frame(1, 3000);
        Expect("no playback in the simulation or headless fixtures");
    }
}
'''
