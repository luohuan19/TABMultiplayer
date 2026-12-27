"""Check the native sprite sampling gate without a game installation."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class NativeAnimationTests(TestCase):
    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_native_animation(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(Path(__file__).with_name('NativeAnimation.cs'), root / 'NativeAnimation.cs')
            (root / 'Program.cs').write_text(HARNESS)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using DXVision;
using HarmonyLib;
using TABMP;
using TABMP.Game;
using TABMP.MP;
using ZX.Components;

namespace TABMP { static class ReplayClock { public static bool NativeSeat; } }
namespace TABMP.Game
{
    static class Log
    {
        internal static string Last;
        public static void Info(string s) => Last=s;
        public static void Warn(string s) => Last=s;
    }
    static class G
    {
        internal const BindingFlags All = BindingFlags.DeclaredOnly | BindingFlags.Instance |
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        public static Type T(string name) => typeof(G).Assembly.GetType(name, true);
        public static FieldInfo F(string spec) => T(spec.Split("::")[0]).GetField(spec.Split("::")[1], All);
        public static MethodInfo M(string spec) => T(spec.Split("::")[0]).GetMethod(spec.Split("::")[1], All);
    }
}

namespace DXVision
{
    class DXGame
    {
        public static DXGame Current { get; } = new();
        public int GameTimeInt { get; set; }
        public int From, To;
        public DXEntity[] Objects = new DXEntity[4096];
        public void SetCamera()
        {
            Parallel.For(0, Objects.Length, i =>
            {
                if (Objects[i].CheckSceneObjectVisibility()) Objects[i].UpdateSceneObjectParallel();
            });
        }
    }
    class DXEntity
    {
        public int X;
        public event Action EventOnUpdateSceneObjectParallel;
        public bool CheckSceneObjectVisibility() => X >= DXGame.Current.From && X < DXGame.Current.To;
        public void UpdateSceneObjectParallel() => EventOnUpdateSceneObjectParallel?.Invoke();
    }
}
namespace ZX.Components
{
    struct SpriteAnimation { public float method_0(int elapsed) => elapsed / 1000f; }
    class CSprite
    {
        public DXEntity Entity;
        public SpriteAnimation spriteAnimation_0;
        public int TimeAnimationStart { get; set; }
        public float float_0;
        public int Draws;
        public void OnEntityAttached() => Entity.EventOnUpdateSceneObjectParallel += method_5;
        public void method_5()
        {
            float_0 = spriteAnimation_0.method_0(DXGame.Current.GameTimeInt - TimeAnimationStart);
            if (float_0 >= 0) Draws++;
        }
    }
}

// Only the original-instruction reader exists in this shim. The gate must
// never patch a method or read the body of the large parallel update.
namespace HarmonyLib
{
    class CodeInstruction
    {
        internal OpCode opcode;
        internal object operand;
        internal List<Label> labels = new();
        internal CodeInstruction(OpCode op, object arg = null) { opcode = op; operand = arg; }
        internal bool Calls(MethodInfo method) => (opcode == OpCodes.Call || opcode == OpCodes.Callvirt) &&
            Equals(operand, method);
    }
    static class PatchProcessor
    {
        internal static string Fault;
        internal static int Reads;
        internal static bool ProtectedRegion;
        internal static List<CodeInstruction> GetOriginalInstructions(MethodInfo method)
        {
            Reads++;
            if (Fault == "unavailable") throw new InvalidOperationException();
            var labels = new DynamicMethod("labels", typeof(void), Type.EmptyTypes).GetILGenerator();
            var skip = labels.DefineLabel();
            var end = new CodeInstruction(OpCodes.Ret);
            end.labels.Add(skip);
            if (method.Name.StartsWith("<SetCamera>") && ProtectedRegion)
            {
                var scene = Enumerable.Range(0,43).Select(_=>new CodeInstruction(OpCodes.Nop)).ToList();
                var visible = labels.DefineLabel();
                scene[17] = new(OpCodes.Callvirt,typeof(DXEntity).GetMethod("CheckSceneObjectVisibility"));
                scene[18] = new(OpCodes.Brtrue_S,visible);
                scene[19] = new(Fault=="no-exit" ? OpCodes.Nop : OpCodes.Leave_S,skip);
                scene[Fault=="wrong-entry" ? 32 : 20].labels.Add(visible);
                scene[29] = new(OpCodes.Brfalse_S,skip); // unrelated check
                scene[31] = new(OpCodes.Callvirt,typeof(DXEntity).GetMethod("UpdateSceneObjectParallel"));
                scene[Fault=="wrong-exit" ? 30 : 35].labels.Add(skip);
                return scene;
            }
            if (method.Name.StartsWith("<SetCamera>")) return new() {
                new(OpCodes.Call, typeof(DXEntity).GetMethod("CheckSceneObjectVisibility")),
                new(Fault == "no-check" ? OpCodes.Br : OpCodes.Brfalse_S,skip),
                new(OpCodes.Call, typeof(DXEntity).GetMethod("UpdateSceneObjectParallel")), end
            };
            var draw = G.M("ZX.Components.CSprite::method_5");
            if (method.Name == "OnEntityAttached") return new() {
                new(Fault == "detached" ? OpCodes.Nop : OpCodes.Ldftn,draw),
                new(OpCodes.Callvirt,typeof(DXEntity).GetMethod("add_EventOnUpdateSceneObjectParallel"))
            };
            if (method != draw) throw new Exception("Unexpected method read");
            var progress = G.F("ZX.Components.CSprite::float_0");
            var code = new List<CodeInstruction> {
                new(OpCodes.Ldarg_0), new(OpCodes.Ldarg_0),
                new(OpCodes.Ldflda,G.F("ZX.Components.CSprite::spriteAnimation_0")),
                new(OpCodes.Call,typeof(DXGame).GetMethod("get_Current")),
                new(OpCodes.Callvirt,typeof(DXGame).GetMethod("get_GameTimeInt")),
                new(OpCodes.Ldarg_0), new(OpCodes.Call,G.M("ZX.Components.CSprite::get_TimeAnimationStart")),
                new(Fault == "time" ? OpCodes.Add : OpCodes.Sub),
                new(OpCodes.Call,G.M("ZX.Components.SpriteAnimation::method_0")),
                new(OpCodes.Stfld,progress), new(OpCodes.Ldarg_0), new(OpCodes.Ldfld,progress), end
            };
            if (Fault == "stale") code.Insert(0,new CodeInstruction(OpCodes.Ldfld,progress));
            if (Fault == "branch") code.Insert(0,new CodeInstruction(OpCodes.Brtrue_S,skip));
            if (Fault == "switch") code.Insert(0,new CodeInstruction(OpCodes.Switch,new[] {skip}));
            if (Fault == "unused") code.RemoveAt(11);
            return code;
        }
    }
}

class Test
{
    static void Check(bool value, string reason)
    {
        if (!value) throw new Exception(reason);
    }

    static void Main()
    {
        NativeAnimation.Prepare();
        Check(!NativeAnimation.EngineSamplesSprites && PatchProcessor.Reads == 0,"Authority inspected");
        ReplayClock.NativeSeat = true;
        foreach (string variant in new[] { "no-check", "detached", "stale", "time", "branch", "switch",
                                          "unused", "unavailable" })
        {
            PatchProcessor.Fault = null;
            NativeAnimation.Prepare();
            Check(NativeAnimation.EngineSamplesSprites,"Native path not detected");
            PatchProcessor.Fault = variant;
            NativeAnimation.Prepare();
            string stage = variant == "detached" ? "attachment" :
                variant == "no-check" || variant == "unavailable" ? "camera" : "progress";
            Check(!NativeAnimation.EngineSamplesSprites && Log.Last.Contains("compatibility stage=" + stage),
                "No fallback: " + variant);
        }
        PatchProcessor.ProtectedRegion = true;
        foreach (string fault in new[] { "wrong-entry", "no-exit", "wrong-exit" })
        {
            PatchProcessor.Fault = fault;
            NativeAnimation.Prepare();
            Check(!NativeAnimation.EngineSamplesSprites, "Invalid camera accepted: " + fault);
        }
        PatchProcessor.Fault = null;
        NativeAnimation.Prepare();
        Check(NativeAnimation.EngineSamplesSprites, "GOG protected camera path");
        int reads = PatchProcessor.Reads;
        var game = DXGame.Current;
        var sprites = new CSprite[game.Objects.Length];
        for (int i=0;i<game.Objects.Length;i++)
        {
            var actor = game.Objects[i] = new DXEntity { X=i };
            sprites[i] = new CSprite { Entity=actor, TimeAnimationStart=300 };
            sprites[i].OnEntityAttached();
        }
        game.GameTimeInt=550;
        game.From=10; game.To=22; game.SetCamera();
        Check(sprites.Sum(s=>s.Draws)==12 && sprites[10].float_0 == .25f,"Extra full-map pass");
        // Camera motion without another server tick must expose the new
        // region at the current time. Hidden sprites are not sampled.
        game.From=200; game.To=220; game.SetCamera();
        Check(sprites.Sum(s=>s.Draws)==32 && sprites[201].float_0==.25f,"Stale camera");
        game.GameTimeInt=1050;
        game.From=10; game.To=22; game.SetCamera();
        Check(sprites[10].float_0==.75f && sprites[201].float_0==.25f,"Animation clock");
        Check(reads==PatchProcessor.Reads && NativeAnimation.EngineSamplesSprites,"Per-frame inspection");
    }
}
'''
