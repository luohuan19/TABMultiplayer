using System;
using System.IO;
using System.Linq;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

// Experimental, opt-in. All messages on the same ordered stream as InputN. A single
// non-host client at a time may rebuild from the most recent successful game start.
public sealed partial class Session
{
	private const int BackgroundCapability = 0x31434254; // TBC1
	private enum Recovery : byte { Stop = 1, Stopped, Suspend, Proof, Resume, Abort, Progress, QuickAt, UseSave }

	private int _recoveryRound;
	private bool _canCatchUp;
	private string _recoveryFailure;
	private PartyPeer _candidate, _recovering;
	private long _candidateTick;
	private double _candidateSince;
	private CatchUpAttempt _attempt;
	private long _detachedAt;
	private PartyPeer _observing;
	private long _observedThrough;
	private int _observedCount;

	private CatchUpJournal _journal;
	private CatchUpReplay _replay;
	private int _stoppingRound;
	private long _returnAt = -1;
	private bool _hostPaused;
	private long _lastHostTick = -1;
	private long _lastLocalTick = -1;
	private double _progressAt;
	internal bool CatchingUp => _stoppingRound != 0;
	private LockstepN LiveParty => _replay?.Live ?? Lock as LockstepN;

	private void ClearBackground()
	{
		ResetCheckpoints();
		ResetMemoryMode();
		_quick = null;
		_candidate = _recovering = _observing = null;
		_attempt = null;
		_canCatchUp = false;
		_recoveryFailure = null;
		_journal = null;
		_replay = null;
		_stoppingRound = 0;
		_hostPaused = false;
		_lastHostTick = _lastLocalTick = _returnAt = -1;
		_progressAt = 0;
	}

	private void BeginBackground()
	{
		ClearBackground();
		if (!Party || !Cfg.BackgroundCatchUp || !Cfg.Repair || Cfg.ChecksumInterval != 1 ||
			Ownership.On || Colonies.On || MixedBuilds) return;
		BeginMemoryMode();
		if (Cfg.MemoryRepair && !_memoryArmed) return;
		if (IsClient)
		{
			_journal = new CatchUpJournal();
			if (Cfg.RollingCheckpoints && !_memoryArmed)
				_checkpoints = new CheckpointWindow(Cfg.TestCheckpoint ? 100 : CheckpointWindow.Interval);
			return;
		}
		_canCatchUp = Cfg.AutoResync && InGame.Count() >= 2 && InGame.All(p => p.CanCatchUp);
		Log.Info("Background catch-up: " + (_canCatchUp ? "armed" : "unavailable for this roster"));
		if (_canCatchUp && !Cfg.NoQuickRepair)
			Log.Info($"Quick repair available for {InGame.Count(p => p.CanQuickRepair)}/{InGame.Count()} clients");
	}

	private void SendRecovery(Recovery op, int round, int slot, long tick, ulong value = 0, PartyPeer target = null)
	{
		void Write(BinaryWriter w)
		{
			w.Write(_cSeed);
			w.Write(round);
			w.Write((byte)op);
			w.Write((byte)slot);
			w.Write(tick);
			w.Write(value);
		}
		if (!HostMode) _peer.Send(MsgType.CatchUp, Write);
		else if (target != null) target.P.Send(MsgType.CatchUp, Write);
		else PartyBroadcast(MsgType.CatchUp, Write);
	}

	private void OnRecovery(BinaryReader r, PartyPeer sender = null)
	{
		if (!Party || !Cfg.BackgroundCatchUp || r.BaseStream.Length - r.BaseStream.Position != 30 ||
			r.ReadUInt64() != _cSeed) return;
		int round = r.ReadInt32();
		var op = (Recovery)r.ReadByte();
		int slot = r.ReadByte();
		long tick = r.ReadInt64();
		ulong value = r.ReadUInt64();
		if (slot < 1 || slot > 7 || round < 1) return;
		if (HostMode)
		{
			if (sender == null || sender != _recovering || sender.Slot != slot ||
				_attempt == null || _attempt.Round != round || State != SessionState.Running) return;
			HostRecoveryMessage(op, tick, value);
			return;
		}
		if (!IsClient || LiveParty == null) return;
		try { ClientRecoveryMessage(op, round, slot, tick, value); }
		catch (Exception ex)
		{
			if (slot == Me && CatchingUp) FailClientRecovery(ex.Message);
			else throw;
		}
	}

	// Do not pick the first machine to report a hash until every other active
	// machine agrees with the host on that same tick. Normal gameplay continues.
	private bool DeferForCatchUp(PartyPeer p, long tick)
	{
		if (_recovering == p || _candidate == p) return true;
		_observing = null;
		if (_recovering != null)
		{
			RequestRecoveryReload("another player diverged");
			return true;
		}
		if (_candidate != null)
		{
			_candidate = null;
			_canCatchUp = false;
		}
		if (!_canCatchUp || _repairR >= 0 || _resyncAt > 0 || CoopFirstDesync >= 0 ||
			!p.CanCatchUp || !p.InGame || EndGame.Active) return false;
		_candidate = p;
		_candidateTick = tick;
		_candidateSince = Now;
		return true;
	}

	private void HostRecoveryPump()
	{
		if (State != SessionState.Running || !(Lock is LockstepN ls)) return;
		if (_candidate != null)
		{
			var p = _candidate;
			var peers = InGame.ToList();
			bool ready = peers.All(x => x.Hashes.ContainsKey(_candidateTick));
			if (!ready && Now - _candidateSince < 1000) return;
			_candidate = null;
			_canCatchUp = false; // rearm only after a successful return with a stable live stream
			if (!peers.Contains(p)) return;
			if (!ready || peers.Count < 2 || peers.Count + 1 != ls.Players.Length ||
				!_myHashes.TryGetValue(_candidateTick, out var hash) ||
				peers.Any(x => x != p && x.Hashes[_candidateTick] != hash))
			{
				PartyCompare(p, _candidateTick);
				return;
			}
			_recovering = p;
			_attempt = new CatchUpAttempt(++_recoveryRound, p.Slot, _candidateTick, Now);
			SendRecovery(Recovery.Stop, _attempt.Round, p.Slot, _candidateTick, target: p);
			Log.Warn($"Background catch-up: {p.Label} alone differed at tick {_candidateTick}");
		}
		if (_attempt == null || EndGame.Active) return;
		if (_memoryArmed && _quick != null)
		{
			if (DXVision.DXGame.Current.Paused) _quick.Since = Now;
			else if (Now - _quick.Since >= MemoryLimitMs) RequestRecoveryReload("quick verification exceeded 5 s");
		}
		if (_attempt.Mismatches >= CatchUpAttempt.MaxMismatches) RequestRecoveryReload("persistent mismatch after replay");
		if (_attempt.Expired(Now)) RequestRecoveryReload("time limit");
		// Pump precedes the host's CanRun. With one frame of delay the client
		// cannot produce this commit until it executes ReturnAt - 1.
		else if (_attempt.ReturnAt >= 0 && ls.NextTick >= _attempt.ReturnAt)
			RequestRecoveryReload("missed first commit deadline");

		// A mismatch can be detected by Deferred.RunDue during a tick. End this
		// session only here, after draining messages and before the next Step.
		if (_recoveryFailure == null || !InLevel() || !_recovering.P.Connected) return;
		string reason = $"background catch-up failed for slot {_attempt.Slot} from tick {_attempt.Difference}: {_recoveryFailure}";
		_partyStats?.BackgroundResult(Now - _attempt.Since, false);
		_attempt = null;
		_recovering = null;
		_recoveryFailure = null;
		HostResync(reason, PartyReload.Desync);
	}

	private void HostRecoveryMessage(Recovery op, long tick, ulong value)
	{
		if (_recoveryFailure != null) return;
		var a = _attempt;
		var ls = (LockstepN)Lock;
		if (op == Recovery.Abort) { RequestRecoveryReload("client could not replay"); return; }
		if (a.Expired(Now)) { RequestRecoveryReload("time limit"); return; }
		if (op == Recovery.Progress)
		{
			a.Progress(tick, ls.NextTick - 1, Now);
			return;
		}
		if (op == Recovery.Stopped && a.Cut < 0)
		{
			if (!a.Detach(ls, tick)) { RequestRecoveryReload("commit boundary mismatch"); return; }
			_detachedAt = ls.NextTick;
			if (_recovering.CanQuickRepair && !Cfg.NoQuickRepair)
			{
				// Both machines can have started physics for their current tick. Use a fresh one.
				long at = Math.Max(ls.NextTick + 1, a.Cut - ls.Delay + 2);
				_quick = new QuickAttempt(at, a.Difference, Now);
				SendRecovery(Recovery.QuickAt, a.Round, a.Slot, at, (ulong)a.Difference, _recovering);
			}
			SendRecovery(Recovery.Suspend, a.Round, a.Slot, a.Cut, (ulong)a.Difference);
			CoopNote($"Background catch-up detached slot {a.Slot} through {tick}, host tick {_detachedAt}");
			if (_quick == null) ShowNotice(_recovering.Label + " is catching up. Play continues.", 6000,
				zh: _recovering.DisplayLabel + " 正在追帧，其他玩家可继续游戏。");
		}
		else if (op == Recovery.UseSave && _quick != null && tick == _quick.At && a.ReturnAt < 0)
		{
			// All proofs preceding this acknowledgement were for the in-memory state.
			_quick = null;
			a.RestartProof();
			_partyStats?.QuickFallback();
			Log.Info($"Quick repair fallback to local save for slot {a.Slot}");
			ShowNotice(_recovering.Label + " is catching up. Play continues.", 6000, zh: _recovering.DisplayLabel + " 正在追帧，其他玩家可继续游戏。");
		}
		else if (op == Recovery.Proof)
		{
			if (_quick != null && (_quick.Failure != null || !_quick.Sent || tick < _quick.At)) return;
			if (!a.Prove(a.Slot, a.Round, tick, value, ls.NextTick - 1, _myHashes))
			{
				if (_quick != null && a.Mismatches > 0)
				{
					_quick.Failure = "post-repair mismatch";
					SendRecovery(Recovery.UseSave, a.Round, a.Slot, _quick.At, target: _recovering);
				}
				return;
			}
			long first = a.Schedule(ls);
			if (first < 0) { RequestRecoveryReload("unsafe return tick"); return; }
			SendRecovery(Recovery.Resume, a.Round, a.Slot, a.Cut, (ulong)first);
			Log.Info($"Background catch-up verified slot {a.Slot} at {tick}, first new input {first}");
		}
	}

	// While stopping, accept the rest of the ordered commits up to Stopped. After
	// detachment the host admits only the first commit at the agreed return tick.
	private bool AdmitRecoveryInput(PartyPeer p, long tick)
	{
		if (p != _recovering) return true;
		if (_recoveryFailure != null) return false;
		if (_attempt.Cut < 0) return true;
		var a = _attempt;
		if (a.ReturnAt < 0 || tick != a.ReturnAt || a.Expired(Now)) return false;
		CoopNote($"Background catch-up returned slot {p.Slot} at {tick}, host advanced {Lock.NextTick - _detachedAt} ticks in {(Now - a.Since) / 1000:F1} s");
		_partyStats?.BackgroundResult(Now - a.Since, true, _quick != null);
		p.Hashes.Clear();
		p.FirstDesync = -1;
		_observing = p;
		_observedThrough = tick - 1;
		_observedCount = 0;
		if (_quick != null)
		{
			CoopNote($"Quick repair returned slot {p.Slot} without loading, first input after {Now - a.Since:F0} ms");
			_quick = null;
		}
		else ShowNotice(p.Label + " caught up and rejoined.", 5000, zh: p.DisplayLabel + " 已追上进度，重新加入游戏。");
		_attempt = null;
		_recovering = null;
		return true;
	}

	private void ObserveReturn(PartyPeer p, long tick)
	{
		if (_observing != p || tick <= _observedThrough) return;
		_observedCount = tick == _observedThrough + 1 ? _observedCount + 1 : 1;
		_observedThrough = tick;
		if (_observedCount < 120) return;
		_observing = null;
		Log.Info($"Background catch-up stable after 120 ticks for slot {p.Slot} at tick {tick}");
		_canCatchUp = InGame.Count() >= 2 && InGame.All(x => x.CanCatchUp);
	}

	// Keep the original connection and roster for the ordinary host save.
	private void RequestRecoveryReload(string why)
	{
		if (_recoveryFailure != null) return;
		_recoveryFailure = why;
		Log.Warn($"Background catch-up failed for slot {_attempt.Slot}: {why}. Resyncing the party.");
	}

	private void RecoveryPeerLeft(PartyPeer p)
	{
		if (_candidate == p) _candidate = null;
		if (_observing == p) _observing = null;
		if (p.InGame) _canCatchUp = false;
		if (_recovering == p)
		{
			// Reloading cannot include a disconnected player. The ordinary
			// mid-game join handler resyncs everyone when they reconnect.
			_recoveryFailure = null;
			_quick = null;
			_partyStats?.BackgroundDisconnected(Now - _attempt.Since);
			_recovering = null;
			_attempt = null;
		}
	}
}
