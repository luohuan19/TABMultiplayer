using System;
using System.IO;
using System.Linq;
using TABMP.Sim;

namespace TABMP.MP;

public sealed partial class Session
{
	private static Session[] MemoryParty(int size, int legacy = -1)
	{
		var games = NewParty(size, 6);
		foreach (var p in games[0]._pp)
		{
			p.CanQuickRepair = true;
			p.CanMemoryRepair = p.Slot != legacy;
			p.CanCatchUp = p.CanMemoryRepair;
		}
		foreach (var g in games)
		{
			g.Cfg.MemoryRepair = true;
			g._hostOffersMemory = g.IsClient && g.Me != legacy;
			g._world.Extended = true;
			g.BeginBackground();
		}
		Step(games);
		foreach (var g in games.Skip(1)) g._journal?.Tick(0, new());
		return games;
	}

	private static void MemoryCompare(Session[] games, int omit = -1, long tick = 0)
	{
		var host = games[0];
		World.Active = host._world;
		host._myHashes[tick] = Checksum.Take(tick).Hash;
		host.SampleUnits(tick);
		foreach (var p in host._pp)
		{
			var game = games[p.Slot];
			World.Active = game._world;
			p.Hashes[tick] = Checksum.Take(tick).Hash;
			game.SampleUnits(tick);
			using var buffer = new MemoryStream();
			if (omit != p.Slot) game.WriteProbe(new BinaryWriter(buffer), tick);
			buffer.Position = 0;
			host.ReceiveProbe(p, tick, new BinaryReader(buffer));
			host.PartyCompare(p, tick);
		}
		World.Active = host._world;
		host.HostRecoveryPump();
	}

	private static void MemoryCase(string kind, int size = 6)
	{
		var games = MemoryParty(size);
		var host = games[0];
		var client = games[1];
		var w = client._world;
		bool two = kind == "two snapshots";
		bool load = false;
		switch (kind)
		{
			case "health": w.Life.int_0 = 75; break;
			case "orders": w.Orders.zxcommand_0++; break;
			case "target": w.Orders.zxcommandTarget_0++; break;
			case "queue": w.Orders.OrdersQueued[0]++; break;
			case "second pass":
				w.IgnoreOrders = true;
				w.Orders.zxcommand_0++;
				break;
			case "two snapshots":
				games[3]._world.OtherState = w.OtherState = 11;
				w.Position++;
				games[3]._world.Position++;
				break;
			case "grid": w.Grid = 17; w.Position++; break;
			case "ID": w.Missing = load = true; break;
			case "type": w.UnitType++; load = true; break;
			case "oversized":
				host._world.Oversized = true;
				w.Position++;
				w.OtherState++;
				load = true;
				break;
			case "extra":
				w.ExtraOnSnapshot = load = true;
				w.OtherState++;
				w.Position++;
				break;
			case "bad snapshot": w.IgnorePatch = load = true; w.Position++; break;
			case "forced retry": client.Cfg.TestMemoryRetry = true; w.Position++; break;
			case "position": w.Position++; break;
			case "no evidence": w.Colony.Wood++; break;
			default: throw new Exception("Unknown scenario");
		}
		MemoryCompare(games, kind == "no evidence" ? 1 : -1);
		Check(host._memoryRound && host._recovering == null && host._candidate == null,
			"Memory mode detached slot or failed to detect " + kind);
		Hold(games);
		Complete(games, !load);
		Check(games.All(g => g._loads == 0 && g._world.Dumps == 0 && !g.CatchingUp),
			"Slow dump, local load or suspension for " + kind);
		if (load)
		{
			host.RepairPump();
			host.HostRecoveryPump();
			Check(host.Resyncs == 1 && host.Repairs == 0 && host._partyStats.DesyncReloads == 1 &&
				host._pp.All(p => p.P.Resyncs.Count == 1) && host._savedAt == host.Lock.NextTick,
				"Expected one current full-party save: " + kind);
			if (kind == "ID" || kind == "type" || kind == "oversized")
				Check(w.SnapshotApplies == 0 && (kind == "oversized" || w.Applied == 0), "Unsafe apply");
			if (kind == "bad snapshot") Check(w.SnapshotApplies == 1, "Unbounded retry");
		}
		else
		{
			int snapshots = two ? 2 : (kind == "second pass" || kind == "forced retry") ? 1 : 0;
			Check(games.All(g => g._world.Position == 42 && g._world.Colony.Wood == 100 &&
				g._world.Life.int_0 == 100 && g._world.Orders.zxcommand_0 == 2 && g._world.Orders.zxcommandTarget_0 == 3 &&
				g._world.Orders.OrdersQueued.SequenceEqual(new[] {5}) && g._world.Grid == 0 && g._world.OtherState == 0 &&
				g._world.Rebuild == host._compareFrom && g._world.PathResets == 1 && g.Resyncs == 0),
				"Incomplete convergence for " + kind);
			Check(host._world.SnapshotCaptures == Math.Min(snapshots, 1) &&
				host._partyStats.Snapshots == snapshots && host._partyStats.PatchedPlayers == (two ? 2 : 1) &&
				games.Where(g => g.Me != 1 && (!two || g.Me != 3)).All(g => g._world.Applied == 0),
				"Wrong patch recipients or repeated capture for " + kind);
			for (int i = 0; i < 120; i++)
			{
				Step(games);
				MemoryCompare(games, tick: host.Lock.NextTick - 1);
				Check(host._memoryStable.Count == (i < 119 ? size - 1 : 0), "Wrong post-repair observation window");
			}
			Check(host._partyStats.MemoryRepairs == 1, "Missing map statistic");
			Check(host._repairR == -1 && host._canCatchUp && host._partyStats.Holds == 1, "Not stable after repair");
		}
		Console.WriteLine($"PASS memory: {size} players, {kind}, {host._partyStats.Snapshots} verified snapshots, {host.Resyncs} full reloads");
	}

	private static void MemoryGuards()
	{
		var games = MemoryParty(6);
		var host = games[0];
		World.Active = host._world;
		var map = Checksum.Take(0);
		map.Rows = Enumerable.Range(1, 9000).Select(i => new Checksum.Row { Id = (ulong)i, Type = 3, X = (uint)i }).ToArray();
		var original = new UnitEvidence(map);
		var samples = Enumerable.Range(0, 30).Select(i => UnitEvidence.Sample(map, i)).ToArray();
		map.Rows[8999].X++;
		var rows = new UnitEvidence(map).Rows();
		Check(rows.Length == 180008 && original.Different(rows, out bool grid).SequenceEqual(new ulong[] {9000}) && grid,
			"Did not isolate the last changed unit");
		for (int i = 0; i < 30; i++)
			Check((UnitEvidence.Sample(map, i) != samples[i]) == (i == 29), "Wrong unit sampling stripe");
		var history = new ProbeHistory();
		history.Store(0, 1, 1);
		history.Store(64, 2, 2);
		Check(!history.TryGet(0, out _, out _) && history.TryGet(64, out _, out ulong sample) && sample == 2,
			"Stale sample was reused");
		Console.WriteLine("PASS memory: 9000 units, row list 180008 bytes, 30 stripes, one moved unit isolated");
		games[1]._world.Colony.Wood += 10;
		MemoryCompare(games);
		Check(host._recovering == host._pp[0] && host._repairR == -1, "Numbers-only repair held everyone");
		var client = games[1];
		Deliver(host._pp[0].P, client);
		Deliver(client._peer, host, host._pp[0]);
		Deliver(host._pp[0].P, client);
		Check(client._quick != null, "Skipped quick repair");
		client._quick.Failure = "lost boundary";
		client.ClientRecoveryPump();
		Deliver(client._peer, host, host._pp[0]);
		host.HostRecoveryPump();
		Check(client._loads == 0 && host.Resyncs == 1, "Memory mode started local replay after failed quick check");
		Console.WriteLine("PASS memory: confirmed colony difference keeps quick route, no disk replay on failure");

		games = MemoryParty(6);
		host = games[0];
		client = games[1];
		client._world.Colony.Wood++;
		MemoryCompare(games);
		Deliver(host._pp[0].P, client);
		Deliver(client._peer, host, host._pp[0]);
		host.Now += MemoryLimitMs;
		host.HostRecoveryPump();
		Check(host.Resyncs == 1 && host._lastResync.Contains("quick verification"), "No short verification deadline");
		Console.WriteLine("PASS memory: unresponsive quick client cannot force long replay timeout");

		games = MemoryParty(6, legacy: 3);
		host = games[0];
		games[1]._world.Position++;
		MemoryCompare(games);
		Check(!host._memoryArmed && !host._memoryRound && !host._canCatchUp && host._repairR > 0,
			"Incompatible peer entered memory protocol");
		Console.WriteLine("PASS memory: mixed capability leaves the existing repair protocol intact");

		games = MemoryParty(5);
		host = games[0];
		games[1]._world.Position++;
		MemoryCompare(games);
		Hold(games);
		Pump(games, 4);
		host.Now += MemoryLimitMs - 1;
		Pump(games, 4);
		Check(host.Resyncs == 0 && host.Repairs == 0, "Released without all peers");
		host.Now++;
		Pump(games, 4);
		Check(host.Resyncs == 1 && host._lastResync.Contains("timed out"), "Missed absolute 5 s limit");
		Console.WriteLine("PASS memory: 5 s budget includes all phases and missing acknowledgement");

		games = MemoryParty(6);
		host = games[0];
		games[1]._world.Position++;
		MemoryCompare(games);
		Hold(games);
		Pump(games);
		host._world.Life.int_0--;
		Complete(games, false);
		Check(host._lastResync.Contains("host's state changed"), "Host changed during hold");
		Console.WriteLine("PASS memory: final host check includes health");

		games = MemoryParty(6);
		host = games[0];
		games[1]._world.Position++;
		MemoryCompare(games);
		Hold(games);
		Pump(games);
		host.OnPartyRepair(host._pp[0], host._repairR, host._partyRound - 1, RepRows, Array.Empty<byte>());
		Check(host.Resyncs == 0, "Accepted stale evidence");
		host.OnPartyRepair(host._pp[0], host._repairR, host._partyRound, RepRows, new byte[9]);
		Check(host.Resyncs == 1 && host._world.Applied == 0, "Accepted malformed rows");
		Console.WriteLine("PASS memory: stale round ignored, truncated row list rejected");
	}
}
