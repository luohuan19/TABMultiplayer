"""Native mayor result, history replay and parameter isolation without a game install."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class NativeMayorTests(TestCase):
    def test_preview_exit_uses_the_existing_hud_methods(self):
        mod = Path(__file__).resolve().parents[2] / "mod/TABMP.LS2"
        names = (mod / "TABMP.namemap.tsv").read_text(encoding="utf-8-sig").splitlines()
        for method in ("method_59", "method_56"):
            self.assertIn(f"S\tClass54::{method}\t", names)

    @skipUnless(shutil.which("dotnet"), "Requires a .NET SDK")
    def test_native_mayors(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            for name in ("NativeMayors.cs", "NativeSlot.cs"):
                shutil.copyfile(Path(__file__).with_name(name), root / name)
            (root / "Program.cs").write_text(HARNESS)
            (root / "Tests.csproj").write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(["dotnet", "run", "--configuration", "Release"], cwd=root, check=True, timeout=90)


PARTICIPANTS = Path(__file__).with_name("NativeParticipants.cs").read_text(encoding="utf-8")
PAUSE = PARTICIPANTS[PARTICIPANTS.index("void NativePause("):PARTICIPANTS.index("void ReceiveNativePing(")]


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DXVision;
using TABMP.Game;
using TABMP.MP;
using TABMP.Sim;
using TABMP;

namespace DXVision
{
    class DXEntityTemplate { public ulong ID; }
    class DXGame
    {
        internal static DXGame Current => throw new Exception("No tower lookup for previews");
        internal DXGame GetEntityByID(ulong id) => this;
        internal bool Disposed => false;
    }
    class DXProject
    {
        public static readonly DXProject Current = new();
        public Dictionary<ulong, object> EntityTemplates = new() { [8] = new(), [9] = new() };
        public object ImageGalleryFromID(ulong id) => id == 1 || id == 2 ? new object() : null;
    }
}
namespace TABMP
{
    static class ReplayClock { public static bool NativeSeat, Benchmark; }
}
namespace TABMP.Sim
{
    static class SimContext
    {
        public static bool InSim, Visual;
        public static void EnterVisual() { Visual = true; }
        public static void ExitVisual() { Visual = false; }
    }
    static class Driver { public static bool InTick; }
}
namespace TABMP.Game
{
    static class Log { public static void Info(string text) {} }
    static class G
    {
        public const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        public static Type T(string name) => name switch
        {
            "ZX.ZXLevelState" => typeof(Level),
            "ZX.ZXLevelState+MayorState" => typeof(History),
            "ZX.ZXMayor" => typeof(Mayor),
            "ZX.GUI.ZXWindow" => typeof(Window),
            "Class39+<>c__DisplayClass208_0" => typeof(Closure),
            "ZX.ZXDefaultParams" => typeof(Parameters),
            "Class54" => typeof(Screen),
            "ZX.Commands.EntityBonusCreation" => typeof(Bonus),
            "ZX.Commands.ExtractFromUnitHolderSlot" => typeof(Extract),
            "ZX.Commands.ContractMercenary" => typeof(Hire),
            _ => throw new Exception(name)
        };
        public static FieldInfo F(string spec) => T(spec.Split("::")[0]).GetField(spec.Split("::")[1], All);
        public static MethodInfo M(string spec) => T(spec.Split("::")[0]).GetMethod(spec.Split("::")[1], All);
    }
    static class Hud
    {
        internal static Level State;
        internal static object LevelState() => State;
        internal static Screen Active;
        internal static Screen Current() => ReplayClock.NativeSeat && SimContext.Visual && !SimContext.InSim
            ? Active : throw new Exception("Preview accessed outside seat display");
        internal static FieldInfo F_Command = typeof(Screen).GetField("Command");
        internal static int SlotOf(object command) => throw new Exception("Unexpected extraction");
    }
    class Screen
    {
        public object Command;
        public string Actions = "";
        public void method_59() { Actions += "exit"; Command = null; }
        public void method_56() { Actions += " refresh"; }
    }
    class Extract {}
    class Hire {}
    class Bonus
    {
        internal int Slot;
        internal Action Changed;
        public DXEntityTemplate EntityTemplate
        {
            get
            {
                ulong key = Hud.State.dictionary_3.Keys.ElementAt(Slot);
                Changed?.Invoke();
                return new DXEntityTemplate { ID = key };
            }
        }
    }
    class Level
    {
        public List<History> list_5 = new() { new History { ID = "seed", Day = 3 } };
        public List<ulong> list_4 = new() { 1 };
        public Dictionary<ulong, int> dictionary_3 = new() { [8] = 2 };
        public bool bool_2;
        public int Grants;
    }
    struct History { public string ID { get; set; } public int Day { get; set; } }
    class Mayor
    {
        public static Dictionary<string, Mayor> dictionary_0 = new() {
            ["seed"] = new("seed"), ["left"] = new("left"), ["east"] = new("east") };
        public string ID;
        public List<string> list_1 = new();
        public Mayor(string id) { ID = id; list_1.Add(id); }
        public void method_1(Level level) { level.Grants++; }
    }
    class Window
    {
        public int Closed;
        public bool FailClose;
        public void method_15(Action callback)
        {
            if (callback != null || !SimContext.Visual) throw new Exception("Not a visual close");
            Session.GamePause(false);
            if (FailClose) throw new InvalidOperationException("Close failed");
            Closed++;
        }
    }
    class Closure
    {
        public Window zxwindow_0 = new();
        public Mayor male = Mayor.dictionary_0["left"], female = Mayor.dictionary_0["east"];
        public void method_2(Mayor mayor) => mayor.method_1(Hud.State);
    }
    static class Parameters
    {
        public static List<string> Seen = new();
        public static bool Throw;
        public static void smethod_5(IEnumerable<string> mods)
        {
            if (!SimContext.Visual || !NativeMayors.ParametersOnly) throw new Exception("Live entities exposed");
            if (Throw) throw new Exception("Injected error");
            Seen.AddRange(mods);
        }
    }
}
namespace TABMP.MP
{
    static class NativeDispatch { internal const string SlotChanged = "slot changed"; }
    static class NativePacket
    {
        internal const uint BonusSlot = 1, GarrisonSlot = 2, MercenarySlot = 3;
        internal static byte[] WithSlot(byte[] data, uint tag, ulong id) => BitConverter.GetBytes(id);
    }
    class HudSnapshot { internal ulong[] Selection; internal ulong SlotId; internal uint SlotTag; }
    static class NativeGarrison { internal static ulong Occupant(DXGame tower, int slot) => throw new Exception(); }
    static class EndGame { internal static bool Active; }
    class Session
    {
        internal static bool LockstepRunning = true;
        internal static readonly List<bool> Requests = new();
        static readonly Session client = new();
        internal static Session Instance => client;
        internal int Notices;
        internal static void GamePause(bool paused) => client.NativePause(paused);
        class Connection
        {
            internal string Failure => null;
            internal long EndedAt => 0;
            internal bool Pause(bool paused) { Requests.Add(paused); return true; }
        }
        readonly Connection seat = new();
        // A pause can leave this cursor unchanged indefinitely.
        readonly long checkedTick = 1;
        internal void ShowNotice(string message, int ms)
        {
            if (message != NativeDispatch.SlotChanged || !SimContext.Visual) throw new Exception(message);
            Notices++;
        }
        /* pause */
    }
    static class ColonyParams { private static int _transpiled = 2; }
    public static partial class Mayors
    {
        static FieldInfo _male = typeof(Closure).GetField("male"), _female = typeof(Closure).GetField("female");
        static object _latest;
        static bool _roundOpen;
        static int _round;
        static long _suppressPauseUntil;
        public static int RoomRound => _roundOpen && _latest != null ? _round : 0;
        internal static Window Open()
        {
            _round++; _roundOpen = true;
            Session.GamePause(true); // ShowPrefix has run, the closure constructor has not.
            var c = new Closure();
            _latest = c;
            return c.zxwindow_0;
        }
        static string ValidateDecision(byte[] data)
        {
            if (data.Length != 1 || data[0] > 1 || RoomRound < 1) throw new InvalidDataException();
            return data[0] == 0 ? "left" : "east";
        }
        static string Id(object obj) => ((Mayor)obj).ID;
    }
}
class Tests
{
    static readonly Level server = new();
    static Level client = new();
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
    static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        catch (EndOfStreamException) { return; }
        throw new Exception("Invalid mayor packet accepted");
    }
    static NativeMayors Start(bool seat)
    {
        ReplayClock.NativeSeat = seat;
        Hud.State = seat ? client : server;
        return new NativeMayors();
    }
    static byte[] Write(NativeMayors sender, int tick)
    {
        ReplayClock.NativeSeat = false;
        Hud.State = server;
        using var stream = new MemoryStream();
        sender.Write(new BinaryWriter(stream),tick);
        return stream.ToArray();
    }
    static void Read(NativeMayors target,int tick,byte[] bytes)
    {
        ReplayClock.NativeSeat = true;
        Hud.State = client;
        using var input = new BinaryReader(new MemoryStream(bytes));
        target.Read(input,tick);
        Check(input.BaseStream.Position == bytes.Length, "Unread data");
    }
    static void TestPreview(NativeMayors source, NativeMayors target)
    {
        var bonus = new Bonus();
        var hud = Hud.Active = new Screen { Command = bonus };
        server.dictionary_3[8] = 1;
        Read(target,3,Write(source,3));
        Check(hud.Command == bonus && hud.Actions == "", "Quantity update ended targeting");

        // Another player uses A while this player is aiming it, before
        // their map click. The same object now resolves to B.
        server.dictionary_3.Remove(8);
        server.dictionary_3[9] = 3;
        var update = Write(source,4);
        Reject(() => Read(target,4,update[..^1]));
        Check(hud.Command == bonus && hud.Actions == "", "Invalid frame changed targeting");
        Read(target,4,update);
        Check(client.dictionary_3.SequenceEqual(server.dictionary_3) && bonus.EntityTemplate.ID == 9,
            "Reward consumption");
        Check(hud.Command == null && hud.Actions == "exit refresh" && Session.Instance.Notices == 1,
            "A changed to B without ending the old preview");
        hud.Command = bonus;
        byte[] data = null;
        Check(NativeSlot.Bind(hud.Command, new HudSnapshot(), ref data) && BitConverter.ToUInt64(data) == 9,
            "Fresh selection of B blocked");

        hud.Actions = "";
        server.dictionary_3.Clear();
        Read(target,5,Write(source,5));
        Check(hud.Command == null && hud.Actions == "exit refresh" && Session.Instance.Notices == 2,
            "Removed bonus left active");
        var other = hud.Command = new Extract();
        server.dictionary_3[9] = 3;
        Read(target,6,Write(source,6));
        Check(hud.Command == other && Session.Instance.Notices == 2, "Non-bonus command interrupted");

        // Simulate the HUD changing commands during the template lookup.
        // The replacement selection must never be cleared by an old preview.
        hud.Command = bonus;
        bonus.Changed = () => { if (Hud.State.dictionary_3.ContainsKey(8)) hud.Command = other; };
        server.dictionary_3.Clear();
        server.dictionary_3[8] = 2;
        Read(target,7,Write(source,7));
        Check(hud.Command == other && Session.Instance.Notices == 2, "Fresh command cancelled");
        Hud.Active = null;
        server.dictionary_3.Clear();
        server.dictionary_3[9] = 3;
        Read(target,8,Write(source,8));
    }
    static void Main()
    {
        var source = Start(false);
        var target = Start(true);
        var baseline = Write(source,0);
        Reject(() => Read(target,0,new byte[] { 0 }));
        Read(target,0,baseline);
        Check(Parameters.Seen.Count == 0,"Seed modifiers repeated");
        server.bool_2 = true;
        var busy = Write(source,1);
        Check(busy.Length == 1, "Unchanged history resent");
        Read(target,1,busy);
        Check(client.bool_2,"Election pending");
        var window = Mayors.Open();
        Session.GamePause(true);
        Reject(() => Mayors.NativeDecision(new byte[] { 2 },2));
        Check(Mayors.NativeDecision(new byte[] { 1 },2) == "east","Wrong winner");
        Reject(() => Mayors.NativeDecision(new byte[] { 1 },2));
        server.bool_2 = false;
        server.list_5.Add(new History { ID="east", Day=9 });
        server.list_4.Add(2);
        server.dictionary_3[9] = 4;
        var result = Write(source,2);
        for (int i=0; i<result.Length; i++) Reject(() => Read(target,2,result.Take(i).ToArray()));
        var wrong = result.ToArray();
        int offset = wrong.AsSpan().IndexOf("east"u8);
        "left"u8.CopyTo(wrong.AsSpan(offset));
        Reject(() => Read(target,2,wrong));
        wrong[offset] = 255;
        Reject(() => Read(target,2,wrong));
        wrong = result.ToArray();
        wrong[wrong.Length-12] = 8; // duplicate template
        Reject(() => Read(target,2,wrong));
        var guards = typeof(ColonyParams).GetField("_transpiled", G.All);
        guards.SetValue(null, 1);
        Reject(() => Read(target,2,result));
        guards.SetValue(null, 2);
        Check(window.Closed == 0 && client.list_5.Count == 1 && client.Grants == 0, "Partial mutation");
        Read(target,2,result);
        Reject(() => Read(target,2,result));
        Check(window.Closed == 1 && Mayors.RoomRound == 0 && client.Grants == 0 && !client.bool_2, "Double grant");
        Check(Session.Requests.Count == 0, "Mayor window sent a room pause or resume");
        Session.GamePause(true);
        Session.GamePause(false);
        Check(Session.Requests.SequenceEqual(new[]{true, false}), "Manual input blocked on the same tick");
        Check(client.list_5[1].ID == "east" && client.list_5[1].Day == 9 && client.dictionary_3[9] == 4 &&
            client.list_4.SequenceEqual(server.list_4) && Parameters.Seen.SequenceEqual(new[]{"east"}), "Wrong history");
        TestPreview(source, target);
        var checkpoint = Write(Start(false),320);
        client = new Level();
        var reconnect = Start(true);
        Read(reconnect,320,checkpoint);
        Reject(() => Read(reconnect,322,busy));
        Read(reconnect,321,new byte[] { 0 });
        Check(client.list_5.SequenceEqual(server.list_5) && client.list_4.SequenceEqual(server.list_4) &&
            client.dictionary_3.SequenceEqual(server.dictionary_3) && client.Grants == 0 &&
            Parameters.Seen.SequenceEqual(new[]{"east","east"}) && window.Closed == 1, "Wrong return state");
        server.list_5.Add(new History { ID="left", Day=15 });
        var later = Write(Start(false), 712);
        client = new Level();
        var delayed = Start(true);
        guards.SetValue(null, 0);
        Reject(() => Read(delayed, 712, later));
        Check(client.list_5.Count == 1 && Parameters.Seen.Count == 2, "Partial unguarded history restore");
        guards.SetValue(null, 2);
        Read(delayed, 712, later);
        Check(client.list_5.SequenceEqual(server.list_5) && client.Grants == 0 &&
            Parameters.Seen.SequenceEqual(new[]{"east","east","east","left"}), "Multiple mayor restore");
        client = new Level();
        Parameters.Throw = true;
        try { Read(Start(true),320,checkpoint); throw new Exception("Missing failure"); }
        catch (TargetInvocationException) {}
        Check(!NativeMayors.ParametersOnly && !SimContext.Visual, "Leaked visual guard");

        var failed = Mayors.Open();
        failed.FailClose = true;
        Mayors.NativeDecision(new byte[] { 0 }, 2);
        SimContext.EnterVisual();
        try { Mayors.ConfirmNativeDecision(2, 1, "left", false); throw new Exception("Missing close failure"); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) {}
        finally { SimContext.ExitVisual(); }
        Session.GamePause(false);
        Check(Session.Requests.SequenceEqual(new[]{true, false, false}), "Leaked close guard or sent a modal change");
    }
}
'''.replace("/* pause */", PAUSE)
