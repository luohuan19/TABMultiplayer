using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// A 3+ player repair stops everyone before tick R. Each client checks its held state against the host.
/// Matching clients acknowledge immediately. Others send a dump and verify their own correction.
/// Only the host can release the hold, after every member of the original roster has verified.
/// </summary>
public sealed partial class Session
{
	private PartyStability _partyStats;
	private const int PartyRepairCapability = 0x31525054; // "TPR1" in the optional Hello extension
	private const int LevelRepairCapability = 0x314C5054; // "TPL1" after TPR1
	private const byte PartyRepairKind = 10, RepCheck = 10;
	// A new host advertises one in-memory retry in the optional Hold payload.
	// Older clients ignore it, and a new client never sends Retry to an old host.
	private const byte RepRetry = 11, RepSnapshot = 12;
	private const byte RepAskLevel = 13, RepLevel = 14;
	private const double PartyMaxHoldMs = 30000.0;
	private const double PartyRepeatWindowMs = 20000.0;
	private const int PartyCorrectionsPerWindow = 2;

	private enum RepairPhase { Waiting, Level, Correcting, Retrying, Verified, Failed }

	private readonly Dictionary<PartyPeer, RepairPhase> _repairPeers = new Dictionary<PartyPeer, RepairPhase>();
	private RepairPhase _clientPhase;
	private ulong? _heldHash;
	private ulong? _heldEntities;
	private long _heldNextId;
	private int _heldCount;
	private byte[] _levelNumbers;
	private int _levelOnly, _snapshotsSent;
	private readonly HashSet<PartyPeer> _correctedPeers = new HashSet<PartyPeer>();
	private readonly Dictionary<int, List<double>> _partyRepairHistory = new Dictionary<int, List<double>>();
	private bool _retryOffered;
	private byte[] _partySnapshot;
	private double _partyProgress;
	// Survives resyncs. A late background send for an earlier game can have the same tick.
	private int _partyRound;

	/// <summary>Compares each player to the host. Only the first mismatch starts a repair or schedules a resync.</summary>
	private void PartyCompare(PartyPeer pp, long tick)
	{
		if (!pp.InGame || tick < _compareFrom || !_myHashes.TryGetValue(tick, out var value) || !pp.Hashes.TryGetValue(tick, out var value2))
		{
			return;
		}
		pp.Compared++;
		CoopCompared = Math.Max(CoopCompared, pp.Compared);
		if (tick % 300 == 0L)
		{
			foreach (long item in pp.Hashes.Keys.Where((long k) => k < tick - 600).ToList())
			{
				pp.Hashes.Remove(item);
			}
		}
		bool comparable = CanCompareUnits(pp, tick, out bool unitDiff);
		if (value == value2 && !unitDiff)
		{
			ObserveMemoryRepair(pp, tick, comparable);
			ObserveReturn(pp, tick);
			return;
		}
		if (_memoryStable.Count > 0) _memoryStable.Clear();
		if (pp.FirstDesync >= 0) return;
		// Detach only for a single, confirmed numbers-only difference. Changing a
		// unit requires a common physics boundary while every source is still live.
		if (_memoryArmed && _recovering == null &&
			(unitDiff || !comparable || !pp.CanQuickRepair || Cfg.NoQuickRepair))
		{
			_candidate = null;
			_observing = null;
		}
		else if (DeferForCatchUp(pp, tick)) return;
		pp.FirstDesync = tick;
		if (CoopFirstDesync < 0)
		{
			CoopFirstDesync = tick;
			QuietAutoDelay();
			if (!_memoryArmed) PartyDesyncDetected(pp, tick);
		}
		string text = $"DESYNC: {pp.Label}'s state first differs from the host's at tick {tick}";
		CoopNote(text);
		Log.Warn("Co-op: " + text);
		if (Cfg.AutoResync)
		{
			if (_repairR >= 0 || _resyncAt > 0.0 || StartRepair(tick)) return;
			_resyncAt = Now + 3000.0;
			ShowNotice("CO-OP " + text + " - resyncing in 3 s", 10000, zh: $"{pp.DisplayLabel} 从第 {tick} 帧开始失步，3 秒后重新同步");
		}
		else
		{
			ShowNotice("CO-OP " + text + ". Ctrl+Shift+R resyncs", 30000, zh: $"{pp.DisplayLabel} 从第 {tick} 帧开始失步，按 Ctrl+Shift+R 重新同步");
		}
	}

	private bool StartPartyRepair(LockstepN ls, long tick)
	{
		var peers = InGame.ToList();
		if (peers.Count == 0 || peers.Count + 1 != ls.Players.Length ||
			peers.Any(p => !p.CanRepairParty || !ls.IsIn(p.Slot)))
		{
			Log.Info("Co-op: party repair unavailable: a player is missing, on an older build or has repair disabled");
			return false;
		}
		foreach (var p in peers) _repairPeers.Add(p, RepairPhase.Waiting);
		_partyRound++;
		_memoryRound = _memoryArmed && peers.All(p => p.CanMemoryRepair);
		// Hold goes down each peer's ordered connection BEFORE the host's first commit for R.
		// No peer can already have run R. Commits queued while reaching R stay in LockstepN.
		HoldPartyAt(ls, ls.Committed(ls.Me) + 1);
		_partyStats?.Hold(Now, tick);
		SendPartyRepair(RepHold, _memoryRound ? new byte[] { RepRetry, RepUnits } : new byte[] { RepRetry });
		Log.Info($"Co-op: REPAIR: party of {peers.Count + 1} holding after tick {_repairR - 1} (desync at tick {tick})");
		return true;
	}

	private void HoldPartyAt(LockstepN ls, long from)
	{
		ls.HoldAt = _repairR = from;
		_partyProgress = _repairStarted = Now;
		_dumpTick = -1L;
		_reportDone = true;
		if (!_resyncClock.IsRunning) _resyncClock.Restart();
		if (_memoryRound) ShowNotice("Checking units with host...", 5000, zh: "正在与房主核对单位状态…");
		else ShowNotice("CO-OP: comparing all players and repairing...", 12000, zh: "正在比对并修复所有玩家的状态…");
	}

	private void ResetPartyRepair()
	{
		if (Lock is LockstepN ls) ls.HoldAt = long.MaxValue;
		_repairPeers.Clear();
		_clientPhase = RepairPhase.Waiting;
		_heldHash = null;
		_heldEntities = null;
		_levelNumbers = null;
		_levelOnly = _snapshotsSent = 0;
		_correctedPeers.Clear();
		_retryOffered = false;
		_partySnapshot = null;
		_memoryRound = false;
		_units = null;
	}

	// Legacy clients receive the original eight bytes. A shared colony can first
	// compare entity rows, without capturing every entity's field dump.
	private bool OfferLevel(PartyPeer p) => p.CanRepairLevel && !Colonies.On && !Ownership.On &&
		(!_partyRepairHistory.ContainsKey(p.Slot) || RecentPartyRepairs(p.Slot).Count == 0);

	private void SendHeldChecksums()
	{
		var snapshot = Checksum.Take(_repairR - 1);
		_heldHash = snapshot.Hash;
		_heldEntities = snapshot.EntityHash;
		_heldCount = snapshot.Count;
		_heldNextId = SimContext.NextId;
		if (_memoryRound) { SendUnitCheck(snapshot); return; }
		byte[] basic = BitConverter.GetBytes(snapshot.Hash);
		using var stream = new MemoryStream();
		using var w = new BinaryWriter(stream);
		w.Write(snapshot.Hash);
		w.Write(snapshot.EntityHash);
		w.Write(_heldNextId);
		w.Write(snapshot.Count);
		byte[] detail = stream.ToArray();
		foreach (var p in _repairPeers.Keys)
			SendPartyRepair(RepCheck, OfferLevel(p) ? detail : basic, p);
	}

	private void RequestEntityRepair()
	{
		_clientPhase = RepairPhase.Correcting;
		SendPartyRepair(RepTheirs, StateDump.Pack(StateDump.Take()));
	}

	// Do not count a healthy player or a discrepancy that vanished before the hold.
	// Count once per successful round, even when two patches were needed.
	private List<double> RecentPartyRepairs(int slot)
	{
		if (!_partyRepairHistory.TryGetValue(slot, out var times))
			_partyRepairHistory[slot] = times = new List<double>();
		double cutoff = Now - PartyRepeatWindowMs;
		times.RemoveAll(t => t <= cutoff);
		return times;
	}

	/// <summary>Only large, targeted dumps and corrections leave the main thread. Capture the exact peer and round.</summary>
	private void SendPartyRepair(byte op, byte[] data = null, PartyPeer to = null)
	{
		long from = _repairR;
		int round = _partyRound;
		int size = 5 + (data?.Length ?? 0);
		if (size > MaxDumpBytes) throw new InvalidDataException("Party repair exceeds the dump size limit");
		void Write(BinaryWriter w)
		{
			w.Write(PartyRepairKind);
			w.Write(from);
			w.Write(size);
			w.Write(round);
			w.Write(op);
			if (data != null) w.Write(data);
		}
		if (HostMode && to == null)
		{
			PartyBroadcast(MsgType.DesyncDump, Write);
			return;
		}
		Peer peer = HostMode ? to.P : _peer;
		if (op == RepData || op == RepTheirs || op == RepSnapshot || op == RepRows || op == RepPatch || op == RepFull)
		{
			Task.Run(() => peer.Send(MsgType.DesyncDump, Write));
		}
		else
		{
			peer.Send(MsgType.DesyncDump, Write);
		}
	}

	private void PartyRepairPump()
	{
		if (HostMode)
		{
			var lost = _repairPeers.Keys.FirstOrDefault(p => !p.InGame || !p.P.Connected || !_pp.Contains(p));
			if (EndGame.Active || lost != null)
			{
				PartyRepairFailed(EndGame.Active ? "game ended" : lost.Label + " left during repair");
				return;
			}
			if (PartyRepairExpired())
			{
				var waiting = _repairPeers.Where(kv => kv.Value != RepairPhase.Verified)
					.Select(kv => kv.Key.Label + " (" + kv.Value + ")");
				Log.Warn($"Party repair: host at tick {Lock?.NextTick}, hold {_repairR}, pending: {string.Join(", ", waiting)}");
				PartyRepairFailed("timed out waiting for the party");
				return;
			}
		}
		if (!AtHold()) return;
		try
		{
			if (HostMode)
			{
				if (!_heldHash.HasValue)
				{
					SendHeldChecksums();
					_partyProgress = Now;
				}
				else if (_repairPeers.Values.All(p => p == RepairPhase.Verified))
				{
					CheckHeldHost(Checksum.Take(_repairR - 1));
					string summary = $"{_correctedPeers.Count} of {_repairPeers.Count} clients corrected in {(Now - _repairStarted) / 1000.0:F1} s";
					SendPartyRepair(RepDone, Encoding.UTF8.GetBytes(summary));
					FinishPartyRepair(summary);
				}
			}
			else if (_heldHash.HasValue && _clientPhase == RepairPhase.Waiting)
			{
				var snap = Checksum.Take(_repairR - 1);
				if (_memoryRound) { VerifyOrRequest(snap, RepairPhase.Waiting); return; }
				if (snap.Hash == _heldHash.Value)
				{
					_clientPhase = RepairPhase.Verified;
					SendPartyRepair(RepResult, BitConverter.GetBytes(snap.Hash));
				}
				else if (_heldEntities == snap.EntityHash && snap.Count == _heldCount &&
					SimContext.NextId == _heldNextId && !Colonies.On && !Ownership.On)
				{
					_clientPhase = RepairPhase.Level;
					SendPartyRepair(RepAskLevel);
				}
				else RequestEntityRepair();
			}
		}
		catch (Exception e)
		{
			PartyRepairFailed(e.Message);
		}
	}

	// Only a real phase transition can extend the inactivity deadline.
	private bool PartyRepairExpired() => _memoryRound ? Now - _repairStarted >= MemoryLimitMs :
		Now - _partyProgress > RepairTimeoutMs || Now - _repairStarted > PartyMaxHoldMs;

	private void OnPartyRepair(PartyPeer sender, long from, int round, byte op, byte[] data)
	{
		if (State != SessionState.Running || !(Lock is LockstepN ls)) return;
		if (IsClient && Cfg.Repair && op == RepHold && _repairR < 0 && round > _partyRound && from >= ls.NextTick)
		{
			_partyRound = round;
			_memoryRound = _memoryArmed && data.Length == 2 && data[0] == RepRetry && data[1] == RepUnits;
			HoldPartyAt(ls, from);
			_retryOffered = data.Length == 1 && data[0] == RepRetry;
			Log.Info($"Co-op: REPAIR: party holding after tick {from - 1}");
			return;
		}
		if (_repairR < 0 || from != _repairR || round != _partyRound) return;
		try
		{
			if (HostMode)
			{
				if (sender == null || !_repairPeers.TryGetValue(sender, out var phase)) return;
				if (op == RepAbort) throw new InvalidDataException(sender.Label + " could not apply the repair");
				if (!_heldHash.HasValue || !AtHold() || phase == RepairPhase.Verified || PartyRepairExpired()) return;
				if (_memoryRound) { OnMemoryHost(sender, phase, op, data); return; }
				if (op == RepAskLevel && phase == RepairPhase.Waiting && data.Length == 0 && OfferLevel(sender))
				{
					_levelNumbers ??= LevelBytes(includeActivity: false);
					_repairPeers[sender] = RepairPhase.Level;
					_correctedPeers.Add(sender);
					_partyProgress = Now;
					Log.Info($"Party repair: sending colony numbers to {sender.Label} ({_levelNumbers.Length} bytes)");
					SendPartyRepair(RepLevel, _levelNumbers, sender);
				}
				else if (op == RepTheirs && (phase == RepairPhase.Waiting || phase == RepairPhase.Level))
				{
					if (RecentPartyRepairs(sender.Slot).Count >= PartyCorrectionsPerWindow)
						throw new InvalidDataException(sender.Label + " needs a third correction within 20 s");
					_repairMine ??= StateDump.Take();
					byte[] corrections = BuildCorrections(data, sender.Slot == _reportSlot, out int count);
					_repairPeers[sender] = RepairPhase.Correcting;
					_correctedPeers.Add(sender);
					_partyProgress = Now;
					Log.Info($"Party repair: sending {count} entities to {sender.Label}");
					SendPartyRepair(RepData, corrections, sender);
				}
				else if (op == RepRetry && phase == RepairPhase.Correcting && data.Length == 0)
				{
					// BuildCorrections has already compared both entity sets. The retry
					// includes every existing entity, even if its text dump looked identical.
					if (Checksum.Take(_repairR - 1).Hash != _heldHash.Value)
						throw new InvalidDataException("the host's state changed during the hold");
					_partySnapshot ??= PackCorrections(StateSync.Capture(), _repairLevel, _repairGrid);
					_repairPeers[sender] = RepairPhase.Retrying;
					_snapshotsSent++;
					_partyProgress = Now;
					Log.Info($"Party repair: retrying {sender.Label} with an in-memory snapshot ({_partySnapshot.Length / 1024} KB)");
					SendPartyRepair(RepSnapshot, _partySnapshot, sender);
				}
				else if (op == RepResult)
				{
					if (data.Length != 8 || BitConverter.ToUInt64(data, 0) != _heldHash.Value)
						throw new InvalidDataException(sender.Label + " still differs from the host");
					if (phase == RepairPhase.Level) _levelOnly++;
					_repairPeers[sender] = RepairPhase.Verified;
					_partyProgress = Now;
				}
				return;
			}
			if (_memoryRound && op != RepDone && op != RepAbort)
			{
				OnMemoryClient(op, data);
				return;
			}
			if (op == RepCheck && !_heldHash.HasValue && (data.Length == 8 || data.Length == 28))
			{
				_heldHash = BitConverter.ToUInt64(data, 0);
				if (data.Length == 28)
				{
					_heldEntities = BitConverter.ToUInt64(data, 8);
					_heldNextId = BitConverter.ToInt64(data, 16);
					_heldCount = BitConverter.ToInt32(data, 24);
				}
			}
			else if (op == RepLevel && _clientPhase == RepairPhase.Level && AtHold())
			{
				if (data.Length < 8 || BitConverter.ToInt64(data, 0) != _heldNextId || SimContext.NextId != _heldNextId)
				{
					RequestEntityRepair();
					return;
				}
				string changed = ApplyLevel(data);
				ulong hash = Checksum.Take(_repairR - 1).Hash;
				if (hash != _heldHash)
				{
					Log.Info("Party repair: colony numbers alone were insufficient, comparing entities");
					RequestEntityRepair();
					return;
				}
				_clientPhase = RepairPhase.Verified;
				Log.Info("Party repair colony verified: " + changed);
				SendPartyRepair(RepResult, BitConverter.GetBytes(hash));
			}
			else if (((op == RepData && _clientPhase == RepairPhase.Correcting) ||
				(op == RepSnapshot && _clientPhase == RepairPhase.Retrying)) && AtHold())
			{
				bool full = op == RepSnapshot;
				ulong hash = ApplyCorrections(data, out string summary, complete: full);
				Log.Info((full ? "Party repair snapshot applied: " : "Party repair applied: ") + summary);
				if (!full && hash != _heldHash && _retryOffered)
				{
					_clientPhase = RepairPhase.Retrying;
					SendPartyRepair(RepRetry);
					return;
				}
				_clientPhase = hash == _heldHash ? RepairPhase.Verified : RepairPhase.Failed;
				SendPartyRepair(RepResult, BitConverter.GetBytes(hash));
			}
			else if (op == RepDone && _clientPhase == RepairPhase.Verified)
			{
				FinishPartyRepair(Encoding.UTF8.GetString(data));
			}
			else if (op == RepAbort)
			{
				RepairReset();
			}
		}
		catch (Exception e)
		{
			PartyRepairFailed(e.Message);
		}
	}

	private void FinishPartyRepair(string summary)
	{
		if (HostMode)
		{
			if (_memoryRound)
			{
				Log.Info($"Memory repair verified at {_repairR - 1}: {_correctedPeers.Count} corrected, {_snapshotsSent} snapshots, {Now - _repairStarted:F0} ms");
				_memoryVerifiedFrom = _repairR;
				_memoryStable.Clear();
				foreach (var p in _repairPeers.Keys) _memoryStable[p] = _repairR - 1;
				_partyStats?.MemoryVerified(Now - _repairStarted);
				_canCatchUp = Cfg.AutoResync && InGame.Count() >= 2 && InGame.All(p => p.CanCatchUp);
			}
			_partyStats?.Repaired(Now, _repairR - 1, _correctedPeers.Count, _levelOnly, _snapshotsSent);
			Log.Info($"Party repair verified at tick {_repairR - 1}: corrected={_correctedPeers.Count} level={_levelOnly} snapshots={_snapshotsSent}");
		}
		Driver.RebuildPhysicsAt = _compareFrom = _repairR;
		Paths.ClearCache();
		CoopFirstDesync = -1L;
		foreach (var p in _correctedPeers) RecentPartyRepairs(p.Slot).Add(Now);
		foreach (var p in _repairPeers.Keys) p.FirstDesync = -1L;
		_resyncAt = 0;
		_lastRepairAt = Now;
		Repairs++;
		DesyncReset();
		RepairReset();
		CoopNote($"REPAIRED - {summary}, party resumes at tick {_compareFrom}");
		ShowNotice("CO-OP: back in sync - " + summary, 5000, zh: "已恢复同步，" + UiText.RepairSummary(summary));
		_resyncClock.Reset();
	}

	private void PartyRepairFailed(string reason)
	{
		Log.Warn("Party repair failed: " + reason);
		if (HostMode)
		{
			// Resync ends the running lockstep on every machine. Do not release a partially corrected party.
			if (EndGame.Active || !InLevel())
			{
				SendPartyRepair(RepAbort);
				RepairReset();
				return;
			}
			HostResync($"the states differed from tick {CoopFirstDesync}; party repair failed: {reason}", PartyReload.Desync);
		}
		else
		{
			_clientPhase = RepairPhase.Failed;
			SendPartyRepair(RepAbort);
		}
	}
}
