using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using TABMP.MP;

namespace TABMP;

// Private test only. The original assembly and wrapper are left intact.
// Only the solo paced recorder can skip drawing. Desktop seats time the
// original call, including menus and transitions, without changing its result.
internal static class SceneDrawProbe
{
    static long skipped;
    static MethodInfo target;
    static Func<DXScene, bool> original;
    static readonly Stopwatch wall = new Stopwatch();
    static long lastReport;

    public static void Install(Config cfg)
    {
        if (cfg.Mode != Mode.Record || string.IsNullOrEmpty(cfg.Continue) ||
            Environment.GetEnvironmentVariable("TABMP_ENGINE_PROBE") is "headless-record" or "desktop-frozen") return;
        InstallDraw(new Harmony("tabmp.diagnostics.draw"));
    }

    internal static void InstallDesktop(Harmony h)
    {
        InstallDraw(h);
        // OnRender starts outside the scene lock and before input processing.
        h.Patch(AccessTools.Method(typeof(DXGame), "OnRender", Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(SceneDrawProbe), nameof(Pace)),
            postfix: new HarmonyMethod(typeof(SceneDrawProbe), nameof(Rendered)));
        h.Patch(AccessTools.Method(typeof(DXGame), "ProcessInputEvents"),
            prefix: new HarmonyMethod(typeof(SceneDrawProbe), nameof(BeforeInput)),
            postfix: new HarmonyMethod(typeof(SceneDrawProbe), nameof(AfterInput)));
        h.Patch(TABMP.Game.Engine.WaitForGameLogic,
            prefix: new HarmonyMethod(typeof(SceneDrawProbe), nameof(BeforeWait)),
            postfix: new HarmonyMethod(typeof(SceneDrawProbe), nameof(AfterWait)));
    }

    static void Pace(DXGame __instance)
    {
        SeatFrameStats.RenderStarted();
        SeatFrameStats.ObserveFocus(__instance.Focused);
        if (Session.LockstepRunning) Session.Instance?.PaceSeat();
        SeatFrameStats.Mark(SeatFrameStats.Phase.Start);
    }

    static void Rendered()
    {
        SeatFrameStats.Mark(SeatFrameStats.Phase.Between);
        if (ReplayClock.SmoothSeat && Session.LockstepRunning) Session.Instance?.SeatRenderFinished();
    }

    // The game polls at both ends of the frame. DXForm also polls directly
    // on mouse and keyboard events between paints.
    static void BeforeInput(out SeatFrameStats.Phase __state) =>
        __state = SeatFrameStats.Mark(SeatFrameStats.Phase.Input);

    static void AfterInput(SeatFrameStats.Phase __state)
    {
        SeatFrameStats.Mark(__state);
        if ((ReplayClock.Display || ReplayClock.MeasureNative) && Session.LockstepRunning)
            Session.Instance.ObserveFrozenInput();
        if (__state == SeatFrameStats.Phase.Between && ReplayClock.SmoothSeat)
            Session.Instance?.SeatInputProcessed();
    }

    static void BeforeWait(out SeatFrameStats.Timer __state) =>
        __state = SeatFrameStats.TimeView(SeatFrameStats.Part.LogicWait);

    static void AfterWait(SeatFrameStats.Timer __state) => __state.Dispose();

    static void InstallDraw(Harmony h)
    {
        var methods = typeof(DXScene).GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => m.Name == "DrawScene" &&
            m.GetParameters().Length == 0 && m.ReturnType == typeof(bool)).ToArray();
        if (methods.Length != 1) throw new InvalidOperationException("No unique DXScene.DrawScene");
        target = methods[0];
        original = (Func<DXScene, bool>)Delegate.CreateDelegate(typeof(Func<DXScene, bool>), target);
        var render = AccessTools.Method(typeof(DXScene), "RenderScene", Type.EmptyTypes);
        h.Patch(render, transpiler: new HarmonyMethod(typeof(SceneDrawProbe), nameof(Filter)));
        Log.Info("SCENE PROBE installed on " + render);
    }

    // Preserve the scene lifecycle, including the game's logic callbacks.
    // Change only the single DrawScene call in this method, keeping IL labels on it.
    static IEnumerable<CodeInstruction> Filter(IEnumerable<CodeInstruction> instructions)
    {
        int sites = 0;
        foreach (var ins in instructions)
        {
            if (ins.Calls(target))
            {
                ins.opcode = OpCodes.Call;
                ins.operand = AccessTools.Method(typeof(SceneDrawProbe), nameof(Draw));
                sites++;
            }
            yield return ins;
        }
        if (sites != 1) throw new InvalidOperationException($"Expected 1 drawing call, got {sites}");
    }

    static bool Draw(DXScene scene)
    {
        if (ReplayClock.Display)
        {
            bool rendered = original(scene);
            if (rendered && Session.LockstepRunning && ReferenceEquals(scene, DXScene.Current) &&
                scene.RootObject is DXIsometricGridObject) Session.Instance.FrozenDraw(scene);
            return rendered;
        }
        if (ReplayClock.Seat)
        {
            bool rendered;
            using (SeatFrameStats.TimeView(SeatFrameStats.Part.Draw)) rendered = original(scene);
            if (ReplayClock.NativeSeat && rendered && Session.LockstepRunning)
            {
                Session.Instance.NativeDrawn(scene);
                if (ReplayClock.MeasureNative) Session.Instance.FrozenDraw(scene);
            }
            return rendered;
        }
        if (TABMP.Sim.Driver.TicksRun < 3 || !Session.LockstepRunning || DXGame.Current == null || DXGame.Current.Paused ||
            !(DXScene.Current?.RootObject is DXIsometricGridObject) || !ReferenceEquals(scene, DXScene.Current))
            return original(scene);
        if (!wall.IsRunning) wall.Start();
        skipped++;
        if (skipped == 1 || wall.ElapsedMilliseconds - lastReport >= 10000)
        {
            lastReport = wall.ElapsedMilliseconds;
            Log.Info($"SCENE PROBE skipped {skipped} DrawScene calls in {lastReport} ms, total ticks {TABMP.Sim.Driver.TicksRun}");
        }
        // Tell RenderScene that the draw completed, so it can finish this frame.
        return true;
    }
}
