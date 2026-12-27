"""Run the actual prepared HUD's held-click filter with a bounded test sink."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_input
import prepare_queue


HERE = Path(__file__).resolve().parent


def prepare(lab):
    mod = HERE.parents[1] / 'mod/TABMP.LS2'
    for name in ('TABMP/Patches.cs', 'TABMP.MP/Session.cs', 'TABMP.MP/HudSnapshot.cs', 'TABMP.Game/Hud.cs'):
        (lab / name).parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(mod / name, lab / name)
    for file in ('NativeMinimap.cs', 'ReplayClock.cs', 'SeatConnection.cs'):
        shutil.copyfile(HERE / file, lab / file)
    prepare_input.apply(lab)
    prepare_queue.apply(lab)


class NativeQueueTest(TestCase):
    def test_queue_precedes_local_effects_and_duplicate_key(self):
        with TemporaryDirectory() as folder:
            lab = Path(folder)
            prepare(lab)
            patches = (lab / 'TABMP/Patches.cs').read_text(encoding='utf-8')
            self.assertEqual(patches.count('Session.Instance.SubmitNativeHud('), 2)
            body = patches[patches.index('private static bool HudExecute_Prefix('):]
            self.assertLess(body.index('_lastCapture != null'), body.index('SubmitNativeHud('))
            self.assertLess(body.index('SubmitNativeHud('), body.index('_lastCapture = array2;'))
            self.assertIn('ReplayClock.NativeSeat && __0 == DXMouseState.TButton.Left', patches)
            self.assertIn('ReplayClock.NativeSeat && flag && flag2', body)
            self.assertLess(body.index('SubmitNativeHud('), body.rindex('_pausedDrag?.Accepted(hudSnapshot);'))
            self.assertIn('if (NativeSeat) h.Patch(G.M("Class54::method_59"),', (lab / 'ReplayClock.cs').read_text())
            self.assertIn('internal object NativePlacementPause => seat?.PlacementPause;',
                          (lab / 'TABMP.MP/Session.cs').read_text())
            for suffix in ('', '.steam'):
                mapping = HERE.parents[1] / f'mod/TABMP.LS2/TABMP.namemap{suffix}.tsv'
                self.assertIn('S\tClass54::method_59\t', mapping.read_text(encoding='utf-8-sig').splitlines())
            self.assertIn('Instance?.NativeOrderHeld();', (lab / 'TABMP.MP/Session.cs').read_text(encoding='utf-8'))
            minimap = (lab / 'NativeMinimap.cs').read_text(encoding='utf-8')
            self.assertIn('SubmitNativeHud(CmdKind.HudRightClick, Hud.Current(), null, input)', minimap)
            self.assertNotIn('Feedback.OnRightClick(', minimap)
            with self.assertRaises(ValueError):
                prepare_queue.apply(lab)
            self.assertEqual((lab / 'TABMP/Patches.cs').read_text(encoding='utf-8'), patches)
        host = (HERE / 'CloudHost.cs').read_text(encoding='utf-8')
        self.assertEqual(host.count('排队指令都不会写入存档'), 1)
        self.assertIn('尚未执行的排队指令不会写入存档', host)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_refused_click_does_not_consume_the_next_placement(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / 'Program.cs').write_text(program(), encoding='utf-8')
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


def program():
    with TemporaryDirectory() as directory:
        root = Path(directory)
        prepare(root)
        patches = (root / 'TABMP/Patches.cs').read_text(encoding='utf-8')
        execute = patches[patches.index('hudSnapshot.Flag = false;'):patches.index('Log.Debug("Captured HudExecute')]
        execute = execute[:execute.rindex('if (Config.Current')]
        mouse = patches[patches.index('private static bool HudMouseDown_Prefix('):]
        mouse = mouse[mouse.index('{') + 1:mouse.index('if (__0 == DXMouseState.TButton.Middle')]
        right = patches[patches.index('private static bool HudRightClick_Prefix('):]
        right = right[right.index('if (ReplayClock.NativeSeat)'):right.index('if (Config.Current')]
        desktop = (HERE / 'DesktopSeat.cs').read_text(encoding='utf-8')
        methods = desktop[desktop.index('internal void NativeOrderHeld()'):desktop.index('void JoinSeat()')]
        drag = patches[patches.index('private sealed class PausedDrag'):patches.index('/// <summary>Counters for the log')]
        connection = (root / 'SeatConnection.cs').read_text()
        pause = connection[connection.index('enum Hold {'):connection.index('int offeredMayorRound;')]
        manual = connection[connection.index('Action<uint> manual ='):connection.index('byte[] pendingOffer')]
        return (HARNESS.replace('/* execute */', execute).replace('/* right */', right)
                .replace('/* methods */', methods).replace('/* mouse */', mouse)
                .replace('/* drag */', drag).replace('/* pause */', pause).replace('/* manual */', manual))


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
enum CmdKind { HudExecute, HudRightClick, CancelOrder, RepairAll }
class DXMouseState {
    public enum TButton { Left, Right }
    public static DXMouseState Current = new();
    public List<TButton> Buttons = new() { TButton.Left };
}
class ReplayClock { public static bool NativeSeat = true, SmoothSeat = true; }
class NativeSlot {
    public static bool Available = true;
    public static bool Bind(object command, HudSnapshot input, ref byte[] data) => Available;
}
class NativeDispatch { public const string SlotChanged = "slot changed"; }
class AuthorityWire { public const int NativeSelectionLimit = 4096, PendingLimit = 16; }
class Hud { public static bool IsPlacement(object command) => command != null; }
class Log { public static void Info(string text) {} }
class Mayors { public static int RoomRound => 0; }
class Feedback {
    public static int played;
    public static bool OnCommand(object hud, object command, HudSnapshot input) { played++; return true; }
    public static bool OnRightClick(object hud, HudSnapshot input) { played++; return true; }
}
class HudSnapshot {
    public int CommandId = 7, Extra = 1;
    public ulong[] Selection = new ulong[] { 123 };
    public (PointF Pos, SizeF Size, PointF Origin, ulong Entity) Target;
    public ulong MouseEntity;
    public bool Flag;
    public byte[] Serialize() => BitConverter.GetBytes(Extra);
}
class SeatConnection {
    public const int PauseOrderLimit = 256;
    readonly bool native = true;
    /* pause */
    void ReplyToPause(uint serial) {}
    public void Manual() {
        long last = 0;
        /* manual */
        manual(1);
    }
    public SeatConnection() { Manual(); }
    public bool HostPaused {
        get => hold == Hold.Manual;
        set { if (value) Manual(); else hold = Hold.Running; }
    }
    public bool Reconnecting, QueueFull = true;
    public string Failure;
    public long EndedAt;
    public bool Voting, Saving, PauseBacklog = true;
    public bool CanQueueOrders => !Voting && !Saving && !Reconnecting && (!HostPaused || PauseBacklog);
    public int Slot => 1;
    public int Unsent => 0;
    public int InFlight;
    public bool Submit(CmdKind kind, byte[] packet, Func<bool> effect) {
        if (QueueFull || Reconnecting) return false;
        InFlight++;
        return BitConverter.ToInt32(packet) == 1 && effect();
    }
}
class Session {
    public static Session Instance = new();
    readonly SeatConnection seat = new(), ticket = new();
    internal object NativePlacementPause => seat?.PlacementPause;
    bool AcceptSeatOrders => seat.CanQueueOrders;
    int checkedTick, submitted, notices, legacy;
    int _lastTick = 100;
    public double Now;
    string Notice;
    DateTime NoticeUntil;
    void ShowNotice(string text, int ms) {
        Notice = text;
        NoticeUntil = DateTime.UtcNow.AddMilliseconds(ms);
        notices++;
    }
    void QueueCommand(CmdKind kind, byte[] bytes) {
        if (BitConverter.ToInt32(bytes) != 257) throw new Exception("legacy feedback flag");
        legacy++;
    }
    /* methods */
    bool held = true;
    bool MouseHeld() => held;
    void MouseDown(DXMouseState.TButton __0) {
        /* mouse */
    }
    bool NewPress(int x) {
        MouseDown(DXMouseState.TButton.Left);
        held = false;
        bool accepted = Click(x);
        held = true;
        return accepted;
    }
    int tails;
    void LocalCommandUiTail(object hud, object value) { tails++; }
    static byte[] _lastCapture;
    double _lastCaptureAt;
    /* drag */
    object hud = new(), command = new();
    public SizeF size;
    public PointF origin;
    public ulong entity = 123, hovered, selected = 123;
    public int commandId = 7;
    bool Click(int x, bool right = false) {
        Now++;
        object __instance = hud, value = command;
        var hudSnapshot = new HudSnapshot { Target = (new PointF(x,0), size, origin, entity),
            CommandId = commandId, Selection = new []{selected}, MouseEntity = hovered };
        if (right) {
            /* right */
            return true;
        }
        /* execute */
        LocalCommandUiTail(__instance, value);
        return true;
    }
    static void Check(bool condition) { if (!condition) throw new Exception("incorrect HUD result"); }
    static void Main() {
        var s = Instance;
        Check(!s.Click(101) && !s.Click(101) && !s.Click(101, true));
        Check(s.notices == 1 && s.Notice.Contains("暂停指令队列已满") && s.tails == 0 && Feedback.played == 0);
        s.seat.PauseBacklog = false;
        s.NativeOrderHeld(); Check(s.Notice.Contains("自动等待"));
        s.seat.HostPaused = false;
        s.NativeOrderHeld(); Check(s.Notice.Contains("16 条指令在途"));
        s.seat.Voting = true;
        s.NativeOrderHeld(); Check(s.Notice.Contains("执政官投票"));
        s.seat.Voting = false;
        s.seat.Saving = true;
        s.NativeOrderHeld(); Check(s.Notice.Contains("正在保存"));
        s.seat.Saving = false;
        s.checkedTick = -1;
        s.NativeOrderHeld(); Check(s.Notice.Contains("尚未开始"));
        s.checkedTick = 0;
        s.seat.HostPaused = s.seat.PauseBacklog = true;
        s.seat.QueueFull = false;
        Check(s.Click(101) && !s.Click(101) && s.Click(102));
        Check(s.submitted == 2 && Feedback.played == 2 && s.tails == 3);
        s.seat.Reconnecting = true;
        Check(!s.Click(103) && s.Notice.Contains("恢复连接") && Feedback.played == 2);
        s.seat.Reconnecting = false;
        Check(s.Click(103) && s.Click(104, true) && Feedback.played == 4 && s.submitted == 4);
        // A held wall preview must not add another request each second.
        Check(s.NewPress(200));
        for (int i = 0; i < 180; ++i) { s.Now += 15.67; Check(!s.Click(200)); }
        s.MouseDown(DXMouseState.TButton.Right);
        Check(!s.Click(200) && s.submitted == 5 && Feedback.played == 5);
        // Changing tiles and clicking again (even within a second) are new inputs.
        Check(s.Click(201) && !s.Click(201) && s.NewPress(201) && !s.Click(201));
        Check(s.submitted == 7 && Feedback.played == 7);
        // A long pause/resume gap is not a release. Nor is a voting break.
        s.seat.HostPaused = false;
        s.Now += 30000;
        Check(!s.Click(201) && s.Click(202));
        s.seat.Voting = true;
        Check(!s.Click(203) && s.Notice.Contains("执政官投票"));
        s.Now += 30000;
        s.seat.Voting = false;
        s.seat.HostPaused = true;
        Check(!s.Click(202) && s.Click(203));
        s.seat.QueueFull = true;
        Check(!s.NewPress(203) && !s.Click(203) && s.submitted == 9 && Feedback.played == 9);
        s.seat.QueueFull = false;
        Check(s.Click(203) && !s.Click(203) && s.submitted == 10 && Feedback.played == 10);
        // One gesture, including non-adjacent revisits and pause keepalives.
        Check(s.NewPress(301) && s.Click(302));
        s.seat.Manual();
        Check(!s.Click(301) && !s.Click(302) && s.submitted == 12 && Feedback.played == 12);
        Check(s.NewPress(301) && s.Click(302) && !s.Click(301));
        CancelPausedDrag();
        Check(s.Click(302) && !s.Click(302));
        // A different rectangle, target, selected builder or HUD/command
        // object is never hidden by a matching text key for the same cell.
        s.size = new SizeF(1,3);
        Check(s.Click(302) && !s.Click(302));
        s.origin = new PointF(8,10);
        Check(s.Click(302) && !s.Click(302));
        ++s.entity;
        Check(s.Click(302) && !s.Click(302));
        ++s.hovered;
        Check(s.Click(302) && !s.Click(302));
        ++s.selected;
        Check(s.Click(302) && !s.Click(302));
        s.command = new object();
        Check(s.Click(302) && !s.Click(302));
        s.hud = new object();
        Check(s.Click(302) && !s.Click(302));
        ++s.commandId;
        Check(s.Click(302) && !s.Click(302));
        // Resume without issuing anything, then pause again. The previous
        // pause marker must not suppress the next gesture.
        s.seat.HostPaused = false;
        s.seat.HostPaused = true;
        Check(s.Click(302) && s.Click(303) && !s.Click(302));
        s.seat.HostPaused = false;
        Check(s.Click(302) && s.Click(303) && s.Click(302) && _pausedDrag == null);
        s.seat.HostPaused = true;
        s.origin = new PointF(4,7);
        Check(s.Click(302) && !s.Click(302));
        s.seat.HostPaused = false;
        Check(s.Click(303));
        s.command = new object();
        s.seat.HostPaused = true;
        Check(s.Click(303) && !s.Click(303));
        Check(s.NewPress(400));
        for (int i=1; i<SeatConnection.PauseOrderLimit; ++i) Check(s.Click(400+i));
        Check(!s.Click(400) && !s.Click(655));
        s.seat.QueueFull = true;
        Check(!s.Click(656) && !s.Click(400));
        s.seat.QueueFull = false;
        Check(!s.Click(400) && !s.Click(655));
        Check(s.NewPress(656) && s.Click(400) && !s.Click(656));
        Check(s.submitted == Feedback.played);
        // Losing the target before dispatch must not consume this gesture,
        // play the effect or block the next valid click on the same tile.
        int before = s.submitted;
        NativeSlot.Available = false;
        Check(!s.NewPress(701) && s.Notice == NativeDispatch.SlotChanged);
        Check(s.submitted == before && Feedback.played == before);
        NativeSlot.Available = true;
        Check(s.Click(701) && !s.Click(701) && s.submitted == before + 1);
        int submitted = s.submitted;
        ReplayClock.NativeSeat = false;
        s.seat.QueueFull = true;
        Check(s.Click(105) && !s.NewPress(105));
        s.Now += 1100;
        Check(s.Click(105) && s.Click(106, true) && s.legacy == 3 && s.submitted == submitted);
    }
}
'''
