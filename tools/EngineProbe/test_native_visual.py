"""Exercise NativeVisual against display-only components without loading the game."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class NativeVisualTests(TestCase):
    def test_team_and_relation_fields(self):
        mod = Path(__file__).resolve().parents[2] / 'mod' / 'TABMP.LS2'
        for suffix in ('', '.steam'):
            rows = (mod / f'TABMP.namemap{suffix}.tsv').read_text().splitlines()
            fields = {row.split('\t')[1] for row in rows if row.startswith('F\t')}
            self.assertIn('ZX.Entities.ZXEntity::zxteamType_0', fields)
            self.assertIn('ZX.Entities.ZXEntity::zxrelationshipType_0', fields)
            self.assertIn('ZX.Components.CLife::oentityMeter_0', fields)
            self.assertIn('ZX.Entities.CommandCenter::bool_11', fields)
            self.assertIn('ZX.Components.CRotatingEngine::int_1', fields)
            self.assertIn('ZX.Entities.Gate::bool_6', fields)
            self.assertIn('ZX.Entities.ShockingTower::float_0', fields)
            self.assertIn('ZX.Entities.Ballista::bool_11', fields)
            self.assertIn('ZX.Entities.Ballista::float_0', fields)
            self.assertIn('ZX.Entities.TrapDelayable::int_2', fields)
            self.assertIn('ZX.Entities.PickableItem::nullable_1', fields)
            self.assertIn('S\tZX.Components.CLife::method_4\t', rows)
            self.assertTrue(any(row.startswith('T\tZX.GUI.OEntityMeter\t') for row in rows))
            for enum, labels in [('ZXTeamType', 'Player Zombie NeutralJoinable None Independent'),
                                 ('ZXRelationshipType', 'Friend Enemy Neutral')]:
                prefix = f'ZX.{enum}::'
                found = {key[len(prefix):] for key in fields if key.startswith(prefix)}
                self.assertEqual(found - {'value__'}, set(labels.split()))

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_native_visual(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(Path(__file__).with_name('NativeVisual.cs'), root / 'NativeVisual.cs')
            shutil.copyfile(Path(__file__).with_name('NativeOrders.cs'), root / 'NativeOrders.cs')
            (root / 'Program.cs').write_text('#define ORDERS\n' + HARNESS)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using DXVision;
using TABMP.MP;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;

namespace TABMP.MP
{
    class NativeInfection
    {
        internal static DXEntity Owner;
        internal static bool Active, Seeded;
        internal static void Update(ref NativeInfection view, DXEntity entity, bool infected, bool seeded)
        {
            view ??= new();
            Owner = entity;
            Active = infected;
            Seeded = seeded;
            if (!infected && !seeded) view = null;
        }
        internal void Retire() => Owner = null;
        internal void Draw() {}
    }
}

namespace DXVision
{
    class DXEntityTemplate { public ulong ID; }
    class DXProject
    {
        public static DXProject Current = new();
        public Dictionary<ulong, DXEntityTemplate> EntityTemplates = new();
    }
    class DXComponent { public DXEntity Entity; }
    class DXObject { public float Opacity, Contrast; public Color ColorHue; }
    class DXEntity
    {
        internal float _Angle;
        public DXObject SceneObject;
        public float Angle { get => _Angle; set => throw new Exception("Called game setter"); }
        public bool FlipX { get; set; }
        public bool FlipY { get; set; }
        public List<DXComponent> Components = new();
        public void AddComponent(DXComponent c) => Components.Add(c);
        public void RemoveComponent(DXComponent c) => Components.Remove(c);
    }
}
static class Class42
{
    public static object style_0, style_1, style_2, style_3, style_4, style_5, style_6,
        style_7, style_8, style_9, style_10, style_11, style_12;
}
class Class54
{
    public static Class54 smethod_1() => null;
    public void method_51() => throw new Exception("Missing HUD");
}
namespace TABMP.Game
{
    static class Log { public static void Warn(string text) => throw new Exception(text); }
    static class G
    {
        internal const BindingFlags All = BindingFlags.DeclaredOnly | BindingFlags.Instance |
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        internal static Type T(string name) => typeof(G).Assembly.GetType(name, true);
        internal static MethodInfo M(string name) => T(name.Split("::")[0]).GetMethod(name.Split("::")[1], All);
        internal static FieldInfo F(string name) => T(name.Split("::")[0]).GetField(name.Split("::")[1], All);
    }
    static class Hud
    {
        public struct Target { public ulong Entity; public PointF Pos, Origin; public SizeF Size; }
        public static FieldInfo T_EntityRef = typeof(TargetValue).GetField("Ref"),
            T_Pos = typeof(TargetValue).GetField("Pos"), T_Size = typeof(TargetValue).GetField("Size"),
            T_Origin = typeof(TargetValue).GetField("Origin");
        public static PropertyInfo Ref_IDEntity = typeof(Ref).GetProperty("IDEntity");
        public static Type CommandType = typeof(Command);
        public static PropertyInfo Cmd_ID = CommandType.GetProperty("ID");
        public static MethodInfo CommandById = CommandType.GetMethod("Lookup");
        public static int CommandId(object value) => ((Command)value).ID;
        public static object CommandFromId(int id, IEnumerable<DXEntity> owners) => Command.Lookup(id);
        public static object MakeTarget(Target t) => new TargetValue {
            Ref = new Ref { IDEntity = t.Entity }, Pos = t.Pos, Size = t.Size, Origin = t.Origin
        };
    }
}
namespace ZX
{
    enum ZXTeamType { None = -1, Zombie = 0, Player = 4, NeutralJoinable = 50, Independent = 700 }
    enum ZXRelationshipType : byte { Friend = 0, Enemy = 5, Neutral = 250 }
    enum ZXAnimationType { None = -1, Walk, Die, Fight = int.MaxValue }
    enum ZXBuildMode { Building, Upgrading = 700, ExecutingCommand }
}
namespace ZX.Commands
{
    class Command
    {
        public static readonly Command Instance = new();
        public int ID => 3;
        public static Command Lookup(int id) => id == Instance.ID ? Instance : null;
    }
    struct Ref { public ulong IDEntity { get; set; } }
    struct TargetValue { public Ref Ref; public PointF Pos, Origin; public SizeF Size; }
    struct ZXOrder { public int int_0; public TargetValue zxcommandTarget_0; }
}
namespace ZX.Components
{
    class CRotatingEngine : DXComponent
    {
        public int int_1;
        public void method_2() => throw new Exception("Client simulated engine");
    }
    class CCommandable : DXComponent
    {
        public Command zxcommand_0;
        public TargetValue zxcommandTarget_0;
        public bool bool_0;
        public List<ZXOrder> list_2;
    }
    class CBuilder : DXComponent { public float float_0; public int int_0, int_1; public object style_0; }
    enum Rally { Normal }
    class CRallyPoint : DXComponent { public List<PointF> list_0 = new(); public Rally tmode_0; }
    class CBuildable : DXComponent
    {
        public bool bool_0;
        public float float_0, float_2;
        public Color color_0;
        public ZXBuildMode zxbuildMode_0;
        public void method_2() => throw new Exception("Client completion callback");
    }
    class CLife : DXComponent
    {
        public int int_0, refreshes;
        public ZX.GUI.OEntityMeter oentityMeter_0;
        void method_4()
        {
            refreshes++;
            var e = (ZXEntity)Entity;
            oentityMeter_0.Color = e.Team;
            oentityMeter_0.RelationAtUpdate = e.Relation;
        }
    }
    class CSprite : DXComponent { public SpriteAnimation spriteAnimation_0; public int int_1; public float float_0; }
    struct SpriteAnimation
    {
        public ZXAnimationType zxanimationType_0, zxanimationType_1;
        public int int_0;
        public bool bool_0, bool_1, bool_2;
        public int localOnly;
        internal float method_0(int elapsed) => elapsed / (float)int_0;
    }
}
namespace ZX.GUI
{
    class OEntityMeter { public ZXTeamType Color; public ZXRelationshipType RelationAtUpdate; }
}
namespace ZX.Entities
{
    enum Priority { Normal }
    class ZXEntity : DXEntity
    {
        public bool bool_0, bool_1;
        public CSprite csprite_0;
        public CLife clife_0;
        public CCommandable ccommandable_0 = new();
        public int int_1;
        public Priority zxtargetPriorityType_0;
        public ZXTeamType zxteamType_0;
        public ZXRelationshipType zxrelationshipType_0;
        public ZXTeamType Team { get => zxteamType_0; set => throw new Exception("Team setter"); }
        public ZXRelationshipType Relation { get => zxrelationshipType_0; set => throw new Exception("Relation setter"); }
    }
    class Zombie : ZXEntity { }
    class Human : ZXEntity { public int int_3; public bool IsVeteran { get; set; } }
    class Structure : ZXEntity { public bool bool_2, bool_3, bool_4; }
    class Building : Structure { public bool bool_6, bool_7, bool_8, bool_9; public List<int> list_3; }
    class TheInn : Building { public int int_3, int_4; public List<DXEntityTemplate> list_5; }
    class DeffensiveStructure : Structure {}
    class Wall : DeffensiveStructure {}
    class Gate : Wall
    {
        public bool bool_5, bool_6;
        public bool Open { get => bool_6; set => throw new Exception("Gate setter"); }
        public void OnUpdate() => throw new Exception("Gate simulation");
        public void method_46() => throw new Exception("Gate physics");
        public void method_47() => throw new Exception("Gate rotation");
    }
    class GateWood : Gate {}
    class GateStone : Gate {}
    class AttackTower : Building {}
    class ShockingTower : AttackTower
    {
        public float float_0;
        public float Charge { get => float_0; set => throw new Exception("Tower setter"); }
        public void OnUpdate() => throw new Exception("Tower attack");
    }
    class Ballista : AttackTower
    {
        public bool bool_11;
        public float float_0;
        public bool Attacking { get => bool_11; set => throw new Exception("Ballista setter"); }
        public float FactorAttackAnimation { get => float_0; set => throw new Exception("Ballista animation setter"); }
        public void OnUpdate() => throw new Exception("Ballista attack");
    }
    class Trap : DeffensiveStructure {}
    class TrapDelayable : Trap
    {
        public int int_2;
        public int Delay { get => int_2; set => throw new Exception("Trap setter"); }
    }
    class PickableItem : ZXEntity
    {
        public int? nullable_1;
        public int? Quantity { get => nullable_1; set => throw new Exception("Pickup setter"); }
    }
    class PickableGold : PickableItem {}
    class CommandCenter : Building
    {
        public bool bool_11;
        public bool TelescopeEnabled { get => bool_11; set => throw new Exception("Client built telescope"); }
    }
}
class Tests
{
    static void Check(bool valid, string reason)
    {
        if (!valid) throw new Exception(reason);
    }

    static byte[] Send(NativeVisual source, bool full = false)
    {
        if (!source.Capture(full)) return null;
        using var bytes = new MemoryStream();
        source.Write(new BinaryWriter(bytes));
        return bytes.ToArray();
    }

    static void Apply(NativeVisual target, byte[] packet)
    {
        using var bytes = new MemoryStream(packet);
        target.Read(new BinaryReader(bytes));
        Check(bytes.Position == bytes.Length, "unread bytes");
    }

    static byte[] Checkpoint(NativeVisual source)
    {
        using var bytes = new MemoryStream();
        source.WriteCheckpoint(new BinaryWriter(bytes));
        return bytes.ToArray();
    }

    static void MissingBaseline(NativeVisual source)
    {
        try { Checkpoint(source); }
        catch (InvalidOperationException) { return; }
        throw new Exception("accepted non-publisher visual checkpoint");
    }

    static void Reject(NativeVisual target, params byte[] packet)
    {
        try { Apply(target, packet); }
        catch (EndOfStreamException) { return; }
        catch (InvalidDataException) { return; }
        throw new Exception("accepted invalid packet");
    }

    // Independent byte-level reference for the horde fast path. It reads
    // the stubs directly and does not use NativeVisual's reader or writer.
    static byte[] Reference(ZXEntity e)
    {
        var life = e.clife_0;
        var sprite = e.csprite_0;
        using var bytes = new MemoryStream();
        using var w = new BinaryWriter(bytes);
        w.Write((byte)(128 | 1 | 2 | (life != null ? 4 : 0) | (sprite != null ? 24 : 0)));
        w.Write((ushort)((life != null ? 1 : 0) | (sprite != null ? 2 : 0) |
            (e.bool_0 ? 4 : 0) | (e.FlipX ? 8 : 0) | (e.FlipY ? 16 : 0)));
        var teams = new[] { ZXTeamType.None, ZXTeamType.Zombie, ZXTeamType.Player,
            ZXTeamType.NeutralJoinable, ZXTeamType.Independent };
        var relations = new[] { ZXRelationshipType.Friend, ZXRelationshipType.Enemy, ZXRelationshipType.Neutral };
        w.Write((byte)(Array.IndexOf(teams, e.Team) | (Array.IndexOf(relations, e.Relation) << 4)));
        w.Write(e._Angle);
        if (life != null) w.Write(life.int_0);
        if (sprite != null)
        {
            var ids = new[] { ZXAnimationType.None, ZXAnimationType.Walk, ZXAnimationType.Die, ZXAnimationType.Fight };
            var a = sprite.spriteAnimation_0;
            w.Write((byte)Array.IndexOf(ids, a.zxanimationType_0));
            w.Write((byte)Array.IndexOf(ids, a.zxanimationType_1));
            w.Write((byte)((a.bool_0 ? 1 : 0) | (a.bool_1 ? 2 : 0) | (a.bool_2 ? 4 : 0)));
            w.Write(a.int_0);
            w.Write(sprite.int_1);
        }
        return bytes.ToArray();
    }

    static void BatchCapture()
    {
        var entities = new ZXEntity[4096];
        var source = new NativeVisual[entities.Length];
        var teams = Enum.GetValues<ZXTeamType>();
        var relations = Enum.GetValues<ZXRelationshipType>();
        var ids = new[] { ZXAnimationType.None, ZXAnimationType.Walk, ZXAnimationType.Die, ZXAnimationType.Fight };
        for (int i=0; i<entities.Length; i++)
        {
            var e = entities[i] = new ZXEntity {
                _Angle = i/16f, FlipX = (i & 1) != 0, FlipY = (i & 2) != 0, bool_0 = (i & 4) != 0,
                zxteamType_0 = teams[i%teams.Length], zxrelationshipType_0 = relations[(i/teams.Length)%relations.Length],
                clife_0 = (i & 8) == 0 ? null : new CLife { int_0=i },
                csprite_0 = (i & 16) == 0 ? null : new CSprite {
                    int_1=i*2, spriteAnimation_0 = new SpriteAnimation {
                        int_0=i+1, bool_0=(i&32)!=0, bool_1=(i&64)!=0, bool_2=(i&128)!=0,
                        zxanimationType_0=ids[(i>>8)&3], zxanimationType_1=ids[(i>>10)&3]
                    }
                }
            };
            source[i] = new NativeVisual(e);
        }
        Parallel.For(0, source.Length, i => Check(source[i].Capture(false), "missing first sample"));
        for (int i=0; i<entities.Length; i++)
        {
            using var packet = new MemoryStream();
            source[i].Write(new BinaryWriter(packet));
            Check(Reference(entities[i]).SequenceEqual(packet.ToArray()), "incorrect first packet " + i);
        }
        Parallel.For(0, source.Length, i => Check(!source[i].Capture(false), "idle actor changed"));
        for (int i=0; i<entities.Length; i++)
        {
            entities[i].clife_0 = new CLife { int_0 = 10000 + i };
            entities[i].csprite_0 = i%2 == 0 ? null : new CSprite { int_1=i+10 };
        }
        Parallel.For(0, source.Length, i => Check(source[i].Capture(false), "replacement not picked up"));
        for (int i=0; i<entities.Length; i++)
        {
            Check(Reference(entities[i]).SequenceEqual(Send(source[i], true)), "stale component " + i);
            Check(!source[i].Capture(false), "stale dirty flags");
        }
    }

    static void IdleDeltas()
    {
        var e = new ZXEntity { clife_0 = new CLife(), csprite_0 = new CSprite() };
        var source = new NativeVisual(e);
        var copy = new ZXEntity { clife_0 = new CLife(), csprite_0 = new CSprite() };
        var target = new NativeVisual(copy);
        Apply(target, Send(source));
        void Change(byte mask, Action edit)
        {
            Check(!source.Capture(false) && !source.Capture(false), "not idle");
            edit();
            var packet = Send(source);
            Check(packet != null && packet[0] == mask, "missed idle field " + mask);
            Apply(target, packet);
            Check(Reference(e).SequenceEqual(Reference(copy)), "stale idle field " + mask);
        }
        Change(1, () => e._Angle = 13.5f);
        Change(2, () => e.FlipX = true);
        Change(2, () => e.FlipY = true);
        Change(2, () => e.bool_0 = true);
        Change(2, () => e.zxteamType_0 = ZXTeamType.Player);
        Change(2, () => e.zxrelationshipType_0 = ZXRelationshipType.Enemy);
        Change(4, () => e.clife_0 = new CLife { int_0 = 90 });
        Change(16, () => e.csprite_0 = new CSprite { int_1 = 103 });
        Change(8, () => e.csprite_0.spriteAnimation_0.int_0 = 530);
        Change(8, () => e.csprite_0.spriteAnimation_0.zxanimationType_0 = ZXAnimationType.Fight);
        Change(8, () => e.csprite_0.spriteAnimation_0.zxanimationType_1 = ZXAnimationType.Die);
        Change(8, () => e.csprite_0.spriteAnimation_0.bool_0 = true);
        Change(8, () => e.csprite_0.spriteAnimation_0.bool_1 = true);
        Change(8, () => e.csprite_0.spriteAnimation_0.bool_2 = true);
        Change(2, () => e.csprite_0 = copy.csprite_0 = null);
        Change(2, () => e.clife_0 = copy.clife_0 = null);
        Change(6, () => { e.clife_0 = new CLife(); copy.clife_0 = new CLife(); });
        Change(26, () => { e.csprite_0 = new CSprite(); copy.csprite_0 = new CSprite(); });
        Check(!source.Capture(false) && !source.Capture(false) &&
            Reference(e).SequenceEqual(Send(source, true)), "lost full sample after idle");
    }

    static void HordeDeltas()
    {
        var e = new Zombie { clife_0 = new CLife(), csprite_0 = new CSprite() };
        var copy = new Zombie { clife_0 = new CLife(), csprite_0 = new CSprite() };
        copy.csprite_0.spriteAnimation_0.localOnly = 17;
        var source = new NativeVisual(e);
        var target = new NativeVisual(copy);
        MissingBaseline(source);
        Apply(target, Send(source));
        MissingBaseline(target);
        Check(!source.Capture(false), "not idle before turns");
        var baseline = Reference(e);
        e._Angle = 17f;
        Check(Checkpoint(source).SequenceEqual(baseline), "unpublished turn in idle checkpoint");
        void Delta(int mask)
        {
            byte[] packet = Send(source);
            Check(packet != null && packet[0] == mask, "wrong horde mask " + mask);
            int size = 1 + ((mask & 1) != 0 ? 4 : 0) + ((mask & 2) != 0 ? 3 : 0)
                + ((mask & 4) != 0 ? 4 : 0) + ((mask & 8) != 0 ? 7 : 0) + ((mask & 16) != 0 ? 4 : 0);
            Check(packet.Length == size, "wire length changed");
            using var repeat = new MemoryStream();
            Check(Checkpoint(source).SequenceEqual(Reference(e)), "partial horde checkpoint");
            source.Write(new BinaryWriter(repeat));
            Check(repeat.ToArray().SequenceEqual(packet), "delta changed on repeat write");
            byte[] before = Reference(copy);
            for (int i = 0; i < packet.Length; i++) Reject(target, packet.Take(i).ToArray());
            Check(before.SequenceEqual(Reference(copy)), "partial horde delta");
            Apply(target, packet);
            Check(Reference(e).SequenceEqual(Reference(copy)), "wrong horde state " + mask);
            Check(copy.csprite_0.spriteAnimation_0.localOnly == 17, "overwrote private clip data");
        }
        Delta(1);

        // Turn after idle, then every combination of changes on the tick
        // immediately after a turn. The fast comparison must observe all of them.
        e._Angle = -0f;
        Delta(1);
        e._Angle = 0f;
        Delta(1);
        for (int mask = 1; mask <= 31; mask++)
        {
            e._Angle += .25f;
            Delta(1);
            if ((mask & 1) != 0) e._Angle += .5f;
            if ((mask & 2) != 0) e.FlipX = !e.FlipX;
            if ((mask & 4) != 0) e.clife_0 = new CLife { int_0 = mask };
            if ((mask & 8) != 0)
                e.csprite_0.spriteAnimation_0 = new SpriteAnimation {
                    zxanimationType_0 = ZXAnimationType.Fight, zxanimationType_1 = ZXAnimationType.None,
                    int_0 = 100 + mask, bool_0 = (mask & 1) != 0, bool_1 = (mask & 2) != 0, bool_2 = (mask & 4) != 0
                };
            if ((mask & 16) != 0) e.csprite_0.int_1 = int.MinValue + mask;
            Delta(mask);
        }
        Check(!source.Capture(false), "unexpected final update");
        foreach (float invalid in new[] { float.NaN, float.NegativeInfinity, 1000001f })
        {
            e._Angle = invalid;
            try { source.Capture(false); throw new Exception("accepted invalid turn"); }
            catch (InvalidDataException) { }
            Reject(target, new byte[] { 1 }.Concat(BitConverter.GetBytes(invalid)).ToArray());
        }
        e._Angle = copy._Angle;
        Check(!source.Capture(false), "invalid turn changed the baseline");
        foreach (int invalid in new[] { int.MinValue, -2, 2, 256, int.MaxValue - 1 })
        {
            e.csprite_0.spriteAnimation_0.zxanimationType_0 = (ZXAnimationType)invalid;
            try { source.Capture(false); throw new Exception("accepted undefined animation ID"); }
            catch (InvalidDataException) { }
        }
        e.csprite_0.spriteAnimation_0.zxanimationType_0 = ZXAnimationType.Fight;
        Check(!source.Capture(false), "invalid animation changed the baseline");
        e._Angle += .75f;
        Delta(1);
        Check(!source.Capture(false) && !source.Capture(false), "turn never settled");
        Check(Reference(e).SequenceEqual(Send(source, true)), "full sample after turn diverged");
    }

    static void NoHotAllocations()
    {
        var e = new Zombie { clife_0 = new CLife(), csprite_0 = new CSprite() };
        var copy = new Zombie { clife_0 = new CLife(), csprite_0 = new CSprite() };
        var source = new NativeVisual(e);
        var target = new NativeVisual(copy);
        var gate = new GateWood();
        var tower = new ShockingTower();
        var gateSource = new NativeVisual(gate);
        var towerSource = new NativeVisual(tower);
        var gateTarget = new NativeVisual(new GateWood());
        var towerTarget = new NativeVisual(new ShockingTower());
        var ballista = new Ballista();
        var trap = new TrapDelayable();
        var item = new PickableGold();
        var ballistaSource = new NativeVisual(ballista);
        var trapSource = new NativeVisual(trap);
        var itemSource = new NativeVisual(item);
        var ballistaTarget = new NativeVisual(new Ballista());
        var trapTarget = new NativeVisual(new TrapDelayable());
        var itemTarget = new NativeVisual(new PickableGold());
        using var bytes = new MemoryStream(128);
        using var reader = new BinaryReader(bytes);
        using var writer = new BinaryWriter(bytes);
        void Step(NativeVisual from, NativeVisual to, bool full)
        {
            Check(from.Capture(full), "lost changing sample");
            bytes.Position = 0;
            from.Write(writer);
            long end = bytes.Position;
            bytes.Position = 0;
            to.Read(reader);
            Check(bytes.Position == end, "incorrect detail width");
            bytes.Position = 0;
            from.WriteCheckpoint(writer);
        }
        void Run()
        {
            for (int i = 0; i < 2048; i++)
            {
                e._Angle += .5f;
                if ((i & 15) == 0)
                {
                    e.FlipY = !e.FlipY;
                    e.csprite_0.spriteAnimation_0.bool_1 = e.FlipY;
                    e.csprite_0.int_1++;
                }
                gate.bool_6 = !gate.bool_6;
                tower.float_0 = i / 2048f;
                ballista.bool_11 = !ballista.bool_11;
                ballista.float_0 = i / 2048f;
                trap.int_2 = i;
                item.nullable_1 = (i & 1) == 0 ? i : null;
                bool full = (i & 255) == 0;
                Step(source, target, full);
                Step(gateSource, gateTarget, full);
                Step(towerSource, towerTarget, full);
                Step(ballistaSource, ballistaTarget, full);
                Step(trapSource, trapTarget, full);
                Step(itemSource, itemTarget, full);
                Check(!ballistaSource.Capture(false) && !trapSource.Capture(false) && !itemSource.Capture(false),
                    "idle detail update");
            }
        }
        Run();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Run();
        Check(GC.GetAllocatedBytesForCurrentThread() == before, "per-frame visual allocation");
    }

    static void TeamState()
    {
        var e = new Human { zxteamType_0 = ZXTeamType.Player };
        var copy = new Human { zxteamType_0 = ZXTeamType.None, zxrelationshipType_0 = ZXRelationshipType.Neutral };
        var source = new NativeVisual(e);
        var target = new NativeVisual(copy);
        var full = Send(source);
        for (int i = 0; i < full.Length; i++) Reject(target, full.Take(i).ToArray());
        Check(copy.Team == ZXTeamType.None && copy.Relation == ZXRelationshipType.Neutral, "partial team update");
        Apply(target, full);
        foreach (var t in Enum.GetValues<ZXTeamType>())
            foreach (var r in Enum.GetValues<ZXRelationshipType>())
            {
                e.zxteamType_0 = t;
                e.zxrelationshipType_0 = r;
                var delta = Send(source);
                if (delta != null) Apply(target, delta);
                Check(copy.Team == t && copy.Relation == r, "stale team or relation");
            }
        Reject(target, 2, 0, 0, 5); // Unknown team.
        Reject(target, 2, 0, 0, 0x30); // Unknown relation.
        Check(copy.Team == e.Team && copy.Relation == e.Relation, "bad team applied");
        e.zxteamType_0 = (ZXTeamType)900;
        try { Send(source); throw new Exception("Unknown authority team"); }
        catch (InvalidDataException) { }
    }

    static void HealthBar()
    {
        var e = new Human { zxteamType_0 = ZXTeamType.NeutralJoinable,
            zxrelationshipType_0 = ZXRelationshipType.Neutral };
        var copy = new Human { zxteamType_0 = ZXTeamType.None };
        var sourceLife = e.clife_0 = new CLife { Entity = e, int_0 = 70, oentityMeter_0 = new() };
        var life = copy.clife_0 = new CLife { Entity = copy, oentityMeter_0 = new() };
        var source = new NativeVisual(e);
        var target = new NativeVisual(copy);
        Apply(target, Send(source));
        Check(life.refreshes == 1 && life.oentityMeter_0.Color == e.Team, "spawn bar still has template color");
        e.zxteamType_0 = ZXTeamType.Player;
        e.zxrelationshipType_0 = ZXRelationshipType.Friend;
        Apply(target, Send(source));
        Check(life.refreshes == 2 && life.oentityMeter_0.Color == e.Team &&
            life.oentityMeter_0.RelationAtUpdate == e.Relation, "recruited actor retained old color");
        sourceLife.int_0--;
        Apply(target, Send(source));
        e.zxrelationshipType_0 = ZXRelationshipType.Enemy;
        Apply(target, Send(source));
        Apply(target, Send(source, true));
        Check(life.int_0 == 69 && life.refreshes == 2, "ordinary health, relation or repeated snapshot recolored");
        life.oentityMeter_0 = null;
        e.zxteamType_0 = ZXTeamType.Zombie;
        Apply(target, Send(source));
        Check(life.refreshes == 2 && copy.Team == e.Team, "missing bar blocked team transfer");
        life.oentityMeter_0 = new();
        life.Entity = new Zombie();
        e.zxteamType_0 = ZXTeamType.Independent;
        Apply(target, Send(source));
        Check(life.refreshes == 2 && sourceLife.refreshes == 0, "foreign component or source restyled");
    }

#if ORDERS
    static void DefenseOrders()
    {
        // Each model's detail field immediately precedes its own orders.
        // Parse a mixed stream without per-record lengths as NativeWorld does.
        ZXEntity[] Actors() => new ZXEntity[] { new GateStone(), new ShockingTower(), new Human(),
            new Ballista(), new TrapDelayable(), new PickableGold(), new TheInn() };
        var src = Actors();
        var dst = Actors();
        var recruit = DXProject.Current.EntityTemplates[17] = new DXEntityTemplate { ID = 17 };
        ((TheInn)src[6]).list_5 = new() { recruit };
        var visuals = src.Select(e => new NativeVisual(e)).ToArray();
        var mirrors = dst.Select(e => new NativeVisual(e)).ToArray();
        var orders = src.Select(e => new NativeOrders(e)).ToArray();
        var queues = dst.Select(e => new NativeOrders(e)).ToArray();
        for (int t = 0; t < 5; t++)
        {
            ((Gate)src[0]).bool_6 = t % 2 == 0;
            ((ShockingTower)src[1]).float_0 = t * .25f;
            ((Human)src[2]).int_3 = 42 + t;
            ((Ballista)src[3]).bool_11 = t % 2 == 0;
            ((Ballista)src[3]).float_0 = t * .25f;
            ((TrapDelayable)src[4]).int_2 = 60 - t;
            ((PickableItem)src[5]).nullable_1 = t % 2 == 0 ? t : null;
            ((TheInn)src[6]).bool_6 = t % 2 == 0;
            ((TheInn)src[6]).int_4 = t + 11;
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            for (int i=0; i<src.Length; i++)
            {
                src[i].zxteamType_0 = ZXTeamType.Player;
                src[i].ccommandable_0.zxcommand_0 = t % 2 == 0 ? Command.Instance : null;
                Check(visuals[i].Capture(t == 0) && orders[i].Capture(t == 0), "missing mixed record");
                visuals[i].Write(writer);
                orders[i].Write(writer);
            }
            stream.Position = 0;
            using var reader = new BinaryReader(stream);
            for (int i=0; i<src.Length; i++)
            {
                mirrors[i].Read(reader);
                queues[i].Read(reader);
                Check(dst[i].ccommandable_0.zxcommand_0 == src[i].ccommandable_0.zxcommand_0,
                    "defense command did not match its owner");
            }
            Check(stream.Position == stream.Length && ((Gate)dst[0]).Open == (t % 2 == 0) &&
                ((ShockingTower)dst[1]).Charge == t * .25f && ((Human)dst[2]).int_3 == 42 + t &&
                ((Ballista)dst[3]).Attacking == (t % 2 == 0) && ((Ballista)dst[3]).FactorAttackAnimation == t * .25f &&
                ((TrapDelayable)dst[4]).Delay == 60 - t && ((PickableItem)dst[5]).Quantity == ((PickableItem)src[5]).Quantity &&
                ((TheInn)dst[6]).int_4 == t + 11 && ((TheInn)dst[6]).list_5.Single() == recruit,
                "defense detail width misaligned the command stream");
        }
    }

    // Match the NativeWorld stream order, including the case where the
    // initial template is neutral but the first packet contains an order.
    static void OrderOwnership()
    {
        var actor = new Human { zxteamType_0 = ZXTeamType.NeutralJoinable,
            zxrelationshipType_0 = ZXRelationshipType.Neutral };
        var copy = new Human();
        var source = new NativeVisual(actor);
        var target = new NativeVisual(copy);
        var orders = new NativeOrders(actor);
        var mirror = new NativeOrders(copy);
        void Frame(bool full, bool hasOrders)
        {
            Check(source.Capture(full), "Missing team change");
            Check(orders.Capture(full) == hasOrders, "Unexpected controller baseline");
            using var bytes = new MemoryStream();
            var w = new BinaryWriter(bytes);
            source.Write(w);
            long orderOffset = bytes.Position;
            if (hasOrders) orders.Write(w);
            var r = new BinaryReader(bytes);
            if (hasOrders && copy.Team != ZXTeamType.Player)
            {
                // Reproduce the old rejection without the visual state.
                // The fix must preserve the command ownership check.
                bytes.Position = orderOffset;
                try { mirror.Read(r); throw new Exception("Non-player accepted an order"); }
                catch (InvalidDataException) { }
            }
            bytes.Position = 0;
            target.Read(r);
            Check(copy.Team == actor.Team && copy.Relation == actor.Relation, "Team installed too late");
            if (hasOrders)
            {
                mirror.Read(r);
                Check(copy.ccommandable_0.zxcommand_0 == Command.Instance, "Missing real order");
            }
            Check(bytes.Position == bytes.Length, "Misaligned owner record");
        }
        Frame(true, false);
        actor.ccommandable_0.zxcommand_0 = Command.Instance;
        actor.zxteamType_0 = ZXTeamType.Player;
        actor.zxrelationshipType_0 = ZXRelationshipType.Friend;
        Frame(false, true);
        actor.zxteamType_0 = ZXTeamType.Independent;
        Frame(false, false);
        actor.zxteamType_0 = ZXTeamType.Player;
        Frame(false, true);
        // The pool may give back the exact same objects. Rebind both ends
        // as a new lifetime and require a fresh, authoritative full state.
        copy.zxteamType_0 = ZXTeamType.None;
        copy.zxrelationshipType_0 = ZXRelationshipType.Enemy;
        copy.ccommandable_0 = new();
        source = new NativeVisual(actor);
        target = new NativeVisual(copy);
        orders = new NativeOrders(actor);
        mirror = new NativeOrders(copy);
        Frame(true, true);
    }
#endif

    static void Telescope()
    {
        var cc = new CommandCenter();
        var replica = new CommandCenter { bool_11 = true,
            SceneObject = new DXObject { ColorHue = Color.Beige, Contrast = .7f } };
        var rotor = new CRotatingEngine { Entity = cc, int_1 = 5 };
        var local = new CRotatingEngine { Entity = replica, int_1 = 100 };
        cc.Components.Add(rotor);
        replica.Components.Add(local);
        var source = new NativeVisual(cc);
        var target = new NativeVisual(replica);
        Apply(target, Send(source));
        Check(!replica.TelescopeEnabled && local.int_1 == 5, "center did not restore baseline");
        Check(Send(source) == null, "idle center");
        cc.bool_2 = cc.bool_11 = true;
        cc.Components.Add(new CBuildable { float_0 = .2f });
        var start = Send(source);
        for (int i = 0; i < start.Length; i++) Reject(target, start.Take(i).ToArray());
        Check(!replica.TelescopeEnabled && !replica.bool_2, "truncated center applied");
        Apply(target, start);
        Check(replica.TelescopeEnabled && replica.bool_2 &&
            replica.Components.OfType<CBuildable>().Single().float_0 == .2f, "telescope construction");
        rotor.int_1 = -2;
        var turn = Send(source);
        Check(turn.Length == 8 && turn[0] == 2, "only the center state should change");
        Apply(target, turn);
        Check(local.int_1 == -2 && replica.TelescopeEnabled && replica.bool_2, "engine motion");
        replica.SceneObject.ColorHue = Color.Lime;
        cc.Components.RemoveAt(1);
        cc.bool_11 = cc.bool_2 = false;
        Apply(target, Send(source));
        Check(!replica.TelescopeEnabled && !replica.bool_2 && replica.SceneObject.ColorHue == Color.Beige,
            "cancel did not restore center and original tint");
        cc.bool_11 = true;
        Apply(target, Send(source));
        Check(replica.TelescopeEnabled && !replica.bool_2 && local.int_1 == -2, "completed telescope");
        var snapshot = Checkpoint(source);
        Check(snapshot.SequenceEqual(Send(new NativeVisual(cc), true)), "center checkpoint disagreed");
        var other = new CommandCenter();
        var otherRotor = new CRotatingEngine { Entity = other };
        other.Components.Add(otherRotor);
        Apply(new NativeVisual(other), snapshot);
        Check(other.TelescopeEnabled && otherRotor.int_1 == -2, "checkpoint did not restore other center");
        var unloaded = new CommandCenter();
        unloaded.Components.Add(local);
        local.int_1 = 7;
        Apply(new NativeVisual(unloaded), snapshot);
        Check(unloaded.TelescopeEnabled && local.int_1 == 7, "used stale rotor");
        Reject(new NativeVisual(new Building()), snapshot);
        Apply(new NativeVisual(other), Send(new NativeVisual(new CommandCenter())));
        Check(!other.TelescopeEnabled && otherRotor.int_1 == 0 && replica.TelescopeEnabled,
            "pooled center retained flags or affected another center");
    }

    static void GateState<T>() where T : Gate, new()
    {
        var gate = new T { bool_0 = true };
        var copy = new T { bool_6 = true, bool_5 = true };
        var source = new NativeVisual(gate);
        var target = new NativeVisual(copy);
        var first = Send(source);
        Check(first.Length == 9 && first[0] == 195 && first[^1] == 0, "gate baseline");
        for (int i = 0; i < first.Length; i++) Reject(target, first[..i]);
        Reject(target, first[..^1].Append((byte)2).ToArray());
        Reject(new NativeVisual(new Wall()), first);
        Check(copy.Open && !copy.bool_0, "invalid gate baseline installed");
        Apply(target, first);
        Check(copy.bool_0 && !copy.Open && copy.bool_5 && !gate.bool_5 && Send(source) == null,
            "closed gate or physics cache");
        gate.bool_6 = true;
        var opened = Send(source);
        Check(opened.SequenceEqual(new byte[]{64,1}), "gate-only delta");
        Reject(target, 64);
        Reject(target, 64, 255);
        Reject(target, 66, 0, 0, 0, 2);
        Check(!copy.Open && copy.bool_0, "invalid gate update mutated fields");
        Apply(target, opened);
        Check(copy.Open && Send(source) == null, "gate did not remain open");
        var returned = new T();
        var rejoin = new NativeVisual(returned);
        Apply(rejoin, Checkpoint(source));
        Check(returned.Open && !returned.bool_5, "rejoined gate");
        gate.bool_6 = false;
        gate.bool_2 = true;
        gate.Components.Add(new CBuildable { float_0 = .5f });
        var closed = Send(source);
        foreach (var dest in new[] { target, rejoin }) Apply(dest, closed);
        foreach (var dest in new[] { copy, returned })
            Check(!dest.Open && dest.bool_2 && dest.Components.OfType<CBuildable>().Single().float_0 == .5f,
                "mixed gate and construction update");
        Check(copy.bool_5 && !returned.bool_5 && !gate.bool_5, "gate physics state changed");
    }

    static void TowerCharge()
    {
        var tower = new ShockingTower { bool_0 = true, bool_6 = true, float_0 = 1 };
        var copy = new ShockingTower();
        var source = new NativeVisual(tower);
        var target = new NativeVisual(copy);
        byte[] first = Send(source);
        Check(first.Length == 12 && first[0] == 195, "tower baseline");
        for (int i = 0; i < first.Length; i++) Reject(target, first[..i]);
        Reject(new NativeVisual(new AttackTower()), first);
        Check(!copy.bool_6 && !copy.bool_0 && copy.Charge == 0, "truncated tower update");
        Apply(target, first);
        Check(copy.Charge == 1 && copy.bool_6 && copy.bool_0 && Send(source) == null, "tower baseline state");
        foreach (float charge in new[]{ 0f, -0f, float.Epsilon, .51f, MathF.BitDecrement(1), 1f })
        {
            tower.float_0 = charge;
            byte[] packet = Send(source);
            Check(packet.SequenceEqual(new byte[]{64}.Concat(BitConverter.GetBytes(charge))), "tower charge width");
            for (int i = 0; i < packet.Length; i++) Reject(target, packet[..i]);
            Apply(target, packet);
            Check(BitConverter.SingleToInt32Bits(copy.Charge) == BitConverter.SingleToInt32Bits(charge) &&
                copy.bool_6 && Send(source) == null, "tower charge lost precision");
        }
        foreach (float bad in new[]{ float.NaN, float.PositiveInfinity, float.NegativeInfinity,
                                   -float.Epsilon, MathF.BitIncrement(1) })
        {
            tower.float_0 = bad;
            try { source.Capture(false); throw new Exception("invalid authoritative charge"); }
            catch (InvalidDataException) {}
            Reject(target, new byte[]{66,0,0,0}.Concat(BitConverter.GetBytes(bad)).ToArray());
            Check(copy.Charge == 1 && copy.bool_6 && copy.bool_0, "invalid tower update installed");
        }
        tower.float_0 = 1;
        Check(!source.Capture(false), "invalid sample advanced charge baseline");
        tower.bool_6 = false;
        tower.bool_8 = true;
        tower.float_0 = 0;
        Apply(target, Send(source));
        Check(!copy.bool_6 && copy.bool_8 && copy.Charge == 0, "tower lost power");
        tower.float_0 = .25f;
        tower.bool_6 = true;
        tower.bool_8 = false;
        Apply(target, Send(source));
        var returned = new ShockingTower { float_0 = 1 };
        var rejoin = new NativeVisual(returned);
        Apply(rejoin, Checkpoint(source));
        Check(returned.Charge == .25f && returned.bool_6 && !returned.bool_8, "rejoined tower");
        tower.float_0 = .5f;
        var chargeDelta = Send(source);
        Apply(target, chargeDelta);
        Apply(rejoin, chargeDelta);
        Check(copy.Charge == .5f && returned.Charge == .5f, "charge after checkpoint");
        var human = new Human();
        var person = new NativeVisual(human);
        Apply(person, Send(new NativeVisual(new Human())));
        byte[] xp = new byte[]{64}.Concat(BitConverter.GetBytes(int.MaxValue)).ToArray();
        Apply(person, xp);
        Reject(target, xp);
        Check(human.int_3 == int.MaxValue && copy.Charge == .5f, "experience and charge mixed");
    }

    static void BallistaAttack()
    {
        var tower = new Ballista { bool_6 = true, bool_11 = true, float_0 = .25f };
        var copy = new Ballista();
        var source = new NativeVisual(tower);
        var target = new NativeVisual(copy);
        var first = Send(source);
        Check(first.Length == 13 && first[0] == 195 && first[8] == 1, "ballista baseline");
        for (int i = 0; i < first.Length; i++) Reject(target, first[..i]);
        Reject(new NativeVisual(new AttackTower()), first);
        Check(!copy.bool_6 && !copy.Attacking && copy.FactorAttackAnimation == 0, "partial ballista");
        Apply(target, first);
        Check(copy.bool_6 && copy.Attacking && copy.FactorAttackAnimation == .25f, "ballista initial state");
        tower.bool_11 = false;
        var stopped = Send(source);
        Check(stopped.SequenceEqual(new byte[]{64, 0}.Concat(BitConverter.GetBytes(.25f))), "attack flag only");
        Apply(target, stopped);
        Check(!copy.Attacking && copy.FactorAttackAnimation == .25f && Send(source) == null, "ballista stopped");
        tower.bool_11 = true;
        foreach (float factor in new[] { 0f, -0f, float.Epsilon, .57f, MathF.BitDecrement(1f), 1f })
        {
            tower.float_0 = factor;
            var delta = Send(source);
            Check(delta.SequenceEqual(new byte[]{64, 1}.Concat(BitConverter.GetBytes(factor))), "attack factor bits");
            for (int i = 0; i < delta.Length; i++) Reject(target, delta[..i]);
            Apply(target, delta);
            Check(copy.Attacking && BitConverter.SingleToInt32Bits(copy.FactorAttackAnimation) ==
                  BitConverter.SingleToInt32Bits(factor) && Send(source) == null, "animation precision");
        }
        Reject(target, 64, 2, 0, 0, 0, 0);
        foreach (float value in new[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity })
        {
            Reject(target, new byte[]{66, 0, 0, 0, 0}.Concat(BitConverter.GetBytes(value)).ToArray());
            tower.float_0 = value;
            try { source.Capture(false); throw new Exception("non-finite ballista sample"); }
            catch (InvalidDataException) {}
        }
        tower.float_0 = 1;
        Check(copy.bool_6 && copy.Attacking && copy.FactorAttackAnimation == 1 && Send(source) == null,
            "invalid attack mutated fields");
        var returned = new Ballista();
        Apply(new NativeVisual(returned), Checkpoint(source));
        Check(returned.Attacking && returned.FactorAttackAnimation == 1, "ballista return");
    }

    static void TrapAndPickup()
    {
        var trap = new TrapDelayable { int_2 = 17 };
        var copy = new TrapDelayable();
        var source = new NativeVisual(trap);
        var target = new NativeVisual(copy);
        var first = Send(source);
        Check(first.Length == 12 && first[0] == 195, "trap baseline");
        Reject(new NativeVisual(new Trap()), first);
        Apply(target, first);
        Check(copy.Delay == 17 && Send(source) == null, "trap initial state");
        foreach (var delay in new[] { 0, int.MinValue, int.MaxValue, 61 })
        {
            trap.int_2 = delay;
            var delta = Send(source);
            Check(delta.SequenceEqual(new byte[]{64}.Concat(BitConverter.GetBytes(delay))), "trap delay bits");
            for (int i = 0; i < delta.Length; i++) Reject(target, delta[..i]);
            Apply(target, delta);
            Check(copy.Delay == delay && Send(source) == null, "trap delay");
        }
        var rejoined = new TrapDelayable();
        Apply(new NativeVisual(rejoined), Checkpoint(source));
        Check(rejoined.Delay == trap.Delay, "trap return");

        // Give a pickup both components to exercise the otherwise eligible
        // idle-horde path. A present zero must be distinct from no quantity.
        PickableGold Gold() => new PickableGold { clife_0 = new CLife(), csprite_0 = new CSprite() };
        var item = Gold();
        var gold = Gold();
        gold.nullable_1 = 500;
        source = new NativeVisual(item);
        target = new NativeVisual(gold);
        first = Send(source);
        Check(first[^1] == 0 && (first[0] & 64) != 0, "null quantity baseline");
        Reject(target, first[..^1].Append((byte)2).ToArray());
        Check(gold.Quantity == 500, "bad pickup tag installed");
        Apply(target, first);
        Check(gold.Quantity == null && Send(source) == null, "pooled pickup did not reset");
        foreach (int? quantity in new int?[] { 0, null, int.MaxValue, int.MinValue, 81, null })
        {
            item.nullable_1 = quantity;
            var delta = Send(source);
            Check(quantity.HasValue ?
                delta.SequenceEqual(new byte[]{64, 1}.Concat(BitConverter.GetBytes(quantity.Value))) :
                delta.SequenceEqual(new byte[]{64, 0}), "pickup detail width");
            for (int i = 0; i < delta.Length; i++) Reject(target, delta[..i]);
            Apply(target, delta);
            Check(gold.Quantity == quantity && Send(source) == null, "missed pickup quantity");
            var returned = Gold();
            returned.nullable_1 = 5;
            Apply(new NativeVisual(returned), Checkpoint(source));
            Check(returned.Quantity == quantity, "pickup return");
        }
        item._Angle = 3;
        Apply(target, Send(source));
        item.nullable_1 = 3;
        Apply(target, Send(source));
        Check(gold.Angle == 3 && gold.Quantity == 3, "pickup after turn");
    }

    static void Main()
    {
        NativeVisual.EnsureComponents = (e, build, veteran) =>
        {
            if (e is Human h) h.IsVeteran = veteran;
            if (e is Structure b)
            {
                b.Components.RemoveAll(c => c is CBuildable);
                if (build) b.Components.Add(new CBuildable());
            }
        };
        var unit = new Human {
            _Angle = 2.5f, FlipX = true, IsVeteran = true, int_3 = 55, bool_0 = true,
            clife_0 = new CLife { int_0 = 102 },
            csprite_0 = new CSprite {
                int_1 = 90, spriteAnimation_0 = new SpriteAnimation {
                    zxanimationType_0 = ZXAnimationType.Walk, zxanimationType_1 = ZXAnimationType.Fight,
                    int_0 = 220, bool_0 = true, bool_1 = true, bool_2 = true
                }
            }
        };
        var mirror = new Human { clife_0 = new CLife(), csprite_0 = new CSprite() };
        var source = new NativeVisual(unit);
        var target = new NativeVisual(mirror);
        var packet = Send(source);
        for (int i = 0; i < packet.Length; i++) Reject(target, packet.Take(i).ToArray());
        Check(!mirror.bool_0 && !mirror.IsVeteran && mirror.clife_0.int_0 == 0, "partial application");
        Apply(target, packet);
        Check(Send(source) == null && Send(source, true).SequenceEqual(packet), "idle/full");
        Check(mirror.bool_0 && mirror.IsVeteran && mirror.int_3 == 55 && mirror.clife_0.int_0 == 102 &&
              mirror.Angle == unit.Angle && mirror.FlipX, "unit state");
        Check(mirror.csprite_0.int_1 == 90 &&
              mirror.csprite_0.spriteAnimation_0.Equals(unit.csprite_0.spriteAnimation_0), "nested value type");
        target.Interpolate(200);
        Check(mirror.csprite_0.float_0 == .5f && unit.csprite_0.float_0 == 0, "display-only progress");
        unit._Angle = 3.1f;
        var delta = Send(source);
        Check(delta.Length == 5, "turn size");
        Reject(new NativeVisual(mirror), delta);
        Apply(target, delta);
        unit.csprite_0.int_1 = 119;
        delta = Send(source);
        Check(delta.Length == 5, "clip restart size");
        Apply(target, delta);
        unit.csprite_0.spriteAnimation_0.bool_1 = false;
        Apply(target, Send(source));
        Check(mirror.csprite_0.int_1 == 119 && !mirror.csprite_0.spriteAnimation_0.bool_1, "clip change");
        unit.IsVeteran = false;
        unit.clife_0.int_0 = 0;
        unit.FlipY = true;
        Apply(target, Send(source));
        Check(!mirror.IsVeteran && mirror.clife_0.int_0 == 0 && mirror.FlipY, "unit delta");
        Reject(target, 1, 0, 0, 128, 127); // Infinite angle.
        Reject(target, 8, 255, 1, 0, 0, 0, 0, 0); // Unknown action.
        Reject(target, 8, 0, 1, 8, 0, 0, 0, 0); // Reserved flags.
        Reject(target, 4, 255, 255, 255, 255); // Negative life.
        Reject(target, 2, 128, 0, 0); // Structure only.
        Reject(target, 0);
        Reject(target, 128);
        Check(mirror.Angle == 3.1f && mirror.clife_0.int_0 == 0 && mirror.FlipY, "invalid data applied");

        var house = new Building { bool_0 = true, bool_2 = true, bool_3 = true, bool_4 = true, bool_6 = true,
                                   bool_7 = true, bool_8 = true, bool_9 = true };
        house.Components.Add(new CBuildable { bool_0 = true, float_0 = .5f, zxbuildMode_0 = ZXBuildMode.Upgrading });
        var copy = new Building { SceneObject = new DXObject { Contrast = .75f, ColorHue = Color.Coral } };
        source = new NativeVisual(house);
        target = new NativeVisual(copy);
        Apply(target, Send(source));
        Check(copy.bool_0 && copy.bool_2 && copy.bool_3 && copy.bool_4 &&
              copy.bool_6 && copy.bool_7 && copy.bool_8 && copy.bool_9, "structure flags");
        Check(NativeInfection.Owner == copy && NativeInfection.Active && !NativeInfection.Seeded,
              "checkpoint did not display infection");
        var progress = (CBuildable)copy.Components.Single();
        Check(progress.bool_0 && progress.float_0 == .5f && progress.zxbuildMode_0 == ZXBuildMode.Upgrading, "build mode");
        foreach (float factor in new[] { 0f, -0f, .5f })
        {
            ((CBuildable)house.Components.Single()).float_0 = factor;
            Apply(target, Send(source));
            Check(BitConverter.SingleToInt32Bits(progress.float_0) == BitConverter.SingleToInt32Bits(factor),
                "construction bits changed");
        }
        house.bool_6 = false;
        ((CBuildable)house.Components.Single()).bool_0 = false;
        delta = Send(source);
        Check(delta.Length == 4 && delta[0] == 2, "structure-only delta");
        Apply(target, delta);
        Check(!copy.bool_6 && !progress.bool_0 && progress.float_0 == .5f, "disconnected bonus building");
        Reject(target, 2, 0, 64, 0); // Bonus without a buildable.
        Reject(target, 2, 0, 128, 0); // Telescope on an ordinary building.
        Check(copy.Components.Single() == progress, "invalid state detached the buildable");
        Reject(target, 32, 0, 0, 0, 0xc0, 0x7f); // NaN.
        copy.SceneObject.Opacity = .3f;
        copy.SceneObject.Contrast = .2f;
        copy.SceneObject.ColorHue = Color.Lime;
        house.Components.Clear();
        house.bool_2 = false;
        Apply(target, Send(source));
        Check(!copy.bool_2 && copy.Components.Count == 0, "removed construction");
        Check(copy.SceneObject.Opacity == 1 && copy.SceneObject.Contrast == .75f &&
            copy.SceneObject.ColorHue == Color.Coral, "construction tint remained");
        target.Retire();
        Check(NativeInfection.Owner == null, "infection retained after retirement");
        copy = new Building { bool_7 = true };
        target = new NativeVisual(copy);
        house.bool_7 = false;
        Apply(target, Send(source, true));
        Check(target.InfectedView && NativeInfection.Owner == copy && !NativeInfection.Active &&
              NativeInfection.Seeded && !copy.bool_7,
              "old seed infection not removed on rejoin");
        house.bool_7 = true;
        Apply(target, Send(source));
        Check(target.InfectedView && NativeInfection.Active && !NativeInfection.Seeded, "infection delta");
        house.bool_7 = false;
        Apply(target, Send(source));
        Check(!target.InfectedView && !NativeInfection.Active && !NativeInfection.Seeded, "cure delta");
        house.Components.Add(new CBuildable());
        Apply(target, Send(source));
        Check(copy.Components.Count == 1, "new construction with zero progress");
        // Original save already had CBuildable when this client joined.
        copy = new Building { SceneObject = new DXObject { Opacity = .5f, ColorHue = Color.Lime } };
        copy.Components.Add(new CBuildable { float_2 = .8f, color_0 = Color.Blue });
        target = new NativeVisual(copy);
        Apply(target, Send(source, true));
        house.Components.Clear();
        Apply(target, Send(source));
        Check(copy.SceneObject.Opacity == 1 && copy.SceneObject.Contrast == .8f &&
            copy.SceneObject.ColorHue == Color.Blue, "saved construction tint remained");
        var plain = new DXEntity();
        Apply(new NativeVisual(plain), Send(new NativeVisual(new DXEntity { _Angle = 1 })));
        Check(plain.Angle == 1, "non-ZX entity");
        BatchCapture();
        IdleDeltas();
        HordeDeltas();
        NoHotAllocations();
        TeamState();
        HealthBar();
        Telescope();
        GateState<GateWood>();
        GateState<GateStone>();
        TowerCharge();
        BallistaAttack();
        TrapAndPickup();
#if ORDERS
        OrderOwnership();
        DefenseOrders();
#endif
    }
}
'''
