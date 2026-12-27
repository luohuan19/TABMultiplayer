"""Order HUD replication with display-only game doubles and both game name maps."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent


class NativeOrdersTests(TestCase):
    def test_known_game_members(self):
        required = {
            'ZX.Entities.ZXEntity': 'ccommandable_0 zxteamType_0 bool_1 zxtargetPriorityType_0 int_1',
            'ZX.Components.CCommandable': 'zxcommand_0 bool_0 zxcommandTarget_0 list_2',
            'ZX.Commands.ZXOrder': 'zxcommandTarget_0 int_0',
            'ZX.Entities.Building': 'list_3',
            'ZX.Entities.TheInn': 'int_3 int_4 list_5',
            'ZX.Components.CBuilder': 'float_0 int_0 int_1 style_0',
            'ZX.Components.CRallyPoint': 'list_0 tmode_0',
            'ZX.GUI.OMeter+Style': ('dximage_0 dximage_1 dximage_2 int_0 int_1 int_2 int_3 '
                                    'color_0 color_1 color_2 color_3 dxshaderEffect_Border_0'),
            'Class42': ' '.join(f'style_{i}' for i in range(13))
        }
        for suffix in ('', '.steam'):
            path = HERE.parents[1] / f'mod/TABMP.LS2/TABMP.namemap{suffix}.tsv'
            rows = path.read_text().splitlines()
            fields = {row.split('\t')[1] for row in rows if row.startswith('F\t')}
            for owner, names in required.items():
                for field in names.split():
                    self.assertIn(f'{owner}::{field}', fields)
            for method in ('Class54::smethod_1', 'Class54::method_51',
                           'ZX.Commands.ContractMercenary::get_NSlot', 'ZX.Commands.DelayActivation::get_Delay'):
                self.assertIn(f'S\t{method}\t', rows)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_roundtrip_and_corruption(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(HERE / 'NativeOrders.cs', root / 'NativeOrders.cs')
            (root / 'Program.cs').write_text(HARNESS)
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
using DXVision;
using TABMP.MP;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using MeterStyle = ZX.GUI.OMeter.Style;

static class Class42 { /* styles */ }
class Class54
{
    public static Class54 Current = new();
    public int Refreshes;
    public static Class54 smethod_1() => Current;
    public void method_51() => Refreshes++;
}
namespace DXVision
{
    class DXImage {}
    class DXImageColor : DXImage {}
    class DXImageBitmap : DXImage {}
    class DXShaderEffect_Border {}
    class DXEntityTemplate { public ulong ID; }
    class DXProject
    {
        public static DXProject Current = new();
        public Dictionary<ulong, DXEntityTemplate> EntityTemplates = new();
    }
    class DXComponent { }
    class DXEntity
    {
        public readonly List<DXComponent> Components = new();
        public void AddComponent(DXComponent c) => Components.Add(c);
        public void RemoveComponent(DXComponent c) => Components.Remove(c);
    }
}
namespace ZX.GUI
{
    class OMeter
    {
        public class Style
        {
            static readonly DXImage sharedImage = new();
            static readonly DXShaderEffect_Border sharedBorder = new();
            public DXImage dximage_0 = sharedImage, dximage_1 = sharedImage, dximage_2;
            public int int_0, int_1 = 4, int_2 = 17, int_3 = 20;
            public Color color_0 = Color.Red, color_1 = Color.Empty, color_2 = Color.Blue, color_3 = Color.White;
            public DXShaderEffect_Border dxshaderEffect_Border_0 = sharedBorder;
            public Style(int index)
            {
                int_0 = index;
                if (index != 3 && index != 8) return;
                int_0 = 1; int_1 = 5; int_2 = 1; int_3 = 1;
                color_0 = Color.Black; color_1 = Color.Yellow; color_2 = Color.DarkOrange; color_3 = Color.Empty;
                dxshaderEffect_Border_0 = null;
                dximage_0 = index == 3 ? new DXImageColor() : null;
                dximage_1 = index == 3 ? new DXImageColor() : null;
                dximage_2 = index == 3 ? new DXImageBitmap() : null;
            }
            public Style Copy() => (Style)MemberwiseClone();
        }
    }
}
namespace ZX {
    enum ZXTeamType { Zombie, Player = 4, Neutral }
    enum Priority { Nearest, Strongest = 4 }
}
namespace ZX.Entities
{
    class ZXEntity : DXEntity
    {
        public ZXTeamType zxteamType_0 = ZXTeamType.Player;
        public CCommandable ccommandable_0 = new();
        public bool bool_1;
        public Priority zxtargetPriorityType_0;
        public int int_1;
    }
    class Zombie : ZXEntity { }
    class Building : ZXEntity { public List<int> list_3; }
    class TheInn : Building
    {
        public int int_3, int_4;
        public List<DXEntityTemplate> list_5;
        public static List<DXEntityTemplate> list_6 = new();
        public void OnUpdate() => throw new Exception("Client refreshed the inn");
    }
}
namespace ZX.Commands
{
    class ZXCommand
    {
        public int ID { get; set; }
        public static readonly Slotted Train = new() { ID = 100, NSlot = 4 };
        public static readonly DelayActivation Mine = new() { ID = 81, Delay = 3 };
        public static readonly ZXCommand Repair = new() { ID = 23 };
        public static ZXCommand Lookup(int id) => id == Train.ID ? Train : id == Repair.ID ? Repair :
            id == Mine.ID ? Mine : null;
    }
    class Slotted : ZXCommand { public int NSlot { get; set; } }
    class DelayActivation : ZXCommand { public int Delay { get; set; } }
    struct Ref { public ulong IDEntity { get; set; } }
    struct ZXCommandTarget
    {
        public Ref dxentityRef_0;
        public PointF pointF_0, pointF_1;
        public SizeF sizeF_0;
    }
    struct ZXOrder { public int int_0; public ZXCommandTarget zxcommandTarget_0; }
}
namespace ZX.Components
{
    class CCommandable : DXComponent
    {
        public ZXCommand zxcommand_0;
        public ZXCommandTarget zxcommandTarget_0;
        public bool bool_0;
        public List<ZXOrder> list_2;
        public int IDCommand { set => throw new Exception("Unexpected command dispatch"); }
    }
    class CBuilder : DXComponent
    {
        public float float_0;
        public int int_0, int_1;
        public MeterStyle style_0;
    }
    enum Rally { Normal, Patrol = 6 }
    class CRallyPoint : DXComponent { public List<PointF> list_0 = new(); public Rally tmode_0; }
}
namespace TABMP.Game
{
    static class G
    {
        internal static Type T(string name) => typeof(G).Assembly.GetType(name, true);
        internal static FieldInfo F(string name) => T(name.Split("::")[0]).GetField(name.Split("::")[1]);
        internal static MethodInfo M(string name) => T(name.Split("::")[0]).GetMethod(name.Split("::")[1]);
    }
    static class Hud
    {
        public struct Target { public ulong Entity; public PointF Pos, Origin; public SizeF Size; }
        public static FieldInfo T_EntityRef = typeof(ZXCommandTarget).GetField("dxentityRef_0"),
            T_Pos = typeof(ZXCommandTarget).GetField("pointF_0"), T_Size = typeof(ZXCommandTarget).GetField("sizeF_0"),
            T_Origin = typeof(ZXCommandTarget).GetField("pointF_1");
        public static PropertyInfo Ref_IDEntity = typeof(Ref).GetProperty("IDEntity");
        public static Type CommandType = typeof(ZXCommand);
        public static PropertyInfo Cmd_ID = CommandType.GetProperty("ID");
        public static MethodInfo CommandById = CommandType.GetMethod("Lookup");
        public static int IdReads;
        public static int CommandId(object value)
        {
            IdReads++;
            int slot = value switch { Slotted c => c.NSlot, DelayActivation mine => mine.Delay, _ => 0 };
            return ((ZXCommand)value).ID ^ (slot << 16);
        }
        public static object CommandFromId(int id, IEnumerable<DXEntity> owners) =>
            owners.Any() && id == CommandId(ZXCommand.Train) ? ZXCommand.Train :
            owners.Any() && id == CommandId(ZXCommand.Mine) ? ZXCommand.Mine : ZXCommand.Lookup(id);
        public static object MakeTarget(Target t) => new ZXCommandTarget {
            dxentityRef_0 = new Ref { IDEntity = t.Entity }, pointF_0 = t.Pos, sizeF_0 = t.Size, pointF_1 = t.Origin
        };
    }
}
class Program
{
    static void Check(bool condition) { if (!condition) throw new Exception("Native order test failed"); }
    static void Reject(NativeOrders replica, byte[] bytes)
    {
        try { Read(replica, bytes); }
        catch (EndOfStreamException) { return; }
        catch (InvalidDataException) { return; }
        throw new Exception("Malformed order accepted");
    }
    static byte[] Write(NativeOrders source, bool full = false)
    {
        Check(source.Capture(full));
        using var stream = new MemoryStream();
        source.Write(new BinaryWriter(stream));
        int reads = TABMP.Game.Hud.IdReads;
        Check(!source.Capture(false) && TABMP.Game.Hud.IdReads == reads);
        return stream.ToArray();
    }
    static void Read(NativeOrders replica, byte[] bytes)
    {
        using var r = new BinaryReader(new MemoryStream(bytes));
        replica.Read(r);
        Check(r.BaseStream.Position == bytes.Length);
    }
    static byte[] Checkpoint(NativeOrders source)
    {
        using var bytes = new MemoryStream();
        source.WriteCheckpoint(new BinaryWriter(bytes));
        return bytes.ToArray();
    }
    static void Absent(NativeOrders owner)
    {
        Check(!owner.HasBaseline);
        try { Checkpoint(owner); }
        catch (InvalidOperationException) { return; }
        throw new Exception("invalid order baseline");
    }
    static void Inn()
    {
        var hud = Class54.Current;
        var local = DXProject.Current.EntityTemplates;
        var soldier = new DXEntityTemplate { ID = 1 };
        var ranger = new DXEntityTemplate { ID = ulong.MaxValue };
        local[1] = new DXEntityTemplate { ID = 1 };
        local[ulong.MaxValue] = new DXEntityTemplate { ID = ulong.MaxValue };
        TheInn.list_6.Add(soldier);
        var home = new TheInn { int_3 = -1, int_4 = 12, list_5 = new() { soldier, null, ranger, soldier } };
        var view = new TheInn { list_5 = new() { local[ulong.MaxValue] } };
        var slots = view.list_5;
        var src = new NativeOrders(home);
        var dst = new NativeOrders(view);
        var first = Write(src, true);
        Check(first[0] == 127 && Checkpoint(src).SequenceEqual(first));
        Reject(new NativeOrders(new Building()), first);
        for (int i = 0; i < first.Length; i++) Reject(dst, first[..i]);
        Check(hud.Refreshes == 0 && view.int_3 == 0 && slots.Count == 1);
        Read(dst, first);
        Check(view.int_3 == -1 && view.int_4 == 12 && hud.Refreshes == 1 && view.list_5 == slots);
        Check(slots.SequenceEqual(new[]{ local[1], null, local[ulong.MaxValue], local[1] }));
        Read(dst, first);
        Check(hud.Refreshes == 1);

        home.int_4++;
        var clock = Write(src);
        Check(clock.Length == 11 && clock[0] == 64);
        Reject(new NativeOrders(new TheInn()), clock);
        Reject(new NativeOrders(new Building()), clock);
        var noList = first[..^(4*8)];
        clock[^2..].CopyTo(noList, noList.Length - 2);
        Reject(new NativeOrders(new TheInn()), noList);
        Read(dst, clock);
        Check(view.int_4 == 13 && view.list_5 == slots && hud.Refreshes == 1);
        // A checkpoint must use the published IDs, even on a clock-only
        // boundary and after a new batch of recruits arrived on the server.
        home.int_3 = int.MaxValue;
        home.int_4 = int.MinValue;
        home.list_5[0] = ranger;
        var returning = new TheInn();
        var other = new NativeOrders(returning);
        Read(other, Checkpoint(src));
        Check(returning.int_3 == -1 && returning.int_4 == 13 && returning.list_5.SequenceEqual(slots));
        var change = Write(src);
        Check(change[0] == 64 && change.Length == 11 + 4 * 8);
        var bad = (byte[])change.Clone();
        BitConverter.GetBytes(5UL).CopyTo(bad, bad.Length - 8);
        Reject(dst, bad);
        local[5] = local[1];
        Reject(dst, bad);
        bad[9] = bad[10] = 1;
        Reject(dst, bad);
        Check(view.int_3 == -1 && view.int_4 == 13 && slots[0] == local[1] && hud.Refreshes == 2);
        Read(dst, change);
        Read(other, change);
        Check(view.int_3 == int.MaxValue && view.int_4 == int.MinValue && slots[0] == local[ulong.MaxValue] &&
            returning.list_5.SequenceEqual(slots) && hud.Refreshes == 4);

        // Hired slots become empty. Null, an empty batch and a null slot
        // are distinct. A stale HUD may be absent while a seat loads.
        home.list_5[2] = null;
        Read(dst, Write(src));
        Check(slots[2] == null && slots.Count == 4 && hud.Refreshes == 5);
        home.list_5.Clear();
        Read(dst, Write(src));
        Check(view.list_5 == slots && slots.Count == 0 && hud.Refreshes == 6);
        home.list_5 = null;
        Read(dst, Write(src));
        Check(view.list_5 == null && hud.Refreshes == 7);
        Class54.Current = null;
        home.list_5 = new() { null };
        Read(dst, Write(src));
        Check(view.list_5.Count == 1 && view.list_5[0] == null && hud.Refreshes == 7);
        Class54.Current = hud;
        // Recovery after an absent controller must start a new complete
        // baseline even if nothing on the inn itself has changed.
        var controller = home.ccommandable_0;
        home.ccommandable_0 = null;
        Check(!src.Capture(false));
        Absent(src);
        home.ccommandable_0 = controller;
        var fresh = new TheInn();
        Read(new NativeOrders(fresh), Write(src));
        Check(fresh.list_5.Single() == null && hud.Refreshes == 8);
        Check(TheInn.list_6.Count == 1 && TheInn.list_6[0] == soldier);

        // The inn clock is active every tick. Run both ends without
        // allocating another list or boxing either game field.
        home.list_5.Add(soldier);
        Read(dst, Write(src));
        slots = view.list_5;
        using var data = new MemoryStream(64);
        using var writer = new BinaryWriter(data);
        using var reader = new BinaryReader(data);
        void Step() {
            home.int_4++;
            Check(src.Capture(false));
            data.Position = 0;
            src.Write(writer);
            data.Position = 0;
            dst.Read(reader);
            Check(data.Position == 11 && home.int_4 == view.int_4);
        }
        for (int i = 0; i < 100; i++) Step();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 2000; i++) Step();
        Check(GC.GetAllocatedBytesForCurrentThread() - before < 1024 && slots == view.list_5 &&
            hud.Refreshes == 9);
    }
    static void SavedMeters()
    {
        var owner = new Building();
        var job = new CBuilder { float_0 = .31f, int_0 = 3, int_1 = 1, style_0 = Class42.style_9 };
        owner.AddComponent(job);
        byte[] known = Write(new NativeOrders(owner), true);
        var clone = Class42.style_9.Copy();
        clone.color_0 = Color.FromArgb(Color.Red.ToArgb());
        job.style_0 = clone;
        var source = new NativeOrders(owner);
        var view = new Building();
        var replica = new NativeOrders(view);
        byte[] initial = Write(source, true);
        Check(job.style_0 == clone && initial.SequenceEqual(known) && Checkpoint(source).SequenceEqual(known));
        Read(replica, initial);
        var meter = view.Components.OfType<CBuilder>().Single();
        Check(meter.style_0 == Class42.style_9 && meter.float_0 == job.float_0);

        // Reuse the same saved object. The checkpoint still represents
        // the last captured meter until the next progress delta arrives.
        clone.int_0 = 12;
        Check(Checkpoint(source).SequenceEqual(known));
        var delta = Write(source);
        Check(delta.Length == 15 && delta[0] == 4 && delta[^1] == 12);
        foreach (byte index in new byte[] { 13, 14, 254 })
        {
            var bad = (byte[])delta.Clone();
            bad[^1] = index;
            Reject(replica, bad);
            Check(meter.style_0 == Class42.style_9);
        }
        Read(replica, delta);
        var returning = new Building();
        Read(new NativeOrders(returning), Checkpoint(source));
        Check(meter.style_0 == Class42.style_12 &&
              returning.Components.OfType<CBuilder>().Single().style_0 == Class42.style_12);
        job.style_0 = null;
        delta = Write(source);
        Check(delta.Length == 15 && delta[^1] == 255);
        Read(replica, delta);
        Check(meter.style_0 == null);

        void Unknown(Action<MeterStyle> mutate)
        {
            job.style_0 = Class42.style_9.Copy();
            mutate(job.style_0);
            try { new NativeOrders(owner).Capture(true); }
            catch (InvalidDataException) { return; }
            throw new Exception("Unrecognized saved meter accepted");
        }
        Unknown(s => s.int_0 = 99);
        Unknown(s => s.int_3++);
        Unknown(s => s.color_1 = Color.FromArgb(0));
        Unknown(s => s.color_3 = Color.Red);
        Unknown(s => s.dximage_0 = new DXImage());
        Unknown(s => s.dximage_1 = null);
        Unknown(s => s.dximage_2 = new DXImage());
        Unknown(s => s.dxshaderEffect_Border_0 = new DXShaderEffect_Border());
        Class42.style_7.int_0 = 9;
        try
        {
            Unknown(s => {});
            job.style_0 = Class42.style_9;
            Check(Write(new NativeOrders(owner), true).SequenceEqual(known));
        }
        finally { Class42.style_7.int_0 = 7; }
    }

    static void ScaledMeter()
    {
        // Reproduce a saved GOG construction meter. At 2x scale its
        // dimensions and local image instances differ from Class42's.
        var owner = new Building();
        var job = new CBuilder { style_0 = Class42.style_3, float_0 = .27f, int_0 = 11, int_1 = 2 };
        owner.AddComponent(job);
        var expected = Write(new NativeOrders(owner), true);
        job.style_0 = Class42.style_8.Copy();
        var empty = Write(new NativeOrders(owner), true);
        Check(!empty.SequenceEqual(expected));
        var saved = new MeterStyle(3) { int_0 = 3, int_1 = 16, int_2 = 6, int_3 = 1,
                                       color_3 = Color.FromArgb(0) };
        Check(!saved.color_3.IsEmpty && Class42.style_3.color_3.IsEmpty);
        job.style_0 = saved;
        var src = new NativeOrders(owner);
        Check(Write(src, true).SequenceEqual(expected) && Checkpoint(src).SequenceEqual(expected));
        var view = new Building();
        Read(new NativeOrders(view), Checkpoint(src));
        var meter = view.Components.OfType<CBuilder>().Single();
        Check(meter.style_0 == Class42.style_3 && meter.float_0 == .27f && job.style_0 == saved);

        for (int i = 0; i < 100; i++) Check(!src.Capture(false));
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 2000; i++) Check(!src.Capture(false));
        Check(GC.GetAllocatedBytesForCurrentThread() - before < 1024);

        void Unknown(Action<MeterStyle> mutate)
        {
            job.style_0 = saved.Copy();
            mutate(job.style_0);
            try { new NativeOrders(owner).Capture(true); }
            catch (InvalidDataException) { return; }
            throw new Exception("Accepted an unrecognized scaled meter");
        }
        Unknown(s => s.dximage_2 = new DXImageColor());
        Unknown(s => s.dximage_1 = null);
        Unknown(s => s.int_2 = 8);
        Unknown(s => s.dxshaderEffect_Border_0 = new DXShaderEffect_Border());
        Unknown(s => s.color_3 = Color.FromArgb(1));
        Unknown(s => s.color_3 = Color.Transparent);
        saved.dximage_0 = saved.dximage_1 = saved.dximage_2 = null;
        job.style_0 = saved;
        var delta = Write(src);
        Check(delta.Length == 15 && delta[^1] == 8 && Checkpoint(src).SequenceEqual(empty));
    }

    static void Main()
    {
        SavedMeters();
        ScaledMeter();
        Inn();
        var zombie = new NativeOrders(new Zombie());
        var neutral = new NativeOrders(new Building { zxteamType_0 = ZXTeamType.Neutral });
        Check(!zombie.Capture(true) && !neutral.Capture(true));
        Absent(zombie);
        Absent(neutral);
        var home = new Building { list_3 = new() { 23 } };
        var view = new Building();
        var src = new NativeOrders(home);
        var dst = new NativeOrders(view);
        Absent(src);
        var cmd = home.ccommandable_0;
        var mirror = view.ccommandable_0;
        cmd.zxcommand_0 = ZXCommand.Train;
        cmd.bool_0 = true;
        var target = new ZXCommandTarget {
            dxentityRef_0 = new Ref { IDEntity = ulong.MaxValue }, pointF_0 = new(4, 7),
            pointF_1 = new(-2.25f, 1), sizeF_0 = new(1, 2)
        };
        cmd.zxcommandTarget_0 = target;
        cmd.list_2 = new() { new ZXOrder { int_0 = 23, zxcommandTarget_0 = target } };
        var job = new CBuilder { float_0 = .3f, int_0 = 19, int_1 = 7, style_0 = Class42.style_9 };
        var route = new CRallyPoint { tmode_0 = Rally.Patrol, list_0 = new() { new(5, 6), new(8, 7) } };
        home.AddComponent(job);
        home.AddComponent(route);
        var first = Write(src, true);
        Check(src.HasBaseline && Checkpoint(src).SequenceEqual(first));
        Reject(zombie, first);
        Reject(neutral, first);
        for (int i = 0; i < first.Length; i++) Reject(dst, first[..i]);
        Check(view.Components.Count == 0 && mirror.zxcommand_0 == null && mirror.list_2 == null);
        Read(dst, first);
        Absent(dst);
        Check(mirror.zxcommand_0 == ZXCommand.Train && mirror.bool_0 && mirror.zxcommandTarget_0.Equals(target));
        Check(mirror.list_2.Single().int_0 == 23 && mirror.list_2.Single().zxcommandTarget_0.Equals(target));
        Check(view.list_3.Single() == 23);
        var meter = view.Components.OfType<CBuilder>().Single();
        Check(meter.float_0 == .3f && meter.int_0 == 19 && meter.int_1 == 7 && meter.style_0 == Class42.style_9);
        var path = view.Components.OfType<CRallyPoint>().Single();
        Check(path.tmode_0 == Rally.Patrol && path.list_0.SequenceEqual(route.list_0));
        job.float_0 = .51f;
        var progress = Write(src);
        Check(progress.Length == 15);
        var invalid = (byte[])progress.Clone();
        BitConverter.GetBytes(float.NaN).CopyTo(invalid, 2);
        Reject(dst, invalid);
        invalid = (byte[])progress.Clone();
        invalid[^1] = 14;
        Reject(dst, invalid);
        Reject(dst, new byte[] { 2, 0xfe, 0xff });
        Reject(dst, new byte[] { 8, 0, 0, 5, 0, 0, 0 });
        Reject(dst, new byte[] { 16, 1, 0, 99, 0, 0, 0 });
        Reject(dst, new byte[] { 32, 1, 5, 0, 0, 0, 0, 0, 0, 0 });
        Reject(dst, new byte[] { 0x80 });
        Check(meter.float_0 == .3f && mirror.list_2.Count == 1);
        Read(dst, progress);
        Check(meter.float_0 == .51f);
        // Only the most recent delta was progress. Return the whole queue
        // from that boundary, even if the live list or command mutates.
        var prior = Write(new NativeOrders(home), true);
        ZXCommand.Train.NSlot++;
        var old = cmd.list_2[0];
        cmd.list_2[0] = default;
        route.list_0.Clear();
        Check(Checkpoint(src).SequenceEqual(prior));
        cmd.list_2[0] = old;
        route.list_0.AddRange(path.list_0);
        // Keep the same object and target. Each change must update both
        // the live seat and a returning seat, with no further idle delta.
        void CurrentChanged()
        {
            var delta = Write(src);
            Check(delta[0] == 1);
            Read(dst, delta);
            Check(Checkpoint(src).SequenceEqual(Write(new NativeOrders(home), true)));
        }
        CurrentChanged();
        ZXCommand.Train.NSlot--;
        CurrentChanged();
        Check(Checkpoint(src).SequenceEqual(prior));
        var fresh = new Building();
        Read(new NativeOrders(fresh), Checkpoint(src));
        Check(fresh.ccommandable_0.list_2.Single().Equals(old) &&
            fresh.Components.OfType<CBuilder>().Single().float_0 == .51f);
        // A returning process gets no orders in a checkpoint while a
        // controller is absent. The next delta must establish its baseline.
        home.ccommandable_0 = null;
        Check(!src.Capture(false) && !new NativeOrders(home).Capture(true));
        Absent(src);
        job.float_0 = .61f;
        home.ccommandable_0 = cmd;
        var resume = Write(src);
        var resumed = new Building();
        Read(new NativeOrders(resumed), resume);
        Read(dst, resume);
        Check(resumed.ccommandable_0.zxcommand_0 == ZXCommand.Train &&
              resumed.Components.OfType<CBuilder>().Single().float_0 == .61f && meter.float_0 == .61f);
        home.zxteamType_0 = ZXTeamType.Neutral;
        Check(!src.Capture(false));
        Absent(src);
        home.zxteamType_0 = ZXTeamType.Player;
        Read(new NativeOrders(new Building()), Write(src));
        home.int_1 = 2;
        home.bool_1 = true;
        home.zxtargetPriorityType_0 = Priority.Strongest;
        Read(dst, Write(src));
        Check(view.int_1 == 2 && view.bool_1 && view.zxtargetPriorityType_0 == Priority.Strongest);
        cmd.list_2.Clear();
        cmd.zxcommand_0 = ZXCommand.Repair;
        cmd.zxcommandTarget_0 = default;
        route.list_0[1] = new PointF(4, 4);
        home.RemoveComponent(job);
        Read(dst, Write(src));
        Check(!view.Components.OfType<CBuilder>().Any() && mirror.list_2.Count == 0 &&
              mirror.zxcommand_0 == ZXCommand.Repair && mirror.zxcommandTarget_0.Equals(default(ZXCommandTarget)));
        Check(path.list_0.SequenceEqual(route.list_0));
        home.RemoveComponent(route);
        cmd.list_2 = null;
        cmd.zxcommand_0 = null;
        home.list_3 = null;
        Read(dst, Write(src));
        Check(view.Components.Count == 0 && mirror.list_2 == null && mirror.zxcommand_0 == null && view.list_3 == null);

        // Exercise the typed projector on a full queue. A broken tail may
        // not change the current target or replace the existing queue.
        cmd.list_2 = Enumerable.Range(1, 256).Select(i => new ZXOrder {
            int_0 = i % 2 == 0 ? 100 : 23,
            zxcommandTarget_0 = new ZXCommandTarget {
                dxentityRef_0 = new Ref { IDEntity = (ulong)i << 48 },
                pointF_0 = new(i, -i), pointF_1 = new(.5f, 1), sizeF_0 = new(i, 1)
            }
        }).ToList();
        cmd.zxcommand_0 = ZXCommand.Train;
        cmd.zxcommandTarget_0 = target;
        var group = Write(src);
        Reject(dst, group[..^1]);
        Check(mirror.zxcommand_0 == null && mirror.list_2 == null);
        Read(dst, group);
        Check(mirror.zxcommand_0 == ZXCommand.Train && mirror.zxcommandTarget_0.Equals(target));
        Check(cmd.list_2.SequenceEqual(mirror.list_2) && !ReferenceEquals(cmd.list_2, mirror.list_2));

        cmd.list_2.Clear();
        var empty = Write(src);
        Reject(dst, empty[..^1]);
        Check(mirror.list_2.Count == 256);
        Read(dst, empty);
        Check(mirror.list_2.Count == 0 && mirror.zxcommandTarget_0.Equals(target));
        cmd.zxcommand_0 = ZXCommand.Mine;
        CurrentChanged();
        ZXCommand.Mine.Delay++;
        CurrentChanged();
        ZXCommand.Mine.ID++;
        CurrentChanged();
        Check(mirror.zxcommand_0 == ZXCommand.Mine);
    }
}
'''.replace('/* styles */', '\n'.join(
    f'public static readonly MeterStyle style_{i} = new({i});' for i in range(13)))
