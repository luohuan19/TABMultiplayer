using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using DXVision;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// Desync repair (since 0.12.0): a desync is repaired in place instead of reloading the game. When the checksums
/// first differ, the host
///   1. holds the lockstep: it stops committing ticks from R (its first uncommitted tick), so both games stop at the
///      end of tick R-1, the same state on both (each ran the same commands);
///   2. both take a field dump of every shared entity at R-1; the client's goes to the host (desync message, kind 4);
///   3. the host compares them, and sends the full state (StateSync, as for a start state) of every entity that differs
///      (plus the moving units next to them), the colony's level-state numbers and the world grid (kind 5);
///   4. the client applies them and takes the checksum of R-1 again (kind 6). If it now equals the host's, the host
///      lets the lockstep go on (kind 7); if not - or if an entity exists on one side only, or it takes too long, or
///      this is the second desync within 20 s of a repair - the host falls back to the full resync (kind 8).
/// After a repair both games rebuild the physics world at tick R and forget their recent paths, so neither carries
/// hidden state from before the repair.
/// The repair's two dumps also make the desync report. --no-repair turns it off (full resync, as before).
/// The two-player messages use MsgType.DesyncDump kinds 3 to 9. PartyRepair.cs coordinates 3+ players using kind 10.
/// </summary>
public sealed partial class Session
{
	/// <summary>
	/// Repair message kinds (the first byte of a DesyncDump message): host-&gt;client hold at R (3); client-&gt;host its
	/// dump (4); host-&gt;client the corrections (5); client-&gt;host its checksum after applying them (6); host-&gt;client
	/// success (7) or give-up (8).
	/// </summary>
	private const byte RepHold = 3, RepTheirs = 4, RepData = 5, RepResult = 6, RepDone = 7, RepAbort = 8;
	private const int MaxDumpBytes = 60 * 1024 * 1024;

	/// <summary>The host gives up a repair (and resyncs) if it isn't done in this time.</summary>
	private const double RepairTimeoutMs = 12000.0;

	private long _repairR = -1L;          // the hold tick; -1 = no repair running

	/// <summary>When the running repair started (<see cref="Now"/>, ms).</summary>
	private double _repairStarted;

	/// <summary>When the last repair ended (either way); a second desync soon after goes to a full resync.</summary>
	private double _lastRepairAt = -1e9;

	private bool _repairDumped;           // this machine's dump at R-1 is taken (host) / sent (client)

	/// <summary>Host: its own field dump at R-1 and the client's (packed), compared once both are here.</summary>
	private Dictionary<ulong, string> _repairMine;

	private byte[] _repairTheirs;

	/// <summary>The same colony and grid go to every corrected player in a given hold.</summary>
	private byte[] _repairLevel, _repairGrid;

	/// <summary>Entities sent in the running repair (for the notice).</summary>
	private int _repairCount;

	/// <summary>Successful repairs this session (for the session report).</summary>
	public int Repairs;

	/// <summary>When a desync test key was last used on either PC: a desync made on purpose doesn't count as "a second desync soon after a repair".</summary>
	private double _testNudgeAt = -1e9;

	/// <summary>Message kind 9: client-&gt;host "a test key was used here".</summary>
	private const byte RepTestKey = 9;

	/// <summary>0.12.1: a test key was used here (host) or on the other PC (client, told by message kind 9).</summary>
	private void NoteTestNudge()
	{
		_testNudgeAt = Now;
		if (IsClient)
		{
			_peer?.Send(MsgType.DesyncDump, delegate(BinaryWriter w)
			{
				w.Write(RepTestKey);
				w.Write(0L);
				w.Write(0);
			});
		}
	}

	/// <summary>The real names of the presentation-only fields skipped by <see cref="SimOnly"/>, resolved on first use.</summary>
	private static HashSet<string> _visualFields;

	/// <summary>0.12.1: dump lines of presentation-only state, not compared for the repair: the sprite component, and
	/// a building's animation script and render-frame counter (they differ between any two PCs).</summary>
	private static string SimOnly(string dump)
	{
		if (_visualFields == null)
		{
			var set = new HashSet<string>();
			foreach (string n in new[] { "ZX.Entities.Building::dxscript_0", "ZX.Entities.Building::int_2" })
			{
				try { var f = G.F(n); if (f != null) set.Add(f.Name); } catch { }
			}
			_visualFields = set;
		}
		var sb = new System.Text.StringBuilder(dump.Length);
		foreach (string line in dump.Split('\n'))
		{
			string t = line.TrimStart();
			if (t.StartsWith("[ZX.Components.CSprite]") || t.StartsWith("[ZX.Components.CSelectable]") || t.StartsWith("_Index=")) continue;
			// 0.12.2: by prefix - the obfuscated names themselves contain '=' (0.12.1 cut the name at the first one)
			if (!t.StartsWith("[") && _visualFields.Any(n => t.StartsWith(n + "=", StringComparison.Ordinal))) continue;
			sb.Append(line).Append('\n');
		}
		return sb.ToString();
	}

	/// <summary>Whether a desync may be repaired; <paramref name="why"/> says why not (then the host does a full resync).</summary>
	private bool RepairAllowed(out string why)
	{
		why = null;
		if (!Cfg.Repair) { why = "repair is off (--no-repair)"; return false; }
		if (Party ? !(Lock is LockstepN) : !(Lock is Lockstep)) { why = "no active lockstep"; return false; }
		if (EndGame.Active) { why = "the game has ended"; return false; }
		// Only the two-player protocol shares a cooldown. Parties count actual corrections per peer.
		if (!Party && Now - _lastRepairAt < 20000.0 && Now - _testNudgeAt > 3000.0) { why = "a second desync within 20 s of a repair"; return false; }
		return true;
	}

	/// <summary>Host, at the first mismatching tick. False: do the full resync instead.</summary>
	private bool StartRepair(long desyncTick)
	{
		if (!RepairAllowed(out var why))
		{
			Log.Info("Co-op: repair not tried: " + why);
			return false;
		}
		if (Party) return StartPartyRepair((LockstepN)Lock, desyncTick);
		Lockstep ls = (Lockstep)Lock;
		_repairR = ls.Committed(ls.Me) + 1;
		ls.HoldAt = _repairR;
		_repairStarted = Now;
		_repairDumped = false;
		_repairMine = null;
		_repairTheirs = null;
		_dumpTick = -1L;          // the repair's dumps make the desync report
		_reportDone = true;
		Log.Info($"Co-op: REPAIR: holding the game at the end of tick {_repairR - 1} (desync at tick {desyncTick})" + ResyncT);
		CoopNote($"repair: the games stop at tick {_repairR - 1} to compare and repair");
		ShowNotice($"CO-OP: out of step at tick {desyncTick} - repairing...", 10000, zh: $"第 {desyncTick} 帧失步，正在修复…");
		_peer?.Send(MsgType.DesyncDump, delegate(BinaryWriter w)
		{
			w.Write(RepHold);
			w.Write(_repairR);
			w.Write(0);
		});
		return true;
	}

	/// <summary>Ends the repair state on this machine and releases the hold on the lockstep.</summary>
	private void RepairReset()
	{
		// Round trips measured during the hold are not normal network delay.
		QuietAutoDelay();
		_repairR = -1L;
		_repairDumped = false;
		_repairMine = null;
		_repairTheirs = null;
		_repairLevel = _repairGrid = null;
		ResetPartyRepair();
		if (Lock is Lockstep ls)
		{
			ls.HoldAt = long.MaxValue;
		}
	}

	/// <summary>Both games have run every tick before R and none is running.</summary>
	private bool AtHold()
	{
		if (_repairR < 0 || Lock == null || State != SessionState.Running || Driver.InTick)
		{
			return false;
		}
		if (Lock.NextTick != _repairR || !_myHashes.ContainsKey(_repairR - 1))
		{
			return false;
		}
		Task task = DXGame.Current != null ? Engine.TaskLogic(DXGame.Current) : null;
		return task == null || task.IsCompleted;
	}

	/// <summary>Every frame (Pump).</summary>
	private void RepairPump()
	{
		if (_repairR < 0)
		{
			return;
		}
		if (Party)
		{
			PartyRepairPump();
			return;
		}
		if (HostMode && Now - _repairStarted > RepairTimeoutMs)
		{
			RepairFail("it took too long");
			return;
		}
		if (_repairDumped || !AtHold())
		{
			return;
		}
		_repairDumped = true;
		var sw = System.Diagnostics.Stopwatch.StartNew();
		Dictionary<ulong, string> dump;
		try
		{
			dump = StateDump.Take();
		}
		catch (Exception e)
		{
			Log.Error("Repair: field dump failed", e);
			if (HostMode) RepairFail("the field dump failed");
			return;
		}
		Log.Info($"Repair: field dump of {dump.Count} entities at the end of tick {_repairR - 1} ({sw.ElapsedMilliseconds} ms)" + ResyncT);
		if (HostMode)
		{
			_repairMine = dump;
			TryRepair();
		}
		else
		{
			byte[] packed = StateDump.Pack(dump);
			SendDump(RepTheirs, _repairR - 1, packed);
			Log.Info($"Repair: sent this game's field dump to the host ({packed.Length / 1024} KB)");
		}
	}

	/// <summary>Report and repair messages. The party host identifies senders by connection, never by a slot in the packet.</summary>
	private void OnDesyncDump(BinaryReader r, PartyPeer sender = null)
	{
		byte kind = r.ReadByte();
		long tick = r.ReadInt64();
		int size = r.ReadInt32();
		if (size < 0 || size > MaxDumpBytes || size != r.BaseStream.Length - r.BaseStream.Position) return;
		if (kind == DumpSnap || kind == DumpDeep)
		{
			if (HostMode && (sender == null || sender.Slot == _reportSlot))
				OnDesyncMaterial(kind, tick, r.ReadBytes(size));
		}
		else if (!Party)
		{
			OnRepairMsg(kind, tick, r.ReadBytes(size));
		}
		else if (kind == PartyRepairKind && size >= 5)
		{
			OnPartyRepair(sender, tick, r.ReadInt32(), r.ReadByte(), r.ReadBytes(size - 5));
		}
		else if (kind == RepTestKey && sender?.InGame == true)
		{
			_testNudgeAt = Now;
		}
	}

	/// <summary>Two-player repair messages (OnDesyncDump, kinds 3 to 9).</summary>
	private void OnRepairMsg(byte kind, long tick, byte[] b)
	{
		switch (kind)
		{
		case RepHold:
			if (IsClient)
			{
				_repairR = tick;
				_repairDumped = false;
				_dumpTick = -1L;
				_repairStarted = Now;
				if (!_resyncClock.IsRunning) _resyncClock.Restart();
				Log.Info($"Co-op: REPAIR: the host holds the game at the end of tick {tick - 1}" + ResyncT);
				ShowNotice("CO-OP: out of step - repairing...", 10000, zh: "检测到失步，正在修复…");
			}
			break;
		case RepTheirs:
			if (HostMode && _repairR >= 0 && tick == _repairR - 1)
			{
				_repairTheirs = b;
				Log.Info($"Repair: the other player's field dump arrived ({b.Length / 1024} KB)" + ResyncT);
				TryRepair();
			}
			break;
		case RepData:
			if (IsClient && _repairR >= 0 && tick == _repairR - 1)
			{
				ApplyRepair(b);
			}
			break;
		case RepResult:
			if (HostMode && _repairR >= 0 && tick == _repairR - 1)
			{
				ulong theirs = BitConverter.ToUInt64(b, 0);
				string summary = b.Length > 8 ? System.Text.Encoding.UTF8.GetString(b, 8, b.Length - 8) : "";
				_myHashes.TryGetValue(tick, out var mine);
				if (theirs == mine)
				{
					RepairSucceeded(summary);
				}
				else
				{
					Log.Warn($"Repair: after the repair the other game's checksum of tick {tick} is {theirs:X16}, this one's {mine:X16} ({summary})");
					RepairFail("the games still differed after the repair");
				}
			}
			break;
		case RepDone:
			if (IsClient)
			{
				long from = _repairR;
				QuietAutoDelay();
				_repairR = -1L;
				Driver.RebuildPhysicsAt = from;
				// 0.13.8: recent paths are game state: a path found on one PC only (the unit that went out of step) would be reused
				// there for a nearby request and worked out afresh on the other PC - both forget them at the same point
				int forgotten = Paths.ClearCache();
				Log.Info($"Repair: {forgotten} recent paths forgotten (both games)");
				_compareFrom = from;
				CoopFirstDesync = -1L;
				DesyncReset();
				string text = b.Length > 0 ? System.Text.Encoding.UTF8.GetString(b) : "";
				Log.Info("Co-op: REPAIRED - " + text + ResyncT);
				ShowNotice("CO-OP: repaired - back in sync (" + text + ")", 5000, zh: "已恢复同步，" + UiText.RepairSummary(text));
				_resyncClock.Reset();
			}
			break;
		case RepTestKey:
			if (HostMode)
			{
				_testNudgeAt = Now;
			}
			break;
		case RepAbort:
			if (IsClient)
			{
				QuietAutoDelay();
				_repairR = -1L;
				Log.Info("Co-op: the repair was given up - the host resyncs" + ResyncT);
			}
			break;
		}
	}

	/// <summary>
	/// Host, once both dumps are here: writes the desync report, finds the entities that differ (ignoring presentation
	/// state), adds their moving neighbours, and sends their state with the level state and the grid (kind 5).
	/// Gives up if an entity exists on one PC only, since the repair can't create or remove entities.
	/// </summary>
	private void TryRepair()
	{
		if (!HostMode || _repairR < 0 || _repairMine == null || _repairTheirs == null)
		{
			return;
		}
		try
		{
			SendDump(RepData, _repairR - 1, BuildCorrections(_repairTheirs, true, out _repairCount));
		}
		catch (Exception e)
		{
			Log.Error("Repair: building corrections failed", e);
			RepairFail(e.Message);
		}
	}

	/// <summary>Compare one peer to the held host. Only the first diverging peer supplies the desync report.</summary>
	private byte[] BuildCorrections(byte[] packed, bool report, out int count)
	{
		var theirs = StateDump.Unpack(packed);
		if (report)
		{
			try
			{
				_myDeep = _repairMine;
				_theirDeep = packed;
				_myDeepTick = _theirDeepTick = _repairR - 1;
				WriteReport(theirs);
			}
			catch (Exception e)
			{
				Log.Warn("Repair: the desync report failed: " + e.Message);
			}
		}
		var onlyMine = _repairMine.Keys.Where(k => !theirs.ContainsKey(k)).ToList();
		var onlyTheirs = theirs.Keys.Where(k => !_repairMine.ContainsKey(k)).ToList();
		if (onlyMine.Count > 0 || onlyTheirs.Count > 0)
		{
			Log.Info($"Repair: {onlyMine.Count} entities exist only here, {onlyTheirs.Count} only on the other PC (first: {string.Join(", ", onlyMine.Concat(onlyTheirs).Take(5).Select(i => i.ToString("X")))})");
			throw new InvalidDataException("units exist on one PC only (the repair can't create or remove units)");
		}
		List<ulong> ids = _repairMine.Where(kv => theirs[kv.Key] != kv.Value && SimOnly(theirs[kv.Key]) != SimOnly(kv.Value)).Select(kv => kv.Key).ToList();
		int visualOnly = _repairMine.Count(kv => theirs[kv.Key] != kv.Value) - ids.Count;
		if (visualOnly > 0)
		{
			Log.Info($"Repair: {visualOnly} more entities differ only in presentation state (sprites, animation scripts) - left as they are");
		}
		int neighbours = Cfg.RepairNeighbours ? AddNeighbours(ids) : 0;
		var sw = System.Diagnostics.Stopwatch.StartNew();
		byte[] state = StateSync.Capture(new HashSet<ulong>(ids));
		byte[] level = _repairLevel ??= LevelBytes();
		byte[] grid = _repairGrid ??= GridSync.Capture();
		count = ids.Count;
		Log.Info($"Repair: {ids.Count - neighbours} entities differ, {neighbours} units next to them sent too ({string.Join(", ", ids.Take(8).Select(i => i.ToString("X")))}{(ids.Count > 8 ? ", ..." : "")}); sending their state ({state.Length / 1024} KB), the level state and the grid (captured in {sw.ElapsedMilliseconds} ms)" + ResyncT);
		return PackCorrections(state, level, grid);
	}

	private static byte[] PackCorrections(byte[] state, byte[] level, byte[] grid)
	{
		using (var ms = new MemoryStream())
		{
			using (var w = new BinaryWriter(ms))
			{
				w.Write(state.Length); w.Write(state);
				w.Write(level.Length); w.Write(level);
				w.Write(grid.Length); w.Write(grid);
			}
			return ms.ToArray();
		}
	}

	/// <summary>Client: applies the host's corrections and sends back the new checksum of R-1 with a summary (kind 6).</summary>
	private void ApplyRepair(byte[] b)
	{
		var sw = System.Diagnostics.Stopwatch.StartNew();
		string summary;
		ulong hash = 0;
		try
		{
			hash = ApplyCorrections(b, out summary);
		}
		catch (Exception e)
		{
			Log.Error("Repair: applying the host's state failed", e);
			summary = "applying failed: " + e.Message;
		}
		Log.Info($"Repair applied in {sw.ElapsedMilliseconds} ms: {summary}; checksum of tick {_repairR - 1} now {hash:X16}" + ResyncT);
		CoopNote("repair applied: " + summary);
		byte[] text = System.Text.Encoding.UTF8.GetBytes(summary.Length > 2000 ? summary.Substring(0, 2000) : summary);
		byte[] payload = new byte[8 + text.Length];
		BitConverter.GetBytes(hash).CopyTo(payload, 0);
		text.CopyTo(payload, 8);
		SendDump(RepResult, _repairR - 1, payload);
	}

	private ulong ApplyCorrections(byte[] b, out string summary, bool complete = false)
	{
		using var r = new BinaryReader(new MemoryStream(b));
		byte[] ReadPart()
		{
			int len = r.ReadInt32();
			if (len < 0 || len > r.BaseStream.Length - r.BaseStream.Position)
				throw new InvalidDataException("Invalid repair data length");
			return r.ReadBytes(len);
		}
		byte[] state = ReadPart(), level = ReadPart(), grid = ReadPart();
		if (r.BaseStream.Position != r.BaseStream.Length)
			throw new InvalidDataException("Unexpected trailing repair data");
		if (_memoryRound && (level.Length < 8 || BitConverter.ToInt64(level, 0) != _heldNextId ||
			SimContext.NextId != _heldNextId)) throw new InvalidDataException("memory repair cannot change the ID counter");
		string s1 = StateSync.Apply(state, complete, out int missing, out int extra);
		if (Party && missing > 0) throw new InvalidDataException($"{missing} units missing here");
		if (complete && extra > 0) throw new InvalidDataException($"{extra} units only here");
		string s2 = ApplyLevel(level);
		string s3 = _memoryRound && !complete && grid.Length == 0 ? "matched at hold" : GridSync.CompareAndApply(grid, apply: true);
		summary = $"units: {s1}; level: {s2}; grid: {s3}";
		if (missing > 0) summary = $"{missing} units missing here; " + summary;
		return Checksum.Take(_repairR - 1).Hash;
	}

	/// <summary>
	/// Host: the checksums are equal again. Rebuilds physics at R, clears the path cache, restarts the comparison from R,
	/// tells the client (kind 7) and commits the ticks up to R-1 + delay so both games can go on.
	/// </summary>
	private void RepairSucceeded(string summary)
	{
		long from = _repairR;
		double secs = (Now - _repairStarted) / 1000.0;
		string text = $"{_repairCount} unit{(_repairCount == 1 ? "" : "s")} repaired in {secs:F1} s";
		Repairs++;
		_lastRepairAt = Now;
		RepairReset();
		Driver.RebuildPhysicsAt = from;
		// 0.13.8: recent paths are game state: a path found on one PC only (the unit that went out of step) would be reused
		// there for a nearby request and worked out afresh on the other PC - both forget them at the same point
		int forgotten = Paths.ClearCache();
		Log.Info($"Repair: {forgotten} recent paths forgotten (both games)");
		_compareFrom = from;
		CoopFirstDesync = -1L;
		DesyncReset();
		Log.Info($"Co-op: REPAIRED ({text}); the game goes on from tick {from}; the other game: {summary}" + ResyncT);
		CoopNote("REPAIRED: " + text);
		ShowNotice("CO-OP: repaired - back in sync (" + text + ")", 5000, zh: "已恢复同步，" + UiText.RepairSummary(text));
		_resyncClock.Reset();
		byte[] t = System.Text.Encoding.UTF8.GetBytes(text);
		_peer?.Send(MsgType.DesyncDump, delegate(BinaryWriter w)
		{
			w.Write(RepDone);
			w.Write(from);
			w.Write(t.Length);
			w.Write(t);
		});
		// after RepDone (the same stream, so the other game knows of the physics rebuild before it can run tick R)
		// this player commits only while it runs a tick, and it stopped committing at R-1: commit up to R-1 + delay now
		// (the ticks in between empty), or neither game could run tick R
		if (Lock is Lockstep ls)
		{
			var (ct, cmds) = ls.CommitFor(from - 1);
			if (ct >= 0)
			{
				SendCommit(ct, cmds);
			}
		}
	}

	/// <summary>Host: gives up the repair, tells the client (kind 8) and starts a full resync.</summary>
	private void RepairFail(string why)
	{
		Log.Warn("Co-op: repair given up: " + why + " - full resync" + ResyncT);
		CoopNote("repair given up: " + why);
		_lastRepairAt = Now;
		RepairReset();
		_peer?.Send(MsgType.DesyncDump, delegate(BinaryWriter w)
		{
			w.Write(RepAbort);
			w.Write(0L);
			w.Write(0);
		});
		HostResync($"the states differed from tick {CoopFirstDesync}; the repair didn't work: {why}");
	}

	// ---------------------------------------------------------------------------------------- level state

	/// <summary>0.14.0: a level-state field's key, the same on GOG and Steam (the obfuscated names differ; the field order doesn't).</summary>
	private static string LevelKey(FieldInfo f) => G.NeutralTypeName(f.DeclaringType) + "::" + G.NeutralFieldName(f) + ":" + f.FieldType.Name;

	/// <summary>The level state's primitive fields (all classes in its hierarchy), sorted by their build-neutral key so both PCs agree on the order.</summary>
	private static FieldInfo[] _levelFields;

	private static FieldInfo[] LevelFields(object ls)
	{
		if (_levelFields == null)
		{
			var list = new List<FieldInfo>();
			for (Type t = ls.GetType(); t != null && t != typeof(object); t = t.BaseType)
			{
				list.AddRange(t.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
					.Where(f => f.FieldType.IsPrimitive && f.FieldType != typeof(IntPtr) && f.FieldType != typeof(UIntPtr)));
			}
			_levelFields = list.OrderBy(LevelKey, StringComparer.Ordinal).ToArray();
		}
		return _levelFields;
	}

	/// <summary>0.13.6: the units within 3 tiles of a unit that differs are sent too: they touch it (physics pushes,
	/// targets), so a difference too small to show yet can be in them. Only units that move.</summary>
	private int AddNeighbours(List<ulong> ids)
	{
		const int R = 3;
		var cells = new HashSet<long>();
		DXGame g = DXGame.Current;
		foreach (ulong id in ids)
		{
			DXEntity e = g.GetEntityByID(id);
			if (e == null || e.Disposed)
			{
				continue;
			}
			int cx = (int)Math.Floor(e.Position.X), cy = (int)Math.Floor(e.Position.Y);
			for (int dx = -R; dx <= R; dx++)
			{
				for (int dy = -R; dy <= R; dy++)
				{
					cells.Add(((long)(cx + dx) << 32) | (uint)(cy + dy));
				}
			}
		}
		if (cells.Count == 0)
		{
			return 0;
		}
		var have = new HashSet<ulong>(ids);
		int added = 0;
		foreach (DXEntity e in Engine.Entities(g))
		{
			if (e == null || e.Disposed || have.Contains(e.ID) || SimContext.IsPrivate(e.ID) || !Hud.ZXEntityType.IsInstanceOfType(e) || (!_memoryRound && !_repairMine.ContainsKey(e.ID)))
			{
				continue;
			}
			if (e.PhysicalType == DXBodyType.Static || e.PhysicalType == 0)
			{
				continue;
			}
			long key = ((long)(int)Math.Floor(e.Position.X) << 32) | (uint)(int)Math.Floor(e.Position.Y);
			if (cells.Contains(key))
			{
				ids.Add(e.ID);
				have.Add(e.ID);
				added++;
				if (added >= 500)
				{
					break;
				}
			}
		}
		return added;
	}

	/// <summary>The colony's numbers (every primitive field of the level state), its noise grid and the next id.</summary>
	private static byte[] LevelBytes(bool includeActivity = true)
	{
		int savedActing = Ownership.Enter(0);
		try
		{
			return LevelBytes0(includeActivity);
		}
		finally
		{
			Ownership.Restore(savedActing);
		}
	}

	private static byte[] LevelBytes0(bool includeActivity)
	{
		object ls = Hud.LevelState();
		using var ms = new MemoryStream();
		using (var w = new BinaryWriter(ms))
		{
			w.Write(SimContext.NextId);
			FieldInfo[] fs = ls == null ? new FieldInfo[0] : LevelFields(ls);
			w.Write(fs.Length);
			foreach (FieldInfo f in fs)
			{
				w.Write(LevelKey(f));
				object v = f.GetValue(ls);
				w.Write(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "");
				w.Write(f.FieldType == typeof(float) ? BitConverter.ToInt32(BitConverter.GetBytes((float)v), 0)
					: f.FieldType == typeof(double) ? BitConverter.DoubleToInt64Bits((double)v) : 0L);
			}
			int[,] act = includeActivity ? Checksum.Activity(ls) : null;
			if (act == null)
			{
				w.Write(-1);
			}
			else
			{
				w.Write(act.GetLength(0)); w.Write(act.GetLength(1));
				foreach (int x in act) w.Write(x);
			}
			// mc15: the other players' colony numbers
			int players = Colonies.On ? Colonies.Players : 1;
			w.Write(players);
			for (int p = 1; p < players; p++)
			{
				var vals = Colonies.PlayerValues(p).ToList();
				w.Write(vals.Count);
				foreach (var v in vals)
				{
					w.Write(v.name);
					w.Write(Convert.ToString(v.value, System.Globalization.CultureInfo.InvariantCulture) ?? "");
					w.Write(v.f.FieldType == typeof(float) ? BitConverter.ToInt32(BitConverter.GetBytes((float)v.value), 0) : 0L);
				}
			}
		}
		return ms.ToArray();
	}

	/// <summary>
	/// Applies <see cref="LevelBytes"/> from the host: NextId, each level-state field (floats and doubles by their exact
	/// bits, the rest from text) and the noise grid. Returns what was corrected, or "the same".
	/// </summary>
	private static string ApplyLevel(byte[] b)
	{
		int savedActing = Ownership.Enter(0);
		try
		{
			return ApplyLevel0(b);
		}
		finally
		{
			Ownership.Restore(savedActing);
		}
	}

	private static string ApplyLevel0(byte[] b)
	{
		object ls = Hud.LevelState();
		if (ls == null) return "no level state here";
		int changed = 0;
		var names = new List<string>();
		using (var r = new BinaryReader(new MemoryStream(b)))
		{
			long nextId = r.ReadInt64();
			if (SimContext.NextId != nextId) { names.Add($"NextId {SimContext.NextId}->{nextId}"); SimContext.NextId = nextId; changed++; }
			var byName = LevelFields(ls).ToDictionary(LevelKey);
			int n = r.ReadInt32();
			for (int i = 0; i < n; i++)
			{
				string name = r.ReadString(); string text = r.ReadString(); long bits = r.ReadInt64();
				if (!byName.TryGetValue(name, out var f)) continue;
				object v;
				if (f.FieldType == typeof(float)) v = BitConverter.ToSingle(BitConverter.GetBytes((int)bits), 0);
				else if (f.FieldType == typeof(double)) v = BitConverter.Int64BitsToDouble(bits);
				else if (f.FieldType == typeof(bool)) v = text == "True";
				else if (f.FieldType == typeof(char)) v = text.Length > 0 ? text[0] : '\0';
				else v = Convert.ChangeType(text, f.FieldType, System.Globalization.CultureInfo.InvariantCulture);
				object cur = f.GetValue(ls);
				if (!Equals(cur, v))
				{
					f.SetValue(ls, v);
					changed++;
					if (names.Count < 12) names.Add(G.ReadableFieldName("ZX.ZXLevelState", f.Name) + $" {cur}->{v}");
				}
			}
			int d0 = r.ReadInt32();
			if (d0 >= 0)
			{
				int d1 = r.ReadInt32();
				int[,] act = Checksum.Activity(ls);
				int diff = 0;
				bool same = act != null && act.GetLength(0) == d0 && act.GetLength(1) == d1;
				for (int i = 0; i < d0; i++)
					for (int j = 0; j < d1; j++)
					{
						int x = r.ReadInt32();
						if (same && act[i, j] != x) { act[i, j] = x; diff++; }
					}
				if (diff > 0) { names.Add($"noise grid cells x{diff}"); changed++; }
			}
			// mc15: the other players' colony numbers
			if (r.BaseStream.Position < r.BaseStream.Length)
			{
				int players = r.ReadInt32();
				for (int p = 1; p < players; p++)
				{
					var mine = Colonies.PlayerValues(p).ToDictionary(x => x.name);
					object lsP = Colonies.StateOf(p);
					int cnt = r.ReadInt32();
					for (int i = 0; i < cnt; i++)
					{
						string name = r.ReadString(); string text = r.ReadString(); long bits = r.ReadInt64();
						if (lsP == null || !mine.TryGetValue(name, out var cur)) continue;
						FieldInfo f = cur.f;
						object v;
						try
						{
							if (f.FieldType == typeof(float)) v = BitConverter.ToSingle(BitConverter.GetBytes((int)bits), 0);
							else if (f.FieldType == typeof(int)) v = int.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
							else continue;
						}
						catch { continue; }
						if (!Equals(cur.value, v))
						{
							f.SetValue(lsP, v);
							changed++;
							if (names.Count < 12) names.Add($"player {p} " + G.ReadableFieldName("ZX.ZXLevelState", f.Name) + $" {cur.value}->{v}");
						}
					}
				}
			}
		}
		return changed == 0 ? "the same" : $"{changed} corrected ({string.Join(", ", names)})";
	}
}
