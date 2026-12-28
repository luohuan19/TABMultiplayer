"""Exercise native minimap capture and dispatch using the actual HUD packet codec."""

from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent
MOD = HERE.parents[1] / 'mod' / 'TABMP.LS2'
SOURCES = (HERE / 'NativeMinimap.cs', MOD / 'TABMP.MP/HudSnapshot.cs', MOD / 'TABMP.MP/CmdKind.cs',
           HERE / 'NativeDispatch.cs', MOD / 'TABMP.Net/NetCommand.cs')


class NativeMinimapTests(TestCase):
    def test_bindings_in_both_maps(self):
        required = set(re.findall(r'G\.([TMF])\("([^"]+)"\)', SOURCES[0].read_text()))
        self.assertIn(('M', 'Class54::method_64'), required)
        for variant in ('', '.steam'):
            rows = (MOD / f'TABMP.namemap{variant}.tsv').read_text().splitlines()
            names = {tuple(line.split('\t')[:2]) for line in rows}
            self.assertFalse(required - names, variant)
            self.assertIn('S\tClass54::method_64\tZX.Commands.ZXCommand|System.Drawing.PointF', rows)
            self.assertIn('S\tZX.Commands.ZXCommand::method_19\tZX.Entities.ZXEntity|ZX.Commands.ZXCommandTarget', rows)

    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_capture_roundtrip_and_authority(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            for source in SOURCES:
                shutil.copyfile(source, root / source.name)
            (root / 'Program.cs').write_text(HARNESS)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (root / 'NuGet.Config').write_text('<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(['dotnet', 'run', '-c', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP;
using TABMP.Game;
using TABMP.MP;
using TABMP.Net;
using TABMP.Sim;
using Button = DXVision.DXMouseState.TButton;

namespace HarmonyLib
{
    class Harmony
    {
        public MethodInfo Original, Prefix;
        public void Patch(MethodInfo original, HarmonyMethod prefix)
        { Original = original; Prefix = prefix.Method; }
    }
    class HarmonyMethod
    {
        public MethodInfo Method;
        public HarmonyMethod(Type owner, string name) =>
            Method = owner.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
    }
    static class AccessTools
    {
        public static MethodInfo Method(Type t, string name, Type[] args) => t.GetMethod(name, args);
    }
}

namespace DXVision
{
    public class DXEntity { public bool Disposed; public ulong ID; }
    public class DXGame { public DXEntity GetEntityByID(ulong id) => null; }
    public class DXMouseState
    {
        public enum TButton { Left, Middle, Right }
        public static DXMouseState Current = new();
        public Point WindowPosition;
    }
    class DXObject
    {
        public bool OnMouseDown(Button button) => throw new Exception("never call original");
        public RectangleF InnerArea = new(2, 4, 100, 100);
        public PointF PixelPointToObjectPoint(PointF point, bool transform) =>
            !transform ? new(point.X - 200, point.Y - 100) : throw new Exception("unexpected transform");
    }
    static class DXHelper_Point
    {
        public static PointF ChangeCoordinates(PointF p, RectangleF src, RectangleF dest) =>
            new(dest.X + (p.X-src.X) * dest.Width / src.Width, dest.Y + (p.Y-src.Y) * dest.Height / src.Height);
    }
    static class DXWorldGrid
    {
        public static PointF WorldPointFromScenePoint(PointF p) => new(p.X/2, p.Y/4);
        public static Point CellFromPoint(PointF p) => Point.Truncate(p);
        public static bool ExistCell(Point p) => new Rectangle(0, 0, 512, 512).Contains(p);
    }
}

namespace TABMP
{
    static class ReplayClock { public static bool Native, Seat; public static bool NativeSeat => Native && Seat; }
    static class Log { public static int Errors; public static void Error(string s, Exception e) { Errors++; } }
}
namespace TABMP.Sim { static class SimContext { public static bool InSim; } }
namespace TABMP.MP
{
    static class AuthorityWire { public const int MaxPlayers = 6, NativeSelectionLimit = 4096; }
    static class NativePacket { public const int OrderLimit = 16; }
    static class Replay { public static bool Active; public static int ModifierBits() => 7; }
    static class Feedback
    {
        public const int Played = 256;
        public static List<PointF> Markers = new();
        public static bool OnRightClick(object hud, HudSnapshot s)
        { Markers.Add(s.MousePoint); return true; }
    }
    static class Ownership
    {
        public static bool On => false;
        public static int Of(DXEntity e) => 1;
        public static List<DXEntity> OwnOnly(List<DXEntity> list, int me) => list;
    }
    class Session
    {
        public static Session Instance = new();
        public int Me => 1;
        public static bool LockstepRunning = true, OrdersOnHold;
        public static int Held, Notices;
        public static void OrderHeld(string context) { Held++; }
        public void ShowNotice(string text, int ms) { Notices++; }
        public List<byte[]> Packets = new();
        public bool Fault;
        public void QueueCommand(CmdKind kind, byte[] payload)
        {
            if (kind != CmdKind.HudRightClick || Fault) throw new Exception("queue");
            Packets.Add(payload);
        }
    }
}

namespace TABMP.Game
{
    class Map : DXObject { public Rectangle Area = new(11, 17, 400, 600); }
    enum Team { Enemy, Player }
    class Actor : DXEntity
    {
        public Team Side = Team.Player;
        public Controller Controller = new();
        public Controller GetController() => Controller;
    }
    class Unit : Actor {}
    class Controller { public PointF Target { get; set; } }
    class Travel
    {
        public static List<string> Calls = new();
        public static List<(ulong,PointF)> Moves = new();
        public static Travel Find<T>()
        {
            if (typeof(T) != typeof(Travel)) throw new Exception("wrong command");
            Calls.Add("lookup");
            return new Travel();
        }
        public void Issue(Actor actor, PointF target)
        { Calls.Add("issue"); Moves.Add((actor.ID, target)); }
    }
    public class Hud
    {
        public struct Target { public ulong Entity; public PointF Origin, Pos; public SizeF Size; }
        public static Type ZXEntityType => typeof(Actor);
        public static FieldInfo F_Command, F_Target, F_MouseEntity, F_MousePoint, F_MouseCell;
        public static Target ReadTarget(object t) => throw new Exception("main HUD target leaked");
        public static int CommandId(object c) => throw new Exception("main HUD command leaked");
        public static Hud Current() => new();
        public static List<DXEntity> Selected = new();
        public static List<DXEntity> SelectedEntities() => Selected.ToList();
        public static DXEntity First() => Selected.FirstOrDefault();
        internal void Distribute(Travel travel, PointF point)
        {
            Travel.Calls.Add("formation");
            int i = 0;
            foreach (Actor a in Selected)
                if (a.Controller != null) a.Controller.Target = new PointF(point.X + i++, point.Y);
        }
    }
    static class G
    {
        public static Type T(string name) => name switch {
            "ZX.GUI.OMiniMap" => typeof(Map), "ZX.Entities.Unit" => typeof(Unit),
            "ZX.Commands.Travel" => typeof(Travel), _ => throw new Exception(name)
        };
        public static FieldInfo F(string name) => name switch {
            "ZX.GUI.OMiniMap::rectangle_0" => typeof(Map).GetField("Area"),
            "ZX.Entities.ZXEntity::zxteamType_0" => typeof(Actor).GetField("Side"),
            _ => throw new Exception(name)
        };
        public static MethodInfo M(string name) => name switch {
            "ZX.Components.CSelectable::smethod_2" => typeof(Hud).GetMethod("First"),
            "ZX.Commands.ZXCommand::smethod_2" => typeof(Travel).GetMethod("Find"),
            "Class54::method_64" => typeof(Hud).GetMethod("Distribute", BindingFlags.Instance | BindingFlags.NonPublic),
            "ZX.Entities.ZXEntity::method_2" => typeof(Actor).GetMethod("GetController"),
            "ZX.Components.CCommandable::get_Target" => typeof(Controller).GetMethod("get_Target"),
            "ZX.Commands.ZXCommand::method_19" => typeof(Travel).GetMethod("Issue"),
            _ => throw new Exception(name)
        };
    }
}

static class Program
{
    static void Check(bool ok, string why) { if (!ok) throw new Exception(why); }
    static readonly Harmony Hook = new();
    static bool Captured(DXObject clicked, Button button = Button.Right)
    {
        object[] args = { clicked, button, false };
        bool skip = !(bool)Hook.Prefix.Invoke(null, args);
        if (skip) Check((bool)args[2], "click propagated");
        return skip;
    }
    static void Main()
    {
        var map = new Map();
        var a = new Unit { ID = 11 };
        var b = new Unit { ID = 0x1_0000_0022UL };
        var c = new Unit { ID = 33, Controller = null };
        var session = Session.Instance;
        ReplayClock.Seat = true;
        NativeMinimap.Install(Hook);
        Check(Hook.Prefix == null, "legacy hook");
        ReplayClock.Native = true;
        ReplayClock.Seat = false;
        NativeMinimap.Install(Hook);
        Check(Hook.Prefix == null, "authority hook");
        ReplayClock.Seat = true;
        NativeMinimap.Install(Hook);
        Check(Hook.Original == typeof(DXObject).GetMethod("OnMouseDown"), "dispatcher");
        Check(!Captured(map), "empty selection");
        Hud.Selected.Add(new Actor());
        Check(!Captured(map), "building");
        Hud.Selected = new() { a, b, c };
        Check(!Captured(map, Button.Left) && !Captured(map, Button.Middle) && !Captured(new DXObject()), "other controls");
        DXMouseState.Current.WindowPosition = new(227, 154);
        Session.LockstepRunning = false;
        Check(Captured(map), "pre-start");
        Session.LockstepRunning = true;
        Session.OrdersOnHold = true;
        Check(Captured(map) && Session.Held == 2, "paused");
        Session.OrdersOnHold = false;
        DXMouseState.Current.WindowPosition = new(-500, 154);
        Check(Captured(map) && session.Packets.Count == 0 && Feedback.Markers.Count == 0, "off-map");
        DXMouseState.Current.WindowPosition = new(227, 154);
        var team = Hud.Selected;
        Hud.Selected = Enumerable.Range(1, AuthorityWire.NativeSelectionLimit + 1)
            .Select(i => (DXEntity)new Unit { ID = (ulong)i }).ToList();
        Check(Captured(map) && session.Packets.Count == 0 && Feedback.Markers.Count == 0 &&
              Session.Notices == 1, "oversized group");
        Session.Notices = 0;
        Hud.Selected = team;
        Check(Captured(map) && session.Packets.Count == 1, "capture");
        HudSnapshot s = HudSnapshot.Deserialize(session.Packets.Single());
        PointF goal = new(55.5f, 79.25f);
        Check(s.MousePoint == goal && s.MouseCell == Point.Truncate(goal), "coordinate chain");
        Check(s.Selection.SequenceEqual(new[] { a.ID, b.ID, c.ID }), "selection");
        Check(s.CommandId == -1 && s.MouseEntity == 0 && s.Target.Entity == 0 && s.Flag, "clean target");
        Check(s.Extra == (7 | Feedback.Played) && Feedback.Markers.Single() == goal, "modifiers and marker");
        session.Fault = true;
        Check(Captured(map) && Log.Errors == 1 && Session.Notices == 1, "failed capture should not dispatch locally");
        var hud = Hud.Current();
        Replay.Active = SimContext.InSim = true;
        Check(NativeMinimap.Execute(hud, s) && Travel.Calls.Count == 0, "client dispatch");
        ReplayClock.Seat = false;
        ReplayClock.Native = false;
        Check(!NativeMinimap.Execute(hud, s), "legacy dispatch");
        ReplayClock.Native = true;
        s.Flag = false;
        Check(!NativeMinimap.Execute(hud, s), "ordinary context click");
        s.Flag = true;
        void Dispatch(NativeDispatch.Reason reason, string why)
        {
            var cmd = new NetCommand { Kind = (ushort)CmdKind.HudRightClick, Data = s.Serialize() };
            var list = new List<NetCommand> { cmd };
            NativeDispatch.Begin(17, list);
            using (NativeDispatch.Observe(cmd))
            using (NativeDispatch.Invoking()) Check(NativeMinimap.Execute(hud, s), why);
            var receipt = NativeDispatch.Receipts(17, list);
            Check(receipt.Length == 1 && (receipt[0] & 15) == (int)reason, why);
            var packet = new byte[] { 11, receipt[0] };
            string[] messages = NativeDispatch.Unpack(list, packet, out int length);
            Check((messages[0] != null) == (reason != NativeDispatch.Reason.None) && length == 1, why);
        }
        SimContext.InSim = false; Dispatch(NativeDispatch.Reason.None, "outside sim"); SimContext.InSim = true;
        Replay.Active = false; Dispatch(NativeDispatch.Reason.None, "outside replay"); Replay.Active = true;
        s.MouseEntity = b.ID; Dispatch(NativeDispatch.Reason.Target, "entity instead of ground"); s.MouseEntity = 0;
        s.CommandId = 7; Dispatch(NativeDispatch.Reason.Refused, "another command"); s.CommandId = -1;
        s.MousePoint = new(float.NaN, 5); Dispatch(NativeDispatch.Reason.Target, "nonfinite");
        s.MousePoint = new(999, 5); Dispatch(NativeDispatch.Reason.Target, "world bounds"); s.MousePoint = goal;
        b.Side = Team.Enemy; Dispatch(NativeDispatch.Reason.Selection, "foreign entity"); b.Side = Team.Player;
        Hud.Selected = new() { new Unit { ID = 44 } }; Dispatch(NativeDispatch.Reason.Selection, "mismatched selection");
        Hud.Selected.Clear(); Dispatch(NativeDispatch.Reason.Selection, "no surviving selection");
        Check(Travel.Calls.Count == 0, "invalid orders must never call Travel");
        Hud.Selected = new() { c };
        Dispatch(NativeDispatch.Reason.Refused, "no controller");
        Check(Travel.Moves.Count == 0, "no controller must never issue movement");
        Travel.Calls.Clear();
        Hud.Selected = new() { a, b, c };
        Dispatch(NativeDispatch.Reason.None, "map handler");
        Check(Travel.Calls.SequenceEqual(new[] {"lookup","formation","lookup","issue","issue"}), "engine call order");
        Check(Travel.Moves.SequenceEqual(new[] { (a.ID, goal), (b.ID, new PointF(goal.X + 1, goal.Y)) }), "per-unit targets");
        Hud.Selected = new() { b };
        Check(NativeMinimap.Execute(hud, s) && Travel.Moves.Count == 3 && Travel.Moves.Last() == (b.ID, goal),
            "one survivor should move");
        Console.WriteLine("Native minimap capture, wire and authority checks passed.");
    }
}
'''
