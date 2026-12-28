"""Compile the event codec with isolated HUD, game and patch targets."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class NativeEventTests(TestCase):
    def test_original_subject_and_sound_overloads(self):
        mod = Path(__file__).resolve().parents[2] / "mod" / "TABMP.LS2"
        for suffix in ('', '.steam'):
            rows = (mod / f'TABMP.namemap{suffix}.tsv').read_text().splitlines()
            self.assertTrue(any(row.startswith('F\tClass51::dictionary_2\t') for row in rows))
            for field in ('dxtable_0', 'dxlanguageType_0'):
                self.assertTrue(any(row.startswith('F\tClass39::' + field + '\t') for row in rows))
            for name, signature in {
                "Class54::method_69": "DXVision.DXEntity|System.String|System.Drawing.Color|DXVision.DXProjectImage",
                "Class54::method_71": "ZX.Entities.ZXEntity",
                "Class51::method_24": "ZX.ZXSoundCategory|System.String|System.Boolean",
                "Class51::method_37": "",
                "ZX.Entities.Wonder::get_WonderBonusText": "",
                "ZX.Entities.ZXEntity::method_22": "",
                "ZX.ZXEntityDefaultParams::get_Name": "",
                "ZX.ZXEntityDefaultParams::get_Description": "",
                "ZX.Entities.ZXEntity::method_12": "",
                "ZX.Components.CSelectable::get_Enabled": "",
                "ZX.Entities.ZXEntity::get_Team": "",
                "ZX.Commands.Build::smethod_6": "ZX.Entities.ZXEntity|ZX.Commands.ZXCommandTarget|System.Type|System.Boolean|System.Boolean|DXVision.DXEntityTemplate",
                "ZX.Commands.Destroy::vmethod_13": "ZX.Entities.ZXEntity|ZX.Commands.ZXCommandTarget",
                "ZX.Commands.Train::vmethod_14": "ZX.Entities.ZXEntity",
                "ZX.Components.CLife::method_2": "",
                "ZX.Entities.Zombie::OnUpdate": "",
                "Class51::method_16": "ZX.ZXSoundCategory|DXVision.DXEntity|System.Collections.Generic.List`1<System.String>|System.Boolean",
                "ZX.Entities.Human::method_41": "System.Int32",
                "ZX.ZXLevelState::method_89": "System.Int32",
                "Class51::method_14": "ZX.ZXSoundCategory|ZX.ZXUniqueSoundType|System.Collections.Generic.List`1<System.String>",
                "Class51::method_18": "ZX.ZXSoundCategory|System.Drawing.PointF|System.String",
                "Class51::method_19": "ZX.ZXSoundCategory|System.Drawing.PointF|System.String|System.Int32",
                "Class51::method_20": "ZX.ZXSoundCategory|System.Drawing.PointF|System.Collections.Generic.List`1<System.String>|System.Boolean",
                "Class51::method_21": "ZX.ZXSoundCategory|System.Drawing.PointF|System.Collections.Generic.List`1<System.String>",
                "Class51::method_22": "ZX.ZXSoundCategory|System.Collections.Generic.List`1<System.String>"
            }.items():
                self.assertIn(f"S\t{name}\t{signature}", rows, suffix + " " + name)
            for name in ('Zombie', 'AttackTower', 'ShockingTower', 'Ballista', 'Executor',
                         'MachineGun', 'MachineWeaponPortable', 'TheAcademy', 'TheCrystalPalace', 'TheGreatTelescope',
                         'TheSpire', 'TheTransmutator', 'TheVictorious'):
                self.assertTrue(any(r.startswith(f'T\tZX.Entities.{name}\t') for r in rows))

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_events(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(Path(__file__).with_name('NativeEvents.cs'), root / 'NativeEvents.cs')
            shutil.copyfile(Path(__file__).with_name('NativeNoticeText.cs'), root / 'NativeNoticeText.cs')
            (root / 'Program.cs').write_text(HARNESS)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using DXVision;
using TABMP.Game;
using TABMP.MP;
using TABMP.Sim;

namespace DXVision
{
    class DXEntityTemplate
    {
        public ulong ID;
        public string Name;
        public Type ClassType;
        public DXEntity _Entity;
        public DXEntity Entity => throw new Exception("Created a template entity");
    }
    class DXEntity
    {
        public Point Cell;
        public DXEntityTemplate Template;
        public ulong ID;
        public bool Disposed, InScene;
    }
    class DXGame
    {
        public static DXGame Current = new();
        public DXEntity Member;
        public DXEntity GetEntityByID(ulong id) => Member?.ID == id ? Member : null;
    }
    class DXProjectImage { public ulong ID = 101; }
    class DXProject
    {
        internal static readonly DXProject Current = new();
        public Dictionary<ulong, DXEntityTemplate> EntityTemplates = new();
        public static bool NoSounds;
        public Dictionary<string, List<string>> SoundListPerFolder =>
            NoSounds ? throw new DirectoryNotFoundException() : new() {
            ["Effects"] = new() { "One.ogg", "-123.dxsound" },
            ["Sounds/Effects/"] = new() { "Two.ogg" },
            ["Interface"] = new() { "Level.ogg", "One.ogg", "Finish.ogg", "Ambiguous.ogg", "Ambiguous.wav" },
            ["UnitVoices"] = new() { "Leave.ogg" },
            ["Other"] = new() { "Ignore.ogg" }
        };
        internal DXProjectImage ImageGalleryFromID(ulong id) => id == 101 ? new DXProjectImage() :
            throw new KeyNotFoundException();
    }
    static class DXWorldGrid
    {
        public static bool ExistCell(Point p) => (uint)p.X < 32 && (uint)p.Y < 32;
        public static Point CellFromPoint(PointF p) => Point.Round(p);
    }
}
namespace HarmonyLib
{
    class HarmonyMethod
    {
        public HarmonyMethod(Type owner, string method)
        {
            if (owner.GetMethod(method, G.All) == null) throw new Exception("Missing hook");
        }
    }
    class Harmony
    {
        public static MethodBase GetOriginalMethodFromStackframe(System.Diagnostics.StackFrame f) => f.GetMethod();
        public void Patch(MethodInfo m, HarmonyMethod prefix, HarmonyMethod finalizer)
        {
            if (m == null) throw new Exception("Missing original");
        }
    }
}
namespace TABMP.Sim
{
    class SimContext
    {
        public static bool InSim, Visual;
        public static void EnterVisual() => Visual = true;
        public static void ExitVisual() => Visual = false;
    }
    class Driver { public static bool InTick; }
}
namespace TABMP.MP
{
    static class NativeWonder
    {
        internal static bool Enabled;
        internal static int Attempts;
        internal static bool TryShow(string id, string name, string description, string bonus)
        {
            if (SimContext.InSim || !SimContext.Visual) throw new Exception("Outside display");
            Attempts++;
            if (Enabled) Player.Seen.Add($"card:{id}|{name}|{description}|{bonus}");
            return Enabled;
        }
    }
}
namespace TABMP.Game
{
    class Log
    {
        internal static string Report;
        internal static List<string> Samples = new();
        internal static void Info(string msg)
        {
            if (msg.StartsWith("NATIVE EVENTS tick=")) Report = msg;
            if (msg.StartsWith("NATIVE AUDIO ")) Samples.Add(msg);
        }
        internal static void Warn(string msg) {}
    }
    enum Category { Effects, Other, Interface, UnitVoices, Music }
    enum Unique { Event, EntityVoice }
    enum Team { Player, Enemy }
    class CSelectable { public bool Enabled { get; set; } = true; }
    class Actor : DXEntity
    {
        public Team Team { get; set; }
        public CSelectable Selectable = new();
        public CSelectable method_12() => Selectable;
        public Info Stats;
        public Info method_22() => Stats;
    }
    class AttackTower : Actor { }
    class Ballista : AttackTower { }
    class Executor : Actor { }
    class ShockingTower : Actor { }
    class MachineWeaponPortable : Actor { }
    class MachineGun : MachineWeaponPortable { }
    class Zombie : Actor { }
    class Info
    {
        public string Name { get; init; }
        public string Description { get; init; }
    }
    class Wonder : Actor
    {
        public static int Created;
        public Wonder() => Created++;
        public virtual string WonderBonusText => "Bonus";
    }
    class TheAcademy : Wonder { public override string WonderBonusText => "+100 XP"; }
    class TheCrystalPalace : Wonder { }
    class TheGreatTelescope : Wonder { }
    class TheSpire : Wonder { }
    class TheTransmutator : Wonder { }
    class TheVictorious : Wonder { }
    enum Notice { None, UnitsAttacked, ResearchCompeted, NewUnitsAvailable, NewTechnologiesAvailable,
        NewBuildingsAvailable, InfectedAttackingWalls, InfectedAttackingBuildings, BuildingsInfected,
        BuildingCompeted, TrainArrival }
    static class G
    {
        public const BindingFlags All = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        public static int CatalogLookups;
        public static FieldInfo F(string s)
        {
            if (s == "Class51::dictionary_2") CatalogLookups++;
            return typeof(Player).GetField(s.Split("::")[1], All);
        }
        public static Type T(string s) => s == "ZX.ZXNotificationType" ? typeof(Notice) :
            s.StartsWith("ZX.Entities.") ? typeof(Actor).Assembly.GetType("TABMP.Game." + s.Split('.').Last(), true) :
            s == "ZX.ZXUniqueSoundType" ? typeof(Unique) : typeof(Category);
        public static MethodInfo M(string s) => (s.StartsWith("ZX.Entities.ZXEntity::") ? typeof(Actor) :
            s.StartsWith("ZX.Components.CSelectable::") ? typeof(CSelectable) :
            s.StartsWith("ZX.Entities.Wonder::") ? typeof(Wonder) :
            s.StartsWith("ZX.ZXEntityDefaultParams::") ? typeof(Info) :
            typeof(Player)).GetMethod(s.Split("::")[1], All);
    }
    class Hud
    {
        public static Type ZXEntityType => typeof(Actor);
        public static Player Current() => Player.class51_0;
    }
    class Player
    {
        public static readonly Player class51_0 = new();
        public static string dxlanguageType_0 = "CHS";
        public static TextTable dxtable_0;
        public class TextTable
        {
            // Deliberately use a different order from GOG.
            public Dictionary<string, int> Cols { get; } = new() { ["Text_EN"] = 2, ["Text_CHS"] = 0, ["Text_FR"] = 1 };
            public Dictionary<string, string[]> Rows { get; } = new();
        }
        public static Dictionary<string, List<string>> dictionary_2;
        public static Player smethod_2() => class51_0;
        public Dictionary<string, Info> dictionary_0 = new();
        public void method_71(Actor e) => throw new Exception("Displayed a blocking modal");
        public int method_24(Category c, string s, bool loop)
        {
            if (c != Category.Interface || loop) throw new Exception("Invalid cue");
            Add("cue:" + s);
            return 0;
        }
        public static List<string> Seen = new();
        public static bool Shuffle;
        public static bool MissingFile;
        public static List<List<string>> Mixed = new();
        static void Add(string s)
        {
            if (!SimContext.Visual || SimContext.InSim) throw new Exception("Wrong scope");
            Seen.Add(s);
        }
        public void method_26(Notice n, Point? p) => Add(n.ToString() + p?.X);
        public void method_37()
        {
            if (MissingFile) throw new FileNotFoundException();
            Add("rejected");
        }
        public void method_67() { }
        public void method_69(DXEntity e, string s, Color c, DXProjectImage image) => Add("select"+s+e.Cell.X);
        public void method_14(Category c, Unique u, List<string> items) => Add(c.ToString()+u+items.First());
        public int method_22(Category c, List<string> items) { Mixed.Add(items); Add(c+items.First()); return 7; }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public void method_41(Action<object,List<string>> call, List<string> items) => call(Category.Interface, items);
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public void method_89(Action<object,object,List<string>> call, List<string> items) =>
            call(Category.UnitVoices, Unique.EntityVoice, items);
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public void smethod_6(Action<object,List<string>> call, List<string> creation, List<string> selected)
        {
            call(Category.Effects, creation);
            call(Category.Effects, selected);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public void vmethod_13(Action<object,List<string>> call, List<string> items) => call(Category.Effects, items);
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public void vmethod_14(Action<object,List<string>> call, List<string> items) => call(Category.UnitVoices, items);
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public void method_2(Action<object,object,List<string>> call, List<string> items) =>
            call(Category.UnitVoices, Unique.EntityVoice, items);
        public void method_68(Point? p, string s, Color c, DXProjectImage image) => Add(s + image?.ID + p?.X);
        public void method_70(Point p, string s, DXProjectImage image, int ms) => Add(s + ms);
        public int method_18(Category c, PointF p, string s)
        {
            if (MissingFile) throw new FileNotFoundException();
            Add(s);
            return 42;
        }
        public int method_19(Category c, PointF p, string s, int ms)
        {
            if (MissingFile) throw new InvalidOperationException();
            Add(s + ms);
            return 0;
        }
        static void Mix(List<string> s)
        {
            Mixed.Add(s);
            if (Shuffle) s.Reverse(); // deterministic stand-in for method_5's in-place shuffle
        }
        public void method_16(Action<object,PointF,List<string>,bool> call, bool limited) =>
            call(Category.Effects, new PointF(1, 1), new List<string> { "One.ogg" }, limited);
        public int method_20(Category c, PointF p, List<string> s, bool mode) { Mix(s); Add(s.First() + mode); return 11; }
        public int method_21(Category c, PointF p, List<string> s) { Mix(s); Add(s.Last()); return 0; }
    }
}
class Tests
{
    static void Check(bool condition, string reason)
    {
        if (!condition) throw new Exception(reason);
    }
    static void Call(string name, params object[] args) =>
        typeof(NativeEvents).GetMethod(name, G.All).Invoke(null, args);
    static byte[] Send(NativeEvents source, int tick)
    {
        using var bytes = new MemoryStream();
        source.Write(new BinaryWriter(bytes), tick);
        return bytes.ToArray();
    }
    static void Receive(NativeEvents target, int tick, byte[] data) =>
        target.Read(new BinaryReader(new MemoryStream(data)), tick);
    static void Reject(NativeEvents target, int tick, byte[] data)
    {
        try { Receive(target, tick, data); }
        catch (InvalidDataException) { return; }
        catch (EndOfStreamException) { return; }
        throw new Exception("Invalid batch accepted");
    }
    static void ResolvedCatalog()
    {
        // The packed installation's manager uses its local logical names,
        // independent of the numbered files enumerated by the project.
        var files = new List<string> { @"Effects\Shot1", "Shot2.wav", "123.dxsound" };
        Player.dictionary_2 = new() {
            ["Effects"] = files, ["Interface"] = new() { "Click" }, ["Music"] = new() { "Theme" }
        };
        var packed = new NativeEvents(false);
        DXProject.NoSounds = true;
        var cachedOnly = new NativeEvents(false);
        DXProject.NoSounds = false;
        Player.dictionary_2 = null;
        var project = new NativeEvents(false);
        var source = new NativeEvents(true);
        var p = new PointF(4, 5);
        Driver.InTick = true;
        Call("AtVariants", Category.Effects, p, new List<string> { "subdir/shot1", "Shot2.wav" }, true);
        Call("At", Category.Effects, p, "Shot2.wav");
        Call("At", Category.Effects, p, "123.dxsound");
        Call("At", Category.Effects, p, "-123.dxsound");
        Call("At", Category.Effects, p, "Shot2"); // do not invent missing extensions
        Call("At", Category.Effects, p, "Click");
        Call("At", Category.Effects, p, "Theme");
        Driver.InTick = false;
        var packet = Send(source, 0);
        foreach (var client in new[] { packed, cachedOnly })
        {
            Receive(client, 0, packet);
            Check(Player.Seen.SequenceEqual(new[] { "Shot1True", "Shot2.wav", "123.dxsound" }),
                "resolved manager catalog did not match exactly");
            Check(Player.Mixed.Last().SequenceEqual(new[] { "Shot1", "Shot2.wav" }),
                "mixer did not receive the original local names");
            Check(Log.Report.Contains("soundMissing=4"), "wrong manager catalog misses");
            Player.Seen.Clear();
        }
        Receive(project, 0, packet);
        Check(Player.Seen.SequenceEqual(new[] { "-123.dxsound" }), "unpacked project fallback");
        Check(files.SequenceEqual(new[] { @"Effects\Shot1", "Shot2.wav", "123.dxsound" }), "altered manager list");
        Player.Seen.Clear();
        Player.Mixed.Clear();
    }
    static void LateCatalog()
    {
        Player.dictionary_2 = new();
        var receiver = new NativeEvents(false);
        var source = new NativeEvents(true);
        var p = new PointF(4, 5);
        var provisional = new List<string> { "-123.dxsound" };
        var keep = new List<string> { "One.ogg" };
        var shot = new List<string> { "Rifle1", "Rifle2" };
        Driver.InTick = true;
        Call("AtVariants", Category.Effects, p, provisional, false);
        Call("AtVariants", Category.Effects, p, keep, false);
        Driver.InTick = false;
        Receive(receiver, 0, Send(source, 0));
        Check(Player.Mixed.Count == 2, "empty manager suppressed initial project effects");
        var old = Player.Mixed.Last();
        int initial = G.CatalogLookups;
        Player.dictionary_2["Sounds/Effects/"] = new() { "One.ogg", "Rifle1", "Rifle2" };
        Player.dictionary_2["Interface"] = new() { "WrongCategory" };
        for (int i = 1; i <= 31; i++)
        {
            Driver.InTick = true;
            Call("At", Category.Effects, p, "Rifle1");
            Call("AtVariants", Category.Effects, p, shot, true);
            if (i == 30)
            {
                Call("AtVariants", Category.Effects, p, provisional, false);
                Call("AtVariants", Category.Effects, p, keep, false);
                Call("At", Category.Effects, p, "WrongCategory");
            }
            Driver.InTick = false;
            Receive(receiver, i, Send(source, i));
            if (i < 30) Check(G.CatalogLookups == initial, "catalog polled per request");
            if (i == 30) Player.dictionary_2 = null;
        }
        Check(G.CatalogLookups == initial + 1 && Player.Mixed.Count == 5 &&
            ReferenceEquals(old, Player.Mixed[3]) && ReferenceEquals(Player.Mixed[2], Player.Mixed[4]),
            "refresh lost cooldown or reused stale variants");
        Check(Player.Seen.Skip(2).SequenceEqual(new[] { "Rifle1", "Rifle1True", "One.oggFalse",
            "Rifle1", "Rifle1True" }), "late effects catalog did not recover or mixed categories");
        Player.Seen.Clear();
        Player.Mixed.Clear();
    }

    static void PartialCatalog()
    {
        Player.dictionary_2 = new() { ["Effects"] = new() { "First" } };
        var receiver = new NativeEvents(false);
        var source = new NativeEvents(true);
        var names = typeof(NativeEvents).GetField("names", G.All);
        object working = names.GetValue(receiver);
        // Force the same enumerator invalidation as a concurrent loader,
        // without depending on scheduling or a racing background thread.
        IEnumerable<KeyValuePair<string, List<string>>> Loading()
        {
            var folders = new Dictionary<string, List<string>> { ["Effects"] = new() { "Incomplete" } };
            foreach (var folder in folders)
            {
                yield return folder;
                folders.Add("Interface", new());
            }
        }
        typeof(NativeEvents).GetMethod("IndexCatalog", G.All).Invoke(receiver, new object[] { Loading(), true });
        Check(ReferenceEquals(working, names.GetValue(receiver)), "interrupted catalog replaced the working index");

        var p = new PointF(4, 5);
        var old = new List<string> { "First" };
        var shot = new List<string> { "First", "Rifle1", "Rifle2" };
        Player.dictionary_2["Effects"].Add("Rifle1");
        int initial = G.CatalogLookups;
        List<string> cooldown = null;
        for (int tick = 0; tick <= 151; tick++)
        {
            // A replacement list may temporarily omit earlier manager names.
            if (tick == 1) Player.dictionary_2 = new() { ["Effects"] = new() { "Rifle2" } };
            Driver.InTick = true;
            Call("AtDistant", Category.Effects, p, old);
            Call("AtTimed", Category.Effects, p, "Rifle1", 150);
            Call("AtVariants", Category.Effects, p, shot, true);
            if (tick >= 90)
            {
                Call("At", Category.Effects, p, "Absent");
                Call("AtDistant", Category.Effects, p, new List<string> { "Incomplete" });
            }
            Driver.InTick = false;
            Receive(receiver, tick, Send(source, tick));
            int expected = (tick < 30 ? 1 : 2) + (tick < 90 ? 0 : 1 + (tick - 90) / 30);
            Check(G.CatalogLookups == initial + expected, "unthrottled or unexpected manager scan at " + tick);
            Check(Player.Seen.SequenceEqual(tick < 30 ? new[] { "First", "Rifle1150" } :
                    new[] { "First", "Rifle1150", "FirstTrue" }), "lost initial, late or grouped effect at " + tick);
            cooldown ??= Player.Mixed[0];
            Check(ReferenceEquals(cooldown, Player.Mixed[0]), "refresh reset manager cooldown");
            if (tick == 30) working = names.GetValue(receiver);
            if (tick > 30) Check(ReferenceEquals(working, names.GetValue(receiver)), "rebuilt unchanged manager");
            Player.Seen.Clear();
            Player.Mixed.Clear();
        }
        Player.dictionary_2 = null;
    }

    static void LateAnnouncements()
    {
        Player.dictionary_2 = new() { ["Effects"] = new() { "First" } };
        var receiver = new NativeEvents(false);
        var source = new NativeEvents(true);
        var promoted = typeof(NativeEvents).GetMethod("GroupCue", G.All)
            .CreateDelegate<Action<object,List<string>>>();
        var deserted = typeof(NativeEvents).GetMethod("VoiceCue", G.All)
            .CreateDelegate<Action<object,object,List<string>>>();
        var player = Player.class51_0;
        int initial = G.CatalogLookups;
        List<string> shot = null, level = null;
        for (int tick = 0; tick <= 100; tick++)
        {
            if (tick == 1) Player.dictionary_2[@"Sounds\Interface\"] = new() { "Level.ogg" };
            if (tick == 31) Player.dictionary_2 = new() {
                ["Interface"] = new() { "Next.ogg" }, ["Sounds/UnitVoices"] = new() { "Leave.ogg" }
            };
            SimContext.InSim = true;
            Call("AtDistant", Category.Effects, new PointF(4, 5), new List<string> { "First" });
            if (tick == 0) Call("At", Category.Effects, new PointF(4, 5), "Absent");
            player.method_41(promoted, new() { "Level.ogg" });
            if (tick > 30) player.method_41(promoted, new() { "Next.ogg" });
            player.method_89(deserted, new() { "Leave.ogg" });
            if (tick == 60)
            {
                player.method_41(promoted, new() { "Leave.ogg" });
                player.method_89(deserted, new() { "Next.ogg" });
            }
            SimContext.InSim = false;
            Receive(receiver, tick, Send(source, tick));
            int expected = tick < 30 ? 3 : tick < 60 ? 5 : 7;
            Check(G.CatalogLookups == initial + expected, "category retry timing at " + tick);
            Check(Player.Seen.SequenceEqual(tick < 30 ? new[] { "First" } :
                tick < 60 ? new[] { "First", "InterfaceLevel.ogg" } :
                new[] { "First", "InterfaceLevel.ogg", "InterfaceNext.ogg", "UnitVoicesEntityVoiceLeave.ogg" }),
                "late or cross-category announcement at " + tick);
            shot ??= Player.Mixed[0];
            Check(ReferenceEquals(shot, Player.Mixed[0]), "announcement reset effect cooldown");
            if (tick >= 30)
            {
                level ??= Player.Mixed[1];
                Check(ReferenceEquals(level, Player.Mixed[1]), "late interface name reset old cooldown");
            }
            Player.Seen.Clear();
            Player.Mixed.Clear();
        }
        Player.dictionary_2 = null;
    }

    static void SharedCues()
    {
        var sound = typeof(NativeEvents).GetMethod("AtVariants", G.All)
            .CreateDelegate<Action<object,PointF,List<string>,bool>>();
        var effects = new NativeEvents(true);
        Driver.InTick = true;
        object[] outer = { new Zombie(), null };
        Call("EnterSpeaker", outer);
        Player.class51_0.method_16(sound, true);
        Check(BitConverter.ToUInt16(Send(effects, 0), 0) == 0, "server camera doubled a local moan");
        Player.class51_0.method_16(sound, false);
        object[] inner = { new Executor(), null };
        Call("EnterSpeaker", inner);
        try { sound(Category.Effects, new PointF(1, 1), new List<string> { "Two.ogg" }, false); }
        finally { Call("LeaveSpeaker", inner[1]); }
        Player.class51_0.method_16(sound, true);
        Call("LeaveSpeaker", outer[1]);
        Player.class51_0.method_16(sound, true);
        byte[] shots = Send(effects, 1);
        Check(BitConverter.ToUInt16(shots, 0) == 3, "suppressed other effects or leaked source");
        Driver.InTick = false;
        var viewer = new NativeEvents(false);
        Reject(viewer, 0, shots.Take(shots.Length - 1).ToArray());
        Check(Player.Seen.Count == 0, "partial batch played a shot");
        Receive(viewer, 0, shots);
        Receive(viewer, 0, shots);
        Check(Player.Seen.SequenceEqual(new[] { "Two.oggFalse", "One.oggFalse", "One.oggTrue" }) &&
            Log.Samples.Last().Contains("defense=1 defenseAccepted=1"), "tower priority, limit or duplicate");
        Player.Seen.Clear();
        Player.Mixed.Clear();
        var group = typeof(NativeEvents).GetMethod("GroupCue", G.All)
            .CreateDelegate<Action<object,List<string>>>();
        var voice = typeof(NativeEvents).GetMethod("VoiceCue", G.All)
            .CreateDelegate<Action<object,object,List<string>>>();
        var player = Player.class51_0;
        var source = new NativeEvents(true);
        var host = new NativeEvents(false);
        var teammate = new NativeEvents(false);
        var create = new List<string> { "local/One.ogg" };
        var select = new List<string> { "Two.ogg" };
        var speech = new List<string> { "Leave.ogg" };
        player.smethod_6(group, create, select);
        player.vmethod_13(group, select);
        player.vmethod_14(group, speech);
        player.method_2(voice, speech);
        SimContext.InSim = true;
        // A matching category is insufficient without a confirmed caller.
        group(Category.Effects, select);
        group(Category.UnitVoices, speech);
        voice(Category.UnitVoices, Unique.EntityVoice, speech);
        player.smethod_6(group, null, new());
        player.smethod_6(group, create, select);
        player.vmethod_13(group, select);
        SimContext.InSim = false;
        Driver.InTick = true;
        player.vmethod_14(group, speech);
        player.method_2(voice, speech);
        Driver.InTick = false;
        byte[] packet = Send(source, 0);
        Check(BitConverter.ToUInt16(packet, 0) == 5 && !Encoding.UTF8.GetString(packet).Contains(".ogg"),
            "wrong number of shared cues or remote filename");
        // A malformed final list must not partially play earlier requests.
        var bad = packet.ToArray();
        Array.Clear(bad, bad.Length - 8, 8);
        Reject(host, 0, bad);
        bad = packet.ToArray();
        bad[3] = 49;
        Reject(host, 0, bad);
        Check(Player.Seen.Count == 0, "played invalid cue batch");
        foreach (var seat in new[] { host, teammate })
        {
            Receive(seat, 0, packet);
            Receive(seat, 0, packet);
            Check(Player.Seen.SequenceEqual(new[] {
                "EffectsOne.ogg", "EffectsTwo.ogg", "EffectsTwo.ogg",
                "UnitVoicesLeave.ogg", "UnitVoicesEntityVoiceLeave.ogg"
            }) && !SimContext.Visual, "original building and unit calls: " + string.Join(",", Player.Seen));
            Check(Log.Samples.Last().Contains("structures=3 structureAccepted=3") &&
                Log.Report.Contains("effects=5 unavailable=0") &&
                Log.Report.Contains("positional=0 emptyGroups=0 mixerCalls=0"), "cues inflated weapon counters");
            Player.Seen.Clear();
            Player.Mixed.Clear();
        }
        // Cross-bank names remain unavailable. A client may join before the
        // logical manager list arrives, then regain both banks independently.
        Player.dictionary_2 = new() { ["Interface"] = new() { "One.ogg", "Leave.ogg" } };
        var late = new NativeEvents(false);
        Receive(late, 0, packet);
        Check(Player.Seen.Count == 0, "accepted shared cues from the wrong category");
        Player.dictionary_2["Effects"] = new() { "One.ogg", "Two.ogg" };
        Player.dictionary_2["UnitVoices"] = speech;
        for (int tick = 1; tick <= 30; tick++)
        {
            SimContext.InSim = true;
            player.smethod_6(group, create, speech);
            player.vmethod_14(group, speech);
            player.method_2(voice, select);
            SimContext.InSim = false;
            Receive(late, tick, Send(source, tick));
        }
        Check(Player.Seen.SequenceEqual(new[] { "EffectsOne.ogg", "UnitVoicesLeave.ogg" }),
            "deferred catalog refresh mixed banks or replayed obsolete cues");
        Player.dictionary_2 = null;
        Player.Seen.Clear();
        Player.Mixed.Clear();
    }

    static void AudioDiagnostics()
    {
        string old = Environment.GetEnvironmentVariable("TABMP_PROBE_AUDIO");
        byte[] Trial(string option, int expected)
        {
            Environment.SetEnvironmentVariable("TABMP_PROBE_AUDIO", option);
            Log.Samples.Clear();
            var source = new NativeEvents(true);
            Driver.InTick = true;
            var p = new PointF(4, 5);
            for (int i = 0; i < 9; i++)
                Call("AtDistant", Category.Effects, p, new List<string>());
            Call("AtVariants", Category.Effects, p, null, true);
            Call("AtVariants", Category.Effects, p, new List<string> { "SensitivePath/Private.ogg" }, false);
            Driver.InTick = false;
            Check(Log.Samples.Count == expected && !Log.Samples.Any(s => s.Contains("Sensitive") || s.Contains(".ogg")),
                "unsafe or unbounded group sampling");
            return Send(source, 0);
        }
        try
        {
            var plain = Trial(null, 0);
            var diagnostic = Trial("1", 7);
            Check(plain.SequenceEqual(diagnostic) && Log.Samples.Count(s => s.Contains("choices=0")) == 5 &&
                Log.Samples.Any(s => s.Contains("choices=-1")), "diagnostics changed traffic or missed empty groups");
        }
        finally { Environment.SetEnvironmentVariable("TABMP_PROBE_AUDIO", old); }
    }

    static void SoundCounters()
    {
        void Report(string expected)
        {
            Check(Log.Report.Contains(expected) && !Log.Report.Contains(".ogg"), "sound counters: " + Log.Report);
        }
        var source = new NativeEvents(true);
        var p = new PointF(4, 5);
        var variants = new List<string> { "One.ogg", "Two.ogg" };
        Driver.InTick = true;
        Call("At", Category.Effects, p, "One.ogg");
        Call("AtTimed", Category.Effects, p, "Two.ogg", 150);
        Call("AtVariants", Category.Effects, p, variants, false);
        Call("AtDistant", Category.Effects, p, variants);
        Call("At", Category.Effects, p, "Unknown.ogg");
        Call("AtVariants", Category.Effects, p, new List<string> { "One.ogg", "Unknown.ogg" }, false);
        Call("AtDistant", Category.Effects, p, null);
        Call("AtVariants", Category.Effects, p, new List<string>(), true);
        Call("AtVariants", Category.Other, p, new List<string>(), true);
        Call("Notification", Notice.TrainArrival, null);
        Driver.InTick = false;
        var packet = Send(source, 0);
        Report("positional=6 emptyGroups=2 mixerCalls=0 mixerAccepted=0 soundMissing=0 soundErrors=0");
        var receiver = new NativeEvents(false);
        Receive(receiver, 0, packet);
        Receive(receiver, 0, packet);
        Report("positional=6 emptyGroups=0 mixerCalls=4 mixerAccepted=2 soundMissing=2 soundErrors=0");
        Check(Player.Seen.Count == 5 && Player.Seen.Last() == "TrainArrival", "unexpected replay");
        Player.MissingFile = true;
        Receive(new NativeEvents(false), 0, packet);
        Report("positional=6 emptyGroups=0 mixerCalls=2 mixerAccepted=1 soundMissing=3 soundErrors=1");
        Player.MissingFile = false;
        Player.Seen.Clear();
        Player.Mixed.Clear();
    }
    static void Wonders()
    {
        Player.Seen.Clear();
        var source = new NativeEvents(true);
        var seat = new NativeEvents(false);
        var teammate = new NativeEvents(false);
        var catalog = DXProject.Current.EntityTemplates;
        var telescope = catalog[60] = new() { ID = 60, ClassType = typeof(TheGreatTelescope), Name = "beholder" };
        var academy = catalog[70] = new() { ID = 70, ClassType = typeof(TheAcademy), Name = "academy" };
        var temporary = new TheGreatTelescope { ID = 88, Template = telescope };
        var real = new TheAcademy { ID = 42, InScene = true, Template = academy, Stats = new() { Name = "server only" } };
        var local = new TheAcademy { ID = 42, InScene = true, Template = academy, Stats = new() { Name = "学院" } };
        DXGame.Current.Member = local;
        var table = Player.class51_0.dictionary_0;
        table[telescope.Name] = new() { Name = "窥视者", Description = "揭开地图" };
        var begin = typeof(NativeEvents).GetMethod("BeginWonder", G.All);
        object Open(DXEntity entity)
        {
            object[] args = { entity, null };
            begin.Invoke(null, args);
            return args[1];
        }
        void Cue(string name) => Call("WonderCue", Category.Interface, name, false);
        void Close(object state, Exception e=null) => Call("EndWonder", state, e);
        int created = Wonder.Created;
        // A build on the command center enters inside the tick. The detached
        // preview has no world identity. A different window's opening cue
        // cannot be confused with the first, dedicated one.
        Cue("One.ogg");
        SimContext.InSim = true;
        var current = Open(temporary);
        Call("WonderCue", Category.Music, "One.ogg", false);
        Call("WonderCue", Category.Interface, "One.ogg", true);
        Cue("Finish");
        Cue("One.ogg");
        Close(current);
        Call("PlainMessage", "建成", Color.Green, null);
        SimContext.InSim = false;
        // Other celebrations are scheduled on the next start frame.
        current = Open(real);
        var inner = Open(new Actor { Template = academy });
        Cue("One.ogg");
        Close(inner);
        Cue("Level.ogg");
        Close(current);
        Cue("One.ogg");
        Close(Open(real), new Exception("Window failed"));
        Close(Open(new Actor { Template = academy }));
        var batch = Send(source, 0);
        Check(BitConverter.ToUInt16(batch, 0) == 3 && BitConverter.ToUInt64(batch, 12) == 0 &&
            !Encoding.UTF8.GetString(batch).Contains("Level") && !Encoding.UTF8.GetString(batch).Contains("server only"),
            "unapproved event, detached ID, nonlocal sound or label");
        for (int i = 0; i < batch.Length; i++) Reject(seat, 0, batch.Take(i).ToArray());
        var bad = batch.ToArray();
        bad[3] = 6;
        Reject(seat, 0, bad);
        bad = batch.ToArray();
        Array.Clear(bad, 4, 8);
        Reject(seat, 0, bad);
        Check(Player.Seen.Count == 0, "played incomplete wonder");
        Receive(seat, 0, batch);
        Receive(seat, 0, batch);
        Check(Player.Seen.SequenceEqual(new[] { "窥视者 · 揭开地图", "cue:Finish.ogg", "建成", "学院 · +100 XP",
            "cue:Level.ogg" }), "wonder order or transfer: " + string.Join(",", Player.Seen));
        table[telescope.Name] = new() { Name = "Beholder", Description = "Shows the map" };
        local.Stats = new() { Name = "Academy", Description = "Educate soldiers" };
        Player.Seen.Clear();
        Receive(teammate, 0, batch);
        Check(Player.Seen[0] == "Beholder · Shows the map" && Player.Seen[3] == "Academy · +100 XP",
            "a teammate inherited the wrong language");
        Player.Seen.Clear();
        NativeWonder.Enabled = true;
        var cards = new NativeEvents(false);
        Receive(cards, 0, batch);
        Receive(cards, 0, batch);
        Check(Player.Seen.SequenceEqual(new[] {
            "card:TheGreatTelescope|Beholder|Shows the map|", "cue:Finish.ogg", "建成",
            "card:TheAcademy|Academy|Educate soldiers|+100 XP", "cue:Level.ogg" }),
            "incorrect local art, description or cue, or duplicate fallback");
        NativeWonder.Enabled = false;
        Player.Seen.Clear();
        using var checkpoint = new MemoryStream();
        NativeEvents.WriteEmpty(new BinaryWriter(checkpoint), 0);
        var returning = new NativeEvents(false);
        Receive(returning, 0, checkpoint.ToArray());
        Check(Player.Seen.Count == 0, "checkpoint repeated a celebration");
        // Rebuilds are real new events. Only a matching, already loaded
        // local template can supply the bonus after the live actor retires.
        local.InScene = false;
        academy._Entity = local;
        current = Open(real);
        Cue("Ambiguous");
        Close(current);
        Close(Open(real));
        var next = Send(source, 1);
        Receive(returning, 1, next);
        Check(Player.Seen.SequenceEqual(new[] { "Academy · +100 XP", "Academy · +100 XP" }),
            "rebuild, cached definition or ambiguous cue");
        Player.Seen.Clear();
        SimContext.InSim = true;
        Call("PlainMessage", "Academy · +100 XP", Color.Green, null);
        SimContext.InSim = false;
        Close(Open(real));
        Receive(returning, 2, Send(source, 2));
        Check(Player.Seen.SequenceEqual(new[] { "Academy · +100 XP" }), "duplicate notice");
        Player.Seen.Clear();

        // The completion cue fires once. An Interface scan for a promotion
        // shares its budget with the wonder, even across empty batches.
        Player.dictionary_2 = new() { ["Effects"] = new() { "Finish.ogg" } };
        var late = new NativeEvents(false);
        int initial = G.CatalogLookups;
        Player.dictionary_2["Sounds/Interface"] = new() { "Level.ogg" };
        var promoted = typeof(NativeEvents).GetMethod("GroupCue", G.All)
            .CreateDelegate<Action<object,List<string>>>();
        Player.Mixed.Clear();
        SimContext.InSim = true;
        Player.class51_0.method_41(promoted, new() { "Level.ogg" });
        SimContext.InSim = false;
        current = Open(real);
        Cue("Finish");
        Close(current);
        var first = Send(source, 3);
        Receive(late, 3, first);
        Receive(late, 3, first);
        Check(G.CatalogLookups == initial + 1 && Player.Seen.SequenceEqual(
            new[] { "InterfaceLevel.ogg", "Academy · +100 XP" }), "early, cross-bank or duplicate wonder");
        var cooldown = Player.Mixed.Single();
        int attempts = NativeWonder.Attempts;
        Player.Seen.Clear();
        Player.dictionary_2["Sounds/Interface"].Add("Finish.ogg");
        for (int i = 4; i < 33; i++) Receive(late, i, Send(source, i));
        Check(G.CatalogLookups == initial + 1 && Player.Seen.Count == 0, "polled during shared cooldown");
        var due = Send(source, 33);
        Receive(late, 33, due);
        Receive(late, 33, due);
        Check(G.CatalogLookups == initial + 2 && NativeWonder.Attempts == attempts &&
            Player.Seen.SequenceEqual(new[] { "cue:Finish.ogg" }),
            "one-shot cue lost on empty frame or notification repeated");
        Player.Seen.Clear();
        for (int i = 34; i < 63; i++) Receive(late, i, Send(source, i));
        Player.dictionary_2["Sounds/Interface"].AddRange(new[] { "New.wav", "Two.wav", "Two.ogg" });
        foreach (string name in new[] { "New.wav", "Two", "Missing" })
        {
            current = Open(real);
            Cue(name);
            Close(current);
        }
        SimContext.InSim = true;
        Player.class51_0.method_41(promoted, new() { "Level.ogg" });
        SimContext.InSim = false;
        Receive(late, 63, Send(source, 63));
        Check(G.CatalogLookups == initial + 3 && ReferenceEquals(cooldown, Player.Mixed.Last()) &&
            Player.Seen.SequenceEqual(new[] { "Academy · +100 XP", "cue:New.wav", "Academy · +100 XP",
                "Academy · +100 XP", "InterfaceLevel.ogg" }), "late exact cue, ambiguous name or mixer reset");
        Player.Seen.Clear();
        for (int i = 64; i <= 125; i++)
        {
            if (i == 94) Player.dictionary_2["Sounds/Interface"].Add("Missing.wav");
            Receive(late, i, Send(source, i));
        }
        Check(G.CatalogLookups == initial + 4 && Player.Seen.Count == 0 && !SimContext.Visual,
            "missing cue kept polling or replayed a stale celebration");
        Player.dictionary_2 = null;
        academy.ClassType = typeof(TheCrystalPalace);
        Receive(returning, 3, next);
        Check(Player.Seen.Count == 0 && created == Wonder.Created && !SimContext.Visual,
            "spawned a preview or accepted a mismatched template");
    }
    static void NoticeLanguage()
    {
        var server = new NativeEvents(true);
        var seat = new NativeEvents(false);
        var p = new Point(3, 4);
        var unit = new Actor { ID = 75, Template = new() { ID = 21 }, Cell = p, InScene = true };
        DXGame.Current.Member = unit;
        SimContext.InSim = true;
        Call("EntityMessage", unit, "Unit ready!", Color.Green, null, false);
        Call("Unwrap", true);
        Call("CellMessage", p, "Danger!", Color.Red, new DXProjectImage(), false);
        Call("Unwrap", true);
        Call("MapMarker", p, "Danger!", null, 100);
        foreach (string s in new[] { "Danger! (custom)", "Unknown", "Ambiguous", "Unsafe", "Large", "Unit {0}", "Ranger Bob" })
            Call("PlainMessage", s, Color.White, null);
        SimContext.InSim = false;
        var packet = Send(server, 0);
        Check(Encoding.UTF8.GetString(packet).Contains("Unit ready!"), "changed authoritative text");
        Receive(seat, 0, packet);
        Check(Player.Seen[0] == "selectUnit ready!3", "missing local resources");
        Player.Seen.Clear();
        Player.dxtable_0 = new();
        var rows = Player.dxtable_0.Rows;
        rows["ready"] = new[] { "单位就绪！", "Unité prête !", "Unit ready!" };
        rows["danger"] = new[] { "危险！", "Danger !", "Danger!" };
        rows["other"] = new[] { "危险！", "Danger !", "Danger!" };
        rows["first"] = new[] { "一", "", "Ambiguous" };
        rows["second"] = new[] { "二", "", "Ambiguous" };
        rows["third"] = rows["first"];
        rows["unsafe"] = new[] { "\u202etest", "", "Unsafe" };
        rows["long"] = new[] { new string('大', 257), "", "Large" };
        rows["format"] = new[] { "单位 {0}", "", "Unit {0}" };
        rows["name"] = new[] { "游侠", "", "Ranger" };
        rows["short"] = new[] { "简短" };
        Receive(seat, 1, packet);
        Receive(seat, 1, packet);
        Check(Player.Seen.SequenceEqual(new[] { "select单位就绪！3", "危险！1013", "Danger!100",
            "Danger! (custom)", "Unknown", "Ambiguous", "Unsafe", "Large", "Unit {0}", "Ranger Bob" }),
            "notice language or metadata: " + string.Join(",", Player.Seen));
        Player.Seen.Clear();
        Player.dxlanguageType_0 = "FR";
        NativeNoticeText.Prepare();
        Check(NativeNoticeText.Local("Unit ready!") == "Unité prête !" &&
              NativeNoticeText.Local("危险！") == "Danger !", "client locale");
        Player.dxlanguageType_0 = "EN";
        NativeNoticeText.Prepare();
        Check(NativeNoticeText.Local("危险！") == "Danger!" &&
              NativeNoticeText.Local("Danger!") == "Danger!", "English client");
        Player.dxlanguageType_0 = "missing";
        NativeNoticeText.Prepare();
        Check(NativeNoticeText.Local("危险！") == "危险！", "missing language");
        Player.dxlanguageType_0 = "CHS";
        Player.dxtable_0 = new();
        NativeNoticeText.Prepare();
        Check(NativeNoticeText.Local("Danger!") == "Danger!", "stale language table");
        DXGame.Current.Member = null;
    }
    static void Main()
    {
        NativeEvents.Install(new HarmonyLib.Harmony(), true);
        ResolvedCatalog();
        LateCatalog();
        PartialCatalog();
        LateAnnouncements();
        SharedCues();
        AudioDiagnostics();
        SoundCounters();
        NoticeLanguage();
        var ballot = new NativeEvents(true);
        var voter = new NativeEvents(false);
        NativeEvents.ElectionResult(0, 1);
        NativeEvents.ElectionResult(2, 2);
        NativeEvents.ElectionResult(0, 6);
        NativeEvents.ElectionResult(2, 3);
        byte[] outcome = Send(ballot, 0);
        Receive(voter, 0, outcome);
        Receive(voter, 0, outcome);
        Check(Player.Seen.Count == 3 && Player.Seen[0].Contains("平票") &&
              Player.Seen[1].Contains("全票") && Player.Seen[2].Contains("3 比 2"),
              "aggregate election notices");
        Player.Seen.Clear();
        var source = new NativeEvents(true);
        var receiver = new NativeEvents(false);
        NativeEvents.OrderRefused();
        Player.MissingFile = true;
        NativeEvents.OrderRefused();
        Player.MissingFile = false;
        SimContext.InSim = true;
        NativeEvents.OrderRefused();
        SimContext.InSim = false;
        Check(Player.Seen.SequenceEqual(new[] { "rejected" }) && !SimContext.Visual, "private refusal feedback");
        Player.Seen.Clear();
        var p = new Point(8, 3);
        var world = new PointF(5, 4);
        var icon = new DXProjectImage();
        Call("Notification", Notice.TrainArrival, p); // Outside simulation.
        SimContext.InSim = true;
        Call("Notification", Notice.UnitsAttacked, p);
        Call("Notification", Notice.None, null);
        Call("CellMessage", p, "建造", Color.Red, icon, false);
        Call("PlainMessage", "nested", Color.Red, icon);
        Call("Unwrap", true);
        Call("PlainMessage", "ready", Color.White, null);
        Call("MapMarker", p, "attack", icon, 500);
        Call("At", Category.Other, world, "One.ogg");
        Call("At", Category.Effects, world, "Elsewhere/One.ogg");
        Call("AtTimed", Category.Effects, world, "Two.ogg", 1000);
        var variants = new List<string> { "One.ogg", "Two.ogg" };
        Call("AtVariants", Category.Effects, world, variants, true);
        Call("AtDistant", Category.Effects, world, variants);
        Call("At", Category.Effects, world, "Ignore.ogg");
        Call("At", Category.Effects, new PointF(41, 2), "Two.ogg");
        SimContext.InSim = false;
        var packet = Send(source, 0);
        Check(!Encoding.UTF8.GetString(packet).Contains(".ogg"), "Remote filename");
        Reject(receiver, -1, packet);
        Reject(receiver, 0, packet.Append((byte)0).ToArray());
        for (int i=0; i<packet.Length; i++) Reject(receiver, 0, packet.Take(i).ToArray());
        var malformed = packet.ToArray();
        int message = malformed.AsSpan().IndexOf(Encoding.UTF8.GetBytes("建造"));
        malformed[message] = 0xff;
        Reject(receiver, 0, malformed);
        Check(Player.Seen.Count == 0, "Part of a malformed batch played");
        Receive(receiver, 0, packet);
        Receive(receiver, 0, packet);
        Reject(receiver, 2, packet);
        Check(!SimContext.Visual && Player.Seen.SequenceEqual(new[] {
            "UnitsAttacked8", "建造1018", "ready", "attack500", "One.ogg", "Two.ogg1000", "One.oggTrue", "Two.ogg"
        }), string.Join(",", Player.Seen));
        Reject(receiver, 1, new byte[] { 1, 0, 255 });
        Receive(receiver, 1, Send(source, 1));
        Driver.InTick = true;
        for (int i = 0; i < 2100; i++) Call("Notification", Notice.TrainArrival, null);
        Driver.InTick = false;
        Receive(receiver, 2, Send(source, 2));
        Receive(receiver, 3, Send(source, 3));
        Check(Player.Seen.Count == 2108 && Player.Seen.Last() == "TrainArrival", "Event drain");
        using var blank = new MemoryStream();
        NativeEvents.WriteEmpty(new BinaryWriter(blank), 620);
        var reconnect = new NativeEvents(false);
        Receive(reconnect, 620, blank.ToArray());
        Reject(reconnect, 622, packet);
        Check(Player.Seen.Count == 2108, "Old notifications during rejoin");
        Receive(reconnect, 621, packet);
        Receive(reconnect, 621, packet);
        Check(Player.Seen.Count == 2116, "Reconnect event replay");

        // A burst larger than the sound backlog must not break the room.
        // Keep all accepted sounds ordered and still admit a full HUD batch.
        Player.Seen.Clear();
        SimContext.InSim = true;
        for (int i = 0; i < 9100; i++) Call("AtTimed", Category.Effects, world, "One.ogg", i);
        for (int i = 0; i < 2100; i++) Call("Notification", Notice.TrainArrival, null);
        SimContext.InSim = false;
        for (int tick = 4; tick <= 9; tick++) Receive(receiver, tick, Send(source, tick));
        Check(Player.Seen.Count == 8192 + 2048, "bounded backlog");
        for (int i = 0; i < 8192; i++) Check(Player.Seen[i] == "One.ogg" + i, "sound order");
        Check(Player.Seen.Skip(8192).All(x => x == "TrainArrival"), "notification reserve");
        Driver.InTick = true;
        Call("At", Category.Effects, world, "Two.ogg");
        Driver.InTick = false;
        Receive(receiver, 10, Send(source, 10));
        Check(Player.Seen.Count == 8192 + 2049 && Player.Seen.Last() == "Two.ogg", "queue recovery");

        Player.Seen.Clear();
        Player.Mixed.Clear();
        Player.Shuffle = true;
        SimContext.InSim = true;
        Call("AtVariants", Category.Effects, world, variants, true);
        Call("AtVariants", Category.Effects, world, variants, true);
        variants.Reverse(); // the other mixer's order can differ as well
        Call("AtDistant", Category.Effects, world, variants);
        Call("AtDistant", Category.Effects, world, new List<string> { "One.ogg", "Ignore.ogg" });
        Call("AtVariants", Category.Effects, world, new List<string> { "Two.ogg", "One.ogg", "One.ogg" }, false);
        Call("AtVariants", Category.Effects, world, new List<string> { "One.ogg", "Two.ogg", "One.ogg" }, false);
        Call("AtVariants", Category.Effects, world, new List<string> { "One.ogg", "Two.ogg", "Two.ogg" }, false);
        SimContext.InSim = false;
        Receive(receiver, 11, Send(source, 11));
        var lists = Player.Mixed;
        Check(lists.Count == 6 && lists[0] == lists[1] && lists[1] == lists[2] &&
            lists[3] == lists[4] && lists[3] != lists[5] && lists[3].Count(s => s == "One.ogg") == 2,
            "in-place shuffle broke playback, weights or mixer cooldown identity");
        Check(Player.Seen.Take(3).SequenceEqual(new[] { "Two.oggTrue", "One.oggTrue", "One.ogg" }),
            "mixer order overwritten");
        Player.Shuffle = false;
        Player.Seen.Clear();
        var actor = new Actor { ID = 201, Template = new() { ID = 67 }, InScene = true, Cell = p };
        var current = new Actor { ID = 201, Template = new() { ID = 67 }, InScene = true, Cell = new Point(19,2) };
        DXGame.Current.Member = current;
        SimContext.InSim = true;
        Call("EntityMessage", actor, "unit", Color.Green, icon, false);
        Call("PlainMessage", "duplicate", Color.Green, icon);
        Call("Unwrap", true);
        SimContext.InSim = false;
        byte[] subject = Send(source, 12);
        var invalid = subject.ToArray();
        Array.Clear(invalid, 11, 8);
        Reject(receiver, 12, invalid);
        // A garrisoned unit retains its selector. Leaving the tower should
        // restore selection for subsequent notices on the same seat.
        var garrison = new NativeEvents(false);
        current.Selectable.Enabled = false;
        Receive(garrison, 0, subject);
        current.Selectable.Enabled = true;
        Receive(garrison, 1, subject);
        Check(Player.Seen.SequenceEqual(new[] { "unit1018", "selectunit19" }), "garrison notice target");
        Player.Seen.Clear();
        Receive(receiver, 12, subject);
        Receive(receiver, 12, subject);
        Check(Player.Seen.SequenceEqual(new[] { "selectunit19" }), "entity notice lost current location");
        current.Team = Team.Enemy;
        Receive(receiver, 13, subject);
        current.Team = Team.Player;
        current.Selectable = null;
        Receive(receiver, 14, subject);
        current.Selectable = new();
        current.Template.ID = 72;
        Receive(receiver, 15, subject);
        current.Template.ID = 67;
        current.Disposed = true;
        Receive(receiver, 16, subject);
        DXGame.Current.Member = null;
        Receive(receiver, 17, subject);
        Check(Player.Seen.Count == 6 && Player.Seen.Skip(1).All(x => x == "unit1018"),
            "stale or unavailable actor should leave a normal cell notice");
        for (int i=13; i<=17; i++) Send(source, i);
        Player.Seen.Clear();
        var promoted = typeof(NativeEvents).GetMethod("GroupCue", G.All)
            .CreateDelegate<Action<object,List<string>>>();
        var deserted = typeof(NativeEvents).GetMethod("VoiceCue", G.All)
            .CreateDelegate<Action<object,object,List<string>>>();
        var player = Player.class51_0;
        player.method_41(promoted, new() { "Level.ogg" });
        SimContext.InSim = true;
        promoted(Category.Interface, new() { "Level.ogg" });
        promoted(Category.Music, new() { "Level.ogg" });
        deserted(Category.UnitVoices, Unique.EntityVoice, new() { "Leave.ogg" });
        player.method_41(promoted, new() { "Level.ogg" });
        player.method_89(deserted, new() { "Leave.ogg" });
        player.method_41(promoted, new() { "Leave.ogg" }); // outside local UI catalog
        player.method_89(deserted, new() { "Level.ogg" }); // outside local voice catalog
        Call("AtVariants", Category.Effects, world, new List<string> { "One.ogg" }, false);
        player.method_41(promoted, new() { "One.ogg" });
        Call("CellMessage", p, "unknown", Color.Red, new DXProjectImage { ID = 999 }, false);
        Call("Unwrap", true);
        SimContext.InSim = false;
        var voices = Send(source, 18);
        Check(!Encoding.UTF8.GetString(voices).Contains(".ogg"), "voice filename on wire");
        Receive(receiver, 18, voices);
        Receive(receiver, 18, voices);
        Check(Player.Seen.SequenceEqual(new[] { "InterfaceLevel.ogg", "UnitVoicesEntityVoiceLeave.ogg",
            "One.oggFalse", "InterfaceOne.ogg", "unknown8" }), "announcement scope: "+string.Join(",",Player.Seen));
        Check(Player.Mixed.Last() != Player.Mixed[Player.Mixed.Count-2], "cooldowns crossed sound banks");

        Player.Seen.Clear();
        DXProject.NoSounds = true;
        var silent = new NativeEvents(false);
        DXProject.NoSounds = false;
        SimContext.InSim = true;
        Call("At", Category.Effects, world, "One.ogg");
        player.method_41(promoted, new() { "Level.ogg" });
        player.method_89(deserted, new() { "Leave.ogg" });
        Call("PlainMessage", "still here", Color.Green, null);
        SimContext.InSim = false;
        var audio = Send(source, 19);
        Receive(silent, 19, audio);
        Receive(silent, 20, audio);
        Check(Player.Seen.SequenceEqual(new[] { "still here", "still here" }) && !SimContext.Visual,
            "missing audio directory prevented join or suppressed non-audio messages");
        Player.Seen.Clear();
        Player.MissingFile = true;
        Receive(receiver, 19, audio);
        Player.MissingFile = false;
        Receive(receiver, 20, audio);
        Check(Player.Seen.Count == 7 && Player.Seen[2] == "still here" && Player.Seen[3] == "One.ogg" &&
            !SimContext.Visual, "one unavailable file prevented playback of remaining or future events");
        Wonders();
    }
}
'''
