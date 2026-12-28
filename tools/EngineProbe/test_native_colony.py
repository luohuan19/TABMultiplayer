"""Exercise both directions without attaching to a game or writing a save."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless
import prepare_end


class NativeColonyTests(TestCase):
    def test_opening_before_world_verification(self):
        here = Path(__file__).resolve().parent
        server = (here / 'AuthorityProbe.cs').read_text()
        seat = (here / 'DesktopSeat.cs').read_text()
        publish = 'if (PlayerRoom && ReplayClock.Native) NativeColony.PublishOpening(_recDir);'
        self.assertLess(server.index('Checksum.Take(-1)'), server.index(publish))
        self.assertLess(server.index(publish), server.index('StartingWorld(loaded)'))
        self.assertIn('if (ReplayClock.NativeSeat && NativeColony.RestoreOpening(_recDir))', seat)
        names = ['var loaded = Checksum.Take(-1)', 'NativeColony.RestoreOpening(_recDir)',
                 '"probe-loaded-local.bin"', 'loaded = Checksum.Take(-1)', '"probe-loaded.bin"',
                 'StartingWorld(loaded)']
        position = 0
        for name in names:
            position = seat.index(name, position) + len(name)

    def test_visibility_switches_in_name_maps(self):
        mod = Path(__file__).resolve().parents[2] / 'mod' / 'TABMP.LS2'
        for suffix in ('', '.steam'):
            rows = (mod / f'TABMP.namemap{suffix}.tsv').read_text().splitlines()
            fields = {row.split('\t')[1] for row in rows if row.startswith('F\t')}
            self.assertTrue({'ZX.ZXLevelState::bool_3', 'Class52::bool_4', 'Class52::bool_5'} <= fields)

    def test_score_bindings_in_name_maps(self):
        mod = Path(__file__).resolve().parents[2] / 'mod' / 'TABMP.LS2'
        for suffix in ('', '.steam'):
            rows = set((mod / f'TABMP.namemap{suffix}.tsv').read_text().splitlines())
            for getter in ('smethod_0', 'get_LevelState', 'get_SurvivalModeParams'):
                self.assertIn(f'S\tZX.ZXGameState::{getter}\t', rows)
            self.assertIn('S\tZX.GameSystems.ZXRandomLevelParams::get_ScoreFactor\t', rows)
            self.assertIn('S\tZX.GameSystems.ZXRandomLevelParams::method_1\tZX.ZXGameState|System.Boolean', rows)

    def test_end_decision_is_only_patched_on_native_probe_copy(self):
        here = Path(__file__).resolve().parent
        source = here.parents[1] / 'mod' / 'TABMP.LS2' / 'TABMP.MP' / 'EndGame.cs'
        original = source.read_text()
        with TemporaryDirectory() as directory:
            root = Path(directory)
            path = root / 'TABMP.MP' / 'EndGame.cs'
            path.parent.mkdir()
            shutil.copyfile(source, path)
            shutil.copyfile(here / 'ReplayClock.cs', root / 'ReplayClock.cs')
            prepare_end.apply(root)
            patched = path.read_text()
            self.assertLess(patched.index('if (ReplayClock.NativeSeat)'), patched.index('Fallen.SuppressLoss'))
            self.assertLess(patched.index('Fallen.SuppressLoss'), patched.index('if (ReplayClock.Native) return true'))
            self.assertLess(patched.index('if (ReplayClock.Native) return true'), patched.index('Active = true;'))
            self.assertIn('NativeEnd.Install(h);', (root / 'ReplayClock.cs').read_text())
            self.assertEqual(source.read_text(), original)
            with self.assertRaises(ValueError):
                prepare_end.apply(root)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_colony_stream(self):
        import authority
        import room
        from uuid import UUID
        from zipfile import ZipFile

        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(Path(__file__).with_name('NativeColony.cs'), root / 'NativeColony.cs')
            shutil.copyfile(Path(__file__).with_name('NativeGrid.cs'), root / 'NativeGrid.cs')
            shutil.copyfile(Path(__file__).with_name('NativeEnd.cs'), root / 'NativeEnd.cs')
            (root / 'Program.cs').write_text(HARNESS)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><AllowUnsafeBlocks>true</AllowUnsafeBlocks>'
                '<NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)
            # Carry the C# harness's actual opening through the production
            # five-seat ZIP writer. No new entry or source save mutation.
            prepared = root / 'prepared'
            world = root / 'world-0'
            for name in authority.START:
                if name != 'header.txt':
                    (world / name).write_bytes(name.encode())
            for i in range(1, 6):
                (root / f'seat-{i}.txt').write_text(f'34567\n{UUID(int=i)}\n')
            _, seats = room.publish_seats(root, world, 5, 450)
            for i in range(1, 6):
                with ZipFile(seats / f'seat-{i}.zip') as archive:
                    self.assertCountEqual(archive.namelist(), [*authority.START, 'seat.txt'])
                    self.assertEqual(archive.read('header.txt'), (world / 'header.txt').read_bytes())
            self.assertNotIn(b'nativeopening=', (prepared / 'header.txt').read_bytes())


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using TABMP.MP;
using TABMP.Game;

namespace System.Windows.Forms
{
    enum MessageBoxButtons { OK }
    enum MessageBoxIcon { Information }
    static class MessageBox
    {
        public static int Calls;
        public static string Caption, Body;
        public static void Show(string message, string title, MessageBoxButtons buttons, MessageBoxIcon icon)
        {
            Caption = title;
            Body = message;
            Calls++;
        }
    }
}
namespace TABMP
{
    static class ReplayClock { public static bool TestSeat, NativeSeat, Native; }
}
namespace TABMP.MP
{
    static class EndGame
    {
        public static bool Active;
        public static void EndPrefix() {}
    }
}
namespace HarmonyLib
{
    enum ExceptionBlockType { BeginExceptionBlock, BeginFinallyBlock, EndExceptionBlock }
    class ExceptionBlock { public ExceptionBlockType blockType; }
    class CodeInstruction
    {
        public List<ExceptionBlock> blocks = new();
        public List<Label> labels = new();
        public OpCode opcode;
        public object operand;
        public CodeInstruction(OpCode op, object value=null) { opcode=op; operand=value; }
        public bool Calls(MethodInfo method) => operand is MethodInfo m && method==m;
    }
    class HarmonyMethod { public HarmonyMethod(Type type, string method) {} }
    class Patch { public MethodInfo PatchMethod = typeof(EndGame).GetMethod("EndPrefix"); }
    class Harmony
    {
        public static Harmony GetPatchInfo(MethodInfo method)=>new();
        public Patch[] Prefixes = { new Patch() };
        public void Patch(MethodInfo method, HarmonyMethod transpiler) {}
    }
}
namespace DXVision
{
    sealed class Template { public ulong ID; }
    sealed class DXProject
    {
        public static DXProject Current = new();
        public Dictionary<ulong, Template> EntityTemplates = new()
        {
            [1] = new Template { ID = 1 },
            [0x100000001UL] = new Template { ID = 0x100000001UL }
        };
    }
    static class DXWorldGrid { internal static uint[,] Grid { get; set; } }
    sealed class DXEntity { public bool Disposed; public object SceneObject = new(); }
    class DXComponent { public DXEntity Entity = new(); }
    sealed class Watch : DXComponent
    {
        public int Start, Refresh;
        public void method_0() => Start++;
        public void method_1() => Refresh++;
    }
    sealed class DXGame
    {
        public static DXGame Current = new();
        public Watch Good = new(), Dead = new() { Entity = new() { Disposed = true } };
        public IEnumerable<DXComponent> ComponentsOfType(Type t)
        {
            if (t != typeof(Watch)) throw new Exception();
            yield return Good;
            yield return Dead;
        }
    }
}
namespace TABMP.Sim
{
    static class GridSync
    {
        public static bool ResourcesFrozen = true;
        public static ulong ResourceHash() => Resources.class53_0.zxterrainResourceType_0[0, 0] == Tile.Sea ? 42UL : 41UL;
    }
}
namespace TABMP.Game
{
    static class Log { public static void Info(string text) { } }
    enum Outcome { Playing=99, Won=4, Lost=13 }
    sealed class GameState
    {
        public static GameState Current;
        public static int Reads;
        public static GameState smethod_0() { Reads++; return Current; }
        public Level LevelState { get; set; }
        public Survival SurvivalModeParams { get; set; }
    }
    sealed class Survival
    {
        public float Factor = 2.625f;
        public int WinScore = 16387, LossScore = 137;
        public static int Calls;
        public bool BrokenScore, BrokenFactor, Normalized;
        public float ScoreFactor
        {
            get
            {
                Normalized = true; // the real getter can normalize the chosen theme
                return BrokenFactor ? throw new Exception("No factor") : Factor;
            }
        }
        public int method_1(GameState state, bool won)
        {
            Calls++;
            if (BrokenScore || state != GameState.Current || state.LevelState != Hud.Current ||
                state.SurvivalModeParams == this || !Normalized || TABMP.ReplayClock.NativeSeat)
                throw new Exception("Unexpected score request");
            return won ? WinScore : LossScore;
        }
    }
    sealed class Level
    {
        public int[] int_0;
        public int NUMBERS;
        public float float_0;
        public Dictionary<int, int> dictionary_2 = new();
        public Dictionary<ulong, int> dictionary_7 = new();
        public int Time;
        public int GameTimeInt => Time;
        public int GameTimeInSeconds => Time / 1000;
        public int ColonyHours => Time / 30000;
        public int ColonyDays => ColonyHours / 24;
        public int ColonyMinutes => Time / 500;
        public int ColonyHourOfDay => ColonyHours % 24;
        public Outcome zxlevelEndStatusType_0 = Outcome.Playing;
        public Outcome EndStatus { set => zxlevelEndStatusType_0=value; }
        public void method_75(bool won) {}
        public void DeleteSave() => throw new Exception("Unexpected end UI / deletion");
        public int Cleanups;
        public void AfterLock()
        {
            if (EndGame.Active) throw new Exception("Outcome published before lock release");
            Cleanups++;
        }
        public int method_23() => int_7;
        public int MaxColonists => int_44;
        public int NZombiesDead => int_39;
        public int NSoldiersDead => int_41;
        public int NColonistsDead => int_42;
        public int NColonistsInfected => int_43;
        public bool bool_3;
        public bool ShowFullMap { get => bool_3; set => throw new Exception("Script changed map"); }
        public readonly Fog Map;

        public Level(int cells)
        {
            Map = new Fog { int_3 = new int[cells], int_4 = new int[cells], int_5 = new int[cells] };
            int_0 = Map.int_5;
        }
        public void Select() { Hud.Current = this; Fog.class52_0 = Map; }
    }

    sealed class Fog
    {
        public static Fog class52_0;
        public int[] int_3, int_4, int_5;
        public bool bool_0, bool_1, bool_2, bool_3, bool_4 = true, bool_5 = true;
        public bool ShadowEnabled { get => bool_4; set => throw new Exception("Shadow callback"); }
        public bool FogEnabled { get => bool_5; set => throw new Exception("Fog callback"); }
        public int Uploads;
        public bool LayerEntitiesUpdated
        {
            get => bool_0;
            set { bool_0 = value; Uploads++; }
        }
        public uint[,] uint_0 = new uint[16, 16];
        public uint uint_1;
    }
    enum Tile { Sea, Grass }
    sealed class Extension
    {
        public static Extension Current = new();
        public static Extension smethod_0() => Current;
        public bool HideEnemiesIfNotWatched { get; set; } = true;
    }
    sealed class Resources
    {
        public static Resources class53_0 = new();
        public Tile[,] zxterrainResourceType_0 = new Tile[16, 16];
    }

    static class G
    {
        public static Type T(string name) => name switch {
            "Class52" => typeof(Fog), "Class53" => typeof(Resources), "ZX.ZXLevelState" => typeof(Level),
            "ZX.ZXGameState" => typeof(GameState), "ZX.GameSystems.ZXRandomLevelParams" => typeof(Survival),
            "ZX.ZXLevelEndStatusType" => typeof(Outcome),
            "Class54" => typeof(Level),
            "ZX.GameSystems.ZXLevelExtension" => typeof(Extension),
            "ZX.Components.CInvisibleWhenNotWatched" => typeof(DXVision.Watch),
            "ZX.ZXTerrainResourceType" => typeof(Tile), _ => throw new Exception(name)
        };
        public static FieldInfo F(string name) =>
            T(name.Split("::")[0]).GetField(name.Split("::")[1]);
        public static MethodInfo M(string name) => T(name.Split("::")[0]).GetMethod(name.Split("::")[1]);
    }
    class Command { public int ID { get; set; } }
    static class Hud
    {
        public static Level Current;
        public static Type LevelStateType => typeof(Level);
        public static object LevelState() => Current;
        public static PropertyInfo Cmd_ID => typeof(Command).GetProperty("ID");
        public static object CommandFromId(int id) => id == -1 ? null : new Command { ID = id };
    }
}

static class Program
{
    const int Cells = 65536;
    static readonly Level server = new(Cells), client = new(Cells);
    static readonly NativeColony sender = new(), receiver = new();
    static void Check(bool ok) { if (!ok) throw new Exception("Native colony test failed"); }
    static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        catch (EndOfStreamException) { return; }
        throw new Exception("Invalid data was accepted");
    }
    static byte[] Write(int tick)
    {
        server.Select();
        using var stream = new MemoryStream();
        sender.Write(new BinaryWriter(stream), tick);
        Check(stream.Length <= 120 * 1024);
        return stream.ToArray();
    }
    static void Read(byte[] data, int tick)
    {
        client.Select();
        using var reader = new BinaryReader(new MemoryStream(data));
        receiver.Read(reader, tick);
        Check(reader.BaseStream.Position == data.Length);
        Check(receiver.Digest == sender.Digest);
        Check(client.Map.int_4.SequenceEqual(server.Map.int_4) && client.int_0.SequenceEqual(server.int_0));
        Check(client.int_6 == server.int_6 && client.float_0 == server.float_0 && client.int_34 == server.int_34);
        Check(client.int_33 == server.int_33 && client.int_10 == server.int_10);
        Check(client.dictionary_2.OrderBy(p => p.Key).SequenceEqual(server.dictionary_2.OrderBy(p => p.Key)));
        Check(client.dictionary_7.OrderBy(p => p.Key).SequenceEqual(server.dictionary_7.OrderBy(p => p.Key)));
    }
    static void TestOpening()
    {
        var source = Directory.CreateDirectory("prepared");
        var world = Directory.CreateDirectory("world-0");
        var seat = Directory.CreateDirectory("seat");
        string Header(DirectoryInfo d) => Path.Combine(d.FullName, "header.txt");
        var original = "seed=BBAA\r\nnativepower=NPG1\r\nmap=中文\r\n";
        File.WriteAllText(Header(source), original);
        File.Copy(Header(source), Header(world));
        var host = new Level(1) { int_10=3467, int_33=1080, int_34=62, int_6=7 };
        var view = new Level(1) { int_10=3466, int_33=1082, int_34=64, int_6=94 };
        view.Select();
        Check(!NativeColony.RestoreOpening(source.FullName));
        void Unchanged() => Check(view.int_10==3466 && view.int_33==1082 && view.int_34==64 && view.int_6==94);
        Unchanged();
        host.Select();
        Reject(() => NativeColony.PublishOpening(source.FullName));
        NativeColony.PublishOpening(world.FullName);
        var expected = original + "nativeopening=1,3467,1080,62\r\n";
        Check(File.ReadAllText(Header(world)) == expected && File.ReadAllText(Header(source)) == original);
        Check(host.int_10==3467 && host.int_33==1080 && host.int_34==62 && host.int_6==7);
        File.Copy(Header(world), Header(seat));
        view.Select();
        foreach (string bad in new[] { "2,3467,1080,62", "1,3467,1080", "1,3467,1080,62,1",
            "1,3467,1080,2147483648", "1,3467,1080,-", "1,3467,1080,1.5", "1,3467,1080,+62",
            "1,3467,1080,62\nnativeopening=1,0,0,0", "" })
        {
            File.WriteAllText(Header(seat), original + "nativeopening=" + bad);
            Reject(() => NativeColony.RestoreOpening(seat.FullName));
            Unchanged();
        }
        File.WriteAllText(Header(seat), expected);
        for (int i=0; i<5; i++)
        {
            view.int_34 = 59 + i;
            view.int_33 = 1077 + i;
            Check(NativeColony.RestoreOpening(seat.FullName) && view.int_10==3467 &&
                  view.int_33==1080 && view.int_34==62 && view.int_6==94);
        }
        Check(File.ReadAllText(Header(seat)) == expected);
        host.Select();
        host.int_34 = -2;
        NativeColony.PublishOpening(world.FullName);
        Check(File.ReadAllText(Header(world)) == original + "nativeopening=1,3467,1080,-2\r\n");
        view.Select();
        Check(NativeColony.RestoreOpening(world.FullName) && view.int_34==-2 && view.int_6==94);
    }
    static void Main()
    {
        TestOpening();
        TestDecision();
        TestCells();
        TestGrid();
        TestMarkerConsumer();
        TestDenseVisibility();
        TestVisibilityRetries();
        TestVisibilitySwitches();
        client.int_6 = -999;
        server.int_40 = server.int_45 = 75;
        server.int_6 = 634;
        // A late five-seat save loaded with different export income and
        // wood production despite identical entity bindings. Tick zero must
        // overwrite each local value, including the differing private field.
        server.int_10 = 3467;
        server.int_33 = 1080;
        server.int_34 = 62;
        client.int_10 = 3466;
        client.int_33 = 1082;
        client.int_34 = 64;
        server.float_0 = 2.125f;
        server.dictionary_2[7] = 1;
        server.dictionary_2[2] = 3;
        server.dictionary_7[0x100000001UL] = 11;
        server.dictionary_7[1] = 2;
        server.Map.int_4[Cells - 1] = -16777216;
        server.int_0[0] = -16777216;
        byte[] first = Write(0);
        for (int i = 0; i < first.Length; i++)
            Reject(() => Read(first.Take(i).ToArray(), 0));
        foreach (int offset in new[] { 4, 5, 13, 21, 22, 29, 30, first.Length - 1 })
        {
            var bad = (byte[])first.Clone();
            bad[offset] ^= 0x80;
            Reject(() => Read(bad, 0));
            Check(client.int_6 == -999 && client.dictionary_2.Count == 0 && client.int_0[0] == 0);
        }
        client.Time = 1;
        Reject(() => Read(first, 0));
        Check(client.int_10 == 3466 && client.int_33 == 1082 && client.int_34 == 64);
        client.Time = 0;
        Read(first, 0);
        client.int_6 -= 30;
        client.int_33++;
        client.int_34++;
        client.dictionary_2.Remove(7);
        client.dictionary_7.Clear();
        receiver.AfterSceneChanges();
        Check(client.int_33 == 1080 && client.int_34 == 62);
        Check(client.int_6 == server.int_6 && client.dictionary_2[7] == 1 && client.dictionary_7[1] == 2);
        Check(receiver.Digest == sender.Digest);
        Reject(() => sender.AfterSceneChanges());
        Check(client.int_40 == 0 && client.int_45 == 0 && !client.ShowFullMap && client.Map.bool_1 && client.Map.bool_2);
        Check(!server.Map.bool_1 && !server.Map.bool_2);
        Reject(() => Read(first, 0));
        Reject(() => Write(2));
        byte[] quiet = Write(1);
        Check(quiet.Length < 64);
        client.Map.bool_1 = client.Map.bool_2 = false;
        client.int_6 = 12;
        client.int_33 = 1082;
        client.int_34 = 64;
        client.dictionary_2.Clear();
        client.dictionary_7.Clear();
        Read(quiet, 1);
        server.int_34 = -13;
        Check(!client.Map.bool_1 && !client.Map.bool_2);
        server.dictionary_2.Remove(7);
        server.dictionary_2[2] = 2;
        server.dictionary_7[1] = 4;
        server.Map.int_4 = new int[Cells];
        for (int tick = 2; tick < 100; tick++)
        {
            client.Time = server.Time = 33 * tick;
            server.int_6 += 3;
            server.Map.int_4[tick * 500] = -16777216;
            if (tick % 3 == 1) server.int_0[640 + tick] = -16777216;
            byte[] delta = Write(tick);
            Check(delta.Length < 128);
            if (tick == 2)
            {
                Reject(() => Read(delta, tick + 1));
                var broken = (byte[])delta.Clone();
                broken[broken.Length - 1] ^= 1;
                Reject(() => Read(broken, tick));
                Check(client.int_6 == 634 && client.dictionary_2[2] == 3);
            }
            Read(delta, tick);
        }
        server.dictionary_2[-1] = 1;
        Reject(() => Write(100));
        server.dictionary_2.Clear();
        server.dictionary_7[131] = 1;
        Reject(() => Write(100));
        server.dictionary_7.Remove(131);
        server.dictionary_7[1] = -2;
        Reject(() => Write(100));
        server.dictionary_7[1] = 17;
        server.float_0 = float.NaN;
        Reject(() => Write(100));
        server.float_0 = 0;
        server.Map.int_4 = new int[Cells + 1];
        Reject(() => Write(100));
        server.Map.int_4 = new int[Cells];
        Read(Write(100), 100);
        TestResultAndResume();
        TestScoreFallback();
        Console.WriteLine("Native colony, result, grid, vision, re-entry, isolation and frame budget passed");
    }
    // Completing the Silent Beholder can flip switches while the front
    // buffer and the saved exploration array stay byte-for-byte unchanged.
    static void TestVisibilitySwitches()
    {
        var source = new Level(51);
        var replica = new Level(51);
        var authority = new NativeColony();
        var receiver = new NativeColony();
        void Frame(long tick, bool full, bool shadow, bool fog, bool dirty, bool corrupt = false)
        {
            source.Select();
            source.bool_3 = full;
            source.Map.bool_4 = shadow;
            source.Map.bool_5 = fog;
            using var buffer = new MemoryStream();
            authority.Write(new BinaryWriter(buffer), tick);
            Check(!source.Map.bool_1 && !source.Map.bool_2 && source.ShowFullMap == full);
            replica.Select();
            replica.Map.bool_1 = replica.Map.bool_2 = false;
            var packet = buffer.ToArray();
            void Apply() => receiver.Read(new BinaryReader(new MemoryStream(packet)), tick);
            if (corrupt)
            {
                packet[22] ^= 1;
                Reject(Apply);
                packet[22] ^= 1;
                Check(!replica.ShowFullMap && replica.Map.ShadowEnabled && replica.Map.FogEnabled);
                Check(!replica.Map.bool_1 && !replica.Map.bool_2);
            }
            Apply();
            Check(replica.ShowFullMap == full && replica.Map.ShadowEnabled == shadow && replica.Map.FogEnabled == fog);
            Check(replica.Map.bool_1 == dirty && replica.Map.bool_2 == dirty && receiver.Digest == authority.Digest);
        }
        Frame(0, false, true, true, false);
        Frame(1, false, true, true, false);
        Frame(2, true, false, false, true, true);
        Frame(3, true, false, false, false);
        ulong baseline = receiver.Digest;
        // A returning player loads the original, still fogged save.
        authority = new NativeColony();
        receiver = new NativeColony();
        replica = new Level(51);
        Frame(3, true, false, false, true);
        Check(receiver.Digest == baseline);
        Frame(4, false, true, false, true);
        Frame(5, false, false, true, true);
        Frame(6, false, true, true, true);
        replica.bool_3 = true;
        replica.Map.bool_1 = replica.Map.bool_2 = false;
        receiver.AfterSceneChanges();
        Check(!replica.ShowFullMap && replica.Map.bool_1 && replica.Map.bool_2);
        replica.Map.bool_5 = false;
        Frame(7, false, true, true, true);
    }

    static void TestDenseVisibility()
    {
        const int n = 65539;
        var source = new Level(n);
        var mirror = new Level(n);
        var live = new NativeColony();
        var seat = new NativeColony();
        for (int i=0; i<n; i++)
        {
            source.Map.int_4[i] = i & 1;
            source.int_0[i] = ~source.Map.int_4[i];
        }
        for (int i=0; i<4096; i++) source.dictionary_2[i] = 1;
        for (ulong id=5000; id<6024; id++)
        {
            DXVision.DXProject.Current.EntityTemplates[id] = new DXVision.Template { ID=id };
            source.dictionary_7[id] = 1;
        }
        byte[] Send(NativeColony stream, int tick)
        {
            source.Select();
            using var buffer = new MemoryStream();
            stream.Write(new BinaryWriter(buffer), tick);
            return buffer.ToArray();
        }
        void Apply(byte[] data, int tick)
        {
            mirror.Select();
            using var reader = new BinaryReader(new MemoryStream(data));
            seat.Read(reader, tick);
            Check(reader.BaseStream.Position == data.Length && seat.Digest == live.Digest);
            Check(mirror.Map.int_4.SequenceEqual(source.Map.int_4) && mirror.int_0.SequenceEqual(source.int_0));
            Check(mirror.dictionary_2.Count == 4096 && mirror.dictionary_7.Count == 1024);
        }

        // Both layers at their exact worst case, with all 42 economy
        // fields and both tables full. The bound excludes the length word.
        const int limit = 43 + 42*4 + 4096*8 + 1024*12 + 2*n*6;
        var start = Send(live,0);
        Check(start.Length == limit+4 && BitConverter.ToInt32(start,0) == limit);
        const int finalLimit = limit + 1 + sizeof(int) + sizeof(float);
        try { Apply(BitConverter.GetBytes(finalLimit+1),0); Check(false); }
        catch (InvalidDataException e) { Check(e.Message.Contains("section size")); }
        Apply(start,0);
        for (int i=0; i<n; i++) { source.Map.int_4[i] ^= 1; source.int_0[i] ^= 1; }
        var delta = Send(live,1);
        Check(delta.Length > 120*1024 && delta.Length < start.Length);
        delta[delta.Length-1] ^= 1;
        Reject(() => Apply(delta,1));
        Check(mirror.Map.int_4[0] == 0 && mirror.int_0[0] == -1);
        delta[delta.Length-1] ^= 1;
        Apply(delta,1);

        // The cold checkpoint must have the same baseline as the active
        // publisher. A subsequent quiet delta must carry no old bytes.
        mirror = new Level(n);
        seat = new NativeColony();
        var cold = Send(new NativeColony(),1);
        Check(cold.Length == start.Length);
        Apply(cold,1);
        var quiet = Send(live,2);
        Check(quiet.Length < 64);
        Apply(quiet,2);
        // Keep the quiet/playing layout. Only the final section needs
        // room for the presence flag, score and exact single-precision factor.
        TABMP.ReplayClock.Native = true;
        source.EndStatus = Outcome.Won;
        GameState.Current = new GameState { LevelState = source, SurvivalModeParams = new Survival() };
        live = new NativeColony();
        seat = new NativeColony();
        var final = Send(live,3);
        Check(final.Length == finalLimit + 4 && BitConverter.ToInt32(final,0) == finalLimit);
        Apply(final,3);
        Check(NativeEnd.Confirmed("Won")?.Score == 16387);
        GameState.Current = null;
        TABMP.ReplayClock.Native = false;
        NativeEnd.Reset();
        for (ulong id=5000; id<6024; id++) DXVision.DXProject.Current.EntityTemplates.Remove(id);
    }

    static void TestVisibilityRetries()
    {
        const int length = 65539;
        var source = new Level(length);
        var mirror = new Level(length);
        var live = new NativeColony();
        var alternate = new NativeColony();
        var seat = new NativeColony();
        byte[] Send(NativeColony stream, int tick)
        {
            source.Select();
            using var buffer = new MemoryStream();
            stream.Write(new BinaryWriter(buffer), tick);
            return buffer.ToArray();
        }
        void Apply(byte[] packet, int tick)
        {
            mirror.Select();
            var front = mirror.Map.int_4;
            using var input = new BinaryReader(new MemoryStream(packet));
            seat.Read(input, tick);
            Check(input.BaseStream.Position == packet.Length && seat.Digest == live.Digest);
            Check(ReferenceEquals(mirror.Map.int_4, front) && ReferenceEquals(mirror.Map.int_5, mirror.int_0));
            Check(front.SequenceEqual(source.Map.int_4) && mirror.int_0.SequenceEqual(source.int_0));
        }

        for (int i=2; i<=45; i++) typeof(Level).GetField("int_"+i).SetValue(source, -i);
        source.float_0 = BitConverter.Int32BitsToSingle(int.MinValue);
        for (int t=0; t<=1; t++)
        {
            source.Map.int_4[511+t] = int.MinValue;
            source.int_0[length-1-t] = int.MaxValue;
            var packet = Send(live,t);
            Check(packet.SequenceEqual(Send(alternate,t)));
            Apply(packet,t);
        }
        for (int i=2; i<=45; i++)
            Check((int)typeof(Level).GetField("int_"+i).GetValue(mirror) ==
                (i==9 || i==40 || i==45 ? 0 : -i));
        Check(BitConverter.SingleToInt32Bits(mirror.float_0) == int.MinValue);
        mirror.float_0 = 0;
        seat.AfterSceneChanges();
        Check(BitConverter.SingleToInt32Bits(mirror.float_0) == int.MinValue);

        // Leave uncommitted changes in both candidate layers at addresses
        // that the successful retry never mentions, even in its dirty blocks.
        ulong previous = live.Digest;
        source.int_0[4200] = source.Map.int_4[4300] = 17;
        var invalid = Send(alternate,2);
        invalid[invalid.Length-1] ^= 1;
        mirror.Map.bool_1 = mirror.Map.bool_2 = false;
        Reject(()=>Apply(invalid,2));
        source.Select();
        using var failed = new BinaryWriter(new MemoryStream(new byte[8]));
        Reject(()=>live.Write(failed,2));
        Check(live.Digest==previous && seat.Digest==previous);
        Check(!mirror.Map.bool_1 && !mirror.Map.bool_2 && mirror.int_0[4200]==0 && mirror.Map.int_4[4300]==0);
        source.int_0[4200] = source.Map.int_4[4300] = 0;
        for (int t=2; t<15; t++)
        {
            if (t==4) Array.Fill(source.int_0,-1,1000,length/3);
            if (t==6) for (int i=0; i<1200; i++) source.Map.int_4[32*i] = 19;
            if (t==8) source.Map.int_4 = (int[])source.Map.int_4.Clone();
            if (t==10) mirror.Map.int_4 = new int[length];
            source.Map.int_4[33+t] = 3;
            source.int_0[510+t] = source.int_0[527+t] = t;
            mirror.int_0[length-3] = -5;
            Apply(Send(live,t),t);
            var full = new NativeColony();
            Send(full,t);
            Check(full.Digest == live.Digest);
        }
        mirror.Map.bool_1 = mirror.Map.bool_2 = false;
        Apply(Send(live,15),15);
        Check(!mirror.Map.bool_1 && !mirror.Map.bool_2);
        mirror.Map.int_4[0] = 91;
        Apply(Send(live,16),16);
        Check(mirror.Map.bool_1 && mirror.Map.bool_2);
    }
    static void TestMarkerConsumer()
    {
        server.Select();
        DXVision.DXWorldGrid.Grid = new uint[16,16];
        var map = server.Map;
        var colors = map.int_3;
        var original = (int[])colors.Clone();
        int prior = map.Uploads;
        foreach (var mode in new[] { "non-native", "headless-seat", "headless-benchmark", "disabled", "enabled" })
        {
            TABMP.ReplayClock.Native = mode != "non-native";
            TABMP.ReplayClock.NativeSeat = mode == "headless-seat";
            Environment.SetEnvironmentVariable("TABMP_ENGINE_PROBE",
                mode == "headless-benchmark" ? mode : "headless-authority");
            Environment.SetEnvironmentVariable("TABMP_NATIVE_MINIMAP", mode == "disabled" ? "0" : null);
            var grid = new NativeGrid();
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            map.bool_0 = true;
            grid.Write(writer, 0);
            ulong digest = grid.Digest;
            grid.WriteFull(writer, 0);
            Check(map.bool_0 && map.Uploads == prior);
            grid.Published(0);
            bool consumes = mode == "enabled" || mode == "headless-benchmark";
            if (consumes) prior++;
            Check(map.bool_0 == !consumes && map.Uploads == prior);
            map.bool_0 = true;
            grid.Published(0);
            Check(map.bool_0 && map.Uploads == prior);
            Reject(() => grid.Published(1));
            map.bool_0 = false;
            grid.Write(writer, 1);
            grid.Published(1);
            Check(map.Uploads == prior && grid.Digest == digest);
            Check(ReferenceEquals(colors,map.int_3) && colors.SequenceEqual(original));
        }
        TABMP.ReplayClock.Native = TABMP.ReplayClock.NativeSeat = false;
        Environment.SetEnvironmentVariable("TABMP_ENGINE_PROBE", null);
    }
    static void TestDecision()
    {
        NativeEnd.Install(new Harmony());
        var patch = typeof(NativeEnd).GetMethod("AfterDecision", BindingFlags.NonPublic | BindingFlags.Static);
        foreach (bool guarded in new[] { false, true })
        foreach (bool won in new[] { true, false })
        {
            var level = new Level(8);
            var method = new DynamicMethod("End", typeof(void), new Type[] { typeof(Level), typeof(bool) }, true);
            var il = method.GetILGenerator();
            var lost = il.DefineLabel();
            var ops = new List<CodeInstruction> {
                new(OpCodes.Ldarg_1),
                new(OpCodes.Brfalse, lost),
                new(OpCodes.Ldarg_0),
                new(OpCodes.Ldc_I4, (int)Outcome.Won),
                new(OpCodes.Call, typeof(Level).GetMethod("set_EndStatus")),
                new(OpCodes.Ldarg_0),
                new(OpCodes.Call, typeof(Level).GetMethod("DeleteSave")),
                new(OpCodes.Ldarg_0),
                new(OpCodes.Ldc_I4, (int)Outcome.Lost),
                new(OpCodes.Call, typeof(Level).GetMethod("set_EndStatus")),
                new(OpCodes.Ldarg_0),
                new(OpCodes.Call, typeof(Level).GetMethod("DeleteSave"))
            };
            ops[7].labels.Add(lost);
            if (guarded)
            {
                ops[0].blocks.Add(new ExceptionBlock { blockType = ExceptionBlockType.BeginExceptionBlock });
                var start = new CodeInstruction(OpCodes.Ldarg_0);
                start.blocks.Add(new ExceptionBlock { blockType = ExceptionBlockType.BeginFinallyBlock });
                ops.Add(start);
                var release = new CodeInstruction(OpCodes.Call, typeof(Level).GetMethod("AfterLock"));
                release.blocks.Add(new ExceptionBlock { blockType = ExceptionBlockType.EndExceptionBlock });
                ops.Add(release);
            }
            ops.Add(new CodeInstruction(OpCodes.Ret));
            var transformed = (IEnumerable<CodeInstruction>)patch.Invoke(null, new object[] { ops, il });
            foreach (var op in transformed)
            {
                foreach (var block in op.blocks)
                {
                    if (block.blockType == ExceptionBlockType.BeginExceptionBlock) il.BeginExceptionBlock();
                    if (block.blockType == ExceptionBlockType.BeginFinallyBlock) il.BeginFinallyBlock();
                }
                foreach (var label in op.labels) il.MarkLabel(label);
                if (op.operand is MethodInfo m) il.Emit(op.opcode, m);
                else if (op.operand is int n) il.Emit(op.opcode, n);
                else if (op.operand is Label dest) il.Emit(op.opcode, dest);
                else il.Emit(op.opcode);
                foreach (var block in op.blocks)
                    if (block.blockType == ExceptionBlockType.EndExceptionBlock) il.EndExceptionBlock();
            }
            var run = (Action<Level,bool>)method.CreateDelegate(typeof(Action<Level,bool>));
            EndGame.Active=false;
            run(level, won);
            Check(EndGame.Active && NativeEnd.Capture(level) == (won ? 1 : 2));
            Check(level.Cleanups == (guarded ? 1 : 0));
            level.EndStatus = won ? Outcome.Lost : Outcome.Won;
            Reject(() => NativeEnd.Capture(level));
            NativeEnd.Reset();
            EndGame.Active=false;
        }
    }
    static void TestCells()
    {
        foreach (int length in new[] { 1, 7, 8, 9, 23, 511, 512, 513, 1213 })
        {
            int[] a = new int[length], b = new int[length];
            var incremental = new NativeCells.Blocks(length);
            incremental.Begin();
            incremental.Change(0, length);
            incremental.Hash(a);
            incremental.Commit();
            for (int index = 0; index < length; index++)
            {
                b[index] = index % 2 == 0 ? int.MinValue : int.MaxValue;
                Check(NativeCells.FirstChange(a, b, 0) == index);
                Check(NativeCells.FirstChange(a, b, Math.Max(0, index - 13)) == index);
                Check(NativeCells.FirstChange(a, b, index + 1) == length);
                var all = new NativeCells.Blocks(length);
                all.Change(0, length);
                incremental.Begin();
                incremental.Change(index, 1);
                Check(incremental.Hash(b) == all.Hash(b));
                incremental.Commit();
                a[index] = b[index];
            }
            Check(NativeCells.FirstChange(a, b, 0) == length);
            Reject(() => NativeCells.FirstChange(a, b, -1));
            Reject(() => NativeCells.FirstChange(a, new int[length + 1], 0));
        }
    }
    static void TestResultAndResume()
    {
        TABMP.ReplayClock.Native = true;
        var score = new Survival();
        Survival.Calls = 0;
        GameState.Current = new GameState { LevelState = server, SurvivalModeParams = score };
        int reads = GameState.Reads;
        NativeEnd.Show(receiver.Result);
        Check(receiver.Result == null && System.Windows.Forms.MessageBox.Calls == 0);
        Reject(() => NativeEnd.Result(3));
        server.zxlevelEndStatusType_0 = (Outcome)42;
        Reject(() => Write(101));
        server.zxlevelEndStatusType_0 = Outcome.Playing;
        var resumed = new NativeColony();
        using var stream = new MemoryStream();
        server.Select();
        new NativeColony().Write(new BinaryWriter(stream), 100);
        client.Select();
        stream.Position = 0;
        resumed.Read(new BinaryReader(stream), 100);
        Check(resumed.Digest == sender.Digest && resumed.Result == null && GameState.Reads == reads);
        server.int_39 = 853;
        server.zxlevelEndStatusType_0 = Outcome.Won;
        var won = Write(101);
        // Section length, version, tick, previous digest and outcome.
        const int flag = 4 + 1 + 8 + 8 + 1;
        Check(won[flag] == 1 && BitConverter.ToInt32(won,flag+1) == 16387 &&
            BitConverter.ToSingle(won,flag+5) == 2.625f && Survival.Calls == 1 && !score.Normalized);
        TABMP.ReplayClock.NativeSeat = true;
        reads = GameState.Reads;
        score.WinScore = 17;
        score.Factor = 0;
        ulong baseline = receiver.Digest;
        int kills = client.int_39;
        void Damaged(int offset, byte[] value)
        {
            var bad = won.ToArray();
            value.CopyTo(bad,offset);
            Reject(() => Read(bad,101));
            Check(receiver.Digest == baseline && receiver.Result == null && client.int_39 == kills &&
                  NativeEnd.Confirmed("Won") == null);
        }
        Damaged(flag, new byte[] { 2 });
        // Both replacements are legal values. Only the colony digest can
        // distinguish them from the originals in this isolated section.
        Damaged(flag+1, BitConverter.GetBytes(16388));
        Damaged(flag+5, BitConverter.GetBytes(2.75f));
        // Drop the optional tuple and fix the outer size. The report is
        // structurally valid but no longer describes the signed-off result.
        var stripped = won.Take(flag+1).Concat(won.Skip(flag+9)).ToArray();
        stripped[flag] = 0;
        BitConverter.GetBytes(stripped.Length-4).CopyTo(stripped,0);
        Reject(() => Read(stripped,101));
        foreach (float invalid in new[] { -1f, float.NaN, float.PositiveInfinity, float.NegativeInfinity })
            Damaged(flag+5, BitConverter.GetBytes(invalid));
        Read(won, 101);
        var live = NativeEnd.Confirmed("Won");
        Check(live?.Score == 16387 && live.Factor == 2.625f && NativeEnd.Confirmed("Lost") == null);
        NativeEnd.Reset();
        resumed.Read(new BinaryReader(new MemoryStream(won)), 101);
        var restored = NativeEnd.Confirmed("Won");
        Check(restored?.Score == live.Score && restored.Factor == live.Factor && restored.InfectedKilled == "853" &&
            GameState.Reads == reads && Survival.Calls == 1);
        Check(receiver.Result == "Won" && resumed.Result == "Won" && resumed.Digest == sender.Digest);
        Reject(() => Write(102));
        Reject(() => Read(won, 102));
        Check(client.zxlevelEndStatusType_0 == Outcome.Playing);
        client.int_39 = 0;
        Reject(() => NativeEnd.Show("Lost"));
        NativeEnd.Show(receiver.Result);
        NativeEnd.Show(receiver.Result);
        Check(System.Windows.Forms.MessageBox.Calls == 1 &&
            System.Windows.Forms.MessageBox.Caption.Contains("胜利") &&
            System.Windows.Forms.MessageBox.Body.Contains("853") &&
            System.Windows.Forms.MessageBox.Body.Contains(16387.ToString("N0")) &&
            System.Windows.Forms.MessageBox.Body.Contains(2.625f.ToString("0.##%")));
        TABMP.ReplayClock.NativeSeat = false;
        score.Factor = .375f;
        server.zxlevelEndStatusType_0 = Outcome.Lost;
        var lost = new NativeColony();
        server.Select();
        stream.Position = 0;
        new NativeColony().Write(new BinaryWriter(stream), 758);
        Check(Survival.Calls == 2 && !score.Normalized);
        reads = GameState.Reads;
        TABMP.ReplayClock.NativeSeat = true;
        GameState.Current = null;
        client.Select();
        stream.Position = 0;
        lost.Read(new BinaryReader(stream), 758);
        Check(lost.Result == "Lost" && client.zxlevelEndStatusType_0 == Outcome.Playing);
        var defeat = NativeEnd.Confirmed("Lost");
        Check(defeat?.Score == 137 && defeat.Factor == .375f && GameState.Reads == reads && Survival.Calls == 2);
        TABMP.ReplayClock.TestSeat = true;
        NativeEnd.Show(lost.Result);
        Check(System.Windows.Forms.MessageBox.Calls == 1);
        TABMP.ReplayClock.TestSeat = false;
        NativeEnd.Show(lost.Result);
        Check(System.Windows.Forms.MessageBox.Calls == 2 && System.Windows.Forms.MessageBox.Caption.Contains("失败"));
        TABMP.ReplayClock.Native = TABMP.ReplayClock.NativeSeat = false;
    }
    static void TestScoreFallback()
    {
        var source = new Level(8) { int_39 = 456, EndStatus = Outcome.Won };
        Reject(() => NativeEnd.Remember("Won", source, 123, null));
        Reject(() => NativeEnd.Remember("Won", source, null, .75f));
        GameState State(Survival scoring) => new GameState { LevelState = source, SurvivalModeParams = scoring };
        void Trial(GameState state, bool zero = false)
        {
            TABMP.ReplayClock.NativeSeat = false;
            GameState.Current = state;
            source.Select();
            using var stream = new MemoryStream();
            var authority = new NativeColony();
            authority.Write(new BinaryWriter(stream), 1000);
            Check(stream.ToArray()[22] == (zero ? 1 : 0) && state?.SurvivalModeParams?.Normalized != true);
            // A seat always has its own usable game state. It must never
            // consult that state even when the authority omitted the score.
            TABMP.ReplayClock.NativeSeat = true;
            int before = GameState.Reads, calculations = Survival.Calls;
            var replica = new Level(8);
            replica.Select();
            var local = new Survival();
            GameState.Current = new GameState { LevelState = replica, SurvivalModeParams = local };
            var seat = new NativeColony();
            stream.Position = 0;
            seat.Read(new BinaryReader(stream), 1000);
            var report = NativeEnd.Confirmed("Won");
            Check(authority.Digest == seat.Digest && stream.Position == stream.Length &&
                seat.Result == "Won" && replica.zxlevelEndStatusType_0 == Outcome.Playing &&
                report != null && report.InfectedKilled == "456" && before == GameState.Reads &&
                calculations == Survival.Calls && !local.Normalized);
            Check(zero ? report.Score == 0 && report.Factor == 0f : report.Score == null && report.Factor == null);
            Check(report.Text.Contains("得分") == zero && report.Text.Contains("倍率") == zero);
        }
        TABMP.ReplayClock.Native = true;
        Trial(State(new Survival { Factor = 0, WinScore = 0 }), zero:true);
        Trial(null);
        Trial(State(null));
        int prior = Survival.Calls;
        Trial(new GameState { LevelState = new Level(8), SurvivalModeParams = new Survival() });
        Check(prior == Survival.Calls);
        Trial(State(new Survival { BrokenFactor = true }));
        Trial(State(new Survival { BrokenScore = true }));
        foreach (float invalid in new[] { -1f, float.NaN, float.PositiveInfinity, float.NegativeInfinity })
            Trial(State(new Survival { Factor = invalid }));
        NativeEnd.Reset();
        GameState.Current = null;
        TABMP.ReplayClock.Native = TABMP.ReplayClock.NativeSeat = false;
    }
    static void TestGrid()
    {
        server.Select();
        uint[,] authority = DXVision.DXWorldGrid.Grid = new uint[16, 16];
        authority[12, 8] = 0xC0;
        var send = new NativeGrid();
        client.Select();
        uint[,] replica = DXVision.DXWorldGrid.Grid = (uint[,])authority.Clone();
        uint[,] grid = client.Map.uint_0;
        grid[12, 12] = 4;
        var receive = new NativeGrid();
        Resources.class53_0.zxterrainResourceType_0[0, 0] = Tile.Grass;
        var wrong = new NativeGrid();
        Resources.class53_0.zxterrainResourceType_0[0, 0] = Tile.Sea;
        byte[] Snapshot(int tick)
        {
            server.Select();
            DXVision.DXWorldGrid.Grid = authority;
            using var stream = new MemoryStream();
            send.Write(new BinaryWriter(stream), tick);
            return stream.ToArray();
        }
        byte[] Full(int tick)
        {
            using var stream = new MemoryStream();
            send.WriteFull(new BinaryWriter(stream), tick);
            return stream.ToArray();
        }
        void Apply(byte[] data, int tick, NativeGrid stream)
        {
            client.Select();
            DXVision.DXWorldGrid.Grid = replica;
            using var input = new BinaryReader(new MemoryStream(data));
            stream.Read(input, tick);
            Check(input.BaseStream.Position == data.Length && send.Digest == stream.Digest);
            Check(ReferenceEquals(grid, client.Map.uint_0) && !server.Map.bool_3);
            Check(grid.Cast<uint>().SequenceEqual(server.Map.uint_0.Cast<uint>()));
            Check(replica.Cast<uint>().SequenceEqual(authority.Cast<uint>()));
            Check(client.Map.int_3.SequenceEqual(server.Map.int_3) && !server.Map.bool_0);
        }
        var game = DXVision.DXGame.Current;
        Reject(() => Full(0));
        server.Map.int_3[31] = -65536;
        server.Map.uint_0[7, 5] = 2;
        server.Map.uint_1 = 8;
        authority[3, 8] = 0xFFFFFFFF;
        var first = Snapshot(0);
        Reject(() => Apply(first, 0, wrong));
        for (int i = 0; i < first.Length; i++) Reject(() => Apply(first.Take(i).ToArray(), 0, receive));
        var corrupt = (byte[])first.Clone();
        corrupt[corrupt.Length - 1] ^= 1;
        Reject(() => Apply(corrupt, 0, receive));
        Check(grid[12, 12] == 4 && grid[7, 5] == 0 && !client.Map.bool_3 && replica[3, 8] == 0);
        Check(game.Good.Refresh == 0 && !client.Map.bool_0 && client.Map.int_3[31] == 0);
        Apply(first, 0, receive);
        Check(game.Good.Start == 1 && game.Good.Refresh == 1 && client.Map.bool_0);
        Check(client.Map.bool_3 && client.Map.uint_1 == 8 && replica[12, 8] == 0xC0);
        client.Map.bool_0 = false;
        client.Map.bool_3 = false;
        var quiet = Snapshot(1);
        Check(quiet.Length == 40);
        replica[7, 13] = 100;
        Apply(quiet, 1, receive);
        Check(!client.Map.bool_3 && !client.Map.bool_0 && game.Good.Start == 1 && game.Good.Refresh == 2);
        server.Map.int_3 = new int[Cells];
        server.Map.int_3[4237] = 0xFFFF;
        for (int i = 0; i < 16; i++)
            for (int j = 0; j < 16; j++) { server.Map.uint_0[i, j] = 2; authority[i, j] = 3; }
        var dense = Snapshot(2);
        Apply(dense, 2, receive);
        Check(client.Map.bool_3 && client.Map.bool_0 && game.Dead.Refresh == 0);
        Reject(() => Full(1));
        byte[] resume = Full(2);
        server.Map.uint_0[0, 1] = 7;
        Check(resume.SequenceEqual(Full(2)));
        server.Map.uint_0[0, 1] = 2;
        replica[5, 5] = 0;
        var rejoin = new NativeGrid();
        Reject(() => Apply(resume, 2, receive));
        Reject(() => Apply(resume, 2, wrong));
        Reject(() => Apply(resume, 33, rejoin));
        Reject(() => Apply(resume.Take(resume.Length - 1).ToArray(), 2, rejoin));
        Check(replica[5, 5] == 0);
        Apply(resume, 2, rejoin);
        TABMP.Sim.GridSync.ResourcesFrozen = false;
        Reject(() => Snapshot(3));
        TABMP.Sim.GridSync.ResourcesFrozen = true;
        server.Map.uint_0[0, 1] = uint.MaxValue;
        Reject(() => Snapshot(3));
        server.Map.uint_0[0, 1] = 0;
        var next = Snapshot(3);
        Check(next.Length == 48);
        Apply(next, 3, receive);
        Apply(next, 3, rejoin);
        Check(game.Good.Start == 2 && game.Good.Refresh == 6 && game.Dead.Start == 0);
        server.Select();
        DXVision.DXWorldGrid.Grid = authority;
        using var cold = new MemoryStream();
        new NativeGrid().Write(new BinaryWriter(cold), 3);
        Check(cold.ToArray().SequenceEqual(Full(3)));
        Extension.Current.HideEnemiesIfNotWatched = false;
        Apply(Snapshot(4), 4, receive);
        Check(game.Good.Refresh == 6);
    }
}
'''.replace('NUMBERS', ', '.join(f'int_{i}' for i in range(2, 46)))
