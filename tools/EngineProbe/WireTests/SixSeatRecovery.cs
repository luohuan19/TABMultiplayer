using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using TABMP.MP;
using TABMP.Net;
using static TABMP.MP.AuthorityWire;

static partial class Program
{
    static void ConnectSeats(TcpListener listener, Guid[] tokens, byte[] world, SeatConnection[] seats,
                             TcpClient[] sockets, Peer[] peers, bool native = false)
    {
        int count = peers.Length;
        for (int i = 0; i < count; i++)
        {
            tokens[i] = Guid.NewGuid();
            var ticket = LoopbackSeat(listener, tokens[i], i + 1, count);
            seats[i] = new SeatConnection(ticket, 111, world, recover: true, native: native);
            Require(SpinWait.SpinUntil(listener.Pending, 5000));
            sockets[i] = listener.AcceptTcpClient();
            var hello = new Greeting(sockets[i], 0);
            hello.Challenge(tokens, 111, world);
            Require(hello.Index == i && hello.Confirm(peers, 0, RoomMs));
            peers[i] = new Peer(sockets[i], (byte)(i + 1), 0, true, count, hello.RecoveryKey, native: native);
            peers[i].Start();
        }
    }

    static void NativeHeartbeatRecovery(bool voting)
    {
        const int last = MaxPlayers - 1, active = (1 << MaxPlayers) - 1;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var world = new byte[32];
        var peers = new Peer[MaxPlayers];
        var seats = new SeatConnection[MaxPlayers];
        var sockets = new TcpClient[MaxPlayers];
        void Wait(Func<bool> condition) => Require(SpinWait.SpinUntil(condition, 5000));
        try
        {
            ConnectSeats(listener, new Guid[MaxPlayers], world, seats, sockets, peers, native: true);
            void Frame(int index, NetCommand order = null)
            {
                var commands = new List<NetCommand>();
                if (order != null)
                {
                    order.IssueTime = order.Seq = 1;
                    commands.Add(order);
                }
                var frame = Complete(index, 42, commands, voting && index == 0 ? MayorPayload() : null);
                var packet = NativePacket.Append(frame, index, 42, new byte[] { 1 });
                foreach (var peer in peers) peer.Publish(index, 42, packet);
                foreach (var seat in seats)
                {
                    Wait(() => seat.Buffered == 1);
                    Require(seat.TryReceive(out long tick, out ulong hash, out var received) &&
                            tick == index && hash == 42 && received.Count == commands.Count && seat.Ack(tick, hash));
                }
                Wait(() => peers.All(p => p.VerifiedTick == index));
            }
            Frame(0);
            var ballot = new MayorBallot(MayorPayload(), MayorPayload(index: 1));
            void Vote(int i)
            {
                Require(seats[i].Submit(CmdKind.ChooseMayor, MayorPayload()));
                NetCommand vote = null;
                Wait(() => (vote = peers[i].TakeVote()) != null);
                Require(ballot.Cast(vote));
            }
            void Pulse()
            {
                foreach (var peer in peers)
                    if (voting) peer.VoteHeartbeat(1, ballot.Voted, active);
                    else peer.SaveHeartbeat(paused: true, manual: true);
            }
            Pulse();
            Wait(() => peers.All(p => p.PendingVoteReplies == 0));

            // Hold the replacement socket in the listener backlog. Produce
            // the full heartbeat burst without a wall-clock timeout test.
            sockets[last].Close();
            Wait(() => peers[last].Reconnecting && seats[last].Reconnecting);
            Require(NativeVoteWindow >= 15 + last);
            for (int i = 0; i < NativeVoteWindow; ++i)
            {
                if (voting && i < last) Vote(i);
                Pulse();
                Wait(() => peers.Take(last).All(p => p.PendingVoteReplies == 0));
            }
            Require(peers[last].PendingVoteReplies == NativeVoteWindow &&
                    peers.All(p => p.Failure == null && p.VerifiedTick == 0));
            using var recovery = KeepListening(listener, peers, 111, world, 0, new NativeReturns());
            Wait(() => peers[last].Recoveries == 1 && seats[last].Recoveries == 1 &&
                       peers[last].PendingVoteReplies == 0);
            // The next serial must follow the replayed replies exactly.
            Pulse();
            Wait(() => peers.All(p => p.PendingVoteReplies == 0));
            Require(peers.All(p => p.VerifiedTick == 0 && p.Failure == null && p.TakeVote() == null) &&
                    seats.All(s => s.Buffered == 0 && s.Failure == null));
            if (voting)
            {
                Require(seats[last].MayorProgress(1) == "已投 5/6 票" && seats[last].CanVote);
                Require(ballot.Decide(active, () => 0) == null);
                Vote(last);
                var decision = ballot.Decide(active, () => 0);
                Require(decision != null && ballot.FirstCount == MaxPlayers);
                Frame(1, decision);
            }
            else
            {
                Require(seats[last].HostPaused && seats[last].CanQueueOrders && !seats[last].CanVote);
                Frame(1);
            }
            Require(seats.All(s => !s.HostPaused && !s.Voting && s.Outstanding == 0 && s.CanQueueOrders));
        }
        finally
        {
            foreach (var seat in seats) seat?.Dispose();
            foreach (var peer in peers) peer?.Dispose();
            foreach (var socket in sockets) socket?.Dispose();
        }
    }

    // Isolate the work performed on Serve's simulation thread for an idle tick.
    // Use real loopback readers/writers but keep their asynchronous work and
    // the test's per-frame acknowledgement barrier outside the timed span.
    static void MeasurePublication(int count)
    {
        const int warmup = 60, samples = 300;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var peers = new Peer[count];
        var seats = new SeatConnection[count];
        var sockets = new TcpClient[count];
        var times = new double[samples];
        try
        {
            ConnectSeats(listener, new Guid[count], new byte[32], seats, sockets, peers);
            var clock = Stopwatch.StartNew();
            for (int tick = 0; tick < warmup + samples; tick++)
            {
                while (clock.Elapsed.TotalMilliseconds < tick * 1000.0 / 30) Thread.Sleep(1);
                ulong hash = 42UL + (ulong)tick;
                long start = Stopwatch.GetTimestamp();
                var orders = new List<NetCommand>();
                foreach (var peer in peers) Require(peer.Take(tick) == null);
                var packet = Complete(tick, hash, orders);
                foreach (var peer in peers) peer.Publish(tick, hash, packet);
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (tick >= warmup) times[tick - warmup] = ms;
                foreach (var seat in seats)
                {
                    Require(SpinWait.SpinUntil(() => seat.Buffered > 0, 5000));
                    Require(seat.TryReceive(out var index, out var value, out var received));
                    Require(index == tick && value == hash && received.Count == 0 && seat.Ack(index, value));
                }
                Require(SpinWait.SpinUntil(() => peers.All(p => p.VerifiedTick == tick), 5000));
            }
            Array.Sort(times);
            Console.WriteLine(FormattableString.Invariant(
                $"PUBLISH seats={count} samples={samples} meanMs={times.Average():F4} p95Ms={times[samples * 95 / 100 - 1]:F4}"));
        }
        finally
        {
            foreach (var seat in seats) seat?.Dispose();
            foreach (var peer in peers) peer?.Dispose();
            foreach (var socket in sockets) socket?.Dispose();
        }
    }

    static void SixSeatRecovery()
    {
        const int count = 6, last = count - 1, batch = 60;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var world = new byte[32];
        var tokens = new Guid[count];
        var peers = new Peer[count];
        var seats = new SeatConnection[count];
        var sockets = new TcpClient[count];
        var empty = new List<NetCommand>();
        var missed = new List<NetCommand>();
        void Wait(Func<bool> condition) => Require(SpinWait.SpinUntil(condition, 5000));
        void Publish(int first)
        {
            for (int tick = first; tick < first + batch; tick++)
            {
                ulong hash = 42UL + (ulong)tick;
                var packet = Complete(tick, hash, tick == batch ? missed : empty);
                foreach (var peer in peers) peer.Publish(tick, hash, packet);
            }
        }
        void Verify(int slot, int first)
        {
            var seat = seats[slot];
            Wait(() => seat.Buffered == batch);
            for (int i = first; i < first + batch; i++)
            {
                Require(seat.TryReceive(out long tick, out ulong hash, out var orders));
                Require(tick == i && hash == 42UL + (ulong)i);
                if (i == batch)
                    Require(orders.Count == 1 && orders[0].Player == 1 && orders[0].Kind == (ushort)CmdKind.RepairAll);
                else Require(orders.Count == 0);
                Require(seat.Ack(tick, hash));
            }
            Wait(() => peers[slot].VerifiedTick == first + batch - 1);
        }
        try
        {
            // Use the real admission greeting, retaining the physical sockets
            // so a single link can be shut down without disposing its Peer.
            ConnectSeats(listener, tokens, world, seats, sockets, peers);
            Publish(0);
            for (int i = 0; i < count; i++) Verify(i, 0);

            // Hold the returning connection in the listener backlog until
            // the other five seats have verified a batch containing a command.
            sockets[last].Close();
            Wait(() => peers[last].Reconnecting && seats[last].Reconnecting);
            Require(seats[0].Submit(CmdKind.RepairAll, Array.Empty<byte>()));
            NetCommand repair = null;
            Wait(() => (repair = peers[0].Take()) != null);
            repair.IssueTime = repair.Seq;
            missed.Add(repair);
            Publish(batch);
            for (int i = 0; i < last; i++) Verify(i, batch);
            Require(peers[last].VerifiedTick == batch - 1 && seats[last].Buffered == 0);
            using var recovery = KeepListening(listener, peers, 111, world, 0);
            Verify(last, batch);

            foreach (var peer in peers) peer.SaveHeartbeat(paused: true);
            Wait(() => Array.TrueForAll(seats, s => s.HostPaused) &&
                       Array.TrueForAll(peers, p => p.PendingVoteReplies == 0));
            Require(Array.TrueForAll(peers, p => p.VerifiedTick == 2 * batch - 1));
            Require(Array.TrueForAll(seats, s => !s.Submit(CmdKind.RepairAll, Array.Empty<byte>())));

            // Resume and wrap the verification ring several times.
            const int end = batch * 20;
            for (int first = 2 * batch; first < end; first += batch)
            {
                Publish(first);
                for (int i = 0; i < count; i++) Verify(i, first);
                Require(Array.TrueForAll(seats, s => !s.HostPaused));
            }
            foreach (var peer in peers) peer.Finish(end);
            Wait(() => Array.TrueForAll(peers, p => p.FinishReceived) &&
                       Array.TrueForAll(seats, s => s.FinalAckSent));
            for (int i = 0; i < count; i++)
            {
                int expected = i == last ? 1 : 0;
                Require(peers[i].Recoveries == expected && seats[i].Recoveries == expected);
                Require(peers[i].VerifiedTick == end - 1 && seats[i].EndedAt == end);
                Require(peers[i].Failure == null && seats[i].Failure == null && seats[i].Outstanding == 0);
            }
        }
        finally
        {
            foreach (var seat in seats) seat?.Dispose();
            foreach (var peer in peers) peer?.Dispose();
            foreach (var socket in sockets) socket?.Dispose();
        }
    }
}
