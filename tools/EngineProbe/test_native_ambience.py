"""Verify client-only recovery of the local map loop with a silent mixer."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class NativeAmbienceTests(TestCase):
    def test_sound_manager_bindings(self):
        mod = Path(__file__).resolve().parents[2] / 'mod' / 'TABMP.LS2'
        for suffix in ('', '.steam'):
            with self.subTest(suffix=suffix):
                rows = (mod / f'TABMP.namemap{suffix}.tsv').read_text(encoding='utf-8-sig').splitlines()
                names = {(k, key): v for k, key, v in (r.split('\t', 2) for r in rows if r.count('\t') >= 2)}
                for name in ('class51_0', 'int_3', 'int_4', 'int_7', 'int_8', 'ambientSound_0', 'dxlevel_0'):
                    self.assertIn(('F', 'Class51::' + name), names)
                for name, signature in (('get_Sound', ''), ('get_IDSound', ''), ('set_IDSound', 'System.Int32')):
                    self.assertEqual(names['S', 'Class51+AmbientSound::' + name], signature)
                self.assertEqual(names['F', 'ZX.ZXSoundCategory::Ambient'], 'Ambient')
                self.assertEqual(names['S', 'Class51::smethod_2'], 'ZX.ZXSoundCategory')
                self.assertEqual(names['S', 'Class51::method_33'], 'System.Int32')

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_ambience_lifecycle(self):
        with TemporaryDirectory() as folder:
            root = Path(folder)
            source = Path(__file__).with_name('NativeAmbience.cs')
            shutil.copyfile(source, root / source.name)
            (root / 'Program.cs').write_text(HARNESS)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (root / 'NuGet.Config').write_text(
                '<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(['dotnet', 'build', '-c', 'Release', '-v:q'], cwd=root, check=True, timeout=90)
            for mode in ('normal', 'missing', 'optional'):
                subprocess.run(['dotnet', 'bin/Release/net8.0/Tests.dll', mode], cwd=root, check=True, timeout=20)


HARNESS = r'''
using System;
using System.Reflection;
using System.Collections.Generic;
using DXVision;
using TABMP.MP;
using TABMP.Game;
using TABMP.Sim;

namespace DXVision
{
    class DXGame { public static DXGame Current = new(); public DXScene Scene => DXScene.Current; }
    class DXScene { public static DXScene Current = new(); public object RootObject = new DXIsometricGridObject(); }
    class DXIsometricGridObject {}
    class DXLevel { public static DXLevel Current = new(); }
    class DXProject { public static DXProject Current = new(); public string SoundsFolderName => "local"; }
    static class DXSoundSystem
    {
        public static HashSet<int> Live = new();
        public static int FileId, Starts;
        public static bool Fail;
        static bool IsSoundPlaying(int id) => Live.Contains(id);
        static bool IsSoundPlaying(string s) => Live.Contains(FileId);
        static int GetIDSoundFromFile(string s) => FileId;
        static int PlaySound(string path, bool loop, int ms, float gain)
        {
            if (path != System.IO.Path.Combine("local", "terrain") || !loop || ms != 0 || gain != 0 ||
                SimContext.Depth != 1 || Live.Contains(FileId)) throw new Exception("invalid layer");
            Starts++;
            if (Fail) throw new InvalidOperationException();
            FileId = 100 + Starts;
            Live.Add(FileId);
            return FileId;
        }
    }
}
namespace ZX { enum ZXSoundCategory { Ambient = 2 } }
class Class51
{
    public static Class51 class51_0 = new();
    public int int_3, int_4, int_7, int_8, Attempts;
    public DXLevel dxlevel_0 = DXLevel.Current;
    public class AmbientSound { public string Sound { get; set; } = "terrain"; public int IDSound { get; set; } }
    public AmbientSound ambientSound_0;
    public bool Broken, Accept = true;
    public static int Reads;
    public static float Gain = 0.6f;
    public static float smethod_2(ZX.ZXSoundCategory category)
    {
        if ((int)category != 2 || SimContext.Depth != 1) throw new Exception("wrong volume or context");
        Reads++;
        return Gain;
    }
    public int method_33(int delay)
    {
        if (delay != 3000 || SimContext.Depth != 1) throw new Exception("wrong restore path");
        Attempts++;
        if (Broken) throw new InvalidOperationException();
        if (!Accept) return 0;
        if (!DXSoundSystem.Live.Contains(int_7)) int_7 = 20 + Attempts;
        DXSoundSystem.Live.Add(int_7);
        if (int_8 != 0) DXSoundSystem.Live.Add(int_8 = 50 + Attempts);
        return int_7;
    }
}
namespace TABMP.Game
{
    static class Log
    {
        public static int Warnings, Reports;
        public static void Info(string line) => Reports++;
        public static void Warn(string line) => Warnings++;
    }
    static class G
    {
        public static bool Missing, Optional;
        public const BindingFlags All = BindingFlags.Static | BindingFlags.Instance |
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly;
        public static Type T(string name) => typeof(G).Assembly.GetType(name, true);
        public static MethodInfo M(string path) => T(path.Split("::")[0]).GetMethod(path.Split("::")[1], All);
        public static FieldInfo F(string path) => Missing ||
            (Optional && (path.EndsWith("::ambientSound_0") || path.EndsWith("::int_8"))) ? throw new MissingMemberException() :
            T(path.Split("::")[0]).GetField(path.Split("::")[1], All);
    }
}
namespace TABMP.Sim
{
    static class SimContext
    {
        public static bool InSim;
        public static int Depth;
        public static void EnterVisual() => Depth++;
        public static void ExitVisual() => Depth--;
    }
    static class Driver { public static bool InTick; }
}
namespace TABMP.MP { static class ReplayClock { public static bool NativeSeat = true, TestSeat; } }

class Test
{
    static void Check(bool ok, string reason)
    {
        if (!ok || SimContext.Depth != 0) throw new Exception(reason);
    }
    static void Main(string[] args)
    {
        G.Missing = args[0] == "missing";
        G.Optional = args[0] == "optional";
        var a = new NativeAmbience();
        var m = Class51.class51_0;
        ReplayClock.NativeSeat = false;
        a.Update(true, 0); a.Update(true, 10000);
        ReplayClock.NativeSeat = ReplayClock.TestSeat = true;
        a.Update(true, 20000);
        ReplayClock.TestSeat = false;
        SimContext.InSim = true;
        a.Update(true, 30000);
        SimContext.InSim = false; Driver.InTick = true;
        a.Update(true, 40000);
        Driver.InTick = false;
        Check(Log.Warnings == 0 && Class51.Reads == 0, "non-desktop work");
        a.Update(true, 50000);
        if (G.Optional)
        {
            a.Update(true, 52000); a.Update(true, 53000); a.Update(true, 54000);
            Check(Log.Warnings == 1 && m.Attempts == 1, "terrain binding must not disable theme");
            return;
        }
        if (G.Missing)
        {
            a.Update(true, 52000); a.Update(true, 125000);
            Check(Log.Warnings == 1 && m.Attempts == 0, "unknown mixer binding");
            return;
        }
        a.Update(true, 51499);
        Check(Class51.Reads == 0, "first callback still pending");
        m.int_7 = 5;
        DXSoundSystem.Live.Add(5);
        for (int now=51500; now<=90000; now+=5) a.Update(true, now);
        Check(Log.Reports == 2 && m.Attempts == 0, "existing loop, fade or paused device");
        DXSoundSystem.Live.Clear();
        a.Update(false, 92000); a.Update(false, 97000);
        a.Update(true, 98000); a.Update(true, 99500);
        a.Update(false, 100000); a.Update(true, 102000);
        m.int_3 = 8; DXSoundSystem.Live.Add(8);
        a.Update(true, 104000); a.Update(true, 105000);
        m.int_4 = 8; m.int_3 = 0;
        a.Update(true, 106000); a.Update(true, 107000);
        DXSoundSystem.Live.Clear();
        Class51.Gain = 0;
        a.Update(true, 108000); a.Update(true, 109000);
        Class51.Gain = 0.75f;
        a.Update(true, 110000);
        Check(m.Attempts == 0, "phase transition, lingering battle or muted");
        a.Update(true, 111000);
        a.Update(true, 140000);
        Check(m.Attempts == 1 && Class51.Gain == 0.75f, "one repair after unmute");
        var b = new NativeAmbience();
        Class51.class51_0 = null;
        b.Update(true, 0); b.Update(true, 2000);
        m = Class51.class51_0 = new Class51 { Broken = true };
        b.Update(true, 3000); b.Update(true, 4000);
        for (int now=4001; now<16000; now+=5) b.Update(true, now);
        Check(m.Attempts == 1 && Log.Warnings == 1, "device failure backoff");
        m.Broken = m.Accept = false;
        b.Update(true, 16000); b.Update(true, 17000);
        b.Update(true, 20000); b.Update(true, 40000);
        Check(m.Attempts == 2, "declined retry backoff");
        m.Accept = true;
        b.Update(true, 41000); b.Update(true, 90000);
        Check(m.Attempts == 3 && Log.Warnings == 1, "device recovered");
        m.int_8 = 82;
        int primary = m.int_7;
        b.Update(true, 91000); b.Update(true, 92000); b.Update(true, 93000);
        Check(m.Attempts == 4 && m.int_7 == primary && DXSoundSystem.Live.Contains(m.int_8), "only extra layer");

        var t = m.ambientSound_0 = new Class51.AmbientSound();
        b.Update(true, 94000); b.Update(true, 95000);
        Check(DXSoundSystem.Starts == 0, "never bound");
        t.IDSound = 80;
        DXSoundSystem.Live.Add(80);
        b.Update(true, 96000); b.Update(true, 97000);
        DXSoundSystem.Live.Remove(80);
        b.Update(true, 98000);
        Class51.Gain = 0;
        b.Update(true, 99000);
        Class51.Gain = 1;
        b.Update(true, 100000);
        DXLevel.Current = new DXLevel();
        b.Update(true, 101000);
        m.dxlevel_0 = DXLevel.Current;
        b.Update(true, 102000);
        DXScene.Current = new DXScene();
        b.Update(true, 103000);
        m.ambientSound_0 = new Class51.AmbientSound { IDSound = 81 };
        b.Update(true, 104000);
        Check(DXSoundSystem.Starts == 0, "muted or previous level, scene or listener");
        b.Update(true, 105000); b.Update(true, 106000);
        Check(t.IDSound == 80 && m.ambientSound_0.IDSound == 101 && DXSoundSystem.Starts == 1, "terrain restore");
        t = m.ambientSound_0;
        t.IDSound = 82;
        b.Update(true, 107000); b.Update(true, 108000);
        Check(t.IDSound == 101 && DXSoundSystem.Starts == 1, "existing terrain handle by path");
        DXSoundSystem.Live.Remove(101);
        DXSoundSystem.Fail = true;
        DXSoundSystem.Live.Remove(m.int_7);
        b.Update(true, 109000); b.Update(true, 110000);
        b.Update(true, 111000); b.Update(true, 120000);
        Check(m.Attempts == 5 && DXSoundSystem.Starts == 2 && t.IDSound == 101, "independent terrain failure");
        DXSoundSystem.Fail = false;
        b.Update(true, 122000); b.Update(true, 123000);
        Check(t.IDSound == 103 && DXSoundSystem.Starts == 3 && m.Attempts == 5, "independent terrain retry");
    }
}
'''
