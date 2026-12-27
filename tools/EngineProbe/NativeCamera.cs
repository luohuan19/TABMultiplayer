using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.MP;

// Class54.OnSetCamera computes a distance from scene time and viewport
// width, then clips it once per draw. At width 45 even a 25 ms frame loses
// part of the requested movement. Keep the engine's time, input, direction,
// boundaries and zoom. Only the distance budget of that one pan can grow.
internal static class NativeCamera
{
    internal static void Install(Harmony h)
    {
        try
        {
            var camera = G.M("Class54::OnSetCamera");
            if (camera.ReturnType != typeof(void) || camera.GetParameters().Length != 0) return;
            h.Patch(camera, transpiler: new HarmonyMethod(typeof(NativeCamera), nameof(ReplacePan)));
        }
        catch (Exception error)
        {
            Log.Warn("NATIVE CAMERA original, patch unavailable: " + error.GetType().Name);
        }
    }

    static IEnumerable<CodeInstruction> ReplacePan(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var elapsed = typeof(DXScene).GetMethod("get_ElapsedTime", G.All);
        var width = typeof(RectangleF).GetMethod("get_Width");
        var min = typeof(Math).GetMethod(nameof(Math.Min), new[] { typeof(float), typeof(float) });
        int match = -1;
        for (int i = 10; i < code.Count; i++)
        {
            // Match exactly min(0.7f, 0.0007f * (float)Scene.ElapsedTime * rect.Width).
            // OnSetCamera also uses Min for zoom and reads elapsed time again.
            if (!code[i].Calls(min) || code[i - 1].opcode != OpCodes.Mul ||
                !code[i - 2].Calls(width) || code[i - 3].opcode != OpCodes.Ldloca_S ||
                code[i - 4].opcode != OpCodes.Mul || code[i - 5].opcode != OpCodes.Conv_R4 ||
                elapsed == null || !code[i - 6].Calls(elapsed) ||
                !(code[i - 7].operand is MethodInfo scene) || scene.Name != "get_Scene" ||
                scene.ReturnType != typeof(DXScene) || code[i - 8].opcode != OpCodes.Ldarg_0 ||
                code[i - 9].opcode != OpCodes.Ldc_R4 || !Equals(code[i - 9].operand, 0.0007f) ||
                code[i - 10].opcode != OpCodes.Ldc_R4 || !Equals(code[i - 10].operand, 0.7f))
                continue;
            if (match >= 0)
            {
                Log.Warn("NATIVE CAMERA original, ambiguous pan calculation");
                return code;
            }
            match = i;
        }
        if (match < 0)
        {
            Log.Warn("NATIVE CAMERA original, unknown pan calculation");
            return code;
        }

        // Same float,float -> float call. Keep all instruction labels and blocks.
        code[match].operand = typeof(NativeCamera).GetMethod(nameof(Pan), G.All);
        Log.Info("NATIVE CAMERA bounded pan installed");
        return code;
    }

    static float Pan(float limit, float requested)
    {
        // Never accumulate debt. A key release, direction change or focus
        // transition has no previous motion to replay. Bound even a long
        // stall to two original steps, regardless of the size of the map.
        if (requested > limit && Session.Instance?.SmoothPan == true)
            limit *= 2;
        return Math.Min(limit, requested);
    }
}
