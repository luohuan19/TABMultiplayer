using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.MP;

// The native camera already selects scene objects for its workers. On the
// supported build the sprite handler computes its own progress *before*
// using it. A separate full-map pass before SetCamera is both redundant
// and too early to know which sprites a camera movement will expose.
internal static class NativeAnimation
{
    static volatile bool sampled;
    internal static bool EngineSamplesSprites => sampled;

    // Read the local build once at startup. No patches, no cached entity
    // references and no writes to the engine's camera, visibility or clock.
    // If a different build doesn't have this path, keep the original pass.
    internal static void Prepare()
    {
        sampled = false;
        if (!ReplayClock.NativeSeat) return;
        string stage = "camera";
        try
        {
            if (CameraSelectsSprites())
            {
                stage = "attachment";
                var draw = G.M("ZX.Components.CSprite::method_5");
                if (Attached(draw))
                {
                    stage = "progress";
                    sampled = SamplesBeforeUse(draw);
                }
            }
            Log.Info("NATIVE ANIMATION mode=" + (sampled ? "engine-camera" : "compatibility stage=" + stage));
        }
        catch (Exception e)
        {
            Log.Warn("NATIVE ANIMATION mode=compatibility stage=" + stage + " check=" + e.GetType().Name);
        }
    }

    // Inspect the small camera worker. Never patch or decode the body of
    // DXEntity.UpdateSceneObjectParallel with its nested exception handlers.
    static bool CameraSelectsSprites()
    {
        var check = typeof(DXEntity).GetMethod("CheckSceneObjectVisibility", G.All);
        var update = typeof(DXEntity).GetMethod("UpdateSceneObjectParallel", G.All);
        if (check?.ReturnType != typeof(bool) || update == null) return false;
        foreach (var worker in typeof(DXGame).GetMethods(G.All))
        {
            if (!worker.Name.StartsWith("<SetCamera>", StringComparison.Ordinal)) continue;
            var code = PatchProcessor.GetOriginalInstructions(worker).ToList();
            int test = code.FindIndex(i => i.Calls(check));
            int draw = code.FindIndex(i => i.Calls(update));
            if (test < 0 || test + 1 >= draw) continue;
            bool SkipsDraw(int i) => code[i].operand is Label skip &&
                code.Skip(draw + 1).Any(step => step.labels.Contains(skip));
            var branch = code[test + 1];
            if ((branch.opcode == OpCodes.Brfalse_S || branch.opcode == OpCodes.Brfalse) &&
                SkipsDraw(test + 1)) return true;
            // GOG checks visibility inside a protected region. A visible
            // object jumps over leave.s and the hidden case exits the region
            // to the next iteration. Don't mistake a later unrelated branch
            // inside the draw path for a visibility test.
            if ((branch.opcode == OpCodes.Brtrue_S || branch.opcode == OpCodes.Brtrue) &&
                test + 3 <= draw && branch.operand is Label visible && code[test + 3].labels.Contains(visible))
            {
                var exit = code[test + 2].opcode;
                if ((exit == OpCodes.Leave_S || exit == OpCodes.Leave || exit == OpCodes.Br_S ||
                     exit == OpCodes.Br) && SkipsDraw(test + 2)) return true;
            }
        }
        return false;
    }

    static bool Attached(MethodInfo draw)
    {
        var add = typeof(DXEntity).GetMethod("add_EventOnUpdateSceneObjectParallel", G.All);
        if (add == null) return false;
        var code = PatchProcessor.GetOriginalInstructions(G.M("ZX.Components.CSprite::OnEntityAttached")).ToList();
        int index = code.FindIndex(i => i.opcode == OpCodes.Ldftn && Equals(i.operand, draw));
        return index >= 0 && code.Skip(index + 1).Any(i => i.Calls(add));
    }

    static bool SamplesBeforeUse(MethodInfo draw)
    {
        var code = PatchProcessor.GetOriginalInstructions(draw).ToList();
        var clip = G.F("ZX.Components.CSprite::spriteAnimation_0");
        var progress = G.F("ZX.Components.CSprite::float_0");
        var start = G.M("ZX.Components.CSprite::get_TimeAnimationStart");
        var eval = G.M("ZX.Components.SpriteAnimation::method_0");
        var current = typeof(DXGame).GetMethod("get_Current", G.All);
        var time = typeof(DXGame).GetMethod("get_GameTimeInt", G.All);

        // Match float_0 = spriteAnimation_0.method_0(GameTimeInt - TimeAnimationStart).
        // The FIRST access must be this write, followed by an actual read.
        int store = code.FindIndex(i => Equals(i.operand, progress));
        if (store < 7 || code[store].opcode != OpCodes.Stfld ||
            code[store - 7].opcode != OpCodes.Ldflda || !Equals(code[store - 7].operand, clip) ||
            !code[store - 6].Calls(current) || !code[store - 5].Calls(time) ||
            code[store - 4].opcode != OpCodes.Ldarg_0 || !code[store - 3].Calls(start) ||
            code[store - 2].opcode != OpCodes.Sub || !code[store - 1].Calls(eval) ||
            !code.Skip(store + 1).Any(i => i.opcode == OpCodes.Ldfld && Equals(i.operand, progress)))
            return false;

        // Reject a build with an alternate path into or past the sampling
        // sequence. An early return before drawing any sprite is harmless.
        var targets = new HashSet<Label>(code.Skip(store - 6).SelectMany(i => i.labels));
        for (int i = 0; i < store - 7; i++)
        {
            if (code[i].operand is Label label && targets.Contains(label)) return false;
            if (code[i].operand is Label[] table && table.Any(targets.Contains)) return false;
        }
        return true;
    }
}
