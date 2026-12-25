using System;
using System.IO;
using System.Linq;
using DXVision;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

public sealed partial class Session
{
	private void ClientRecoveryMessage(Recovery op, int round, int slot, long tick, ulong value)
	{
		var ls = LiveParty;
		if (op == Recovery.Stop && slot == Me && !CatchingUp && State == SessionState.Running && _repairR < 0)
		{
			if (round <= _recoveryRound) return;
			_recoveryRound = _stoppingRound = round;
			_returnAt = _lastLocalTick = -1;
			_progressAt = 0;
			_ordersStoppedAt = Now;
			_hostPaused = DXGame.Current.Paused;
			// Stop at the sender before acknowledging. TCP orders this after the last InputN.
			ls.HoldAt = ls.NextTick;
			SetLocalPaused(true);
			if (_journal == null || !_journal.Complete || _journal.End != ls.NextTick ||
				_recDir == null)
				throw new InvalidDataException("Local start or command history unavailable");
			SendRecovery(Recovery.Stopped, round, Me, ls.Committed(Me));
			return;
		}
		if (op == Recovery.Abort && slot == Me && round == _recoveryRound)
		{
			EndLocalRecovery();
			return;
		}
		if (op == Recovery.QuickAt && slot == Me && _stoppingRound == round && _replay == null &&
			_quick == null && _hostOffersQuick)
		{
			if (Cfg.NoQuickRepair || tick <= ls.NextTick || tick - ls.NextTick > ls.Delay + 1)
				SendRecovery(Recovery.UseSave, round, Me, tick);
			else _quick = new QuickAttempt(tick, checked((long)value), Now);
			return;
		}
		if (op == Recovery.UseSave && slot == Me && _stoppingRound == round && _quick != null &&
			tick == _quick.At && _returnAt < 0)
		{
			_quick.Failure = "host rejected verification";
			return;
		}
		if (op == Recovery.Suspend)
		{
			if (slot == Me ? _stoppingRound != round || _replay != null : round <= _recoveryRound) return;
			_recoveryRound = round;
			if (!ls.Suspend(slot, tick)) throw new InvalidDataException("Player suspension out of order");
			if (slot != Me)
			{
				CoopNote($"Background catch-up: slot {slot} suspended through {tick}");
				return;
			}
			ls.HoldAt = long.MaxValue;
			long difference = checked((long)value);
			if (_quick != null && _quick.Difference == difference &&
				_journal.Read(ls.NextTick, 1) == null && _journal.Read(ls.NextTick, 2) == null)
			{
				// Keep the live scene. Confirm gates every tick on the host's ordered stream.
				_replay = new CatchUpReplay(ls, _journal, round, difference, ls.NextTick, continueLive: true);
				if (_lastHostTick >= 0) _replay.Confirm(_lastHostTick);
				Lock = _replay;
				_progressAt = Now + 1500;
				SetLocalPaused(false);
				ShowNotice("Checking sync. Orders briefly disabled.", 1500, zh: "正在检查同步，暂时无法下达指令。");
			}
			else LoadForRecovery(ls, difference);
			return;
		}
		if (op != Recovery.Resume || round != _recoveryRound) return;
		long first = checked((long)value);
		if (!ls.Rejoin(slot, tick, first)) throw new InvalidDataException("Player return out of order");
		if (slot != Me)
		{
			CoopNote($"Background catch-up: slot {slot} returns at {first}");
			return;
		}
		if (_replay == null || !_replay.Matches(round) || _replay.NextTick != ls.NextTick)
			throw new InvalidDataException("Return before live input boundary");
		_returnAt = first;
	}

	private void LoadForRecovery(LockstepN ls, long difference)
	{
		// In memory-first mode a failed quick attempt already has a suspended
		// source. Do not change the roster again or start an unbounded local replay.
		if (_memoryArmed)
			throw new InvalidDataException("quick check failed in memory mode: " + (_quick?.Failure ?? "busy boundary"));
		if (_quick != null)
		{
			Log.Info($"Quick repair skipped at {_quick.At}: {_quick.Failure ?? "busy boundary"}");
			SendRecovery(Recovery.UseSave, _stoppingRound, Me, _quick.At);
			_quick = null;
		}
		_lastLocalTick = -1;
		_progressAt = 0;
		_restoring = _checkpoints?.Select(_cSeed, difference, _journal);
		if (_restoring == null && !StartFiles.All(f => File.Exists(Path.Combine(_recDir, f))))
			throw new InvalidDataException("Cached start unavailable");
		_replay = new CatchUpReplay(ls, _journal, _stoppingRound, difference, _restoring?.NextTick ?? 0);
		if (_lastHostTick >= 0) _replay.Confirm(_lastHostTick);
		StartLocalRecovery();
	}

	private void StartLocalRecovery()
	{
		string source = _restoring == null ? "cached start" : $"rolling checkpoint at {_restoring.NextTick}";
		Log.Info($"Background catch-up loading {source}, host tick {_lastHostTick}, journal {_journal.Bytes} bytes");
		ShowNotice("Restoring this PC. Other players are still playing.", 15000, zh: "正在恢复本机进度，其他玩家可继续游戏。");
		Driver.SettlePhysics();
		Engine.WaitForGameLogic.Invoke(DXGame.Current, null);
		LevelStats.End();
		Ghosts.Reset();
		TraceDump.Close();
		DrawTrace.Close();
		_w?.Dispose();
		_w = null;
		SimContext.Active = false;
		Deferred.Clear();
		Paths.Clear();
		Checksum.Clear();
		Mayors.Reset();
		Fallen.Reset();
		EndGame.Reset();
		DesyncReset();
		Lock = _replay;
		_loadRetries = 0;
		// Use the same original session header and seed for either local save.
		StartReplayLoad();
		if (State != SessionState.Loading) throw new InvalidDataException("Could not load local start");
	}

	private void StartReplayTicks(ulong seed, long nextId, int delay)
	{
		if (seed != _cSeed || nextId != _cNextId || delay != _cDelay)
			throw new InvalidDataException("Cached session header differs from Begin");
		_myHashes.Clear();
		_theirHashes.Clear();
		_myBuckets.Clear();
		Driver.RebuildPhysicsAt = -1;
		nextId = _restoring?.NextId ?? nextId;
		BeginLockstep(seed, nextId, delay, paused: false, replay: false, recovering: _replay);
		if (SimContext.NextId != nextId || Ownership.On || Colonies.On)
			throw new InvalidDataException("Changed simulation IDs or colony mode");
		if (_restoring != null) RestoreCheckpointClock();
		Status = "";
		Log.Info("Background catch-up replay started");
	}

	// Run before draining new messages. At this boundary all earlier host traffic has been
	// consumed, and the next network batch may safely be handled in ordinary live mode.
	private void ClientRecoveryPump()
	{
		if (_replay == null) return;
		if (_badCheckpoint != null || !_journal.Complete)
		{
			FailClientRecovery(_badCheckpoint ?? "journal overflow during recovery");
			return;
		}
		if (State == SessionState.Idle) { FailClientRecovery("local load failed"); return; }
		if (State != SessionState.Running) return;
		if (_quick != null && !_quick.Applied && _hostPaused) _quick.Since = Now;
		if (_quick != null && (_quick.Failure != null || (!_quick.Applied && Now - _quick.Since > QuickTimeoutMs)))
		{
			_quick.Failure ??= "boundary timeout";
			try { LoadForRecovery(_replay.Live, _quick.Difference); }
			catch (Exception ex) { FailClientRecovery(ex.Message); }
			return;
		}
		if (Now >= _progressAt)
		{
			_progressAt = Now + 2000;
			ShowNotice($"Catching up: {_replay.NextTick} / {_replay.Confirmed + 1} ticks. Orders disabled.", 2500,
				zh: $"正在追帧 {_replay.NextTick} / {_replay.Confirmed + 1}，暂时无法下达指令。");
			if (_returnAt < 0 && _replay.NextTick > 0)
				SendRecovery(Recovery.Progress, _stoppingRound, Me, _replay.NextTick - 1);
		}
		if (_returnAt < 0 || !_replay.Drained) return;
		Engine.WaitForGameLogic.Invoke(DXGame.Current, null);
		if (_replay.NextTick != _replay.Live.NextTick || _replay.NextTick + _cDelay > _returnAt)
		{
			FailClientRecovery("missed return window");
			return;
		}
		Lock = _replay.Live;
		_compareFrom = Lock.NextTick;
		CoopFirstDesync = -1;
		_resyncClock.Reset();
		_replay = null;
		_stoppingRound = 0;
		_myHashes.Clear();
		_theirHashes.Clear();
		DesyncReset();
		SetLocalPaused(_hostPaused);
		CoopNote($"Background catch-up live at {Lock.NextTick}, first new input {_returnAt}");
		if (_quick != null)
		{
			CoopNote($"Quick repair live without loading, orders enabled after {Now - _ordersStoppedAt:F0} ms");
			_quick = null;
			ShowNotice("In sync. Orders enabled.", 1000, zh: "已同步，可以下达指令。");
		}
		else ShowNotice("Caught up. Your orders are enabled.", 5000, zh: "已追上进度，可以下达指令。");
	}

	private void ReplayChecksum(long tick, ulong hash)
	{
		if (_quick != null && (!_quick.Applied || tick < _quick.At || _quick.Failure != null)) return;
		if (!CheckEarlyReplay(tick, hash) || tick <= _lastLocalTick || !_replay.NearLive(tick)) return;
		_lastLocalTick = tick;
		if (_returnAt < 0) SendRecovery(Recovery.Proof, _stoppingRound, Me, tick, hash);
	}

	private void FailClientRecovery(string reason)
	{
		Log.Warn("Background catch-up stopped: " + reason);
		SendRecovery(Recovery.Abort, _stoppingRound, Me, -1);
		EndLocalRecovery();
	}

	private void EndLocalRecovery()
	{
		if (InLevel()) SetLocalPaused(true);
		_expectingLoad = _levelShownPending = false;
		_pendingLoad = _waitIntroFor = null;
		_loadRequestedAt = -1;
		SimContext.DeterministicLoad = false;
		SeamlessReload.Armed = false;
		SaveFilter.Enforce = false;
		CoopAbort("resync: waiting for the current host save");
		ShowNotice("Restoring the current host save for all players.", 30000, zh: "所有玩家正在恢复房主当前存档。");
	}
}
