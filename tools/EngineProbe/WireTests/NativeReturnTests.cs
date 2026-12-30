using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using TABMP.MP;
using TABMP.Net;
using static TABMP.MP.AuthorityWire;

static partial class Program
{
    static class NativeReturnTests
    {
        static readonly List<NetCommand> Empty = new();
        static void Wait(Func<bool> condition) => Require(SpinWait.SpinUntil(condition, 5000));

        static byte[] Packet(long tick, byte[] data, NetCommand order = null)
        {
            var standard = Complete(tick, 42, order == null ? Empty : new List<NetCommand> { order });
            return NativePacket.Append(standard, tick, 42, data);
        }

        static void Consume(SeatConnection seat, Peer peer, long tick, byte[] data, uint sequence = 0)
        {
            Wait(() => seat.Buffered > 0);
            Require(seat.TryReceive(out long applied, out ulong hash, out var orders, out var payload));
            Require(applied == tick && hash == 42 && payload.AsSpan().SequenceEqual(data));
            Require(sequence == 0 ? orders.Count == 0 : orders.Count == 1 && orders[0].Seq == sequence);
            Require(seat.Ack(applied, hash));
            Wait(() => peer.VerifiedTick == applied);
        }

        static void LobbyReturn()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var tokens = new[] { Guid.NewGuid(), Guid.NewGuid() };
            var peers = new Peer[2];
            var world = new byte[32];
            Guid credential = default;
            int departed = 0, joined = 0;
            var guest = LoopbackSeat(listener, tokens[1], 2, 2);
            var module = typeof(AuthorityWire).Module.ModuleVersionId;
            void Check(Guid token, bool returning) => RoomProbe.Check(guest.Address, guest.Port, token,
                2, 2, 0, module, 3000, returning: returning);
            using var stop = new CancellationTokenSource();
            var lobby = System.Threading.Tasks.Task.Run(() => AdmitRoom(listener, tokens, peers, 111, world, 0,
                slot => Interlocked.Increment(ref joined), recover: true, native: true,
                checkLobby: () => stop.Token.ThrowIfCancellationRequested(),
                guestLeft: slot => { Require(slot == 2); Interlocked.Increment(ref departed); }));
            try
            {
                using var retained = new ManualResetEventSlim();
                using (var original = new SeatConnection(guest, 111, world, true, true,
                           retain: key => { credential = key; retained.Set(); }))
                {
                    Require(retained.Wait(5000));
                    Wait(() => Volatile.Read(ref joined) == 1);
                    Reject(() => Check(credential, true)); // cannot replace a connected guest
                }
                Wait(() => Volatile.Read(ref departed) == 1);
                Require(!lobby.IsCompleted && peers[1] == null);
                Reject(() => Check(tokens[1], false)); // stale seat ZIP
                Reject(() => Check(credential, false)); // cannot use a recall as a new admission
                Check(credential, true);
                var saved = LoopbackSeat(listener, credential, 2, 2);
                using (var retry = new SeatConnection(saved, 111, world, true, true, rejoin: true))
                {
                    Wait(() => Volatile.Read(ref joined) == 2);
                    Require(!lobby.IsCompleted && peers[1].LobbyCredential == credential);
                }
                Wait(() => Volatile.Read(ref departed) == 2);
                using var host = new SeatConnection(LoopbackSeat(listener, tokens[0], 1, 2), 111, world, true, true);
                Wait(() => Volatile.Read(ref joined) == 3);
                Require(!lobby.IsCompleted && peers[0] != null && peers[1] == null);
                Check(credential, true);
                using var replacement = new SeatConnection(saved, 111, world, true, true, rejoin: true);
                Require(lobby.Wait(5000) && joined == 4);
                var returns = new NativeReturns();
                using var live = KeepListening(listener, peers, 111, world, 0, returns);
                var data = new byte[] { 1, 9, 3 };
                foreach (var peer in peers)
                {
                    peer.Start();
                    peer.Publish(0, 42, Packet(0, data));
                }
                Consume(host, peers[0], 0, data);
                Consume(replacement, peers[1], 0, data);
                Require(!replacement.Reconnecting && replacement.RejoinTick == -1);
                Require(returns.Select(1, false, out _, out _) == credential);
                Reject(() => Check(credential, true)); // still connected after the start
            }
            finally
            {
                stop.Cancel();
                foreach (var peer in peers) peer?.Dispose();
            }
        }

        static void DisplayHeartbeatRequiresBacklog()
        {
            foreach (bool startConfirmed in new[] { false, true })
            {
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                using var client = new TcpClient();
                client.Connect((IPEndPoint)listener.LocalEndpoint);
                using var peer = new Peer(listener.AcceptTcpClient(), 1, 0, room: true, players: 1, native: true);
                peer.Start();
                using var w = new BinaryWriter(client.GetStream());
                peer.Publish(0, 42, Packet(0, new byte[] { 1 }));
                if (startConfirmed)
                {
                    Ack(w, 0, 42);
                    Wait(() => peer.VerifiedTick == 0);
                }
                w.Write(DisplayAlive);
                Wait(() => peer.Failure != null);
                Require(peer.Failure == "Unexpected display heartbeat" &&
                    peer.VerifiedTick == (startConfirmed ? 0 : -1));
            }
        }

        static void EarlyStartAndGuestRotation()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var peers = new Peer[5];
            var world = new byte[32];
            var tickets = Array.ConvertAll(peers, _ => Guid.NewGuid());
            var guestTicket = LoopbackSeat(listener, tickets[1], 2, peers.Length);
            var hostTicket = LoopbackSeat(listener, tickets[0], 1, peers.Length);
            Guid next = Guid.NewGuid(), retained = default;
            int retired = 0;
            using var rotating = new ManualResetEventSlim();
            using var publish = new ManualResetEventSlim();
            var returns = new NativeReturns(slot => Interlocked.Increment(ref retired), slot =>
            {
                Require(slot == 2);
                rotating.Set();
                Require(publish.Wait(5000));
                return next;
            });
            void Probe(Guid token) => RoomProbe.Check(guestTicket.Address, guestTicket.Port, token, 2, peers.Length,
                0, typeof(AuthorityWire).Module.ModuleVersionId, 3000);
            try
            {
                int admitted = 0;
                using var host = new SeatConnection(hostTicket, 111, world, true, true);
                AdmitRoom(listener, tickets, peers, 111, world, 0,
                    slot => { Require(slot == 1); admitted++; }, timeoutMs: 5000, recover: true, native: true,
                    startEarly: _ => true); // Cannot start until the host actually connects.
                Require(admitted == 1 && peers[0].Failure == null);
                using var live = KeepListening(listener, peers, 111, world, 0, returns);
                byte[] data = { 4, 5 };
                foreach (var peer in peers)
                {
                    peer.Start();
                    peer.Publish(0, 42, Packet(0, data));
                }
                Consume(host, peers[0], 0, data);
                Require(!host.Releasable && !host.Leave() && !returns.TryCloseEmpty());
                for (int i = 1; i < peers.Length; ++i)
                    Require(peers[i].Failure != null && peers[i].VerifiedTick == -1 && peers[i].UnassignedTicket == tickets[i]);

                Probe(tickets[1]);
                Require(retired == 0 && !returns.Pending);
                using var guest = new SeatConnection(guestTicket, 111, world, true, true,
                    retain: key => retained = key);
                Wait(() => returns.Pending && Volatile.Read(ref retired) == 1);
                Reject(() => Probe(tickets[1]));
                Require(returns.Apply(100, 42, 8, () => data, paused: true) == 1);
                Consume(guest, peers[1], 100, data);
                Require(guest.LateJoin && guest.Releasable && guest.HostPaused && retained != Guid.Empty);
                Require(!guest.Submit(CmdKind.RepairAll, Array.Empty<byte>()));
                peers[1].Publish(101, 42, Packet(101, data));
                Consume(guest, peers[1], 101, data);
                Require(guest.Submit(CmdKind.RepairAll, Array.Empty<byte>()));
                Wait(() => peers[1].LastRequest == 1);
                // Permanent disconnect keeps the personal return, not the ZIP.
                peers[1].ExpireFinish();
                guest.Dispose();
                Probe(retained);
                Reject(() => Probe(tickets[1]));
                Require(!rotating.IsSet);
                using var back = new SeatConnection(LoopbackSeat(listener, retained, 2, peers.Length),
                    111, world, true, true, rejoin: true);
                Wait(() => returns.Pending);
                Require(returns.Apply(102, 42, 8, () => data) == 1);
                Consume(back, peers[1], 102, data);
                Require(back.Releasable && !back.LateJoin && peers[1].LastRequest == 1);
                Require(back.Leave() && !back.Leave());
                Wait(() => back.Released && rotating.IsSet);
                // A slow password derivation cannot block a tick or a probe
                // for another seat. The old owner is already retired.
                Require(returns.Select(1, false, out _, out _) == Guid.Empty);
                peers[0].Publish(1, 42, Packet(1, data));
                Consume(host, peers[0], 1, data);
                publish.Set();
                Wait(() => returns.Select(1, false, out _, out _) == next);
                Reject(() => Probe(retained));
                Reject(() => Probe(tickets[1]));
                Probe(next);
                using var replacement = new SeatConnection(LoopbackSeat(listener, next, 2, peers.Length),
                    111, world, true, true);
                Wait(() => returns.Pending && Volatile.Read(ref retired) == 2);
                Require(returns.Apply(104, 42, 8, () => data, candidates: MayorPayload(3), votedMask: 2) == 1);
                Consume(replacement, peers[1], 104, data);
                Require(replacement.LateJoin && replacement.Releasable && peers[1].LastRequest == 0);
                Require(replacement.PendingMayorRound == 3 && !replacement.Submit(CmdKind.ChooseMayor, MayorPayload(3)));
                Reject(() => Probe(next));
            }
            finally
            {
                publish.Set();
                foreach (var peer in peers) peer?.Dispose();
            }
        }

        static void EarlyStartKeepsDisconnectedAssignments()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var peers = new Peer[3];
            var tickets = Array.ConvertAll(peers, _ => Guid.NewGuid());
            var world = new byte[32];
            var guest = LoopbackSeat(listener, tickets[1], 2, 3);
            using var stop = new CancellationTokenSource();
            int departed = 0;
            Guid saved = default;
            try
            {
                var lobby = System.Threading.Tasks.Task.Run(() => AdmitRoom(listener, tickets, peers, 111, world, 0,
                    _ => { }, timeoutMs: 10000, recover: true, native: true,
                    guestLeft: _ => Interlocked.Increment(ref departed),
                    checkLobby: () => stop.Token.ThrowIfCancellationRequested(),
                    startEarly: hasHost => hasHost && departed == 1));
                using var retained = new ManualResetEventSlim();
                using (var first = new SeatConnection(guest, 111, world, true, true,
                    retain: k => { saved = k; retained.Set(); }))
                {
                    Require(retained.Wait(5000) && first.Releasable && !first.LateJoin && !first.Leave());
                }
                Wait(() => Volatile.Read(ref departed) == 1);
                using var host = new SeatConnection(LoopbackSeat(listener, tickets[0], 1, 3), 111, world, true, true);
                Require(lobby.Wait(5000) && !peers[1].Vacant && peers[2].Vacant);
                var returns = new NativeReturns(_ => throw new Exception(), _ => throw new Exception());
                using var live = KeepListening(listener, peers, 111, world, 0, returns);
                Require(returns.Select(1, false, out _, out _) == saved);
                Reject(() => RoomProbe.Check(guest.Address, guest.Port, tickets[1], 2, 3, 0,
                    typeof(AuthorityWire).Module.ModuleVersionId, 3000));
                using var back = new SeatConnection(LoopbackSeat(listener, saved, 2, 3), 111, world,
                    true, true, rejoin: true);
                Wait(() => returns.Pending);
                byte[] data = { 7 };
                Require(returns.Apply(202, 42, 99, () => data) == 1);
                Consume(back, peers[1], 202, data);
                Require(back.Releasable && !back.LateJoin);
            }
            finally
            {
                stop.Cancel();
                foreach (var peer in peers) peer?.Dispose();
            }
        }

        static void EarlyStartDrainsPendingGreeting()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var world = new byte[32];
            var peers = new Peer[5];
            var tickets = Array.ConvertAll(peers, _ => Guid.NewGuid());
            using var halfOpen = new ManualResetEventSlim();
            using var committed = new ManualResetEventSlim();
            using var finishProof = new ManualResetEventSlim();
            using var stop = new CancellationTokenSource();
            try
            {
                var lobby = System.Threading.Tasks.Task.Run(() => AdmitRoom(listener, tickets, peers, 111, world, 0,
                    _ => { }, timeoutMs: 10000, recover: true, native: true,
                    checkLobby: () => stop.Token.ThrowIfCancellationRequested(),
                    startEarly: hasHost =>
                    {
                        if (!hasHost || !halfOpen.IsSet) return false;
                        committed.Set();
                        return true;
                    }));
                using var host = new SeatConnection(LoopbackSeat(listener, tickets[0], 1, 5), 111, world, true, true);
                using var guest = new TcpClient();
                guest.Connect((IPEndPoint)listener.LocalEndpoint);
                bool releasable = false;
                var proof = System.Threading.Tasks.Task.Run(() => RoomProbe.Authenticate(guest.GetStream(), tickets[1],
                    2, 5, 0, typeof(AuthorityWire).Module.ModuleVersionId, 111, world, 10000, stage =>
                    {
                        if (stage != "发送席位验证") return;
                        halfOpen.Set();
                        Require(finishProof.Wait(5000));
                    }, releasable: () => releasable = true));
                Require(committed.Wait(5000));
                // This guest starts connecting just after the host clicked.
                // Its socket must be accepted by the live listener instead.
                using var late = new SeatConnection(LoopbackSeat(listener, tickets[2], 3, 5), 111, world, true, true);
                Require(!lobby.IsCompleted);
                finishProof.Set();
                Require(proof.Wait(5000) && releasable && lobby.Wait(5000));
                Require(peers[1].RecoveryKey == proof.Result && !peers[1].Vacant && peers[2].Vacant);
                var returns = new NativeReturns(slot => Require(slot == 3), _ => Guid.NewGuid());
                using var live = KeepListening(listener, peers, 111, world, 0, returns);
                Wait(() => returns.Pending);
                byte[] data = { 9 };
                Require(returns.Apply(44, 42, 9, () => data) == 1);
                Consume(late, peers[2], 44, data);
                Require(late.LateJoin && late.Releasable);
            }
            finally
            {
                stop.Cancel();
                finishProof.Set();
                foreach (var peer in peers) peer?.Dispose();
            }
        }

        static void SlowLiveDisplay()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var peers = new Peer[1];
            var token = Guid.NewGuid();
            var world = new byte[32];
            using var seat = new SeatConnection(LoopbackSeat(listener, token, 1, 1), 111, world, true, true);
            AdmitRoom(listener, new[] { token }, peers, 111, world, 0, _ => {}, recover: true, native: true);
            using var peer = peers[0];
            peer.Start();
            var data = new byte[] { 1, 2, 3 };
            peer.Publish(0, 42, Packet(0, data));
            Consume(seat, peer, 0, data);
            // Keep both network threads active while the original game's
            // display is stalled. A burst alone never crosses the socket
            // timeout. Do not start the terminal drain during this test.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            const int ticks = 36 * 30;
            for (int i = 1; i <= ticks; ++i)
            {
                int delay = (int)(i * 1000L / 30 - clock.ElapsedMilliseconds);
                if (delay > 0) Thread.Sleep(delay);
                peer.Publish(i, 42, Packet(i, data));
                if (peer.Reconnecting || seat.Reconnecting || peer.Failure != null || seat.Failure != null)
                    throw new Exception($"Live display stall interrupted the transport at frame {i}");
                Require(peer.VerifiedTick == 0 && !peer.FinishReceived && !seat.Draining);
            }
            Wait(() => seat.Buffered == ticks);
            for (int i = 1; i <= ticks; ++i)
            {
                Require(seat.TryReceive(out long tick, out ulong hash, out var orders, out var payload));
                Require(tick == i && hash == 42 && orders.Count == 0 && payload.AsSpan().SequenceEqual(data));
                Require(seat.Ack(tick, hash));
            }
            Wait(() => peer.VerifiedTick == ticks);
            peer.Publish(ticks + 1, 42, Packet(ticks + 1, data));
            Consume(seat, peer, ticks + 1, data);
            Require(!peer.Reconnecting && !seat.Reconnecting && peer.Failure == null && seat.Failure == null);
            Console.WriteLine($"PASS  live display stalled {ticks/30} seconds, {ticks} updates, no reconnect or early ACK");
        }

        static void SlowTerminalDisplay()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var peers = new Peer[1];
            var token = Guid.NewGuid();
            var world = new byte[32];
            using var seat = new SeatConnection(LoopbackSeat(listener, token, 1, 1), 111, world, true, true);
            AdmitRoom(listener, new[] { token }, peers, 111, world, 0, _ => {}, recover: true, native: true);
            using var peer = peers[0];
            peer.Start();
            var data = new byte[] { 1, 2, 3 };
            peer.Publish(0, 42, Packet(0, data));
            Consume(seat, peer, 0, data);
            peer.Publish(1, 42, Packet(1, data));
            peer.Finish(2);
            Wait(() => seat.EndedAt == 2);
            Require(seat.Draining && seat.Buffered == 1 && !seat.FinalAckSent);
            Thread.Sleep(16000); // exceed both the old final drain and the transport idle timeout
            Require(peer.VerifiedTick == 0 && !peer.Reconnecting && !peer.FinishReceived && peer.Failure == null);
            Consume(seat, peer, 1, data);
            Wait(() => peer.FinishReceived && seat.FinalAckSent);
            Require(peer.Failure == null && seat.Failure == null);
        }

        static void RestartDuringRecovery()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var peers = new Peer[1];
            var returns = new NativeReturns();
            var token = Guid.NewGuid();
            var world = new byte[32];
            var first = LoopbackSeat(listener, token, 1, 1);
            using var original = new SeatConnection(first, 111, world, true, true);
            AdmitRoom(listener, new[] { token }, peers, 111, world, 0, _ => {}, recover: true, native: true);
            using var live = KeepListening(listener, peers, 111, world, 0, returns);
            using var old = peers[0];
            old.Start();
            Guid saved = NativeReturns.Credential(old.RecoveryKey, 1);
            void Probe(Guid key, Action retry) => RoomProbe.Check(first.Address, first.Port, key, 1, 1, 0,
                typeof(AuthorityWire).Module.ModuleVersionId, 3000, returning: true, onReleasing: retry);
            void Unexpected() => throw new Exception("Retried an active seat or invalid credential");
            Reject(() => Probe(saved, Unexpected));
            original.Dispose();
            Wait(() => old.Reconnecting);
            Reject(() => Probe(token, Unexpected));
            Reject(() => Probe(saved, null));
            int reports = 0;
            Probe(saved, () =>
            {
                Require(++reports == 1 && !returns.Pending && old.Failure == null);
                // The long suite also exercises the full transport grace period.
                if (Environment.GetEnvironmentVariable("TABMP_TEST_RETURN_TIMEOUT") != "1")
                    old.ExpireStart();
            });
            Require(reports == 1 && !returns.Pending && old.Failure != null && returns.Available(0, old, true));
        }

        static void ProcessReturn()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var peers = new Peer[1];
            var returns = new NativeReturns();
            var token = Guid.NewGuid();
            var world = new byte[32];
            Guid credential = default;
            var first = LoopbackSeat(listener, token, 1, 1);
            using var original = new SeatConnection(first, 111, world, true, true, retain: k => credential = k);
            AdmitRoom(listener, new[] { token }, peers, 111, world, 0, _ => {}, recover: true, native: true);
            using var live = KeepListening(listener, peers, 111, world, 0, returns);
            using var initial = peers[0];
            initial.Start();
            byte[] large = new byte[NativePacket.MaxCheckpointBytes];
            large[0] = 222;
            large[^1] = 123;
            initial.Publish(0, 42, Packet(0, large));
            Consume(original, initial, 0, large);
            Require(credential != token && credential != initial.RecoveryKey &&
                credential == NativeReturns.Credential(initial.RecoveryKey, 1));
            void Probe(Guid key) => RoomProbe.Check(first.Address, first.Port, key, 1, 1, 0,
                typeof(AuthorityWire).Module.ModuleVersionId, 5000);
            Reject(() => Probe(credential)); // Cannot take over an active seat.
            Require(!returns.Pending && returns.Apply(0, 42, 0, () => throw new Exception()) == 0);
            Require(original.Submit(CmdKind.RepairAll, Array.Empty<byte>()));
            Require(original.Submit(CmdKind.RepairAll, Array.Empty<byte>()));
            Wait(() => initial.LastRequest == 2);
            // Exhaust the ACK window as a slow seat would. The second
            // process may not inherit either unfinished request.
            initial.Publish(NativeWindow + 1, 42, Packet(NativeWindow + 1, Array.Empty<byte>()));
            Require(initial.Failure != null);
            // Let the live process try its own stream key before the full
            // return. Only that redial should suggest the return buttons.
            Wait(() => original.Failure != null);
            Require(original.Failure.Contains("自动重连") && original.Failure.Contains("重返房间") &&
                    original.Failure.Contains("重返上局") && !original.Failure.Contains("房间密码"));
            using (var fresh = new SeatConnection(first, 111, world, true, true))
            {
                Wait(() => fresh.Failure != null);
                Require(fresh.Failure.Contains("房间密码") && !fresh.Failure.Contains("重返"));
            }
            Reject(() => Probe(token));
            Reject(() => Probe(initial.RecoveryKey));
            Probe(credential);
            Probe(credential);
            var ticket = LoopbackSeat(listener, credential, 1, 1);
            using var seat = new SeatConnection(ticket, 111, world, true, true, rejoin: true);
            Wait(() => returns.Pending);
            Reject(() => Probe(credential)); // A second concurrent process cannot claim the same slot.
            const long k = 3210001;
            Require(returns.Apply(k, 42, 4578, () => large, paused: true) == 1);
            using var peer = peers[0];
            Require(!ReferenceEquals(initial, peer) && peer.RecoveryKey != initial.RecoveryKey && !returns.Pending);
            Wait(() => seat.Buffered == 1);
            Require(seat.RejoinTick == k && seat.Reconnecting && seat.HostPaused && peer.VerifiedTick == -1);
            Require(!seat.Submit(CmdKind.RepairAll, Array.Empty<byte>()) && peer.Take() == null);
            Consume(seat, peer, k, large);
            Require(!seat.Reconnecting && !seat.Submit(CmdKind.RepairAll, Array.Empty<byte>()));
            peer.SaveHeartbeat(paused: true);
            Wait(() => peer.PendingVoteReplies == 0);
            byte[] small = { 1, 2, 3 };
            peer.Publish(k + 1, 42, Packet(k + 1, small));
            Consume(seat, peer, k + 1, small);
            Require(!seat.HostPaused && seat.Submit(CmdKind.RepairAll, Array.Empty<byte>()));
            NetCommand command = null;
            Wait(() => (command = peer.Take()) != null);
            Require(command.Seq == 3);
            command.IssueTime = command.Seq = 4579;
            peer.Publish(k + 2, 42, Packet(k + 2, small, command));
            Consume(seat, peer, k + 2, small, 4579);
            Require(seat.Outstanding == 0);
            // The seat capability survives a second process exit, but
            // every stream key and input cursor is specific to its lifetime.
            peer.Publish(k + NativeWindow + 3, 42, small);
            Require(peer.Failure != null);
            seat.Dispose();
            Probe(credential);
            using var voter = new SeatConnection(ticket, 111, world, true, true, rejoin: true);
            Wait(() => returns.Pending);
            const long v = k + 5000;
            Require(returns.Apply(v, 42, 7700, () => small, candidates: MayorPayload(3), votedMask: 1) == 1);
            using var returned = peers[0];
            Consume(voter, returned, v, small);
            Require(voter.OfferAt == v && voter.PendingMayorRound == 3 && voter.Outstanding == 1);
            returned.VoteHeartbeat(3, 1, 1);
            Wait(() => voter.MayorProgress(3).Length != 0 && returned.PendingVoteReplies == 0);
            Require(!voter.Submit(CmdKind.ChooseMayor, MayorPayload(3)));
            var winner = new NetCommand { Player = 1, Kind = (ushort)CmdKind.ChooseMayor, Seq = 7701,
                IssueTime = 7701, Data = MayorPayload(3) };
            returned.Publish(v + 1, 42, Packet(v + 1, small, winner));
            returned.Finish(v + 2);
            Consume(voter, returned, v + 1, small, 7701);
            Wait(() => voter.FinalAckSent && returned.FinishReceived);
            Require(voter.PendingMayorRound == 0 && voter.Outstanding == 0 && returned.Failure == null);
            Reject(() => Probe(credential));
        }

        static void Simultaneous()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var peers = new Peer[2];
            var returns = new NativeReturns();
            var tokens = new[] { Guid.NewGuid(), Guid.NewGuid() };
            var world = new byte[32];
            using var a = new SeatConnection(LoopbackSeat(listener, tokens[0], 1, 2), 111, world, true, true);
            using var b = new SeatConnection(LoopbackSeat(listener, tokens[1], 2, 2), 111, world, true, true);
            AdmitRoom(listener, tokens, peers, 111, world, 0, _ => {}, recover: true, native: true);
            using var live = KeepListening(listener, peers, 111, world, 0, returns);
            foreach (var peer in peers)
            {
                peer.Start();
                peer.Publish(NativeWindow, 42, Array.Empty<byte>());
                Require(peer.Failure != null);
            }
            a.Dispose();
            b.Dispose();
            Guid Key(int index) => NativeReturns.Credential(peers[index].RecoveryKey, index + 1);
            var one = LoopbackSeat(listener, Key(0), 1, 2);
            var two = LoopbackSeat(listener, Key(1), 2, 2);
            using (var broken = new SeatConnection(one, 111, world, true, true, rejoin: true))
            {
                Wait(() => returns.Pending);
                Require(!returns.TryCloseEmpty()); // Both old peers failed, but a return is already queued.
                Require(returns.Apply(500, 42, 0, () => throw new InvalidDataException()) == 0);
                Require(!returns.Pending && returns.LastFailure != null);
            }
            using var left = new SeatConnection(one, 111, world, true, true, rejoin: true);
            using var right = new SeatConnection(two, 111, world, true, true, rejoin: true);
            Wait(() => !returns.Available(0, peers[0], true) && !returns.Available(1, peers[1], true));
            int captures = 0;
            byte[] frame = { 1, 2, 3 };
            Require(returns.Apply(600, 42, 0, () => { captures++; return frame; }) == 2 && captures == 1);
            using var host = peers[0];
            using var guest = peers[1];
            Consume(left, host, 600, frame);
            Consume(right, guest, 600, frame);
            host.VoteHeartbeat(1, 1, 1);
            host.VoteHeartbeat(1, 1, 3);
            Wait(() => host.PendingVoteReplies == 0);
            Require(left.Failure == null);
            host.Publish(601, 42, Packet(601, frame));
            Consume(left, host, 601, frame);
            Require(!returns.TryCloseEmpty());
            host.ExpireFinish();
            Require(!returns.TryCloseEmpty());
            guest.ExpireFinish();
            Require(returns.TryCloseEmpty() && !returns.TryCloseEmpty());
            Reject(() => RoomProbe.Check(one.Address, one.Port, one.Token, 1, 2, 0,
                typeof(AuthorityWire).Module.ModuleVersionId, 5000));
            Require(!returns.Pending && !returns.Available(0, host, true));
        }

        static void SixSeatStartAndVote()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var peers = new Peer[MaxPlayers];
            var tokens = new Guid[MaxPlayers];
            var clients = new SeatConnection[MaxPlayers];
            var returns = new NativeReturns();
            Require(!returns.TryCloseEmpty());
            var world = new byte[32];
            byte[] data = { 10, 20 };
            try
            {
                for (int i = 0; i < peers.Length; i++)
                {
                    tokens[i] = Guid.NewGuid();
                    clients[i] = new SeatConnection(LoopbackSeat(listener, tokens[i], i + 1, peers.Length),
                        111, world, true, true);
                }
                AdmitRoom(listener, tokens, peers, 111, world, 0, _ => {}, recover:true, native:true);
                using var live = KeepListening(listener, peers, 111, world, 0, returns);
                byte[] start = Packet(0, data);
                foreach (var peer in peers) { peer.Start(); peer.Publish(0, 42, start); }
                // The host exits before ACK 0. One missed deadline must
                // neither retire the five verified players nor leave the
                // failed socket open while the room is paused.
                for (int i = 1; i < peers.Length; i++) Consume(clients[i], peers[i], 0, data);
                Wait(() => clients[0].Buffered == 1);
                foreach (var peer in peers) peer.ExpireStart();
                Require(peers[0].Failure != null && peers[0].VerifiedTick == -1);
                Wait(() => clients[0].Failure != null);
                clients[0].Dispose();
                var key = NativeReturns.Credential(peers[0].RecoveryKey, 1);
                var ticket = LoopbackSeat(listener, key, 1, peers.Length);
                clients[0] = new SeatConnection(ticket, 111, world, true, true, rejoin:true);
                Wait(() => returns.Pending);
                // Opt in to a real wall-clock delay beyond the original
                // ten-second header timeout without slowing routine runs.
                if (Environment.GetEnvironmentVariable("TABMP_TEST_LONG_SAVE") == "1")
                    for (int n = 0; n < 6; n++)
                    {
                        Thread.Sleep(2000);
                        foreach (var peer in peers) peer.SaveHeartbeat();
                    }
                foreach (var peer in peers) { peer.SaveHeartbeat(); peer.SaveHeartbeat(paused:true); }
                for (int i = 1; i < peers.Length; i++)
                {
                    Wait(() => peers[i].PendingVoteReplies == 0 && clients[i].HostPaused);
                    Require(peers[i].Failure == null && peers[i].VerifiedTick == 0);
                }
                Require(returns.Apply(0, 42, 0, () => data, paused:true) == 1);
                Consume(clients[0], peers[0], 0, data);
                Require(clients[0].HostPaused && !clients[0].Submit(CmdKind.RepairAll, Array.Empty<byte>()));

                var offer = MayorPayload(1);
                var opening = NativePacket.Append(Complete(1, 42, Empty, offer), 1, 42, data);
                foreach (var peer in peers) peer.Publish(1, 42, opening);
                for (int i = 0; i < peers.Length; i++) Consume(clients[i], peers[i], 1, data);
                Require(clients[0].Submit(CmdKind.ChooseMayor, offer));
                NetCommand vote = null;
                Wait(() => (vote = peers[0].TakeVote()) != null);
                Require(vote.Seq == 1 && vote.Player == 1);
                // Lose the stream after the ballot was counted. Other
                // players can keep voting through the host's fresh load.
                peers[0].ExpireFinish();
                clients[0].Dispose();
                clients[0] = new SeatConnection(ticket, 111, world, true, true, rejoin:true);
                Wait(() => returns.Pending);
                const int all = (1 << MaxPlayers) - 1;
                for (int i = 1; i < peers.Length; i++) peers[i].VoteHeartbeat(1, 0, all - 1);
                Require(returns.Apply(1, 42, 0, () => data, candidates:offer, votedMask:1) == 1);
                foreach (var peer in peers) peer.VoteHeartbeat(1, 1, all);
                vote.IssueTime = vote.Seq = 1;
                var nextOffer = MayorPayload(2);
                var decision = NativePacket.Append(Complete(2, 42, new List<NetCommand> { vote }, nextOffer), 2, 42, data);
                foreach (var peer in peers) peer.Publish(2, 42, decision);
                // The reader has already received the following round,
                // but the UI must still present the first one at K.
                Wait(() => clients[0].Buffered == 2);
                Consume(clients[0], peers[0], 1, data);
                Require(clients[0].OfferAt == 1 && clients[0].Candidates.AsSpan().SequenceEqual(offer) &&
                        clients[0].PendingMayorRound == 1 && !clients[0].Submit(CmdKind.ChooseMayor, offer));
                for (int i = 0; i < peers.Length; i++)
                {
                    Consume(clients[i], peers[i], 2, data, 1);
                    Require(clients[i].OfferAt == 2 && clients[i].Candidates.AsSpan().SequenceEqual(nextOffer));
                    Require(clients[i].PendingMayorRound == 0 && peers[i].PendingVoteReplies == 0);
                }
                Require(clients[0].Submit(CmdKind.ChooseMayor, nextOffer));
                Wait(() => (vote = peers[0].TakeVote()) != null);
                Require(vote.Seq == 2 && peers[0].TakeVote() == null);
            }
            finally
            {
                foreach (var client in clients) client?.Dispose();
                foreach (var peer in peers) peer?.Dispose();
            }
        }

        static void RecoverPendingEnd()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var peers = new Peer[1];
            var token = Guid.NewGuid();
            var world = new byte[32];
            var ticket = LoopbackSeat(listener, token, 1, 1);
            using var seat = new SeatConnection(ticket, 111, world, true, true);
            Wait(listener.Pending);
            using var socket = listener.AcceptTcpClient();
            var greeting = new Greeting(socket, 0);
            greeting.Challenge(new[] { token }, 111, world);
            Require(greeting.Confirm(peers, 0, RoomMs));
            using var peer = peers[0] = new Peer(socket, 1, 0, true, 1, greeting.RecoveryKey, native:true);
            peer.Start();
            var data = new byte[] { 1, 2, 3 };
            peer.Publish(0, 42, Packet(0, data));
            Consume(seat, peer, 0, data);
            socket.Close();
            Wait(() => peer.Reconnecting && seat.Reconnecting);
            peer.Publish(1, 42, Packet(1, data));
            peer.Finish(2);
            // Only the live process can finish the interrupted final stream.
            var returns = new NativeReturns();
            using var live = KeepListening(listener, peers, 111, world, 0, returns);
            returns.StopReturns();
            Consume(seat, peer, 1, data);
            Wait(() => peer.FinishReceived && seat.FinalAckSent);
            Require(peer.Recoveries == 1 && seat.Recoveries == 1 && peer.Failure == null);
            Require(!returns.Available(0, peer, false) && !returns.Available(0, peer, true));
        }

        static void AbandonedPendingReturn()
        {
            Pair((initial, _) =>
            {
                using var peer = new Peer(initial, 1, 0, true, 1, Guid.NewGuid(), native:true);
                var peers = new[] { peer };
                var returns = new NativeReturns();
                returns.Open(peers, 0);
                peer.ExpireStart();
                Pair((host, guest) =>
                {
                    Require(returns.Enqueue(0, peer, Guid.NewGuid(), host));
                    guest.Close(); // The game exited during a long save.
                    Wait(() => host.Client.Poll(0, SelectMode.SelectRead));
                    int captures = 0;
                    Require(returns.Apply(321, 42, 0, () => { captures++; return new byte[] { 1 }; }) == 0);
                    Require(captures == 0 && returns.Available(0, peer, true) && peers[0] == peer);
                });
                Pair((host, guest) =>
                {
                    Require(returns.Enqueue(0, peer, Guid.NewGuid(), host));
                    returns.StopReturns();
                    Require(!returns.Pending && !returns.Available(0, peer, true));
                    Wait(() => guest.Client.Poll(0, SelectMode.SelectRead));
                    Require(guest.Available == 0);
                });
                returns.Close();
            });
        }

        internal static void Run()
        {
            Reject(() => Packet(0, new byte[NativePacket.MaxCheckpointBytes + 1]));
            Reject(() => Packet(1, new byte[NativePacket.MaxPacketBytes]));
            LobbyReturn();
            EarlyStartAndGuestRotation();
            EarlyStartKeepsDisconnectedAssignments();
            EarlyStartDrainsPendingGreeting();
            RestartDuringRecovery();
            DisplayHeartbeatRequiresBacklog();
            if (Environment.GetEnvironmentVariable("TABMP_TEST_LONG_DRAIN") == "1")
            {
                SlowLiveDisplay();
                SlowTerminalDisplay();
            }
            ProcessReturn();
            Simultaneous();
            SixSeatStartAndVote();
            RecoverPendingEnd();
            AbandonedPendingReturn();
        }
    }
}
