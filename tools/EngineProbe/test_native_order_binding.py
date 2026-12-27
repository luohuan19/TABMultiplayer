"""Dispatch real generated cancels against a queue of identical jobs."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_queue
import test_native_dispatch as dispatch


SOURCES = ('NativeDispatch.cs', 'NativeOrderBinding.cs', 'NativeSlot.cs', 'NativePacket.cs', 'TABMP.Net/NetCommand.cs',
           'TABMP.MP/CmdKind.cs', 'TABMP.MP/Replay.cs', 'TABMP.MP/Builds.cs', 'TABMP.MP/Queue.cs')


class OrderBindingTests(TestCase):
    def test_native_only(self):
        with TemporaryDirectory() as tmp:
            lab = dispatch.generated(Path(tmp))
            queue = (lab / 'TABMP.MP/Queue.cs').read_text()
            self.assertIn('if (ReplayClock.NativeSeat) what = Stamp(Session.Instance.NativeCancelView, what);', queue)
            self.assertEqual(queue.count('if (ReplayClock.Native) { ExecuteBound(obj, num2, text); return; }'), 1)
            self.assertIn('if (!NativeSeat) Queue.InstallOrderBindings(h);', (lab / 'ReplayClock.cs').read_text())
            self.assertEqual((lab / 'NativeOrders.cs').read_text().count('Queue.PublishOrders('), 1)
            self.assertNotIn('InstallOrderBindings', (lab / 'TABMP/Patches.cs').read_text())
            with self.assertRaises(ValueError):
                prepare_queue.bind_cancellations(lab)
            self.assertEqual(queue, (lab / 'TABMP.MP/Queue.cs').read_text())

    def test_controller_methods_exist_in_both_maps(self):
        mod = Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2'
        for ext in ('', '.steam'):
            lines = (mod / f'TABMP.namemap{ext}.tsv').read_text(encoding='utf-8-sig').splitlines()
            for name, signature in [('OnReset', ''), ('method_1', 'ZX.Commands.ZXCommand'), ('method_2', ''),
                                    ('method_3', 'ZX.Commands.ZXCommand|ZX.Commands.ZXCommandTarget'),
                                    ('method_4', 'System.Int32')]:
                self.assertIn(f'S\tZX.Components.CCommandable::{name}\t{signature}', lines)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_bound_cancellation_replay(self):
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            lab = dispatch.generated(root)
            app = root / 'app'
            app.mkdir()
            for src in SOURCES:
                shutil.copyfile(lab / src, app / Path(src).name)
            (app / 'Program.cs').write_text(program(lab), encoding='utf-8')
            (app / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (app / 'NuGet.Config').write_text('<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=app, check=True, timeout=90)


def program(lab):
    base = dispatch.program(lab)
    base = base[:base.index('    public class Controller')] + CONTROLLER + base[base.index('    class DXGame'):]
    base = base.replace('public void QueueCommand(CmdKind kind, byte[] bytes) {}',
                        'public byte[] Bytes; public void QueueCommand(CmdKind kind, byte[] bytes) => Bytes = bytes;')
    return base[:base.index('        Check(Run()==null, "Idle");')] + CASES


# The game exposes ZXOrder as a value; all the jobs below even share one
# command object. Only this test knows their true identities (consecutive
# integers). Call the real observers where Harmony would attach them.
CONTROLLER = r'''
    public class Controller : DXComponent
    {
        public List<Command> OrdersQueued { get; set; } = new();
        public Command Current() => current;
        readonly Command ranger = new Command();
        Command current;
        public int Active;
        public List<int> Jobs = new(), Cancelled = new();
        int next;
        public Controller() { Entity = DXGame.Current.Unit; Start(++next); }
        public void Start(int job)
        {
            Program.Call("BeforeAssignment", this, job == 0 ? null : ranger);
            Active = job;
            current = job == 0 ? null : ranger;
        }
        public void Append()
        {
            object[] args = { this, null };
            Program.Call("BeforeEdit", args);
            OrdersQueued.Add(ranger);
            Jobs.Add(++next);
            Program.Call("AfterAppend", args);
        }
        public void Remove(int index)
        {
            object[] args = { this, null };
            Program.Call("BeforeEdit", args);
            Cancelled.Add(Jobs[index]);
            Jobs.RemoveAt(index);
            OrdersQueued.RemoveAt(index);
            Program.Call("AfterRemoval", this, index, args[1]);
        }
        public void Advance()
        {
            object[] args = { this, null };
            Program.Call("BeforeAdvance", args);
            Start(0);
            if (Jobs.Count != 0)
            {
                Start(Jobs[0]);
                Jobs.RemoveAt(0);
                OrdersQueued.RemoveAt(0);
            }
            Program.Call("AfterAdvance", args);
        }
        public void Cancel() { Cancelled.Add(Active); Advance(); }
        public void Publish()
        {
            TABMP.MP.Queue.PublishOrders(this, current, OrdersQueued);
            Session.Instance.checkedTick = NativeDispatch.Boundary;
        }
    }
'''


CASES = r'''
        ReplayClock.Native = Session.LockstepRunning = true;
        Session.Instance = new Session { Replaying = true };
        TABMP.MP.Queue.InstallOrderBindings(new HarmonyLib.Harmony());

        var c = Fresh(1);
        var a = Click(0);
        var b = Click(0,2);
        var replies = Run(a,b);
        Check(replies[0] == null && Changed(replies[1]) && c.Active == 1 && c.Cancelled.SequenceEqual(new[]{2}),
            "Two clicks on B cancelled A");
        c = Fresh(3);
        replies = Run(Click(0), Click(0,2), Click(2,3));
        Check(replies[0] == null && Changed(replies[1]) && replies[2] == null &&
            c.Cancelled.SequenceEqual(new[]{2,4}) && c.Jobs.Single() == 3, "Shifted identical jobs");
        c = Fresh(2);
        replies = Run(Click(-1), Click(-1,2));
        Check(replies[0] == null && Changed(replies[1]) && c.Active == 2 && c.Jobs.Single() == 3,
            "Current job replaced in same tick");
        c = Fresh(2);
        a = Click(-1);
        b = Click(0,2);
        Run(); c.Advance(); c.Publish();
        replies = Run(a,b);
        Check(Changed(replies[0]) && replies[1] == null && c.Active == 3 && c.Cancelled.Single() == 2,
            "Natural completion must target promoted job, not new queue head");

        c = Fresh(1);
        a = Click(0); b = Click(-1,2);
        Run(); c.Remove(0); c.Append(); c.Start(99); c.Publish();
        Check(Run(a,b).All(Changed) && c.Active == 99 && c.Jobs.Single() == 3, "Identical replacement");
        a = Click(0);
        c.OrdersQueued[0] = c.OrdersQueued[0];
        Check(Changed(Run(a)[0]), "Unobserved list edit");
        c.Publish();
        Check(Changed(Run(a)[0]), "Old view accepted after republishing");
        a = Click(-1);
        Run(); Call("BeforeReset", c); c.Publish();
        Check(Changed(Run(a)[0]), "Recycled controller");
        c.Publish();
        Check(Run(Cancel(1,0,"Command"),Cancel(1,0,"N7FFFFFFFFFFFFFFFCommand"),
            Cancel(1,0,"NFFFFFFFFFFFFFFFFCommand"),Cancel(1,0,"N0000000000000000")).All(Changed),
            "Malformed, old or future reference");

        c = Fresh(0);
        a = Click(-1);
        for (int i = 0; i < 90; ++i) { Run(); if (i == 2) c.Append(); c.Publish(); }
        c.Publish(); // late checkpoint, followed by a returning client
        Session.Instance = new Session { checkedTick = NativeDispatch.Boundary, Replaying = true };
        b = Click(0,2);
        Check(Run(a,b).All(x => x == null) && c.Cancelled.SequenceEqual(new[]{1,2}),
            "Older queued request plus fresh checkpoint request");

        c = Fresh(256);
        a = Click(255);
        for (int i = 0; i < 256; ++i) { Run(); c.Advance(); c.Publish(); }
        Check(Run(a)[0] == null && c.Cancelled.Single() == 257, "Maximum queue length and repeated promotions");

        // Verify the identity of each actual cancellation through churn.
        var random = new Random(101);
        var pending = new List<(NetCommand click,int job)>();
        c = Fresh(8);
        for (int frame = 0; frame < 1500; ++frame)
        {
            if (c.Active == 0) { c = Fresh(6); pending.Clear(); }
            for (int i = 0; i < 2; ++i)
            {
                int idx = random.Next(-1,c.Jobs.Count);
                pending.Add((Click(idx,1+i),idx < 0 ? c.Active : c.Jobs[idx]));
            }
            int pick = random.Next(pending.Count);
            var request = pending[pick];
            pending.RemoveAt(pick);
            if (pending.Count > 32) pending.RemoveAt(0);
            bool live = c.Active == request.job || c.Jobs.Contains(request.job);
            int previous = c.Cancelled.Count;
            var outcome = Run(request.click)[0];
            Check(live ? outcome == null && c.Cancelled.Count == previous+1 && c.Cancelled.Last() == request.job :
                Changed(outcome) && c.Cancelled.Count == previous, "Wrong job at frame " + frame);
            if (c.Active != 0 && random.Next(4) == 0) c.Advance();
            if (c.Jobs.Count < 10) c.Append();
            c.Publish();
        }
        Console.WriteLine("PASS native queue identity, 1500 frames");
        SixSeatCancels();
    }
    static void SixSeatCancels()
    {
        // Each seat observes the same jobs at a different delay. Keep the
        // requests FIFO per seat and resolve them all at one tick boundary.
        var random = new Random(211);
        var delay = new[] { 0, 0, 1, 1, 2, 3 };
        var pending = delay.Select(_ => new Queue<(NetCommand click, int job)>()).ToArray();
        var clicks = new NetCommand[6];
        var live = new bool[6];
        var c = Fresh(20);
        int stale = 0;
        for (int frame = 0; frame < 10000; ++frame)
        {
            // Model removals by actual job ID, independently of the queue
            // indices and generation stamps consumed by the implementation.
            var remaining = c.Jobs.Prepend(c.Active).ToList();
            var expected = new List<int>();
            int before = c.Cancelled.Count;
            int shared = random.Next(-1, c.Jobs.Count);
            for (int seat = 0; seat < 6; ++seat)
            {
                while (pending[seat].Count <= delay[seat])
                {
                    int index = seat < 2 && frame % 5 == 0 ? shared : random.Next(-1, c.Jobs.Count);
                    pending[seat].Enqueue((Click(index, seat+1), index < 0 ? c.Active : c.Jobs[index]));
                }
                var request = pending[seat].Dequeue();
                clicks[seat] = request.click;
                live[seat] = remaining.Remove(request.job);
                if (live[seat]) expected.Add(request.job);
                else ++stale;
            }
            var replies = Run(clicks);
            Check(c.Cancelled.Skip(before).SequenceEqual(expected), "Six-seat cancellations at frame " + frame);
            for (int seat = 0; seat < 6; ++seat)
                Check(live[seat] ? replies[seat] == null : Changed(replies[seat]),
                    $"Receipt for seat {seat+1} at frame {frame}");
            if (random.Next(4) == 0) c.Advance();
            while (c.Jobs.Count < 20) c.Append();
            c.Publish();
        }
        Console.WriteLine("PASS six-seat cancellations, 60000 requests, stale=" + stale);
    }
    public static object Call(string name, params object[] args) =>
        typeof(TABMP.MP.Queue).GetMethod(name,Private).Invoke(null,args);
    static Controller Fresh(int count)
    {
        var c = DXGame.Current.Unit.Queue = new Controller();
        Run();
        for (int i=0; i<count; ++i) c.Append();
        c.Publish();
        return c;
    }
    static NetCommand Click(int index, int player = 1)
    {
        ReplayClock.Seat = true;
        var c = DXGame.Current.Unit.Queue;
        Session.Instance.Bytes = null;
        bool local = (bool)(index < 0 ? Call("CancelCurrentPrefix",c) : Call("CancelQueuedPrefix",c,index));
        byte[] data = Session.Instance.Bytes;
        ReplayClock.Seat = false;
        Check(!local && data != null && data.Length <= 526, "Native capture");
        using var r = new BinaryReader(new MemoryStream(data));
        Check(r.ReadUInt64()==1 && r.ReadInt32()==index && r.ReadString()==
            "N"+Session.Instance.checkedTick.ToString("X16")+"Command" && r.BaseStream.Position==data.Length,
            "Native order serialization");
        return new NetCommand { Kind=(ushort)CmdKind.CancelOrder, Player=(byte)player, Data=data };
    }
    static bool Changed(string result) => result != null && result.Contains("变化");
}
'''
