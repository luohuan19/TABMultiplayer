using System;
using System.IO;
using System.Linq;
using DXVision;
using TABMP.Sim;

namespace TABMP.MP;

public sealed partial class Session
{
	private static void QuickGuards(string fault)
	{
		var players = NewParty(6, 6);
		var host = players[0];
		var client = players[1];
		var source = host._pp[0];
		source.CanQuickRepair = true;
		host.Cfg.NoQuickRepair = fault == "disabled";
		SimContext.NextId = 42;
		DXGame.Current.Paused = false;

		void LiveTick(Session game, long tick)
		{
			var ls = game.LiveParty;
			Check(ls.CanRun(tick) && ls.NextTick == tick, "Blocked healthy input");
			var cmds = ls.Take(tick);
			game._journal?.Tick(tick, cmds);
			var commit = ls.CommitFor(tick);
			foreach (var other in players.Where(g => g != game))
				other.LiveParty.ReceiveFrom(game.Me, commit.tick, commit.cmds);
		}
		for (int i = 0; i < 2; i++) foreach (var game in players) LiveTick(game, i);
		host._myHashes[1] = 42;
		foreach (var peer in host._pp) peer.Hashes[1] = 42;
		host.Mismatch(1, 1);
		host.HostRecoveryPump();
		client._lastHostTick = 1;
		Deliver(source.P, client);
		if (fault == "between")
			client._journal.Between(2, 1, new TABMP.Net.NetCommand { Data = new byte[1] });

		// Delay Stopped two ticks. The target is still held and everyone else uses prior commits.
		for (int i = 2; i < 4; i++)
		{
			foreach (var game in players.Where(g => g != client)) LiveTick(game, i);
			client._lastHostTick = i;
		}
		Deliver(client._peer, host, source);
		foreach (var peer in host._pp) Deliver(peer.P, players[peer.Slot]);
		World.Active = client._world;
		if (fault == "disabled" || fault == "between")
		{
			CheckFallback();
			return;
		}

		var replay = client._replay;
		Check(client._quick.At == 5 && replay.NextTick == 2 && replay.Confirmed == 3 && client._loads == 0,
			"Did not select a future boundary after the delayed acknowledgement");
		client._world.Colony.Wood = 110;
		for (int i = 2; i < 5; i++)
		{
			if (i == 4)
			{
				foreach (var game in players.Where(g => g != client)) LiveTick(game, i);
				replay.Confirm(i);
			}
			Check(client.QuickBoundary(i) && client._world.Colony.Wood == 110, "Early change");
			replay.Take(i);
		}
		if (fault == "timeout")
		{
			client._hostPaused = true;
			client.Now += QuickTimeoutMs + 100;
			client.ClientRecoveryPump();
			Check(client._loads == 0, "Timeout during intentional pause");
			client._hostPaused = false;
			client.Now += QuickTimeoutMs + 100;
			client.ClientRecoveryPump();
			CheckFallback();
			return;
		}
		World.Active = host._world;
		Driver.DeferredRanFor = 5;
		SimContext.Tick = 4;
		PhysicsStep.Pending = fault == "host physics";
		Check(host.QuickBoundary(5), "Host stalled on capture");
		PhysicsStep.Pending = false;
		World.Active = client._world;
		if (fault == "host physics")
		{
			Deliver(source.P, client);
			client.ClientRecoveryPump();
			CheckFallback();
			return;
		}
		Check(source.P.QuickMessages.TryDequeue(out var bytes), "No numbers packet");
		void Send(byte[] packet) => client.OnQuickNumbers(new BinaryReader(new MemoryStream(packet)));
		foreach (int offset in new[] { 0, 8, 12 })
		{
			var stale = (byte[])bytes.Clone();
			stale[offset] ^= 1;
			Send(stale);
		}
		Send(new byte[13]);
		Send(bytes.Concat(new byte[MaxQuickBytes]).ToArray());
		Check(client._quick.Numbers == null && !replay.CanRun(5), "Stale or oversized packet accepted");
		if (fault == "truncated") Array.Resize(ref bytes, bytes.Length - 1);
		if (fault == "schema") bytes[45] ^= 1;
		if (fault == "missing unit") client._world.Missing = true;
		if (fault == "position") client._world.Position++;
		if (fault == "next id") SimContext.NextId++;
		if (fault == "rollback") client._world.OtherState = 1;
		if (fault == "transient") client._world.Colony.Wood = 100;
		if (fault != "absent packet")
		{
			Send(bytes);
			Send(bytes.Take(20).ToArray()); // duplicate must not replace the original
		}
		Check(!replay.CanRun(5), "Consumed the frame before the ordinary confirmation");
		replay.Confirm(5);
		long id = SimContext.NextId;
		if (fault == "client physics") Driver._physicsDoneFor = 5;
		bool ok = client.QuickBoundary(5);
		Driver._physicsDoneFor = -1;
		Check(SimContext.NextId == id && client._world.Applied == 0, "Rewrote IDs or entities");
		if (fault == "transient" || fault == "delayed" || fault == "post-check")
		{
			Check(ok && client._world.Colony.Wood == 100 && client._loads == 0 && client.CatchingUp,
				"Invalid quick repair or premature return");
			client._world.Colony.Wood++;
			Check(client.QuickBoundary(5) && client._world.Colony.Wood == 101, "Applied twice during async physics");
			if (fault != "post-check")
			{
				Console.WriteLine($"PASS quick {fault}, two-tick delayed acknowledgement, stale and duplicate packets");
				return;
			}
			// The host rejects the third proof. Ignore already queued proofs until the ordered save ack.
			for (int i = 5; i <= 11; i++)
			{
				foreach (var game in players.Where(g => g != client)) LiveTick(game, i);
				if (i > 5) replay.Confirm(i);
				replay.Take(i);
				host._myHashes[i] = 42;
				client.ReplayChecksum(i, i == 9 ? 99UL : 42UL);
				Deliver(client._peer, host, source);
			}
			Check(host._attempt.LastProof == 9 && host._attempt.ReturnAt < 0, "Bad proof accepted");
			Deliver(source.P, client);
		}
		else Check(!ok && client._world.Colony.Wood == 110, "Invalid repair touched the colony: " + fault);
		client.ClientRecoveryPump();
		CheckFallback();

		void CheckFallback()
		{
			Deliver(client._peer, host, source);
			Check(host._quick == null && client._quick == null && host._attempt.LastProof == -1 &&
				host._partyStats.QuickFallbacks == (fault == "disabled" ? 0 : 1) && host._partyStats.QuickReturns == 0 &&
				host._attempt.Matches == 0 && host._attempt.ReturnAt < 0 && host.Resyncs == 0 &&
				client._loads == 1 && client.State == SessionState.Loading && client._replay.NextTick == 0 &&
				players.Sum(g => g._loads) == 1 && host.LiveParty.Players.Length == 5,
				"Should restart only this client from disk: " + fault);
			Console.WriteLine($"PASS quick {fault}, local replay once, no party resync");
		}
	}
}
