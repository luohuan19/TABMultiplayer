using System;
using System.Collections.Generic;
using System.Linq;
using TABMP.Net;

namespace TABMP.MP;

/// <summary>
/// The 3+ player lockstep (up to 8): like <see cref="Lockstep"/>, but with any number of players, a fixed delay, and
/// players who can drop out. The host relays every player's commits to the others. A dropped player is waited for up
/// to the tick the host announced (their last commit); after that, the game goes on without them.
/// </summary>
public sealed class LockstepN : ILockstep
{
	public const int MaxPlayers = 8;

	public readonly int Me;

	public readonly int Delay;

	/// <summary>Which player numbers are in the game.</summary>
	private readonly bool[] _in = new bool[8];

	private readonly long[] _committed = new long[8];

	/// <summary>Per player: the last tick to wait for their commands (long.MaxValue while they are in; set when they drop).</summary>
	private readonly long[] _until = new long[8];
	private readonly bool[] _suspended = new bool[8];

	private readonly Dictionary<long, List<NetCommand>>[] _inputs = new Dictionary<long, List<NetCommand>>[8];

	private readonly List<NetCommand> _pending = new List<NetCommand>();

	private readonly object _lock = new object();

	private uint _seq;

	public long NextTick { get; private set; }

	/// <summary>During a party repair, keep queuing future commits but do not run this tick until every peer is verified.</summary>
	public long HoldAt { get; set; } = long.MaxValue;

	public int[] Players
	{
		get
		{
			lock (_lock)
			{
				return (from p in Enumerable.Range(0, 8)
					where _in[p] && _until[p] == long.MaxValue
					select p).ToArray();
			}
		}
	}

	public LockstepN(int me, int delay, long startTick, IEnumerable<int> players)
	{
		Me = me;
		Delay = Math.Max(1, delay);
		NextTick = startTick;
		for (int i = 0; i < 8; i++)
		{
			_inputs[i] = new Dictionary<long, List<NetCommand>>();
			_until[i] = long.MaxValue;
		}
		foreach (int item in players.Concat(new int[1] { me }))
		{
			if (item >= 0 && item < 8)
			{
				_in[item] = true;
				_committed[item] = startTick + Delay - 1;
			}
		}
	}

	public bool IsIn(int p)
	{
		lock (_lock)
		{
			return p >= 0 && p < 8 && _in[p] && _until[p] == long.MaxValue;
		}
	}

	public long Committed(int p)
	{
		lock (_lock)
		{
			return _committed[p];
		}
	}

	public void Preload(IDictionary<long, List<NetCommand>> byTick, long lastTick)
	{
		throw new NotSupportedException("replays use Lockstep");
	}

	public void Queue(ushort kind, byte[] data, long issueTime)
	{
		lock (_lock)
		{
			if (_suspended[Me]) return;
			_pending.Add(new NetCommand
			{
				Player = (byte)Me,
				Kind = kind,
				Data = data,
				IssueTime = issueTime,
				Seq = _seq++
			});
		}
	}

	/// <summary>Player <paramref name="p"/>'s commands for the tick are here, or aren't needed (not in the game, or dropped before it).</summary>
	private bool Ready(int p, long tick)
	{
		if (_in[p] && tick <= _until[p])
		{
			return _committed[p] >= tick;
		}
		return true;
	}

	public bool CanRun(long tick)
	{
		lock (_lock)
		{
			if (tick >= HoldAt)
			{
				return false;
			}
			for (int i = 0; i < 8; i++)
			{
				if (!Ready(i, tick))
				{
					return false;
				}
			}
			return true;
		}
	}

	public bool WaitingForPartner(long tick)
	{
		return WaitingMask(tick) != 0;
	}

	/// <summary>Which slots are missing an actual input, independent of a repair hold.</summary>
	internal int WaitingMask(long tick)
	{
		lock (_lock)
		{
			int mask = 0;
			for (int i = 0; i < 8; i++)
			{
				if (i != Me && !Ready(i, tick))
					mask |= 1 << i;
			}
			return mask;
		}
	}

	/// <summary>The players the tick is waiting for (for the "waiting for ..." text).</summary>
	public int[] WaitingFor(long tick)
	{
		lock (_lock)
		{
			return (from p in Enumerable.Range(0, 8)
				where p != Me && !Ready(p, tick)
				select p).ToArray();
		}
	}

	public (long tick, List<NetCommand> cmds) CommitFor(long tick)
	{
		lock (_lock)
		{
			if (_suspended[Me]) return (-1L, null);
			long num = tick + Delay;
			if (num <= _committed[Me])
			{
				return (tick: -1L, cmds: null);
			}
			// Readiness is tracked by _committed. Only actual commands need storage.
			List<NetCommand> list = new List<NetCommand>(_pending);
			_pending.Clear();
			if (list.Count != 0) _inputs[Me][num] = list;
			_committed[Me] = num;
			return (tick: num, cmds: list);
		}
	}

	public void ReceiveRemote(long tick, List<NetCommand> cmds)
	{
		throw new NotSupportedException("LockstepN needs the player: ReceiveFrom");
	}

	/// <summary>A player's commit for a tick (relayed by the host).</summary>
	public void ReceiveFrom(int player, long tick, List<NetCommand> cmds)
	{
		lock (_lock)
		{
			if (player < 0 || player >= 8 || player == Me || !_in[player] || tick > _until[player] || tick <= _committed[player])
			{
				return;
			}
			if (tick != _committed[player] + 1)
			{
				Log.Warn($"LockstepN: player {player + 1} input gap {_committed[player]} -> {tick}");
			}
			foreach (NetCommand cmd in cmds)
			{
				cmd.Player = (byte)player;
			}
			if (cmds.Count != 0) _inputs[player][tick] = cmds;
			_committed[player] = tick;
		}
	}

	/// <summary>Freeze a source at its last ordered commit. Keep all already committed commands.</summary>
	internal bool Suspend(int player, long through)
	{
		lock (_lock)
		{
			if (player <= 0 || player >= MaxPlayers || !_in[player] || _until[player] != long.MaxValue ||
				through != _committed[player] || through < NextTick - 1) return false;
			_until[player] = through;
			_suspended[player] = true;
			// Unsubmitted clicks on the diverged map must never appear after a long replay.
			if (Me == player) _pending.Clear();
			return true;
		}
	}

	/// <summary>The host announces the first new commit. Nobody supplies commands for the inactive interval.</summary>
	internal bool Rejoin(int player, long through, long first)
	{
		lock (_lock)
		{
			if (player <= 0 || player >= MaxPlayers || !_suspended[player] || _until[player] != through ||
				_committed[player] != through || first <= through || first < NextTick + Delay) return false;
			_committed[player] = first - 1;
			_until[player] = long.MaxValue;
			_suspended[player] = false;
			return true;
		}
	}

	/// <summary>A player left: their commands are needed up to <paramref name="afterTick"/> only.</summary>
	public void Drop(int player, long afterTick)
	{
		lock (_lock)
		{
			if (player >= 0 && player < 8 && _in[player] && (_until[player] == long.MaxValue || _suspended[player]))
			{
				_suspended[player] = false;
				_until[player] = afterTick;
				Log.Info($"LockstepN: player {player + 1} dropped after tick {afterTick} (committed {_committed[player]}, next tick {NextTick})");
			}
		}
	}

	public bool Has(long tick, ushort kind)
	{
		lock (_lock)
		{
			for (int i = 0; i < 8; i++)
			{
				if (!_in[i] || tick > _until[i] || !_inputs[i].TryGetValue(tick, out var commands)) continue;
				foreach (var command in commands)
					if (command.Kind == kind) return true;
			}
			return false;
		}
	}

	public List<NetCommand> Take(long tick)
	{
		lock (_lock)
		{
			List<NetCommand> list = new List<NetCommand>();
			for (int i = 0; i < 8; i++)
			{
				if (_inputs[i].TryGetValue(tick, out var value))
				{
					if (tick <= _until[i])
					{
						list.AddRange(value);
					}
					_inputs[i].Remove(tick);
				}
			}
			NextTick = tick + 1;
			if (list.Count <= 1) return list;
			return (from c in list
				orderby c.IssueTime, c.Player, c.Seq
				select c).ToList();
		}
	}
}
