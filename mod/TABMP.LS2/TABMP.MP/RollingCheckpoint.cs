using System;
using System.Collections.Generic;
using System.IO;
using DXVision;
using TABMP.Sim;

namespace TABMP.MP;

// A checkpoint lives only for this client session. Never deserialize metadata from
// the network. The game's save reader must use the very same basename as its writer.
internal sealed class CheckpointSave
{
	internal const int Limit = 96 * 1024 * 1024;
	internal readonly string Name = "TABMP_CP_" + Guid.NewGuid().ToString("N").Substring(0, 16);
	private readonly string _save, _check;
	private byte[] _data, _verification;
	private bool _ownSave, _ownCheck;
	internal long Bytes => _data.LongLength + _verification.LongLength;

	internal CheckpointSave(string folder, Action<string> write)
	{
		_save = Path.Combine(folder, Name + ".zxsav");
		_check = Path.Combine(folder, Name + ".zxcheck");
		if (File.Exists(_save) || File.Exists(_check)) throw new IOException("Checkpoint slot already occupied");
		try
		{
			_ownSave = _ownCheck = true;
			write(Name);
			long size = new FileInfo(_save).Length, check = new FileInfo(_check).Length;
			if (size <= 0 || check <= 0 || size > Limit || check > Limit - size)
				throw new InvalidDataException("Missing or oversized checkpoint save");
			_data = File.ReadAllBytes(_save);
			_verification = File.ReadAllBytes(_check);
			if (_data.Length != size || _verification.Length != check)
				throw new InvalidDataException("Checkpoint still being written");
		}
		finally { ReleaseFiles(); }
	}

	internal void PrepareLoad()
	{
		try
		{
			using (var f = new FileStream(_save, FileMode.CreateNew, FileAccess.Write))
			{
				_ownSave = true;
				f.Write(_data, 0, _data.Length);
			}
			using (var f = new FileStream(_check, FileMode.CreateNew, FileAccess.Write))
			{
				_ownCheck = true;
				f.Write(_verification, 0, _verification.Length);
			}
		}
		catch { ReleaseFiles(); throw; }
	}

	internal void ReleaseFiles()
	{
		if (_ownSave) Remove(_save);
		if (_ownCheck) Remove(_check);
		_ownSave = _ownCheck = false;
	}

	private static void Remove(string path)
	{
		try { File.Delete(path); }
		catch (Exception e) { Log.Warn("Checkpoint temporary file retained: " + e.Message); }
	}
}

internal sealed class RollingCheckpoint
{
	internal ulong Seed, BoundaryHash;
	internal readonly ulong[] After = new ulong[CatchUpAttempt.RequiredMatches];
	internal long NextTick, NextId;
	internal int MayorRound;
	internal double BaseTime, GameTime, LastAI, LastPhysics;
	internal long Iteration;
	internal int IterationInt;
	internal List<PhysicsRebuild.StaticRect> Walls;
	internal byte[] Entities, Level, Grid;
	internal DXWorldGrid.PathFindingRequest[] Routes;
	internal long RouteBytes;
	internal CheckpointSave Save;

	internal long Bytes => Save.Bytes + Entities.LongLength + Level.LongLength + Grid.LongLength + Walls.Count * 64L + RouteBytes;
}

// A save taken at the pause before N may represent a client already drifting.
// Make it eligible only after host checks for N through N+7 in the original run.
// Keep the last two confirmed boundaries so an early or damaged save can be skipped.
internal sealed class CheckpointWindow
{
	internal const int Interval = 3 * 60 * 30;
	private RollingCheckpoint _pending, _latest, _older;
	private long _nextCheck;
	internal long Due { get; private set; }
	internal CheckpointWindow(long due = Interval) { Due = due; }

	internal void Stage(RollingCheckpoint checkpoint)
	{
		if (checkpoint.NextTick < Due || checkpoint.Bytes > CheckpointSave.Limit)
			throw new InvalidDataException("Checkpoint too early or too large");
		_pending = checkpoint;
		_nextCheck = checkpoint.NextTick;
		Due = checkpoint.NextTick + Interval;
	}

	internal bool Compare(long tick, ulong local, ulong host, CatchUpJournal journal)
	{
		if (_pending == null) return false;
		if (local != host || tick > _nextCheck || !journal.Complete)
		{
			_pending = null;
			return false;
		}
		if (tick < _nextCheck) return false;
		_pending.After[tick - _pending.NextTick] = host;
		if (++_nextCheck < _pending.NextTick + CatchUpAttempt.RequiredMatches) return false;
		_older = _latest;
		_latest = _pending;
		_pending = null;
		if (_older != null) journal.DiscardBefore(_older.NextTick);
		return true;
	}

	internal RollingCheckpoint Select(ulong seed, long difference, CatchUpJournal journal)
	{
		_pending = null;
		foreach (var point in new[] { _latest, _older })
		{
			if (point == null || point.Seed != seed || point.NextTick < journal.Start ||
				point.NextTick + CatchUpAttempt.RequiredMatches > difference || point.NextTick > journal.End) continue;
			try
			{
				point.Save.PrepareLoad();
				return point;
			}
			catch (IOException ex) { Log.Warn("Checkpoint skipped: " + ex.Message); }
		}
		return null;
	}
}
