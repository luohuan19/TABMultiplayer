"""Exercise the real native publisher, packet and mirrors with independent scenes."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent


class NativeWorldTests(TestCase):
    @skipUnless(shutil.which("dotnet"), "Requires a .NET SDK")
    def test_publisher_to_native_scene(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            for source in ("NativeWorld.cs", "NativeDecode.cs", "NativePacing.cs", "NativePacket.cs",
                           "NativeScore.cs", "ViewDelta.cs"):
                shutil.copyfile(HERE / source, root / source)
            (root / "Program.cs").write_text(HARNESS, encoding="utf-8")
            (root / "Tests.csproj").write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit>'
                '<AllowUnsafeBlocks>true</AllowUnsafeBlocks></PropertyGroup></Project>')
            (root / "NuGet.Config").write_text(
                '<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(["dotnet", "run", "--configuration", "Release"], cwd=root, check=True, timeout=120)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using DXVision;
using TABMP;
using TABMP.Game;
using TABMP.MP;
using TABMP.Sim;

namespace HarmonyLib
{
    class HarmonyMethod { public HarmonyMethod(Type type, string name) {} }
    class Harmony { public void Patch(MethodInfo method, HarmonyMethod prefix=null, HarmonyMethod postfix=null) {} }
    static class AccessTools
    {
        public static MethodInfo PropertyGetter(Type t, string n) => t.GetProperty(n).GetMethod;
        public static MethodInfo Method(Type t, string n) => t.GetMethod(n);
    }
}
namespace DXVision
{
    class DXScene { public static DXScene Current; public static bool VSyncEnabled { get; set; } }
    class DXGame
    {
        public static DXGame Current;
        public static double LastGameTimeIAUpdate;
        public double GameTime;
        public int GameTimeInt => (int)GameTime;
        public long IAIteration;
        public int IAIterationInt;
        public readonly SortedDictionary<ulong, DXEntity> Actors = new();
        public DXEntity GetEntityByID(ulong id) => Actors.TryGetValue(id, out var e) ? e : null;
    }
    class DXTemplate
    {
        public readonly ulong ID;
        public readonly Type ClassType;
        public DXTemplate(ulong id, Type type) { ID = id; ClassType = type; }
        public DXEntity CreateInstance()
        {
            var e = (DXEntity)Activator.CreateInstance(ClassType);
            e.Template = this;
            return e;
        }
    }
    class DXProject
    {
        public static readonly DXProject Current = new();
        public readonly Dictionary<ulong, DXTemplate> EntityTemplates = new()
            { [1] = new(1, typeof(Soldier)), [2] = new(2, typeof(Tower)) };
    }
    class DXComponent {}
    class SceneObject { public bool Visible = true; }
    enum DXBodyType { Dynamic, Static }
    class DXPhysicBody { public DXEntity GameEntity { get; set; } }
    static class DXPhysicWorld { public static long Iteration = 17; }
    class DXEntity
    {
        public ulong ID;
        public DXTemplate Template;
        public SizeF Size;
        public PointF Position;
        public bool InScene, Disposed;
        public int Skin, Order;
        public readonly SceneObject SceneObject = new();
        public DXBodyType PhysicalType = DXBodyType.Dynamic;
        public DXPhysicBody Body { get; set; }
        public readonly List<DXComponent> Components = new();
        public void AddComponent(DXComponent c) => Components.Add(c);
        public void RemoveComponent(DXComponent c) => Components.Remove(c);
        public void AddToScene()
        {
            if (Disposed || InScene) throw new Exception("duplicate add");
            DXGame.Current.Actors.Add(ID, this);
            InScene = true;
        }
        public void RemoveFromScene()
        {
            if (!InScene || !DXGame.Current.Actors.Remove(ID)) throw new Exception("duplicate removal");
            InScene = false;
        }
        public void Dispose()
        {
            if (Disposed || InScene) throw new Exception("invalid disposal");
            Disposed = true;
        }
    }
    class Soldier : DXEntity { public bool IsVeteran { get; set; } }
    class Tower : DXEntity {}
}
namespace TABMP
{
    static class ReplayClock { public static bool NativeSeat; public static bool Native => true; }
}
namespace TABMP.Net { class NetCommand {} }
namespace TABMP.Game
{
    static class Log
    {
        internal static readonly List<string> Births = new();
        public static void Info(string value)
        {
            if (value.StartsWith("NATIVE SPAWN count=")) Births.Add(value);
        }
    }
    static class Hud { public static Type ZXEntityType => typeof(DXEntity); }
    static class Engine
    {
        public static IEnumerable<DXEntity> Entities(DXGame game) => game.Actors.Values;
    }
    static class G
    {
        public static Type T(string name) => name == "ZX.Entities.Human" ? typeof(Soldier) : typeof(DXComponent);
        public static MethodInfo M(string name) => typeof(Soldier).GetProperty("IsVeteran").SetMethod;
        public static string NeutralTypeName(Type type) => type.Name;
    }
}
namespace TABMP.Sim
{
    static class SimContext { public static long Tick, NextId; public static bool InSim; }
    static class Driver { public static double WallMs = 100; public static int TicksRun; }
    static class PhysicsStep { public static bool Pending; }
    static class TilePhase
    {
        public static int Threads => 2;
        public static int Calls, Owners;
        public static bool InOwner;
        public enum WaitPhase { Capture }
        public static void ParallelFor(int n, Action<int> block, int threads, WaitPhase phase, Action captureOwner = null)
        {
            if (phase != WaitPhase.Capture) throw new Exception("not a capture pass");
            Calls++;
            void Workers() => System.Threading.Tasks.Parallel.For(0, n,
                new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = threads }, block);
            if (captureOwner == null) { Workers(); return; }
            var task = System.Threading.Tasks.Task.Run(Workers);
            Owners++;
            InOwner = true;
            try { captureOwner(); }
            finally { InOwner = false; task.GetAwaiter().GetResult(); }
        }
    }
    static class Checksum
    {
        public struct Row { public ulong Id; public int Type; public uint X,Y; public int Extra; }
        public sealed class Snapshot
        {
            public long Tick;
            public Row[] Buf;
            public int Count;
            public ulong EntityHash, Hash;
        }
        // Keep just the latest pair. Rejoining after K cannot replay from a local history.
        static Snapshot previous, latest;
        public static Snapshot Get(long tick) => latest?.Tick == tick ? latest : previous?.Tick == tick ? previous : null;
        public static int StableHash(string name) => name == "Soldier" ? 104 : name == "Tower" ? 103 : throw new Exception(name);
        public static Snapshot Take(DXGame game, long tick)
        {
            var rows = game.Actors.Values.Select(e => new Row { Id = e.ID, Type = StableHash(e.GetType().Name),
                X = BitConverter.SingleToUInt32Bits(e.Position.X), Y = BitConverter.SingleToUInt32Bits(e.Position.Y) }).ToArray();
            ulong hash = ViewDelta.Hash(rows, rows.Length);
            var state = new Snapshot { Tick = tick, Buf = rows, Count = rows.Length, EntityHash = hash,
                Hash = hash ^ unchecked((ulong)tick) ^ 31UL };
            if (tick >= 0) { previous = latest; latest = state; }
            return state;
        }
    }
}
namespace TABMP.MP
{
    static class AuthorityWire
    {
        public const int MaxPlayers = 6, NativeWindow = 1800;
        public static byte[] Complete(long t, ulong h, List<TABMP.Net.NetCommand> orders, byte[] offer)
            => throw new Exception("expected order-free transport");
    }
    static class Session
    {
        public static bool FrozenLogicInstalled => true;
        public static bool FrozenPhysicsInstalled => true;
        public static bool FrozenExecuteInstalled => true;
        public static bool FrozenRightInstalled => true;
        public static bool LockstepRunning => true;
    }
    static class EngineHooks { public static bool Active => true; }
    static class NativeAnimation
    {
        public static void Prepare() {}
        public static bool EngineSamplesSprites => false;
    }
    static class Ownership { public static bool On => false; }
    static class Colonies { public static bool On => false; }
    static class Mayors
    {
        public static int RoundForCheckpoint, RoomRound, Restored;
        public static void RestoreRound(int rounds) => Restored = rounds;
    }
    // Distinct field codecs let the tests catch misaligned records, missed
    // full captures, and accidental movement of the live delta cursors.
    class NativeVisual
    {
        public static Action<DXEntity,bool,bool> EnsureComponents { get; set; }
        public static ulong FailOn;
        readonly DXEntity entity;
        int skin;
        public NativeVisual(DXEntity e) => entity = e;
        public static int InfectionDraws;
        public bool InfectedView => entity.Skin == -217;
        public void DrawInfection()
        {
            if (!InfectedView || entity.Disposed) throw new Exception("stale infection");
            InfectionDraws++;
        }
        public void Retire() {}
        public bool Capture(bool full) { int old = skin; skin = entity.Skin; return full || skin != old; }
        public void Write(BinaryWriter w) => w.Write(skin);
        public void WriteCheckpoint(BinaryWriter w)
        {
            if (entity.ID == FailOn) throw new IOException("injected checkpoint failure");
            Write(w);
        }
        public void Read(BinaryReader r) => entity.Skin = r.ReadInt32();
        public void Interpolate(int time) {}
    }
    class NativeOrders
    {
        readonly DXEntity entity;
        int order;
        public NativeOrders(DXEntity e) => entity = e;
        public bool Tracked => entity.ID < 100;
        public bool HasBaseline { get; private set; }
        public bool Capture(bool full)
        {
            if (!Tracked) return false;
            HasBaseline = true;
            int old = order;
            order = entity.Order;
            return full || old != order;
        }
        public void Write(BinaryWriter w) => w.Write(order);
        public void WriteCheckpoint(BinaryWriter w)
        {
            if (!HasBaseline) throw new Exception("sent orders for untracked actor");
            Write(w);
        }
        public void Read(BinaryReader r) => entity.Order = r.ReadInt32();
    }
    class NativeColony
    {
        public void AfterSceneChanges() {}
        public string Result => null;
        public ulong Digest { get; private set; }
        public void Write(BinaryWriter w, long tick)
        {
            if (TilePhase.InOwner) throw new Exception("colony during visual sampling");
            w.Write(Digest = (ulong)tick + 5);
        }
        public void Read(BinaryReader r, long tick) { if ((Digest = r.ReadUInt64()) != (ulong)tick+5) throw new InvalidDataException(); }
    }
    class NativeMayors
    {
        public void Write(BinaryWriter w, long tick) => w.Write(tick);
        public void Read(BinaryReader r, long tick) { if (r.ReadInt64() != tick) throw new InvalidDataException(); }
    }
    class NativeSupply
    {
        public class Slot {}
        public static Slot Track(DXEntity e) => e is Tower ? new Slot() : null;
        int count, published;
        public void Observe(Slot item) => count++;
        public void Write(BinaryWriter w, long tick) { w.Write(published = count); count = 0; }
        public void WriteCheckpoint(BinaryWriter w, long tick) => w.Write(published);
        public void Read(BinaryReader r, long tick)
        {
            if (r.ReadInt32() != count) throw new InvalidDataException("Incorrect building count");
            count = 0;
        }
    }
    class NativeGarrison
    {
        public static void Install(HarmonyLib.Harmony h) {}
        public static DXComponent Track(DXEntity e) => e is Tower ? new DXComponent() : null;
        public static void Retire(DXComponent holder) {}
        int observed, published;
        public void Observe(DXEntity e, DXComponent holder) => observed++;
        public void Commit() { published = observed; observed = 0; }
        public void Write(BinaryWriter w) { Commit(); WriteCheckpoint(w); }
        public void WriteCheckpoint(BinaryWriter w) => w.Write(published);
        public void Read(BinaryReader r, bool returning, bool lifetimesChanged)
        {
            if (r.ReadInt32() != DXGame.Current.Actors.Values.Count(e => e is Tower))
                throw new InvalidDataException("Incorrect garrison count");
        }
    }
    class NativeWarnings
    {
        public static void Install(HarmonyLib.Harmony h) {}
        public void Write(BinaryWriter w, long tick) => w.Write(tick);
        public void WriteCheckpoint(BinaryWriter w, long tick) => w.Write(tick);
        public void Read(BinaryReader r, long tick)
        {
            if (r.ReadInt64() != tick) throw new InvalidDataException("Incorrect warning tick");
        }
    }
    class NativeSelection
    {
        public static void Install(HarmonyLib.Harmony h) {}
        public static void WriteEmpty(BinaryWriter w) => w.Write((byte)0);
        public void Write(BinaryWriter w, long t) => WriteEmpty(w);
        public void Read(BinaryReader r, long t)
        {
            if (r.ReadByte() != 0) throw new InvalidDataException("Unexpected upgrade");
        }
        public void Retire(DXEntity e) {}
        public void Apply(DXGame game, long tick) {}
    }
    class NativeEffects
    {
        public NativeEffects(bool source) {}
        internal void Draw() {}
        public bool Moving => false;
        public static int Spawned, Presentations;
        public static Action Attached;
        public void ActorsReady() => Attached?.Invoke();
        public void Present(float t) => Presentations++;
        public void Write(BinaryWriter w, long tick) => w.Write(1);
        public void WriteCheckpoint(BinaryWriter w, long tick) => w.Write(0);
        public void Read(BinaryReader r, long tick) => Spawned += r.ReadInt32();
    }
    class NativeEvents
    {
        public NativeEvents(bool source) {}
        public static int Seen;
        public void Write(BinaryWriter w, long tick) => w.Write(1);
        public static void WriteEmpty(BinaryWriter w, long tick) => w.Write(0);
        public void Read(BinaryReader r, long tick) => Seen += r.ReadInt32();
    }
    class NativeGrid
    {
        public static byte[] Extra = Array.Empty<byte>();
        public static int Publications, Staged;
        long last = -1;
        public ulong Digest => 0;
        public void Published(long tick)
        {
            if (TilePhase.InOwner) throw new Exception("published before fence");
            if (tick != last + 1) throw new Exception("duplicate or skipped publication");
            last = tick;
            Publications++;
        }
        public void Write(BinaryWriter w, long tick)
        {
            if (TilePhase.InOwner) Staged++;
            w.Write(Extra.Length); w.Write(Extra);
        }
        public void WriteFull(BinaryWriter w, long tick)
        {
            if (tick != last) throw new Exception("unpublished grid");
            Write(w, tick);
        }
        public void Read(BinaryReader r, long tick)
        {
            if (r.ReadInt32() != Extra.Length || !r.ReadBytes(Extra.Length).SequenceEqual(Extra))
                throw new InvalidDataException("bad grid");
        }
    }
}

static class Program
{
    static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
    }
    static void Reject(Action call, string name)
    {
        try { call(); }
        catch (InvalidDataException) { return; }
        catch (EndOfStreamException) { return; }
        throw new Exception("accepted " + name);
    }

    sealed class Scene
    {
        readonly DXGame game = new();
        readonly DXScene scene = new();
        readonly bool source;
        public readonly NativeWorld World;
        public DXEntity this[ulong id] => game.GetEntityByID(id);
        public Scene(bool source = false, int n = 3)
        {
            this.source = source;
            Use();
            for (int i = 1; i <= n; i++) Add((ulong)i * 10);
            World = new NativeWorld(game, Checksum.Take(game, -1), source);
        }
        public void Use()
        {
            DXGame.Current = game;
            DXScene.Current = scene;
            ReplayClock.NativeSeat = !source;
        }
        public DXEntity Add(ulong id, ulong template = 1)
        {
            Use();
            var e = DXProject.Current.EntityTemplates[template].CreateInstance();
            e.ID = id;
            e.Size = new SizeF(6, 7);
            e.Position = new PointF(id, 1);
            e.Skin = source ? (int)id : -1;
            if (id < 100) e.Order = source ? (int)id + 2 : -1;
            e.AddToScene();
            return e;
        }
        public void Remove(ulong id)
        {
            Use();
            var e = this[id];
            e.RemoveFromScene();
            e.Dispose();
        }
        public byte[] Write(Action deferred = null, bool wire = false, byte[] receipts = null)
        {
            Use();
            long t = World.PublishedTick + 1;
            game.GameTime = 33.25 * t;
            game.IAIteration = t + 1;
            SimContext.NextId = 100000 + t;
            var state = Checksum.Take(game, t);
            deferred?.Invoke();
            return wire ? World.Write(t, state.Hash, Prefix(t, state.Hash), receipts) : World.Write(t, state.Hash);
        }
        public byte[] Checkpoint() { Use(); return World.Checkpoint(); }
        public void Read(long t, byte[] bytes, bool smooth = false, bool returning = false, int? worldBytes = null,
                         bool more = false)
        {
            Use();
            Driver.WallMs += 33;
            World.Read(t, bytes, smooth, returning, worldBytes, more);
            Check(World.PublishedTick == t && game.IAIteration == t + 1 && game.IAIterationInt == t + 1 &&
                game.GameTime == t * 33.25 && SimContext.Tick == t && SimContext.NextId == t + 100000, "clock");
        }
        public void Match(Scene publisher)
        {
            Use();
            World.CheckDisplayed();
            Check(publisher.game.Actors.Count == game.Actors.Count, "scene count");
            foreach (var (id, s) in publisher.game.Actors)
            {
                var e = this[id];
                Check(e != null && e != s && e.InScene && !e.Disposed && e.GetType() == s.GetType() &&
                    e.Template == s.Template && e.Position == s.Position && e.Size == s.Size &&
                    e.Skin == s.Skin && e.Order == s.Order, "display mismatch " + id);
            }
        }
    }

    static byte[] Prefix(long tick, ulong hash)
    {
        var frame = new byte[18];
        BitConverter.GetBytes(tick).CopyTo(frame, 0);
        BitConverter.GetBytes(hash).CopyTo(frame, 8);
        return frame;
    }
    static byte[] Pack(Scene source, byte[] payload, bool returning)
    {
        var world = source.World;
        return NativePacket.Append(Prefix(world.PublishedTick, world.PublishedHash),
            world.PublishedTick, world.PublishedHash, payload, returning);
    }
    static byte[] Unpack(byte[] packet, bool returning)
    {
        using var r = new BinaryReader(new MemoryStream(packet));
        long tick = r.ReadInt64();
        ulong hash = r.ReadUInt64();
        Check(r.ReadUInt16() == 0, "standard orders");
        var p = NativePacket.Read(r, tick, hash, new(), null, returning);
        Check(r.BaseStream.Position == packet.Length, "frame tail");
        return p;
    }

    static void LifetimeAndReturn()
    {
        Log.Births.Clear();
        var source = new Scene(true);
        var live = new Scene();
        var original = live[10];
        live.Read(0, source.Write());
        live.Match(source);
        Check(live[10] == original, "initial identity");

        source[10].Position = new PointF(40, 31);
        source[20].Size = new SizeF(20, 32);
        source[30].Skin++;
        source[30].Order++;
        live.Read(1, source.Write(), smooth:true);
        Driver.WallMs += live.World.PeriodMs * 0.5;
        live.World.Draw(false);
        Check(Math.Abs(live[10].Position.X - 25) < 0.01, "midpoint");
        live.World.Draw(true); // Same snap path as a host pause or mayor vote.
        Check(live[10].Position == source[10].Position, "pause snaps to confirmed state");
        Driver.WallMs += 2000;
        live.World.Draw(true);
        Check(live.World.PublishedTick == 1 && SimContext.Tick == 1, "pause advanced");
        live.Match(source);

        // A pooled actor can leave and rejoin the source game with identical
        // ID, reference, type and position. Only the real attach hook sees it.
        var pooled = source[20];
        var old20 = live[20];
        source.Use();
        pooled.RemoveFromScene();
        pooled.AddToScene();
        typeof(NativeWorld).GetMethod("Attached", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, new object[] { pooled });
        live.Read(2, source.Write());
        live.Match(source);
        Check(old20.Disposed && live[20] != old20 && source[20] == pooled, "missed pool recycle");
        var early = new Scene();
        var seed20 = early[20];
        early.Read(2, source.Checkpoint(), returning:true);
        early.Match(source);
        Check(seed20.Disposed && early[20] != seed20, "checkpoint reused stale pooled actor");

        var old30 = live[30];
        var oldType = live[20];
        source.Remove(30);
        source.Remove(20);
        source.Add(20, 2);
        source.Add(5);
        source.Add(80);
        source[80].Skin++;
        int attached = 0;
        NativeEffects.Attached = () => {
            Check(live[5] != null && live[80]?.Skin == source[80].Skin && live[20] is Tower && live[30] == null,
                "effects before all actor changes");
            attached++;
        };
        live.Read(3, source.Write());
        NativeEffects.Attached = null;
        Check(attached == 1, "missing or repeated effect retry after births");
        live.Match(source);
        Check(old30.Disposed && live[30] == null && oldType.Disposed && live[20] is Tower, "remove or retype");
        Check(Log.Births.Count == 0, "logged in the middle of spawning");

        for (long t = 4; t <= 1200; t++)
        {
            source[10].Position = new PointF(t, -t);
            if (t % 9 == 0) source[20].Order++;
            if (t % 73 == 0) source[80].Skin++;
            live.Read(t, source.Write());
        }
        live.Match(source);
        Check(Log.Births.Count == 1 && Log.Births[0].StartsWith("NATIVE SPAWN count=4 ") &&
            new[] { "peakMs=", "createMs=", "attachMs=", "bindMs=" }.All(Log.Births[0].Contains),
            "expected exactly one window with a pooled actor and three births on the mirror");
        Mayors.RoundForCheckpoint = 7;
        Mayors.RoomRound = 1;
        var checkpoint = Unpack(Pack(source, source.Checkpoint(), true), true);
        var returning = new Scene();
        var survivor = returning[10];
        var removed = returning[30];
        int effects = NativeEffects.Spawned, events = NativeEvents.Seen;
        returning.Read(1200, checkpoint, returning:true);
        Check(returning[10] == survivor && removed.Disposed && Mayors.Restored == 6, "checkpoint generations or vote");
        Check(effects == NativeEffects.Spawned && events == NativeEvents.Seen, "replayed old events");
        returning.Match(source);
        Reject(() => returning.Read(1200, checkpoint, returning:true), "second checkpoint");
        Reject(() => new Scene().Read(1200, checkpoint), "implicit return");
        source[10].Skin++;
        source[20].Order = 0;
        var next = source.Write();
        foreach (var s in new[] { live, returning })
        {
            s.Read(1201, next);
            s.Match(source);
        }
        Check(NativeEffects.Spawned == effects + 2 && NativeEvents.Seen == events + 2, "missing post-return events");
    }

    static void MusicFramesAndReturn()
    {
        var cues = new[] { MusicCue.Countdown2, MusicCue.Battle2, MusicCue.End1, MusicCue.CountdownFinal };
        NativeScore.Reset();
        NativeScore.Observe(cues[0]); // A loaded game can request music before world creation.
        var source = new Scene(true);
        var seats = new List<Scene> { new Scene() };
        for (int i = 0; i < cues.Length; i++)
        {
            var wire = source.Write(wire:true);
            // A new request can arrive after publication but before a seat
            // reconnects or receives even the previous packet.
            var next = i + 1 < cues.Length ? cues[i + 1] : MusicCue.BattleFinal;
            System.Threading.Tasks.Task.Run(() => NativeScore.Observe(next)).GetAwaiter().GetResult();
            var checkpoint = Unpack(Pack(source, source.Checkpoint(), true), true);
            var packet = Unpack(wire, false);
            int events = NativeEvents.Seen;
            foreach (var seat in seats)
            {
                seat.Read(i, packet);
                Check(seat.World.Score == cues[i], "live music " + i);
            }
            var joined = new Scene();
            joined.Read(i, checkpoint, returning:true);
            var persistent = cues[i] == MusicCue.End1 ? MusicCue.Ambient : cues[i];
            Check(joined.World.Score == persistent, "checkpoint music " + i);
            Check(NativeEvents.Seen == events + seats.Count, "event count after music " + i);
            seats.Add(joined);
            if (i == 0)
            {
                // The stub event section following the cue is one Int32.
                packet[^5] = byte.MaxValue;
                Reject(() => new Scene().Read(0, packet), "unknown music");
                checkpoint[^5] = (byte)MusicCue.End1;
                Reject(() => new Scene().Read(0, checkpoint, returning:true), "checkpoint ending");
            }
        }
        NativeScore.Reset();
    }

    static void CheckpointRetry()
    {
        var source = new Scene(true);
        var live = new Scene();
        live.Read(0, source.Write());
        source.Add(100); // appearance only, no controller baseline
        source[20].Order++;
        var pending = source.Write(wire:true);
        var first = source.Checkpoint();
        // Neither a retry nor a failed save to the reusable writer may
        // leak unpublished values into the returning or live streams.
        source[10].Skin++;
        source[20].Order++;
        source[100].Skin++;
        NativeVisual.FailOn = 20;
        try { source.Checkpoint(); throw new Exception("missed checkpoint failure"); }
        catch (IOException) {}
        finally { NativeVisual.FailOn = 0; }
        var retry = source.Checkpoint();
        Check(first.SequenceEqual(retry), "return captured unpublished state");
        var next = source.Write();
        live.Read(1, Unpack(pending, false));
        var returned = new Scene();
        returned.Read(1, retry, returning:true);
        foreach (var scene in new[] { live, returned })
        {
            Check(scene[10].Skin == source[10].Skin - 1 && scene[20].Order == source[20].Order - 1 &&
                scene[100].Skin == source[100].Skin - 1, "pending packet changed");
            scene.Read(2, next);
            scene.Match(source);
        }
    }

    static void PresentationClock(bool sync)
    {
        var source = new Scene(true);
        var live = new Scene();
        live.Read(0, source.Write());
        source[10].Position = new PointF(11, 1);
        live.Read(1, source.Write(), smooth:true);
        live.World.Draw(false);
        Driver.WallMs += 8;
        Check(live.World.DrawBudget(0, Driver.WallMs, true) == 0, "idle position");
        Driver.WallMs += 4;
        DXScene.VSyncEnabled = sync;
        live.World.Draw(false);
        double expected = 10 + (sync ? 8 : 12) / live.World.PeriodMs;
        Check(Math.Abs(live[10].Position.X - expected) < .00001, "wrong presentation clock");
        DXScene.VSyncEnabled = false;
        live.Match(source);
    }

    static void PacedScene()
    {
        var source = new Scene(true);
        var live = new Scene();
        live.Read(0, source.Write());
        int effects = NativeEffects.Spawned, events = NativeEvents.Seen;
        var pending = new Queue<byte[]>();
        int sent = 0, consumed = 0, moving = 0;
        float previous = 10;
        // Deliver pairs, then a hole, then a deep queue. One event and
        // one effect must fire per accepted tick, regardless of draw count.
        for (int draw = 0; draw < 150; draw++)
        {
            int count = draw == 75 ? 12 : draw < 60 && draw % 6 == 0 ? 2 : 0;
            for (int j = 0; j < count; j++)
            {
                source[10].Position = new PointF(10 + ++sent, 1);
                pending.Enqueue(source.Write());
            }
            live.Use();
            Driver.WallMs += 12.5;
            bool paced = pending.Count < NativePacing.Recovery;
            int budget = live.World.DrawBudget(pending.Count, Driver.WallMs, paced);
            if (draw == 0) Check(budget == 1, "pair drained in first draw");
            for (int j = 0; j < budget && pending.Count != 0; j++)
                live.World.Read(++consumed, pending.Dequeue(), paced);
            live.World.Draw(!paced);
            float x = live[10].Position.X;
            Check(x >= previous && x <= 10 + consumed && x >= 9 + consumed, "unconfirmed display sample");
            if (x > previous && x < 10 + consumed) moving++;
            if (draw == 1) Check(x > 10 && x < 11, "snapped to the buffered frame");
            Check(NativeEffects.Spawned == effects + consumed && NativeEvents.Seen == events + consumed,
                  "missing or repeated display event");
            previous = x;
        }
        Check(moving > 30 && sent == consumed && previous == 10 + sent, "frozen or delayed scene");
        live.Match(source);
        var returned = new Scene();
        returned.Read(sent, source.Checkpoint(), returning:true);
        returned.World.Draw(true);
        Driver.WallMs += 60000;
        Check(returned.World.DrawBudget(1, Driver.WallMs, true) == 1, "return delayed by pause");
        source[10].Position = new PointF(11 + sent, 1);
        returned.Read(sent + 1, source.Write(), smooth:true);
        Driver.WallMs += 10;
        returned.World.Draw(false);
        Check(returned[10].Position.X > 10 + sent && returned[10].Position.X < 11 + sent, "return pose");
        returned.World.Draw(true);
        returned.Match(source);
    }

    static void DesktopRecovery()
    {
        var source = new Scene(true, 4);
        var live = new Scene(false, 4);
        var service = new NativeCatchUp();
        live.Read(0, source.Write());
        live.Read(1, source.Write());
        live[30].SceneObject.Visible = false;
        live[40].PhysicalType = DXBodyType.Static;
        live.World.Draw(false, allowCorrection:true);
        int effects = NativeEffects.Spawned, events = NativeEvents.Seen, presentations = NativeEffects.Presentations;
        long tick = 1;
        float Burst(bool allow = true, bool smooth = true, bool playing = true, bool draining = false,
                    int reads = 2, int depth = 6, double elapsed = 10)
        {
            Driver.WallMs += elapsed;
            int budget = live.World.DesktopBudget(depth, Driver.WallMs, smooth, service, playing, out bool paced, draining);
            Check(!paced && budget >= reads, "expected recovery budget");
            for (int i = 0; i < reads; i++)
            {
                if (tick == 1) source.Add(50);
                foreach (ulong id in new ulong[] { 10, 20, 30, 40, 50 })
                {
                    var e = source[id];
                    e.Position = new PointF(e.Position.X + (id == 20 ? 2 : .125f), 1);
                }
                var packet = source.Write();
                live.Use();
                live.World.CheckDisplayed(slice:true);
                live.World.Read(++tick, packet, smooth:false);
                Check(live[10].Position == source[10].Position && live.World.PublishedTick == tick,
                    "correction changed applied state");
            }
            service.End(Driver.WallMs);
            live.World.Draw(true, allowCorrection:allow);
            Check(live[20].Position == source[20].Position && live[30].Position == source[30].Position &&
                  live[40].Position == source[40].Position, "blended teleport, hidden or static actor");
            if (tick == 3) Check(live[50].Position == source[50].Position, "blended new actor");
            return source[10].Position.X - live[10].Position.X;
        }

        float offset = Burst();
        Check(Math.Abs(offset - .0875f) < .00001f, "expected a bounded final segment");
        Driver.WallMs += 10;
        live.World.DesktopBudget(0, Driver.WallMs, true, service, true, out _, false);
        live.World.Draw(false, allowCorrection:true);
        float residual = source[10].Position.X - live[10].Position.X;
        Check(residual > 0 && residual < offset, "empty draw skipped or rewound the correction");
        Driver.WallMs += 14;
        live.World.Draw(false, allowCorrection:true);
        Check(live[10].Position == source[10].Position, "outstanding correction after one tick");
        Check(Burst() > 0, "recovery correction missing before pause");
        live.World.Draw(true);
        Check(live[10].Position == source[10].Position, "pause did not finish correction");
        Check(Burst() > 0 && Burst() > 0, "next packet did not finish and replace correction");
        Check(Burst(allow:false) == 0 && Burst(smooth:false) == 0 && Burst(playing:false) == 0 &&
              Burst(draining:true) == 0 && Burst(reads:1) == 0 && Burst(depth:30) == 0 &&
              Burst(elapsed:55) == 0, "unexpected recovery blend");
        Check(NativeEffects.Presentations == presentations && NativeEffects.Spawned == effects + tick - 1 &&
              NativeEvents.Seen == events + tick - 1, "correction changed effects or events");
        live.Match(source);
    }

    static void RecoveryTraces()
    {
        // Feed a cold desktop a batch. Decode cost is additional to the
        // simulated draw interval, so 80 Hz here is an input, not an FPS result.
        (float first, float peak, long allocated) Run(bool blend, int hz, int depth, int decode)
        {
            var source = new Scene(true, 1);
            var live = new Scene(false, 1);
            var service = new NativeCatchUp();
            live.Read(0, source.Write());
            live.Read(1, source.Write());
            live.World.Draw(false, allowCorrection:blend);
            float first = 0, peak = 0, previous = live[10].Position.X;
            int consumed = 0;
            long allocated = 0;
            for (int paint = 0; paint < 30; paint++)
            {
                double start = Driver.WallMs += 1000.0 / hz;
                int budget = live.World.DesktopBudget(depth - consumed, start, true, service, true, out bool paced, false);
                for (int i = 0; i < budget && consumed < depth; i++)
                {
                    if (i > 0 && !service.AllowExtra(i, Driver.WallMs - start)) break;
                    source[10].Position = new PointF(10 + ++consumed * .125f, 1);
                    var packet = source.Write();
                    live.Use();
                    live.World.CheckDisplayed(slice:true);
                    live.World.Read(consumed + 1, packet, paced);
                    Driver.WallMs += decode;
                }
                service.End(Driver.WallMs);
                long before = GC.GetAllocatedBytesForCurrentThread();
                live.World.Draw(!paced, allowCorrection:blend);
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                float x = live[10].Position.X;
                Check(x >= previous && x <= source[10].Position.X && x >= source[10].Position.X - .125f,
                    "outside last confirmed segment");
                if (paint == 0) first = x - previous;
                peak = Math.Max(peak, x - previous);
                previous = x;
            }
            Check(consumed == depth && previous == source[10].Position.X, "unfinished recovery trace");
            live.Match(source);
            return (first, peak, allocated);
        }
        int improved = 0, total = 0;
        foreach (int hz in new[] { 60, 80, 120 })
        foreach (int depth in new[] { 6, 7, 8, 10, 11, 12 })
        foreach (int decode in new[] { 1, 2, 4 })
        {
            var before = Run(false, hz, depth, decode);
            var after = Run(true, hz, depth, decode);
            Check(after.first <= before.first && after.peak <= before.peak + .00001f, "larger recovery jump");
            Check(after.allocated == 0, "unit correction allocated during paint");
            if (after.first < before.first) improved++;
            total++;
        }
        Check(improved > 0, "no visible correction");
        Console.WriteLine($"Recovery traces with smaller first step: {improved}/{total}");
    }

    // Drive the publisher and mirror through a three-second network outage.
    // The clock may delay presentation only within the final confirmed step.
    // The display must still consume every packet and event exactly once.
    static void DesktopOutage()
    {
        foreach (int cost in new[]{0, 2, 4})
        {
            var source = new Scene(true, 1);
            var live = new Scene(false, 1);
            var service = new NativeCatchUp();
            live.Read(0, source.Write());
            var pending = new Queue<byte[]>();
            int effects = NativeEffects.Spawned, events = NativeEvents.Seen;
            int sent = 0, applied = 0, peak = 0;
            double start = Driver.WallMs;
            float previous = 10;
            bool lateBlend = false;
            for (int paint = 1; paint <= 720; paint++)
            {
                double now = Driver.WallMs = start + paint * 12.5;
                if (paint < 240 || paint >= 480)
                    while (sent < Math.Min(240, paint * 30 / 80))
                    {
                        source[10].Position = new PointF(10 + ++sent * .125f, 1);
                        pending.Enqueue(source.Write());
                    }
                live.Use();
                int depth = pending.Count, before = applied;
                int budget = live.World.DesktopBudget(depth, now, true, service, true, out bool paced, false);
                for (int i = 0; i < budget && pending.Count > 0; i++)
                {
                    if (i > 0 && !service.AllowExtra(i, Driver.WallMs - now)) break;
                    live.World.CheckDisplayed(slice:true);
                    live.World.Read(++applied, pending.Dequeue(), paced);
                    Driver.WallMs += cost;
                    Check(live.World.PublishedTick == applied &&
                        (paced || live[10].Position.X == 10 + applied * .125f), "unconfirmed receipt");
                }
                service.End(Driver.WallMs);
                live.World.Draw(!paced, allowCorrection:true);
                float x = live[10].Position.X;
                float behind = 10 + applied * .125f - x;
                Check(x >= previous && behind >= 0 && behind <= .125f, "invalid outage correction");
                if (paint == 480)
                    Check(depth > 90 && x > previous && x < previous + .125f, "snapped at delivery");
                if (paint >= 480)
                {
                    peak = Math.Max(peak, applied - before);
                    if (paint > 496 && depth > 12)
                    {
                        Check(behind > 0 && (applied - before) * cost == 4,
                              "late recovery snapped or delayed decoding");
                        lateBlend = true;
                    }
                }
                previous = x;
            }
            Check(peak <= 7 && (cost == 0 || lateBlend), "deep burst did not exercise smoothing");
            Check(previous == 40 && sent == applied && applied == 240 &&
                NativeEvents.Seen == events + sent && NativeEffects.Spawned == effects + sent,
                "outage lost packets or repeated effects");
            live.Match(source);
        }
    }

    static void DeferredPickup()
    {
        var source = new Scene(true);
        var live = new Scene();
        live.Read(0, source.Write());
        var pickup = live[20];
        var packet = source.Write(() => source.Remove(20));
        var sim = Checksum.Get(1);
        Check(sim.Count == 3 && sim.Buf[1].Id == 20 && sim.Hash == source.World.PublishedHash &&
            ViewDelta.Hash(sim.Buf, sim.Count) == sim.EntityHash, "mutated simulation to remove pickup");
        live.Read(1, packet);
        live.Match(source);
        Check(pickup.Disposed && live[20] == null, "pickup left in scene after collection");
        var returned = new Scene();
        returned.Read(1, source.Checkpoint(), returning:true);
        returned.Match(source);
        // Another removal in the very next tick must use the last display
        // baseline, including when the collected object was itself just born.
        source.Add(5);
        source.Add(99);
        packet = source.Write(() => { source.Remove(5); source.Remove(30); source.Remove(99); });
        live.Read(2, packet);
        returned.Read(2, packet);
        live.Match(source);
        returned.Match(source);
        source.Add(20, 2);
        packet = source.Write();
        live.Read(3, packet);
        returned.Read(3, packet);
        live.Match(source);
        returned.Match(source);
        Check(live[20] is Tower && returned[20] is Tower, "new generation after collection");
    }

    static void SparseCapture()
    {
        const string option = "TABMP_PROBE_SPARSE_CAPTURE";
        const string overlap = "TABMP_PROBE_CAPTURE_OVERLAP";
        string original = Environment.GetEnvironmentVariable(option);
        string previous = Environment.GetEnvironmentVariable(overlap);
        var saved = NativeGrid.Extra;
        var attach = typeof(NativeWorld).GetMethod("Attached", BindingFlags.Static | BindingFlags.NonPublic)
            .CreateDelegate<Action<DXEntity>>();
        byte[][] Capture(string mode, string concurrent = null)
        {
            Environment.SetEnvironmentVariable(option, mode);
            Environment.SetEnvironmentVariable(overlap, concurrent);
            int owners = TilePhase.Owners, staged = NativeGrid.Staged;
            var source = new Scene(true, 2305);
            var live = new Scene(false, 2305);
            var packets = new List<byte[]>();
            void Reuse(ulong id)
            {
                source.Use();
                var e = source[id];
                e.RemoveFromScene();
                e.AddToScene();
                attach(e);
            }
            void Send(Action deferred = null)
            {
                int t = packets.Count;
                NativeGrid.Extra = new byte[t == 5 ? 151329 : t % 3 == 0 ? 0 : 117];
                new Random(t).NextBytes(NativeGrid.Extra);
                var bytes = source.Write(deferred);
                live.Read(packets.Count, bytes);
                live.Match(source);
                packets.Add(bytes);
            }
            Send();
            Send(); // only unchanged queue owners in the first block
            source[10].Skin++; // row zero must carry an appearance bit too
            source[10].Order++;
            source[20].Order++;
            source[2560].Skin++;
            source[2570].Size = new SizeF(33, 12);
            source[23050].Skin++;
            Send();
            // A matching prefix can include several recycled references,
            // even when the hook observes out-of-order or duplicate IDs.
            var first = live[10]; var middle = live[5120]; var last = live[23050];
            var unchanged = live[5130];
            Reuse(23050);
            Reuse(10);
            Reuse(5120);
            Reuse(10);
            Send();
            Check(first.Disposed && middle.Disposed && last.Disposed && unchanged == live[5130],
                "recycled IDs hidden in a matching prefix");
            first = live[10]; last = live[23050];
            Send();
            Check(first == live[10] && last == live[23050], "repeated birth after reuse");
            // Replacement without an attachment still has to be caught
            // from the disposed flag, and type changes must rebind as well.
            var stale = live[2560];
            source.Remove(2560);
            source.Add(2560);
            Send();
            Check(stale.Disposed && stale != live[2560], "disposed actor was reused");
            source.Remove(2560);
            source.Add(2560, 2);
            Send();
            Check(live[2560] is Tower, "changed type in matching prefix");
            source.Remove(2560);
            source.Add(5131, 2);
            Send();
            Send(); // a silent building must still be counted
            // Unsigned extrema must not turn an empty hook set into a birth.
            var high = source.Add(ulong.MaxValue);
            high.Position = new PointF(12, 15);
            attach(high);
            Send();
            last = live[ulong.MaxValue];
            Send();
            Check(last == live[ulong.MaxValue], "stale highest ID in attachment range");
            Reuse(ulong.MaxValue);
            Send();
            Check(last.Disposed, "highest ID not recycled");
            source.Remove(ulong.MaxValue);
            Send();
            for (int i = 2400; i < 3300; i++) source.Add((ulong)i * 10);
            Send();
            source[32990].Size = new SizeF(24, 13);
            Send();
            for (ulong i = 10; i <= 32990; i += 10)
                if (source[i] is DXEntity e) e.Skin++;
            Send();
            Send(); // all the previous block-end cursors must now be reset
            // The projected row buffer from a deferred retirement must
            // survive encoding, a checkpoint and the next motion delta.
            Send(() => source.Remove(990));
            var checkpoint = source.Checkpoint();
            var returning = new Scene(false, 2305);
            returning.Read(packets.Count - 1, checkpoint, returning:true);
            returning.Match(source);
            Send();
            returning.Read(packets.Count - 1, packets[^1]);
            returning.Match(source);
            var random = new Random(799);
            for (int t = 0; t < 32; t++)
            {
                for (int j = 0; j < t * 3; j++)
                {
                    var e = source[(ulong)random.Next(1, 2306) * 10];
                    if (e == null) continue;
                    if ((j & 1) == 0) e.Skin++;
                    else e.Size = new SizeF(j + 1, t);
                }
                if (t % 3 == 0) Reuse((ulong)(t + 1) * 10);
                Send();
            }
            var returnPacket = source.Checkpoint();
            var returned = new Scene(false, 2305);
            returned.Read(packets.Count - 1, returnPacket, returning:true);
            returned.Match(source);
            source[10].Order++;
            Send();
            returned.Read(packets.Count - 1, packets[^1]);
            returned.Match(source);
            bool serial = Environment.GetEnvironmentVariable("TABMP_PROBE_MODEL_SERIAL") == "1";
            int expected = concurrent == "1" && !serial ? packets.Count - 1 : 0;
            Check(TilePhase.Owners - owners == expected && NativeGrid.Staged - staged == expected,
                "unexpected overlap count or grid order");
            packets.Add(checkpoint);
            packets.Add(returnPacket);
            return packets.ToArray();
        }
        try
        {
            var dense = Capture("0");
            var sparse = Capture("1");
            var normal = Capture(null);
            var overlapped = Capture(null, "1");
            var disabled = Capture(null, "0");
            for (int i = 0; i < dense.Length; i++)
                Check(dense[i].SequenceEqual(sparse[i]) && dense[i].SequenceEqual(normal[i]) &&
                    dense[i].SequenceEqual(overlapped[i]) && dense[i].SequenceEqual(disabled[i]),
                    "sparse frame bytes " + i);
        }
        finally
        {
            NativeGrid.Extra = saved;
            Environment.SetEnvironmentVariable(option, original);
            Environment.SetEnvironmentVariable(overlap, previous);
        }
    }

    static void SharedWireFrames()
    {
        // Alternate large and tiny frames. A reset scratch stream still has a
        // large capacity and may contain arbitrary bytes from the previous tick.
        int[] sizes = { 180000, 3, 91500, 10240, 204800, 11, 0 };
        byte[][] baseline = new byte[sizes.Length][];
        var reference = new Scene(true);
        for (int i = 0; i < sizes.Length; i++)
        {
            NativeGrid.Extra = new byte[sizes[i]];
            new Random(i).NextBytes(NativeGrid.Extra);
            baseline[i] = reference.Write();
        }
        var source = new Scene(true);
        var live = new Scene();
        var pending = new List<(byte[] wire,byte[] expected)>();
        for (int i = 0; i < sizes.Length; i++)
        {
            NativeGrid.Extra = new byte[sizes[i]];
            new Random(i).NextBytes(NativeGrid.Extra);
            // Receipts are opaque to this layer. The dispatch suite exercises
            // their association with the command list and validates each tag.
            var tail = Enumerable.Repeat((byte)0xd0, 6 - i).ToArray();
            var wire = source.Write(wire:true, receipts:tail.Length == 0 ? null : tail);
            var expected = Pack(source, baseline[i].Concat(tail).ToArray(), false);
            Array.Fill(tail, (byte)0xff);
            Check(wire.SequenceEqual(expected), "wire format changed at " + i);
            var payload = Unpack(wire, false);
            var immutable = payload.ToArray();
            live.Read(i, payload, worldBytes:baseline[i].Length);
            live.Match(source);
            Check(payload.SequenceEqual(immutable), "mirror overwrote frame");
            pending.Add((wire, expected));
            if (i == 3)
            {
                var rejoin = new Scene();
                var checkpoint = Pack(source, source.Checkpoint(), true);
                rejoin.Read(i, Unpack(checkpoint, true), returning:true);
                rejoin.Match(source);
                pending.Add((checkpoint, checkpoint.ToArray()));
            }
        }
        // Queued readers and the resume history may be several ticks behind.
        System.Threading.Tasks.Parallel.For(0, 6, _ => {
            foreach (var pair in pending) Check(pair.wire.SequenceEqual(pair.expected), "packet storage reused");
        });
        pending[0].wire[^1] ^= 1;
        Reject(() => Unpack(pending[0].wire, false), "receipt not covered by CRC");
        foreach (int n in new[]{ -1, 0, 3, baseline[0].Length + 1, int.MaxValue })
            Reject(() => new Scene().Read(0, baseline[0], worldBytes:n), "invalid prefix size");

        var standard = Prefix(7, 127);
        var buffer = new byte[NativePacket.MaxPacketBytes];
        var receipts = new byte[6];
        int max = buffer.Length - standard.Length - 8 - receipts.Length;
        var full = NativePacket.Append(standard, 7, 127, buffer, max, receipts);
        Check(full.Length == buffer.Length && Unpack(full, false).Length == max + 6, "exact wire bound");
        foreach (int bad in new[]{ -1, max+1, int.MaxValue })
            Reject(() => NativePacket.Append(standard, 7, 127, buffer, bad, receipts), "invalid wire length");
        Reject(() => NativePacket.Append(standard, 7, 127, new byte[1], 2, null), "excess scratch length");
    }

    static void CompactDeltas()
    {
        const string setting = "TABMP_PROBE_COMPACT_DELTAS";
        string prior = Environment.GetEnvironmentVariable(setting);
        var saved = NativeGrid.Extra;
        try
        {
            // The fake Checksum keeps only two snapshots for the process.
            // Finish the reference first so both publishers see tick - 1.
            void SetGrid(int tick)
            {
                NativeGrid.Extra = new byte[tick == 2 ? 100 : 23000];
                if (tick == 3) new Random(984).NextBytes(NativeGrid.Extra);
            }
            Environment.SetEnvironmentVariable(setting, null);
            var reference = new Scene(true);
            var baseline = new byte[5][];
            for (int tick = 0; tick < baseline.Length; tick++)
            {
                SetGrid(tick);
                baseline[tick] = reference.Write();
            }
            var checkpoint = reference.Checkpoint();
            Environment.SetEnvironmentVariable(setting, "1");
            var source = new Scene(true);
            Environment.SetEnvironmentVariable(setting, null);
            var live = new Scene();
            for (int tick = 0; tick < baseline.Length; tick++)
            {
                SetGrid(tick);
                var plain = baseline[tick];
                var wire = source.Write(wire:true);
                var delta = Unpack(wire, false);
                if (tick == 0 || tick == 2)
                    Check(plain.SequenceEqual(delta), "start or small frame changed");
                else if (tick != 3)
                    Check(BitConverter.ToInt32(delta, 0) == -plain.Length, $"expected compressed delta at {tick}, header={BitConverter.ToInt32(delta, 0)} plain={plain.Length}");
                Check(delta.Length <= plain.Length, "optional compression grew payload");
                live.Read(tick, delta);
                live.Match(source);
            }
            Check(source.Checkpoint().SequenceEqual(checkpoint), "checkpoint encoding changed");
        }
        finally
        {
            NativeGrid.Extra = saved;
            Environment.SetEnvironmentVariable(setting, prior);
        }
    }

    static void CompressedFrames()
    {
        var source = new Scene(true);
        var live = new Scene();
        var buffer = typeof(NativeWorld).GetField("unpackBuffer", BindingFlags.Instance | BindingFlags.NonPublic);
        byte[] Scratch() => (byte[])buffer.GetValue(live.World);
        NativeGrid.Extra = new byte[160 * 1024];
        live.Read(0, source.Write());
        NativeGrid.Extra = new byte[300 * 1024];
        live.Read(1, source.Write());
        var grown = Scratch();
        Check(grown.Length >= NativeGrid.Extra.Length && grown.Length <= NativePacket.MaxPacketBytes,
            "unbounded decompression buffer");

        // Reuse a larger allocation. Neither a truncated expansion nor an
        // extra decompressed byte may reach the scene or advance the reader.
        NativeGrid.Extra = new byte[192 * 1024];
        var next = source.Write();
        int size = -BitConverter.ToInt32(next);
        Check(size > 0 && size + 1 < grown.Length, "missing smaller compressed frame");
        foreach (int wrong in new[] { 1, size - 1, size + 1, grown.Length, 16 * 1024 * 1024 + 1 })
        {
            var bad = next.ToArray();
            BitConverter.GetBytes(-wrong).CopyTo(bad, 0);
            Reject(() => live.Read(2, bad), "wrong decompressed length " + wrong);
        }
        Reject(() => live.Read(2, next, worldBytes:4), "missing compressed body");
        Check(live.World.PublishedTick == 1, "invalid compressed frame advanced the scene");
        live.Read(2, next);
        live.Match(source);
        Check(ReferenceEquals(grown, Scratch()), "smaller expansion replaced scratch");

        // Keep large one-off expansions out of the retained working set.
        NativeGrid.Extra = new byte[NativePacket.MaxPacketBytes + 1];
        live.Read(3, source.Write());
        live.Match(source);
        Check(ReferenceEquals(grown, Scratch()), "oversized expansion retained");

        // The synthetic grid's ReadBytes allocates one grid per read. Allow
        // codec overhead, but no second frame-sized byte array after warmup.
        NativeGrid.Extra = new byte[192 * 1024];
        const int frames = 64;
        long allocated = 0;
        for (int i = 0; i < frames; i++)
        {
            var bytes = source.Write();
            long before = GC.GetAllocatedBytesForCurrentThread();
            live.Read(i + 4, bytes);
            allocated += GC.GetAllocatedBytesForCurrentThread() - before;
        }
        live.Match(source);
        Check(allocated / frames < NativeGrid.Extra.Length + 64 * 1024, "allocated a second expansion per frame");
        NativeGrid.Extra = Array.Empty<byte>();
    }

    static void CompressedBurst()
    {
        var source = new Scene(true);
        var live = new Scene();
        var scratch = typeof(NativeWorld).GetField("packedScratch", BindingFlags.Instance | BindingFlags.NonPublic);
        MemoryStream Buffer() => (MemoryStream)scratch.GetValue(source.World);
        live.Read(0, source.Write());
        Check(Buffer() == null, "quiet world allocated a deflate output buffer");
        var noise = new byte[224 * 1024];
        new Random(381).NextBytes(noise);
        NativeGrid.Extra = noise;
        var first = source.Write(wire:true);
        var saved = first.ToArray();
        live.Read(1, Unpack(first, false));
        var buffer = Buffer();
        Check(buffer != null && buffer.Capacity >= noise.Length && buffer.Capacity <= NativePacket.MaxPacketBytes,
              "unbounded deflate scratch");
        // The compressed size falls sharply, then grows again. A fresh
        // reader must not see the stale tail of the previous delta.
        NativeGrid.Extra = new byte[140 * 1024];
        var shortFrame = source.Write(wire:true);
        Check(shortFrame.Length < 8192, "deflate scratch leaked previous frame");
        live.Read(2, Unpack(shortFrame, false));
        var checkpoint = source.Checkpoint();
        var returning = new Scene();
        returning.Read(2, checkpoint, returning:true);
        returning.Match(source);
        NativeGrid.Extra = noise;
        const int frames = 16;
        long allocated = 0, wire = 0;
        for (int i = 0; i < frames; i++)
        {
            noise[i] ^= 15;
            long before = GC.GetAllocatedBytesForCurrentThread();
            var packet = source.Write(wire:true);
            allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            wire += packet.Length;
            live.Read(i + 3, Unpack(packet, false));
            Check(ReferenceEquals(buffer, Buffer()), "reallocated deflate output buffer");
        }
        Check((allocated - wire) / frames < 64 * 1024, "extra compressed-frame allocation per tick");
        Check(saved.SequenceEqual(first), "changed an in-flight packet");
        live.Match(source);
        NativeGrid.Extra = Array.Empty<byte>();
    }

    static void AllocationBudget()
    {
        // Warm up the same world twice. Compare against the standalone payload
        // plus the pre-existing dispatch copy, leaving room for runtime noise.
        NativeGrid.Extra = new byte[10240];
        const int frames = 64;
        long Measure(bool direct, byte[] tail)
        {
            var source = new Scene(true);
            byte[] Next()
            {
                if (direct) return source.Write(wire:true, receipts:tail);
                var bytes = source.Write();
                if (tail != null)
                {
                    var combined = new byte[bytes.Length + tail.Length];
                    Buffer.BlockCopy(bytes, 0, combined, 0, bytes.Length);
                    Buffer.BlockCopy(tail, 0, combined, bytes.Length, tail.Length);
                    bytes = combined;
                }
                return Pack(source, bytes, false);
            }
            for (int i = 0; i < 12; i++) Next();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < frames; i++) Next();
            return (GC.GetAllocatedBytesForCurrentThread() - before) / frames;
        }
        foreach (var tail in new byte[][] { null, new byte[6] })
        {
            long saved = Measure(false, tail) - Measure(true, tail);
            Check(saved > NativeGrid.Extra.Length * (tail == null ? 0.75 : 1.75), "full-frame scratch allocation");
        }
        NativeGrid.Extra = Array.Empty<byte>();
    }

    static void LargeFrames()
    {
        const int limit = NativePacket.MaxCheckpointBytes;
        var source = new Scene(true, 2304);
        var live = new Scene(false, 2304);
        // Fixed-seed noise cannot be compressed into a regular 1 MiB frame.
        // DeflateStream's fastest encoder can expand noise by >5% on some
        // runtimes. Leave enough slack for the codec and the entity rows.
        NativeGrid.Extra = new byte[limit - 768 * 1024];
        new Random(505).NextBytes(NativeGrid.Extra);
        var first = source.Write();
        Check(first.Length > 7 * 1024 * 1024 && first.Length <= limit && BitConverter.ToInt32(first) < 0, "large keyframe");
        live.Read(0, Unpack(Pack(source, first, false), false));
        live.Match(source);
        byte[] large = NativeGrid.Extra;
        NativeGrid.Extra = Array.Empty<byte>();
        source[23040].Skin++;
        source.Add(9);
        live.Read(1, source.Write());
        bool serial = Environment.GetEnvironmentVariable("TABMP_PROBE_MODEL_SERIAL") == "1";
        Check(serial ? TilePhase.Calls == 0 : TilePhase.Calls > 0, "capture scheduling mode");
        live.Match(source);

        NativeGrid.Extra = large;
        var checkpoint = Pack(source, source.Checkpoint(), true);
        Reject(() => Unpack(checkpoint, false), "oversized incremental");
        var returning = new Scene(false, 2304);
        returning.Read(1, Unpack(checkpoint, true), returning:true);
        returning.Match(source);
        int before = NativeGrid.Publications;
        Reject(() => source.Write(), "oversized delta");
        NativeGrid.Extra = new byte[limit + 65536];
        new Random(506).NextBytes(NativeGrid.Extra);
        Reject(() => new Scene(true).Write(), "oversized keyframe");
        Check(NativeGrid.Publications == before, "published over-budget frame");
        NativeGrid.Extra = Array.Empty<byte>();
    }

    static void DistributedLookups()
    {
        var source = new Scene(true, 480);
        var live = new Scene(false, 480);
        live.Read(0, source.Write());
        live.World.CheckDisplayed();
        live.World.CheckDisplayed(slice: true); // 10,20
        source.Remove(10);
        source.Add(7);
        source.Remove(20);
        live.Read(1, source.Write());
        var before = live[30].Position;
        live[30].Position = PointF.Empty;
        Reject(() => live.World.CheckDisplayed(slice: true), "missed shifted actor");
        live[30].Position = before;
        live.World.CheckDisplayed(slice: true); // 30,40
        live[4800].Position = PointF.Empty;
        for (int i = 0; i < 237; i++) live.World.CheckDisplayed(slice: true);
        Reject(() => live.World.CheckDisplayed(slice: true), "missed last actor");
        live[4800].Position = source[4800].Position;
        live.World.CheckDisplayed(slice: true);
        live[7].Position = PointF.Empty;
        Reject(() => live.World.CheckDisplayed(slice: true), "missed wrapped actor");
        live[7].Position = source[7].Position;
        live.Match(source);
    }

    static void Corruption()
    {
        var source = new Scene(true);
        var first = source.Write();
        var wire = Pack(source, first, false);
        wire[^1] ^= 1;
        Reject(() => Unpack(wire, false), "CRC mismatch");
        Reject(() => new Scene().Read(0, first[..^1]), "truncation");
        Reject(() => new Scene().Read(0, first.Append((byte)1).ToArray()), "trailing bytes");
        Reject(() => new Scene().Read(0, BitConverter.GetBytes(int.MinValue)), "oversized expansion");
        Reject(() => new Scene().Read(0, BitConverter.GetBytes(1)), "unknown version");
        Reject(() => new Scene().Read(0, new byte[NativePacket.MaxCheckpointBytes+1]), "oversized input");
        var badClock = first.ToArray();
        BitConverter.GetBytes(double.NaN).CopyTo(badClock, 4);
        Reject(() => new Scene().Read(0, badClock), "clock");
        const int rowStart = 4 + 8 + 8 + 8 + 4;
        var badRows = first.ToArray();
        badRows[rowStart + 28] ^= 1; // entity hash in ViewDelta
        Reject(() => new Scene().Read(0, badRows), "bad rows");
        var missingAppearance = first.ToArray();
        int warnings = rowStart + BitConverter.ToInt32(first, rowStart - 4) + 8 + 8 + 4 + 1;
        var wrongWarning = first.ToArray();
        wrongWarning[warnings] ^= 1;
        Reject(() => new Scene().Read(0, wrongWarning), "warning from another tick");
        int changes = warnings + sizeof(long);
        missingAppearance[changes] = 0;
        Reject(() => new Scene().Read(0, missingAppearance), "missing initial appearance");
        var live = new Scene();
        PhysicsStep.Pending = true;
        Reject(() => live.Read(0, first), "pending physics");
        PhysicsStep.Pending = false;
        SimContext.InSim = true;
        Reject(() => live.Read(0, first), "simulation");
        SimContext.InSim = false;
        live.Read(0, first);
        Reject(() => live.Read(0, first), "repeat");
        Reject(() => live.Read(2, first), "gap");
        Driver.TicksRun++;
        Reject(() => live.World.CheckDisplayed(), "local ticks");
        Driver.TicksRun--;
        DXPhysicWorld.Iteration++;
        Reject(() => live.World.CheckDisplayed(), "local physics");
        DXPhysicWorld.Iteration--;
        source.Add(2);
        var next = source.Write();
        DXProject.Current.EntityTemplates.Remove(1);
        Reject(() => live.Read(1, next), "absent local template");
        Check(live.World.PublishedTick == 0, "published failed frame");
    }

    static void PrefetchedFrames()
    {
        MusicCue CueAt(int t) => t < 10 ? MusicCue.Countdown3 : t < 20 ? MusicCue.Battle3 : MusicCue.End3;
        var source = new Scene(true);
        var live = new Scene();
        var push = live.World.StartPrefetch();
        Check(!live.World.DecodeReady(0, false), "empty lookahead");
        var packets = new List<byte[]>();
        var checkpoint = Array.Empty<byte>();
        NativeGrid.Extra = new byte[160 * 1024];
        int previous = Mayors.Restored;
        Mayors.RoundForCheckpoint = 15;
        Mayors.RoomRound = 1;
        for (int i = 0; i < 36; i++)
        {
            source[10].Position = new PointF(10 + i, 1 + i);
            if (i == 5) source.Add(7);
            if (i == 11) source.Remove(20);
            NativeGrid.Extra[0] = (byte)i;
            NativeScore.Observe(CueAt(i));
            var frame = source.Write().Append((byte)0xd0).ToArray();
            packets.Add(frame);
            if (i == 13) checkpoint = source.Checkpoint();
            push(i, frame, frame.Length - 1, false);
        }
        NativeScore.Reset();
        void Ready(Scene s, bool catchUp)
        {
            for (int tries = 0; tries < 100; tries++)
                if (s.World.DecodeReady(25, catchUp)) return;
            throw new Exception("native decode stalled");
        }
        void Apply(Scene s, int t, bool more = false, bool direct = false)
        {
            if (direct)
            {
                Check(!s.World.DecodeReady(0, false), "background stole the next catch-up packet");
                Check(s.World.DecodeReady(0, true), "desktop lost a catch-up step");
            }
            else Ready(s, false);
            s.Use();
            // The reader has moved on and may already be holding a much
            // larger compressed delta. The visible array must still be valid.
            if (t > 0) s.World.CheckDisplayed();
            NativeGrid.Extra[0] = (byte)t;
            var frame = packets[t];
            s.Read(t, frame, worldBytes:frame.Length - 1, more:more);
            Check(s[10].Position == new PointF(10 + t, 1 + t), "wrong prefetched position");
            Check(s.World.Score == CueAt(t), "wrong prefetched music");
        }
        Ready(live, false);
        Check(live.World.PublishedTick == -1, "worker advanced display");
        Check(live.World.Score == MusicCue.Ambient, "worker advanced music");
        Reject(() => live.Read(0, packets[0].ToArray(), worldBytes:packets[0].Length - 1), "wrong packet");
        Reject(() => live.Read(0, packets[0]), "receipt treated as world");
        // 10 draws per second consuming a 30 TPS backlog. Do not wait
        // between steps. Alternate exhausting the batch and ending early.
        for (int i = 0; i < packets.Count; i += 3)
        {
            Apply(live, i, more:true);
            Apply(live, i + 1, more:true, direct:true);
            Apply(live, i + 2, more:i % 6 == 0, direct:true);
            live.World.EndDecodeBatch();
        }
        Check(live.World.Summary.Contains("prefetched=12 inline=24 "), "inaccurate catch-up sample");
        live.Match(source);
        live.World.StopPrefetch();
        live.World.StopPrefetch();
        push(36, packets[0], 1, false);
        Check(!live.World.DecodeReady(0, false), "late packet after shutdown");

        var returning = new Scene();
        push = returning.World.StartPrefetch();
        push(13, checkpoint, checkpoint.Length, true);
        for (int i = 14; i < packets.Count; i++) push(i, packets[i], packets[i].Length - 1, false);
        Ready(returning, false);
        Check(Mayors.Restored == previous, "worker restored the vote");
        NativeGrid.Extra[0] = 13;
        returning.Read(13, checkpoint, returning:true);
        Check(Mayors.Restored == 14, "missing checkpoint vote");
        Check(returning.World.Score == CueAt(13), "missing prefetched battle");
        for (int i = 14; i < packets.Count; i++) Apply(returning, i);
        returning.Match(source);
        returning.World.StopPrefetch();
        var bad = new Scene();
        push = bad.World.StartPrefetch();
        push(0, packets[0], 4, false);
        push(1, packets[1], packets[1].Length - 1, false);
        Reject(() => Ready(bad, false), "truncated prefetch");
        Reject(() => Ready(bad, true), "continuation after decode error");
        Check(bad.World.PublishedTick == -1, "acknowledged malformed prefetch");
        bad.World.StopPrefetch();
        var abandoned = new Scene();
        push = abandoned.World.StartPrefetch();
        push(0, packets[0], packets[0].Length - 1, false);
        Ready(abandoned, false);
        abandoned.World.StopPrefetch();
        Check(!abandoned.World.DecodeReady(0, false), "unconsumed lookahead after shutdown");
        NativeGrid.Extra = Array.Empty<byte>();
        Mayors.Restored = previous;
    }

    static void PersistentInfections()
    {
        var source = new Scene(true);
        var client = new Scene();
        NativeVisual.InfectionDraws = 0;
        var opening = source.Write();
        client.Read(0, opening);
        void Next()
        {
            var packet = source.Write();
            client.Read(source.World.PublishedTick, packet);
            client.World.Draw(false);
        }
        source[20].Skin = -217;
        Next();
        Next(); // no appearance delta, still needs a smoke lifetime
        Check(NativeVisual.InfectionDraws == 2, "missed persistent infection");
        var other = new Scene();
        other.Read(0, opening);
        other.World.Draw(false);
        Check(NativeVisual.InfectionDraws == 2, "stale infection in a different room");
        source[20].Skin = 0;
        Next();
        source[20].Skin = -217;
        Next();
        source.Remove(20);
        Next();
        Check(NativeVisual.InfectionDraws == 3, "stale or lost infection after cure or retirement");
    }

    static void StableRoster()
    {
        var source = new Scene(true);
        var live = new Scene();
        var table = typeof(NativeWorld).GetField("active", BindingFlags.NonPublic | BindingFlags.Instance);
        var initialSource = table.GetValue(source.World);
        void Next()
        {
            var packet = source.Write();
            live.Read(source.World.PublishedTick, packet, smooth:true);
            live.Match(source);
        }
        Next();
        var initial = table.GetValue(live.World);
        Check(ReferenceEquals(initialSource, table.GetValue(source.World)), "opening roster rebuilt");
        live[10].Position = PointF.Empty; // repair a local edit with no wire change
        Next();
        Check(ReferenceEquals(initialSource, table.GetValue(source.World)), "idle source roster rebuilt");
        Check(ReferenceEquals(initial, table.GetValue(live.World)), "idle roster rebuilt");
        Check(live.World.Summary.Contains("stableFrames=1 reusedPoses=3"), "stationary rows missed");
        source[10].Position = new PointF(4, 3);
        source[20].Order++;
        source[30].Skin++;
        Next();
        Check(ReferenceEquals(initialSource, table.GetValue(source.World)), "moving source roster rebuilt");
        Next();
        Check(ReferenceEquals(initial, table.GetValue(live.World)), "moving roster rebuilt");
        source.Remove(20);
        source.Add(25, 2);
        Next();
        var changedSource = table.GetValue(source.World);
        Check(!ReferenceEquals(initialSource, changedSource), "equal-size source roster change missed");
        Check(!ReferenceEquals(initial, table.GetValue(live.World)), "equal-size roster change missed");
        Next(); // the unchanged tower still participates in supply verification
        Check(ReferenceEquals(changedSource, table.GetValue(source.World)), "source did not resume reuse");
        source.Remove(25);
        source.Add(25);
        Next();
        Check(!ReferenceEquals(changedSource, table.GetValue(source.World)), "same-ID source type change missed");
        Check(live[25] is Soldier, "same-ID type change missed");
        Next();
        var first = new Scene(true);
        var key = first.Write();
        var quiet = first.Write();
        foreach (bool disposed in new[] { true, false })
        {
            var bad = new Scene();
            bad.Read(0, key);
            if (disposed) bad[10].Disposed = true;
            else bad[10].ID = 11;
            Reject(() => bad.Read(1, quiet), "invalid unchanged binding");
            Check(bad.World.PublishedTick == 0, "published invalid binding");
        }
        // A large backing array or receipt suffix cannot extend a short
        // declared prefix, including the extra vote field on a checkpoint.
        foreach (bool returning in new[] { false, true })
        {
            var packet = returning ? first.Checkpoint() : key;
            for (int n = 4; n < (returning ? 36 : 32); n++)
                Reject(() => new Scene().Read(returning ? 1 : 0, packet, returning:returning, worldBytes:n),
                       "truncated native header");
        }
    }

    // Compare the exact same input with serial, background and batched
    // decoding. Timings are diagnostic only, never a pass threshold.
    static void IdenticalMotionStream()
    {
        const int n = 5058, ticks = 1200;
        var source = new Scene(true, n);
        var serial = new Scene(false, n);
        var background = new Scene(false, n);
        var catchup = new Scene(false, n);
        var seats = new[] { serial, background, catchup };
        var queue = background.World.StartPrefetch();
        var burst = catchup.World.StartPrefetch();
        try
        {
            var frames = new byte[ticks][];
            for (int i = 0; i < ticks; i++)
            {
                for (int j = 1 + i % 8; j <= n; j += 8)
                    source[(ulong)j * 10].Position = new PointF((j + i) % 320, (j * 3 + i) % 129);
                if (i % 41 == 0) source[20].Skin++;
                if (i % 17 == 0) source[30].Order++;
                frames[i] = source.Write();
                queue(i, frames[i], frames[i].Length, false);
                burst(i, frames[i], frames[i].Length, false);
            }
            for (int i = 0; i < ticks; i++)
            {
                Check(background.World.DecodeReady(2000, false), "motion decode stalled");
                if (i % 2 == 0) serial.Read(i, frames[i]);
                background.Read(i, frames[i]);
                if (i % 2 != 0) serial.Read(i, frames[i]);
                Check(catchup.World.DecodeReady(i % 3 == 0 ? 2000 : 0, i % 3 != 0), "motion batch stalled");
                catchup.Read(i, frames[i], more:i % 3 != 2 || i % 6 == 2);
                if (i % 3 == 2) catchup.World.EndDecodeBatch();
                foreach (var seat in seats)
                {
                    seat.Use();
                    seat.World.CheckDisplayed();
                    Check(seat[10].Position == serial[10].Position, "motion batch moved a tick early");
                }
            }
            foreach (var seat in seats)
            {
                seat.Match(source);
                Console.WriteLine(seat.World.Summary);
            }
            Check(background.World.Summary.Contains("prefetched=1200 inline=0 "), "missing prefetched motion");
            Check(background.World.Summary.Contains("stableFrames=1199 "), "unexpected motion rebinding");
            Check(catchup.World.Summary.Contains("prefetched=400 inline=800 "), "incorrect motion batch count");
        }
        finally
        {
            background.World.StopPrefetch();
            catchup.World.StopPrefetch();
        }
    }

    // The same publisher alternates quiet stretches with equal-size swaps.
    // One client catches up in triples while another rejoins mid-stream.
    static void FiveMirrors()
    {
        const int rows = 5058, ticks = 420, resume = 209;
        var source = new Scene(true, rows);
        var seats = Enumerable.Range(0, 5).Select(_ => new Scene(false, rows)).ToArray();
        var push = seats.Select(s => s.World.StartPrefetch()).ToArray();
        var batch = new byte[3][];
        ulong current = 90;
        try
        {
            for (int t = 0; t < ticks; t++)
            {
                for (int j = 10 + t % 8; j <= rows; j += 8)
                    source[(ulong)j * 10].Position = new PointF((j + t) % 320, j % 129);
                if (t % 20 == 7)
                {
                    source.Remove(current);
                    current = current == 90 ? 95UL : 90UL;
                    source.Add(current, current == 95 ? 2UL : 1UL);
                }
                if (t % 29 == 3) source[20].Skin++;
                if (t % 13 == 0) source[30].Order++;
                var packet = batch[t % 3] = source.Write();
                var checkpoint = t == resume ? source.Checkpoint() : null;
                for (int i = 0; i < seats.Length; i++)
                {
                    bool returning = i == 3 && checkpoint != null;
                    if (returning)
                    {
                        seats[i].World.StopPrefetch();
                        seats[i] = new Scene(false, rows);
                        push[i] = seats[i].World.StartPrefetch();
                    }
                    var seat = seats[i];
                    var frame = returning ? checkpoint : packet;
                    push[i](t, frame, frame.Length, returning);
                    bool burst = i == 4;
                    if (burst && t % 3 != 2) continue;
                    int start = burst ? t - 2 : t;
                    for (int k = start; k <= t; k++)
                    {
                        Check(seat.World.DecodeReady(k == start ? 2000 : 0, k != start), "seat decode stalled");
                        if (k % 31 == i) seat[10].Position = PointF.Empty;
                        seat.Read(k, burst ? batch[k % 3] : frame, returning:returning, more:k < t);
                        Check(seat[10].Position == source[10].Position, "quiet actor drifted");
                    }
                    if (t % 15 == 14 || t == resume || t % 20 == 7) seat.Match(source);
                }
            }
            foreach (var seat in seats)
            {
                seat.Match(source);
                Console.WriteLine(seat.World.Summary);
            }
            Check(seats[4].World.Summary.Contains("prefetched=140 inline=280 "), "lost batch handoff");
            Check(seats[3].World.Summary.Contains("prefetched=211 inline=0 "), "lost return baseline");
        }
        finally
        {
            foreach (var seat in seats) seat.World.StopPrefetch();
        }
    }

    static void Main()
    {
        LifetimeAndReturn();
        MusicFramesAndReturn();
        CheckpointRetry();
        PresentationClock(false);
        PresentationClock(true);
        PacedScene();
        DesktopRecovery();
        RecoveryTraces();
        DesktopOutage();
        DeferredPickup();
        SparseCapture();
        DistributedLookups();
        SharedWireFrames();
        CompactDeltas();
        CompressedFrames();
        CompressedBurst();
        AllocationBudget();
        LargeFrames();
        PrefetchedFrames();
        StableRoster();
        PersistentInfections();
        IdenticalMotionStream();
        FiveMirrors();
        Corruption();
        Console.WriteLine("NativeWorld publisher, mirror, checkpoint and rejection cases passed");
    }
}
'''
