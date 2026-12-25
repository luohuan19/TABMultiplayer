using System;
using System.Diagnostics;
using System.IO;
using DXVision;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

public sealed partial class Session
{
	private CheckpointWindow _checkpoints;
	private RollingCheckpoint _restoring;
	private long _pauseTick = -1, _lastAttemptTick = -1;
	private double _pauseSince;
	private string _badCheckpoint;
	private int _checkedReplayTicks;

	private void ResetCheckpoints()
	{
		_restoring?.Save.ReleaseFiles();
		_restoring = null;
		_checkpoints = null;
		_pauseTick = _lastAttemptTick = -1;
		_badCheckpoint = null;
	}

	// Driver calls this only while already paused, after draining the tick's deferred work
	// but before its physics, phase-2 events or inputs. Never initiate a pause here.
	internal void TryPausedCheckpoint(long tick)
	{
		if (_checkpoints == null || CatchingUp || tick < _checkpoints.Due || tick == _lastAttemptTick ||
			_repairR >= 0 || CoopFirstDesync >= 0 || EndGame.Active || !IsClient ||
			State != SessionState.Running || !(Lock is LockstepN ls) || ls.NextTick != tick) return;
		if (_pauseTick != tick)
		{
			_pauseTick = tick;
			_pauseSince = Now;
			return;
		}
		if (Now - _pauseSince < 1000) return;
		_lastAttemptTick = tick;
		try
		{
			Engine.WaitForGameLogic.Invoke(DXGame.Current, null);
			// Actions and path requests contain live references and cannot be serialized as input.
			if (!DXGame.Current.Paused || !Driver.CheckpointSafe(tick) || Deferred.Count != 0 ||
				Paths.Pending != 0 || !Mayors.CanCheckpoint || Ownership.On || Colonies.On ||
				!_journal.Complete || _journal.End != tick || _journal.Read(tick, 1) != null ||
				_journal.Read(tick, 2) != null || !_myHashes.ContainsKey(tick - 1))
			{
				Log.Info($"Rolling checkpoint skipped at {tick}: busy boundary (deferred {Deferred.Count}, paths {Paths.Pending})");
				return;
			}
			var timer = Stopwatch.StartNew();
			var point = new RollingCheckpoint {
				Seed = _cSeed, NextTick = tick, NextId = SimContext.NextId, MayorRound = Mayors.RoundForCheckpoint,
				BoundaryHash = Checksum.Take(-1).Hash
			};
			Driver.SaveClock(point);
			point.Walls = PhysicsRebuild.StaticWalls();
			point.Routes = Paths.CaptureRoutes(out point.RouteBytes);
			point.Entities = StateSync.Capture();
			point.Level = LevelBytes();
			point.Grid = GridSync.Capture();
			ApplyingRemotePause = true;
			try
			{
				point.Save = new CheckpointSave(SaveDir(), name =>
					G.M("Class39::method_25").Invoke(DXGame.Current, new object[] { name, null, false, true }));
			}
			finally
			{
				ApplyingRemotePause = false;
				if (!DXGame.Current.Paused) SetLocalPaused(true);
			}
			if (Checksum.Take(-1).Hash != point.BoundaryHash || Deferred.Count != 0 || Paths.Pending != 0 ||
				!Driver.CheckpointSafe(tick) || !DXGame.Current.Paused || !Mayors.CanCheckpoint)
				throw new InvalidDataException("Save changed the boundary");
			_checkpoints.Stage(point);
			Log.Info($"Rolling checkpoint captured at {tick}, {point.Bytes / 1024} KiB in {timer.ElapsedMilliseconds} ms");
		}
		catch (Exception ex)
		{
			Log.Warn("Rolling checkpoint skipped: " + (ex.InnerException ?? ex).Message);
		}
	}

	private void CheckpointCompared(long tick, ulong local, ulong host)
	{
		if (_checkpoints?.Compare(tick, local, host, _journal) == true)
			Log.Info($"Rolling checkpoint confirmed at {tick + 1 - CatchUpAttempt.RequiredMatches}, history from {_journal.Start}");
	}

	private void ApplyCheckpoint()
	{
		var point = _restoring;
		point.Save.ReleaseFiles();
		if (point.Seed != _cSeed || point.NextTick != _replay.NextTick)
			throw new InvalidDataException("Checkpoint belongs to a different session");
		PhysicsRebuild.ReconcileWalls(point.Walls);
		StateSync.Apply(point.Entities, true, out int missing, out int extra);
		if (missing != 0 || extra != 0)
			throw new InvalidDataException($"Checkpoint mismatch ({missing} missing, {extra} extra)");
		ApplyLevel(point.Level);
		GridSync.CompareAndApply(point.Grid, apply: true);
		if (SimContext.NextId != point.NextId)
			throw new InvalidDataException("Checkpoint counter changed");
	}

	private void RestoreCheckpointClock()
	{
		var point = _restoring;
		_checkedReplayTicks = 0;
		Driver.RestoreClock(point);
		Paths.RestoreRoutes(point.Routes);
		Mayors.RestoreRound(point.MayorRound);
		if (Checksum.Take(-1).Hash != point.BoundaryHash)
			throw new InvalidDataException("Checkpoint boundary hash differs");
		Log.Info($"Rolling checkpoint restored at {point.NextTick}, checking first {point.After.Length} replay ticks");
	}

	private bool CheckEarlyReplay(long tick, ulong hash)
	{
		if (_badCheckpoint != null) return false;
		if (_restoring == null) return true;
		long offset = tick - _restoring.NextTick;
		if (offset != _checkedReplayTicks || offset >= _restoring.After.Length || _restoring.After[offset] != hash)
		{
			// Called from the deferred queue. Switch sessions only in the next network pump.
			_badCheckpoint = $"checkpoint replay mismatch at tick {tick}";
			return false;
		}
		if (++_checkedReplayTicks == _restoring.After.Length)
		{
			Log.Info($"Rolling checkpoint replay verified through {tick}");
			_restoring = null;
		}
		return false;
	}
}
