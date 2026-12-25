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
			_restoring = _checkpoints?.Select(_cSeed, difference, _journal);
			if (_restoring == null && !StartFiles.All(f => File.Exists(Path.Combine(_recDir, f))))
				throw new InvalidDataException("Cached start unavailable");
			_replay = new CatchUpReplay(ls, _journal, round, difference, _restoring?.NextTick ?? 0);
			if (_lastHostTick >= 0) _replay.Confirm(_lastHostTick);
			StartLocalRecovery();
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

	private void StartLocalRecovery()
	{
		string source = _restoring == null ? "cached start" : $"rolling checkpoint at {_restoring.NextTick}";
		Log.Info($"Background catch-up loading {source}, host tick {_lastHostTick}, journal {_journal.Bytes} bytes");
		ShowNotice("Restoring this PC. Other players are still playing.", 15000);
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
		if (Now >= _progressAt)
		{
			_progressAt = Now + 2000;
			ShowNotice($"Catching up: {_replay.NextTick} / {_replay.Confirmed + 1} ticks. Orders disabled.", 2500);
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
		ShowNotice("Caught up. Your orders are enabled.", 5000);
	}

	private void ReplayChecksum(long tick, ulong hash)
	{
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
		ShowNotice("Restoring the current host save for all players.", 30000);
	}
}
