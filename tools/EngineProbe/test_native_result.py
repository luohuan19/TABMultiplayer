"""The final panel consumes the same one-shot summary as the fallback."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class NativeResultTests(TestCase):
    def test_clip_lookup(self):
        mod = Path(__file__).resolve().parents[2] / 'mod' / 'TABMP.LS2'
        for suffix in ('', '.steam'):
            rows = (mod / f'TABMP.namemap{suffix}.tsv').read_text().splitlines()
            self.assertIn("S\tGClass60+GClass88::smethod_98\t", rows)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_result(self):
        # Share the native end hook, MessageBox and authority flags from
        # the colony stream test. Supply a display-only scene here.
        from test_native_colony import HARNESS as colony
        hooks, marker, _ = colony.partition('namespace DXVision\n')
        self.assertTrue(marker)
        with TemporaryDirectory() as directory:
            root = Path(directory)
            for source in ('NativeEnd.cs', 'NativeResult.cs'):
                shutil.copyfile(Path(__file__).with_name(source), root / source)
            (root / 'Hooks.cs').write_text(hooks)
            (root / 'Program.cs').write_text(HARNESS)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using DXVision;
using TABMP;
using TABMP.Game;
using TABMP.MP;
using TABMP.Sim;

namespace DXVision
{
    class DXGame { public static DXGame Current = new(); public bool Focused = true; public DXScene Scene; }
    enum DXKeys { Enter }
    class DXMouseState
    {
        public enum TButton { Left }
        public static DXMouseState Current = new();
        public List<TButton> Buttons = new();
        public Point WindowPosition;
    }
    class DXScene
    {
        public static DXScene Current = new();
        public static float ScreenVirtualRatio = 1;
        public static Rectangle ScreenArea = new(0, 0, 1920, 1080);
        public DXObject_ProjectClip Attached;
        public bool Fail;
        public void AddObjectSafe(DXObject_ProjectClip view)
        {
            if (Attached != null) throw new Exception("Double attach");
            Attached = view;
            view.Scene = this;
            if (Fail) throw new Exception("Lost scene");
        }
    }
    class DXObjectState
    {
        public enum TAreaStyle { Normal, AreaInPixels }
        public TAreaStyle AreaStyle;
    }
    class DXObject
    {
        public string ID;
        public bool Visible = true, MouseClickInteractionEnabled;
        public event Action<DXObject> MouseLeftDown, MouseLeftUp, MouseRightDown, MouseRightUp, MouseDoubleClick;
        public bool ConsumesClicks()
        {
            if (!MouseClickInteractionEnabled) return false;
            foreach (var action in new[] { MouseLeftDown, MouseLeftUp, MouseRightDown, MouseRightUp, MouseDoubleClick })
            {
                if (action == null) return false;
                action(this);
            }
            return true;
        }
    }
    class DXObject_ProjectClip : DXObject
    {
        public DXObjectState State = new();
        public DXScene Scene;
        public float X, Y, Width, Height, Opacity;
        public int Z;
        public List<DXObject> DescendantsZAscending = new();
        public Dictionary<string,string> Text = new();
        public void ChangeObjectText(string id, string value)
        {
            if (!DescendantsZAscending.Any(o => o.ID == id)) throw new Exception("Unknown label");
            Text.Add(id, value);
        }
        public void RemoveFromScene() { Scene.Attached = null; Scene = null; }
    }
    class DXProjectClip
    {
        public Size Size = new(750, 435);
        public string Missing;
        public DXObject_ProjectClip GetDXObject(float scale, int time)
        {
            if (time != 0) throw new Exception("Wrong frame");
            var view = new DXObject_ProjectClip { Width = Size.Width * scale, Height = Size.Height * scale };
            foreach (var id in new[] { "@Title", "@MessageLabel", "@StatsLabel", "@MaxPopulationLabel",
                "@InfectedKilledLabel", "@SoldiersDeadLabel", "@ColonistsInfectedLabel", "@ScoreLabel",
                "@ScoreFactorLabel", "@MaxPopulationValue", "@InfectedKilledValue", "@ScoreFactorValue",
                "@SoldiersDeadValue", "@ColonistsInfectedValue", "@ScoreValue", "Background" })
                if (id != Missing) view.DescendantsZAscending.Add(new() { ID = id });
            for (int i = 1; i <= 6; i++) view.DescendantsZAscending.Add(new() { ID = "Blood_Stain_A" + i });
            return view;
        }
    }
}
namespace TABMP.Sim { class Driver { public static double WallMs; } }
namespace TABMP.MP
{
    class Replay { public static bool Down; public static bool IsRealKeyDown(DXKeys key) => Down; }
}
namespace TABMP.Game
{
    class Log { public static void Warn(string _) {} public static void Info(string _) {} }
    enum Outcome { Playing, Won, Lost }
    class Level
    {
        public Outcome zxlevelEndStatusType_0 = Outcome.Playing;
        public int ColonyDays => 53;
        public int ColonyHourOfDay => 7;
        public int Population = 780;
        public int method_23() => Population;
        public int MaxColonists => 940;
        public int NZombiesDead => 457;
        public int NSoldiersDead => 22;
        public int NColonistsDead => 66;
        public int NColonistsInfected => 33;
    }
    static class G
    {
        public static DXProjectClip Clip = new();
        public static DXProjectClip GetClip() => Clip;
        public static FieldInfo F(string name) => typeof(Level).GetField(name.Split("::")[1]);
        public static Type T(string name) => typeof(Outcome);
        public static MethodInfo M(string name) => name == "GClass60+GClass88::smethod_98" ?
            typeof(G).GetMethod("GetClip") : typeof(Level).GetMethod(name.Split("::")[1]) ??
            throw new Exception("Unexpected game call");
    }
}
class Program
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    static void Main()
    {
        ReplayClock.NativeSeat = true;
        var scene = DXGame.Current.Scene = DXScene.Current;
        var level = new Level();
        Check(!NativeResult.TryShow("Won") && !NativeResult.Update(), "Predicted result");
        NativeEnd.Remember("Won", level);
        level.Population = 0;
        ReplayClock.TestSeat = true;
        Check(!NativeResult.TryShow("Won"), "Headless display");
        ReplayClock.TestSeat = false;
        Check(!NativeResult.TryShow("Lost") && NativeResult.TryShow("Won"), "Confirmation mismatch");
        var view = scene.Attached;
        var text = view.Text;
        Check(view.ConsumesClicks() && view == scene.Attached, "Click leaked or bypassed focus/release guard");
        Check(view.Visible && view.X > 0 && view.Y > 0 && view.Opacity == 1 &&
            view.DescendantsZAscending.All(o => o.Visible != o.ID.StartsWith("Blood_Stain_A")),
            "Wrong win art or placement");
        Check(text.Count == 15 && text["@Title"] == "胜利" && text["@MessageLabel"].Contains("回车") &&
            text["@StatsLabel"].Contains("53 天 7 小时") && text["@MaxPopulationValue"] == "940" &&
            text["@InfectedKilledValue"] == "457" && text["@SoldiersDeadValue"] == "22" &&
            text["@ColonistsInfectedValue"] == "33" && text["@ScoreLabel"] == "当前人口" &&
            text["@ScoreValue"] == "780" && text["@ScoreFactorLabel"] == "居民死亡" &&
            text["@ScoreFactorValue"] == "66", "Unconfirmed or stale statistics");
        NativeEnd.Show("Won");
        Check(MessageBox.Calls == 0, "Duplicate summary");
        Replay.Down = true;
        Driver.WallMs = 1000;
        Check(NativeResult.Update(), "Held Enter");
        Replay.Down = false;
        Check(NativeResult.Update(), "Released Enter");
        DXGame.Current.Focused = false;
        Replay.Down = true;
        Check(NativeResult.Update(), "Unfocused");
        DXGame.Current.Focused = true;
        Check(NativeResult.Update(), "Refocus");
        Replay.Down = false;
        Check(NativeResult.Update(), "Released after focus");
        Replay.Down = true;
        Check(!NativeResult.Update() && !NativeResult.Update() && !NativeResult.TryShow("Won") &&
            scene.Attached == null && !view.Visible, "Did not close exactly once");
        Replay.Down = false;
        NativeEnd.Remember("Lost", level, 12345, 1.25f);
        Check(NativeResult.TryShow("Lost") && scene.Attached.Text["@Title"] == "失败" &&
            scene.Attached.DescendantsZAscending.All(o => o.Visible), "Wrong defeat art");
        text = scene.Attached.Text;
        Check(text["@ScoreLabel"] == "得分" && text["@ScoreValue"] == 12345.ToString("N0") &&
            text["@ScoreFactorLabel"] == "分数倍率" && text["@ScoreFactorValue"] == 1.25f.ToString("0.##%") &&
            text["@StatsLabel"].Contains("当前人口 0") && text["@StatsLabel"].Contains("居民死亡 66") &&
            text["@MessageLabel"].Contains("退出游戏"), "Missing authority score or confirmed counts");
        var mouse = DXMouseState.Current;
        mouse.WindowPosition = new Point(960, 540);
        Check(NativeResult.Update(), "Too early");
        mouse.Buttons.Add(DXMouseState.TButton.Left);
        Driver.WallMs += 1000;
        Check(NativeResult.Update(), "Held click");
        mouse.Buttons.Clear();
        Check(NativeResult.Update(), "Mouse release");
        mouse.WindowPosition = new Point(5, 5);
        mouse.Buttons.Add(DXMouseState.TButton.Left);
        Check(NativeResult.Update(), "Clicked outside");
        mouse.WindowPosition = new Point(960, 540);
        Check(NativeResult.Update(), "Drag into view");
        mouse.Buttons.Clear();
        Check(NativeResult.Update(), "End drag");
        mouse.Buttons.Add(DXMouseState.TButton.Left);
        Check(!NativeResult.Update() && scene.Attached == null, "Click did not close");
        DXScene.ScreenArea = new(0, 0, 640, 480);
        NativeEnd.Remember("Won", level, 0, .125f);
        Check(NativeResult.TryShow("Won"), "No score at a narrow resolution");
        text = scene.Attached.Text;
        Check(text["@ScoreValue"] == "0" && text["@ScoreFactorValue"] == .125f.ToString("0.##%") &&
            text["@MessageLabel"] == "按回车或点击面板退出游戏。" && !text["@StatsLabel"].Contains("人口"),
            "Zero score, fractional factor or narrow-screen exit prompt");
        mouse.Buttons.Clear();
        Driver.WallMs += 500;
        Check(NativeResult.Update(), "Unexpected early close");
        Replay.Down = true;
        Check(!NativeResult.Update(), "Narrow-screen confirmation");
        Replay.Down = false;
        NativeEnd.Remember("Lost", level, 101, 2.625f);
        G.Clip.Missing = "@ScoreFactorLabel";
        Check(!NativeResult.TryShow("Lost") && scene.Attached == null, "Incomplete labels");
        G.Clip.Missing = null;
        scene.Fail = true;
        Check(!NativeResult.TryShow("Lost") && scene.Attached == null, "Partial attach leaked");
        NativeEnd.Show("Lost");
        NativeEnd.Show("Lost");
        Check(MessageBox.Calls == 1 && MessageBox.Body.Contains("457") && MessageBox.Caption.Contains("失败") &&
            MessageBox.Body.Contains("101") && MessageBox.Body.Contains(2.625f.ToString("0.##%")),
            "One-shot fallback missing");
        NativeEnd.Remember("Won", level);
        NativeEnd.Reset();
        Check(!NativeResult.TryShow("Won") && level.zxlevelEndStatusType_0 == Outcome.Playing,
            "Reused stale result or changed game outcome");
    }
}
'''
