"""Exercise the pan hook on matching and incompatible instruction streams."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent


class NativeCameraTests(TestCase):
    def test_only_optimized_native_desktop(self):
        self.assertIn('if (NativeSeat && SmoothSeat) NativeCamera.Install(h);',
                      (HERE / 'ReplayClock.cs').read_text())
        self.assertIn('SmoothPan => nativeSmooth && SeatRunning && !NativeInterrupted()',
                      (HERE / 'NativeSeat.cs').read_text())

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_pan(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(HERE / 'NativeCamera.cs', root / 'NativeCamera.cs')
            (root / 'Program.cs').write_text(HARNESS)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (root / 'NuGet.Config').write_text(
                '<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(['dotnet', 'run', '-c', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using TABMP.MP;
using TABMP.Game;
using HarmonyLib;
using DXVision;

namespace DXVision {
    class DXScene { public double ElapsedTime => 20; }
    class Level { public DXScene Scene => null; public void OnSetCamera() {} }
}
namespace TABMP.Game {
    static class G {
        internal const BindingFlags All = BindingFlags.DeclaredOnly | BindingFlags.Instance |
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        public static MethodInfo M(string spec) => typeof(Level).GetMethod(spec.Split("::")[1]);
    }
    static class Log { public static void Info(string s) {} public static void Warn(string s) {} }
}
namespace TABMP.MP {
    class Session { internal static Session Instance; public bool SmoothPan; }
}
namespace HarmonyLib {
    class CodeInstruction {
        public OpCode opcode;
        public object operand;
        public CodeInstruction(OpCode op, object arg = null) { opcode=op; operand=arg; }
        public bool Calls(MethodInfo m) => (opcode==OpCodes.Call || opcode==OpCodes.Callvirt) && Equals(operand,m);
    }
    class HarmonyMethod { public HarmonyMethod(Type t, string n) {} }
    class Harmony { public void Patch(MethodInfo target, HarmonyMethod transpiler) {} }
}

class Test {
    static readonly MethodInfo min = typeof(Math).GetMethod("Min", new[]{typeof(float),typeof(float)});
    static IEnumerable<CodeInstruction> Scene() => new CodeInstruction[]{
        new(OpCodes.Call, min), // unrelated zoom site
        new(OpCodes.Ldc_R4, 0.7f), new(OpCodes.Ldc_R4, 0.0007f), new(OpCodes.Ldarg_0),
        new(OpCodes.Call, typeof(Level).GetMethod("get_Scene")),
        new(OpCodes.Callvirt, typeof(DXScene).GetMethod("get_ElapsedTime")),
        new(OpCodes.Conv_R4), new(OpCodes.Mul), new(OpCodes.Ldloca_S),
        new(OpCodes.Call, typeof(RectangleF).GetMethod("get_Width")),
        new(OpCodes.Mul), new(OpCodes.Call, min)
    };
    static void Check(bool ok) { if (!ok) throw new Exception("pan mismatch"); }
    static void Main() {
        var patch = typeof(NativeCamera).GetMethod("ReplacePan", G.All)
            .CreateDelegate<Func<IEnumerable<CodeInstruction>,IEnumerable<CodeInstruction>>>();
        var code = patch(Scene()).ToArray();
        Check(code.Length == 12 && code[0].Calls(min));
        var move = ((MethodInfo)code[11].operand).CreateDelegate<Func<float,float,float>>();
        Check(move(0.7f,1f)==0.7f);
        Session.Instance=new Session();
        Check(move(0.7f,1f)==0.7f);
        Session.Instance.SmoothPan=true;
        Check(move(0.7f,0.3f)==0.3f && move(0.7f,4f)==1.4f);
        // Both traces cover 100 ms at the same zoom. Verify equivalent travel
        // and an immediate stop even after a large frame.
        float Travel(int frames) => frames * move(.7f,.0007f*(100f/frames)*45);
        Check(Math.Abs(Travel(4)-Travel(10)) < .00001f && move(.7f,0)==0);
        var changed=Scene().ToArray();
        changed[2].operand=0.007f;
        Check(patch(changed).Last().Calls(min));
        Check(patch(Scene().Concat(Scene())).Count(i=>i.Calls(min))==4);
    }
}
'''
