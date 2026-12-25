using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

public sealed partial class Session
{
	private readonly World _world = new();
	private static void Check(bool ok, string message)
	{
		if (!ok) throw new Exception(message);
	}

	private static Session[] PartyOf(int size, int delay = 3)
	{
		var players = Enumerable.Range(0, size).ToArray();
		var games = players.Select(i => new Session { HostMode = i == 0, Lock = new LockstepN(i, delay, 0, players) }).ToArray();
		foreach (int i in players.Skip(1)) games[0]._pp.Add(new PartyPeer { Slot = i });
		games[0]._partyStats = new PartyStability(null, "test");
		games[0]._partyStats.Begin(games[0].Now, size, delay);
		Step(games);
		return games;
	}

	// Commit real commands beyond the hold point, just as the driver does. All games see the same order.
	private static void Step(Session[] games)
	{
		long tick = games[0].Lock.NextTick;
		foreach (var g in games)
		{
			var ls = (LockstepN)g.Lock;
			Check(ls.NextTick == tick && ls.CanRun(tick), "Tick not runnable");
			var cmds = ls.Take(tick);
			if (tick >= ls.Delay)
				Check(cmds.Select(c => (int)c.Player).SequenceEqual(Enumerable.Range(0, games.Length)), "Lost or reordered commands");
			ls.Queue(42, Array.Empty<byte>(), tick);
			var (future, commands) = ls.CommitFor(tick);
			foreach (var other in games.Where(x => x != g))
				((LockstepN)other.Lock).ReceiveFrom(ls.Me, future, commands);
			g._myHashes[tick] = g._world.Position;
		}
	}

	private void Mismatch(int slot, long tick)
	{
		var peer = _pp[slot - 1];
		peer.Hashes[tick] = 999;
		PartyCompare(peer, tick);
	}

	private void Receive(Peer link, PartyPeer sender = null)
	{
		World.Active = _world;
		while (link.Sent.TryDequeue(out var bytes))
			OnDesyncDump(new BinaryReader(new MemoryStream(bytes)), sender);
	}

	private static void Hold(Session[] games)
	{
		var host = games[0];
		Check(host._repairR > host.Lock.NextTick, "Host did not start a hold");
		foreach (var p in host._pp) games[p.Slot].Receive(p.P);
		while (host.Lock.NextTick < host._repairR) Step(games);
		Check(games.All(g => !g.Lock.CanRun(host._repairR)), "A peer ran through the hold");
	}

	private static void Pump(Session[] games, int skip = -1)
	{
		var host = games[0];
		foreach (var p in host._pp.Where(p => p.Slot != skip))
		{
			var client = games[p.Slot];
			client.Receive(p.P);
			client.RepairPump();
			host.Receive(client._peer, p);
		}
		World.Active = host._world;
		host.RepairPump();
	}

	private static void Complete(Session[] games, bool success, int repairs = 1)
	{
		bool Done() => success ? games.All(g => g.Repairs == repairs) : games[0].Resyncs == 1;
		for (int i = 0; !Done() && i < 3000; i++)
		{
			Pump(games);
			if (!Done()) Thread.Sleep(1);
		}
		Check(Done(), "Timed out waiting for " + (success ? "repair" : "resync"));
	}

	private static void Repair(int size, int delay, params int[] diverging)
	{
		var games = PartyOf(size, delay);
		var host = games[0];
		host.Mismatch(1, 0);
		foreach (int slot in diverging)
		{
			games[slot]._world.Position += (ulong)slot;
			if (slot != 1) host.Mismatch(slot, 0);
		}
		long r = host._repairR;
		Hold(games);
		// The last client has not acknowledged. An earlier round or a different tick must never complete it.
		Pump(games, size - 1);
		Pump(games, size - 1);
		host.OnPartyRepair(host._pp.Last(), r, host._partyRound - 1, RepResult, BitConverter.GetBytes(42UL));
		host.OnPartyRepair(host._pp.Last(), r - 1, host._partyRound, RepResult, BitConverter.GetBytes(42UL));
		Pump(games, size - 1);
		Check(host._repairR == r && host._resyncAt == 0, "Released before the final acknowledgement");
		Complete(games, true);
		Check(host._world.Dumps == Math.Min(diverging.Length, 1), "Host dump was not shared");
		Check(host._partyStats.Holds == 1 && host._partyStats.PatchedPlayers == diverging.Length &&
			host._partyStats.Transient == (diverging.Length == 0 ? 1 : 0), "Wrong per-party counters");
		for (int i = 0; i < size; i++)
		{
			var g = games[i];
			int applied = diverging.Contains(i) ? 1 : 0;
			Check(g._world.Applied == applied && (i == 0 || g._world.Dumps == applied), "Wrong peer patched or dumped");
			Check(g.Resyncs == 0 && g._world.Position == 42 && g._compareFrom == r, "State did not converge");
			Check(g._world.Rebuild == r && g._world.PathResets == 1, "Physics or path reset was missed");
		}
		host.Mismatch(1, r - 1);
		Check(host.CoopFirstDesync == -1 && host._pp.All(p => p.FirstDesync == -1), "Late checksum started a new repair");
		for (int i = 0; i < delay + 2; i++) Step(games);
		Console.WriteLine($"PASS {size} players, delay {delay}, {diverging.Length} corrected");
	}

	private static void RepeatedDrift()
	{
		var games = PartyOf(6, 6);
		var host = games[0];
		int rounds = 0;
		void Drift(int slot, bool success)
		{
			Step(games);
			games[slot]._world.Position++;
			host.Mismatch(slot, host.Lock.NextTick - 1);
			Hold(games);
			Complete(games, success, ++rounds);
			if (success) Check(games.All(g => g._world.Position == 42 && g.Resyncs == 0), "Repeat reloaded");
		}
		Drift(1, true);
		host.Now += 1000;
		Drift(1, true);
		Drift(4, true);
		host.Now += PartyRepeatWindowMs - 1000;
		Drift(1, true); // only the oldest correction expired
		Drift(1, false);
		Check(host._lastResync.Contains("third correction") && host.Repairs == 4, "Repeat limit was not enforced");
		Check(host._partyStats.DesyncReloads == 1 && host._partyStats.Recovered == 4, "Reload totals lost");
		Console.WriteLine("PASS independent per-player correction windows and bounded repeats");
	}

	private static void RetryInMemory(int size)
	{
		var games = PartyOf(size);
		var host = games[0];
		// The initial field dump misses this field. A complete entity capture restores it.
		games[1]._world.OtherState = 7;
		games[2]._world.Position = 56;
		games[3]._world.OtherState = 3;
		host.Mismatch(1, 0);
		Hold(games);
		Complete(games, true);
		Check(games.All(g => g._world.OtherState == 0 && g._world.Position == 42 && g.Resyncs == 0),
			"In-memory recovery did not converge");
		Check(host._world.SnapshotCaptures == 1 && games[1]._world.SnapshotApplies == 1 &&
			games[3]._world.SnapshotApplies == 1 && games.Sum(g => g._world.SnapshotApplies) == 2,
			"Duplicate capture or retry sent to healthy player");
		Check(games[2]._world.Applied == 1 && games.Skip(4).All(g => g._world.Applied == 0),
			"Unnecessary correction");
		Check(host.RecentPartyRepairs(1).Count == 1 && host.RecentPartyRepairs(4).Count == 0,
			"Retry or healthy player consumed another correction");
		Check(host._partyStats.Snapshots == 2 && host._partyStats.PatchedPlayers == 3 &&
			host._partyStats.LevelOnly == 0 && host._partyStats.Recovered == 1, "Retry counted as another repair");
		Step(games);
		Console.WriteLine($"PASS {size} players, one partial fix, two targeted retries, one snapshot");
	}

	private static void SlowParty()
	{
		var games = PartyOf(6);
		var host = games[0];
		host.Mismatch(1, 0);
		Hold(games);
		host.Now += 9000;
		Pump(games);
		host.Now += 9000;
		Complete(games, true);
		Check(host.Resyncs == 0 && host._partyRepairHistory.Count == 0, "Progress or transient drift forced reload");
		Console.WriteLine("PASS progressing hold can exceed 12 seconds without consuming retries");
	}

	private static void Fallback(string reason)
	{
		var games = PartyOf(6);
		var host = games[0];
		if (reason == "old client") host._pp.Last().CanRepairParty = false;
		if (reason == "disabled") host.Cfg.Repair = false;
		if (reason == "manual only") host.Cfg.AutoResync = false;
		host.Mismatch(1, 0);
		if (reason == "old client" || reason == "disabled" || reason == "manual only")
		{
			Check(host._repairR < 0 && (host._resyncAt > 0) == host.Cfg.AutoResync, "Incompatible party held");
		}
		else
		{
			if (reason != "host changed") games[1]._world.Position = 43;
			Hold(games);
			switch (reason)
			{
				case "timeout": host.Now += RepairTimeoutMs + 1; break;
				case "dropped": host._pp.Last().P.Connected = false; break;
				case "missing entity": games[1]._world.Missing = true; break;
				case "bad result": games[1]._world.IgnorePatch = true; break;
				case "old repair host":
					games[1]._retryOffered = false;
					games[1]._world.IgnorePatch = true;
					break;
				case "extra entity":
					games[1]._world.OtherState = 5;
					games[1]._world.ExtraOnSnapshot = true;
					break;
				case "total timeout":
					Pump(games);
					host.Now += PartyMaxHoldMs + 1;
					host._partyProgress = host.Now;
					break;
				case "host changed":
					Pump(games);
					host._world.Position++;
					break;
			}
			Complete(games, false);
			Check(host._repairR == -1 && games.All(g => g.Repairs == 0), "Incorrect release after a failed repair");
			if (reason == "host changed") Check(host._lastResync.Contains("host's state changed"), "Missed host state change");
			if (reason == "bad result") Check(games[1]._world.SnapshotApplies == 1, "Retry missing or repeated");
			if (reason == "old repair host" || reason == "missing entity")
				Check(host._world.SnapshotCaptures == 0, "Unsafe snapshot sent");
		}
		Console.WriteLine("PASS " + reason);
	}

	private static void SharedColony()
	{
		var games = PartyOf(6);
		var host = games[0];
		for (int round = 1; round <= 2; round++)
		{
			games[round]._world.Colony.Wood += 10;
			host.Mismatch(round, host.Lock.NextTick - 1);
			Hold(games);
			Complete(games, true, round);
			Check(games.All(g => g._world.Colony.Wood == host._world.Colony.Wood), "Shared wood did not converge");
			Check(games.All(g => g._world.Applied == 0 && g._world.Dumps == 0), "Colony-only repair touched entities");
			Check(host.RecentPartyRepairs(round).Count == 1, "Colony repair counted incorrectly");
			Check(host._partyStats.LevelOnly == round, "Missing colony-only metric");
			host.Now += 21000;
			host._world.Colony.Wood += 5;
			foreach (var g in games.Skip(1)) g._world.Colony.Wood += 5;
			Step(games);
		}
		Console.WriteLine("PASS shared colony resources across two repairs without entity dumps");
	}

	private static void MixedCapabilities()
	{
		var games = PartyOf(6);
		var host = games[0];
		host._pp[0].CanRepairLevel = false;
		games[1]._world.Colony.Wood--;
		games[2]._world.Colony.Wood++;
		games[3]._world.Colony.Wood++;
		games[3]._world.Position++;
		host.Mismatch(2, 0);
		Hold(games);
		Complete(games, true);
		Check(games.All(g => g._world.Colony.Wood == 100 && g._world.Position == 42), "Mixed party did not converge");
		Check(games[1]._world.Dumps == 1 && games[2]._world.Dumps == 0 && games[3]._world.Dumps == 1,
			"Wrong fast path for legacy client or changed unit");
		Check(games.Sum(g => g._world.Applied) == 2 && host.Resyncs == 0, "Wrong mixed party recipients");
		Step(games);
		games[2]._world.Colony.Wood++;
		host.Mismatch(2, host.Lock.NextTick - 1);
		Hold(games);
		Complete(games, true, 2);
		Check(games[2]._world.Dumps == 1, "Repeated drift did not trigger entity inspection");
		Console.WriteLine("PASS level repair negotiation, mixed drift, deeper inspection on recurrence");
	}

	private static void SeparateOwners()
	{
		Ownership.On = true;
		try
		{
			var games = PartyOf(5);
			var host = games[0];
			games[1]._world.Colony.Wood++;
			host.Mismatch(1, 0);
			Hold(games);
			Complete(games, true);
			Check(games[1]._world.Dumps == 1 && host._partyStats.LevelOnly == 0,
				"Separate ownership used the shared colony shortcut");
		}
		finally { Ownership.On = false; }
		Console.WriteLine("PASS separate owners require entity comparison");
	}

	private static void TwoPlayers()
	{
		var host = new Session { HostMode = true, Lock = new Lockstep(0, 1, 0) };
		var client = new Session { Lock = new Lockstep(1, 1, 0) };
		client._world.Position++;
		Check(host.StartRepair(0), "Two-player repair disabled");
		client.Receive(host._peer);
		foreach (var g in new[] { host, client })
		{
			g.Lock.Take(0);
			g._myHashes[0] = g._world.Position;
			World.Active = g._world;
			g.RepairPump();
		}
		host.Receive(client._peer);
		client.Receive(host._peer);
		host.Receive(client._peer);
		client.Receive(host._peer);
		Check(host.Repairs == 1 && host._repairR < 0 && client._repairR < 0 && client._world.Position == 42,
			"Two-player repair failed");
		Console.WriteLine("PASS legacy two-player protocol");
	}

	private static void MapStatistics()
	{
		using var temp = new TemporaryReport();
		var stats = new PartyStability(temp.LogFile, "0.20.2-stability.1");
		stats.Begin(500, 6, 6);
		stats.Frame(2000, false, 0); // 1.5 seconds intentionally paused
		stats.Frame(4000, false, 1 << 1);
		stats.Hold(4500, 61);
		stats.Frame(5000, false, 1 << 1); // held game cannot double-count as a network wait
		stats.Repaired(5100, 65, 1, 1, 0);
		stats.Frame(5100, false, 0);
		stats.Hold(6100, 96);
		stats.Reload(6700, PartyReload.Desync, "missing entity");
		stats.Frame(10100, true, 0);
		stats.Begin(10700, 6, 6);
		stats.Frame(11000, false, 0);
		stats.Drop();
		stats.Reload(12000, PartyReload.Joined, "private player name");
		stats.Begin(14000, 6, 6);
		stats.Reload(15000, PartyReload.Manual, "private player name");
		stats.Begin(15500, 6, 6);
		stats.End(16000);
		Check(stats.PlayingMs == 4000 && stats.WaitingMs == 500 && stats.RepairMs == 1200 &&
			stats.ReloadMs == 6500 && stats.InterruptedMs == 8200, "Overlapping or lost intervals");
		Check(stats.JoinReloads == 1 && stats.ManualReloads == 1 && stats.DesyncReloads == 1 &&
			stats.Drops == 1 && stats.Holds == 2 && stats.Recovered == 1, "Wrong map totals");
		string report = File.ReadAllText(Path.ChangeExtension(temp.LogFile, "stability.txt"));
		Check(report == stats.Report() && report.Contains("50.0%") && !report.Contains("private player name"),
			"Report not finalized or private names included");
		Console.WriteLine("PASS map report timing, pauses, failure, join, manual reload and final file");
		var quickStats = new PartyStability(null, "catchup.test");
		quickStats.Begin(0, 6, 6);
		quickStats.BackgroundResult(1000, true, quick: true);
		quickStats.QuickFallback();
		quickStats.BackgroundResult(34000, true);
		Check(quickStats.Report().Contains("免读档修复率 50.0%") && quickStats.QuickReturns == 1 &&
			quickStats.Rejoined == 2 && quickStats.QuickFallbacks == 1 && quickStats.InterruptedMs == 0,
			"Quick recovery counted twice or added to party interruptions");
		Console.WriteLine("PASS quick recovery report separates local loads, no party wait");
	}

	private sealed class TemporaryReport : IDisposable
	{
		private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("tabmp-report-");
		public string LogFile => Path.Combine(_folder.FullName, "TABMP.log");
		public void Dispose() => _folder.Delete(true);
	}

	private static void Main()
	{
		PartyTrafficTests();
		MemoryGuards();
		MemoryCase("position", 5);
		MemoryCase("position", 8);
		foreach (string kind in new[] { "position", "health", "orders", "target", "queue", "grid", "no evidence",
			"second pass", "forced retry", "two snapshots", "ID", "type", "oversized", "extra", "bad snapshot" }) MemoryCase(kind);
		CatchUpGuards();
		CheckpointGuards();
		foreach (string fault in new[] { "delayed", "transient", "position", "missing unit", "next id", "schema",
			"truncated", "absent packet", "rollback", "host physics", "client physics", "between", "post-check",
			"disabled", "timeout" }) QuickGuards(fault);
		SimulateCatchUp(3, 1, 300, 4, quick: true);
		SimulateCatchUp(5, 3, 300, 4, quick: true);
		SimulateCatchUp(6, 6, 300, 4, startAt: 18000, rolling: true, quick: true);
		SimulateCatchUp(6, 6, 300, 4, startAt: 18000, rolling: true, quick: true, moved: true);
		SimulateCatchUp(8, 9, 300, 4, quick: true);
		SimulateCatchUp(3, 1, 15, 3);
		SimulateCatchUp(5, 3, 60, 2);
		SimulateCatchUp(6, 6, 300, 4);
		SimulateCatchUp(6, 6, 300, 4, rounds: 2);
		SimulateCatchUp(6, 6, 300, 4, startAt: 18000);
		SimulateCatchUp(6, 6, 300, 4, startAt: 18000, rolling: true);
		SimulateCatchUp(8, 9, 50, 3);
		SimulateCatchUp(6, 6, 300, 1);
		SimulateCatchUp(6, 6, 30, 4, broken: true);
		TwoPlayers();
		MapStatistics();
		SharedColony();
		MixedCapabilities();
		SeparateOwners();
		RepeatedDrift();
		RetryInMemory(5);
		RetryInMemory(6);
		SlowParty();
		Repair(3, 1);
		Repair(5, 3, 1);
		Repair(6, 6, 1, 4);
		Repair(8, 9, 1, 2, 3, 4, 5, 6, 7);
		foreach (string reason in new[] { "disabled", "manual only", "old client", "timeout", "total timeout", "dropped", "missing entity", "extra entity", "bad result", "old repair host", "host changed" })
			Fallback(reason);
	}
}
