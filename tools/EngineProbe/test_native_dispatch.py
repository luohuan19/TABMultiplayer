"""Exercise generated Replay/Builds/Queue, including their actual skip and retry branches."""

from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare
import prepare_dispatch
import prepare_orderlog


def generated(root):
    repo = Path(__file__).resolve().parents[2]
    for pattern in ('tools/EngineProbe/*.cs', 'mod/TABMP.LS2*/*.csproj',
                    'mod/TABMP.LS2/*.cs', 'mod/TABMP.LS2/TABMP*/*.cs'):
        for src in repo.glob(pattern):
            target = root / src.relative_to(repo)
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(src, target)
    lab = prepare.prepare(root) / 'mod/TABMP.LS2'
    return lab


class NativeDispatchTests(TestCase):
    def test_only_private_observers(self):
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            lab = generated(root)
            self.assertTrue((lab / 'NativeDispatch.cs').is_file())
            src = lab / 'TABMP.MP'
            for name in ('Replay.cs', 'Queue.cs', 'Builds.cs'):
                self.assertNotIn('NativeDispatch.', (root / 'mod/TABMP.LS2/TABMP.MP' / name).read_text())
                self.assertIn('NativeDispatch.', (src / name).read_text())
            builds = (src / 'Builds.cs').read_text()
            self.assertIn('h.Patch(original, null, null, null, new HarmonyMethod(typeof(Builds), "Place_Finalizer"));', builds)
            self.assertIn('private static void PlacePrefix(out int __state)', builds)
            self.assertIn('private static Exception Place_Finalizer(Exception __exception, int __state)', builds)
            raw = (src / 'Queue.cs').read_text().split('public static void Execute(byte[] data)')[1]
            filtered = re.sub(r'(?m)^\t+NativeDispatch\.Reject\(NativeDispatch\.Reason\.\w+\);\n', '', raw)
            native = '\t\t\tif (ReplayClock.Native) { ExecuteBound(obj, num2, text); return; }\n'
            self.assertEqual(filtered.count(native), 1)
            filtered = filtered.replace(native, '')
            original = (root / 'mod/TABMP.LS2/TABMP.MP/Queue.cs').read_text()
            self.assertEqual(filtered, original.split('public static void Execute(byte[] data)')[1])
            with self.assertRaises(ValueError):
                prepare_dispatch.apply(lab)

    def test_group_diagnostics_only_in_private_copy(self):
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            lab = generated(root)
            replay = lab / 'TABMP.MP/Replay.cs'
            original = (root / 'mod/TABMP.LS2/TABMP.MP/Replay.cs').read_text()
            source = replay.read_text()
            self.assertNotIn('summarizeProbes', original)
            self.assertIn('ReplayClock.Native && !ReplayClock.NativeSeat && sel.Count > 1', source)
            for probe in ('_reason.SetValue(obj, null);', '_canExecute.Invoke(obj, new object[1] { item })'):
                self.assertEqual(source.count(probe), 1)
            with self.assertRaises(ValueError):
                prepare_orderlog.apply(lab)
            self.assertEqual(replay.read_text(), source)
            bad = original.replace('_canExecute.Invoke(', '_anotherProbe.Invoke(')
            replay.write_text(bad)
            with self.assertRaises(ValueError):
                prepare_orderlog.apply(lab)
            self.assertEqual(replay.read_text(), bad)

    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_real_dispatch_branches(self):
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            lab = generated(root)
            app = root / 'app'
            app.mkdir()
            for src in ('NativeDispatch.cs', 'NativeOrderBinding.cs', 'NativeSlot.cs', 'NativePacket.cs', 'TABMP.Net/NetCommand.cs', 'TABMP.MP/CmdKind.cs',
                        'TABMP.MP/Replay.cs', 'TABMP.MP/Builds.cs', 'TABMP.MP/Queue.cs'):
                shutil.copyfile(lab / src, app / Path(src).name)
            (app / 'Program.cs').write_text(program(lab), encoding='utf-8')
            (app / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (app / 'NuGet.Config').write_text('<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(['dotnet', 'run', '-c', 'Release'], cwd=app, check=True, timeout=90)


def program(lab):
    # Real HUD wire encoding for identity-bound commands. Earlier tests
    # use a compact four-byte fixture to isolate unrelated dispatch logic.
    snapshot = (lab / "TABMP.MP/HudSnapshot.cs").read_text()
    wire = snapshot[snapshot.index("public byte[] Serialize()"):snapshot.index("public override string ToString()")]
    anchor = "BinaryReader binaryReader ="
    assert wire.count(anchor) == 1
    wire = wire.replace(anchor, "if (data.Length == 4) return Fixture(data);\n\t\t" + anchor)
    return HARNESS.replace("/* HUD encoding */", wire)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using DXVision;
using TABMP.Game;
using TABMP.MP;
using TABMP.Net;
using TABMP.Sim;

namespace DXVision
{
    public enum DXKeys { Shift, ShiftKey, LShiftKey, RShiftKey, Control, ControlKey, LControlKey,
        RControlKey, Alt, Menu, LMenu, RMenu }
    static class DXHelper_Keyboard { public static bool IsKeyPressed(DXKeys k) => false; }
    public class DXEntityTemplate { public ulong ID; }
    public class DXComponent { public DXEntity Entity; }
    public class DXEntity
    {
        public ulong ID;
        public bool Disposed, CanClear;
        public bool CanBeDestroyed => CanClear;
        public int Team => 1;
        public Rectangle CellArea => new(1,1,1,1);
        public Controller Queue;
        public Controller Controller() => Queue;
        public DXEntity Params() => this;
    }
    public class Controller
    {
        public List<Command> OrdersQueued { get; set; } = new();
        public Command CurrentValue;
        public int Removed;
        public bool Fail;
        public Command Current() => CurrentValue;
        public void Cancel() { if (Fail) throw new Exception("private detail"); Removed++; }
        public void Remove(int index) { OrdersQueued.RemoveAt(index); Removed++; }
    }
    class DXGame
    {
        public static DXGame Current = new();
        public DXEntity Unit = new() { ID = 1 };
        public DXEntity GetEntityByID(ulong id) => id == 1 ? Unit :
            id > 1 && id <= (ulong)Group.Size ? new DXEntity { ID=id } : null;
    }
    static class DXWorldGrid
    {
        public static DXEntity Blocker;
        public static IEnumerable<DXEntity> EntitiesAtCellArea(Rectangle area, uint mask)
        {
            if (Blocker != null) yield return Blocker;
        }
    }
}
namespace HarmonyLib
{
    class HarmonyMethod { public HarmonyMethod(Type type, string name) {} }
    public class Harmony { public void Patch(MethodInfo m, params object[] hooks) {} }
    class CodeInstruction { public object operand; public System.Reflection.Emit.OpCode opcode; }
    static class AccessTools
    {
        public delegate ref V FieldRef<T,V>(T obj);
        public static FieldRef<T,V> FieldRefAccess<T,V>(string name) => null;
        public static MethodInfo Method(Type type, string name) => null;
    }
}
namespace TABMP.Sim
{
    static class SimContext { public static long Tick; public static bool InSim; }
}
namespace TABMP.Game
{
    static class Group
    {
        public static int Size, Calls, Every, ThrowAt;
        public static bool LogFailure;
        public static List<string> Lines = new();
        public static bool Probe(Command command, DXEntity actor)
        {
            int index = Calls++ % Size + 1;
            if ((ulong)index != actor.ID || command.Reason != null) throw new Exception("wrong probe order");
            if (index == ThrowAt) throw new Exception("probe interrupted");
            command.Reason = "reason-" + index;
            return index % Every != 0;
        }
    }
    static class Log
    {
        public static void Warn(string m) { if (Group.Size>0) Group.Lines.Add(m); }
        public static void Info(string m)
        {
            if (Group.Size==0 || !m.Contains("not executable on")) return;
            if (Group.LogFailure) throw new IOException("log interrupted");
            Group.Lines.Add(m);
        }
        public static void Debug(string m) {}
        public static void Error(string m, Exception e) {}
    }
    class G
    {
        public static string ReadableTypeName(Type t) => t.Name;
        public static Type T(string name) => name switch {
            "ZX.Commands.EntityBonusCreation" => typeof(Bonus),
            "ZX.Commands.ExtractFromUnitHolderSlot" => typeof(Extract),
            "ZX.Commands.ContractMercenary" => typeof(Hire),
            _ => typeof(Controller)
        };
        public static FieldInfo F(string name) => typeof(Command).GetField("Reason");
        public static MethodInfo M(string name, params Type[] t) => typeof(Command).GetMethod("Probe");
    }
    public class Command
    {
        public string Reason;
        public bool Build;
        public bool Probe(DXEntity actor)
        {
            if (Group.Size > 0) return Group.Probe(this, actor);
            // The diagnostic is inconclusive; it must never count as a refusal.
            Program.FireSound();
            return false;
        }
        public Command Self() => this;
    }
    class Bonus : Command
    {
        public static ulong First;
        public DXEntityTemplate EntityTemplate => First != 0
            ? new DXEntityTemplate { ID = First } : throw new IndexOutOfRangeException();
    }
    class Extract : Command {}
    class Hire : Command
    {
        public static ulong Id;
        public static DXEntity Current;
        DXEntity Inn => Current;
        public DXEntityTemplate EntityTemplate => Id == 0 ? null : new DXEntityTemplate { ID = Id };
    }
    class Ui
    {
        public static object selection;
        public object command, target, mouse, point, cell, reentry, flag;
        public void Execute(bool value) => Program.Act();
        public void Click(object value) => Program.Act();
        public void Repair() => Program.Act();
        public void Refund(object cost) => Program.Refunds++;
    }
    static class Hud
    {
        public struct Target
        {
            public PointF Pos, Origin;
            public SizeF Size;
            public ulong Entity;
            public Rectangle Area() => new(1,1,1,1);
        }
        public static Ui Screen = new();
        public static object Current() => Screen;
        public static object LevelState() => Screen;
        public static Type ZXEntityType = typeof(DXEntity);
        public static object CommandFromId(int id, List<DXEntity> sel) =>
            id == 0 ? null : id == 3 ? new Bonus() : id == 4 ? new Extract() :
            id == 5 ? new Hire() : new Command { Build = id == 2 };
        public static int SlotOf(object value) => value is Extract ? 2 : -1;
        public static bool IsPlacement(object value) => value is Command c && c.Build;
        public static object MakeSelectionSet(List<DXEntity> selected) => selected;
        public static object MakeTarget(Target t) => t;
        public static FieldInfo SelectionSet = typeof(Ui).GetField("selection"),
            F_Command = typeof(Ui).GetField("command"), F_Target = typeof(Ui).GetField("target"),
            F_MouseEntity = typeof(Ui).GetField("mouse"), F_MousePoint = typeof(Ui).GetField("point"),
            F_MouseCell = typeof(Ui).GetField("cell"), F_Reentry = typeof(Ui).GetField("reentry"),
            F_Bool4 = typeof(Ui).GetField("flag");
        public static MethodInfo ExecuteCommand = typeof(Ui).GetMethod("Execute"),
            RightClick = typeof(Ui).GetMethod("Click"), RepairAll = typeof(Ui).GetMethod("Repair");
    }
}
namespace TABMP.MP
{
    class Config { public static Config Current = new(); public bool Verbose; }
    static class AuthorityWire
    {
        public const int MaxPlayers = 6;
        public static byte[] Complete(long tick, ulong hash, List<NetCommand> orders, byte[] offer) => throw new Exception();
    }
    static class NativeGarrison
    {
        public static ulong Member;
        public static ulong Occupant(DXEntity tower, int slot) =>
            tower.ID == 1 && slot == 2 ? Member : throw new Exception();
    }
    static class ReplayClock { public static bool Seat, Native, Benchmark; public static bool NativeSeat => Seat && Native; }
    class HudSnapshot
    {
        public ulong[] Selection = new ulong[]{1};
        public int Extra, CommandId = 1;
        public ulong MouseEntity;
        public PointF MousePoint;
        public Point MouseCell;
        public bool Flag;
        public Hud.Target Target;
        public uint SlotTag;
        public ulong SlotId;
        /* HUD encoding */
        static HudSnapshot Fixture(byte[] data) => new() {
            CommandId = data[0], Selection = Group.Size > 0 ? Enumerable.Range(1,Group.Size).Select(i=>(ulong)i).ToArray() :
                data[1] == 0 ? Array.Empty<ulong>() : new ulong[]{data[1]},
            MouseEntity = data[2], Target = new Hud.Target { Entity = data[3] }
        };
    }
    static class Colonies
    {
        public static bool On;
        public static bool IsOut(int player) => false;
        public static object SetHudCC(int player) => null;
        public static void RestoreHudCC(object saved) {}
        public static void LogBuild(string s, object c, List<DXEntity> l) {}
    }
    static class Ownership
    {
        public static int Enter(int p) => p;
        public static void Restore(int p) {}
        public static List<DXEntity> OwnOnly(List<DXEntity> l, int p) => l;
    }
    public sealed partial class Session
    {
        public long checkedTick;
        public static Session Instance;
        public static bool LockstepRunning, OrdersOnHold;
        public bool Replaying;
        public static void OrderHeld(string m) {}
        public void OnDebugDump() {}
        public void OnSyncStateCommand() {}
        public void OnCorrection(byte[] bytes) {}
        public void QueueCommand(CmdKind kind, byte[] bytes) {}
    }
    static class Mayors { public static void Apply(byte[] data,bool own,int player) {} }
    static class EndGame { public static void Execute(byte[] data) {} }
    static class Fallen { public static void Execute(byte[] data) {} }
    static class Feedback { public static bool Quiet, On; }
    static class NativeMinimap { public static bool Execute(object hud,HudSnapshot s) => false; }
    static class OrderMarkers
    {
        public static void OnCommand(int p, object value, HudSnapshot s, DXGame game) {}
        public static void OnRightClick(int p, HudSnapshot s, DXGame game) {}
    }
    static class OrderTrace
    {
        public enum Part { Site, Overlap, Refund, Lookup, Diagnose, HudCall }
        public static IDisposable Measure(Part p) => null;
    }
}
class Program
{
    const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Static;
    static int calls;
    public static int Refunds;
    static Action behavior;
    public static object Cost(Type type) => 1;
    public static void Act() { calls++; behavior?.Invoke(); }
    static void Hook(Type owner, string field, Type type, string name) =>
        owner.GetField(field, Private).SetValue(null, type.GetMethod(name));
    static object Build(string name, params object[] args) =>
        typeof(Builds).GetMethod(name, Private).Invoke(null, args);
    public static void FireSound() => Build("ErrorSoundPrefix");
    // Mirror Harmony's skip of the postfix on an exception. Nested calls
    // must receive independent prefix state, just as they do in the game.
    static void Place(Action body, DXEntity result = null, bool free = false)
    {
        object[] state = { 0 };
        Build("PlacePrefix", state);
        Exception error = null;
        try
        {
            body();
            Build("PlacePostfix", result, new Hud.Target(), typeof(DXEntity), free);
        }
        catch (Exception e) { error = e; throw; }
        finally
        {
            var outcome = Build("Place_Finalizer", error, state[0]);
            Check(ReferenceEquals(outcome, error), "Placement exception changed");
        }
    }
    static void Placement(bool fail, bool clearable, bool free = false)
    {
        Place(() => {
            if (fail) FireSound();
            else DXWorldGrid.Blocker = new DXEntity { CanClear=clearable };
        }, free: free);
        DXWorldGrid.Blocker = null;
    }
    static void Check(bool ok, string reason)
    {
        if (!ok) throw new Exception(reason);
    }
    static NetCommand Order(CmdKind kind=CmdKind.HudExecute, byte command=1,
        byte unit=1, byte mouse=0, byte target=0) => new NetCommand {
            Kind=(ushort)kind, Player=1, Data=new byte[]{command,unit,mouse,target} };
    static NetCommand Cancel(ulong id, int index, string identity)
    {
        using var stream = new MemoryStream();
        var writer = new BinaryWriter(stream);
        writer.Write(id); writer.Write(index); writer.Write(identity);
        return new NetCommand { Kind=(ushort)CmdKind.CancelOrder, Player=1, Data=stream.ToArray() };
    }
    static int observedSounds;
    static string[] Run(params NetCommand[] input)
    {
        long tick=++SimContext.Tick;
        var list = input.ToList();
        NativeDispatch.Begin(tick, list);
        foreach (var order in list) Replay.Execute(order, 0);
        byte[] original = { 8, 0, 17, 33 };
        var receipts = NativeDispatch.Receipts(tick, list);
        var data = receipts == null ? original : original.Concat(receipts).ToArray();
        Check(data.Length == 4+input.Length && !Replay.Active, "Dispatch boundary");
        if (input.Length==0) Check(ReferenceEquals(data, original), "Allocated on idle");
        var immutable = data.ToArray();
        var messages = NativeDispatch.Unpack(list, data, out int length, out observedSounds);
        Check(data.SequenceEqual(immutable) && data.Take(length).SequenceEqual(original), "Frame altered");
        return messages;
    }
    static void Main()
    {
        Hook(typeof(Builds), "_targetArea", typeof(Hud.Target), "Area");
        Hook(typeof(Builds), "_params", typeof(DXEntity), "Params");
        Hook(typeof(Builds), "_costOf", typeof(Program), "Cost");
        Hook(typeof(Builds), "_refund", typeof(Ui), "Refund");
        var q = typeof(TABMP.MP.Queue);
        Hook(q, "_commandable", typeof(DXEntity), "Controller");
        Hook(q, "_current", typeof(Controller), "Current");
        Hook(q, "_cancelCurrent", typeof(Controller), "Cancel");
        Hook(q, "_cancelQueued", typeof(Controller), "Remove");
        Hook(q, "_orderCommand", typeof(Command), "Self");
        q.GetField("_orders", Private).SetValue(null, typeof(Controller).GetProperty("OrdersQueued"));
        Check(Run()==null, "Idle");
        var messages = Run(Order(unit:9), Order(command:0), Order(target:8),
            Order(CmdKind.HudRightClick, mouse:8), Order(mouse:8), Order(CmdKind.HudRightClick,target:8));
        Check(messages[0].Contains("所选") && messages[1].Contains("指令") && messages[2].Contains("目标") &&
              messages[3].Contains("目标") && messages[4]==null && messages[5]==null && calls==5,
              "Distinct command state, wrong target or extra invocations");
        Check(Run(Order(unit:0))[0].Contains("所选") && calls==6, "Empty selection changed execution");
        var first = Order(command:2);
        var second = Order(command:2);
        messages = Run(first,second);
        Check(messages[0]==null && messages[1].Contains("重复"),"Duplicate");
        DXWorldGrid.Blocker = new DXEntity();
        Check(Run(Order(command:2))[0].Contains("占用"),"Occupied");
        DXWorldGrid.Blocker = null;
        behavior = () => Placement(false,true);
        Check(Run(Order(command:2))[0]==null && Refunds==0 && observedSounds==0,"Deferred clearance");
        behavior = () => Placement(false,false);
        Check(Run(Order(command:2))[0].Contains("占用") && Refunds==1 && observedSounds==0,"Blocked refund");
        behavior = () => Placement(true,false,true);
        Check(Run(Order(command:2))[0].Contains("建造") && Refunds==1 && observedSounds==1,"Free refusal");
        behavior = () => Placement(true,false);
        Check(Run(Order(command:2))[0].Contains("建造") && Refunds==2 && observedSounds==1,"Charged refusal");
        PlacementRecovery();
        behavior = FireSound;
        Check(Run(Order())[0].Contains("拒绝") && Run(Order(CmdKind.RepairAll))[0].Contains("维修"),"Game refusal");
        Check(Run(Order(target:8))[0].Contains("目标"), "Generic sound overwrote stale target");
        behavior = () => { var t = new Thread(FireSound); t.Start(); t.Join(); };
        Check(Run(Order())[0] == null, "Unrelated thread");
        behavior = () => throw new Exception("private detail");
        Check(Run(Order())[0].Contains("异常") && Run(Order(CmdKind.RepairAll))[0].Contains("异常"),"Exception");
        behavior = null;
        Hud.Screen = null;
        Check(Run(Order(CmdKind.RepairAll))[0].Contains("界面"), "Missing HUD");
        Hud.Screen = new Ui();
        Check(Run(Cancel(2,0,"Command"))[0].Contains("不存在"), "Owner gone");
        Check(Run(Cancel(1,0,"Command"))[0].Contains("队列"), "Queue gone");
        var c = DXGame.Current.Unit.Queue = new Controller();
        Check(Run(Cancel(1,-1,"Command"))[0].Contains("变化") &&
              Run(Cancel(1,2,"Command"))[0].Contains("变化"),"Changed order");
        c.CurrentValue = new Command();
        Check(Run(Cancel(1,0,"Command"))[0]==null && c.Removed==1, "Started fallback");
        c.Fail = true;
        Check(Run(Cancel(1,-1,"Command"))[0].Contains("异常") && c.Removed==1, "Cancel exception");
        c.Fail = false;
        c.OrdersQueued.Add(new Command());
        Check(Run(Cancel(1,9,"Command"))[0]==null && c.Removed==2 && c.OrdersQueued.Count==0,"Moved fallback");
        var mayor = new List<NetCommand> { Order(CmdKind.ChooseMayor) };
        Check(Run(mayor[0])[0]==null, "Mayor observation");
        foreach (var invalid in new byte[][] { new byte[1], new byte[]{9,0}, new byte[]{9,255}, new byte[]{9,0xd1} })
        {
            var bad = invalid.ToArray();
            try { NativeDispatch.Unpack(mayor,bad,out _); throw new Exception("Accepted bad receipt"); }
            catch (InvalidDataException) { Check(bad.SequenceEqual(invalid),"Malformed frame changed"); }
        }
        var reversed = new List<NetCommand> { first, second };
        NativeDispatch.Begin(999,reversed);
        using (NativeDispatch.Observe(second)) NativeDispatch.Reject(NativeDispatch.Reason.Occupied);
        using (NativeDispatch.Observe(first)) NativeDispatch.Reject(NativeDispatch.Reason.Selection);
        try { NativeDispatch.Receipts(999,reversed.AsEnumerable().Reverse().ToList()); throw new Exception("Accepted reordered commands"); }
        catch (InvalidDataException) {}
        var receipts=NativeDispatch.Receipts(999,reversed);
        var packed=new byte[]{4}.Concat(receipts).ToArray();
        messages=NativeDispatch.Unpack(reversed,packed,out int length);
        Check(length==1 && receipts.SequenceEqual(new byte[]{0xd1,0xd3}), "Receipt bytes changed");
        Check(messages[1].Contains("占用") && messages[0].Contains("所选"), "Mapped by position");
        NativeDispatch.Unpack(reversed,packed,out _,out int sound);
        Check(sound==0,"No sound for skipped orders");
        NativeDispatch.Begin(1000,reversed);
        var next=NativeDispatch.Receipts(1000,reversed);
        Check(next.SequenceEqual(new byte[]{0xd0,0xd0}) && receipts.SequenceEqual(new byte[]{0xd1,0xd3}), "Reused receipts");
        var six=Enumerable.Range(0,6).Select(i=>Order()).ToList();
        NativeDispatch.Begin(1000,six);
        using (NativeDispatch.Observe(six[1])) using (NativeDispatch.Invoking()) NativeDispatch.GameError();
        using (NativeDispatch.Observe(six[4])) NativeDispatch.Reject(NativeDispatch.Reason.Target);
        using (NativeDispatch.Observe(six[5])) using (NativeDispatch.Invoking()) NativeDispatch.GameError();
        var sounds=new byte[]{1}.Concat(NativeDispatch.Receipts(1000,six)).ToArray();
        NativeDispatch.Unpack(six,sounds,out _,out sound);
        Check(sound==34,"Only the two observed refusal sounds");
        NativeDispatch.Begin(1001,six);
        var large=new byte[96000].Concat(NativeDispatch.Receipts(1001,six)).ToArray();
        var before=GC.GetAllocatedBytesForCurrentThread();
        for (int i=0;i<16;i++)
            Check(NativeDispatch.Unpack(six,large,out length).Length==6 && length==96000, "Wrong receipt boundary");
        Check(GC.GetAllocatedBytesForCurrentThread()-before < large.Length, "Copied world while reading receipts");
        MultiOrderReceipts();
        Replay.Execute(Order(unit:9), 0);
        Check(Run(Order())[0]==null, "Non-authority observation leaked");
        GroupDiagnostics();
        ChangedSlot();
    }

    static void MultiOrderReceipts()
    {
        // Repeated clicks have identical bytes and seats. The last sound
        // must be attributed to order 16 even when observed out of order.
        var burst = Enumerable.Range(0,16).Select(i => {
            var cmd = Order();
            cmd.Player = (byte)(i % 3 == 0 ? 2 : 1);
            cmd.IssueTime = cmd.Seq = (uint)(i+41);
            return cmd;
        }).ToList();
        var excess = burst.Append(Order()).ToList();
        try { NativeDispatch.Begin(1002,excess); throw new Exception("Accepted 17 commands"); }
        catch (InvalidDataException) {}
        NativeDispatch.Begin(1002,burst);
        using (NativeDispatch.Observe(burst[15])) using (NativeDispatch.Invoking()) NativeDispatch.GameError();
        using (NativeDispatch.Observe(burst[11])) NativeDispatch.Reject(NativeDispatch.Reason.Target);
        using (NativeDispatch.Observe(burst[1])) using (NativeDispatch.Invoking()) NativeDispatch.GameError();
        var receipts = NativeDispatch.Receipts(1002,burst);
        var frame = new byte[] { 42, 0xd0 }.Concat(receipts).ToArray();
        var messages = NativeDispatch.Unpack(burst,frame,out int used,out int sounds);
        Check(used == 2 && receipts.Length == 16 && messages.Length == 16 && sounds == 0x8002 &&
              messages.Count(m => m != null) == 3 && messages[1].Contains("拒绝") &&
              messages[11].Contains("目标") && messages[15].Contains("拒绝"), "Multi-order receipt attribution");
        NativeDispatch.Notice notice = default;
        Check(notice.Text == null && !notice.Sound, "Unsolicited order notice");
        notice.Add(messages[11], false);
        Check(notice.Text == messages[11] && !notice.Sound, "Single order notice");
        notice.Add(messages[11], false);
        notice.Add(messages[15], true);
        Check(notice.Count == 3 && notice.Sound && notice.Text.StartsWith("3 ") &&
            notice.Text.EndsWith(messages[11] + messages[15]), "Repeated or lost feedback");
        notice.Add("第三项", false);
        Check(notice.Count == 4 && notice.Sound && notice.Text.EndsWith("…") &&
            !notice.Text.Contains("第三项"), "Unbounded feedback");
        try { NativeDispatch.Unpack(excess,frame,out _); throw new Exception("Accepted excess receipts"); }
        catch (InvalidDataException) {}
        frame[^1]=0;
        try { NativeDispatch.Unpack(burst,frame,out _); throw new Exception("Accepted damaged last receipt"); }
        catch (InvalidDataException) {}
    }

    static void PlacementRecovery()
    {
        int refunds = Refunds;
        var fault = new InvalidOperationException("interrupted placement");
        void Fail() { FireSound(); throw fault; }
        bool outerStillActive = false;
        behavior = () => Place(() => {
            try { Place(Fail); }
            catch (Exception ex) when (ReferenceEquals(ex, fault)) { outerStillActive = Builds.InPlace; }
        });
        Check(Run(Order(command:2))[0].Contains("异常") && outerStillActive && !Builds.InPlace &&
              Refunds == refunds + 1, "Caught nested exception lost the outer failure or its refund");

        foreach (bool nested in new[] { false, true })
        {
            behavior = () => {
                if (nested) Place(() => Place(Fail));
                else Place(Fail);
            };
            Check(Run(Order(command:2))[0].Contains("异常") && !Builds.InPlace && Refunds == refunds + 1,
                  "Uncaught placement leaked depth or refunded twice");
        }

        behavior = () => Place(() => {}, new DXEntity { ID = 71 });
        Check(Run(Order(command:2))[0] == null && !Builds.InPlace &&
              Builds.SiteHasPlayerStructure(new Hud.Target(), DXGame.Current.Unit, out _) && Refunds == refunds + 1,
              "Successful build after error did not reserve its site");
        behavior = () => Placement(true, false);
        Check(Run(Order(command:2))[0].Contains("建造") && Refunds == refunds + 2 && observedSounds == 1,
              "Subsequent charged rejection was not refunded exactly once");
    }

    static void ChangedSlot()
    {
        // Two seats see the same item. Its replacement uses exactly the same
        // slot and command id, and is equally usable by both players.
        ReplayClock.Native = true;
        foreach (int id in new[] {3, 4, 5}) {
            void Replace(ulong value) {
                if (id == 3) Bonus.First = value;
                else if (id == 5) Hire.Id = value;
                else NativeGarrison.Member = value;
            }
            object command = Hud.CommandFromId(id, null);
            var input = new HudSnapshot { CommandId = id, Extra = 0x105, Flag = true };
            byte[] plain = input.Serialize();
            byte[] data = plain;
            Replace(ulong.MaxValue);
            if (id == 5)
            {
                Hire.Current = new DXEntity { ID = 41 };
                Check(!NativeSlot.Bind(command, input, ref data) && ReferenceEquals(data, plain),
                      "An offer from another inn was submitted");
                Hire.Current = DXGame.Current.Unit;
            }
            Check(NativeSlot.Bind(command, input, ref data) && !ReferenceEquals(data, plain), "Missing slot binding");
            var received = HudSnapshot.Deserialize(data);
            Check(received.SlotId == ulong.MaxValue && received.Flag && received.Extra == 0x105 &&
                  received.SlotTag == (id == 3 ? NativePacket.BonusSlot :
                                      id == 4 ? NativePacket.GarrisonSlot : NativePacket.MercenarySlot),
                  "Changed slot payload or modifiers");
            int before = calls;
            behavior = () => Replace(77);
            NetCommand Request(byte[] bytes, byte seat = 1) =>
                new NetCommand { Kind=(ushort)CmdKind.HudExecute, Data=bytes, Player=seat };
            var result = Run(Request(data), Request(data, 2));
            Check(result[0] == null && result[1] == NativeDispatch.SlotChanged && calls == before + 1,
                  "Concurrent clicks consumed a different slot");
            Check(Run(Request(data))[0] == NativeDispatch.SlotChanged, "Stale repeated request");
            byte[] fresh = plain;
            Check(NativeSlot.Bind(command, input, ref fresh) && Run(Request(fresh))[0] == null, "Fresh click rejected");
            Check(Run(Request(plain))[0] == NativeDispatch.SlotChanged, "Missing identity accepted");
            const string legacy = "TABMP_PROBE_LEGACY_SLOTS";
            Environment.SetEnvironmentVariable(legacy, null);
            ReplayClock.Benchmark = true;
            Check(Run(Request(plain))[0] == NativeDispatch.SlotChanged && calls == before + 2,
                  "Benchmark executed a click rejected by the live room");
            Environment.SetEnvironmentVariable(legacy, "1");
            Check(Run(Request(plain))[0] == null, "Old recording rejected");
            Check(Run(Request(data))[0] == NativeDispatch.SlotChanged, "New recording dropped identity");
            ReplayClock.Benchmark = false;
            Check(Run(Request(plain))[0] == NativeDispatch.SlotChanged, "Legacy flag affected a live room");
            Environment.SetEnvironmentVariable(legacy, null);
            Replace(0);
            data = plain;
            Check(!NativeSlot.Bind(command, input, ref data) && ReferenceEquals(data, plain), "Empty slot submitted");
            Check(Run(Request(fresh))[0] == NativeDispatch.SlotChanged && calls == before + 3,
                  "Removed slot or stale click dispatched");
            behavior = null;
        }
        ReplayClock.Native = false;
    }
    static void GroupDiagnostics()
    {
        const string first = "Replay: Command not executable on DXEntity: reason-";
        void Verify(int size, int every, int players = 1, int stop = 0)
        {
            Group.Size = size; Group.Calls = 0; Group.Every = every; Group.ThrowAt = stop;
            Group.Lines.Clear();
            var commands = Enumerable.Range(1,players).Select(i => {
                var cmd = Order(); cmd.Player = (byte)i; return cmd;
            }).ToArray();
            int before = calls;
            Check(Run(commands).All(m => m==null), "Diagnostics generated a refusal");
            Check(calls==before+players && Group.Calls==players*(stop==0 ? size : stop),
                "Diagnostic probe count or HUD dispatch changed");
        }
        ReplayClock.Native = true;
        Verify(4096,1,6);
        Check(Group.Lines.Count==6 && Group.Lines.All(l => l==first+"1 [blocked=4096 selected=4096]"),
            "Full six-seat group was not summarized once per command");
        Verify(512,3);
        Check(Group.Lines.Single()==first+"3 [blocked=170 selected=512]", "First failing reason changed");
        Verify(8,9);
        Check(Group.Lines.Count==0,"Spurious failure");
        Verify(8,8);
        Check(Group.Lines.Single()==first+"8","Single failure changed");
        Verify(8,2,stop:5);
        Check(Group.Lines.SequenceEqual(new[]{first+"2 [blocked=2 selected=8]", "Replay diagnose: probe interrupted"}),
            "Probe error masked previous diagnostics");
        Group.LogFailure = true;
        Verify(8,1);
        Check(Group.Lines.Single()=="Replay diagnose: log interrupted", "Logging error escaped diagnostics");
        Group.LogFailure = false;
        foreach (int mode in new[]{0,1,2}) {
            ReplayClock.Native = mode!=0; ReplayClock.Seat = mode==1; Config.Current.Verbose = mode==2;
            Verify(8,2);
            Check(Group.Lines.SequenceEqual(new[]{first+"2",first+"4",first+"6",first+"8"}),
                "Legacy, display or verbose logging changed");
        }
        Group.Size = 0; ReplayClock.Native = ReplayClock.Seat = Config.Current.Verbose = false;
    }
}
'''
