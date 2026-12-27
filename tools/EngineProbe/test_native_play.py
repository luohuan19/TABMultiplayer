"""Exercise the opt-in HUD player with deterministic, read-only game doubles."""

from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent


class NativePlayTests(TestCase):
    def test_guard_and_names(self):
        authority = (HERE / 'AuthorityProbe.cs').read_text()
        guard = re.search(r'var play = (.*?\? new NativePlayTest\(\) : null);', authority, re.S)[1]
        for check in ('nativeWorld != null', 'limit <= 100000', 'string.IsNullOrEmpty(CloudDirectory)',
                      'Environment.GetEnvironmentVariable("TABMP_PROBE_PLAY") == "1"'):
            self.assertIn(check, guard)
        source = (HERE / 'NativePlayTest.cs').read_text()
        for suffix in ('', '.steam'):
            path = HERE.parents[1] / f'mod/TABMP.LS2/TABMP.namemap{suffix}.tsv'
            names = {tuple(line.split('\t')[:2]) for line in path.read_text().splitlines()}
            for kind, member in re.findall(r'G\.([TMF])\("([^"]+)"[,)]', source):
                self.assertIn((kind, member), names)
            for member in re.findall(r'Get\("([^"]+)"\)', source):
                self.assertIn(('M', 'ZX.ZXLevelState::' + member), names)
            for tech in ('TechWoodHouse', 'TechFarms', 'TechMarket'):
                self.assertIn(('T', 'ZX.Commands.' + tech), names)
            for building in re.findall(r'yield return "([^"]+)"', source):
                self.assertIn(('T', 'ZX.Entities.' + building), names)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_player(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(HERE / 'NativePlayTest.cs', root / 'NativePlayTest.cs')
            (root / 'Program.cs').write_text(HARNESS)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using DXVision;
using TABMP;
using TABMP.Game;
using TABMP.MP;
using TABMP.Net;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;

namespace TABMP {
    static class ReplayClock { internal static bool Native=true, NativeSeat; }
}
namespace TABMP.Sim { static class SimContext { internal static bool InSim; } }
namespace TABMP.Game {
    static class Log { public static List<string> Lines=new(); public static void Info(string s)=>Lines.Add(s); }
    static class G {
        public static Type T(string name)=>typeof(G).Assembly.GetType(name,true);
        public static string ReadableTypeName(Type t)=>t.FullName;
        public static MethodInfo M(string spec,params Type[] args) {
            var p=spec.Split("::");
            return (args.Length==0 ? T(p[0]).GetMethod(p[1]) : T(p[0]).GetMethod(p[1],args))
                ?? throw new MissingMethodException(spec);
        }
        public static FieldInfo F(string spec) => T(spec.Split("::")[0]).GetField(spec.Split("::")[1]);
    }
    static class Engine {
        public static List<DXEntity> Entities(DXGame game) => game.All;
    }
    static class Hud {
        public static ZXLevelState State=new();
        public static ZXLevelState LevelState()=>State;
        public static PropertyInfo Cmd_ID=typeof(ZXCommand).GetProperty("ID");
        public static int CommandId(object cmd)=>cmd is ZXCommand c ? c.ID : -1;
        public static object CommandFromId(int id, DXEntity[] selection) =>
            ((ZXEntity)selection.Single()).C.AvailableCommands.FirstOrDefault(c=>c.ID==id);
        public static bool IsPlacement(object cmd)=>cmd is Build;
        public struct Target { public PointF Pos; public SizeF Size; }
        public static object MakeTarget(Target t)=>new ZXCommandTarget { Target=t };
    }
}
namespace TABMP.MP {
    static class Ownership { public static bool On; public static bool IsPlayers(DXEntity e)=>e is not PickableItem; }
    static class Mayors { public static int RoomRound; }
    static class Builds {
        public static bool SiteHasPlayerStructure(object o,DXEntity _,out string reason) {
            reason=null; var area=((ZXCommandTarget)o).method_6();
            return DXGame.Current.All.OfType<Structure>().Any(b=>b.CellArea.IntersectsWith(area));
        }
    }
    class HudSnapshot {
        public static HudSnapshot Input;
        public ulong[] Selection; public int CommandId; public ulong MouseEntity;
        public PointF MousePoint; public Point MouseCell; public Hud.Target Target;
        public byte[] Serialize() { Input=this; return new byte[]{1}; }
    }
    static class AuthorityWire {
        public static bool ValidHud(CmdKind kind, byte[] data)=>data.Length==1;
    }
}
namespace TABMP.Net {
    enum CmdKind { HudExecute=2,HudRightClick=3 }
    class NetCommand { public byte Player; public ushort Kind; public byte[] Data; }
}
namespace DXVision {
    class DXEntityTemplate {}
    class DXEntity {
        public ulong ID;
        public PointF Position=new(50.5f,50.5f);
        public Size CellSize=new(1,1);
        public bool InScene,Disposed;
        public DXEntityTemplate Template = new();
        public List<CSelectable> Components = new();
        public Rectangle CellArea=>new(DXWorldGrid.CellFromPoint(Position),CellSize);
    }
    class DXGame {
        public static DXGame Current=new();
        public List<DXEntity> All=new();
        public DXEntity GetEntityByID(ulong id)=>All.FirstOrDefault(e=>e.ID==id);
    }
    class DXWorldGrid {
        public static bool ExistCell(Point p)=>p.X>=0 && p.Y>=0 && p.X<100 && p.Y<100;
        public static Point CellFromPoint(PointF pos)=>new((int)pos.X,(int)pos.Y);
    }
}
namespace ZX {
    class ZXLevelState {
        public int Food=10,Workers=6,Energy=8,Gold=500,Taken,Population=10;
        public int method_28()=>Food;
        public int method_29()=>Workers;
        public int method_30()=>Energy;
        public int Wood=>10;
        public int Stone=>5;
        public int WoodProduction=>6;
        public int StoneProduction=>3;
        public int get_Gold()=>Gold;
        public int method_23()=>Population;
        public int MaxColonists=>Population;
        public List<string> MayorStates { get; } =new();
        public int method_46(DXEntityTemplate _) => Taken;
        public Dictionary<int,int> OnlyOneExecutedCommandsFinished { get; } =new();
    }
    class ZXMayor { public static int smethod_0(int n)=>n*211; }
    class ZXCampaign { public static object smethod_0()=>null; }
    struct ZXResourcesCost { public int Wood {get; set;} public int Stone=>1; public int Food=>2; }
}
namespace ZX.GameSystems {
    class ZXLevelExtension {
        public static ZXLevelExtension State=new();
        public static ZXLevelExtension smethod_0()=>State;
        public bool AllowMayors {get;set;} =true;
    }
}
class Class52 { public static Class52 class52_0=new(); public bool Visible; public bool method_17(Point p)=>Visible; }
class Class53 {
    public static Class53 class53_0=new();
    public ZXResourcesCost method_2(Rectangle area,DXEntity e)=>new() { Wood=area.Location==new Point(54,55)?24:0 };
}
namespace ZX.Entities {
    class ZXEntity:DXEntity {
        public CCommandable C=new();
        public CCommandable method_2()=>C;
        public bool vmethod_7(int x,int y)=>true;
        public bool vmethod_8(int x,int y)=>true;
    }
    class Structure:ZXEntity { public bool IsBeingBuilt { get; set; } public bool CreatedByUpgrading {get;set;} }
    class Building:Structure { public Rectangle EnhancerCellArea=>Rectangle.Inflate(CellArea,8,8); }
    class CommandCenter:Building {}
    class TentHouse:Building {}
    class CottageHouse:Building {}
    class WoodWorkshop:Building {}
    class SoldiersCenter:Building {}
    class Sawmill:Building {}
    class HumanArmyUnit:ZXEntity {}
    class Ranger:HumanArmyUnit {}
    class PickableItem:ZXEntity {}
    class PickableGold:PickableItem {}
}
namespace ZX.Components {
    class CSelectable { public bool CanBeSelectedOnMap {get;set;} }
    class CCommandable {
        public ZXCommand Current;
        public List<ZXCommand> AvailableCommands { get; }=new();
        public List<ZXCommand> OrdersQueued { get; }=new();
        public ZXCommand method_0()=>Current;
    }
}
namespace ZX.Commands {
    class ZXCommand {
        public int ID {get;set;}
        public bool Legal=true;
        public bool vmethod_17(ZXEntity owner)=>Legal;
        public bool vmethod_18(ZXEntity owner)=>true;
    }
    class ZXCommandTarget {
        public Hud.Target Target;
        public Rectangle method_6()=>new(DXWorldGrid.CellFromPoint(Target.Pos),Size.Truncate(Target.Size));
    }
    class CreateEntityCommand:ZXCommand {
        public DXEntity Entity {get;set;}
        public Type EntityType=>Entity.GetType();
    }
    class Train:CreateEntityCommand {}
    class Build:CreateEntityCommand {}
    class Upgrade:CreateEntityCommand {}
    class Technology:ZXCommand {}
    class TechWoodHouse:Technology {}
    class TechFarms:Technology {}
    class TechMarket:Technology {}
}
class Tests {
    static void Check(bool ok,[System.Runtime.CompilerServices.CallerLineNumber]int line=0) {
        if(!ok)throw new Exception("bad native play result at "+line);
    }
    static T Add<T>(T e) where T:DXEntity {
        e.InScene=true;
        DXGame.Current.All.Add(e); return e;
    }
    static void Retire(DXEntity e) {
        e.InScene=false; e.Disposed=true; DXGame.Current.All.Remove(e);
    }
    static void Rejected(NativePlayTest play,int seat=1) {
        try { play.Next(1,seat); throw new Exception("test room guard missing"); }
        catch(InvalidOperationException) {}
    }
    static void Main() {
        Environment.SetEnvironmentVariable("TABMP_CLOUD_STORAGE", null);
        Environment.SetEnvironmentVariable("TABMP_PROBE_PLAY", null);
        var run=new NativePlayTest();
        Rejected(run);
        Environment.SetEnvironmentVariable("TABMP_PROBE_PLAY","1");
        Environment.SetEnvironmentVariable("TABMP_CLOUD_STORAGE","managed");
        Rejected(run);
        Environment.SetEnvironmentVariable("TABMP_CLOUD_STORAGE",null);
        Rejected(run,2);
        ReplayClock.NativeSeat=true; Rejected(run); ReplayClock.NativeSeat=false;
        Mayors.RoomRound=1; Check(run.Next(1,1)==null); Mayors.RoomRound=0;
        var cc=Add(new CommandCenter { ID=1 });
        var tent=new Build { ID=2, Entity=new TentHouse() };
        var wood=new Build { ID=3, Entity=new Sawmill() };
        cc.C.AvailableCommands.AddRange(new[]{tent,wood});
        var before=tent.Entity.Position;
        Check(run.Next(1,1).Kind==(ushort)CmdKind.HudExecute && HudSnapshot.Input.CommandId==2);
        Check(tent.Entity.Position==before && DXGame.Current.All.Count==1);
        Check(run.Summary.Contains("nextMayor=211") && run.Summary.Contains("started=0"));
        var site=HudSnapshot.Input.MousePoint;
        var house=Add(new TentHouse {ID=2, Position=site, IsBeingBuilt=true});
        Check(run.Next(31,1)!=null && HudSnapshot.Input.CommandId==3 && HudSnapshot.Input.MouseCell==new Point(54,55));
        Check(run.Summary.Contains("started=1 completed=0") && wood.Entity.Position==before);
        cc.C.AvailableCommands.Clear();
        house.IsBeingBuilt=false;
        var lab=Add(new WoodWorkshop {ID=4});
        var train=Add(new SoldiersCenter {ID=5});
        var research=new TechWoodHouse { ID=11 };
        var farm=new TechFarms { ID=12,Legal=false };
        var market=new TechMarket { ID=13 };
        var ranger=new Train {ID=14, Entity=new Ranger()};
        var upgrade=new Upgrade { ID=15, Entity=new CottageHouse(), Legal=false };
        house.C.AvailableCommands.Add(upgrade);
        train.C.AvailableCommands.Add(ranger);
        lab.C.AvailableCommands.AddRange(new Technology[]{market,farm,research});
        Hud.State.OnlyOneExecutedCommandsFinished[13]=1;
        Check(run.Next(61,1)!=null && HudSnapshot.Input.CommandId==11 && run.Summary.Contains("completed=1"));
        lab.C.Current=research;
        Check(run.Next(91,1)!=null && HudSnapshot.Input.CommandId==14);
        train.C.Current=ranger;
        Check(run.Next(121,1)==null && run.Next(421,1)==null);
        Check(run.Summary.Contains("train=1 trained=0 tech=1 researched=0"));
        lab.C.Current=train.C.Current=null;
        Hud.State.OnlyOneExecutedCommandsFinished[11]=1;
        Add(new Ranger {ID=9});
        upgrade.Legal=true;
        Check(run.Next(451,1)!=null && HudSnapshot.Input.CommandId==15);
        Check(run.Summary.Contains("train=1 trained=1 tech=1 researched=1"));
        house.C.Current=upgrade;
        Check(run.Next(481,1)==null && run.Summary.Contains("upgraded=0"));
        Retire(house);
        Add(new CottageHouse {ID=10,Position=site,CreatedByUpgrading=true});
        farm.Legal=true;
        Hud.State.Population=211;
        Check(run.Next(511,1)!=null && HudSnapshot.Input.CommandId==12);
        Check(run.Summary.Contains("upgraded=1") && run.Summary.Contains("mayors=0 nextMayor=211"));
        Hud.State.MayorStates.Add("a");
        var gold=Add(new PickableGold {ID=17});
        Check(run.Next(541,1)==null && run.Summary.Contains("mayors=1 nextMayor=422"));
        Class52.class52_0.Visible=true;
        gold.Components.Add(new CSelectable());
        Check(run.Next(571,1)==null);
        gold.Components[0].CanBeSelectedOnMap=true;
        Check(run.Next(601,1).Kind==(ushort)CmdKind.HudRightClick && HudSnapshot.Input.MouseEntity==17);
        Retire(gold);
        Check(run.Next(631,1)==null && run.Summary.Contains("pickup=1 taken=0"));
        Hud.State.Taken++;
        Check(run.Next(661,1)==null && run.Summary.Contains("pickup=1 taken=1"));
        ZX.GameSystems.ZXLevelExtension.State.AllowMayors=false;
        Check(run.Next(691,1)==null && run.Summary.Contains("nextMayor=0"));
        Check(Hud.State.OnlyOneExecutedCommandsFinished.Count==2 && Hud.State.Gold==500);
    }
}
'''
