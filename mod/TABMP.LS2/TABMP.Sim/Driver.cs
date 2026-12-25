using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.MP;
using TABMP.Net;

namespace TABMP.Sim;

/// <summary>
/// The lockstep driver: replaces the engine's per-frame game logic with fixed 33.3 ms ticks. Every frame
/// (<see cref="OnFrame"/>) it runs the ticks that are due - but only when the lockstep has every player's commands for
/// that tick. A tick (<see cref="RunTickBody"/>) does exactly what the engine's frame logic did, in a fixed order, on
/// game time derived from the tick number: physics steps, systems' start updates, every entity's update (shared units
/// in id order, or by map tiles in the multi-core simulation), sprite steps, systems' finish updates, path finding,
/// then the state checksum. Because the order, the time and every random number are fixed, every PC computes the
/// same state.
/// </summary>
public static partial class Driver
{
	/// <summary>30 ticks per second of game time.</summary>
	public const double TickMs = 33.333333333333336;

	/// <summary>The engine steps physics every 83.3 ms of game time (12 per second): every 2.5 ticks.</summary>
	public const double PhysicsMs = 83.33333333333333;

	/// <summary>The game time at tick 0; tick n runs at base + n x TickMs.</summary>
	private static double _baseGameTime;

	private static readonly Stopwatch _wall = Stopwatch.StartNew();

	/// <summary>Wall time of the last tick start (the smooth drawing interpolates from it).</summary>
	public static double VisualWallMs;

	/// <summary>Pacing: wall time of the anchor and ticks run since, so ticks run at 30 per second of wall time.</summary>
	private static double _accumulatorStart = -1.0;

	private static long _ticksSinceAnchor;

	/// <summary>Timing statistics (logged by Diag every 10 s).</summary>
	public static long TicksRun;

	public static double LastTickMs;

	public static double AvgTickMs;

	public static double MaxTickMs;

	public static double LockWaitMs;

	public static double TickMsSum;

	public static double ChecksumMsSum;

	public static long TicksTimed;

	public static int LastEntityCount;

	/// <summary>The last frame couldn't run its tick because the other player's commands hadn't arrived.</summary>
	public static bool Stalled;

	/// <summary>The tick whose deferred work last ran (the session checks it before taking state between ticks).</summary>
	public static long DeferredRanFor = -1L;

	/// <summary>0.12.4: after a repair both games rebuild the physics space at this tick (as at tick 0), so the
	/// repaired bodies' native order and contacts are the same on both.</summary>
	/// <summary>0.12.4: a tick at which the physics space is rebuilt in canonical order (both PCs, after a repair).</summary>
	public static long RebuildPhysicsAt = -1L;

	public static long StallFrames;

	private static long _frameNo;

	/// <summary>--fields-active: each entity's last position, to find the ones that moved.</summary>
	private static readonly Dictionary<ulong, PointF> _lastPos = new Dictionary<ulong, PointF>();

	private static volatile bool _detail;

	/// <summary>Trace hashes computed in the tick task, handed to the session on the main thread.</summary>
	private static readonly ConcurrentQueue<(long, ulong)> _traceOut = new ConcurrentQueue<(long, ulong)>();

	/// <summary>This tick's shared units (ZXEntity, not private): the ones whose updates must be deterministic.</summary>
	private static readonly List<DXEntity> _shared = new List<DXEntity>();

	private static readonly Comparison<DXEntity> _byId = (DXEntity a, DXEntity b) => a.ID.CompareTo(b.ID);

	private static readonly Dictionary<Type, string> _sysNames = new Dictionary<Type, string>();

	/// <summary>A tick task is running.</summary>
	public static volatile bool InTick;

	/// <summary>Test update orders (--update-order): 0 = by id, 1 = reverse, 2 = shuffled per tick, 3 = tiles.</summary>
	private static int[] _perm = new int[0];

	private static int _orderMode = -1;

	private static ulong _orderSeed;

	/// <summary>
	/// The multi-core simulation's tiles: the map is cut into TileCells x TileCells-cell tiles, coloured in a TileK x TileK
	/// pattern. Tiles of one colour are at least (TileK-1) tiles apart, so units in them can't affect each other within a
	/// tick and they can update in parallel; the colours run one after another.
	/// </summary>
	public static int TileCells = 16;

	public static int TileK = 3;

	private static bool _tileRev;

	public static int TilesUsed;

	public static int TileMax;

	private static int[] _tileOf = new int[0];

	private static DXEntity[] _tileEnts = new DXEntity[0];

	private static readonly int[] _tileCount = new int[4096];

	private static readonly int[] _tileFill = new int[4096];

	private static TilePhase.Tile[][] _colourTiles = new TilePhase.Tile[0][];

	private static int[] _colourCount = new int[0];

	private static TilePhase.Tile[] _allTiles = new TilePhase.Tile[0];

	private static int _allCount;

	private static int[] _runOrder = new int[0];

	/// <summary>The 2 x 2 grouping used for the "near" passes (sprite steps, interpolation), which touch only the unit itself.</summary>
	private static readonly TilePhase.Tile[][] _groupTiles = new TilePhase.Tile[4][]
	{
		new TilePhase.Tile[0],
		new TilePhase.Tile[0],
		new TilePhase.Tile[0],
		new TilePhase.Tile[0]
	};

	private static readonly int[] _groupCount = new int[4];

	private static readonly TilePhase.Tile[] _keyTile = new TilePhase.Tile[4096];

	private static int _tilesEnts;

	private static long _tilesTick = -1L;

	private static readonly Action<DXEntity> _tileUpdate = delegate(DXEntity e)
	{
		// mc14: while an entity updates, its owner acts (what it makes is theirs)
		int saved = (Ownership.On ? Ownership.EnterEntity(e) : 0);
		try
		{
			Engine.EntityUpdate(e);
		}
		catch (Exception e2)
		{
			if (TicksRun % 300 == 0L)
			{
				Log.Error("Entity update " + e.GetType().Name, e2);
			}
		}
		finally
		{
			if (Ownership.On)
			{
				Ownership.Restore(saved);
			}
		}
	};

	private static readonly Action<DXEntity> _tileInterp = InterpolateOne;

	private static readonly Comparer<DXEntity> _byIdCmp = Comparer<DXEntity>.Create((DXEntity a, DXEntity b) => a.ID.CompareTo(b.ID));

	// Within a tile, units update in id order.
	private static readonly Action<int> _sortTile = delegate(int i)
	{
		TilePhase.Tile tile = _allTiles[i];
		if (tile.Count > 1)
		{
			// 0.18.0: the units mostly arrive in id order already (the list keeps the canonical id order and new units get
			// higher ids): check first, and only sort a tile that isn't. Same result (ids are unique).
			DXEntity[] a = _tileEnts;
			int start = tile.Start;
			int end = start + tile.Count;
			ulong prev = a[start].ID;
			int k = start + 1;
			while (k < end)
			{
				ulong id = a[k].ID;
				if (id < prev)
				{
					break;
				}
				prev = id;
				k++;
			}
			if (k < end)
			{
				Array.Sort(a, start, tile.Count, _byIdCmp);
			}
		}
	};

	/// <summary>The entity list is classified in chunks of 2048 on worker threads: shared units vs local entities.</summary>
	private const int Chunk = 2048;

	private static DXEntity[][] _chunkShared = new DXEntity[0][];

	private static DXEntity[][] _chunkLocal = new DXEntity[0][];

	private static int[] _chunkSharedN = new int[0];

	private static int[] _chunkLocalN = new int[0];

	private static List<DXEntity> _classifyList;

	private static int _classifyCount;

	// Plain local entities are done here at once; the others are updated afterwards, on the tick thread.
	private static readonly Action<int> _classify = delegate(int ci)
	{
		int num = ci * 2048;
		int num2 = Math.Min(_classifyCount, num + 2048);
		DXEntity[] array = _chunkShared[ci] ?? (_chunkShared[ci] = new DXEntity[2048]);
		DXEntity[] array2 = _chunkLocal[ci] ?? (_chunkLocal[ci] = new DXEntity[2048]);
		int num3 = 0;
		int num4 = 0;
		List<DXEntity> classifyList = _classifyList;
		for (int j = num; j < num2 && j < classifyList.Count; j++)
		{
			DXEntity dXEntity = classifyList[j];
			if (dXEntity != null && !dXEntity.Disposed && !Engine.FreeingToPool(dXEntity))
			{
				if (!SimContext.IsPrivate(dXEntity.ID) && Hud.ZXEntityType.IsInstanceOfType(dXEntity))
				{
					array[num3++] = dXEntity;
				}
				else if (!Engine.TryPlainUpdate(dXEntity))
				{
					array2[num4++] = dXEntity;
				}
			}
		}
		_chunkSharedN[ci] = num3;
		_chunkLocalN[ci] = num4;
	};

	public static double WallMs => _wall.Elapsed.TotalMilliseconds;

	private static int ThreadsWanted
	{
		get
		{
			if (Config.Current.Parallel <= 0)
			{
				return Config.AutoThreads;
			}
			return Config.Current.Parallel;
		}
	}

	/// <summary>
	/// 0.14.0 (cross-play): the Steam engine's DXBehaviour&lt;T&gt; static constructor draws one number from the engine's
	/// global random (GOG's doesn't). It normally runs while the level loads; running it here, before the simulation
	/// starts, makes sure it can never run inside a tick, where that draw would come from the shared stream on Steam only.
	/// </summary>
	private static void InitBehaviourType()
	{
		try
		{
			Type t = typeof(DXBehaviour<>).MakeGenericType(G.T("ZX.Behaviours.BData"));
			System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(t.TypeHandle);
		}
		catch (Exception e)
		{
			Log.Warn("Behaviour type initialisation: " + e.Message);
		}
	}

	/// <summary>
	/// 0.14.1 (cross-play diagnostics): behaviour-tree nodes are numbered in creation order (DXNode: count * 10000 +
	/// name hash) and units' AI state saves those numbers, so both builds must number them alike. Logs the count and a
	/// hash of (id, name) and writes the table to behaviour-nodes-&lt;build&gt;.txt beside the log, for comparing the two PCs.
	/// </summary>
	private static void LogBehaviourNodes()
	{
		try
		{
			var nodes = new List<KeyValuePair<uint, string>>();
			foreach (KeyValuePair<uint, DXNode> kv in DXNode.DicNodeByID)
			{
				nodes.Add(new KeyValuePair<uint, string>(kv.Key, kv.Value?.Name ?? ""));
			}
			nodes.Sort((a, b) => a.Key.CompareTo(b.Key));
			ulong h = 14695981039346656037uL;
			var sb = new System.Text.StringBuilder();
			foreach (var kv in nodes)
			{
				string line = kv.Key + "\t" + kv.Value;
				sb.AppendLine(line);
				foreach (char c in line)
				{
					h ^= c;
					h *= 1099511628211uL;
				}
			}
			Log.Info($"Behaviour nodes: {nodes.Count}, table hash {h:X16} (must match the other PC in a cross-play game)");
			string dir = System.IO.Path.GetDirectoryName(Log.FilePath);
			if (!string.IsNullOrEmpty(dir))
			{
				System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "behaviour-nodes-" + ModInfo.Build.Id + ".txt"), sb.ToString());
			}
		}
		catch (Exception e)
		{
			Log.Warn("Behaviour node table: " + e.Message);
		}
	}

	/// <summary>Starts the driver for a new lockstep session at tick 0: game time anchored, AI iteration counter reset, shared randoms registered, canonical order applied.</summary>
	public static void Begin(DXGame g)
	{
		Engine.WaitForGameLogic.Invoke(g, null);
		PhysicsStep.Reset();
		_physicsDoneFor = -1L;
		_pendingPhysicsTick = -1L;
		InitBehaviourType();
		LogBehaviourNodes();
		_baseGameTime = g.GameTime;
		DXGame.LastGameTimeIAUpdate = g.GameTime;
		DXPhysicWorld.LastGameTimeUpdatePhysics = g.GameTime;
		SimContext.Tick = 0L;
		SimContext.Active = true;
		Log.Info($"AI iteration was {g.IAIterationInt}; resetting to 0");
		g.IAIteration = 0L;
		g.IAIterationInt = 0;
		_accumulatorStart = -1.0;
		TicksRun = 0L;
		RegisterSharedRandoms();
		Canonical.Apply(g);
		Trace.Enabled = Config.Current.Verbose || Config.Current.DrawTrace;
		RenderCheck.Every = (Config.Current.Verbose ? 15 : 0);
		Trace.Clear();
		FieldTrace.Clear();
		if (Config.Current.Verbose)
		{
			List<DXEntity> list = new List<DXEntity>();
			foreach (DXEntity item in Engine.Entities(g))
			{
				if (item != null && !item.Disposed && !SimContext.IsPrivate(item.ID) && Hud.ZXEntityType.IsInstanceOfType(item))
				{
					list.Add(item);
				}
			}
			list.Sort(_byId);
			FieldTrace.Record(-1L, list);
		}
		(long, ulong) result;
		while (_traceOut.TryDequeue(out result))
		{
		}
		Log.Info($"Driver begin at GameTime {g.GameTime:0.###}");
		LevelStats.Begin();
		SimContext.ResetIdTrace();
	}

	/// <summary>The engine's and game's global DXRandoms: their draws in a tick come from the session's main stream.</summary>
	private static void RegisterSharedRandoms()
	{
		List<DXRandom> list = new List<DXRandom>();
		try
		{
			Type type = G.T("ZX.Behaviours.BData");
			Add(typeof(DXBehaviour<>).MakeGenericType(type).GetProperty("GlobalRandom").GetValue(null));
		}
		catch (Exception ex)
		{
			Log.Warn("Behaviour random: " + ex.Message);
		}
		Add(DXScene.GlobalRandom);
		Add(AccessTools.Field(typeof(DXHelper_Random), "_Random")?.GetValue(null));
		Add(Patches.BehaviourRandom);
		Add(Patches.HelperRandom);
		Add(DXHelper_Random.Random);
		Add(AccessTools.Field(typeof(DXGuid), "_Random")?.GetValue(null));
		Add(DXLevel.Current?.Random);
		try
		{
			object obj = G.M("ZX.ZXGameState::smethod_0").Invoke(null, null);
			Add(obj?.GetType().GetProperty("Random")?.GetValue(obj));
		}
		catch
		{
		}
		SimContext.SetShared(list);
		Log.Info("Deterministic shared randoms: " + list.Count);
		void Add(object o)
		{
			if (o is DXRandom item)
			{
				list.Add(item);
			}
		}
	}

	/// <summary>Called every frame instead of the engine's game logic: session housekeeping, then as many ticks as are due (a fast replay runs several per frame).</summary>
	public static void OnFrame(DXGame g)
	{
		// 0.17.0: a native physics step started last frame is joined first. 0.17.1: its end (the new positions into the
		// units) runs at the start of the tick task, under the logic lock, so a frame never draws the un-interpolated
		// post-step positions (that showed as moving units jittering).
		PhysicsStep.Join();
		if (PhysicsStep.Pending && (!Session.LockstepRunning || Session.Instance?.Lock == null))
		{
			PhysicsStep.Reset();
		}
		Session instance = Session.Instance;
		instance.Pump();
		instance.LateUpdate();
		ILockstep @lock = instance.Lock;
		if (!Session.LockstepRunning || @lock == null)
		{
			_accumulatorStart = -1.0;
		}
		else
		{
			// Only in a level (not in a menu scene).
			if (!(DXScene.Current?.RootObject is DXIsometricGridObject))
			{
				return;
			}
			if (instance.Replaying && Config.Current.LiveInput)
			{
				LiveInput.Frame();
			}
			int framesPerTick = Config.Current.FramesPerTick;
			if (instance.Unpaced && framesPerTick > 1 && ++_frameNo % framesPerTick != 0L)
			{
				return;
			}
			int num = ((!instance.Unpaced) ? 1 : Math.Max(1, Config.Current.TicksPerFrame));
			if (@lock is CatchUpReplay) num = 4;
			for (int i = 0; i < num; i++)
			{
				if (i > 0)
				{
					Engine.WaitForGameLogic.Invoke(g, null);
					if (!Session.LockstepRunning || instance.Lock == null)
					{
						break;
					}
				}
				if (!Step(g, instance, @lock))
				{
					break;
				}
			}
			if (@lock is LockstepN party && instance.IsHost)
				instance.ObservePartyFrame(party, g.Paused, Stalled);
		}
	}

	/// <summary>The entities the field dump covers this tick: the player's own, plus (--fields-active) every unit that moved.</summary>
	private static HashSet<ulong> PlayerScope(DXGame g)
	{
		bool fieldsActive = Config.Current.FieldsActive;
		HashSet<ulong> hashSet = new HashSet<ulong>();
		bool flag = fieldsActive && _lastPos.Count == 0;
		foreach (DXEntity item in Engine.Entities(g))
		{
			if (item == null || item.Disposed)
			{
				continue;
			}
			if (Trace.IsPlayerEntity(item))
			{
				hashSet.Add(item.ID);
			}
			else
			{
				if (!fieldsActive || !Hud.ZXEntityType.IsInstanceOfType(item) || SimContext.IsPrivate(item.ID))
				{
					continue;
				}
				PointF position = item.Position;
				if (!_lastPos.TryGetValue(item.ID, out var value) || value != position)
				{
					if (!flag)
					{
						hashSet.Add(item.ID);
					}
					_lastPos[item.ID] = position;
				}
			}
		}
		return hashSet;
	}

	/// <summary>
	/// Tries to start the next tick. In order: between-ticks events and deferred work due before it, pause and pacing
	/// checks, the lockstep check (every player's commands for the tick are here), then the tick's commands run (each with
	/// its own reseed) and the tick itself is started as the engine's logic task. False if no tick could start.
	/// </summary>
	private static bool Step(DXGame g, Session s, ILockstep ls)
	{
		(long, ulong) result;
		while (_traceOut.TryDequeue(out result))
		{
			s.OnTraceHash(result.Item1, result.Item2);
		}
		long i = ls.NextTick;
		// During recovery even phase-1 events and deferred work must wait for the host's tick.
		if (ls is CatchUpReplay recovery && !recovery.CanRun(i)) return false;
		// 0.17.1: a physics step started last frame for tick i is finished by tick i's task (RunTickBody), not here.
		long since = (Profiler.On ? Profiler.T : 0);
		s.BetweenTicks(i, 1);
		if (Profiler.On)
		{
			Profiler.Add(17, since);
			since = Profiler.T;
		}
		Deferred.RunDue(i);
		if (Profiler.On)
		{
			Profiler.Add(16, since);
		}
		DeferredRanFor = i;
		if (g.Paused)
		{
			s.TryPausedCheckpoint(i);
			_accumulatorStart = -1.0;
			Stalled = false;
			return false;
		}
		if (!s.Unpaced)
		{
			double totalMilliseconds = _wall.Elapsed.TotalMilliseconds;
			if (_accumulatorStart < 0.0)
			{
				_accumulatorStart = totalMilliseconds;
				_ticksSinceAnchor = 0L;
			}
			double num = (totalMilliseconds - _accumulatorStart) / 33.333333333333336;
			if ((double)_ticksSinceAnchor >= num)
			{
				return false;
			}
			// More than 6 ticks behind (a hitch, a breakpoint): don't run them all at once, restart pacing from now.
			if (num - (double)_ticksSinceAnchor > 6.0)
			{
				_accumulatorStart = totalMilliseconds - 33.333333333333336;
				_ticksSinceAnchor = 0L;
			}
		}
		if (!ls.CanRun(i))
		{
			Stalled = true;
			StallFrames++;
			return false;
		}
		// The client waits for state the host sends with this tick (command kind 4) before running it.
		if (!s.IsHost && ls.Has(i, 4) && !s.HasTickState(i))
		{
			Stalled = true;
			StallFrames++;
			return false;
		}
		Stalled = false;
		if (!s.QuickBoundary(i)) return false;
		// 0.17.0: tick i's physics (the canonical rebuild when due, then its steps) runs now, before its commands. With
		// async physics the native step runs on a worker thread during this frame and the tick starts next frame.
		if (_physicsDoneFor != i && PhysicsBefore(g, s, i))
		{
			return false;
		}
		since = (Profiler.On ? Profiler.T : 0);
		s.BetweenTicks(i, 2);
		if (Profiler.On)
		{
			Profiler.Add(17, since);
			since = Profiler.T;
		}
		LevelStats.Tick();
		if (Profiler.On)
		{
			Profiler.Add(15, since);
		}
		Config current = Config.Current;
		bool flag = current.Verbose && current.InDetailWindow(i);
		if (flag != _detail && current.FieldsEvery <= 1)
		{
			Log.Info(string.Format("Verbose detail {0} from tick {1}", flag ? "on" : "off", i));
		}
		_detail = flag;
		Trace.Enabled = flag || current.DrawTrace;
		Trace.DrawSites = flag;
		RenderCheck.Every = (flag ? 15 : 0);
		HashSet<ulong> hashSet = ((current.Verbose && current.FieldsPlayer && (flag || current.FieldsActive)) ? PlayerScope(g) : null);
		Trace.PlayerScope = ((flag && current.FieldsPlayer) ? hashSet : null);
		RenderCheck.BeforeTick(i);
		SimContext.Tick = i;
		Trace.BeginTick(i);
		double num2 = _baseGameTime + (double)i * 33.333333333333336;
		g.GameTime = num2;
		DXGame.LastGameTimeIAUpdate = num2;
		// 0.17.4: the drawing's clock (Smooth) counts from when the tick was due, not when it ran. A tick whose async
		// physics step made it a frame late otherwise drew a frame behind, then jumped ahead: a hitch at every physics
		// step, seen as jitter on fast units. Never more than 20 ms before now (after a stall, no jump forward).
		double wallNow = _wall.Elapsed.TotalMilliseconds;
		VisualWallMs = ((!s.Unpaced && _accumulatorStart >= 0.0) ? Math.Max(_accumulatorStart + (double)_ticksSinceAnchor * 33.333333333333336, wallNow - 20.0) : wallNow);
		since = (Profiler.On ? Profiler.T : 0);
		List<NetCommand> list = ls.Take(i);
		s.OnTickCommands(i, list);
		// This player's commands for tick i + delay are final now: send them to the others.
		(long, List<NetCommand>) tuple = ls.CommitFor(i);
		if (tuple.Item1 >= 0)
		{
			s.SendCommit(tuple.Item1, tuple.Item2);
		}
		foreach (NetCommand item in list)
		{
			using (SimContext.Enter())
			{
				// Each command's random stream: key 0xC0DE0000 + sequence, player.
				SimContext.Reseed(3235774464uL + (ulong)item.Seq, item.Player);
				try
				{
					Replay.Execute(item, s.Me);
				}
				catch (Exception e)
				{
					Log.Error("Command execution failed", e);
				}
			}
			Deferred.RunDue(i);
		}
		if (Profiler.On)
		{
			Profiler.Add(14, since);
		}
		_ticksSinceAnchor++;
		// The tick runs as the engine's logic task, so the frame's drawing can overlap it (the engine waits for it before it reads state).
		Task task = Task.Factory.StartNew(delegate
		{
			RunTick(g, i);
		});
		Engine.TaskLogic(g) = task;
		if (Config.Current.SerializeTicks)
		{
			Engine.WaitForGameLogic.Invoke(g, null);
		}
		return true;
	}

	private static void InterpolatePositions(List<DXEntity> shared)
	{
		for (int i = 0; i < shared.Count; i++)
		{
			InterpolateOne(shared[i]);
		}
	}

	/// <summary>A moving unit's position from its physics body at the end of the tick (the engine did this per frame).</summary>
	private static void InterpolateOne(DXEntity e)
	{
		try
		{
			if (!e.Disposed && e.PhysicalType == DXBodyType.Dynamic)
			{
				DXPhysicBody body = e.Body;
				if (body != null && !(body.Handle == IntPtr.Zero))
				{
					e.Position = body.InterpolatedPosition;
				}
			}
		}
		catch
		{
		}
	}

	private static string SysName(object sys)
	{
		Type type = sys.GetType();
		if (!_sysNames.TryGetValue(type, out var value))
		{
			Dictionary<Type, string> sysNames = _sysNames;
			string obj = G.ReadableTypeName(type) ?? type.FullName;
			value = obj;
			sysNames[type] = obj;
		}
		return value;
	}

	/// <summary>One entity's update; an exception is logged (now and then) and doesn't stop the tick.</summary>
	private static void Update(DXEntity e, bool shared = false)
	{
		bool own = Ownership.On;
		int saved = (own ? Ownership.EnterEntity(e) : 0);
		try
		{
			if (Profiler.Sample)
			{
				Engine.EntityUpdateProfiled(e, shared);
			}
			else
			{
				Engine.EntityUpdate(e);
			}
		}
		catch (Exception e2)
		{
			if (TicksRun % 300 == 0L)
			{
				Log.Error("Entity update " + e.GetType().Name, e2);
			}
		}
		finally
		{
			if (own)
			{
				Ownership.Restore(saved);
			}
		}
	}

	/// <summary>The update order of this tick's shared units for the test orders (null = id order).</summary>
	private static int[] OrderFor(long tick, int count)
	{
		if (_orderMode < 0)
		{
			string text = Config.Current.UpdateOrder ?? "";
			_orderMode = ((text == "reverse") ? 1 : (text.StartsWith("shuffle") ? 2 : (text.StartsWith("tiles") ? 3 : 0)));
			if (_orderMode == 2)
			{
				int num = text.IndexOf(':');
				ulong.TryParse((num > 0) ? text.Substring(num + 1) : "1", out _orderSeed);
			}
			if (_orderMode == 3)
			{
				if (Config.Current.TileCells > 0)
				{
					TileCells = Config.Current.TileCells;
				}
				if (Config.Current.TileColours > 1)
				{
					TileK = Config.Current.TileColours;
				}
				Log.Info($"Tile updates: {TileCells}-cell tiles, {TileK}x{TileK} colours (tiles of one colour {(TileK - 1) * TileCells} cells apart)");
				int num2 = text.IndexOf(':');
				string text2 = ((num2 > 0) ? text.Substring(num2 + 1) : "");
				_tileRev = text2 == "rev";
				_orderSeed = 0uL;
				if (!_tileRev && text2 != "")
				{
					ulong.TryParse(text2, out _orderSeed);
				}
			}
			if (_orderMode != 0)
			{
				Log.Info("TEST: shared entities are updated in order '" + text + "' (not by id)");
			}
		}
		if (_orderMode == 0)
		{
			return null;
		}
		if (_perm.Length < count)
		{
			_perm = new int[count + 1024];
		}
		if (_orderMode == 3)
		{
			return null;
		}
		if (_orderMode == 1)
		{
			for (int i = 0; i < count; i++)
			{
				_perm[i] = count - 1 - i;
			}
			return _perm;
		}
		for (int j = 0; j < count; j++)
		{
			_perm[j] = j;
		}
		ulong num3 = (ulong)((long)_orderSeed * -7046029254386353131L + tick * -4658895280553007687L + 1);
		for (int num4 = count - 1; num4 > 0; num4--)
		{
			num3 += 11400714819323198485uL;
			ulong num5 = num3;
			long num6 = (long)(num5 ^ (num5 >> 30)) * -4658895280553007687L;
			long num7 = (num6 ^ (num6 >>> 27)) * -7723592293110705685L;
			int num8 = (int)((ulong)(num7 ^ (num7 >>> 31)) % (ulong)(num4 + 1));
			int num9 = _perm[num4];
			_perm[num4] = _perm[num8];
			_perm[num8] = num9;
		}
		return _perm;
	}

	/// <summary>Back to the default order and tile settings (a new session reads them from its recording).</summary>
	public static void ResetOrder()
	{
		_orderMode = -1;
		TileCells = 16;
		TileK = 3;
		_tileRev = false;
		_orderSeed = 0uL;
		TileMax = 0;
	}

	/// <summary>
	/// Sorts this tick's shared units into tiles by their cell (a counting sort into <see cref="_tileEnts"/>), lists each
	/// colour's tiles and the 2 x 2 groups, and sorts each tile by id.
	/// </summary>
	private static void BuildTiles(long tick)
	{
		int num = TileK * TileK;
		if (_colourTiles.Length != num)
		{
			_colourTiles = new TilePhase.Tile[num][];
			for (int i = 0; i < num; i++)
			{
				_colourTiles[i] = new TilePhase.Tile[0];
			}
			_colourCount = new int[num];
		}
		int count = _shared.Count;
		if (_tileOf.Length < count)
		{
			_tileOf = new int[count + 1024];
		}
		if (_tileEnts.Length < count)
		{
			_tileEnts = new DXEntity[count + 1024];
		}
		Array.Clear(_tileCount, 0, _tileCount.Length);
		int num2 = 0;
		for (int j = 0; j < count; j++)
		{
			Point cell = _shared[j].Cell;
			int num3 = Math.Max(0, cell.X) / TileCells;
			int num4 = Math.Max(0, cell.Y) / TileCells;
			if (num3 > 62)
			{
				num3 = 62;
			}
			if (num4 > 62)
			{
				num4 = 62;
			}
			// Tile key: x | y << 6 (at most 63 x 63 tiles; units beyond are put in the last row/column).
			int num5 = num3 | (num4 << 6);
			_tileOf[j] = num5;
			_tileCount[num5]++;
			if (num3 >= num2)
			{
				num2 = num3 + 1;
			}
			if (num4 >= num2)
			{
				num2 = num4 + 1;
			}
		}
		int num6 = 0;
		_allCount = 0;
		for (int k = 0; k < num; k++)
		{
			int num7 = 0;
			int num8 = k % TileK;
			for (int l = k / TileK; l < num2; l += TileK)
			{
				for (int m = num8; m < num2; m += TileK)
				{
					int num9 = m | (l << 6);
					int num10 = _tileCount[num9];
					if (num10 != 0)
					{
						TilePhase.Tile[] array = _colourTiles[k];
						if (num7 == array.Length)
						{
							Array.Resize(ref array, Math.Max(16, array.Length * 2));
							_colourTiles[k] = array;
						}
						TilePhase.Tile tile = array[num7] ?? (array[num7] = new TilePhase.Tile());
						tile.Key = num9;
						tile.Start = num6;
						tile.Count = num10;
						_tileFill[num9] = num6;
						num6 += num10;
						num7++;
						_keyTile[num9] = tile;
						if (num10 > TileMax)
						{
							TileMax = num10;
						}
						if (_allCount == _allTiles.Length)
						{
							Array.Resize(ref _allTiles, Math.Max(64, _allTiles.Length * 2));
						}
						_allTiles[_allCount++] = tile;
					}
				}
			}
			_colourCount[k] = num7;
		}
		TilesUsed = _allCount;
		Array.Clear(_groupCount, 0, 4);
		for (int n = 0; n < num2; n++)
		{
			for (int num11 = 0; num11 < num2; num11++)
			{
				int num12 = num11 | (n << 6);
				if (_tileCount[num12] != 0)
				{
					int num13 = (num11 & 1) | ((n & 1) << 1);
					int num14 = _groupCount[num13];
					TilePhase.Tile[] array2 = _groupTiles[num13];
					if (num14 == array2.Length)
					{
						Array.Resize(ref array2, Math.Max(16, array2.Length * 2));
						_groupTiles[num13] = array2;
					}
					array2[num14] = _keyTile[num12];
					_groupCount[num13] = num14 + 1;
				}
			}
		}
		for (int num15 = 0; num15 < count; num15++)
		{
			_tileEnts[_tileFill[_tileOf[num15]]++] = _shared[num15];
		}
		TilePhase.ParallelFor(_allCount, _sortTile, ThreadsWanted);
		_tilesEnts = count;
		_tilesTick = tick;
	}

	/// <summary>
	/// Runs <paramref name="body"/> on every shared unit, colour by colour; the tiles of one colour run in parallel
	/// (<see cref="TilePhase.RunColour"/>). The test orders reverse or shuffle the tiles within a colour - the result must not change.
	/// </summary>
	private static void RunPass(long tick, Action<DXEntity> body, bool near = false)
	{
		TilePhase.Tile[][] array = (near ? _groupTiles : _colourTiles);
		int[] array2 = (near ? _groupCount : _colourCount);
		for (int i = 0; i < array2.Length; i++)
		{
			int num = array2[i];
			if (num == 0)
			{
				continue;
			}
			if (_runOrder.Length < num)
			{
				_runOrder = new int[num + 64];
			}
			for (int j = 0; j < num; j++)
			{
				_runOrder[j] = j;
			}
			if (_tileRev)
			{
				Array.Reverse(_runOrder, 0, num);
			}
			else if (_orderSeed != 0L)
			{
				ulong num2 = (ulong)((long)_orderSeed * -7046029254386353131L + tick * -4658895280553007687L + i + 1);
				for (int num3 = num - 1; num3 > 0; num3--)
				{
					num2 += 11400714819323198485uL;
					ulong num4 = num2;
					long num5 = (long)(num4 ^ (num4 >> 30)) * -4658895280553007687L;
					long num6 = (num5 ^ (num5 >>> 27)) * -7723592293110705685L;
					int num7 = (int)((ulong)(num6 ^ (num6 >>> 31)) % (ulong)(num3 + 1));
					int num8 = _runOrder[num3];
					_runOrder[num3] = _runOrder[num7];
					_runOrder[num7] = num8;
				}
			}
			TilePhase.RunColour(array[i], num, _runOrder, _tileEnts, body, ThreadsWanted);
		}
	}

	private static void ClearTiles()
	{
		if (_tilesEnts > 0)
		{
			Array.Clear(_tileEnts, 0, _tilesEnts);
		}
		_tilesEnts = 0;
	}

	/// <summary>Classifies the entity list on worker threads, collects the shared units in list order, then updates the local entities.</summary>
	private static void LocalPassParallel(List<DXEntity> ents, int count)
	{
		int num = (count + 2048 - 1) / 2048;
		if (_chunkShared.Length < num)
		{
			Array.Resize(ref _chunkShared, num);
			Array.Resize(ref _chunkLocal, num);
			Array.Resize(ref _chunkSharedN, num);
			Array.Resize(ref _chunkLocalN, num);
		}
		_classifyList = ents;
		_classifyCount = count;
		TilePhase.ParallelFor(num, _classify, ThreadsWanted);
		_classifyList = null;
		for (int i = 0; i < num; i++)
		{
			DXEntity[] array = _chunkShared[i];
			int num2 = _chunkSharedN[i];
			for (int j = 0; j < num2; j++)
			{
				_shared.Add(array[j]);
				array[j] = null;
			}
		}
		for (int k = 0; k < num; k++)
		{
			DXEntity[] array2 = _chunkLocal[k];
			int num3 = _chunkLocalN[k];
			for (int l = 0; l < num3; l++)
			{
				DXEntity dXEntity = array2[l];
				array2[l] = null;
				if (!dXEntity.Disposed && !Engine.FreeingToPool(dXEntity))
				{
					Update(dXEntity);
				}
			}
		}
	}

	/// <summary>The tick whose physics has run (rebuild and steps); -1 for none.</summary>
	private static long _physicsDoneFor = -1L;

	/// <summary>The tick whose async physics step is still to be finished (when <see cref="PhysicsStep.Pending"/>).</summary>
	private static long _pendingPhysicsTick = -1L;

	/// <summary>
	/// 0.17.1: finishes a pending async physics step now, on the main thread, before something outside the tick reads or
	/// saves the game (a resync save, the end of the game, a host save). No-op inside the tick or when nothing is pending.
	/// </summary>
	public static void SettlePhysics()
	{
		if (InTick)
		{
			return;
		}
		if (!PhysicsStep.Pending || DXGame.Current == null)
		{
			return;
		}
		// A running tick task finishes it itself: wait for that first.
		try
		{
			Engine.WaitForGameLogic.Invoke(DXGame.Current, null);
		}
		catch
		{
		}
		PhysicsStep.Join();
		if (PhysicsStep.Pending)
		{
			FinishPhysicsBefore(DXGame.Current, _pendingPhysicsTick);
		}
	}

	/// <summary>The game time of tick <paramref name="i"/>.</summary>
	private static double TickTime(long i)
	{
		return _baseGameTime + (double)i * 33.333333333333336;
	}

	/// <summary>
	/// 0.17.0: tick <paramref name="i"/>'s physics, before the tick: the canonical rebuild (tick 0, or after a repair),
	/// then the physics steps that fall in the tick (every 83.3 ms of game time; the tiny margin absorbs floating-point
	/// error in the sum), each with its own reseed (0x5150000). The last step's native part runs on a worker thread when
	/// async physics is on (paced games); then this returns true and the tick waits for the next frame.
	/// </summary>
	private static bool PhysicsBefore(DXGame g, Session s, long i)
	{
		bool on = Profiler.On;
		long since = (on ? Profiler.T : 0);
		double tickTime = TickTime(i);
		double gameTimeBefore = g.GameTime;
		double iaTimeBefore = DXGame.LastGameTimeIAUpdate;
		g.GameTime = tickTime;
		DXGame.LastGameTimeIAUpdate = tickTime;
		bool async = false;
		if (_physicsBeforeStage != 0)
		{
			RecoverAbandonedPhysicsBefore(i);
		}
		lock (DXGame.SyncLogic)
		{
			_physicsBeforeStage = 1;
			try
			{
			using (SimContext.Enter())
			{
				_physicsBeforeStage = 2;
				SimContext.Tick = i;
				Engine.SetUpdatingGameLogic(v: true);
				try
				{
					// The physics space's internal order differs between a fresh load and a long-running game: rebuild it in canonical order.
					if (i == 0L || i == RebuildPhysicsAt)
					{
						PhysicsRebuild.Run();
					}
					while (tickTime - DXPhysicWorld.LastGameTimeUpdatePhysics >= 83.33323333333333)
					{
						DXPhysicWorld.LastGameTimeUpdatePhysics += 83.33333333333333;
						SimContext.Reseed(85262336uL, 0uL);
						if (on)
						{
							Profiler.Physics_Steps++;
						}
						bool last = tickTime - DXPhysicWorld.LastGameTimeUpdatePhysics < 83.33323333333333;
						if (last && Config.Current.AsyncPhysics && !s.Unpaced && !Config.Current.SerializeTicks)
						{
							PhysicsStep.Pre(g);
							PhysicsStep.StartNative();
							async = true;
						}
						else
						{
							PhysicsStep.Whole(g);
						}
					}
				}
				catch (Exception e)
				{
					Log.Error("Physics before tick " + i, e);
				}
				finally
				{
					Engine.SetUpdatingGameLogic(v: false);
				}
			}
			}
			finally
			{
				_physicsBeforeStage = 0;
			}
		}
		if (on)
		{
			Profiler.Add(0, since);
		}
		_physicsDoneFor = i;
		if (async)
		{
			_pendingPhysicsTick = i;
			// 0.17.2: the frame drawn while the native step runs still belongs to the previous tick. The engine
			// interpolates the units it draws from the game time (DXPhysicBody.InterpolatedPosition), and with the game
			// time already at tick i but the step's positions not in yet it extrapolated them ahead (up to 1.5 steps);
			// the next tick pulled them back: the jitter. The tick sets the game time to tick i again itself.
			g.GameTime = gameTimeBefore;
			DXGame.LastGameTimeIAUpdate = iaTimeBefore;
		}
		return async;
	}

	/// <summary>
	/// 0.19.8: how far the last <see cref="PhysicsBefore"/> got: 0 = it finished (or never started), 1 = it held
	/// DXGame.SyncLogic, 2 = it was also in the simulation scope. Still non-zero on the next call only if a native fault
	/// .NET couldn't catch (seen under Wine/Proton) abandoned it without running its finally blocks.
	/// </summary>
	private static int _physicsBeforeStage;

	/// <summary>
	/// 0.19.8: the last <see cref="PhysicsBefore"/> was abandoned half way (no exception, no finally blocks: a native
	/// fault under Wine/Proton). Undoes what it left behind - one level of each lock it held, the simulation scope, the
	/// "updating game logic" flag - logs where it stopped, and turns the physics rebuild off so the game can go on
	/// (before 0.19.8 it retried every frame and the game never left tick 0).
	/// </summary>
	private static void RecoverAbandonedPhysicsBefore(long i)
	{
		int stage = _physicsBeforeStage;
		_physicsBeforeStage = 0;
		string doing = PhysicsRebuild.Doing;
		Log.Warn($"Physics before tick {i}: the last attempt stopped without an error (a native fault .NET couldn't catch; stage {stage}, rebuild {doing ?? "not running"}" + ((doing == "listing bodies") ? (", reading " + PhysicsRebuild.ReadingText()) : "") + "). Undoing what it left behind; the physics rebuild is off from now on.");
		try
		{
			if (PhysicsRebuild.HoldsSync)
			{
				PhysicsRebuild.HoldsSync = false;
				if (Monitor.IsEntered(DXPhysicWorld.Sync))
				{
					Monitor.Exit(DXPhysicWorld.Sync);
				}
			}
			if (stage >= 2)
			{
				SimContext.LeaveAbandoned();
				Engine.SetUpdatingGameLogic(v: false);
			}
			if (stage >= 1 && Monitor.IsEntered(DXGame.SyncLogic))
			{
				Monitor.Exit(DXGame.SyncLogic);
			}
		}
		catch (Exception e)
		{
			Log.Error("Physics before: undoing the abandoned attempt", e);
		}
		PhysicsRebuild.Doing = null;
		if (doing != null)
		{
			PhysicsRebuild.Faulted = true;
			Session.Instance?.ShowNotice("Physics: a native fault stopped the physics rebuild at tick " + i + "; continuing without it (a desync may follow)",
				zh: $"第 {i} 帧物理重建异常，已跳过本次重建，可能会导致失步。");
		}
	}

	/// <summary>Finishes the async physics step started for tick <paramref name="i"/> (joins it, then the new positions into the units).</summary>
	private static void FinishPhysicsBefore(DXGame g, long i)
	{
		bool on = Profiler.On;
		long since = (on ? Profiler.T : 0);
		if (i >= 0)
		{
			g.GameTime = TickTime(i);
			DXGame.LastGameTimeIAUpdate = g.GameTime;
		}
		lock (DXGame.SyncLogic)
		{
			using (SimContext.Enter())
			{
				SimContext.Tick = i;
				Engine.SetUpdatingGameLogic(v: true);
				try
				{
					SimContext.Reseed(85262336uL, 1uL);
					PhysicsStep.Finish(g);
				}
				catch (Exception e)
				{
					Log.Error("Physics step end before tick " + i, e);
				}
				finally
				{
					Engine.SetUpdatingGameLogic(v: false);
				}
			}
		}
		if (on)
		{
			Profiler.Add(0, since);
		}
		_physicsDoneFor = i;
	}

	/// <summary>The tick task's entry point.</summary>
	private static void RunTick(DXGame g, long n)
	{
		InTick = true;
		try
		{
			RunTickBody(g, n);
		}
		finally
		{
			InTick = false;
		}
	}

	/// <summary>
	/// One tick of game logic, under the engine's logic lock and in simulation scope. Every step reseeds the random
	/// stream with its own key (physics 0x5150000, system i start 0x5A500000 + i / finish 0x5A510000 + i, the global
	/// update event 0xE7E70000; entities by id), then the checksum is taken and handed to the session.
	/// </summary>
	private static void RunTickBody(DXGame g, long n)
	{
		Stopwatch stopwatch = Stopwatch.StartNew();
		bool on = Profiler.On;
		Profiler.BeginTick(n);
		long num = (on ? Profiler.T : 0);
		long since = num;
		lock (DXGame.SyncLogic)
		{
			LockWaitMs += stopwatch.Elapsed.TotalMilliseconds;
			using (SimContext.Enter())
			{
				Engine.SetUpdatingGameLogic(v: true);
				try
				{
					// 0.17.0: the physics rebuild and steps run before the tick (Step / PhysicsBefore), not here.
					// 0.17.1: an async step's end runs here, first, inside the task and its lock: the frame never sees the
					// post-step positions before InterpolatePositions has run.
					if (PhysicsStep.Pending)
					{
						long since0 = (on ? Profiler.T : 0);
						try
						{
							SimContext.Tick = n;
							SimContext.Reseed(85262336uL, 1uL);
							PhysicsStep.Finish(g);
						}
						catch (Exception e0)
						{
							Log.Error("Physics step end in tick " + n, e0);
						}
						if (on)
						{
							Profiler.Add(0, since0);
						}
					}
					List<DXSystem> list = Engine.Systems(g);
					for (int i = 0; i < list.Count; i++)
					{
						DXSystem dXSystem = list[i];
						if (dXSystem != null && dXSystem.Enabled)
						{
							SimContext.Reseed(1515192320uL + (ulong)i, 0uL);
							long since2 = (on ? Profiler.T : 0);
							try
							{
								dXSystem.OnStartUpdate();
							}
							catch (Exception e)
							{
								Log.Error("System.OnStartUpdate " + dXSystem.GetType().Name, e);
							}
							if (on)
							{
								Profiler.System(SysName(dXSystem), start: true, since2);
							}
						}
					}
					if (on)
					{
						Profiler.Add(1, since);
						since = Profiler.T;
					}
					List<DXEntity> list2 = Engine.Entities(g);
					int num2 = (LastEntityCount = list2.Count);
					// Local entities (effects, scenery) update in list order; shared units are collected and updated below.
					Engine.FastTick(n, num2);
					_shared.Clear();
					if (_orderMode < 0)
					{
						OrderFor(n, 0);
					}
					bool flag = _orderMode == 3;
					if (flag && Engine.Fast && !Profiler.Sample)
					{
						LocalPassParallel(list2, num2);
					}
					else
					{
						for (int j = 0; j < num2 && j < list2.Count; j++)
						{
							DXEntity dXEntity = list2[j];
							if (dXEntity != null && !dXEntity.Disposed && !Engine.FreeingToPool(dXEntity))
							{
								if (!SimContext.IsPrivate(dXEntity.ID) && Hud.ZXEntityType.IsInstanceOfType(dXEntity))
								{
									_shared.Add(dXEntity);
								}
								else
								{
									Update(dXEntity);
								}
							}
						}
					}
					if (on)
					{
						Profiler.Add(2, since);
						since = Profiler.T;
					}
					if (flag)
					{
						BuildTiles(n);
					}
					else
					{
						_shared.Sort(_byId);
					}
					if (on)
					{
						Profiler.Add(4, since);
						since = Profiler.T;
					}
					// The shared units' updates: by tile in parallel, or one by one in id (or test) order.
					int[] array = OrderFor(n, _shared.Count);
					bool on2 = OrderFree.On;
					if (on2)
					{
						OrderFree.BeginPhase();
					}
					if (flag)
					{
						RunPass(n, _tileUpdate);
					}
					else
					{
						for (int k = 0; k < _shared.Count; k++)
						{
							DXEntity dXEntity2 = _shared[(array == null) ? k : array[k]];
							if (dXEntity2.Disposed || Engine.FreeingToPool(dXEntity2))
							{
								continue;
							}
							if (on2)
							{
								OrderFree.Fresh f = OrderFree.BeginEntity(dXEntity2);
								try
								{
									Update(dXEntity2, shared: true);
								}
								finally
								{
									OrderFree.EndEntity(f);
								}
							}
							else
							{
								Update(dXEntity2, shared: true);
							}
						}
					}
					if (on2)
					{
						OrderFree.EndPhase();
					}
					if (on)
					{
						Profiler.Add(3, since);
						since = Profiler.T;
					}
					if (flag)
					{
						// The sprite steps the game did per frame (SpritePull), now per tick.
						RunPass(n, SpritePull.OneAction, near: true);
					}
					else
					{
						SpritePull.Run(_shared);
					}
					if (on)
					{
						Profiler.Add(5, since);
						since = Profiler.T;
					}
					SimContext.Reseed(3890675712uL, 0uL);
					try
					{
						Engine.RaiseOnUpdate(g);
					}
					catch (Exception e2)
					{
						Log.Error("EventOnUpdate", e2);
					}
					if (on)
					{
						Profiler.Add(6, since);
						since = Profiler.T;
					}
					for (int l = 0; l < list.Count; l++)
					{
						DXSystem dXSystem2 = list[l];
						if (dXSystem2 != null && dXSystem2.Enabled)
						{
							SimContext.Reseed(1515257856uL + (ulong)l, 0uL);
							long since3 = (on ? Profiler.T : 0);
							try
							{
								dXSystem2.OnFinishUpdate();
							}
							catch (Exception e3)
							{
								Log.Error("System.OnFinishUpdate " + dXSystem2.GetType().Name, e3);
							}
							if (on)
							{
								Profiler.System(SysName(dXSystem2), start: false, since3);
							}
						}
					}
					if (on)
					{
						Profiler.Add(7, since);
						since = Profiler.T;
					}
					g.IAIteration++;
					g.IAIterationInt++;
					// Path requests made during the tick are solved now, in request order.
					Paths.Process();
					if (on)
					{
						Profiler.Add(8, since);
						since = Profiler.T;
					}
					if (flag)
					{
						RunPass(n, _tileInterp, near: true);
					}
					else
					{
						InterpolatePositions(_shared);
					}
					if (on)
					{
						Profiler.Add(9, since);
						since = Profiler.T;
					}
					if (flag)
					{
						ClearTiles();
						if (Trace.Enabled)
						{
							_shared.Sort(_byId);
						}
					}
					RenderCheck.AfterTick(n, _shared);
					if (on)
					{
						Profiler.Add(10, since);
						since = Profiler.T;
					}
					if (Trace.Enabled)
					{
						if (_detail)
						{
							Trace.EndTick(_shared);
							TraceDump.Tick(n, _shared);
							if (DrawTrace.On)
							{
								DrawTrace.Tick(n, Trace.Get(n), _shared);
							}
						}
						else
						{
							Trace.TickTrace t = Trace.EndDraws();
							if (DrawTrace.On)
							{
								DrawTrace.Tick(n, t, _shared);
							}
						}
					}
					if (on)
					{
						Profiler.Add(11, since);
						since = Profiler.T;
					}
					_shared.Clear();
				}
				finally
				{
					Engine.SetUpdatingGameLogic(v: false);
					Engine.SetLastTimeIAUpdate(DXHelper_Environment.Ticks);
				}
			}
			TicksRun++;
			Ownership.AfterTick(n);
			Telescope.AfterTick();
			Colonies.AfterTick();
			Mayors.ColonyTick(n);
			if (Trace.Enabled && _detail)
			{
				Trace.TickTrace tickTrace = Trace.Get(n);
				if (tickTrace != null)
				{
					_traceOut.Enqueue((n, tickTrace.Hash));
				}
			}
			int checksumInterval = Config.Current.ChecksumInterval;
			if (n % checksumInterval == 0L)
			{
				if (on)
				{
					since = Profiler.T;
				}
				double totalMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
				Checksum.Snapshot snapshot = Checksum.Take(n);
				ChecksumMsSum += stopwatch.Elapsed.TotalMilliseconds - totalMilliseconds;
				if (on)
				{
					Profiler.Add(12, since);
				}
				ulong h = snapshot.Hash;
				// Handed to the session at the start of the next tick, on the main thread.
				Deferred.Add(delegate
				{
					Session.Instance?.OnChecksum(n, h);
				}, n + 1);
			}
		}
		if (on)
		{
			Profiler.TickDone(num);
		}
		LastTickMs = stopwatch.Elapsed.TotalMilliseconds;
		AvgTickMs = AvgTickMs * 0.95 + LastTickMs * 0.05;
		if (LastTickMs > MaxTickMs)
		{
			MaxTickMs = LastTickMs;
		}
		TickMsSum += LastTickMs;
		TicksTimed++;
		Engine.TotalTimeInLogic(g) += LastTickMs;
	}
}
