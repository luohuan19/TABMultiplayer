using System;
using System.IO;
using System.Linq;
using System.Drawing;
using DXVision;
using TABMP.Sim;
using TABMP.Net;

namespace TABMP.MP;

public sealed partial class Session
{
	private static void CheckpointGuards()
	{
		using var storage = new TemporaryReport();
		World.SaveFolder = Path.GetDirectoryName(storage.LogFile);
		var folder = World.SaveFolder;
		string saved = Path.Combine(folder, "TABMP_Rec.zxsav");
		File.WriteAllText(saved, "original");
		bool incomplete = false;
		try
		{
			new CheckpointSave(folder, slot => File.WriteAllText(Path.Combine(folder, slot + ".zxsav"), "broken"));
		}
		catch (IOException) { incomplete = true; }
		Check(incomplete && Directory.GetFiles(folder).Length == 1 && File.ReadAllText(saved) == "original",
			"Incomplete capture damaged another save or left files behind");
		Console.WriteLine("PASS incomplete save pair rejected, original save untouched");

		var client = NewParty(5, 3)[2];
		World.Active = client._world;
		client.Cfg.RollingCheckpoints = true;
		client.Cfg.TestCheckpoint = true;
		client.BeginBackground();
		var window = client._checkpoints;
		var journal = client._journal;
		var ls = client.LiveParty;
		var g = DXGame.Current;
		void Pause(long tick)
		{
			while (ls.NextTick < tick)
			{
				long n = ls.NextTick;
				journal.Tick(n, ls.Take(n));
				client._myHashes[n] = 17;
			}
			Driver.DeferredRanFor = tick;
			SimContext.Tick = tick - 1;
			client.TryPausedCheckpoint(tick);
			client.Now += 1100;
			client.TryPausedCheckpoint(tick);
		}
		g.Paused = false;
		Pause(100);
		g.Paused = true;
		Deferred.Count = 1; Pause(101); Deferred.Count = 0;
		Paths.Pending = 1; Pause(102); Paths.Pending = 0;
		Mayors.CanCheckpoint = false; Pause(103); Mayors.CanCheckpoint = true;
		PhysicsStep.Pending = true; Pause(104); PhysicsStep.Pending = false;
		PhysicsRebuild.Busy = true; Pause(105); PhysicsRebuild.Busy = false;
		Driver._physicsDoneFor = 106; Pause(106); Driver._physicsDoneFor = -1;
		journal.Between(107, 2, new NetCommand { Data = new byte[1] }); Pause(107);
		Check(window.Due == 100 && client._world.SnapshotCaptures == 0, "Unsafe pause captured");
		Console.WriteLine("PASS live play, deferred actions, paths, votes, physics and phase events skip capture");

		void Confirm(long n)
		{
			for (int i = 0; i < 8; i++)
				Check(window.Compare(n+i, (ulong)i, (ulong)i, journal) == (i == 7), "Wrong confirmation threshold");
		}
		Pause(108);
		window.Compare(108, 17, 19, journal);
		// An unconfirmed boundary must not authorize history pruning.
		Check(window.Select(17, 200, journal) == null && journal.Start == 0, "Diverged boundary selected");
		long first = window.Due;
		Pause(first);
		window.Compare(first, 17, 17, journal);
		window.Compare(first+2, 17, 17, journal);
		Check(window.Select(17, first+12, journal) == null, "Gap accepted");
		Console.WriteLine("PASS mismatches and missing confirmations invalidate a candidate");

		first = window.Due;
		Pause(first);
		Confirm(first);
		long second = window.Due;
		Pause(second);
		Confirm(second);
		Check(journal.Start == first && journal.Bytes == 0 && journal.End == second, "History was pruned incorrectly");
		Check(window.Select(999, second+50, journal) == null, "Cross-session checkpoint used");
		var earlier = window.Select(17, second+7, journal);
		Check(earlier?.NextTick == first, "Recovered from too recent a save");
		earlier.Save.ReleaseFiles();
		var latest = window.Select(17, second+8, journal);
		Check(latest?.NextTick == second, "Newest confirmed save skipped");
		latest.Save.ReleaseFiles();
		string existing = Path.Combine(folder, latest.Save.Name + ".zxcheck");
		File.WriteAllText(existing, "keep me");
		var fallback = window.Select(17, second+50, journal);
		Check(fallback == earlier && File.ReadAllText(existing) == "keep me", "Did not respect occupied slot");
		fallback.Save.ReleaseFiles();
		Check(Directory.GetFiles(folder).Length == 2 && File.ReadAllText(saved) == "original", "Wrong file cleanup");
		Console.WriteLine("PASS two checkpoints, seed, age, occupied slot fallback, journal trimming and save cleanup");

		Check(ls.Suspend(client.Me, ls.Committed(client.Me)) == false, "Bad detach accepted");
		bool blocked = false;
		var active = new LockstepN(1, 2, second, new[] { 0,1,2 });
		Check(active.Suspend(1, second+1), "Could not suspend test peer");
		try { new CatchUpReplay(active, journal, 1, second - 1); }
		catch (InvalidDataException) { blocked = true; }
		Check(blocked, "Replayed missing history from tick zero");
		client._restoring = earlier;
		client._replay = new CatchUpReplay(active, journal, 1, second - 1, first);
		client._stoppingRound = 1;
		client.ReplayChecksum(first, 999);
		client.ClientRecoveryPump();
		Check(client.State == SessionState.Idle && client._peer.RecoveryMessages.Count == 1,
			"Bad early replay sent a proof instead of aborting");
		Console.WriteLine("PASS no replay across pruned history and no rejoin after bad checkpoint replay");

		var point = new RollingCheckpoint { NextTick = 100 };
		Driver._baseGameTime = 125;
		g.GameTime = 3425;
		DXGame.LastGameTimeIAUpdate = 3418;
		DXPhysicWorld.LastGameTimeUpdatePhysics = 3401.25;
		g.IAIteration = 245;
		g.IAIterationInt = 17;
		Driver.SaveClock(point);
		Driver._baseGameTime = g.GameTime = DXGame.LastGameTimeIAUpdate = DXPhysicWorld.LastGameTimeUpdatePhysics = 0;
		g.IAIteration = g.IAIterationInt = 0;
		Driver.RestoreClock(point);
		Check(Driver._baseGameTime == 125 && g.GameTime == 3425 && DXGame.LastGameTimeIAUpdate == 3418 &&
			DXPhysicWorld.LastGameTimeUpdatePhysics == 3401.25 && g.IAIteration == 245 && g.IAIterationInt == 17 &&
			SimContext.Tick == 99 && Driver.DeferredRanFor == 100 && Driver.TicksRun == 100 &&
			client._world.Rebuild == 100, "Checkpoint clock not restored");
		Console.WriteLine("PASS game, AI, tick and fractional physics clocks restored");

		DXWorldGrid.PathFindingRequest Route(int x) => new(3, new Point(x,2), new Point(7,9), 9,
			false, new object(), new object(), null, true) { Path = new() { new Point(x,1) } };
		Paths.RestoreRoutes(new[] { Route(2), Route(5) });
		var routes = Paths.CaptureRoutes(out long bytes);
		Paths.RestoreRoutes(routes);
		routes[0].Path.Clear();
		var copy = Paths.CaptureRoutes(out _);
		Check(copy.Length == 2 && copy[0].Path.Single().X == 2 && copy[1].Origin.X == 5 && copy[0].Mask == 9 &&
			copy[1].Destiny.Y == 9 && copy[0].OnPathFound == null && copy[0].UserData == null && bytes > 0,
			"Cached routes changed or reference the old scene");
		Paths.Clear();
		g.Paused = false;
		Console.WriteLine("PASS route order, mask, deep copies and no references to old scene");
	}
}
