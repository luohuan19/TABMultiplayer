using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TABMP.Net;

namespace TABMP.MP;

public sealed partial class Session
{
	// The old path serialized a payload first and prefixed it in Peer.Send.
	private static byte[] LegacyFrame(MsgType type, Action<BinaryWriter> write)
	{
		using var bytes = new MemoryStream();
		using var writer = new BinaryWriter(bytes);
		write(writer);
		writer.Flush();
		return BitConverter.GetBytes((int)bytes.Length + 1).Append((byte)type).Concat(bytes.ToArray()).ToArray();
	}

	private static void PartyTrafficTests()
	{
		var order = new NetCommand { Player = 7, Kind = 4, IssueTime = 1500, Seq = 99, Data = new byte[9001] };
		foreach (long tick in new[] { 0L, 3L, 0x0102030405060708L, long.MaxValue })
		{
			const ulong hash = 0xfedcba9876543210UL;
			Check(PartyFrame.Checksum(tick, hash).SequenceEqual(LegacyFrame(MsgType.Checksum, w =>
				{ w.Write(tick); w.Write(hash); })), "Checksum wire format changed");
			foreach (var commands in new[] { new List<NetCommand>(), new List<NetCommand> { order, order } })
			{
				byte[] actual = PartyFrame.Input(7, tick, commands);
				Check(actual.SequenceEqual(LegacyFrame(MsgType.InputN, w =>
					{ w.Write((byte)7); w.Write(tick); NetCommand.WriteList(w, commands); })), "InputN wire format changed");
				var decoded = PartyFrame.ReadInput(actual[5..], out int player, out long received);
				Check(received == tick && player == 7 && decoded.Count == commands.Count &&
					PartyFrame.Input(player, received, decoded).SequenceEqual(actual), "InputN round trip failed");
			}
		}
		byte[] broken = PartyFrame.Input(2, 7, new())[5..];
		broken[9] = 1;
		bool rejected = false;
		try { PartyFrame.ReadInput(broken, out _, out _); }
		catch (EndOfStreamException) { rejected = true; }
		Check(rejected, "A truncated real command became an empty input");
		Console.WriteLine("PASS protocol 10 byte compatibility, empty inputs, large commands and checksums");

		var games = PartyOf(6, 3);
		var host = games[0];
		var sender = host._pp[0];
		host._pp[3].P.Connected = false;
		host._pp[4].InGame = false;
		foreach (var commands in new[] { new List<NetCommand>(), new List<NetCommand> { order } })
		{
			long tick = commands.Count == 0 ? 4 : 5;
			host.RelayPartyInput(sender, PartyFrame.Input(7, tick, commands)[5..]);
			var frame = host._pp[1].P.LastFrame;
			Check(frame[5] == sender.Slot && ReferenceEquals(frame, host._pp[2].P.LastFrame) &&
				sender.P.LastFrame == null && host._pp[3].P.LastFrame == null && host._pp[4].P.LastFrame == null,
				"Broadcast recipients or assigned slot changed");
			games[2].ReceivePartyInput(frame[5..]);
			foreach (var game in new[] { host, games[2] })
			{
				var ls = (LockstepN)game.Lock;
				Check(ls.Committed(1) == tick && ls.Has(tick, 4) == (commands.Count > 0), "Lost a real or empty commit");
			}
		}
		var receiver = (LockstepN)games[2].Lock;
		for (int i = 1; i <= 5; i++)
		{
			Check(receiver.CanRun(i), "Relayed input missing");
			var commands = receiver.Take(i);
			if (i == 4) Check(commands.Count == 0, "Unexpected order for empty input");
			if (i == 5) Check(commands.Single().Player == 1, "Wrong source on relayed command");
			receiver.CommitFor(i);
			foreach (int other in new[] { 0, 3, 4, 5 }) receiver.ReceiveFrom(other, i + 3, new());
		}
		Console.WriteLine("PASS six-player broadcast shares one frame, preserves the sender and excludes inactive peers");

		var lockstep = new LockstepN(0, 1, 0, new[] { 0, 1, 2 });
		lockstep.Take(0);
		lockstep.CommitFor(0);
		lockstep.ReceiveFrom(1, 1, new());
		Check(lockstep.WaitingMask(1) == (1 << 2) && !lockstep.CanRun(1), "Missing input treated as empty");
		var observer = new Session { HostMode = true, Lock = lockstep, _partyStats = new PartyStability(null, "test") };
		observer._partyStats.Begin(observer.Now, 3, 1);
		observer.ObservePartyFrame(lockstep, false, true);
		observer.Now += 70;
		lockstep.ReceiveFrom(2, 1, new());
		observer.ObservePartyFrame(lockstep, false, false);
		Check(observer._partyStats.WaitingMs == 70 && observer._partyStats.Report().Contains("P3 0.07 秒"),
			"Wait at the first stalled frame was missed");
		Check(lockstep.CanRun(1) && lockstep.Take(1).Count == 0, "Real empty input did not unlock tick");
		var stats = new PartyStability(null, "test");
		stats.Begin(0, 3, 3);
		stats.Frame(1000, false, 0);
		stats.Frame(1110, false, 0);
		stats.Frame(1120, false, 6);
		stats.Frame(1160, false, 4);
		stats.Frame(1220, false, 0);
		stats.Frame(1230, false, 2);
		stats.Frame(1250, true, 0);
		stats.Frame(4000, false, 0);
		stats.Hold(4050, 44);
		stats.Frame(4550, false, 4);
		stats.Repaired(4800, 44, 0, 0, 0);
		Check(stats.LongWaits == 1 && stats.LongestWaitMs == 100 && stats.WaitingMs == 120 &&
			stats.LongFrameGaps == 1 && stats.LongestFrameGapMs == 110 &&
			stats.Report().Contains("P2 0.06 秒 P3 0.10 秒"), "Pauses, overlap or repair distorted wait statistics");
		Console.WriteLine("PASS wait streaks, per-slot overlap, host frame gaps and repair exclusion");
	}
}
