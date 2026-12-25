using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TABMP.Net;
using TABMP.Sim;
using DXVision;

namespace TABMP.MP;

public sealed partial class Session
{
	// Only loading the proprietary engine is substituted. These tests exchange the
	// production catch-up packets and keep the ordinary LockstepN input queues alive.
	private static void Deliver(Peer wire, Session target, PartyPeer sender = null)
	{
		while (wire.RecoveryMessages.TryDequeue(out var bytes))
		{
			Check(bytes.Length == 30, "Wrong frame length");
			using var reader = new BinaryReader(new MemoryStream(bytes));
			target.OnRecovery(reader, sender);
		}
	}

	private static Session[] NewParty(int size, int delay)
	{
		int[] roster = Enumerable.Range(0, size).ToArray();
		var all = roster.Select(i => new Session { Me = i, HostMode = i == 0, _cDelay = delay,
			Lock = new LockstepN(i, delay, 0, roster) }).ToArray();
		var host = all[0];
		foreach (int i in roster.Skip(1)) host._pp.Add(new PartyPeer { Slot = i });
		SimContext.NextId = host._cNextId;
		host._partyStats = new PartyStability(null, "catchup.test");
		host._partyStats.Begin(host.Now, size, delay);
		foreach (var s in all)
		{
			s.Cfg.BackgroundCatchUp = true;
			s._hostOffersQuick = s.IsClient;
			s.BeginBackground();
		}
		return all;
	}

	private static string Orders(List<NetCommand> commands) =>
		string.Join("|", commands.Select(c => $"{c.Player}/{c.Kind}/{c.Seq}/{c.IssueTime}/{BitConverter.ToInt64(c.Data)}"));

	// This tiny state machine stands in for the engine. Host and replay advance
	// independently from the same initial state, using only the input stream.
	private static ulong Advance(ulong state, long tick, List<NetCommand> commands)
	{
		unchecked
		{
			state = state * 37 + (ulong)tick;
			foreach (var c in commands)
				state = (state + c.Player + 1) * 101 + c.Seq + (ulong)c.IssueTime + BitConverter.ToUInt64(c.Data);
			return state;
		}
	}

	private static void SimulateCatchUp(int size, int delay, int loadingTicks, int rate, bool broken = false,
		int rounds = 1, int startAt = 320, bool rolling = false, bool quick = false, bool moved = false)
	{
		using var storage = new TemporaryReport();
		World.SaveFolder = Path.GetDirectoryName(storage.LogFile);
		int isolate = startAt;
		int slot = size - 2;
		var games = NewParty(size, delay);
		var host = games[0];
		var client = games[slot];
		var sender = host._pp[slot - 1];
		sender.CanQuickRepair = quick;
		long enabled = -1, loadStarted = -1;
		if (rolling)
		{
			client.Cfg.RollingCheckpoints = true;
			client.BeginBackground();
			World.Active = client._world;
		}
		var history = new List<string>();
		var expectedEvents = new List<string>();
		var seenEvents = new List<string>();
		long first = -1, returned = -1;
		ulong hostState = 17, replayState = 17;
		int replayed = 0;
		NetCommand Event(long t, int phase) => new NetCommand { Kind = 77, Data = BitConverter.GetBytes(t), Seq = (uint)phase };

		void Traffic()
		{
			foreach (var p in host._pp) Deliver(p.P, games[p.Slot]);
			Deliver(client._peer, host, sender);
			foreach (var p in host._pp) Deliver(p.P, games[p.Slot]);
		}

		for (int tick = 0; tick < startAt + 9000; tick++)
		{
			host.Now += 1000.0 / 30;
			client.Now = host.Now;
			if (rolling && tick > 0 && tick < isolate && tick % CheckpointWindow.Interval == 0)
			{
				client._world.Position = hostState;
				Mayors.RoundForCheckpoint = 3;
				SimContext.Tick = tick - 1;
				Driver.DeferredRanFor = tick;
				DXGame.Current.Paused = true;
				client.TryPausedCheckpoint(tick);
				host.Now += 1100;
				client.Now = host.Now;
				client.TryPausedCheckpoint(tick);
				DXGame.Current.Paused = false;
				Check(client._checkpoints.Due == tick + CheckpointWindow.Interval, "Missed a pause");
				Check(Directory.GetFiles(World.SaveFolder).Length == 0, "Leaked temporary save");
			}
			if (tick == isolate)
			{
				// Force the single discrepancy before all healthy confirmations have arrived.
				client.Lock.Queue(99, BitConverter.GetBytes(-1L), 0); // never submitted
				host.Mismatch(slot, tick - 1);
				host.HostRecoveryPump();
				Check(host._candidate == sender && host._repairR < 0, "Did not wait for peer evidence");
				foreach (var p in host._pp.Where(p => p != sender)) p.Hashes[tick-1] = host._myHashes[tick-1];
				host.HostRecoveryPump();
				Traffic();
				if (quick)
				{
					Check(client._quick != null && client.State == SessionState.Running && client.CatchingUp,
						"Failed to keep the scene");
					client._world.Colony.Wood += 10;
					replayState = hostState;
				}
				else Check(client.State == SessionState.Loading && games.Sum(g => g._loads) == client._loads, "Wrong client loaded");
				Check(games.All(g => g.LiveParty.Players.Length == size - 1), "Still waiting for missing player");
				Check(host._attempt.Cut == tick + delay - 1 && !host.AdmitRecoveryInput(sender, tick + delay),
					"Stale submission accepted");
			}
			if (client.State == SessionState.Loading && loadStarted < 0) loadStarted = tick;
			if (loadStarted >= 0 && tick == loadStarted + loadingTicks)
			{
				TABMP.Sim.World.Active = client._world;
				if (rolling)
				{
					Check(client._restoring?.NextTick == 16200 && client._journal.Start == 10800 &&
						client._journal.Read(2, 1) == null, "Wrong checkpoint or history boundary");
					var point = client._restoring;
					string savePath = Path.Combine(World.SaveFolder, point.Save.Name);
					Check(File.ReadAllText(savePath + ".zxsav") == point.Save.Name &&
						File.ReadAllText(savePath + ".zxcheck") == "check", "Checkpoint save used the wrong name");
					client._world.Position = 0;
					client._world.Colony.Wood = 110;
					client.ApplyCheckpoint();
					replayState = client._world.Position;
					Check(replayState == host._myHashes[16199] && client._world.Colony.Wood == 100, "Wrong saved boundary");
				}
				client.StartReplayTicks(client._cSeed, client._cNextId, delay);
				if (rolling) Check(Mayors.RoundForCheckpoint == 3 && client._world.Rebuild == 16200, "Lost clock or mayor round");
				Check(client.Lock is CatchUpReplay, "Fresh lockstep created for client");
			}
			client.ClientRecoveryPump();
			if (tick >= isolate && !client.CatchingUp && enabled < 0) enabled = tick;
			host.HostRecoveryPump();
			Traffic();
			if (host._attempt?.ReturnAt >= 0) first = host._attempt.ReturnAt;
			if (host._partyStats.BackgroundReloads > 0)
			{
				host.HostRecoveryPump();
				Check((broken || rate <= 1) && host.Resyncs == 1 && host._partyStats.DesyncReloads == 1 &&
					host.State == SessionState.Saving && host.InGame.Count() == size - 1 && sender.InGame,
					"Expected exactly one full resync including the recovering player");
				Check(host._lastResync.Contains(broken ? "persistent mismatch" : "time limit"), "Wrong fallback reason");
				Check(host._savedAt == tick && host.InGame.All(p => p.P.Resyncs.Count == 1 &&
					p.P.Resyncs.Single().Contains("background catch-up failed")), "Resync did not use current host tick or reach all clients");
				Check(broken ? tick - isolate < 600 : tick - isolate >= 3600, "Unexpected time to resync");
				Console.WriteLine($"PASS {size} players, {(broken ? "bad hashes" : "replay no faster than live")}, others advanced {tick-isolate} ticks, one full resync");
				return;
			}
			if (tick == 2 || tick == isolate + 1 || tick == isolate + loadingTicks + 2)
			{
				foreach (int phase in new[] { 1, 2 })
				{
					if (quick ? tick >= isolate : !rolling || tick >= 16200) expectedEvents.Add($"{tick}/{phase}");
					if (client._replay == null) client._journal.Between(tick, phase, Event(tick, phase));
					else client._replay.ReceiveBetween(tick, phase, Event(tick, phase));
				}
			}

			if (quick && host._quick != null)
			{
				World.Active = host._world;
				host._world.Position = hostState;
				SimContext.Tick = tick - 1;
				Driver.DeferredRanFor = tick;
				Check(host.QuickBoundary(tick), "Host waited on quick repair");
				Check(host._pp.Where(p => p != sender).All(p => p.P.QuickMessages.IsEmpty), "Sent numbers to a healthy peer");
				while (sender.P.QuickMessages.TryDequeue(out var bytes))
					client.OnQuickNumbers(new BinaryReader(new MemoryStream(bytes)));
			}
			// The live players issue one command each every tick, including during the load.
			foreach (var game in games)
			{
				if (game.CatchingUp) continue;
				var ls = game.LiveParty;
				Check(ls.NextTick == tick && ls.CanRun(tick), $"Healthy slot {game.Me} stalled at {tick}");
				var executed = ls.Take(tick);
				game._journal?.Tick(tick, executed);
				if (game == host)
				{
					hostState = Advance(hostState, tick, executed);
					history.Add(Orders(executed));
					if (tick >= isolate && tick < isolate + delay)
						Check(executed.Count == size, "A pre-detach commit was lost");
					if (tick >= isolate + delay && (first < 0 || tick < first))
						Check(executed.Count == size - 1 && executed.All(c => c.Player != slot), "Input during isolation");
					if (tick == first) Check(executed.Any(c => c.Player == slot), "Missing first resumed input");
					Check(executed.All(c => c.Kind != 99), "A stale unsubmitted order was executed");
				}
				else Check(Orders(executed) == history[tick], "Active players diverged");
				// Sparse orders during the long opening, dense traffic throughout the recovery.
				if (startAt == 320 || tick >= startAt - delay || tick % 3 == 0)
					ls.Queue(42, BitConverter.GetBytes((long)tick), tick);
				var (future, commands) = ls.CommitFor(tick);
				if (future < 0) continue;
				if (game == client && tick >= isolate)
				{
					Check(host.AdmitRecoveryInput(sender, future), "Return rejected");
					if (returned < 0)
					{
						Check(future == first, "Rejoined on the wrong tick");
						returned = tick;
					}
				}
				foreach (var other in games.Where(g => g != game))
					other.LiveParty.ReceiveFrom(game.Me, future, commands);
			}
			host._myHashes[tick] = hostState;
			if (rolling && tick < isolate)
			{
				client._myHashes[tick] = hostState;
				client.CheckpointCompared(tick, hostState, hostState);
			}
			client._lastHostTick = tick;
			if (first >= 0 && tick >= first && !client.CatchingUp)
			{
				sender.Hashes[tick] = hostState;
				host.PartyCompare(sender, tick);
				Check(host._canCatchUp == (tick - first >= 119), "Early or missing rearm");
			}
			if (client._replay != null)
			{
				var replay = client._replay;
				replay.Confirm(tick);
				if (client.State != SessionState.Running) continue;
				for (int i = 0; i < rate && replay.CanRun(replay.NextTick); i++)
				{
					long n = replay.NextTick;
					if (n > (rolling ? 16200 : 0)) client.ReplayChecksum(n - 1, broken ? replayState ^ 1 : replayState);
					replay.Queue(99, Array.Empty<byte>(), n);
					Check(replay.CommitFor(n).tick < 0, "Playback sent gameplay input");
					for (int phase = 1; phase <= 2; phase++)
					{
						replay.RunBetween(n, phase, e => seenEvents.Add($"{BitConverter.ToInt64(e.Data)}/{e.Seq}"));
						replay.RunBetween(n, phase, _ => throw new Exception("Duplicate event"));
					}
					if (client._quick != null)
					{
						World.Active = client._world;
						client._world.Position = moved ? replayState + 1 : replayState;
						SimContext.Tick = n - 1;
						Driver.DeferredRanFor = n;
						if (!client.QuickBoundary(n))
						{
							Check(moved && client._quick.Failure == "different units or positions",
								"Quick repair failed: " + client._quick.Failure);
							seenEvents.Clear();
							replayed = 0;
							break;
						}
						if (n >= client._quick.At) Check(client._world.Colony.Wood == 100, "Client stayed divergent");
					}
					var replayedCommands = replay.Take(n);
					Check(Orders(replayedCommands) == history[(int)n], $"Lost, duplicated or reordered tick {n}");
					replayState = Advance(replayState, n, replayedCommands);
					Check(replayState == host._myHashes[n], "Replay state differed");
					replayed++;
				}
				Check(!replay.CanRun(tick + 1), "Replayed beyond the host");
				Traffic();
				if (host._attempt?.ReturnAt >= 0) first = host._attempt.ReturnAt;
			}
			if (returned >= 0 && tick > first + 120)
			{
				Check(!broken && host._partyStats.Rejoined == (quick ? 1 : client._loads) && host._partyStats.InterruptedMs == 0,
					"Wrong outcome or interruption recorded");
				Check(games.All(g => g.Resyncs == 0 && g._repairR == -1 && g.LiveParty.IsIn(slot)), "Hold or resync");
				Check(seenEvents.SequenceEqual(expectedEvents), "Missing or reordered between-tick event");
				Check(games.Sum(g => g._loads) == client._loads && client._journal.End == client.LiveParty.NextTick,
					"Healthy player reloaded or history lost");
				if (moved)
				{
					Check(host._partyStats.QuickFallbacks == 1 && host._partyStats.QuickReturns == 0 &&
						client._loads == 1 && loadStarted > isolate, "Wrong quick fallback timeline");
				}
				if (quick && !moved)
				{
					Check(client._loads == 0 && host._partyStats.QuickReturns == 1 && host._partyStats.QuickFallbacks == 0 &&
						host._quick == null && client._quick == null &&
						client._world.Dumps == 0 && client._world.Applied == 0 && host._canCatchUp &&
						enabled >= isolate + CatchUpAttempt.RequiredMatches && enabled < isolate + 30 &&
						returned >= enabled && first == returned + delay, "Unexpected quick recovery timeline");
					Console.WriteLine($"PASS quick {size} players, delay {delay}, isolated at {isolate}, orders enabled +{enabled-isolate}, first commit +{returned-isolate}, first order executed +{first-isolate} ticks, no loads or stalls");
					return;
				}
				if (client._loads < rounds)
				{
					isolate = tick + 2;
					first = returned = enabled = loadStarted = -1;
					replayed = 0;
					replayState = 17;
					seenEvents.Clear();
					continue;
				}
				Check(client._loads == rounds, "Wrong number of attempts");
				if (rolling)
				{
					Check(returned - isolate < 1200 && client._restoring == null && client._badCheckpoint == null &&
						Directory.GetFiles(World.SaveFolder).Length == 0, "Did not verify or clean up checkpoint");
					Console.Write(moved ? "PASS quick rejected position, rolling checkpoint 16200, " : "PASS rolling checkpoint 16200, ");
				}
				else if (startAt == 18000) Check(returned - isolate > 3600, "Did not exercise extended recovery");
				Console.WriteLine($"{(rolling ? "" : "PASS ")}{size} players, delay {delay}, isolated at {isolate}, simulated loading {loadingTicks} ticks, rate {rate}x, replayed {replayed}, host advanced {returned-isolate}, orders enabled +{enabled-isolate}, first input {first}, no stalls");
				return;
			}
		}
		throw new Exception("Recovery never settled");
	}

	private static void CatchUpGuards()
	{
		var games = NewParty(6, 6);
		var host = games[0];
		host._myHashes[1] = 55;
		host.Mismatch(1, 1);
		host.Mismatch(2, 1);
		Check(host._attempt == null && host._repairR >= 0, "Multiple failures isolated a healthy slot");
		games = NewParty(5, 3);
		host = games[0];
		host._pp[2].CanCatchUp = false;
		host.BeginBackground();
		Check(!host._canCatchUp, "Legacy peer put into new mode");
		host._pp[2].CanCatchUp = true;
		host.Cfg.BackgroundCatchUp = false;
		host.BeginBackground();
		Check(!host._canCatchUp, "Opt-out ignored");
		Console.WriteLine("PASS ambiguous desync, legacy clients and explicit opt-in");

		var ls = new LockstepN(0, 6, 0, new[] {0,1,2});
		var a = new CatchUpAttempt(42, 1, 0, 0);
		Check(!a.Detach(ls, 6) && a.Detach(ls, 5), "Invalid detach boundary");
		Check(!a.Detach(ls, 5), "Duplicate stop applied");
		var hashes = Enumerable.Range(0, 100).ToDictionary(x => (long)x, x => (ulong)x);
		Check(!a.Prove(2, 42, 7, 7, 8, hashes) && !a.Prove(1, 41, 7, 7, 8, hashes), "Wrong player or round");
		Check(!a.Prove(1, 42, 6, 6, 70, hashes) && !a.Prove(1, 42, 10, 10, 9, hashes), "Stale or future proof");
		for (int i = 10; i < 17; i++) Check(!a.Prove(1, 42, i, (ulong)i, i, hashes), "Insufficient proofs");
		Check(!a.Prove(1, 42, 17, 0, 17, hashes) && a.Matches == 0, "Mismatch did not reset proof streak");
		Check(!a.Prove(1, 42, 18, 18, 18, hashes) && !a.Prove(1, 42, 20, 20, 20, hashes) &&
			a.Matches == 1 && a.Schedule(ls) < 0, "Non-consecutive evidence");
		ls.Drop(1, 5);
		Check(!ls.Rejoin(1, 5, 50), "Stale return revived a disconnected slot");
		Check(a.Expired(CatchUpAttempt.TimeoutMs + 1), "No recovery deadline");
		Console.WriteLine("PASS proof window, wrong player, stale round, lost connection, deadline");

		a = new CatchUpAttempt(1, 1, 0, 0);
		Check(a.Expired(3001) && a.Detach(new LockstepN(0, 2, 0, new[] {0,1,2}), 1), "Missing stop deadline");
		a.Progress(100, 10000, 1000);
		a.Progress(10001, 10000, 110000);
		a.Progress(200, 10100, 115000);
		Check(a.Expired(120001) && a.Matches == 0, "Extended without reducing backlog");
		for (int n = 0; n < 25; n++)
		{
			a.Progress(500 + 1000*n, 10200 + 700*n, 115000 + 20000*n);
			Check(!a.Expired(120000 + 20000*n) && a.Matches == 0, "Progress changed proofs or failed to extend");
		}
		Check(a.Expired(CatchUpAttempt.HardLimitMs + 1), "No upper limit on recovery");
		Console.WriteLine("PASS shrinking backlog can extend time without bypassing proof or hard deadline");

		var bad = new CatchUpJournal(100);
		bad.Tick(0, new() { new NetCommand { Data = new byte[11] } });
		Check(!bad.Complete && bad.Bytes == 0, "Journal retained excess data");
		var gap = new CatchUpJournal();
		gap.Tick(1, new());
		Check(!gap.Complete, "Skipped tick accepted");
		var journal = new CatchUpJournal();
		byte[] bytes = { 4, 7 };
		journal.Tick(0, new() { new NetCommand { Kind = 2, Data = bytes } });
		bytes[0] = 9;
		Check(journal.Read(0,0)[0].Data[0] == 4, "Replay references live mutable command data");
		Console.WriteLine("PASS history gap, byte limit and copy isolation");

		ls = new LockstepN(1, 3, 0, new[] {0,1,2});
		ls.Take(0);
		Check(ls.Suspend(1, 2), "Suspend failed");
		var replay = new CatchUpReplay(ls, journal, 1, 0);
		replay.Confirm(0);
		replay.Take(0);
		Check(replay.Drained, "Replay did not reach live");
		replay.ReceiveBetween(1, 2, new NetCommand { Data = new byte[] { 44 } });
		Check(!replay.Drained && !replay.CanRun(1), "Pending event lost on return");
		replay.Confirm(1);
		int results = 0;
		replay.RunBetween(1, 2, cmd => results += cmd.Data[0]);
		replay.Take(1);
		Check(replay.Drained && results == 44, "Failed to drain a paused event");
		bool refused = false;
		try { replay.Confirm(3); }
		catch (InvalidDataException) { refused = true; }
		Check(refused, "Gap in host confirmations accepted");
		Console.WriteLine("PASS paused decision at handoff and missing host tick");

		games = NewParty(6, 6);
		host = games[0];
		var peer = host._pp[0];
		host._myHashes[0] = 17;
		foreach (var p in host._pp.Skip(1)) p.Hashes[0] = 17;
		host.Mismatch(1, 0);
		host.HostRecoveryPump();
		Check(host._recovering == peer, "Recovery did not start");
		host.HostRecoveryMessage(Recovery.Abort, -1, 0);
		peer.P.Connected = false;
		host.RecoveryPeerLeft(peer);
		host.HostRecoveryPump();
		Check(host._recovering == null && host._recoveryFailure == null && host._partyStats.BackgroundDrops == 1 &&
			host.Resyncs == 0, "Reloaded without a disconnected player");
		Console.WriteLine("PASS disconnect cancels pending resync, ordinary reconnect path available");

		foreach (string cause in new[] { "abort", "second mismatch", "no stop", "wrong boundary", "late return" })
		{
			games = NewParty(6, 6);
			host = games[0];
			host._myHashes[0] = 17;
			foreach (var p in host._pp.Skip(1)) p.Hashes[0] = 17;
			host.Mismatch(1, 0);
			host.HostRecoveryPump();
			switch (cause)
			{
				case "abort":
					// Invalidate the real journal on the client and deliver Stop.
					games[1]._journal.Invalidate();
					Deliver(host._pp[0].P, games[1]);
					Deliver(games[1]._peer, host, host._pp[0]);
					Check(games[1].State == SessionState.Idle && host._recoveryFailure != null, "Missing history ignored");
					host.HostRecoveryMessage(Recovery.Abort, -1, 0);
					break;
				case "second mismatch": host.Mismatch(2, 0); break;
				case "no stop": host.Now += 3001; break;
				case "wrong boundary": host.HostRecoveryMessage(Recovery.Stopped, 6, 0); break;
				case "late return":
					host.HostRecoveryMessage(Recovery.Stopped, 5, 0);
					for (int i = 0; i < 14; i++)
					{
						host.LiveParty.Take(i);
						host.LiveParty.CommitFor(i);
						host._myHashes[i] = 9;
						host.HostRecoveryMessage(Recovery.Proof, i, 9);
					}
					Check(host._attempt.ReturnAt > 0, "No return scheduled");
					host.LiveParty.Take(host._attempt.ReturnAt - 1);
					break;
			}
			Check(host.Resyncs == 0 && host._repairR == -1, "Restarted inside a network or driver callback");
			host.HostRecoveryPump();
			host.HostRecoveryPump();
			Check(host.Resyncs == 1 && host._partyStats.BackgroundReloads == 1 && host._partyStats.DesyncReloads == 1 &&
				host.InGame.Count() == 5 && host.InGame.All(p => p.P.Resyncs.Count == 1) && host._partyStats.Drops == 0, "Failure lost a player or duplicated resync");
			Console.WriteLine("PASS single party resync after " + cause);
		}
	}
}
