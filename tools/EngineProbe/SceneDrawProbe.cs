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
// Only the solo paced recorder is eligible. Leave the menus and paused scene visible.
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
            Environment.GetEnvironmentVariable("TABMP_ENGINE_PROBE") == "headless-record") return;
        var methods = typeof(DXScene).GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => m.Name == "DrawScene" &&
            m.GetParameters().Length == 0 && m.ReturnType == typeof(bool)).ToArray();
        if (methods.Length != 1) throw new InvalidOperationException("No unique DXScene.DrawScene");
        var h = new Harmony("tabmp.diagnostics.draw");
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
