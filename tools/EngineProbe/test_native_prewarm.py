"""Validate the desktop spawn JIT allowlist without loading game assets."""
from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent
SOURCE = (HERE / 'OrderTrace.cs').read_text()
CLASS = SOURCE[SOURCE.index('internal static class SpawnWarmup'):]
TARGETS = [re.findall(r'"([\w.]+)"', line) for line in CLASS.splitlines()
           if line.strip().startswith('Warm("')]


class SpawnWarmupTests(TestCase):
    def test_scoped_to_display_clients_before_admission(self):
        desktop = SOURCE.split('if (ReplayClock.SmoothSeat)', 1)[1].split('\n        }', 1)[0]
        native = desktop.split('if (ReplayClock.NativeSeat)', 1)[1].split('\n            }', 1)[0]
        self.assertIn('count += SpawnWarmup.Prepare();', native)
        self.assertEqual(SOURCE.count('SpawnWarmup.Prepare('), 1)
        for call in ('.Invoke(', 'CreateInstance(', 'AddToScene(', '.RunClassConstructor(',
                     'RunTick(', 'SetValue(', 'DXProject.', 'SimContext.'):
            self.assertNotIn(call, CLASS)

    def test_targets_in_both_maps(self):
        owners = {row[0] for row in TARGETS}
        self.assertEqual(len(owners), len(TARGETS))
        self.assertTrue({'ZX.Components.CBuildable', 'ZX.Entities.FishermanCottage',
                         'ZX.Entities.CottageHouse', 'ZX.Entities.Colonist', 'ZX.Entities.SoldierRegular'} <= owners)
        for file in ('TABMP.namemap.tsv', 'TABMP.namemap.steam.tsv'):
            lines = (HERE.parents[1] / 'mod/TABMP.LS2' / file).read_text(encoding='utf-8-sig').splitlines()
            methods = {line.split('\t')[1] for line in lines if line.startswith('M\t')}
            for name, *callbacks in TARGETS:
                for method in ['.ctor', *callbacks]:
                    self.assertIn(name + '::' + method, methods, file)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_no_constructor_callback_or_static_initializer_runs(self):
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / 'Program.cs').write_text(HARNESS, encoding='utf-8')
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (root / 'NuGet.Config').write_text(
                '<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
static class Log
{
    public static string Last;
    public static void Info(string message) { Last = message; Console.WriteLine(message); }
}
class Model
{
    static Model() { G.Calls++; }
    Model() { G.Calls++; }
    void OnEntityAttached() { G.Calls++; }
    void OnInitInstance() { G.Calls++; }
    void OnSceneAdded() { G.Calls++; }
    void OnCreateSceneObject() { G.Calls++; }
    void get_DefaultComponents() { G.Calls++; }
    void OnUpdate() { G.Calls++; }
}
static class G
{
    public const BindingFlags All = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.Public | BindingFlags.NonPublic;
    public static int Calls, Lookups;
    public static bool Missing;
    public static string OrigMethodName(string type, string name) => name;
    public static Type T(string name)
    {
        if (++Lookups == 1 && Missing) throw new MissingMemberException("different build");
        return typeof(Model);
    }
    static void Main()
    {
        const string option = "TABMP_PROBE_SPAWN_PREP";
        Environment.SetEnvironmentVariable(option, "0");
        if (SpawnWarmup.Prepare() != 0 || Lookups != 0) throw new Exception("disabled");
        Environment.SetEnvironmentVariable(option, null);
        if (SpawnWarmup.Prepare(0) != 0 || Lookups != 0 || !Log.Last.Contains("limited=True"))
            throw new Exception("budget");
        if (SpawnWarmup.Prepare(5000) != EXPECTED || !Log.Last.Contains("skipped=0"))
            throw new Exception("incomplete preparation");
        Missing = true;
        Lookups = 0;
        if (SpawnWarmup.Prepare(5000) != EXPECTED - FIRST || !Log.Last.Contains("skipped=1"))
            throw new Exception("unexpected build fallback");
        if (Calls != 0) throw new Exception("game code ran");
    }
}
'''.replace('EXPECTED', str(sum(map(len, TARGETS)))).replace('FIRST', str(len(TARGETS[0]))) + CLASS
