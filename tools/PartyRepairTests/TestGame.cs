// Stand-ins for the proprietary engine, session UI and network. The real locksteps, repair protocol,
// per-entity diff, correction framing and level serializer are linked by the project.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using TABMP.Net;

namespace TABMP.Net
{
	internal sealed class Peer
	{
		internal readonly ConcurrentQueue<byte[]> Sent = new();
		internal readonly ConcurrentQueue<byte[]> RecoveryMessages = new();
		internal readonly ConcurrentQueue<byte[]> QuickMessages = new();
		internal readonly ConcurrentQueue<string> Resyncs = new();
		internal bool Connected = true;
		internal byte[] LastFrame;
		internal void SendFrame(byte[] frame) => LastFrame = frame;
		public void Send(MsgType type, Action<BinaryWriter> write)
		{
			using var bytes = new MemoryStream();
			using var writer = new BinaryWriter(bytes);
			write(writer);
			Send(type, bytes.ToArray());
		}
		public void Send(MsgType type, byte[] data)
		{
			if (type == MsgType.DesyncDump) Sent.Enqueue(data);
			if (type == MsgType.CatchUp) RecoveryMessages.Enqueue(data);
			if (type == MsgType.QuickRepair) QuickMessages.Enqueue(data);
			if (type == MsgType.Resync)
			{
				using var reader = new BinaryReader(new MemoryStream(data));
				Resyncs.Enqueue(reader.ReadString());
			}
		}
	}
}

namespace TABMP.Sim
{
	using DXVision;
	internal sealed class Colony
	{
		// Keep a real field for the full level serializer and expose its direct getter for quick repair.
		public int Wood = 100;
		public int Lumber => Wood;
		public int Doubled => 2 * Wood;
	}
	internal sealed class World
	{
		public static World Active;
		internal static string SaveFolder;
		public readonly Colony Colony = new();
		public readonly Life Life = new();
		public readonly Commandable Orders = new();
		public int UnitType = 99;
		public ulong Grid;
		public bool Extended, IgnoreOrders, Oversized;
		public ulong Position = 42;
		public ulong OtherState;
		public bool Missing, IgnorePatch;
		public int Dumps, Applied, PathResets, SnapshotCaptures, SnapshotApplies;
		public bool ExtraOnSnapshot;
		public long Rebuild = -1;
	}

	internal static class Checksum
	{
		internal static int HashedGlobals = 3;
		internal static string[] GlobalNames = { "NextId", "Lumber", "Doubled" };
		public static void Clear() {}
		internal static int[,] Activity(object level) => null;
		internal struct Row { internal ulong Id; internal uint X, Y; internal int Type; }
		internal class Snapshot
		{
			internal ulong Hash, EntityHash;
			internal long[] Globals;
			internal Row[] Rows;
			internal Row[] Buf => Rows;
			internal int Count => Rows.Length;
		}
		internal static Snapshot Get(long tick) => Take(tick);
		internal static Snapshot Take(long tick)
		{
			var w = World.Active;
			return new Snapshot {
				Globals = new long[] { SimContext.NextId, w.Colony.Lumber, w.Colony.Doubled },
				EntityHash = w.Position + (w.Missing ? 123UL : 0),
				Hash = w.Position + ((ulong)(w.Colony.Wood - 100) << 32) + w.OtherState + (w.Missing ? 123UL : 0),
				Rows = new[] { new Row { Id = w.Missing ? 3UL : 1UL, Type = w.UnitType, X = BitConverter.SingleToUInt32Bits(w.Position), Y = 0 } }
			};
		}
	}
	internal static class StateDump
	{
		internal static Dictionary<ulong,string> Take()
		{
			World.Active.Dumps++;
			return new() { [World.Active.Missing ? 3UL : 1UL] = World.Active.Position.ToString(), [2] = "fixed" };
		}
		internal static byte[] Pack(Dictionary<ulong,string> dump) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(dump);
		internal static Dictionary<ulong,string> Unpack(byte[] data) => System.Text.Json.JsonSerializer.Deserialize<Dictionary<ulong,string>>(data);
	}
	internal static class DeepState
	{
		public static void Write(BinaryWriter writer, object value) => writer.Write(Bytes(value));
		public static byte[] Bytes(object value) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value);
	}
	internal static class StateSync
	{
		internal static bool IsPlain(Type type) => type == typeof(System.Drawing.Point);
		private static byte[] Unit(bool full)
		{
			var w = World.Active;
			using var b = new MemoryStream();
			using var writer = new BinaryWriter(b);
			writer.Write(w.Position);
			writer.Write(w.Life.int_0);
			writer.Write(w.Orders.zxcommand_0);
			writer.Write(w.Orders.zxcommandTarget_0);
			writer.Write(w.Orders.OrdersQueued.Count);
			foreach (var order in w.Orders.OrdersQueued) writer.Write(order);
			if (full) writer.Write(w.OtherState);
			return b.ToArray();
		}
		internal static byte[] Capture()
		{
			World.Active.SnapshotCaptures++;
			if (World.Active.Oversized) return new byte[13 * 1024 * 1024];
			if (World.Active.Extended) return Unit(true);
			return BitConverter.GetBytes(World.Active.Position)
				.Concat(BitConverter.GetBytes(World.Active.OtherState)).ToArray();
		}
		internal static byte[] Capture(HashSet<ulong> ids, Func<bool> expired = null)
		{
			if (expired?.Invoke() == true) throw new TimeoutException();
			if (ids == null) return Capture();
			if (ids.Count == 0) return Array.Empty<byte>();
			if (!ids.SetEquals(new ulong[] { 1 })) throw new Exception("Patch includes unchanged units");
			return World.Active.Extended ? Unit(false) : BitConverter.GetBytes(World.Active.Position);
		}
		internal static string Apply(byte[] data, bool complete, out int missing, out int extra)
		{
			if (World.Active.Extended)
			{
				var w = World.Active;
				missing = 0;
				extra = complete && w.ExtraOnSnapshot ? 1 : 0;
				w.Applied++;
				if (complete) w.SnapshotApplies++;
				if (data.Length == 0 || w.IgnorePatch) return "unchanged";
				using var r = new BinaryReader(new MemoryStream(data));
				w.Position = r.ReadUInt64();
				w.Life.int_0 = r.ReadInt32();
				int command = r.ReadInt32();
				if (!w.IgnoreOrders || complete) w.Orders.zxcommand_0 = command;
				w.Orders.zxcommandTarget_0 = r.ReadInt32();
				w.Orders.OrdersQueued.Clear();
				int size = r.ReadInt32();
				for (int i = 0; i < size; i++) w.Orders.OrdersQueued.Add(r.ReadInt32());
				if (complete) w.OtherState = r.ReadUInt64();
				return "applied";
			}
			if (complete)
			{
				if (data.Length != 16) throw new Exception("Incomplete snapshot");
				World.Active.SnapshotApplies++;
			}
			World.Active.Applied++;
			missing = 0;
			extra = complete && World.Active.ExtraOnSnapshot ? 1 : 0;
			if (data.Length > 0 && !World.Active.IgnorePatch) World.Active.Position = BitConverter.ToUInt64(data);
			if (data.Length == 16 && !World.Active.IgnorePatch) World.Active.OtherState = BitConverter.ToUInt64(data, 8);
			return "applied";
		}
	}
	internal static class GridSync
	{
		public static ulong Hash() => World.Active.Grid;
		public static ulong ResourceHash() => 0;
		public static byte[] Capture() => BitConverter.GetBytes(World.Active.Grid);
		public static string CompareAndApply(byte[] grid, bool apply)
		{
			if (apply && grid.Length == 8) World.Active.Grid = BitConverter.ToUInt64(grid);
			return "same";
		}
	}
	public static partial class Paths
	{
		private static readonly LinkedList<DXWorldGrid.PathFindingRequest> _cache = new();
		public static int Pending;
		public static int ClearCache() => ++World.Active.PathResets;
		public static void Clear() => _cache.Clear();
	}
	internal static class LevelStats { public static void End() {} }
	internal static class TraceDump { public static void Close() {} }
	internal static class DrawTrace { public static void Close() {} }
	internal static class Deferred { public static int Count; public static void Clear() {} }
	internal static class PhysicsRebuild
	{
		public struct StaticRect {}
		public static bool Busy;
		public static bool HasPendingActions() => Busy;
		public static List<StaticRect> StaticWalls() => new();
		public static void ReconcileWalls(List<StaticRect> walls) {}
	}
	internal static class PhysicsStep { public static bool Pending; }
	public static partial class Driver
	{
		internal static long DeferredRanFor, TicksRun, _physicsDoneFor = -1;
		internal static int _physicsBeforeStage;
		internal static double _baseGameTime;
		public static bool InTick => false;
		public static void SettlePhysics() {}
		public static long RebuildPhysicsAt { set => World.Active.Rebuild = value; }
	}
	internal static class SimContext
	{
		public static bool IsPrivate(ulong id) => false;
		public static long NextId { get; set; }
		internal static long Tick;
		public static bool Active, DeterministicLoad;
	}
}

namespace DXVision
{
	internal enum DXBodyType { Static = 1 }
	internal static class DXPhysicWorld { public static double LastGameTimeUpdatePhysics; }
	internal class DXWorldGrid
	{
		internal sealed class PathFindingRequest(int cellSize, System.Drawing.Point from, System.Drawing.Point to,
			uint mask, bool near, object callback, object owner, int? max, bool cache)
		{
			public int CellSize = cellSize;
			public System.Drawing.Point Origin = from, Destiny = to;
			public uint Mask = mask;
			public object UserData = owner, OnPathFound = callback;
			public List<System.Drawing.Point> Path;
		}
	}
	internal class DXGame
	{
		public double GameTime;
		public static double LastGameTimeIAUpdate;
		public long IAIteration;
		public int IAIterationInt;
		public bool Paused { get; set; }
		public static DXGame Current { get; } = new();
		public DXEntity GetEntityByID(ulong id) => new() { ID = id };
	}
	internal class DXPhysicBody
	{
		public IntPtr Handle => IntPtr.Zero;
		public void TeleportTo(System.Drawing.PointF p) {}
	}
	internal class Life
	{
		public int int_0 = 100, int_1, int_2, int_3;
	}
	internal class Commandable
	{
		public int zxcommand_0 = 2, zxcommandTarget_0 = 3;
		public List<int> OrdersQueued { get; } = new() { 5 };
	}
	internal class DXEntity
	{
		public bool Disposed => false;
		public ulong ID;
		public List<object> Components => new() { TABMP.Sim.World.Active.Life, TABMP.Sim.World.Active.Orders };
		public DXBodyType PhysicalType => 0;
		public DXPhysicBody Body => null;
		public System.Drawing.PointF Position
		{
			get => new(TABMP.Sim.World.Active.Position, 0);
			set => TABMP.Sim.World.Active.Position = (ulong)value.X;
		}
	}
}

namespace TABMP.Game
{
	using DXVision;
	internal static class Engine
	{
		public static MethodInfo WaitForGameLogic => typeof(Engine).GetMethod(nameof(Wait));
		public static void Wait() {}
		public static Task TaskLogic(DXGame game) => null;
		public static DXEntity[] Entities(DXGame game) => Array.Empty<DXEntity>();
	}
	internal static class G
	{
		public static Type T(string name) => name switch {
			"ZX.Components.CLife" => typeof(Life), "ZX.Components.CCommandable" => typeof(Commandable), _ => null
		};
		public static PropertyInfo P(string name, string prop) => T(name).GetProperty(prop);
		public static FieldInfo F(string key) => T(key.Split("::")[0])?.GetField(key.Split("::")[1]);
		public static MethodInfo M(string key) => key == "Class39::method_25" ? typeof(G).GetMethod(nameof(Save)) : null;
		public static void Save(string name, object callback, bool window, bool sync)
		{
			File.WriteAllText(Path.Combine(Sim.World.SaveFolder, name + ".zxsav"), name);
			File.WriteAllText(Path.Combine(Sim.World.SaveFolder, name + ".zxcheck"), "check");
		}
		public static string NeutralTypeName(Type t) => t.Name;
		public static string NeutralFieldName(FieldInfo f) => f.Name;
		public static string ReadableFieldName(string name, string field) => field;
	}
	internal static class Hud
	{
		public static Type ZXEntityType => typeof(DXEntity);
		public static object LevelState() => TABMP.Sim.World.Active.Colony;
	}
}

namespace TABMP.MP
{
	internal static class Ownership { public static bool On; public static int Enter(int id) => 0; public static void Restore(int id) {} }
	internal static class Colonies
	{
		public static bool On => false;
		public static int Players => 1;
		public static object StateOf(int i) => null;
		public static IEnumerable<(string name, object value, FieldInfo f)> PlayerValues(int i) => Array.Empty<(string, object, FieldInfo)>();
	}
	internal static class EndGame { public static bool Active => false; public static void Reset() {} }
	internal static class Fallen { public static void Reset() {} }
	internal static class Mayors
	{
		internal static bool CanCheckpoint = true;
		internal static int RoundForCheckpoint;
		internal static void RestoreRound(int round) => RoundForCheckpoint = round;
		public static void Reset() => RoundForCheckpoint = 0;
	}
	internal static class Ghosts { public static void Reset() {} }
	internal static class SeamlessReload { public static bool Armed; }
	internal static class SaveFilter { public static bool Enforce; }
	internal static class Log
	{
		public static void Info(string text) {}
		public static void Warn(string text) {}
		public static void Error(string text, Exception e) => throw new Exception(text, e);
	}

	public sealed partial class Session
	{
		private sealed class PartyPeer
		{
			public Peer P = new();
			public int Slot;
			public string Label => Slot.ToString();
			public string DisplayLabel => Label;
			public bool Welcomed = true, InGame = true, CanRepairParty = true, CanRepairLevel = true;
			public bool CanCatchUp = true, CanQuickRepair, CanMemoryRepair;
			public ProbeHistory Probes;
			public Dictionary<long, ulong> Hashes = new();
			public long Compared, FirstDesync = -1;
		}

		private readonly List<PartyPeer> _pp = new();
		private IEnumerable<PartyPeer> InGame => _pp.Where(p => p.InGame && p.P.Connected);
		private readonly Peer _peer = new();
		private (bool Repair, bool AutoResync, bool RepairNeighbours, bool BackgroundCatchUp, int ChecksumInterval, bool RollingCheckpoints, bool TestCheckpoint, bool NoQuickRepair, bool MemoryRepair, bool TestMemoryRetry)
			Cfg = (true, true, false, false, 1, false, false, false, false, false);
		private static string SaveDir() => Sim.World.SaveFolder;
		private ulong _cSeed = 17;
		private int _cDelay, _loadRetries, Me, _loads;
		private long _cNextId;
		private bool MixedBuilds, _expectingLoad, _levelShownPending, ApplyingRemotePause;
		private string Status, _recDir = ".", _pendingLoad, _waitIntroFor;
		private double _loadRequestedAt;
		private IDisposable _w;
		private readonly string[] StartFiles = Array.Empty<string>();
		private readonly Dictionary<long,ulong> _theirHashes = new();
		private void SetLocalPaused(bool paused) {}
		private void StartReplayLoad() { _loads++; State = SessionState.Loading; }
		private void BeginLockstep(ulong seed, long nextId, int delay, bool paused, bool replay, CatchUpReplay recovering)
		{
			Lock = recovering;
			State = SessionState.Running;
		}
		private void CoopAbort(string reason) { ClearBackground(); Lock = null; State = SessionState.Idle; }
		private readonly Dictionary<long,ulong> _myHashes = new();
		private readonly Stopwatch _resyncClock = new();
		private const byte DumpSnap = 1, DumpDeep = 2;
		private int _reportSlot, Resyncs;
		private string _lastResync;
		private bool _reportDone { get; set; }
		private long _dumpTick, _myDeepTick, _theirDeepTick, _compareFrom, CoopFirstDesync = -1, CoopCompared;
		private double Now = 1000, _resyncAt;
		private string ResyncT => "";
		private Dictionary<ulong,string> _myDeep;
		private byte[] _theirDeep;
		private ILockstep Lock;
		private SessionState State = SessionState.Running;
		private bool Party => Lock is LockstepN || Lock is CatchUpReplay;
		private bool HostMode;
		private bool IsClient => !HostMode;
		private bool InLevel() => true;
		private bool _resync;
		private long _savedAt;
		private void End(string why)
		{
			_lastResync = why;
			ClearBackground();
			RepairReset();
			State = SessionState.Idle;
		}
		private void StartRecordingSave()
		{
			if (!_resync) throw new Exception("Not a resync");
			_savedAt = Lock.NextTick;
			State = SessionState.Saving;
		}
		private void PartyDesyncDetected(PartyPeer p, long tick) => _reportSlot = p.Slot;
		private void CoopNote(string text) {}
		private void ShowNotice(string text, int time, string zh = null) {}
		private void QuietAutoDelay() {}
		private void WriteReport(Dictionary<ulong, string> otherFields = null) {}
		private void DesyncReset() {}
		private void OnDesyncMaterial(byte kind, long tick, byte[] data) {}
		private void SendCommit(long tick, List<NetCommand> commands) {}
		private void SendDump(byte kind, long tick, byte[] data) => _peer.Send(MsgType.DesyncDump, w =>
		{
			w.Write(kind); w.Write(tick); w.Write(data.Length); w.Write(data);
		});
	}
}
