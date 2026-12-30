"""Verify the per-body read boundary and the opt-in build gate."""
import os
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
import unittest

import prepare_physops


class BodyWritebackTests(unittest.TestCase):
    def test_unknown_loop(self):
        with TemporaryDirectory() as tmp:
            path = Path(tmp, 'PhysicsStep.cs')
            path.write_text('void Unrecognized() {}')
            with self.assertRaisesRegex(ValueError, 'physics writeback'):
                prepare_physops.install_writeback(path.parent)
            self.assertEqual(path.read_text(), 'void Unrecognized() {}')

    @unittest.skipUnless(shutil.which('dotnet'), 'requires .NET SDK')
    def test_history_and_order(self):
        with TemporaryDirectory() as tmp:
            d = Path(tmp)
            shutil.copyfile(Path(__file__).with_name('BodyWriteback.cs'), d / 'BodyWriteback.cs')
            (d / 'Program.cs').write_text(HARNESS)
            (d / 'Gate.csproj').write_text('''<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework>
<NuGetAudit>false</NuGetAudit></PropertyGroup>
</Project>''')
            for enabled in ('0', '1'):
                subprocess.run(['dotnet', 'run', '-c', 'Release'] + (['--no-build'] if enabled == '1' else []),
                               cwd=d, check=True, timeout=90,
                               env=dict(os.environ, TABMP_PROBE_BODY_WRITEBACK=enabled))


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.Game {
    class ModInfo {
        public static ModInfo Build;
        public string Id = "gog", Md5 = "other";
        public const string ExpectedExeMd5 = "matched";
    }
}
namespace DXVision {
    enum DXBodyType { Static, Other, Dynamic }
    class DXProject { public static bool IsInDesigner; }
    class Unit {
        public DXBodyType PhysicalType = DXBodyType.Dynamic;
        public PointF LastPosition, Current;
        public Action Changed;
        public PointF Position { get => Current; set { Current = value; Changed?.Invoke(); } }
    }
    class DXPhysicBody {
        public Unit GameEntity = new Unit();
        public IntPtr Handle = (IntPtr)1;
        public int Reads, VelReads, Original;
        public PointF Solved, PositionComputed, LastPositionComputed, Velocity;
        public PointF PhysicPosition { get { Reads++; return Solved; } }
        public PointF PhysicVelocity { get { VelReads++; return new PointF(8, 9); } }
        public void OnNewPositionComputed() => Original++;
    }
}
class Log { public static int Calls; public static void Info(string value) => Calls++; }
class ReplayClock { public static bool Optimize; }
class Program {
    static void Check(bool ok) { if (!ok) throw new Exception("writeback invariant"); }
    static void Main() {
        ReplayClock.Optimize = true;
        Check(!BodyWriteback.Enabled);
        ModInfo.Build = new ModInfo();
        Check(!BodyWriteback.Enabled);
        ModInfo.Build.Md5 = ModInfo.ExpectedExeMd5;
        ModInfo.Build.Id = "other";
        Check(!BodyWriteback.Enabled);
        ModInfo.Build.Id = "gog";
        DXProject.IsInDesigner = true;
        Check(!BodyWriteback.Enabled);
        DXProject.IsInDesigner = false;
        ReplayClock.Optimize = false;
        Check(!BodyWriteback.Enabled);
        ReplayClock.Optimize = true;
        if (Environment.GetEnvironmentVariable("TABMP_PROBE_BODY_WRITEBACK") == "0") {
            Check(!BodyWriteback.Enabled && Log.Calls == 0);
            return;
        }
        Check(BodyWriteback.Enabled && BodyWriteback.Enabled && Log.Calls == 1);
        var none = new DXPhysicBody { Handle = IntPtr.Zero };
        var orphan = new DXPhysicBody { GameEntity = null };
        var wall = new DXPhysicBody { GameEntity = new Unit { PhysicalType = DXBodyType.Static } };
        var other = new DXPhysicBody { GameEntity = new Unit { PhysicalType = DXBodyType.Other } };
        var idle = new DXPhysicBody();
        var p = new PointF(4, 7);
        var from = new PointF(1, 2);
        var moving = new DXPhysicBody { Solved = p, PositionComputed = from, GameEntity = new Unit { Current = from } };
        var next = new DXPhysicBody();
        var bodies = new List<DXPhysicBody> { none, orphan, wall, other, idle, moving, next };
        string order = "";
        moving.GameEntity.Changed = () => {
            Check(moving.LastPositionComputed == from && moving.PositionComputed == p &&
                moving.GameEntity.LastPosition == from && moving.Velocity == new PointF(8, 9));
            order += "a";
            next.Solved = from;
        };
        next.GameEntity.Changed = () => order += "b";
        BodyWriteback.Apply(bodies);
        foreach (var b in new[] {none, orphan, wall, other}) Check(b.Reads == 0 && b.VelReads == 0);
        Check(none.Original + orphan.Original + wall.Original == 0 && other.Original == 1);
        Check(order == "ab" && next.GameEntity.Current == from && next.Reads == 1);
        Check(idle.Reads == 1 && idle.VelReads == 0 && moving.Reads == 1 && moving.VelReads == 1);
        moving.GameEntity.Changed = () => order += "c";
        BodyWriteback.Apply(new List<DXPhysicBody> { moving, moving });
        Check(order == "abc" && moving.Reads == 3 && moving.VelReads == 2 &&
            moving.GameEntity.LastPosition == p && moving.LastPositionComputed == p);
    }
}
'''
