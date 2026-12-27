using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DXVision;
using TABMP.MP;
using TABMP.Net;
using static TABMP.MP.AuthorityWire;

namespace DXVision { internal sealed class DXGame { } }

// Exercise the actual empty-room loop. Replace only the engine, checkpoint
// producer and file publisher. All return admission, streams and ACKs are real.
namespace TABMP.MP
{
    public sealed partial class Session
    {
        static class Log
        {
            internal static void Info(string message) { }
            internal static void Warn(string message) { }
        }
        sealed class CheckpointWorld
        {
            internal const long Tick = 300;
            internal long PublishedTick { get; set; } = Tick;
            internal ulong PublishedHash => 42;
            internal byte[] Checkpoint() => new byte[] { 77 };
        }

        readonly CheckpointWorld nativeWorld = new();
        readonly bool unmanagedPause = false;
        internal static string CloudDirectory;
        internal Func<bool, bool> Save;
        internal bool Resumed;
        internal bool ClosedEmpty => closedEmpty;
        static void Mark(string path, string value) => File.WriteAllText(path, value);
        bool SaveCloudBoundary(DXGame game, long next, bool final, Peer[] peers, Stopwatch clock) => Save(final);
        bool ControlBoundary(DXGame game, long next, Peer[] peers, Stopwatch clock)
        {
            if (File.Exists(Path.Combine(CloudDirectory, "waiting.empty")))
                throw new InvalidOperationException("Automatic wait marker survived entry into manual pause");
            Resumed = true;
            return false;
        }

        internal bool RunEmpty(NativeReturns returns, Peer[] peers, long graceMs)
        {
            nativeReturns = returns;
            lastSequence = 0;
            var clock = Stopwatch.StartNew();
            bool closed = WaitEmptyRoom(new DXGame(), CheckpointWorld.Tick + 1, peers, clock, graceMs);
            if (!clock.IsRunning) throw new Exception("Authority clock was not restored");
            return closed;
        }

        internal void RunOpening(NativeReturns returns, Peer[] peers, string room,
                                 Func<long> elapsed, Action check)
        {
            nativeReturns = returns;
            nativeWorld.PublishedTick = 0;
            WaitForFirstNativeReceipt(peers, elapsed, check, room, null);
        }
    }
}

static partial class Program
{
    static class NativeRecoveryTests
    {
        static void Wait(Func<bool> test, int ms = 5000) => Require(SpinWait.SpinUntil(test, ms));

        // No transport required. Interrupt a non-final save exactly while
        // waiting and verify that cleanup never removes a manual hold.
        internal static void EmptyMarker()
        {
            string path = Directory.CreateTempSubdirectory().FullName;
            Session.CloudDirectory = path;
            try
            {
                string marker = Path.Combine(path, "waiting.empty"), manual = Path.Combine(path, "pause.request");
                File.WriteAllText(manual, "1");
                File.WriteAllText(Path.Combine(path, "save.request"), Guid.NewGuid().ToString("N"));
                bool entered = false;
                var runner = new Session();
                runner.Save = final =>
                {
                    Require(!final && File.ReadAllText(marker) == "1" && File.ReadAllText(manual) == "1");
                    entered = true;
                    throw new OperationCanceledException();
                };
                try { runner.RunEmpty(new NativeReturns(), Array.Empty<Peer>(), 30000); }
                catch (OperationCanceledException) { }
                Require(entered && !runner.ClosedEmpty && !File.Exists(marker) && File.ReadAllText(manual) == "1");
            }
            finally
            {
                Session.CloudDirectory = null;
                Directory.Delete(path, true);
            }
        }

        static void MissingSeat()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var world = new byte[32];
            var peers = new Peer[5];
            var tokens = Enumerable.Range(0, peers.Length).Select(_ => Guid.NewGuid()).ToArray();
            var waiting = new SeatConnection[4];
            int joined = 0;
            bool expired = false;
            try
            {
                for (int i = 0; i < waiting.Length; i++)
                    waiting[i] = new SeatConnection(LoopbackSeat(listener, tokens[i], i + 1, peers.Length),
                        111, world, true, true);
                try
                {
                    AdmitRoom(listener, tokens, peers, 111, world, 0, _ => joined++,
                        timeoutMs: 1200, recover: true, native: true);
                }
                catch (TimeoutException) { expired = true; }
                Require(expired && joined == 4 && peers[4] == null);
                Require(peers.Take(4).All(p => p.VerifiedTick < 0 && p.LastRequest == 0));
                Require(waiting.All(s => !s.CanQueueOrders && s.Buffered == 0));
            }
            finally
            {
                foreach (var seat in waiting) seat?.Dispose();
                foreach (var peer in peers) peer?.Dispose();
            }
        }

        // A ready seat has no traffic between ACK 0 and the first delta
        // while another desktop is still applying the opening world.
        static void OpeningTimeouts()
        {
            const int opening = StartAckMs + 5000;
            void Check(int live, int expected, bool returning = false, bool delay = false)
            {
                Pair((host, client) =>
                {
                    host.ReceiveTimeout = live;
                    using var peer = new Peer(host, 1, 0, room: true, players: 2,
                                              recoveryKey: Guid.NewGuid(), native: true);
                    var reader = new BinaryReader(client.GetStream());
                    var writer = new BinaryWriter(client.GetStream());
                    for (int tick = 0; tick < 2; tick++)
                    {
                        var frame = NativePacket.Append(Complete(tick, 42, new List<NetCommand>()),
                                                        tick, 42, new byte[] { 77 });
                        if (returning && tick == 0)
                        {
                            // Even a checkpoint at zero skips the lobby barrier.
                            peer.StartAt(0, 42, 0, new byte[] { 99 }, frame);
                            Require(reader.ReadByte() == 99);
                        }
                        else
                        {
                            if (tick == 0) peer.Start();
                            peer.Publish(tick, 42, frame);
                        }
                        Require(reader.ReadBytes(frame.Length).SequenceEqual(frame));
                        Ack(writer, tick, 42);
                        Wait(() => peer.VerifiedTick == tick);
                        Require(host.ReceiveTimeout == (tick == 0 ? expected : live));
                        if (tick == 0 && delay) Thread.Sleep(12000);
                        Require(!peer.Reconnecting && peer.Recoveries == 0 && peer.Failure == null);
                    }
                });
            }
            Check(10000, opening);
            Check(7000, opening, delay: Environment.GetEnvironmentVariable("TABMP_TEST_RETURN_TIMEOUT") == "1");
            Check(10000, 10000, returning: true);
            Check(30000, 30000);
            Check(0, 0); // no read deadline
        }

        static void OpeningDrop(bool cancel, bool expire)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            string path = Directory.CreateTempSubdirectory().FullName;
            string vacant = Path.Combine(path, "host.vacant"), recall = Path.Combine(path, "host.recall");
            var peers = new Peer[1];
            var returns = new NativeReturns();
            int elapsed = RoomMs - 1000, requested = 0, stop = 0;
            Task<string> task = null;
            try
            {
                var token = Guid.NewGuid();
                var world = new byte[32];
                using var initial = new SeatConnection(LoopbackSeat(listener, token, 1, 1), 111, world, true, true);
                AdmitRoom(listener, new[] { token }, peers, 111, world, 0, _ => {}, recover: true, native: true);
                using var live = KeepListening(listener, peers, 111, world, 0, returns);
                var old = peers[0];
                var ticket = LoopbackSeat(listener, NativeReturns.Credential(old.RecoveryKey, 1), 1, 1);
                byte[] Packet(long tick) => NativePacket.Append(
                    Complete(tick, 42, new List<NetCommand>()), tick, 42, new byte[] { 77 });
                old.Start();
                old.Publish(0, 42, Packet(0));
                Wait(() => initial.Buffered == 1);
                old.ExpireStart();
                initial.Dispose();
                Require(old.Failure == "Start acknowledgement timeout" && old.VerifiedTick == -1);
                var runner = new Session();
                void Check()
                {
                    if (Volatile.Read(ref requested) != 0 && returns.TryCloseEmpty())
                        throw new OperationCanceledException();
                }
                task = Task.Run(() =>
                {
                    long Now() => Volatile.Read(ref stop) == 0 ? Volatile.Read(ref elapsed) :
                        throw new OperationCanceledException();
                    try { runner.RunOpening(returns, peers, path, Now, Check); }
                    catch (OperationCanceledException) { return "cancel"; }
                    catch (TimeoutException) { return "expire"; }
                    return "ack";
                });
                Wait(() => File.Exists(vacant));
                Require(File.ReadAllText(recall) == "1" && !task.IsCompleted);
                if (cancel || expire)
                {
                    if (cancel) Volatile.Write(ref requested, 1);
                    else Volatile.Write(ref elapsed, RoomMs);
                    Require(task.Wait(5000) && task.Result == (cancel ? "cancel" : "expire"));
                    Require(!returns.Available(0, old, true) && old.VerifiedTick == -1);
                }
                else
                {
                    using var seat = new SeatConnection(ticket, 111, world, true, true, rejoin: true);
                    Wait(() => seat.Buffered == 1);
                    // StartAt starts the writer before Apply publishes the new
                    // peer. The seat may already have the packet in that gap.
                    // Its reservation must protect the room in either state.
                    Require(seat.RejoinTick == 0 && !returns.TryCloseEmpty());
                    // Proof accepted before the lobby deadline. A late
                    // cancellation cannot invalidate that generation.
                    Volatile.Write(ref requested, 1);
                    Volatile.Write(ref elapsed, RoomMs);
                    Wait(() => Volatile.Read(ref peers[0]) != old);
                    Require(Volatile.Read(ref peers[0]).VerifiedTick == -1);
                    Require(!task.Wait(100) && !returns.TryCloseEmpty());
                    Require(seat.TryReceive(out long tick, out ulong hash, out var orders, out var data));
                    Require(tick == 0 && hash == 42 && orders.Count == 0 && data.SequenceEqual(new byte[] { 77 }));
                    Require(seat.Ack(tick, hash));
                    Require(task.Wait(5000) && task.Result == "ack" && peers[0].VerifiedTick == 0);
                    peers[0].Publish(1, 42, Packet(1));
                    Wait(() => seat.Buffered == 1);
                    Require(seat.TryReceive(out tick, out hash, out orders, out data) && tick == 1 && seat.Ack(tick, hash));
                    Wait(() => peers[0].VerifiedTick == 1);
                }
                Require(!File.Exists(vacant) && !File.Exists(recall) && !runner.ClosedEmpty);
            }
            finally
            {
                Volatile.Write(ref stop, 1);
                if (task != null && !task.IsCompleted) task.Wait(5000);
                foreach (var peer in peers) peer?.Dispose();
                Directory.Delete(path, true);
            }
        }

        static void EmptyRoom(bool returnAfterFailure)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            string path = Directory.CreateTempSubdirectory().FullName;
            Session.CloudDirectory = path;
            string request = Path.Combine(path, "finish.request"), failure = Path.Combine(path, "finish.failed");
            string marker = Path.Combine(path, "waiting.empty"), manual = Path.Combine(path, "pause.request");
            File.WriteAllText(manual, "1");
            var peers = new Peer[1];
            try
            {
                var token = Guid.NewGuid();
                var world = new byte[32];
                var returns = new NativeReturns();
                using var initial = new SeatConnection(LoopbackSeat(listener, token, 1, 1), 111, world, true, true);
                AdmitRoom(listener, new[] { token }, peers, 111, world, 0, _ => {}, recover: true, native: true);
                using var live = KeepListening(listener, peers, 111, world, 0, returns);
                var old = peers[0];
                old.Start();
                old.ExpireStart();
                initial.Dispose();
                var ticket = LoopbackSeat(listener, NativeReturns.Credential(old.RecoveryKey, 1), 1, 1);
                var runner = new Session();
                if (returnAfterFailure) File.WriteAllText(request, "1");
                int attempts = 0;
                var elapsed = new Stopwatch();
                runner.Save = final =>
                {
                    Require(File.ReadAllText(marker) == "1" && File.ReadAllText(manual) == "1");
                    Require(final && !returns.TryBeginEmptySave() && !returns.TryCloseEmpty());
                    Require(!returns.Available(0, old, true));
                    Reject(() => RoomProbe.Check(ticket.Address, ticket.Port, ticket.Token, 1, 1, 0,
                           typeof(AuthorityWire).Module.ModuleVersionId, 2000));
                    if (++attempts == 1)
                    {
                        elapsed.Start();
                        if (!returnAfterFailure) throw new IOException("test disk full");
                        return false;
                    }
                    Require(!returnAfterFailure && attempts == 2 && elapsed.ElapsedMilliseconds >= 1900);
                    return true;
                };
                var task = Task.Run(() => runner.RunEmpty(returns, peers, returnAfterFailure ? 30000 : 0));
                Wait(() => File.Exists(failure) && !File.Exists(request));
                Require(File.ReadAllText(marker) == "1");
                Require(returns.Available(0, old, true));
                if (!returnAfterFailure)
                {
                    // Repeated requests (including a low-space supervisor)
                    // share the retry delay. Expiry itself is not a save.
                    File.WriteAllText(request, "1");
                    Require(task.Wait(6000) && task.Result && runner.ClosedEmpty && !runner.Resumed && attempts == 2);
                    Require(!File.Exists(marker) && File.ReadAllText(manual) == "1");
                    Require(!returns.Available(0, old, true) && !returns.TryBeginEmptySave());
                    return;
                }
                using var seat = new SeatConnection(ticket, 111, world, true, true, rejoin: true);
                Wait(() => seat.Buffered == 1);
                // An accepted return wins even before the game thread has
                // consumed its checkpoint. A repeated finish is now a normal
                // in-game control action, not an empty-room shutdown.
                File.WriteAllText(request, "1");
                Require(!returns.TryBeginEmptySave() && !returns.TryCloseEmpty());
                Require(seat.TryReceive(out long tick, out ulong hash, out var list, out var data));
                Require(tick == 300 && list.Count == 0 && data[0] == 77 && seat.Ack(tick, hash));
                Require(task.Wait(5000) && !task.Result && !runner.ClosedEmpty && runner.Resumed && attempts == 1);
                Require(!File.Exists(marker) && File.ReadAllText(manual) == "1");
            }
            finally
            {
                peers[0]?.Dispose();
                Session.CloudDirectory = null;
                Directory.Delete(path, true);
            }
        }

        static void FiveReturns()
        {
            const int n = 5;
            const long k = 300;
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var world = new byte[32];
            var data = new byte[] { 77, 88 };
            var tokens = Enumerable.Range(0, n).Select(_ => Guid.NewGuid()).ToArray();
            var keys = new Guid[n];
            var peers = new Peer[n];
            var seats = new SeatConnection[n];
            var returns = new NativeReturns();
            SeatConnection Open(int i, bool back) =>
                new SeatConnection(LoopbackSeat(listener, back ? keys[i] : tokens[i], i + 1, n),
                    111, world, true, true, back, key => keys[i] = key);

            void Read(int i, long tick, int count = 0)
            {
                var client = seats[i];
                Wait(() => client.Buffered > 0);
                Require(client.TryReceive(out long current, out ulong hash, out var commands, out var payload));
                Require(current == tick && hash == 42 && commands.Count == count &&
                        payload.SequenceEqual(data) && client.Ack(current, hash));
                Wait(() => peers[i].VerifiedTick == current);
            }

            void Publish(long tick, List<NetCommand> commands)
            {
                var packet = NativePacket.Append(Complete(tick, 42, commands), tick, 42, data);
                foreach (var peer in peers) peer.Publish(tick, 42, packet);
                for (int i = 0; i < n; i++) Read(i, tick, commands.Count);
            }

            try
            {
                for (int i = 0; i < n; i++) seats[i] = Open(i, false);
                AdmitRoom(listener, tokens, peers, 111, world, 0, _ => {}, recover: true, native: true);
                using var live = KeepListening(listener, peers, 111, world, 0, returns);
                foreach (var peer in peers) peer.Start();
                Publish(0, new List<NetCommand>());
                foreach (var seat in seats)
                    Require(seat.Pause(true) && seat.Submit(CmdKind.RepairAll, Array.Empty<byte>()));
                Wait(() => peers.All(p => p.LastRequest == 1));
                // Optionally let all five real socket grace periods expire in parallel.
                if (Environment.GetEnvironmentVariable("TABMP_TEST_LONG_SAVE") != "1")
                    foreach (var peer in peers) peer.ExpireFinish();
                foreach (var seat in seats) seat.Dispose();
                Wait(() => peers.All(p => p.Failure != null), 18000);
                Pair((host, other) =>
                {
                    Require(returns.BeginConfirmation(1, peers[1], host));
                    Require(!returns.TryBeginEmptySave() && !returns.TryCloseEmpty());
                    Require(!returns.BeginConfirmation(1, peers[1], other));
                    returns.CancelConfirmation(1, other);
                    Require(!returns.TryBeginEmptySave());
                    returns.CancelConfirmation(1, host);
                });
                Require(returns.TryBeginEmptySave());
                returns.EndEmptySave(false);
                for (int i = 0; i < n; i++) seats[i] = Open(i, true);
                Wait(() => returns.Pending && Enumerable.Range(0, n).All(i => !returns.Available(i, peers[i], true)));
                Require(!returns.TryBeginEmptySave() && !returns.TryCloseEmpty());
                int captures = 0;
                Require(returns.Apply(k, 42, 0, () => { captures++; return data; }, paused: true) == n && captures == 1);
                for (int i = 0; i < n - 1; i++) Read(i, k);
                var stuck = peers[n - 1];
                Wait(() => seats[n - 1].Buffered == 1);
                stuck.SaveHeartbeat(paused: true);
                stuck.VoteHeartbeat(1, 0, (1 << n) - 1);
                Wait(() => stuck.PendingVoteReplies == 0);
                Require(stuck.VerifiedTick == -1 && stuck.Failure == null);
                // Only the stalled game expires. Its reader was alive but
                // its display never confirmed K. A fresh process can retry.
                if (Environment.GetEnvironmentVariable("TABMP_TEST_RETURN_TIMEOUT") == "1")
                {
                    var deadline = Stopwatch.StartNew();
                    do
                    {
                        Thread.Sleep(1000);
                        foreach (var peer in peers) peer.SaveHeartbeat(paused: true);
                    } while (stuck.Failure == null && deadline.ElapsedMilliseconds < 34000);
                    Require(deadline.ElapsedMilliseconds >= 28000);
                }
                else foreach (var peer in peers) peer.ExpireReturn(long.MaxValue);
                Require(stuck.Failure != null && peers.Take(n - 1).All(p => p.Failure == null));
                seats[n - 1].Dispose();
                seats[n - 1] = Open(n - 1, true);
                Wait(() => returns.Pending);
                Require(returns.Apply(k, 42, 0, () => data, paused: true) == 1);
                Read(n - 1, k);
                Require(peers.All(p => p.LastRequest == 1 && p.Take() == null && p.TakePause() == null));
                Publish(k + 1, new List<NetCommand>());
                foreach (var seat in seats) Require(seat.Submit(CmdKind.RepairAll, Array.Empty<byte>()));
                var commands = new List<NetCommand>();
                for (int i = 0; i < n; i++)
                {
                    NetCommand cmd = null;
                    Wait(() => (cmd = peers[i].Take()) != null);
                    Require(cmd.Seq == 2 && cmd.Player == i + 1 && peers[i].Take() == null);
                    cmd.IssueTime = cmd.Seq = (uint)i + 1;
                    commands.Add(cmd);
                }
                Publish(k + 2, commands);
                returns.StopReturns();
                foreach (var peer in peers) peer.Finish(k + 3);
                Wait(() => peers.All(p => p.FinishReceived && p.Failure == null));
                Require(seats.All(s => s.FinalAckSent && s.Outstanding == 0 && s.Failure == null));
            }
            finally
            {
                foreach (var client in seats) client?.Dispose();
                foreach (var peer in peers) peer?.Dispose();
            }
        }

        internal static void Run()
        {
            EmptyMarker();
            MissingSeat();
            OpeningTimeouts();
            OpeningDrop(false, false);
            OpeningDrop(true, false);
            OpeningDrop(false, true);
            Console.WriteLine("PASS  opening world kept across host exit, first receipt, cancellation and original lobby deadline");
            EmptyRoom(true);
            EmptyRoom(false);
            FiveReturns();
            Console.WriteLine("PASS  empty-room rollback, concurrent five-player return, ACK deadline and final drain");
        }
    }
}
