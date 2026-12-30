using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using TABMP.MP;
using TABMP.Net;
using static TABMP.MP.AuthorityWire;

// No game or Wine needed. Use the actual experiment's codec and socket threads.
static partial class Program
{
    static void Require(bool condition)
    {
        if (!condition) throw new Exception("Wire assertion failed");
    }

    static void Reject(Action f)
    {
        try { f(); }
        catch (InvalidDataException) { return; }
        catch (EndOfStreamException) { return; }
        throw new Exception("Accepted invalid input");
    }

    static void Pair(Action<TcpClient, TcpClient> test)
    {
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        try
        {
            using var client = new TcpClient();
            client.Connect((IPEndPoint)server.LocalEndpoint);
            using var host = server.AcceptTcpClient();
            Configure(host);
            Configure(client);
            test(host, client);
        }
        finally { server.Stop(); }
    }

    static void BadClient(Action<BinaryWriter> send, bool verified = true, bool room = false)
    {
        Pair((host, client) =>
        {
            using var peer = new Peer(host, 1, 20, room);
            peer.Start();
            var writer = new BinaryWriter(client.GetStream());
            if (verified)
            {
                peer.Publish(0, 42, Complete(0, 42, new List<NetCommand>()));
                Ack(writer, 0, 42);
            }
            send(writer);
            Require(SpinWait.SpinUntil(() => peer.Failure != null, 2000));
            Require(peer.VerifiedTick == (verified ? 0 : -1) && peer.Take() == null);
        });
    }

    static List<NetCommand> Decode(byte[] packet)
    {
        using var input = new BinaryReader(new MemoryStream(packet));
        uint next = 0;
        var orders = Receive(input, 0, 2, ref next, out ulong hash);
        Require(hash == 42 && next == orders.Count && input.BaseStream.Position == packet.Length);
        return orders;
    }

    static byte[] MayorPayload(int round = 1, byte index = 0, string male = "a", string female = "b",
                               string chosen = null)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(index);
        w.Write(male);
        w.Write(female);
        w.Write(chosen ?? (index == 0 ? male : female));
        w.Write(round);
        return stream.ToArray();
    }

    static void MayorElections()
    {
        NetCommand Vote(byte slot, byte index) => new NetCommand {
            Player = slot, Kind = 3, Seq = slot, Data = MayorPayload(index: index)
        };
        MayorBallot Open() => new MayorBallot(MayorPayload(), MayorPayload(index: 1));
        int NoTie() => throw new Exception("Unexpected mayor tiebreak");
        var ballot = Open();
        var wrong = Vote(1, 0);
        wrong.Data = MayorPayload(round: 2);
        Require(!ballot.Cast(wrong));
        wrong.Data = MayorPayload(male: "unknown");
        Require(!ballot.Cast(wrong) && ballot.Voted == 0);
        Require(ballot.Cast(Vote(1, 1)) && ballot.Cast(Vote(1, 0)));
        Require(ballot.Decide(3, NoTie) == null && ballot.Decide(1, NoTie).Data[0] == 1);
        Require(ballot.Decide(1, NoTie) == null && !ballot.Cast(Vote(2, 0)));
        for (int n = 1; n <= MaxPlayers; n++)
        for (int bits = 0; bits < 1 << n; bits++)
        {
            ballot = Open();
            int active = (1 << n) - 1, seconds = 0, flips = 0;
            for (int i = 0; i < n; i++)
            {
                Require(ballot.Decide(active, NoTie) == null);
                byte pick = (byte)((bits >> i) & 1);
                seconds += pick;
                Require(ballot.Cast(Vote((byte)(i + 1), pick)));
            }
            var result = ballot.Decide(active, () => { flips++; return bits & 1; });
            Require(result.Data[0] == (seconds * 2 == n ? bits & 1 : seconds * 2 > n ? 1 : 0));
            Require(flips == (seconds * 2 == n ? 1 : 0) && ballot.Decide(active, NoTie) == null);
        }
        ballot = Open();
        Require(ballot.Cast(Vote(1, 1)) && ballot.Cast(Vote(2, 0)));
        Require(ballot.Decide(7, NoTie) == null);
        Require(ballot.Decide(2, NoTie).Player == 2 && ballot.SecondCount == 0);
    }

    static void SixSeatElections()
    {
        var pair = new[] { MayorPayload(), MayorPayload(index: 1) };
        var votes = new NetCommand[6, 2];
        for (int i = 0; i < 6; ++i)
        for (int pick = 0; pick < 2; ++pick)
            votes[i, pick] = new NetCommand {
                Player = (byte)(i + 1), Kind = (ushort)CmdKind.ChooseMayor, Data = pair[pick]
            };

        // Each seat can be waiting, voting for A or voting for B. A player
        // may have left after casting a vote, leaving a hole in the roster.
        for (int code = 0; code < 729; ++code) // 3^6
        for (int active = 0; active < 64; ++active)
        for (int tie = 0; tie < 2; ++tie)
        {
            void Check(bool ok)
            {
                if (!ok) throw new Exception($"Mayor votes={code}, active={active}, coin={tie}");
            }
            var ballot = new MayorBallot(pair[0], pair[1]);
            int first = 0, second = 0, voted = 0, flips = 0;
            bool waiting = active == 0;
            for (int i = 0, digits = code; i < 6; ++i, digits /= 3)
            {
                int pick = digits % 3 - 1;
                bool present = (active & (1 << i)) != 0;
                if (pick < 0) { waiting |= present; continue; }
                voted |= 1 << i;
                if (present && pick == 0) ++first;
                if (present && pick == 1) ++second;
                Check(ballot.Cast(votes[i, pick]) && ballot.Cast(votes[i, 1 - pick]));
            }
            Check(ballot.Voted == voted);
            var result = ballot.Decide(active, () => { ++flips; return tie; });
            if (waiting)
            {
                Check(result == null && flips == 0);
                continue;
            }
            int winner = first == second ? tie : first > second ? 0 : 1;
            Check(result != null && result.Data[0] == winner && (active & (1 << (result.Player - 1))) != 0);
            Check(ballot.FirstCount == first && ballot.SecondCount == second);
            Check(ballot.Decide(active, () => throw new Exception("Second mayor decision")) == null);
            Check(flips == (first == second ? 1 : 0));
        }
    }

    static void MayorCodec()
    {
        var first = MayorPayload();
        var offer = Complete(12, 42, new List<NetCommand>(), first);
        using (var reader = new BinaryReader(new MemoryStream(offer)))
        {
            uint seq = 0;
            byte[] seen = null;
            var commands = Receive(reader, 12, 6, ref seq, out ulong hash, room: true, offer: p => seen = p);
            Require(hash == 42 && seq == 0 && seen.AsSpan().SequenceEqual(first) && commands.Count == 0);
        }
        Reject(() => Decode(offer));
        Reject(() => Complete(12, 42, new List<NetCommand>(), MayorPayload(index: 1)));
        var second = MayorPayload(int.MaxValue, 1, new string('甲', 40), new string('乙', 40));
        Require(ValidMayor(first, out int round) && round == 1 && !ValidHud(CmdKind.ChooseMayor, first));
        Require(ValidMayor(second, out round) && round == int.MaxValue);
        Require(!ValidMayor(null, out round) && round == 0);
        for (int i = 0; i < second.Length; ++i)
            Require(!ValidMayor(second[..i], out _));

        List<NetCommand> Read(bool room, params NetCommand[] orders)
        {
            var packet = Complete(1, 42, new List<NetCommand>(orders));
            using var r = new BinaryReader(new MemoryStream(packet));
            uint seq = 0;
            var decoded = Receive(r, 1, 2, ref seq, out ulong hash, room: room);
            Require(seq == orders.Length && hash == 42 && r.BaseStream.Position == packet.Length);
            return decoded;
        }
        var vote = new NetCommand { Player = 1, Kind = (ushort)CmdKind.ChooseMayor, Data = second, IssueTime = 1, Seq = 1 };
        var hud = new NetCommand { Player = 2, Kind = (ushort)CmdKind.HudExecute, Data = new byte[69], IssueTime = 2, Seq = 2 };
        Require(Read(true, vote, hud)[0].Data.AsSpan().SequenceEqual(second));
        Reject(() => Read(false, vote));
        Reject(() => Read(true, vote, new NetCommand {
            Player = 2, Kind = (ushort)CmdKind.ChooseMayor, Data = first, IssueTime = 2, Seq = 2 }));

        var badText = MayorPayload();
        badText[2] = badText[6] = 0xff;
        var longPrefix = MayorPayload(male: "aa", chosen: "a");
        longPrefix[1] = 0x81;
        longPrefix[2] = 0;
        foreach (var bad in new[] {
            MayorPayload(0), MayorPayload(-1), MayorPayload(index: 2),
            MayorPayload(male: ""), MayorPayload(female: ""), MayorPayload(chosen: ""),
            MayorPayload(female: "a"), MayorPayload(index: 1, chosen: "a"), MayorPayload(chosen: "z"),
            MayorPayload(male: "a\n"), MayorPayload(female: "b\u0085"), MayorPayload(chosen: "a\0"),
            MayorPayload(female: new string('乙', 41)), badText, longPrefix, first[..^1], new byte[369],
            new byte[] { 0, 1, 97, 1, 98, 1, 97, 1, 0, 0, 0, 1 }
        })
        {
            Require(!ValidMayor(bad, out round) && round == 0);
            vote.Data = bad;
            Reject(() => Read(true, vote));
        }

        BadClient(w => Submit(w, 1, CmdKind.ChooseMayor, first));
        BadClient(w => Submit(w, 1, CmdKind.ChooseMayor, first), verified: false, room: true);
        BadClient(w => Submit(w, 1, CmdKind.ChooseMayor, badText), room: true);
        BadClient(w => Submit(w, 1, CmdKind.ChooseMayor, new byte[369]), room: true);
        Pair((host, client) =>
        {
            using var peer = new Peer(host, 1, 20, room: true);
            peer.Start();
            var w = new BinaryWriter(client.GetStream());
            peer.Publish(0, 42, Complete(0, 42, new List<NetCommand>()));
            Ack(w, 0, 42);
            Submit(w, 1, CmdKind.ChooseMayor, first);
            Submit(w, 1, CmdKind.ChooseMayor, first);
            Require(SpinWait.SpinUntil(() => peer.Duplicates == 1, 3000));
            Require(peer.TakeVote()?.Kind == (ushort)CmdKind.ChooseMayor && peer.TakeVote() == null && peer.Take() == null);
        });
    }

    static byte[] Waiting(int round, byte voted, byte active, uint serial)
    {
        using var b = new MemoryStream();
        using var w = new BinaryWriter(b);
        w.Write(VoteWaitHeader);
        w.Write(round);
        w.Write(voted);
        w.Write(active);
        w.Write(serial);
        return b.ToArray();
    }

    static void VoteHeartbeats()
    {
        void DecodeWait(byte[] heartbeat, long tick = 2, bool room = true)
        {
            using var packet = new MemoryStream();
            packet.Write(heartbeat);
            packet.Write(Complete(tick, 42, new List<NetCommand>()));
            packet.Position = 0;
            using var reader = new BinaryReader(packet);
            uint seq = 10;
            int seen = 0;
            var orders = Receive(reader, tick, 2, ref seq, out ulong hash,
                _ => throw new Exception("Heartbeat treated as an echo"), room,
                (round, voted, active, serial) =>
                {
                    Require(round == 1 && voted == 2 && active == 3 && serial == 1);
                    seen++;
                });
            Require(seen == 1 && seq == 10 && hash == 42 && orders.Count == 0);
        }
        var valid = Waiting(1, 2, 3, 1);
        DecodeWait(valid);
        Reject(() => DecodeWait(valid, room: false));
        Reject(() => DecodeWait(valid, tick: 0));
        Reject(() => DecodeWait(Waiting(0, 0, 3, 1)));
        Reject(() => DecodeWait(Waiting(1, 0, 0, 1)));
        Reject(() => DecodeWait(Waiting(1, 0, 4, 1)));
        Reject(() => DecodeWait(Waiting(1, 2, 1, 1)));
        Reject(() => DecodeWait(Waiting(1, 0, 3, 0)));
        BadClient(w => VoteReply(w, 1));
        BadClient(w => VoteReply(w, 1), room: true);

        Pair((host, client) =>
        {
            using var peer = new Peer(host, 1, 240, room: true, players: 2);
            peer.Start();
            Reject(() => peer.VoteHeartbeat(1, 0, 3));
            peer.Publish(0, 42, Complete(0, 42, new List<NetCommand>()));
            var writer = new BinaryWriter(client.GetStream());
            Ack(writer, 0, 42);
            Require(SpinWait.SpinUntil(() => peer.VerifiedTick == 0, 3000));
            Reject(() => peer.VoteHeartbeat(1, 0, 2)); // Our seat is absent.
            Reject(() => peer.VoteHeartbeat(1, 0, 7));
            peer.VoteHeartbeat(1, 0, 3);
            VoteReply(writer, 2);
            Require(SpinWait.SpinUntil(() => peer.Failure == "Unexpected voting reply", 3000));
            Require(peer.VerifiedTick == 0 && peer.TakeVote() == null);
        });
        Pair((host, client) =>
        {
            using var peer = new Peer(host, 1, 240, room: true);
            peer.Start();
            peer.Publish(0, 42, Complete(0, 42, new List<NetCommand>()));
            for (int i = 0; i < VoteWindow; ++i) peer.VoteHeartbeat(1, 0, 1);
            Require(peer.PendingVoteReplies == VoteWindow && peer.Failure == null);
            peer.VoteHeartbeat(1, 0, 1);
            Require(peer.Failure == "Voting reply timeout");
        });
        foreach (bool voting in new[] { false, true })
        {
            NativeHeartbeatRecovery(voting);
            Pair((host, client) =>
            {
                using var peer = new Peer(host, 1, 0, room: true, players: 1, native: true);
                peer.Publish(0, 42, NativePacket.Append(Complete(0, 42, new List<NetCommand>()), 0, 42, new byte[] { 1 }));
                void Pulse()
                {
                    if (voting) peer.VoteHeartbeat(1, 0, 1);
                    else peer.SaveHeartbeat(paused: true);
                }
                for (int i = 0; i < NativeVoteWindow; ++i) Pulse();
                Require(peer.PendingVoteReplies == NativeVoteWindow && peer.Failure == null && peer.VerifiedTick == -1);
                Pulse();
                Require(peer.Failure == (voting ? "Voting reply timeout" : "Save reply timeout"));
            });
        }
    }

    // The network thread can keep replying while nothing is presented.
    // Use real sockets and advance only the authority's idle observation.
    static void StalledDisplay()
    {
        foreach (bool voting in new[] { false, true })
        Pair((host, client) =>
        {
            using var peer = new Peer(host, 1, 0, room: true, players: 1, native: true);
            peer.Start();
            var writer = new BinaryWriter(client.GetStream());
            uint serial = 0;
            void Publish(long tick) => peer.Publish(tick, 42, NativePacket.Append(
                Complete(tick, 42, new List<NetCommand>()), tick, 42, new byte[] { 1 }));
            void Presented(long tick)
            {
                Ack(writer, tick, 42);
                Require(SpinWait.SpinUntil(() => peer.VerifiedTick == tick, 3000));
            }
            void Reply()
            {
                Require(peer.PendingVoteReplies == 1);
                VoteReply(writer, ++serial);
                Require(SpinWait.SpinUntil(() => peer.PendingVoteReplies == 0, 3000));
                Require(peer.Failure == null);
            }
            void Pulse()
            {
                if (voting) peer.VoteHeartbeat(1, 0, 1);
                else peer.SaveHeartbeat(paused: true, waitingForDisplay: true);
                Reply();
            }
            long Second() => System.Diagnostics.Stopwatch.Frequency;
            long Now() => System.Diagnostics.Stopwatch.GetTimestamp();
            Publish(0);
            Presented(0);
            Pulse();
            Require(!peer.DisplayExpired(Now() + 3600 * Second())); // Considering a choice is not a stall.
            Publish(1);
            Publish(2);
            Pulse();
            Require(!peer.DisplayExpired(Now() + 60 * Second()));
            Presented(1);
            long later = Now() + 90 * Second();
            Require(!peer.DisplayExpired(later)); // Real progress gives a new deadline.
            Require(!peer.DisplayExpired(later + 64 * Second()));
            peer.SaveHeartbeat(paused: true, manual: true);
            Reply();
            Require(!peer.DisplayExpired(later + 120 * Second()));
            peer.SaveHeartbeat();
            Reply();
            Pulse();
            long start = Now();
            if (!voting) for (int i = 3; i <= 7; ++i) Publish(i);
            Pulse();
            Require(peer.VerifiedTick == 1 && peer.Failure == null);
            Require(peer.DisplayExpired(start + 66 * Second()));
            Require(peer.Failure == "Display acknowledgement timeout" && peer.VerifiedTick == 1);
        });
    }

    static void RestoredDisplay()
    {
        foreach (bool progress in new[] { false, true })
        Pair((host, client) => Pair((first, seat) => Pair((second, retry) =>
        {
            using var peer = new Peer(host, 1, 0, room: true, players: 1,
                                      recoveryKey: Guid.NewGuid(), native: true);
            peer.Start();
            for (int tick = 0; tick <= 2; tick++)
            {
                var packet = NativePacket.Append(Complete(tick, 42, new List<NetCommand>()),
                    tick, 42, new byte[] { 1 });
                peer.Publish(tick, 42, packet);
                client.GetStream().ReadExactly(new byte[packet.Length]);
            }
            void Present(TcpClient socket, long tick)
            {
                Ack(new BinaryWriter(socket.GetStream()), tick, 42);
                Require(SpinWait.SpinUntil(() => peer.VerifiedTick == tick, 3000));
            }
            void Restore(TcpClient replacement, TcpClient desktop, int count, long during)
            {
                Require(peer.Reconnect(replacement));
                var reader = new BinaryReader(desktop.GetStream());
                long consumed = reader.ReadInt64(), written = reader.ReadInt64();
                Require(peer.Reconnecting && !peer.DisplayExpired(during));
                var writer = new BinaryWriter(desktop.GetStream());
                writer.Write(written);
                writer.Write(consumed);
                Require(SpinWait.SpinUntil(() => !peer.Reconnecting && peer.Recoveries == count, 3000));
            }
            long secondTicks = System.Diagnostics.Stopwatch.Frequency;
            long idle = NativeIdleMs * secondTicks / 1000;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            Present(client, 0);
            Require(!peer.DisplayExpired(start));
            Restore(first, seat, 1, start + idle);
            long restored = start + idle + secondTicks;
            Require(!peer.DisplayExpired(restored));
            Require(!peer.DisplayExpired(restored + 4 * secondTicks));
            if (progress)
            {
                // Only a newly presented frame buys another grace period.
                Present(seat, 1);
                start = restored + 5 * secondTicks;
                Require(!peer.DisplayExpired(start));
                Restore(second, retry, 2, start + idle);
                restored = start + idle + secondTicks;
                Require(!peer.DisplayExpired(restored));
            }
            else Restore(second, retry, 2, restored + 4 * secondTicks);
            Require(!peer.DisplayExpired(restored + 5 * secondTicks - 1));
            Require(peer.DisplayExpired(restored + 5 * secondTicks));
            Require(peer.Failure == "Display acknowledgement timeout");
        })));
    }

    // Real transport, synthetic empty ticks. The last socket never consumes a
    // byte. Exercise the hash ring wrap for the other five after its rejection.
    static void SixSeats()
    {
        const int ticks = Window * 2 + 1;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        var peers = new Peer[MaxPlayers];
        var clients = new TcpClient[MaxPlayers];
        var readers = new BinaryReader[MaxPlayers];
        var writers = new BinaryWriter[MaxPlayers];
        var sequences = new uint[MaxPlayers];
        listener.Start();
        try
        {
            for (int i = 0; i < MaxPlayers; i++)
            {
                var client = clients[i] = new TcpClient();
                client.Connect((IPEndPoint)listener.LocalEndpoint);
                Configure(client);
                var host = listener.AcceptTcpClient();
                Configure(host);
                peers[i] = new Peer(host, (byte)(i + 1), ticks);
                peers[i].Start();
                readers[i] = new BinaryReader(client.GetStream());
                writers[i] = new BinaryWriter(client.GetStream());
            }
            for (int tick = 0; tick < ticks; tick++)
            {
                ulong hash = 42 + (ulong)tick;
                var packet = Complete(tick, hash, new List<NetCommand>());
                foreach (var peer in peers) peer.Publish(tick, hash, packet);
                if (tick < Window) Require(peers[MaxPlayers-1].Failure == null);
                else Require(peers[MaxPlayers-1].Failure == "Verification window full");
                for (int i = 0; i < MaxPlayers - 1; i++)
                {
                    var orders = Receive(readers[i], tick, MaxPlayers, ref sequences[i], out ulong actual);
                    Require(orders.Count == 0 && actual == hash);
                    Ack(writers[i], tick, actual);
                }
            }
            for (int i = 0; i < MaxPlayers - 1; i++)
                Require(SpinWait.SpinUntil(() => peers[i].VerifiedTick == ticks - 1, 2000));
        }
        finally
        {
            listener.Stop();
            foreach (var peer in peers) peer?.Dispose();
            foreach (var client in clients) client?.Close();
        }
    }

    static void Pacing()
    {
        var pacing = new AuthorityPacing();
        for (int i = 0; i < 10; i++)
        {
            pacing.Observe(i, false, false, 1);
            pacing.Observe(i + 10, true, true, 55);
            pacing.Observe(i + 10, true, false, 100);
        }
        Require(pacing.WakeAt(30, true, 100, 80) == 100);
        for (int i = 0; i < 8; i++)
        {
            pacing.Observe(i + 10, false, false, 24);
            pacing.Observe(i + 18, true, false, 36);
        }
        Require(pacing.WakeAt(29, true, 100, 80) == 100);
        Require(pacing.WakeAt(30, false, 100, 80) == 100);
        Require(pacing.WakeAt(30, true, 100, 105) == 100);
        Require(pacing.WakeAt(30, true, 100, 98) == 98);
        Require(pacing.WakeAt(33, true, 200, 150) == 192);
        Require(pacing.Report == "PACE SMOOTH advanced=2 maxLeadUs=8000");
        for (int i = 0; i < 32; i++) pacing.Observe(i + 34, true, false, 20);
        Require(pacing.WakeAt(68, true, 300, 250) == 300);
    }

    static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--timing")
        {
            MeasurePublication(1);
            MeasurePublication(5);
            return;
        }
        if (args.Length != 0) throw new ArgumentException("Expected no arguments or --timing");
        Pacing();
        SeatPacingTests.Run();
        SeatFrameTests.Run();
        EdgeRepairTests.Run();
        FrozenStatsTests.Run();
        NativePacketTests.Run();
        NativeFanoutTests.Run();
        NativeReturnTests.Run();
        NativeLeaveTests.Run();
        NativeDrainRecoveryTests.Run();
        NativeRecoveryTests.Run();
        NativeSocialTests.Run();
        SeatFrameLimiterTests.Run();
        SeatInterpolationTests.Run();
        EntityTests.Run();
        ViewDeltaTests.Run();
        ViewLiveTests.Run();
        RoomChecks();
        MayorCodec();
        MayorElections();
        SixSeatElections();
        RoomPasswordTests.Run();
        VoteHeartbeats();
        StalledDisplay();
        RestoredDisplay();
        DesktopSeats();
        var cmd = new NetCommand { Player = 1, Kind = 2, IssueTime = 1, Seq = 1, Data = new byte[69] };
        var orders = new List<NetCommand> { cmd };
        var frame = Complete(0, 42, orders);
        Require(Decode(frame)[0].Player == 1);
        Reject(() => Decode(Complete(1, 42, orders)));
        Reject(() => Decode(Complete(0, 42, new List<NetCommand> { cmd, cmd })));
        for (int n = 0; n < frame.Length; n++)
            Reject(() => Decode(new ArraySegment<byte>(frame, 0, n).ToArray()));
        cmd.Seq = 2;
        Reject(() => Decode(Complete(0, 42, orders)));
        cmd.Seq = 1;
        cmd.Data[3] = 128;
        Reject(() => Decode(Complete(0, 42, orders)));
        cmd.Data[3] = 0;
        BitConverter.GetBytes(float.NaN).CopyTo(cmd.Data, 12);
        Reject(() => Decode(Complete(0, 42, orders)));

        Pair((host, client) =>
        {
            var tickets = new[] { Guid.NewGuid(), Guid.NewGuid() };
            var digest = new byte[32];
            Reject(() => Join(client, tickets[1], 100, new byte[31], 20));
            Join(client, tickets[1], 100, digest, 20);
            Require(Identify(host, tickets, 100, digest, 20) == 1);
            Join(client, tickets[0], 100, digest, 20);
            digest[31] = 1;
            Reject(() => Identify(host, tickets, 100, digest, 20));
        });
        BadClient(w => Submit(w, 1, CmdKind.TestEnd, new byte[69]));
        BadClient(w => Submit(w, 2, CmdKind.HudRightClick, new byte[69]));
        BadClient(w => Submit(w, 1, CmdKind.HudRightClick, new byte[4096]));
        BadClient(w => Ack(w, 0, 42), false);
        BadClient(w => Submit(w, 1, CmdKind.HudRightClick, new byte[69]), false);
        BadClient(w => Ack(w, 0, 42));

        Pair((host, client) =>
        {
            using var peer = new Peer(host, 2, 2);
            peer.Start();
            var writer = new BinaryWriter(client.GetStream());
            var start = Complete(0, 42, new List<NetCommand>());
            peer.Publish(0, 42, start);
            Require(Decode(new BinaryReader(client.GetStream()).ReadBytes(start.Length)).Count == 0);
            Ack(writer, 0, 42);
            for (int i = 0; i < 2; i++) Submit(writer, 1, CmdKind.HudRightClick, new byte[69]);
            Require(SpinWait.SpinUntil(() => peer.Duplicates == 1, 2000));
            Require(peer.Take(3, 3) == null && peer.Take(4, 3)?.Player == 2 && peer.Take(4, 3) == null);
            peer.Publish(1, 42, Complete(1, 42, new List<NetCommand>()));
            Ack(writer, 1, 43);
            Require(SpinWait.SpinUntil(() => peer.Failure != null, 2000));
            Require(peer.VerifiedTick == 0);
        });

        SixSeats();
        Console.WriteLine("PASS  authority and seat pacing, entity checks, view deltas, authority protocol, room preflight and admission, desktop seats, malformed input, duplicate and six-seat backlog checks");
    }
}
