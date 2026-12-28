"""Exercise the native display-only projectile, muzzle and effect stream."""

from pathlib import Path
import runpy
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent
HIT_SOURCE = HERE.parents[1] / 'mod' / 'TABMP.LS2' / 'TABMP.Sim' / 'HitEffects.cs'


def prepare_hits(root):
    source = root / 'TABMP.Sim' / 'HitEffects.cs'
    source.parent.mkdir(exist_ok=True)
    shutil.copyfile(HIT_SOURCE, source)
    runpy.run_path(str(HERE / 'prepare_hiteffects.py'))['apply'](root)
    return source


class NativeEffectTests(TestCase):
    def test_prepare_native_hits(self):
        original = HIT_SOURCE.read_bytes()
        with TemporaryDirectory() as directory:
            root = Path(directory)
            source = prepare_hits(root)
            text = source.read_text()
            self.assertEqual(text.count('NativeEffects.HiddenHit('), 1)
            self.assertLess(text.index('NativeEffects.HiddenHit('), text.index('DXRandom global'))
            self.assertLess(text.index('NativeEffects.HitScope('), text.index('_spawn.Invoke('))
            apply = runpy.run_path(str(HERE / 'prepare_hiteffects.py'))['apply']
            with self.assertRaises(ValueError):
                apply(root)
            changed = original.decode().replace('DXRandom global =', 'DXRandom other =')
            source.write_text(changed)
            with self.assertRaises(ValueError):
                apply(root)
            self.assertEqual(source.read_text(), changed)
        self.assertEqual(HIT_SOURCE.read_bytes(), original)

    def test_fire_bindings(self):
        mod = Path(__file__).resolve().parents[2] / 'mod' / 'TABMP.LS2'
        for suffix in ('', '.steam'):
            rows = (mod / f'TABMP.namemap{suffix}.tsv').read_text().splitlines()
            fields = {row.split('\t')[1] for row in rows if row.startswith('F\t')}
            for field in ('ZX.Entities.Fire::dxobject_0', 'ZX.Entities.Fire::int_0', 'ZX.Entities.Fire::bool_0',
                          'ZX.Entities.Fire::bool_3', 'ZX.Entities.Fire::dxentityRef_0', 'ZX.Components.CLife::int_0',
                          'ZX.Components.CInflamable::dxentityRef_0'):
                self.assertIn(field, fields)
            for member in ('ZX.Components.CInflamable::get_IsBurning', 'GClass119+GClass127::smethod_21',
                           'GClass31+GClass40::smethod_47'):
                self.assertIn(f'S\t{member}\t', rows)
            self.assertIn('S\tClass47::smethod_0\tDXVision.DXEntityTemplate|System.Drawing.PointF|'
                          'System.Drawing.SizeF|System.Single|System.Boolean', rows)
            self.assertIn('S\tClass47::smethod_1\tDXVision.DXEntityTemplate|System.Drawing.PointF|'
                          'System.Drawing.SizeF|System.Single|System.Boolean|System.Int32', rows)
            for method in ('smethod_3', 'smethod_4'):
                self.assertIn(f'S\tClass47::{method}\tDXVision.DXEntity|ZX.ZXDamageType', rows)
            self.assertIn('S\tZX.Components.CLife::method_3\tSystem.Single', rows)
            self.assertIn('S\tZX.Components.CShotEffect::method_3\tSystem.Int32', rows)

    @skipUnless(shutil.which("dotnet"), "Requires a .NET SDK")
    def test_native_effects(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(Path(__file__).with_name("NativeEffects.cs"), root / "NativeEffects.cs")
            shutil.copyfile(Path(__file__).with_name("NativeFire.cs"), root / "NativeFire.cs")
            prepare_hits(root)
            (root / "Program.cs").write_text('#define HITS\n' + HARNESS)
            (root / "Tests.csproj").write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(["dotnet", "run", "--configuration", "Release"], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using DXVision;
using TABMP.Game;
using TABMP.MP;
using TABMP.Sim;

namespace DXVision
{
    class DXRandom
    {
        public static DXRandom Global = new();
        public int Draws;
        public int Next(int n)
        {
            if (!SimContext.Visual || n != 2) throw new Exception("invalid visual RNG");
            Draws++;
            return 1;
        }
        public float NextFloat()
        {
            if (!SimContext.Visual) throw new Exception("gameplay RNG");
            Draws++;
            return .5f;
        }
    }
    static class Area
    {
        public static PointF GetRandomPoint(this RectangleF area) =>
            new(area.Left + DXRandom.Global.NextFloat() * area.Width, area.Top + DXRandom.Global.NextFloat() * area.Height);
    }
    class DXEntityTemplate
    {
        public ulong ID;
        public ulong? IDClip, IDImage;
        public Type ClassType;
        public Dictionary<int, object> ComponentTemplateConfigurations = new();
        public DXEntity Entity => throw new Exception("template instantiation");
    }
    class DXScene { public static DXScene Current = new(); public int VirtualTimeInt; }
    class DXAtlasImageInfo
    {
        public int Number;
        public void SetImageFor(DXObject o)
        {
            o.Index = Number;
            o.Updates++;
        }
    }
    class DXAtlas
    {
        public static DXAtlas Local = new();
        public static int Loads;
        public DXProjectImage FullImage = new();
        public static DXAtlas GetAtlas(string file)
        {
            if (file != "local" || !SimContext.Visual) throw new Exception("untrusted atlas");
            Loads++;
            return Local;
        }
        public List<DXAtlasImageInfo> GetFrames(string name)
        {
            if (name != "flame") throw new Exception("wrong frame group");
            return Enumerable.Range(0,4).Select(i => new DXAtlasImageInfo { Number=i }).ToList();
        }
        public DXAtlasImageInfo GetFrameLooped(List<DXAtlasImageInfo> frames, float factor) =>
            frames[(int)(factor * frames.Count) % frames.Count];
        public DXAtlasImageInfo GetFrame(List<DXAtlasImageInfo> frames, float factor) =>
            frames[Math.Min(frames.Count - 1, (int)(factor * frames.Count))];
    }
    class DXComponentAtlasClip : DXComponent
    {
        public bool FollowGameSpeed;
        public bool? Reverse;
        public int TimeAnimationStart;
        public TTemplateConfiguration TemplateConfiguration => throw new Exception("live template accessed");
        public void OnSceneAdded() => throw new Exception("randomized local phase");
        public void Entity_EventOnUpdate() => throw new Exception("local animation finished");
        public void LoadAtlas() => throw new Exception("component modified");
        public enum TActionOnFinish { None, DisposeEntity, DisposeEntityInPool }
        TTemplateConfiguration _TemplateConfiguration;
        public void Set(TTemplateConfiguration config) => _TemplateConfiguration = config;
        public int Finished;
        void Finish()
        {
            if (!SimContext.Visual || SimContext.InSim || Driver.InTick || Entity.Disposed)
                throw new Exception("invalid clip completion");
            Finished++;
            Entity.InScene = false;
            Entity.Disposed = true;
        }
        public class TTemplateConfiguration
        {
            public TActionOnFinish ActionOnFinish;
            public bool BackToBeginning;
            public bool IsFinished(int time) => !Loop && time >= Duration * (BackToBeginning ? 2 : 1);
            public string File = "local", Name = "flame";
            public DXAtlas Atlas;
            public bool Loop = true;
            public int Duration = 1000;
            public int Samples;
            public float GetFactorFrame(int elapsed, bool? reverse)
            {
                Samples++;
                float t = Loop ? elapsed % Duration / (float)Duration : Math.Min(1f, elapsed / (float)Duration);
                return reverse == true ? 1f - t : t;
            }
        }
    }
    class DXProjectImage { public void SetImageFor(DXObject o) => o.Image = this; }
    class DXProject
    {
        public static DXProject Current = new();
        public SortedList<ulong, DXEntityTemplate> EntityTemplates = new();
        public DXObject_ProjectClip GetDXObjectFromClip(ulong id, SizeF? size, int phase)
        {
            if (id != 606 || !SimContext.Visual) throw new Exception("unexpected clip");
            return new DXObject_ProjectClip();
        }
        public DXProjectImage ImageGalleryFromID(ulong id) =>
            id == 1333999397267061206UL ? new DXProjectImage() : throw new Exception("unknown art");
    }
    class DXAnimation { public bool Paused; }
    class DXObject
    {
        public enum TBlendMode { Normal, Add }
        public TBlendMode BlendMode;
        public DXProjectImage Image;
        public DXIsometricGridObject Scene;
        public DXAnimation Animation = new();
        public float Angle, Opacity = 1;
        public float Contrast, HueRotation;
        public bool FlipX, FlipY;
        public int Index = -1, Updates;
        public float Saturation = 1, Brightness = 1;
        public SizeF Size = new(1,1);
        public PointF Center;
        public Color ColorHue;
        public int Z;
        public bool InheritImageAttributes;
        public void RemoveFromScene()
        {
            if (Scene != null && !Scene.Items.Remove(this)) throw new Exception("double removal");
            Scene = null;
        }
    }
    class DXIsometricGridObject
    {
        public static DXIsometricGridObject Current = new();
        public List<DXObject> Items = new();
        public void AddObject(DXObject o)
        {
            if (o.Scene != null || !SimContext.Visual) throw new Exception("invalid attachment");
            Items.Add(o);
            o.Scene = this;
        }
    }
    class DXObject_ProjectClip : DXObject
    {
        public bool FollowGameSpeed, _StartScriptLoop;
        public float _StartScriptSpeed = 1;
        public int _StartScriptDelay, _StartScriptStartingTime, Starts;
        public void StartScript(int delay, bool loop, float speed, bool remove, int start)
        {
            if (remove || !SimContext.Visual || Scene == null) throw new Exception("invalid drawing clip");
            Starts++;
            _StartScriptDelay = delay;
            _StartScriptLoop = loop;
            _StartScriptSpeed = speed;
            _StartScriptStartingTime = start;
        }
    }
    class DXComponent { public DXEntity Entity; }
    class DXComponentDefaultVisualState : DXComponent {}
    class DXEntity
    {
        public ulong ID = 700;
        public DXEntityTemplate Template;
        public object Body;
        public bool Disposed, InScene;
        public float Angle;
        public bool FlipX, FlipY;
        public PointF Position, _LastPosition;
        public RectangleF Area;
        public Point Cell;
        public float _H;
        public float H => _H;
        int GetZ() => (int)Position.Y + 730;
        public List<DXComponent> Components = new();
        public DXObject SceneObject = new();
        public void AddToScene()
        {
            if (!SimContext.Visual || InScene || !(this is Missile)) throw new Exception("scene");
            InScene = true;
            DXGame.Current.List.Add(this);
        }
    }
    class Actor : DXEntity
    {
        public Command CurrentAttackCommand => null;
        public ActorParams method_22() => new();
    }
    class ActorParams { public float HeightDiv2 => 6; }
    class Command
    {
        public int Damage { get; set; }
        public float EffectRadius => 0;
        public Command method_15() => this;
        public void method_26() => throw new Exception("executed a game command");
    }
    class CommandTarget { public Ref dxentityRef_0; }
    class Rifleman : Actor {}
    class Titan : Actor {}
    class Executor : Actor {}
    class Hero : Actor { public static Hero smethod_4() => null; }
    class Portable : Actor {}
    class DXGame
    {
        public static DXGame Current;
        public int GameTimeInt;
        public List<DXEntity> List = new();
        public IEnumerable<DXEntity> EntitiesOfType(Type type) => List.Where(type.IsInstanceOfType);
        public int Lookups;
        public DXEntity GetEntityByID(ulong id)
        {
            Lookups++;
            foreach (var e in List) if (e.ID == id) return e;
            return null;
        }
    }
    class DXPool { public static T New<T>() where T:new() => new T(); }
    static class DXWorldGrid
    {
        public static bool[,] VisibleCells;
        public static PointF ScenePointFromWorldPoint(PointF p, float h) => new PointF(p.X, p.Y - h);
        public static bool ExistCell(Point p) => (uint)p.X < 32 && (uint)p.Y < 32;
        public static Point CellFromPoint(PointF p) => Point.Round(p);
    }
}
namespace HarmonyLib
{
    public static class Priority { public const int Last = 0; }
    public class HarmonyMethod
    {
        public int priority = -1;
        public readonly MethodInfo method;
        public HarmonyMethod(Type owner, string method)
        {
            this.method = owner.GetMethod(method, G.All) ?? throw new Exception("Missing hook");
        }
    }
    public class Harmony
    {
        public readonly Dictionary<MethodInfo, HarmonyMethod> Prefixes = new();
        public void Patch(MethodInfo m, HarmonyMethod prefix=null, HarmonyMethod postfix=null,
            HarmonyMethod transpiler=null, HarmonyMethod finalizer=null)
        {
            if (m == null) throw new Exception("Missing original");
            if (prefix != null) Prefixes[m] = prefix;
        }
    }
}
namespace TABMP
{
    static class Patches { public static bool MP = true; }
    static class ReplayClock { public static bool Native, NativeSeat, Optimize; }
    static class ModInfo
    {
        public const string ExpectedExeMd5 = "verified";
        public sealed class Model { public string Id = "gog", Md5 = ExpectedExeMd5; }
        public static Model Build = new();
    }
}
namespace TABMP.Sim
{
    class SimContext
    {
        public static bool InSim, Visual;
        public static bool InVisual => Visual;
        public static void EnterVisual() => Visual = true;
        public static void ExitVisual() => Visual = false;
    }
    class Driver { public static bool InTick; }
}
namespace TABMP.Game
{
    class Log { internal static void Info(string msg) {} internal static void Warn(string msg) {} }
    enum Model : byte { None, Arrow, TestBall, Missile, Venom, BigArrow, Grenade }
    enum Cause { None, Shot, Arrow, Fire, ZombieClaw, ZombieVenom, Melee, Shock, Water }
    enum Blast { None, WoodMedium, StoneMedium, BloodMedium, FireMedium, Venom, Debris, MachineGun,
        ExplosionSmallFire, ExplosionInfectedCapsule, WoodBig, StoneBig, WoodAndStoneBig }
    class Hud { public static Type ZXEntityType = typeof(Actor); }
    static class G
    {
        public const BindingFlags All = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        public static Type T(string s) => s switch {
            "ZX.ZXProyectileType" => typeof(Model), "ZX.ZXDamageType" => typeof(Cause),
            "ZX.ZXExplosionType" => typeof(Blast), "ZX.Entities.Proyectile" => typeof(Missile),
            "ZX.Components.CShotEffect" => typeof(Flash), "GClass119+GClass127" => typeof(Art),
            "ZX.Components.CLife" => typeof(Life), "ZX.Components.CInflamable" => typeof(Fuel),
            "ZX.Entities.Fire" => typeof(Fire), "GClass31+GClass40" => typeof(Art),
            "ZX.Commands.ZXCommand" => typeof(Command), "ZX.Commands.ZXCommandTarget" => typeof(CommandTarget),
            "ZX.Entities.ZXEntity" => typeof(Actor), "ZX.Entities.Hero" => typeof(Hero),
            "ZX.Entities.Titan" => typeof(Titan), "ZX.Entities.Executor" => typeof(Executor),
            "ZX.Entities.SoldierRegular" => typeof(Rifleman), "ZX.Entities.MachineWeaponPortable" => typeof(Portable),
            "ZX.Entities.HB" => typeof(Portable), "ZX.Entities.HA" => typeof(Hero),
            "Class47" => typeof(FX), _ => throw new Exception("Missing type: " + s)
        };
        public static FieldInfo F(string s) => T(s.Split("::")[0]).GetField(s.Split("::")[1], All);
        public static MethodInfo M(string s, params Type[] _) => T(s.Split("::")[0]).GetMethod(s.Split("::")[1], All);
    }
    class Missile : DXEntity
    {
        public Model zxproyectileType_0 = Model.Arrow;
        public PointF pointF_0 = new(1,2), pointF_1 = new(7,8);
        public float float_2 = 4, float_14;
        public void method_3()
        {
            if (Disposed || !DXGame.Current.List.Remove(this)) throw new Exception("Duplicate free");
            Disposed = true;
        }
        public void OnUpdate() => throw new Exception("Local simulation");
        public void method_2() => throw new Exception("Local damage");
    }
    class Flash : DXComponent
    {
        public int int_1, triggers;
        public bool bool_1;
        public DXObject dxobject_0 = new(), dxobject_1 = new();
        public void method_3(int angle) => int_1 = angle;
        public void method_8() { triggers++; dxobject_0.Animation.Paused = dxobject_1.Animation.Paused = false; }
        public void method_7() => throw new Exception("Local watcher");
    }
    class Life : DXComponent
    {
        public int int_0;
        public int flinches;
        public float last;
        public void method_3(float amount)
        {
            if (!SimContext.Visual || Driver.InTick || SimContext.InSim) throw new Exception("Visual scope");
            flinches++;
            last = amount;
        }
        public void method_9() => throw new Exception("Local damage calculation");
    }
    class Fire : DXEntity
    {
        public int int_0;
        public bool bool_0, bool_3;
        public Ref dxentityRef_0;
        public DXObject dxobject_0;
        public void OnUpdate() => throw new Exception("burn damage");
    }
    struct Ref
    {
        public DXEntity actor;
        public int reads;
        public DXEntity Entity { get { reads++; return actor; } }
    }
    class Fuel : DXComponent
    {
        public Ref dxentityRef_0;
        public bool IsBurning => throw new Exception("local fuel consulted");
        public string Status()
        {
            var args = new object[] { this, false };
            var run = (bool)typeof(NativeFire).GetMethod("Status", G.All).Invoke(null, args);
            return run ? "original" : (bool)args[1] ? "lit" : "out";
        }
    }
    static class Art
    {
        public static DXEntityTemplate A = new(), B = new(), C = new();
        public static DXEntityTemplate smethod_8() => A;
        public static DXEntityTemplate smethod_10() => B;
        public static DXEntityTemplate smethod_11() => C;
        public static DXEntityTemplate Flame = new() { ID = 539, IDClip = 606 };
        public static DXEntityTemplate smethod_21() => Flame;
        public static DXProjectImage smethod_47() => null; // no accessor on this build
    }
    static class FX
    {
        public static Action<DXEntityTemplate> Spawn;
        public static Action<DXEntityTemplate,PointF,SizeF,float,bool,int> RecordImpact;
        public static PointF Position;
        public static SizeF Size;
        public static float Height;
        public static DXEntity smethod_0(DXEntityTemplate model, PointF p, SizeF size, float height, bool speed)
            => throw new Exception("production factory invoked twice");
        public static List<string> Seen = new();
        static void Add(string s)
        {
            if (!SimContext.Visual || SimContext.InSim) throw new Exception("Wrong scope");
            Seen.Add(s);
        }
        public static Action<DXEntity,Cause,bool> RecordActor;
        public static void smethod_3(DXEntity entity,Cause reason)
        {
            if (RecordActor != null) { RecordActor(entity, reason, false); return; }
            Add("hurt"+reason);
        }
        public static void smethod_4(DXEntity entity,Cause reason)
        {
            if (RecordActor != null) { RecordActor(entity, reason, true); return; }
            var fuel = entity.Components.OfType<Fuel>().FirstOrDefault();
            Add("fatal"+reason + fuel?.Status());
        }
        public static void smethod_6(Blast style,PointF p,SizeF size,float v) => Add("blast"+style);
        public static void smethod_7(Blast style,DXEntity actor,SizeF size) => Add("actor"+style);
        public static void smethod_8(Point p,float v) => Add("shake"+p.X);
        public static void smethod_9(Blast style,DXEntity actor,bool b) => Add("demolish"+b);
        public static DXEntity smethod_1(DXEntityTemplate model,PointF p,SizeF size,float v,bool flag,int range)
        {
            if (SimContext.InSim)
            {
                if (!SimContext.Visual) throw new Exception("authority visual scope");
                if (TABMP.ReplayClock.Native && !TABMP.ReplayClock.NativeSeat)
                    typeof(NativeEffects).GetMethod("Contact", G.All).Invoke(null,
                        new object[] { model,p,size,v,flag,range });
                return null;
            }
            if (RecordImpact != null)
            {
                RecordImpact(model, p, size, v, flag, range);
                return null;
            }
            Position = p; Size = size; Height = v;
            Add("impact"+ReferenceEquals(model,Art.B)+range);
            Spawn?.Invoke(model);
            return null;
        }
    }
}
class Tests
{
    static DXGame server = new(), client = new();
    static void Check(bool condition, string reason)
    {
        if (!condition) throw new Exception(reason);
    }
    static void Call(string name, params object[] args) =>
        typeof(NativeEffects).GetMethod(name, G.All).Invoke(null, args);
    static byte[] Send(NativeEffects source, int tick)
    {
        DXGame.Current = server;
        using var bytes = new MemoryStream();
        source.Write(new BinaryWriter(bytes), tick);
        return bytes.ToArray();
    }
    static byte[] Checkpoint(NativeEffects source, int tick)
    {
        DXGame.Current = server;
        using var bytes = new MemoryStream();
        source.WriteCheckpoint(new BinaryWriter(bytes), tick);
        return bytes.ToArray();
    }
    static void Receive(NativeEffects target, int tick, byte[] data)
    {
        DXGame.Current = client;
        using var r = new BinaryReader(new MemoryStream(data));
        target.Read(r, tick);
        Check(r.BaseStream.Position == data.Length, "Unread effects");
    }
    static void Reject(NativeEffects target, int tick, byte[] data)
    {
        try { Receive(target, tick, data); }
        catch (InvalidDataException) { return; }
        catch (EndOfStreamException) { return; }
        throw new Exception("Invalid batch accepted");
    }
    static void Main()
    {
        NativeEffects.Install(new HarmonyLib.Harmony(), true);
        var source = new NativeEffects(true);
        var actor = new Actor { ID = 42, InScene = true };
        var muzzle = new Flash { Entity = actor, int_1 = 123 };
        var missile = new Missile { ID = 77, Position = new(2,3), _H = 7, InScene = true };
        missile.SceneObject.Angle = 18;
        missile.SceneObject.Opacity = 0.25f;
        server.List.Add(missile);
        var replica = new Actor { ID = 42, InScene = true };
        var mirrored = new Flash { Entity = replica };
        var life = new Life { Entity = replica };
        replica.Components.Add(mirrored);
        replica.Components.Add(life);
        client.List.Add(replica);
        client.List.Add(new Missile { InScene = true });
        DXGame.Current = client;
        var receiver = new NativeEffects(false);
        Check(client.List.Count == 1, "Seed projectile leaked");
        var p = new PointF(8, 3);
        var size = new SizeF(1, 2);
        Call("Hurt", actor, Cause.Arrow);
        Call("Fired", muzzle);
        Call("Blast", Blast.Venom, p, size, 1f, false);
        Call("Contact", Art.B, p, size, 2f, true, 180);
        Call("Unwrap", true);
        Call("Contact", Art.B, p, size, 2f, true, 180);
        Call("Contact", new DXEntityTemplate(), p, size, 2f, true, 180);
        Call("Demolish", Blast.WoodBig, actor, true, false);
        Call("Unwrap", true);
        Call("ActorBlast", Blast.FireMedium, actor, size, false);
        Call("Unwrap", true);
        Call("Tremor", new Point(9, 8), 7f);
        Call("Death", actor, Cause.Shock);
        Call("Vibrate", new Life { Entity = actor }, .375f);
        var packet = Send(source, 0);
        Reject(receiver, -1, packet);
        for (int i = 0; i < packet.Length; i++) Reject(receiver, 0, packet.Take(i).ToArray());
        var malformed = packet.ToArray();
        malformed[10] = 255;
        Reject(receiver, 0, malformed);
        malformed = packet.ToArray();
        Array.Copy(BitConverter.GetBytes(float.NaN), 0, malformed, 11, 4);
        Reject(receiver, 0, malformed);
        malformed = packet.ToArray();
        Array.Copy(BitConverter.GetBytes(float.PositiveInfinity), 0, malformed, malformed.Length - 4, 4);
        Reject(receiver, 0, malformed);
        malformed = packet.ToArray();
        malformed[0] = 2;
        Reject(receiver, 0, malformed.Take(51).Concat(packet.Skip(2)).ToArray());
        Check(FX.Seen.Count == 0 && mirrored.triggers == 0 && life.flinches == 0 && client.List.Count == 1,
            "Partial replay");
        Receive(receiver, 0, packet);
        Receive(receiver, 0, packet);
        Reject(receiver, 2, packet);
        Check(!SimContext.Visual && FX.Seen.SequenceEqual(new[] {
            "hurtArrow", "blastVenom", "impactTrue180", "demolishTrue", "actorFireMedium", "shake9", "fatalShock"
        }), string.Join(",", FX.Seen));
        var arrow = (Missile)client.List.Last();
        Check(client.List.Count == 2 && arrow.ID != missile.ID && arrow.Position == missile.Position &&
            arrow._H == 7 && arrow.float_14 == 7 && arrow.SceneObject.Angle == 18 &&
            arrow.SceneObject.Opacity == .25f, "Projectile pose or remote identity");
        Check(mirrored.triggers == 1 && mirrored.int_1 == 123, "Muzzle trigger");
        Check(life.flinches == 1 && life.last == .375f, "Missing or repeated flinch");
        muzzle.int_1 = 57;
        missile.Position = new(3,4);
        missile._H = 5;
        missile.SceneObject.Opacity = 0;
        Call("Vibrate", new Life { Entity = actor }, .25f);
        var ongoing = Send(source, 1);
        Receive(receiver, 1, ongoing);
        Check(life.flinches == 2 && life.last == .25f, "Live flinch not delivered");
        Check(mirrored.triggers == 1 && mirrored.int_1 == 57 && arrow.Position == missile.Position &&
            arrow._LastPosition == missile.Position && client.List.Count == 2 && arrow.SceneObject.Opacity == 0,
            "Repeated launch or stale visibility");
        Check(receiver.Moving, "Missing motion");
        receiver.Present(.5f);
        Check(arrow.Position == new PointF(2.5f,3.5f) && arrow._LastPosition == arrow.Position &&
            arrow._H == 6 && arrow.float_14 == 6, "Wrong intermediate shot");
        receiver.Present(1);
        Check(arrow.Position == missile.Position && arrow._H == 5, "Wrong terminal shot");
        // A paused returning player must see exactly the last published
        // projectile state. The next live hit must not be consumed or replayed.
        server.List.Clear();
        Call("Hurt", actor, Cause.Melee);
        try { Checkpoint(source, 0); throw new Exception("Expired effect baseline"); }
        catch (InvalidDataException) { }
        var live = client;
        var returned = new Actor { ID = 42, InScene = true };
        var light = new Flash { Entity = returned };
        var returnedLife = new Life { Entity = returned };
        returned.Components.Add(light);
        returned.Components.Add(returnedLife);
        var checkpoint = Checkpoint(source, 1);
        DXGame.Current = client = new DXGame();
        client.List.Add(returned);
        var resume = new NativeEffects(false);
        Receive(resume, 1, checkpoint);
        Receive(resume, 1, checkpoint);
        var shot = (Missile)client.List.Last();
        Check(client.List.Count == 2 && shot.Position == arrow.Position && shot._H == arrow._H &&
            shot.SceneObject.Opacity == 0 && light.triggers == 0 && FX.Seen.Count == 7 &&
            returnedLife.flinches == 0, "Bad paused checkpoint");
        client = live;
        muzzle.dxobject_0.Animation.Paused = true;
        Receive(receiver, 2, Send(source, 2));
        Check(arrow.Disposed && client.List.Count == 1 && mirrored.dxobject_1.Animation.Paused, "Retire");
        Check(FX.Seen.Count == 8 && FX.Seen.Last() == "hurtMelee", "Live hit consumed by checkpoint");
        Receive(receiver, 3, Send(source, 3));
        var reconnect = new NativeEffects(false);
        using var blank = new MemoryStream();
        NativeEffects.WriteEmpty(new BinaryWriter(blank), 620);
        Receive(reconnect, 620, blank.ToArray());
        Reject(reconnect, 622, packet);
        Receive(reconnect, 621, ongoing);
        Check(FX.Seen.Count == 8 && mirrored.triggers == 2 && client.List.Count == 2, "Resume");

        // Keep a muzzle active across the return. The baseline is read
        // *before* the actor appears, followed by two more samples of this
        // same serial. A fresh real shot must still trigger exactly once.
        DXGame.Current = server = new DXGame();
        var held = new NativeEffects(true);
        muzzle.dxobject_0.Animation.Paused = false;
        Call("Fired", muzzle);
        Send(held, 0);
        var saved = Checkpoint(held, 0);
        DXGame.Current = client = new DXGame();
        var waiting = new NativeEffects(false);
        Receive(waiting, 0, saved);
        client.List.Add(returned);
        Receive(waiting, 1, Send(held, 1));
        Receive(waiting, 2, Send(held, 2));
        Check(light.triggers == 0 && !muzzle.dxobject_0.Animation.Paused, "replayed pre-return muzzle");
        Call("Fired", muzzle);
        Receive(waiting, 3, Send(held, 3));
        Receive(waiting, 4, Send(held, 4));
        Check(light.triggers == 1, "next genuine muzzle lost or repeated");
        muzzle.dxobject_0.Animation.Paused = true;
        Receive(waiting, 5, Send(held, 5));
        Receive(waiting, 6, Send(held, 6));
        Check(light.dxobject_0.Animation.Paused && light.dxobject_1.Animation.Paused, "flash did not stop");

        // A lethal volley can retire every target in a single frame. The
        // effects section runs before the seat retires those visual actors.
        FX.Seen.Clear();
        var causes = Enum.GetValues<Cause>();
        ulong id = 100;
        foreach (var cause in causes)
        {
            client.List.Add(new Actor { ID = ++id, InScene = true });
            Call("Death", new Actor { ID = id }, cause);
        }
        var volley = Send(held, 7);
        Receive(waiting, 7, volley);
        Check(FX.Seen.SequenceEqual(causes.Select(c => "fatal" + c)), "lost or reordered death effects");
        Receive(waiting, 7, volley);
        var afterDeaths = Checkpoint(held, 7);
        DXGame.Current = client;
        var later = new NativeEffects(false);
        Receive(later, 7, afterDeaths);
        Check(FX.Seen.Count == causes.Length, "death replay on duplicate frame or return");
        IndependentEffectIds();
        FirstFrameEffects();
        Burning();
        MissingFire();
        AtlasFire();
        DecorationLifetime();
#if HITS
        CameraHits();
#endif
        DenseImpacts();
        DenseActorEffects();
        RemoteHits();
    }

    class WrongHit
    {
        static bool Return(DXEntity e, Cause cause) => true;
        static void ActorType(Actor e, Cause cause) {}
        static void DamageType(DXEntity e, int cause) {}
        static void Arity(DXEntity e) {}
        void Instance(DXEntity e, Cause cause) {}
    }

    static void RemoteHits()
    {
        DXGame.Current = server = new DXGame();
        var actor = new Actor { ID = 452, InScene = true };
        var wound = G.M("Class47::smethod_3");
        var fatal = G.M("Class47::smethod_4");
        var valid = typeof(NativeEffects).GetMethod("IsHitLeaf", G.All);
        bool Leaf(MethodInfo m) => (bool)valid.Invoke(null, new object[] { m });
        Check(Leaf(wound) && Leaf(fatal) && !typeof(WrongHit).GetMethods(G.All).Any(Leaf),
            "unverified effect signature accepted");
        TABMP.ReplayClock.Native = TABMP.ReplayClock.Optimize = true;
        TABMP.ReplayClock.NativeSeat = false;
        SimContext.InSim = SimContext.Visual = true;

        const string option = "TABMP_PROBE_REMOTE_HITS";
        void Install(string setting = "1", bool publishing = true)
        {
            Environment.SetEnvironmentVariable(option, setting);
            var h = new HarmonyLib.Harmony();
            NativeEffects.Install(h, publishing);
            foreach (var (method, hook) in new[] { (wound, "Hurt"), (fatal, "Death") })
            {
                bool present = h.Prefixes.TryGetValue(method, out var prefix);
                Check(present == publishing && (!present ||
                    prefix.method == typeof(NativeEffects).GetMethod(hook, G.All) &&
                    prefix.priority == HarmonyLib.Priority.Last), "hit prefix installation or priority");
            }
        }
        var hurt = typeof(NativeEffects).GetMethod("Hurt", G.All).CreateDelegate<Func<DXEntity,object,bool>>();
        var death = typeof(NativeEffects).GetMethod("Death", G.All).CreateDelegate<Func<DXEntity,object,bool>>();
        void Keep(string why)
        {
            Check(hurt(actor, Cause.Arrow) && death(actor, Cause.Melee), "skipped original " + why);
        }
        foreach (string setting in new string[] {null, "0", "true", " 1"})
        {
            Install(setting);
            var baseline = new NativeEffects(true);
            Keep("without opt-in");
            Check(BitConverter.ToUInt16(Send(baseline, 0), 4) == 2, "ordinary hit capture changed");
        }
        foreach (var build in new TABMP.ModInfo.Model[] {null, new() {Id="steam"}, new() {Md5="other"}})
        {
            TABMP.ModInfo.Build = build;
            Install();
            _ = new NativeEffects(true);
            Keep("on unsupported game build");
        }
        TABMP.ModInfo.Build = new();
        Install();
        Keep("without publisher");
        var source = new NativeEffects(true);
        TABMP.ReplayClock.Native = false;
        Keep("outside native mode");
        TABMP.ReplayClock.Native = true;
        TABMP.ReplayClock.Optimize = false;
        Keep("without optimization");
        TABMP.ReplayClock.Optimize = true;
        TABMP.ReplayClock.NativeSeat = true;
        Keep("on seat");
        TABMP.ReplayClock.NativeSeat = false;
        SimContext.Visual = false;
        Keep("outside visual scope");
        Check(BitConverter.ToUInt16(Send(source, 0), 4) == 8, "runtime guard lost captured events");
        SimContext.Visual = true;
        foreach (var hook in new[] {hurt, death})
        {
            Check(hook(null, Cause.Arrow) && hook(new Actor { ID = 0 }, Cause.Arrow),
                "missing target suppressed");
            Check(hook(actor, null) && hook(actor, (Cause)999) && hook(actor, (int)Cause.Arrow),
                "invalid cause suppressed");
        }
        Check(BitConverter.ToUInt16(Send(source, 1), 4) == 0, "invalid hits queued");

        int limit = (int)typeof(NativeEffects).GetField("Limit", G.All).GetRawConstantValue();
        for (int i = 0; i < limit; ++i) Check(!hurt(actor, Cause.Shot), "valid hit not offloaded");
        Keep("with full queue");
        Check(BitConverter.ToUInt16(Send(source, 2), 4) == limit, "overflow modified pending queue");
        Check(!hurt(actor, Cause.Arrow) && !death(actor, Cause.Melee), "hit or death not offloaded");
        var packet = Send(source, 3);
        Check(SimContext.Visual && SimContext.InSim, "prefix left its caller's visual scope");
        SimContext.Visual = SimContext.InSim = false;
        Install(publishing:false);
        DXGame.Current = client = new DXGame();
        client.List.Add(new Actor { ID = actor.ID, InScene = true });
        TABMP.ReplayClock.NativeSeat = true;
        var seat = new NativeEffects(false);
        FX.Seen.Clear();
        Receive(seat, 3, packet);
        Receive(seat, 3, packet);
        Check(FX.Seen.SequenceEqual(new[] {"hurtArrow", "fatalMelee"}) && !SimContext.Visual,
            "remote wound and fatal effects lost, repeated or out of order");
        // Installing a seat must also disable the optimization independently
        // of the transient runtime flags and current publisher.
        TABMP.ReplayClock.NativeSeat = false;
        SimContext.Visual = true;
        _ = new NativeEffects(true);
        Keep("after seat installation");
        SimContext.Visual = false;
    }

    static void DenseActorEffects()
    {
        const int count = 1024;
        DXGame.Current = server = new DXGame();
        var source = new NativeEffects(true);
        var actor = new Actor { ID = 452, InScene = true };
        var life = new Life { Entity = actor };
        for (int i = 0; i < count; i++)
        {
            Call("Hurt", actor, Cause.Arrow);
            Call("Vibrate", life, .375f);
            Call("Death", actor, Cause.Melee);
        }
        byte[] packet = Send(source, 0);
        DXGame.Current = client = new DXGame();
        var replica = new Actor { ID = actor.ID, InScene = true };
        var effect = new Life { Entity = replica };
        replica.Components.Add(effect);
        client.List.Add(replica);
        var seat = new NativeEffects(false);
        int calls = 0;
        FX.RecordActor = (e, cause, fatal) => {
            Check(SimContext.Visual && !SimContext.InSim && e == replica &&
                fatal == ((calls & 1) != 0) && cause == (fatal ? Cause.Melee : Cause.Arrow) &&
                effect.flinches == (calls + 1) / 2, "actor effect parameters or order");
            calls++;
        };
        Receive(seat, 0, packet);
        Check(calls == 2 * count && effect.flinches == count, "incomplete actor warmup");
        calls = effect.flinches = 0;
        using var reader = new BinaryReader(new MemoryStream(packet));
        long before = GC.GetAllocatedBytesForCurrentThread();
        seat.Read(reader, 1);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        FX.RecordActor = null;
        Check(calls == 2 * count && effect.flinches == count && effect.last == .375f &&
            life.flinches == 0 && !SimContext.Visual, "missing actor effects or modified authority");
        Console.WriteLine($"Native effects: {3 * count} actor effects, {allocated} bytes allocated after warmup");
        Check(allocated < 1024, "per-hit actor argument arrays or boxing");
    }

    static void DenseImpacts()
    {
        const int count = 1024;
        DXGame.Current = server = new DXGame();
        var source = new NativeEffects(true);
        var size = new SizeF(1,2);
        var pos = new PointF(3,4);
        for (int i = 0; i < count / 2; i++)
        {
            Call("Contact", Art.B, pos, size, 9f, false, 73);
            NativeEffects.HiddenHit(new Point(8,10), new RectangleF(7,9,2,2), size, 6f);
        }
        byte[] packet = Send(source, 0);
        DXGame.Current = client = new DXGame();
        var seat = new NativeEffects(false);
        DXWorldGrid.VisibleCells = new bool[32,32];
        DXWorldGrid.VisibleCells[8,10] = true;
        // Count without creating a string or an actual game object per hit.
        int calls = 0;
        FX.RecordImpact = (model, point, dimensions, height, flag, range) =>
        {
            Check(SimContext.Visual && !SimContext.InSim && dimensions == size, "impact scope or size");
            if ((calls & 1) == 0)
                Check(model == Art.B && point == pos && height == 9 && !flag && range == 73, "impact parameters");
            else
                Check(model == Art.C && point == new PointF(8,10) && height == 3 && flag && range == 180,
                    "spark parameters");
            calls++;
        };
        Receive(seat, 0, packet); // Warm the reader, lists, delegate and counters.
        Check(calls == count, "incomplete warmup volley");
        calls = 0;
        int draws = DXRandom.Global.Draws;
        using var reader = new BinaryReader(new MemoryStream(packet));
        long before = GC.GetAllocatedBytesForCurrentThread();
        seat.Read(reader, 1);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(calls == count && DXRandom.Global.Draws == draws + 4 * (count / 2) &&
            reader.BaseStream.Position == packet.Length && !SimContext.Visual, "incomplete impact volley");
        Console.WriteLine($"Native effects: {calls} impacts and sparks, {allocated} bytes allocated after warmup");
        Check(allocated < 1024, "per-hit argument arrays or boxing");

        // A failed local factory call skips only that effect.
        calls = 0;
        FX.RecordImpact = (_, _, _, _, _, _) => { if (++calls == 1) throw new Exception("missing art"); };
        Receive(seat, 2, packet);
        FX.RecordImpact = null;
        Check(calls == count && !SimContext.Visual, "impact failure interrupted subsequent effects");
    }

    static void FirstFrameEffects()
    {
        DXGame.Current = server = new DXGame();
        var source = new NativeEffects(true);
        var shooter = new Actor { ID = 12, InScene = true };
        var muzzle = new Flash { Entity = shooter, int_1 = 214 };
        var retired = new Actor { ID = 13, InScene = true };
        var absent = new Actor { ID = 14, InScene = true };
        Call("Fired", muzzle);
        Call("Hurt", shooter, Cause.Arrow);
        Call("Vibrate", new Life { Entity = shooter }, .125f);
        Call("ActorBlast", Blast.FireMedium, shooter, new SizeF(2, 1), false);
        Call("Unwrap", true);
        Call("Death", retired, Cause.Shock);
        Call("Hurt", absent, Cause.Water);
        var packet = Send(source, 0);
        var saved = Checkpoint(source, 0);

        FX.Seen.Clear();
        DXGame.Current = client = new DXGame();
        var seat = new NativeEffects(false);
        client.List.Add(new Actor { ID = retired.ID, InScene = true });
        Receive(seat, 0, packet);
        Check(FX.Seen.SequenceEqual(new[] { "fatalShock" }), "late fatal effect");
        // The world now retires the dead actor and attaches the shooter.
        client.List.Clear();
        var replica = new Actor { ID = shooter.ID, InScene = true };
        var light = new Flash { Entity = replica };
        var life = new Life { Entity = replica };
        replica.Components.Add(new Flash { Entity = retired });
        replica.Components.Add(light);
        replica.Components.Add(life);
        client.List.Add(replica);
        seat.ActorsReady();
        Check(light.triggers == 1 && light.int_1 == 214 && life.flinches == 1 && life.last == .125f &&
            FX.Seen.SequenceEqual(new[] { "fatalShock", "hurtArrow", "actorFireMedium" }) &&
            !SimContext.Visual, "lost or reordered first-frame effects");
        client.List.Add(new Actor { ID = absent.ID, InScene = true });
        seat.ActorsReady();
        Receive(seat, 0, packet);
        seat.ActorsReady();
        Receive(seat, 1, Send(source, 1));
        seat.ActorsReady();
        Check(FX.Seen.Count == 3 && life.flinches == 1 && light.triggers == 1,
            "repeated first-frame effect or leaked to another actor");

        // A returning seat may also attach a shooter after a paused serial.
        // Applying its tombstone must never replay that historical shot.
        client.List.Clear();
        var returning = new NativeEffects(false);
        Receive(returning, 0, saved);
        client.List.Add(replica);
        returning.ActorsReady();
        Check(light.triggers == 1 && light.dxobject_0.Animation.Paused && light.dxobject_1.Animation.Paused,
            "checkpoint flash did not remain paused after attach");
        FX.Seen.Clear();
    }

    static void IndependentEffectIds()
    {
        // A wire flight key need not be the local ID of the projectile.
        // Keep the two lifetimes independent even when their numbers match.
        DXGame.Current = server = new DXGame();
        var source = new NativeEffects(true);
        var actor = new Actor { ID = 77, InScene = true };
        var muzzle = new Flash { Entity = actor };
        var missile = new Missile { ID = actor.ID, InScene = true };
        server.List.Add(missile);
        Call("Fired", muzzle);
        DXGame.Current = client = new DXGame();
        var replica = new Actor { ID = actor.ID, InScene = true };
        var light = new Flash { Entity = replica };
        replica.Components.Add(light);
        client.List.Add(replica);
        var seat = new NativeEffects(false);
        var both = Send(source, 0);
        Receive(seat, 0, both);
        var first = client.List.OfType<Missile>().Single();
        Check(light.triggers == 1 && !first.Disposed, "overlapping keys");

        server.List.Clear();
        var flashOnly = Send(source, 1);
        // Two count words, one flash, then empty effects and fire sections.
        var duplicate = flashOnly[..^4].Concat(flashOnly.Skip(4)).ToArray();
        duplicate[2] = 2;
        Reject(seat, 1, duplicate);
        Check(!first.Disposed && light.triggers == 1, "partial duplicate flash");
        Receive(seat, 1, flashOnly);
        Check(first.Disposed && light.triggers == 1 && !light.dxobject_0.Animation.Paused,
            "flash kept an expired flight alive");

        actor.InScene = false;
        server.List.Add(missile);
        Receive(seat, 2, Send(source, 2));
        var second = client.List.OfType<Missile>().Single();
        Check(light.dxobject_0.Animation.Paused && !second.Disposed, "flight kept an expired flash alive");
        Receive(seat, 2, both); // Ignore a duplicate without retaining its membership.
        server.List.Clear();
        Receive(seat, 3, Send(source, 3));
        Check(second.Disposed && light.triggers == 1 && client.List.Count == 1, "stale effect IDs");
    }

#if HITS
    // Run the real privately prepared finalizer against two different
    // viewports, without invoking the damaging method_26.
    static void CameraHits()
    {
        HitEffects.Patch(new HarmonyLib.Harmony());
        var before = typeof(HitEffects).GetMethod("Prefix", G.All);
        var after = typeof(HitEffects).GetMethod("Finalizer", G.All);
        var visible = new bool[32,32];
        visible[8,10] = true;
        var elsewhere = new bool[32,32];
        elsewhere[2,1] = true;
        var actor = new Actor { Cell = new Point(8,10), Area = new RectangleF(7,9,2,2) };
        var cmd = new Command { Damage = 12 };
        var target = new CommandTarget { dxentityRef_0 = new Ref { actor = actor } };
        void Hit(bool[,] camera, Actor shooter, Exception error = null)
        {
            DXGame.Current = server;
            SimContext.InSim = true;
            DXWorldGrid.VisibleCells = camera;
            object[] args = { null };
            before.Invoke(null, args);
            if (camera != null && camera.GetLength(0) > 8 && camera.GetLength(1) > 10)
                Check(!DXWorldGrid.VisibleCells[8,10], "visible cells entered simulation");
            var result = after.Invoke(null, new object[] { error, args[0], cmd, shooter, target });
            Check(ReferenceEquals(result,error) && ReferenceEquals(DXWorldGrid.VisibleCells,camera) &&
                !SimContext.Visual && target.dxentityRef_0.reads == 0, "observer changed game state");
            SimContext.InSim = false;
        }
        NativeEffects.Install(new HarmonyLib.Harmony(), true);
        DXGame.Current = server = new();
        var source = new NativeEffects(true);
        DXGame.Current = client = new();
        var observer = new NativeEffects(false);
        var watching = new NativeEffects(false);
        var restored = new NativeEffects(false);
        FX.Seen.Clear();
        TABMP.ReplayClock.Native = true;
        Hit(elsewhere, new Rifleman());
        Check(HitEffects.Spawned == 0 && DXRandom.Global.Draws == 0, "hidden hit used server RNG");
        var hidden = Send(source, 0);
        Check(hidden.Length == 42 && hidden[6] == 8 && hidden[7] == 0, "missing remote spark");
        for (int i=0; i<hidden.Length; i++) Reject(watching, 0, hidden.Take(i).ToArray());
        foreach (int i in new[] { 8, 12, 16, 20, 24, 32, 36 })
        {
            var bad = hidden.ToArray();
            Array.Copy(BitConverter.GetBytes(float.NaN), 0, bad, i, 4);
            Reject(watching, 0, bad);
        }
        var invalid = hidden.ToArray();
        invalid[29] = 0xff;
        Reject(watching, 0, invalid);
        invalid = hidden.ToArray();
        invalid[7] = 4;
        Reject(watching, 0, invalid);
        DXWorldGrid.VisibleCells = elsewhere;
        Receive(observer, 0, hidden);
        DXWorldGrid.VisibleCells = visible;
        Receive(restored, 0, Checkpoint(source, 0));
        Check(FX.Seen.Count == 0 && DXRandom.Global.Draws == 0, "unseen or replayed spark");
        Receive(watching, 0, hidden);
        Receive(watching, 0, hidden);
        Check(FX.Seen.SequenceEqual(new[] { "impactFalse180" }) && DXRandom.Global.Draws == 4 &&
            FX.Position == new PointF(8,10) && FX.Size == new SizeF(.5f,.5f) && FX.Height == 3,
            "remote rifle spark did not match original visual sampling");

        Hit(visible, new Titan());
        var seen = Send(source, 1);
        Check(HitEffects.Spawned == 1 && DXRandom.Global.Draws == 8 && seen.Length == 34 &&
            seen[6] == 8 && seen[7] == 2, "visible hit was dropped or duplicated on server");
        DXWorldGrid.VisibleCells = elsewhere;
        Receive(observer, 1, seen);
        DXWorldGrid.VisibleCells = visible;
        Receive(watching, 1, seen);
        Check(FX.Seen.Count == 2 && DXRandom.Global.Draws == 8 && FX.Size == new SizeF(1,1) &&
            FX.Height == 3 && FX.Position == new PointF(8,10), "visible spark sampled twice");

        Hit(null, new Executor());
        var noCamera = Send(source, 2);
        DXWorldGrid.VisibleCells = null;
        Receive(observer, 2, noCamera);
        DXWorldGrid.VisibleCells = visible;
        Receive(watching, 2, noCamera);
        Check(FX.Seen.Count == 3 && FX.Size == new SizeF(2,2) && DXRandom.Global.Draws == 12,
            "no-camera authority lost the executor spark");

        Hit(new bool[0,0], new Portable());
        var smallCamera = Send(source, 3);
        DXWorldGrid.VisibleCells = new bool[1,1];
        Receive(observer, 3, smallCamera);
        Check(smallCamera.Length == 42 && FX.Seen.Count == 3 && DXRandom.Global.Draws == 12,
            "uninitialized camera grid disabled or drew a spark");

        Hit(elsewhere, new Actor());
        Hit(elsewhere, new Rifleman(), new Exception("failed attack"));
        cmd.Damage = 0;
        Hit(elsewhere, new Rifleman());
        cmd.Damage = 1;
        actor.Cell = new Point(35,40);
        Hit(elsewhere, new Hero());
        actor.Cell = new Point(8,10);
        TABMP.ReplayClock.NativeSeat = true;
        Hit(elsewhere, new Rifleman());
        TABMP.ReplayClock.NativeSeat = false;
        TABMP.ReplayClock.Native = false;
        Hit(elsewhere, new Rifleman());
        Hit(null, new Rifleman());
        Check(Send(source, 4).Length == 8 && DXRandom.Global.Draws == 12, "ineligible or non-native spark");
        Hit(visible, new Rifleman());
        Check(HitEffects.Spawned == 2 && DXRandom.Global.Draws == 16, "regular mode lost original spawn");
        // Same art and angle outside HitEffects are still a normal impact.
        Call("Contact", Art.B, new PointF(4,4), new SizeF(1,1), 1f, true, 180);
        Check(Send(source, 5)[6] == 5, "hit scope leaked into independent contact");
    }
#endif

    static void DecorationLifetime()
    {
        NativeEffects.Install(new HarmonyLib.Harmony(), false);
        DXGame.Current = server = new DXGame();
        var sender = new NativeEffects(true);
        DXGame.Current = client = new DXGame { GameTimeInt = 1100 };
        DXScene.Current.VirtualTimeInt = 1100;
        var seat = new NativeEffects(false);
        ulong id = 100;
        DXComponentAtlasClip Make(DXEntity e, bool loop = false, bool follow = true, bool pending = false,
            DXComponentAtlasClip.TActionOnFinish action = DXComponentAtlasClip.TActionOnFinish.DisposeEntityInPool)
        {
            e.Template = Art.B;
            e.ID = ++id;
            e.InScene = !pending;
            var c = new DXComponentAtlasClip { TimeAnimationStart = 1000, Entity = e, FollowGameSpeed = follow };
            c.Set(new() { Duration = 100, ActionOnFinish = action, Loop = loop, BackToBeginning = true });
            e.Components.Add(c);
            e.Components.Add(new DXComponentDefaultVisualState { Entity = e });
            Call("Created", Art.B, e);
            return c;
        }
        var outside = Make(new DXEntity());
        DXComponentAtlasClip live = null, pending = null, realtime = null, looped = null, actor = null,
            recycled = null, kept = null, replaced = null, solid = null, modified = null;
        FX.Spawn = _ => {
            live = Make(new DXEntity());
            pending = Make(new DXEntity(), pending:true);
            realtime = Make(new DXEntity(), follow:false, action:DXComponentAtlasClip.TActionOnFinish.DisposeEntity);
            looped = Make(new DXEntity(), loop:true);
            kept = Make(new DXEntity(), action:DXComponentAtlasClip.TActionOnFinish.None);
            actor = Make(new Actor());
            recycled = Make(new DXEntity());
            replaced = Make(new DXEntity());
            solid = Make(new DXEntity { Body = new object() });
            modified = Make(new DXEntity());
        };
        Call("Contact", Art.B, new PointF(2,4), new SizeF(1,1), 2f, true, 180);
        Receive(seat, 0, Send(sender, 0));
        FX.Spawn = null;
        seat.Draw();
        Check(live.Finished == 0 && realtime.Finished == 0, "native back-to-beginning duration truncated");
        recycled.Entity.ID++;
        modified.Entity.Components.Add(new DXComponent { Entity = modified.Entity });
        replaced.Entity.SceneObject = new DXObject();
        DXScene.Current.VirtualTimeInt = 1200;
        seat.Draw();
        Check(live.Finished == 0 && realtime.Finished == 1, "local impact used wrong time base");
        pending.Entity.InScene = true;
        pending.TimeAnimationStart = 1150;
        client.GameTimeInt = 1200;
        Receive(seat, 1, Send(sender, 1));
        Check(live.Finished == 1 && pending.Finished == 0 && !SimContext.Visual, "game-time impact lifetime");
        client.GameTimeInt = 2500;
        Receive(seat, 2, Send(sender, 2));
        seat.Draw();
        Check(pending.Finished == 1 && live.Finished == 1 && realtime.Finished == 1 &&
            new[] { outside, looped, kept, actor, recycled, replaced, solid, modified }.All(c => c.Finished == 0),
            "impact cleanup escaped its exact visual-only object lifetime");
    }

    static void MissingFire()
    {
        Art.Flame.IDClip = null;
        DXGame.Current = server = new DXGame { GameTimeInt = 1200 };
        var source = new NativeEffects(true);
        var fire = new Fire { ID = 904, InScene = true, Position = new PointF(8,9),
            dxobject_0 = new DXObject { Size = new SizeF(3,3), Scene = new DXIsometricGridObject() } };
        fire.Components.Add(new DXComponentAtlasClip { Entity = fire, FollowGameSpeed = true });
        server.List.Add(fire);
        DXGame.Current = client = new DXGame { GameTimeInt = 1200 };
        var scene = DXIsometricGridObject.Current = new DXIsometricGridObject();
        var seat = new NativeEffects(false);
        Receive(seat, 0, Send(source, 0));
        var halo = scene.Items.Single();
        fire.Position = new PointF(10,11);
        Receive(seat, 1, Send(source, 1));
        seat.Present(.5f);
        seat.Draw();
        Check(halo == scene.Items.Single() && halo.ColorHue == Color.Orange && halo.Center == new PointF(9,10),
            "missing atlas lost glow or attached an empty sprite");
        server.List.Clear();
        Receive(seat, 2, Send(source, 2));
        Check(scene.Items.Count == 0 && client.List.Count == 0, "empty atlas leaked objects");
    }

    static void AtlasFire()
    {
        // The GOG fire template uses only a sprite sheet. Timers on a
        // returning client need not share the server's scene clock origin.
        Art.Flame.IDClip = Art.Flame.IDImage = null;
        // Raw configuration on template 539 is populated; its component
        // getter supplies a separate, empty 1000 ms default on this build.
        var options = new DXComponentAtlasClip.TTemplateConfiguration { Duration = 3000 };
        Art.Flame.ComponentTemplateConfigurations.Add(10, new object());
        Art.Flame.ComponentTemplateConfigurations.Add(11, options);
        Art.Flame.ClassType = typeof(Fire);
        DXProject.Current.EntityTemplates.Add(539, Art.Flame);
        DXGame.Current = server = new DXGame { GameTimeInt = 1200 };
        var source = new NativeEffects(true);
        var fire = new Fire { ID = 903, InScene = true, int_0 = 1200, Template = Art.Flame,
            Position = new PointF(25,13), FlipX = true, Angle = 41 };
        var atlas = new DXComponentAtlasClip { Entity = fire, TimeAnimationStart = 75, FollowGameSpeed = true };
        fire.Components.Add(atlas);
        fire.SceneObject.Contrast = 1.2f;
        fire.SceneObject.HueRotation = 2.5f;
        fire.SceneObject.ColorHue = Color.FromArgb(135, 60, 250, 97);
        server.List.Add(fire);
        DXGame.Current = client = new DXGame { GameTimeInt = 1200 };
        var scene = DXIsometricGridObject.Current = new DXIsometricGridObject();
        var seat = new NativeEffects(false);
        byte[] data = Send(source, 0);
        Check(data.Length == 86 && DXAtlas.Loads == 0, "authority loaded art or wrong atlas row size");
        for (int i = 0; i < data.Length; i++) Reject(seat, 0, data.Take(i).ToArray());
        var bad = data.ToArray();
        bad[69] = 3;
        Reject(seat, 0, bad);
        foreach (int at in new[] {70,74,78})
        {
            bad = data.ToArray();
            Array.Copy(BitConverter.GetBytes(float.NaN), 0, bad, at, 4);
            Reject(seat, 0, bad);
        }
        Check(scene.Items.Count == 0 && DXAtlas.Loads == 0, "invalid atlas data reached renderer");
        Receive(seat, 0, data);
        var body = scene.Items.Single();
        Check(client.List.Count == 0 && body.Image == DXAtlas.Local.FullImage && body.Index == 1 &&
            body.Z == 743 && fire.SceneObject.Z == 0 &&
            body.Angle == 41 && body.FlipX && !body.FlipY && body.Contrast == 1.2f &&
            body.HueRotation == 2.5f && body.ColorHue == fire.SceneObject.ColorHue,
            "atlas timing or visual state lost");
        DXScene.Current.VirtualTimeInt = 99000;
        seat.Draw();
        Receive(seat, 0, data);
        Check(body.Updates == 1 && options.Samples == 1, "paused game-time fire advanced");
        client.GameTimeInt = server.GameTimeInt = 1950;
        var quiet = Send(source, 1);
        Receive(seat, 1, quiet);
        seat.Draw();
        Check(quiet.Length == 8 && body.Index == 2 && body.Updates == 2, "stationary fire froze");
        atlas.Reverse = true;
        fire.FlipY = true;
        Receive(seat, 2, Send(source, 2));
        Check(scene.Items.Single() == body && body.Index == 1 && body.FlipY, "flame reverse did not update");

        DXScene.Current.VirtualTimeInt = 4675;
        atlas.FollowGameSpeed = false;
        atlas.TimeAnimationStart = 2950;
        atlas.Reverse = false;
        byte[] virtualStart = Send(source, 3);
        DXScene.Current.VirtualTimeInt = 52000;
        Receive(seat, 3, virtualStart);
        body = scene.Items.Single();
        Check(body.Index == 2, "initial virtual-time phase lost");
        DXScene.Current.VirtualTimeInt += 750;
        seat.Draw();
        Check(body.Index == 3, "independent animation froze while game paused");
        DXScene.Current.VirtualTimeInt = 5650;
        var drift = Send(source, 4);
        var checkpoint = Checkpoint(source, 4);
        DXScene.Current.VirtualTimeInt = 53500;
        Receive(seat, 4, drift);
        Check(scene.Items.Single() == body && body.Index == 0, "scene drift restarted local loop");
        var second = new NativeEffects(false);
        var late = DXIsometricGridObject.Current = new DXIsometricGridObject();
        DXScene.Current.VirtualTimeInt = 40;
        Receive(second, 4, checkpoint);
        Check(late.Items.Single().Index == 3 && DXAtlas.Loads == 1, "returning seat reset virtual time");
        options.Loop = false;
        DXScene.Current.VirtualTimeInt += 1500;
        second.Draw();
        Check(late.Items.Single().Index == 3, "non-looping flame repeated");
        server.List.Clear();
        var end = Send(source, 5);
        Receive(second, 5, end);
        DXIsometricGridObject.Current = scene;
        Receive(seat, 5, end);
        seat.Draw();
        Check(late.Items.Count == 0 && scene.Items.Count == 0 && client.List.Count == 0 &&
            atlas.TimeAnimationStart == 2950 && fire.InScene && !fire.Disposed, "atlas cleanup ran game logic");
    }

    static void Burning()
    {
        NativeFire.Install(new HarmonyLib.Harmony());
        DXGame.Current = server = new DXGame();
        var sender = new NativeEffects(true);
        var sprite = new DXObject_ProjectClip { Size = new SizeF(2, 3), Z = 104,
            _StartScriptLoop = true, _StartScriptSpeed = 1.5f, _StartScriptDelay = 100,
            FollowGameSpeed = true, _StartScriptStartingTime = 62 };
        var halo = new DXObject { Size = new SizeF(4, 4), Opacity = .6f,
            Scene = new DXIsometricGridObject(), BlendMode = DXObject.TBlendMode.Add };
        var flame = new Fire { ID = 902, InScene = true, Position = new PointF(10, 13),
            _H = 2, int_0 = 2000, SceneObject = sprite, dxobject_0 = halo };
        var actor = new Actor { ID = 640, InScene = true };
        var burning = new Fuel { Entity = actor, dxentityRef_0 = new Ref { actor = flame } };
        actor.Components.Add(burning);
        server.List.Add(flame);
        server.List.Add(actor);
        DXGame.Current = client = new DXGame { GameTimeInt = 2000 };
        var scene = DXIsometricGridObject.Current = new DXIsometricGridObject();
        var seed = new Fire { InScene = true, dxobject_0 = new DXObject() };
        client.List.Add(seed);
        var target = new Actor { ID = actor.ID, InScene = true };
        var view = new Fuel { Entity = target };
        target.Components.Add(view);
        client.List.Add(target);
        var seat = new NativeEffects(false);
        byte[] start = Send(sender, 0);
        for (int i = 0; i < start.Length; i++) Reject(seat, 0, start.Take(i).ToArray());
        var bad = start.ToArray();
        bad[16] = 255;
        Reject(seat, 0, bad);
        bad = start.ToArray();
        bad[6] = 2;
        Reject(seat, 0, bad.Concat(start.Skip(8)).ToArray());
        bad = start.ToArray();
        Array.Copy(BitConverter.GetBytes(float.NaN), 0, bad, 17, 4);
        Reject(seat, 0, bad);
        Check(scene.Items.Count == 0 && seed.SceneObject.Opacity == 1, "partial fire applied");
        Receive(seat, 0, start);
        Receive(seat, 0, start);
        var body = (DXObject_ProjectClip)scene.Items.First();
        var light = scene.Items.Last();
        Check(client.List.Count == 2 && seed.SceneObject.Opacity == 0 && seed.dxobject_0.Opacity == 0 &&
            body.Center == new PointF(10, 11) && body.Size == sprite.Size && body.Z == sprite.Z &&
            body._StartScriptStartingTime == 62 && body._StartScriptDelay == 100 && body.FollowGameSpeed &&
            body._StartScriptLoop && body._StartScriptSpeed == 1.5f && body.Starts == 1 &&
            scene.Items.Count == 2 && body.Center == light.Center && light.Size == halo.Size &&
            light.ColorHue == Color.Orange && light.BlendMode == DXObject.TBlendMode.Add, "bad initial fire or halo");
        var still = Send(sender, 1);
        Receive(seat, 1, still);
        Check(still.Length == 8 && !seat.Moving && body.Starts == 1, "stationary fire restarted");
        flame.Position = new PointF(12, 17);
        flame._H = 4;
        sprite.Opacity = .8f;
        sprite.Brightness = .5f;
        sprite.Saturation = .2f;
        Receive(seat, 2, Send(sender, 2));
        Check(seat.Moving && body.Opacity == .8f && body.Brightness == .5f && body.Saturation == .2f,
            "missing fire fade");
        seat.Present(.5f);
        Check(body.Center == new PointF(11, 12) && body.Center == light.Center, "fire interpolation");
        seat.Present(1);
        Check(body.Center == new PointF(12,13) && body.Starts == 1, "stale fire position");
        Receive(seat, 0, start);
        Check(body.Center == new PointF(12,13) && body.Starts == 1, "stale fire packet rewound display");
        FX.Seen.Clear();
        Call("Death", actor, Cause.Fire);
        Check(burning.dxentityRef_0.reads == 0, "authority fire reference cache changed");
        burning.dxentityRef_0 = default;
        server.List.Remove(flame);
        var saved = Checkpoint(sender, 2);
        var live = client;
        DXGame.Current = client = new DXGame { GameTimeInt = 2430 };
        DXIsometricGridObject.Current = new DXIsometricGridObject();
        var back = new NativeEffects(false);
        Reject(back, 2, still);
        Receive(back, 2, saved);
        var resumed = (DXObject_ProjectClip)DXIsometricGridObject.Current.Items.First();
        Check(client.List.Count == 0 && resumed._StartScriptStartingTime == 392 &&
            resumed._StartScriptDelay == 0 && resumed.Center == body.Center && FX.Seen.Count == 0,
            "checkpoint lost its fire pose, replayed death or created a game entity");
        var end = Send(sender, 3);
        Receive(back, 3, end);
        Check(DXIsometricGridObject.Current.Items.Count == 0, "late seat kept stale fire");
        client = live;
        DXIsometricGridObject.Current = scene;
        Receive(seat, 3, end);
        Check(scene.Items.Count == 0 && FX.Seen.SequenceEqual(new[] { "fatalFirelit" }) &&
            view.Status() == "original" && !SimContext.Visual, "same-tick death lost burn state");
        using (NativeFire.AtDeath(target, true))
        {
            Check(view.Status() == "lit" && burning.Status() == "original", "burn scope leaked");
            using (NativeFire.AtDeath(target, false)) Check(view.Status() == "out", "nested burn");
            Check(view.Status() == "lit", "burn scope not restored");
        }
        Check(view.Status() == "original" && !NativeFire.Burning(actor), "leaked death override");

        // A finishing fire can fade its dead owner. A live actor, any
        // replacement template and the authority must remain untouched.
        actor.Template = new DXEntityTemplate { ID = 500 };
        actor.Components.Add(new Life { Entity = actor });
        actor.SceneObject.Opacity = .4f;
        actor.SceneObject.Brightness = .25f;
        actor.SceneObject.Saturation = .8f;
        target.Template = new DXEntityTemplate { ID = 500 };
        var hp = new Life { Entity = target, int_0 = 1 };
        target.Components.Add(hp);
        flame.bool_0 = flame.bool_3 = true;
        flame.dxentityRef_0.actor = actor;
        server.List.Add(flame);
        Receive(seat, 4, Send(sender, 4));
        seat.Draw();
        int lookups = client.Lookups;
        for (int i = 0; i < 60; i++) seat.Draw();
        Check(target.SceneObject.Opacity == 1 && hp.int_0 == 1 && client.Lookups == lookups,
            "living target faded or retried on every draw");
        hp.int_0 = 0;
        target.Template.ID++;
        Receive(seat, 5, Send(sender, 5));
        seat.Draw();
        Check(target.SceneObject.Opacity == 1, "foreign template faded");
        target.Template.ID--;
        Receive(seat, 6, Send(sender, 6));
        Check(target.SceneObject.Opacity == .4f && target.SceneObject.Brightness == .25f &&
            target.SceneObject.Saturation == .8f && flame.dxentityRef_0.reads == 0 && !target.Disposed,
            "corpse fade was missed or mutated the game");
        actor.SceneObject.Opacity = .1f;
        Receive(seat, 7, Send(sender, 7));
        Check(target.SceneObject.Opacity == .1f, "corpse fade stopped");
        var fading = Checkpoint(sender, 7);
        server.List.Remove(flame);
        var cleared = Send(sender, 8);
        Receive(seat, 8, cleared);
        Check(target.SceneObject.Opacity == 1 && actor.SceneObject.Opacity == .1f && !target.Disposed &&
            scene.Items.Count == 0, "corpse tint cleanup affected simulation");

        // Reconnect during a pause. The world applies its checkpoint's
        // actors after effects, and no further tick arrives before drawing.
        DXGame.Current = client = new DXGame { GameTimeInt = 2000 };
        var paused = new NativeEffects(false);
        Receive(paused, 7, fading);
        client.List.Add(target);
        paused.Draw();
        Check(target.SceneObject.Opacity == .1f && target.SceneObject.Brightness == .25f &&
            target.SceneObject.Saturation == .8f, "paused checkpoint missed the corpse fade");
        Receive(paused, 8, cleared);
        Check(target.SceneObject.Opacity == 1 && target.SceneObject.Brightness == 1 &&
            target.SceneObject.Saturation == 1 && scene.Items.Count == 0, "reconnected seat leaked tint");

        // The save already had this corpse, but this checkpoint replaces
        // the actor after the fire has found its seed counterpart.
        var replaced = new NativeEffects(false);
        Receive(replaced, 7, fading);
        var seedView = target.SceneObject;
        Check(seedView.Opacity == .1f, "seed corpse not found");
        target.InScene = false;
        target.Disposed = true;
        client.List.Remove(target);
        seedView.Opacity = .7f;
        var corpse = new Actor { ID = target.ID, Template = target.Template, InScene = true };
        corpse.Components.Add(new Life { Entity = corpse });
        corpse.Components.Add(new Fuel { Entity = corpse });
        corpse.SceneObject.Opacity = .9f;
        client.List.Add(corpse);
        replaced.Draw();
        Check(seedView.Opacity == .7f && corpse.SceneObject.Opacity == .1f,
            "replaced corpse missed the paused checkpoint fade");
        Receive(replaced, 8, cleared);
        Check(seedView.Opacity == .7f && corpse.SceneObject.Opacity == .9f && scene.Items.Count == 0,
            "cleanup touched the retired corpse or lost the new scene tint");
    }
}
'''
