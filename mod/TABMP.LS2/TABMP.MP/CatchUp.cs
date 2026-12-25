using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TABMP.Net;

namespace TABMP.MP;

/// <summary>
/// Non-empty commands consumed since this client's last real session start. Together with the
/// original start files, the seed and the still-live lockstep this covers the entire timeline.
/// Keep the original tick phase for events such as a mayor decision.
/// </summary>
internal sealed class CatchUpJournal
{
	internal const int MaxBytes = 16 * 1024 * 1024;
	private readonly Dictionary<long, List<NetCommand>>[] _records =
		{ new Dictionary<long, List<NetCommand>>(), new Dictionary<long, List<NetCommand>>(), new Dictionary<long, List<NetCommand>>() };
	private readonly int _limit;
	internal long Start { get; private set; }
	internal long End { get; private set; }
	internal bool Complete { get; private set; } = true;
	internal int Bytes { get; private set; }

	internal CatchUpJournal(int limit = MaxBytes) { _limit = limit; }

	internal void DiscardBefore(long tick)
	{
		if (!Complete || tick <= Start || tick > End) return;
		foreach (var records in _records)
		{
			foreach (long n in records.Keys.Where(k => k < tick).ToArray())
			{
				foreach (var c in records[n]) Bytes -= c.Data.Length + 192;
				records.Remove(n);
			}
		}
		Start = tick;
	}

	internal void Invalidate()
	{
		Complete = false;
		foreach (var records in _records) records.Clear();
		Bytes = 0;
	}

	internal void Tick(long tick, List<NetCommand> commands)
	{
		if (!Complete) return;
		if (tick != End) { Invalidate(); return; }
		End++;
		foreach (var c in commands) Record(tick, 0, c);
	}

	internal void Between(long tick, int phase, NetCommand c)
	{
		if (tick < Start || (phase != 1 && phase != 2)) { Invalidate(); return; }
		Record(tick, phase, c);
	}

	private void Record(long tick, int phase, NetCommand c)
	{
		if (!Complete) return;
		// Account for the list, record and dictionary overhead as well as the serialized data.
		if (c.Data == null || c.Data.Length > _limit - Bytes - 192) { Invalidate(); return; }
		Bytes += c.Data.Length + 192;
		var records = _records[phase];
		if (!records.TryGetValue(tick, out var list)) records[tick] = list = new List<NetCommand>();
		list.Add(new NetCommand { Player = c.Player, Kind = c.Kind, IssueTime = c.IssueTime,
			Seq = c.Seq, Data = (byte[])c.Data.Clone() });
	}

	internal List<NetCommand> Read(long tick, int phase) =>
		_records[phase].TryGetValue(tick, out var batch) ? batch : null;
}

/// <summary>
/// Rebuild the past from the local journal, then drain the original, still receiving LockstepN.
/// The original object owns all unconsumed commits and the command sequence counter. The replay
/// never produces input, even when running faster than real time.
/// </summary>
internal sealed class CatchUpReplay : ILockstep
{
	internal readonly LockstepN Live;
	private readonly CatchUpJournal _past;
	private readonly int _round;
	private readonly long _firstDifference;
	private long _phaseTick = -1;
	private int _phase;
	internal long Confirmed { get; private set; } = -1;
	public long NextTick { get; private set; }

	internal CatchUpReplay(LockstepN live, CatchUpJournal past, int round, long firstDifference, long start = 0,
		bool continueLive = false)
	{
		if (!past.Complete || past.End != live.NextTick || live.IsIn(live.Me) || live.Me == 0 ||
			round <= 0 || firstDifference < 0 || firstDifference >= past.End || start < past.Start ||
			(continueLive ? start != past.End || past.Read(start, 1) != null || past.Read(start, 2) != null
				: start > firstDifference))
			throw new InvalidDataException("No continuous history for this player");
		Live = live;
		_past = past;
		_round = round;
		_firstDifference = firstDifference;
		NextTick = start;
	}

	// The host sends its checksum after all the inputs and between-tick events for that tick.
	// Do not consume an incompletely received tick, even if all inputs have arrived.
	internal void Confirm(long tick)
	{
		if (tick < 0 || (Confirmed >= 0 && tick != Confirmed + 1))
			throw new InvalidDataException("Non-contiguous host ticks");
		Confirmed = tick;
	}

	internal void ReceiveBetween(long tick, int phase, NetCommand command)
	{
		if (tick <= Confirmed || tick < NextTick) throw new InvalidDataException("Late between-tick event");
		_past.Between(tick, phase, command);
		if (!_past.Complete) throw new InvalidDataException("Catch-up journal limit exceeded");
	}

	internal void RunBetween(long tick, int phase, Action<NetCommand> execute)
	{
		if (tick != NextTick || tick > Confirmed || phase < 1 || phase > 2) return;
		if (tick == _phaseTick && phase <= _phase) return;
		_phaseTick = tick;
		_phase = phase;
		var commands = _past.Read(tick, phase);
		if (commands != null) foreach (var cmd in commands) execute(cmd);
	}

	internal bool Matches(int round) => _round == round;
	internal bool NearLive(long tick) => tick >= _firstDifference && Confirmed - tick <= CatchUpAttempt.MaxLag;
	// A phase event may arrive during an ordinary pause, before its tick has run.
	// Drain that tick through replay too, otherwise switching clocks would lose the event.
	internal bool Drained => NextTick == Confirmed + 1 && NextTick == Live.NextTick &&
		_past.Read(NextTick, 1) == null && _past.Read(NextTick, 2) == null;

	public bool CanRun(long tick) => tick == NextTick && tick <= Confirmed &&
		(tick < _past.End || (tick == Live.NextTick && Live.CanRun(tick)));

	public List<NetCommand> Take(long tick)
	{
		if (!CanRun(tick)) throw new InvalidOperationException("Unconfirmed replay tick");
		List<NetCommand> commands;
		if (tick < _past.End) commands = _past.Read(tick, 0) ?? new List<NetCommand>();
		else
		{
			commands = Live.Take(tick);
			// Keep a continuous history for a later recovery on this same PC.
			_past.Tick(tick, commands);
		}
		NextTick++;
		return commands;
	}

	public bool Has(long tick, ushort kind) => tick < _past.End
		? _past.Read(tick, 0)?.Any(c => c.Kind == kind) == true : Live.Has(tick, kind);
	public bool WaitingForPartner(long tick) => !CanRun(tick);
	public void Queue(ushort kind, byte[] data, long issueTime) { }
	public (long tick, List<NetCommand> cmds) CommitFor(long tick) => (-1, null);
	public void Preload(IDictionary<long, List<NetCommand>> byTick, long lastTick) => throw new NotSupportedException();
	public void ReceiveRemote(long tick, List<NetCommand> cmds) => throw new NotSupportedException();
}

/// <summary>One host-controlled attempt per lockstep. Evidence is compared with actual host hashes.</summary>
internal sealed class CatchUpAttempt
{
	internal const int RequiredMatches = 8;
	internal const int MaxLag = 12;
	internal const int MaxMismatches = 90;
	internal const double TimeoutMs = 120000;
	internal const double HardLimitMs = 600000;
	private double _deadline;
	private long _bestLag = long.MaxValue;
	internal readonly int Round, Slot;
	internal readonly long Difference;
	internal readonly double Since;
	internal long Cut { get; private set; } = -1;
	internal long ReturnAt { get; private set; } = -1;
	internal long LastProof { get; private set; } = -1;
	internal int Matches { get; private set; }
	internal int Mismatches { get; private set; }

	internal CatchUpAttempt(int round, int slot, long difference, double now)
	{
		Round = round;
		Slot = slot;
		Difference = difference;
		Since = now;
		_deadline = now + TimeoutMs;
	}

	internal bool Expired(double now) => now > (Cut < 0 ? Since + 3000 : _deadline);

	// Large maps can take more than two minutes to replay. Extend only for a shrinking
	// backlog, never for matching the live speed. Progress is not evidence for rejoining.
	internal void Progress(long tick, long hostTick, double now)
	{
		if (Cut < 0 || ReturnAt >= 0 || tick < 0 || tick > hostTick || Expired(now)) return;
		long lag = hostTick - tick;
		if (lag <= MaxLag || lag > _bestLag - 30) return;
		if (_bestLag != long.MaxValue)
			_deadline = Math.Max(_deadline, Math.Min(Since + HardLimitMs, now + 30000));
		_bestLag = lag;
	}

	internal bool Detach(LockstepN host, long through)
	{
		if (Cut >= 0 || through < Difference || !host.Suspend(Slot, through)) return false;
		Cut = through;
		return true;
	}

	// Called only after the ordered acknowledgement that this client has switched to disk replay.
	internal void RestartProof()
	{
		LastProof = -1;
		Matches = Mismatches = 0;
	}

	internal bool Prove(int slot, int round, long tick, ulong value, long hostTick,
		Dictionary<long, ulong> hashes)
	{
		if (Cut < 0 || ReturnAt >= 0 || round != Round || slot != Slot || tick <= LastProof ||
			tick < Cut || tick > hostTick) return false;
		bool consecutive = tick == LastProof + 1;
		LastProof = tick;
		if (hostTick - tick > MaxLag || !hashes.TryGetValue(tick, out ulong actual))
		{
			Matches = Mismatches = 0;
			return false;
		}
		if (actual != value)
		{
			Mismatches = consecutive ? Mismatches + 1 : 1;
			Matches = 0;
			return false;
		}
		Mismatches = 0;
		Matches = consecutive ? Matches + 1 : 1;
		return Matches >= RequiredMatches;
	}

	internal long Schedule(LockstepN host)
	{
		if (ReturnAt >= 0 || Matches < RequiredMatches || host.NextTick - 1 - LastProof > MaxLag) return -1;
		// Leave enough room for the announcement to precede the first new commit on every stream.
		long first = host.Committed(host.Me) + host.Delay + MaxLag + 1;
		if (!host.Rejoin(Slot, Cut, first)) return -1;
		ReturnAt = first;
		return first;
	}
}
