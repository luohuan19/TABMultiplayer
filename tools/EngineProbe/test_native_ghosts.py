"""Run the generated placement overlay against counted DXObject setters."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import test_native_dispatch as dispatch


class NativeGhostTests(TestCase):
    def test_native_wiring(self):
        with TemporaryDirectory() as tmp:
            lab = dispatch.generated(Path(tmp))
            source = (lab / 'TABMP.MP/Ghosts.cs').read_text()
            self.assertIn('item.Key == (ReplayClock.NativeSeat ? s.NativeIndex : s.Me)', source)
            self.assertIn('if (ReplayClock.NativeSeat) s.NativeGhost(', source)
            self.assertIn('else s.CoopSendGhost(s.Me,', source)
            self.assertIn('Ghosts.Frame(this);', (lab / 'NativeParticipants.cs').read_text())

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_incremental_updates(self):
        with TemporaryDirectory() as tmp:
            lab = dispatch.generated(Path(tmp))
            root = Path(tmp) / 'test'
            root.mkdir()
            shutil.copyfile(lab / 'TABMP.MP/Ghosts.cs', root / 'Ghosts.cs')
            (root / 'Program.cs').write_text(HARNESS)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (root / 'NuGet.Config').write_text(
                '<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(['dotnet', 'run', '-c', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using TABMP.MP;
using DXVision;

namespace DXVision {
    class DXObject {
        public static int areas, visibility, hues;
        RectangleF area;
        bool visible = true;
        float hue;
        public RectangleF Area { get => area; set { areas++; area = value; } }
        public bool Visible { get => visible; set { visibility++; visible = value; } }
        public float HueRotation { get => hue; set { hues++; hue = value; } }
        public DXObject(string name = null) {}
        public DXObject Scene;
        public List<DXObject> Children = new();
        public void AddObject(DXObject child) { Children.Add(child); child.Scene = this; }
        public void RemoveFromParent() { Scene?.Children.Remove(this); Scene = null; }
        public SizeF Size;
        public float X, Y, Opacity, Saturation, ImageAreaFactor;
        public bool InheritImageAttributes;
        public enum TBlendMode { Normal }
        public TBlendMode BlendMode;
        public DXImage Image;
        public RectangleF ImageArea;
        public DXClip Animation = new();
    }
    class DXImage { public static DXImage FromColor(Color color) => new(); }
    class DXClip {
        public bool FollowGameSpeed;
        public DXRange<float?> RangeOpacity;
        public DXClip NewClip(bool loop) => this;
        public DXClip NewTransition(int delay) => this;
    }
    class DXRange<T> { public DXRange(T a, T b) {} }
    class DXIsometricGridObject {
        public static DXIsometricGridObject Current;
        public DXObject IsometricMiddle = new();
    }
}
namespace TABMP.Game {
    static class Hud {
        public static object Current() => null;
        public static bool IsPlacement(object command) => false;
    }
    static class G { public static FieldInfo F(string spec) => null; }
    static class Log {
        public static void Warn(string s) {
            if (!s.StartsWith("Ghosts (tile image)")) throw new Exception(s);
        }
    }
}
namespace TABMP.MP {
    static class ReplayClock { public static bool NativeSeat; }
    public class Session {
        public int Me = 0, NativeIndex = 4;
        public Session Cfg => this;
        public bool ShowGhosts = true, OrderMarkers = true;
        public void NativeGhost(bool on, RectangleF a, bool valid, ulong lo, ulong hi) => throw new Exception();
        public void CoopSendGhost(int p, bool on, string t, RectangleF a, bool valid, ulong lo, ulong hi) => throw new Exception();
    }
}
class Test {
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    static void Writes(int areas, int visibility, int hues) {
        Check((DXObject.areas, DXObject.visibility, DXObject.hues) == (areas, visibility, hues),
              $"Unexpected writes {DXObject.areas}/{DXObject.visibility}/{DXObject.hues}, expected {areas}/{visibility}/{hues}");
        DXObject.areas = DXObject.visibility = DXObject.hues = 0;
    }
    static void Run(bool native) {
        ReplayClock.NativeSeat = native;
        var session = new Session();
        var grid = DXIsometricGridObject.Current = new DXIsometricGridObject();
        var layer = grid.IsometricMiddle;
        var area = new RectangleF(1, 2, 10, 10);
        int player = native ? 0 : 4;
        void Update(bool valid = true, ulong lo = 0, ulong hi = 0, bool on = true) {
            Ghosts.OnMessage(player, on, "", area, valid, lo, hi);
            Ghosts.Frame(session);
        }
        for (int p = 0; p < 5; p++)
            Ghosts.OnMessage(p, true, "", new RectangleF(1+p, 2, 10, 10), true, 0, 0);
        Ghosts.Frame(session);
        Writes(4, 404, 400);
        Check(layer.Children.Count == 4, "own preview shown");
        var foot = layer.Children.Find(f => f.Area.X == 1+player);
        Check(foot != null, "wrong local seat");
        area = foot.Area;
        for (int i = 0; i < 80; i++) Ghosts.Frame(session);
        Update(); // keep-alive
        Writes(0, 0, 0);
        area.X += 5;
        Update();
        Writes(1, 0, 0);
        Check(foot.Area == area, "move");
        Update(true, 1UL << 63, 1);
        Writes(0, 0, 2);
        var tiles = foot.Children;
        Check(tiles[63].HueRotation == -80 && tiles[64].HueRotation == -80, "mask split");
        Update(false);
        Writes(0, 0, 98);
        Update(false, 0, 1);
        Writes(0, 0, 0);
        area.Size = new SizeF(2.1f, 2.9f);
        Update(true, 1);
        Writes(1, 94, 5);
        Check(tiles[0].HueRotation == -80 && tiles[12].Visible && !tiles[13].Visible, "shrink");
        area.Size = new SizeF(16, 20);
        Update(true, 1);
        Writes(1, 94, 94);
        Check(tiles[99].Visible && tiles[99].HueRotation == 0, "grow and clamp");

        session.Cfg.OrderMarkers = false;
        Ghosts.Frame(session);
        Ghosts.Frame(session);
        Writes(0, 4, 0);
        session.Cfg.OrderMarkers = true;
        session.Cfg.ShowGhosts = false;
        Ghosts.Frame(session);
        Writes(0, 0, 0);
        session.Cfg.ShowGhosts = true;
        Ghosts.Frame(session);
        Writes(4, 404, 400);
        Update(on:false);
        Check(!foot.Visible, "explicit off");
        Update();
        Check(foot.Visible, "show again");
        var remotes = (IDictionary)typeof(Ghosts).GetField("_remote", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        var remote = remotes[player];
        remote.GetType().GetField("At").SetValue(remote, -1501.0);
        Ghosts.Frame(session);
        Check(!foot.Visible, "expired");
        Update();
        Check(foot.Visible, "refresh after expiry");
        DXIsometricGridObject.Current = null;
        Ghosts.Frame(session);
        Check(!foot.Visible, "grid unavailable");
        DXIsometricGridObject.Current = grid;
        Ghosts.Frame(session);
        foot.RemoveFromParent();
        tiles[0].Visible = false;
        Ghosts.Frame(session);
        Check(foot.Scene == layer && tiles[0].Visible, "remount");
        grid.IsometricMiddle = new DXObject();
        Ghosts.Frame(session);
        Check(layer.Children.Count == 0 && grid.IsometricMiddle.Children.Count == 4, "layer change");
        Ghosts.Reset();
        Check(grid.IsometricMiddle.Children.Count == 0, "reset");
        DXObject.areas = DXObject.visibility = DXObject.hues = 0;
    }
    static void Main() { Run(true); Run(false); }
}
'''
