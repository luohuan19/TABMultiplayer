"""Exercise local wonder layout and dismissal without any modal or building API."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class NativeWonderTests(TestCase):
    def test_clip_lookup(self):
        mod = Path(__file__).resolve().parents[2] / 'mod' / 'TABMP.LS2'
        for suffix in ('', '.steam'):
            rows = (mod / f'TABMP.namemap{suffix}.tsv').read_text().splitlines()
            self.assertIn("S\tGClass60+GClass88::smethod_128\t", rows)
            self.assertTrue(any(row.startswith("T\tGClass60+GClass88\t") for row in rows))
            self.assertIn("S\tZX.GUI.ZXWindow::get_OContent\t", rows)
            self.assertIn("S\tZX.GUI.ZXWindow::method_8\tZX.GUI.ZXWindow+TButtonPosition|"
                          "System.String|ZX.IZXHelp|DXVision.DXKeys|System.Int32", rows)
            for name in ("TWindowType::MessageBox", "TButtonPosition::Center"):
                self.assertIn("F\tZX.GUI.ZXWindow+" + name + "\t" + name.split("::")[1], rows)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_card(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(Path(__file__).with_name('NativeWonder.cs'), root / 'NativeWonder.cs')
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
using DXVision;
using DXVision.GUI;
using TABMP.Game;
using TABMP.MP;
using TABMP.Sim;

namespace DXVision
{
    enum DXKeys { None }
    class DXGame { public DXScene Scene; }
    class DXScene
    {
        public static DXScene Current = new();
        public static float ScreenVirtualRatio = 1;
        public static Rectangle ScreenArea = new(0, 0, 1920, 1080);
        public bool Fail;
        public Window Panel;
        public DXObject_ProjectClip CurrentClip => Panel?.Content.Child as DXObject_ProjectClip;
        public void AddObjectSafe(DXObject o)
        {
            if (CurrentClip != null) throw new Exception("Second card");
            Panel = (Window)o;
            o.Scene = this;
            if (Fail) throw new Exception("Scene retiring");
        }
    }
    class DXObjectState
    {
        public enum TAreaStyle { Normal, AreaInPixels }
        public TAreaStyle AreaStyle;
    }
    class DXObject
    {
        public enum TPixelVisibilityMode { Normal, Invisible }
        public TPixelVisibilityMode PixelVisibilityMode;
        public DXObjectState State = new();
        public string ID;
        public bool Visible = true;
        public int Z;
        public float X, Y, Width, Opacity = 1;
        public float Height;
        public float Bottom => Y + Height;
        public SizeF Size
        {
            get => new(Width, Height);
            set { Width = value.Width; Height = value.Height; }
        }
        public virtual void SetSizeApplyingAnchors(SizeF size) => Size = size;
        public DXObject Parent, Child;
        public void AddObject(DXObject o) { Child = o; o.Parent = this; }
        public DXScene Scene;
        public void RemoveFromScene()
        {
            Scene.Panel = null;
            Scene = null;
        }
    }
    class DXObject_ProjectClip : DXObject
    {
        public Dictionary<string,string> Text = new();
        public List<DXObject> DescendantsZAscending = new();
        public void ChangeObjectText(string id, string text)
        {
            if (!DescendantsZAscending.Any(o => o.ID == id)) throw new Exception("Missing label");
            Text.Add(id, text);
        }
    }
    class DXProjectClip
    {
        public string Omit;
        public Size Size = new(418, 520);
        public DXObject_ProjectClip GetDXObject(float scale, int time)
        {
            if (time != 0) throw new Exception("Wrong starting time");
            var o = new DXObject_ProjectClip { Width = Size.Width * scale, Height = Size.Height * scale };
            foreach (string id in new[] { "@BackgroundBonus", "@BackgroundImage", "@BackgroundImageBottom",
                "TheTransmutator", "TheSpire", "TheVictorious", "@Description", "@Bonus", "OrnamentVictorianA3",
                "@Name", "TheGreatTelescope1", "TheGreatTelescope2", "TheGreatTelescope3", "TheAcademy",
                "TheCrystalPalace", null })
                if (Omit == null || Omit != id) o.DescendantsZAscending.Add(new() { ID = id });
            return o;
        }
    }
}
namespace DXVision.GUI
{
    class DXModalScreen { public static bool IsInModal; }
    class DXButton : DXObject
    {
        public bool Enabled = true, KeyboardInteractionEnabled = true, MouseClickInteractionEnabled;
        public event Action<DXButton> Activated;
        public Action<DXButton> Handler => Activated;
        public void Click() => Activated?.Invoke(this);
    }
    class Window : DXObject
    {
        public enum Kind { BigWindow, MessageBox }
        public enum Position { Left, Center, Right }
        public static bool MissingButton, BadAnchors;
        public class Frame : DXObject_ProjectClip
        {
            public DXButton Button = new();
            public override void SetSizeApplyingAnchors(SizeF size)
            {
                if (!BadAnchors) Button.Y += size.Height - Height;
                Size = size;
            }
        }
        public Frame Border = new();
        public DXObject Content = new();
        public Window(string title, Kind type)
        {
            if (type != Kind.MessageBox || title != "奇观") throw new Exception("Wrong frame");
            float s = DXScene.ScreenVirtualRatio;
            AddObject(Border);
            Border.Size = new(500*s, 280*s);
            Border.AddObject(Content);
            Content.Size = new(418*s, 154*s);
            Content.Y = 67*s;
            Border.Button.Parent = Border;
            Border.Button.Y = 242*s;
            Border.Button.Height = 55*s;
        }
        public DXObject GetContent() => Content;
        public DXButton Configure(Position p, string text, object help, DXKeys key, int hue)
        {
            if (p != Position.Center || text != "关闭" || help != null || key != DXKeys.None || hue != -120)
                throw new Exception("Wrong button");
            return MissingButton ? null : Border.Button;
        }
    }
}
namespace TABMP.Sim
{
    class SimContext { public static bool InSim; }
    class Driver { public static bool InTick; public static double WallMs; }
}
namespace TABMP.Game
{
    static class G
    {
        public static DXProjectClip Art = new();
        public static DXProjectClip GetClip() => Art;
        public static Type T(string name) => name switch
        {
            "ZX.GUI.ZXWindow" => typeof(Window),
            "ZX.GUI.ZXWindow+TButtonPosition" => typeof(Window.Position),
            "ZX.GUI.ZXWindow+TWindowType" => typeof(Window.Kind),
            _ => throw new Exception("Unexpected game type")
        };
        public static MethodInfo M(string name) => name switch
        {
            "GClass60+GClass88::smethod_128" => typeof(G).GetMethod("GetClip"),
            "ZX.GUI.ZXWindow::get_OContent" => typeof(Window).GetMethod("GetContent"),
            "ZX.GUI.ZXWindow::method_8" => typeof(Window).GetMethod("Configure"),
            _ => throw new Exception("Unexpected game call")
        };
    }
    class Log { public static void Warn(string _) {} public static void Info(string _) {} }
}
namespace TABMP.MP
{
    class Mayors { public static bool NativeModalPause; }
    class NativeNoticeText { public static string Local(string s) => s == "Close" ? "关闭" : s == "Wonder" ? "奇观" : s; }
    class ReplayClock { public static bool NativeSeat = true, TestSeat; }
}
class Program
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    static bool Show() => NativeWonder.TryShow("TheAcademy", "学院", null, "经验");
    static void Main()
    {
        var scene = DXScene.Current;
        var game = new DXGame { Scene = scene };
        foreach (string id in new[] { "TheGreatTelescope", "TheAcademy", "TheSpire",
                                      "TheVictorious", "TheCrystalPalace", "TheTransmutator" })
        {
            NativeWonder.Update(game);
            string bonus = id == "TheGreatTelescope" ? null : "额外奖励";
            Check(NativeWonder.TryShow(id, "名称", "说明", bonus), "No card for " + id);
            var card = scene.Panel;
            var clip = scene.CurrentClip;
            var close = card.Border.Button;
            Check(card.Height == card.Border.Height && close.Visible && close.MouseClickInteractionEnabled &&
                  !close.KeyboardInteractionEnabled && close.Handler != null && close.Y >= card.Content.Y + clip.Bottom &&
                  card.Y + close.Bottom <= DXScene.ScreenArea.Height, "Missing or overlapping button");
            Check(card.State.AreaStyle == DXObjectState.TAreaStyle.AreaInPixels &&
                  clip.PixelVisibilityMode == DXObject.TPixelVisibilityMode.Invisible &&
                  clip.DescendantsZAscending.All(o => o.PixelVisibilityMode == DXObject.TPixelVisibilityMode.Invisible),
                  "Card could intercept clicks");
            Check(clip.Text.Count == 3 && clip.Text["@Name"] == "名称" && clip.Text["@Description"] == "说明" &&
                  clip.Text["@Bonus"] == (bonus ?? ""), "Missing or stale local text");
            Check(clip.DescendantsZAscending.All(o => o.Visible == (o.ID?.StartsWith("The") != true ||
                  o.ID.StartsWith(id))), "Incorrect layer selection");
            Check(!Show() && scene.Panel == card, "Overwrote active card");
            Driver.WallMs += 900;
            NativeWonder.Update(game);
            Check(card.Visible && card.Opacity == 1 && card.X > 0 && card.Y > 0 &&
                  card.X + card.Width <= DXScene.ScreenArea.Width && card.Y + card.Height <= DXScene.ScreenArea.Height,
                  "Hidden or clipped");
            Driver.WallMs += 4900;
            NativeWonder.Update(game);
            Check(card.Opacity > 0 && card.Opacity < 1, "Missing fade out");
            Driver.WallMs += 200;
            NativeWonder.Update(game);
            Check(!card.Visible && card.Scene == null && scene.Panel == null && close.Handler == null,
                  "Card outlived timeout");
            Check(Show(), "Cannot reopen");
            var button = scene.Panel.Border.Button;
            var oldCallback = button.Handler;
            button.Click();
            Check(scene.Panel != null, "Detached during input dispatch");
            NativeWonder.Update(game);
            Check(scene.Panel == null && button.Handler == null, "Manual close failed");
            Check(Show(), "Close left stale card");
            oldCallback(button);
            NativeWonder.Update(game);
            Check(scene.Panel != null, "Stale button closed the new card");
            NativeWonder.Clear();
        }
        ReplayClock.NativeSeat = false; Check(!Show(), "Host received card"); ReplayClock.NativeSeat = true;
        ReplayClock.TestSeat = true; Check(!Show(), "Headless seat received card"); ReplayClock.TestSeat = false;
        SimContext.InSim = true; Check(!Show(), "In simulation"); SimContext.InSim = false;
        Driver.InTick = true; Check(!Show(), "During tick"); Driver.InTick = false;
        Check(Show(), "New construction was suppressed");
        Mayors.NativeModalPause = true;
        NativeWonder.Update(game);
        Check(scene.CurrentClip == null && !Show(), "Election overlap");
        Mayors.NativeModalPause = false;
        DXModalScreen.IsInModal = true; Check(!Show(), "Modal overlap"); DXModalScreen.IsInModal = false;
        foreach (string missing in new[] { "@Name", "@Description", "@Bonus", "TheAcademy" })
        {
            G.Art.Omit = missing;
            Check(!Show() && scene.CurrentClip == null, "Displayed incomplete clip");
        }
        G.Art.Omit = null;
        DXScene.ScreenArea = new(0, 0, 1024, 660);
        Check(!Show() && scene.Panel == null, "Partially clipped button");
        DXScene.ScreenArea = new(0, 0, 1920, 1080);
        Window.MissingButton = true;
        Check(!Show() && scene.Panel == null, "Displayed without a button");
        Window.MissingButton = false;
        Window.BadAnchors = true;
        Check(!Show() && scene.Panel == null, "Button overlaps art");
        Window.BadAnchors = false;
        scene.Fail = true;
        Check(!Show() && scene.CurrentClip == null, "Leaked partial attachment");
        scene.Fail = false;
        Check(Show() && scene.CurrentClip.Text["@Description"] == "", "Did not recover");
        DXScene.ScreenArea = new(0, 0, 800, 600);
        DXScene.ScreenVirtualRatio = .625f;
        NativeWonder.Update(game);
        Check(scene.CurrentClip == null && Show(), "Resolution change retained stale card");
        DXScene.Current = new DXScene();
        NativeWonder.Update(game);
        Check(scene.CurrentClip == null, "Card retained old scene");
    }
}
'''
