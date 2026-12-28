"""Infection is a persistent building appearance, independent of transient alerts."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class NativeInfectionTests(TestCase):
    def test_infection_bindings(self):
        mod = Path(__file__).resolve().parents[2] / 'mod' / 'TABMP.LS2'
        for suffix in ('', '.steam'):
            rows = (mod / f'TABMP.namemap{suffix}.tsv').read_text().splitlines()
            self.assertIn('S\tGClass119+GClass127::smethod_28\t', rows)
            self.assertTrue(any(row.startswith('F\tZX.Components.CInfected::dxentityRef_0\t') for row in rows))

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_infection(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(Path(__file__).with_name('NativeInfection.cs'), root / 'NativeInfection.cs')
            (root / 'Program.cs').write_text(HARNESS)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using DXVision;
using TABMP;
using TABMP.Game;
using TABMP.MP;
using TABMP.Sim;

namespace DXVision
{
    class DXEntityTemplate { public ulong ID = 42; public Type ClassType = typeof(DXEntity); }
    class DXGame
    {
        public static DXGame Current = new();
        public Queue<Action> Callbacks = new();
        public void InvokeOnStartFrame(Action callback) => Callbacks.Enqueue(callback);
        public void Frame() { while (Callbacks.Count != 0) Callbacks.Dequeue()(); }
    }
    class DXObject
    {
        public enum TPixelVisibilityMode { Default, Other, Hidden }
        public TPixelVisibilityMode PixelVisibilityMode;
        public bool Editable = true;
        public float Opacity = .7f, Brightness = .5f, Saturation = .9f;
    }
    class DXComponent { public DXEntity Entity; }
    class DXComponentDefaultVisualState : DXComponent
    {
        public class TTemplateConfiguration { public float Brightness = .25f, Saturation = .75f; }
        public TTemplateConfiguration TemplateConfiguration = new();
    }
    struct DXEntityRef { public DXEntity Entity; public ulong IDEntity; }
    class DXEntity
    {
        public DXObject SceneObject = new();
        public PointF Position = new(10, 20);
        public SizeF Size = new(5, 6);
        public DXEntityTemplate Template;
        public List<DXComponent> Components = new();
        public ulong ID = 1;
        public bool Disposed, InScene = true;
        public object Body;
        public void AddToScene()
        {
            if (InScene) throw new Exception("duplicate attachment");
            InScene = true;
            if (DXEntityPool.Fail) throw new Exception("simulated scene error");
        }
        public void RemoveFromScene() => InScene = false;
    }
    static class DXEntityPool
    {
        public static int Created, Freed;
        public static DXEntity Latest;
        public static bool Fail;
        public static DXEntity New(DXEntityTemplate template)
        {
            if (SimContext.Depth != 1 || template != G.Model) throw new Exception("unsafe smoke");
            return Latest = new DXEntity { ID = (ulong)++Created + 100, Template = template,
                Position = default, Size = default, InScene = false };
        }
        public static void Free(DXEntity item)
        {
            if (SimContext.Depth != 1 || item.InScene || item.Disposed) throw new Exception("unsafe free");
            item.Disposed = true;
            Freed++;
        }
    }
}
namespace TABMP
{
    static class ReplayClock { internal static bool TestSeat, NativeSeat = true; }
}
namespace TABMP.Sim
{
    static class Driver { internal static bool InTick; }
    static class SimContext
    {
        internal static bool InSim;
        internal static int Depth;
        internal static void EnterVisual() => Depth++;
        internal static void ExitVisual() => Depth--;
    }
}
namespace TABMP.Game
{
    class Building : DXEntity {}
    class Infection : DXComponent { public DXEntityRef Reference; }
    static class Hud { internal static Type ZXEntityType = typeof(Building); }
    static class Log { internal static int Warnings; internal static void Warn(string _) => Warnings++; }
    static class G
    {
        internal static DXEntityTemplate Model = new();
        public static DXEntityTemplate Local() => Model;
        internal static MethodInfo M(string name) => name == "GClass119+GClass127::smethod_28"
            ? typeof(G).GetMethod("Local") : throw new Exception("unexpected simulation call");
        internal static FieldInfo F(string name) => name == "ZX.Components.CInfected::dxentityRef_0"
            ? typeof(Infection).GetField("Reference") : throw new Exception("unexpected field");
    }
}
static class Program
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    static bool Near(float a, float b) => Math.Abs(a - b) < .00001;
    static void Main()
    {
        var actor = new Building();
        var scene = actor.SceneObject;
        var game = DXGame.Current;
        NativeInfection view = null;
        void Set(bool on, bool seed = false) => NativeInfection.Update(ref view, actor, on, seed);
        ReplayClock.TestSeat = true; Set(true); ReplayClock.TestSeat = false;
        ReplayClock.NativeSeat = false; Set(true); ReplayClock.NativeSeat = true;
        SimContext.InSim = true; Set(true); SimContext.InSim = false;
        Driver.InTick = true; Set(true); Driver.InTick = false;
        Check(view == null && DXEntityPool.Created == 0 && game.Callbacks.Count == 0, "non-display path");

        Set(true); Set(true);
        var effect = DXEntityPool.Latest;
        Check(DXEntityPool.Created == 1 && game.Callbacks.Count == 1 && effect.Position == actor.Position &&
            effect.Size == actor.Size && !effect.SceneObject.Editable &&
            (int)effect.SceneObject.PixelVisibilityMode == 2, "smoke settings");
        game.Frame(); Set(true); game.Frame();
        Check(Near(scene.Brightness, .4f) && Near(scene.Saturation, .1f) && DXEntityPool.Created == 1,
            "repeated state stacked the effect");
        Set(false);
        Check(scene.Brightness == .5f && scene.Saturation == .9f && effect.Disposed && view == null,
            "cure without visual defaults");
        Set(true); Set(false); game.Frame();
        Check(scene.Brightness == .5f && DXEntityPool.Freed == 2, "deferred tint survived cure");
        Set(true); view.Retire(); view.Retire(); game.Frame();
        Check(scene.Saturation == .9f && DXEntityPool.Freed == 3, "retirement leaked or double freed");
        view = null;

        var old = new DXEntity { ID = 90, Template = G.Model };
        actor.Components.Add(new Infection { Entity = actor,
            Reference = new DXEntityRef { Entity = old, IDEntity = old.ID } });
        actor.Components.Add(new DXComponentDefaultVisualState { Entity = actor });
        scene.Brightness = .15f; scene.Saturation = -.05f;
        Set(true, true); game.Frame();
        Check(scene.Brightness == .15f && scene.Saturation == -.05f && DXEntityPool.Created == 3,
            "pre-existing seed tinted or smoked twice");
        Set(false);
        Check(scene.Brightness == .25f && scene.Saturation == .75f && old.SceneObject.Opacity == 0 &&
            old.InScene && !old.Disposed, "failed to cure seed");
        Set(true); game.Frame();
        Check(Near(scene.Brightness, .15f) && old.SceneObject.Opacity == .7f && DXEntityPool.Created == 3,
            "seed smoke not reused");
        view.Retire(); view = null;
        Check(!old.Disposed && old.InScene, "retired a borrowed smoke");
        old.SceneObject.Opacity = .7f;
        Set(false, true);
        Check(old.SceneObject.Opacity == 0 && DXEntityPool.Freed == 3, "checkpoint with already cured seed");
        view = null;
        old.SceneObject = null;
        Set(true, true);
        old.SceneObject = new DXObject();
        view.Draw();
        Set(false);
        Check(old.SceneObject.Opacity == 0 && !old.Disposed && DXEntityPool.Created == 3,
            "late seed art created a duplicate smoke");

        view = null;
        old.SceneObject = null;
        actor.SceneObject = null;
        Set(false, true);
        view.Draw();
        old.SceneObject = new DXObject();
        view.Draw(); view.Draw();
        Check(old.SceneObject.Opacity == 0, "late smoke visible after cured seed checkpoint");
        actor.SceneObject = scene;
        old.SceneObject = new DXObject { Opacity = .45f };
        view.Draw();
        Check(old.SceneObject.Opacity == 0, "remounted cured smoke became visible");
        old.SceneObject.Opacity = .45f;
        view.Draw(); view.Draw();
        Check(old.SceneObject.Opacity == 0, "remount restored opacity on the same object");
        Set(true); game.Frame();
        Check(old.SceneObject.Opacity == .45f, "reinfection lost borrowed opacity");
        Set(false);
        old.ID++;
        old.SceneObject = new DXObject();
        view.Draw(); view.Retire();
        Check(old.SceneObject.Opacity == .7f && !old.Disposed && old.InScene &&
            DXEntityPool.Freed == 3 && DXEntityPool.Created == 3, "recycled seed smoke was modified");

        actor = new Building(); view = null;
        Set(true);
        actor.ID++;
        DXEntityPool.Latest.ID++;
        view.Retire(); view = null;
        game.Frame();
        Check(actor.SceneObject.Brightness == .5f && DXEntityPool.Freed == 3, "touched recycled references");
        Check(Log.Warnings == 0, "unexpected warning");
        DXEntityPool.Fail = true;
        Set(true); game.Frame(); Set(false);
        Check(Log.Warnings == 1 && DXEntityPool.Freed == 4 && actor.SceneObject.Brightness == .5f,
            "scene error interrupted display or leaked smoke");
        DXEntityPool.Fail = false;
        actor = new Building { SceneObject = null };
        Set(true); game.Frame();
        var original = DXEntityPool.Latest;
        actor.SceneObject = new DXObject();
        view.Draw(); view.Draw();
        Check(Near(actor.SceneObject.Brightness, .4f) && Near(actor.SceneObject.Saturation, .1f),
            "delayed attachment lost tint");
        int count = DXEntityPool.Created;
        original.SceneObject = null;
        view.Draw();
        original.SceneObject = new DXObject();
        actor.SceneObject = new DXObject();
        view.Draw(); view.Draw();
        Check(!original.SceneObject.Editable && (int)original.SceneObject.PixelVisibilityMode == 2 &&
              Near(actor.SceneObject.Saturation, .1f) && DXEntityPool.Created == count, "rebound scene duplicated smoke");
        original.ID++;
        view.Draw(); view.Draw();
        Check(DXEntityPool.Created == count + 1 && !original.Disposed, "recycled smoke not replaced safely");
        var replacement = DXEntityPool.Latest;
        replacement.SceneObject = new DXObject();
        Set(false);
        Check(replacement.Disposed && !original.Disposed && Near(actor.SceneObject.Saturation, .9f),
            "stale smoke survived cure");
        DXEntityPool.Fail = true;
        Set(true); game.Frame();
        count = DXEntityPool.Created;
        for (int i = 0; i < 300; i++) view.Draw();
        Check(DXEntityPool.Created == count + 1, "visual attach failure retried every frame");
        Set(false);
        Check(SimContext.Depth == 0 && actor.Components.Count == 0, "changed simulation state");
    }
}
'''
