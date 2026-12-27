using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TABMP.MP;
using TABMP.Net;
using static TABMP.MP.AuthorityWire;

static partial class Program
{
    static class NativeDrainRecoveryTests
    {
        static void Wait(Func<bool> condition, string phase)
        {
            if (!SpinWait.SpinUntil(condition, 5000)) throw new Exception("Terminal recovery: " + phase);
        }

        // The standard fixture models an unlimited room. A fixed replay
        // ends implicitly after its last packet, with no Finish message.
        static SeatTicket Ticket(TcpListener listener, Guid token, int ticks)
        {
            if (ticks == 0) return LoopbackSeat(listener, token, 1, 1);
            var directory = Directory.CreateTempSubdirectory();
            string[] options = { "TABMP_SEAT_ADDRESS", "TABMP_SEAT_PORT", "TABMP_SEAT_PUBLIC" };
            var original = Array.ConvertAll(options, Environment.GetEnvironmentVariable);
            try
            {
                foreach (string option in options) Environment.SetEnvironmentVariable(option, null);
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                File.WriteAllText(Path.Combine(directory.FullName, "seat.txt"),
                    $"TABMP-SEAT-1\n1\n1\n{ticks}\n{port}\n{token:D}\n");
                return SeatTicket.Read(directory.FullName);
            }
            finally
            {
                for (int i = 0; i < options.Length; i++) Environment.SetEnvironmentVariable(options[i], original[i]);
                directory.Delete(true);
            }
        }

        static void CutAfterEnd(int ticks, bool reset)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var token = Guid.NewGuid();
            var world = new byte[32];
            var peers = new Peer[1];
            using var seat = new SeatConnection(Ticket(listener, token, ticks), 111, world, true, true);
            Wait(listener.Pending, "start");
            using var socket = listener.AcceptTcpClient();
            var greeting = new Greeting(socket, 0);
            greeting.Challenge(new[] { token }, 111, world);
            Require(greeting.Confirm(peers, ticks, RoomMs));
            using var peer = peers[0] = new Peer(socket, 1, ticks, true, 1, greeting.RecoveryKey, native: true);
            peer.Start();
            int count = ticks == 0 ? 2 : ticks;
            var empty = new List<NetCommand>();
            for (int i = 0; i < count; i++)
            {
                ulong hash = (ulong)i + 42;
                peer.Publish(i, hash, NativePacket.Append(Complete(i, hash, empty), i, hash, new byte[] { 1 }));
            }
            if (ticks == 0) peer.Finish(count);
            Wait(() => seat.Buffered == count && (ticks != 0 || seat.EndedAt == count), "buffered end");
            void Consume(int index)
            {
                Require(seat.TryReceive(out long tick, out ulong hash, out var orders, out var payload));
                Require(tick == index && hash == (ulong)index + 42 && orders.Count == 0 &&
                    payload.Length == 1 && payload[0] == 1 && seat.Ack(tick, hash));
            }
            for (int i = 0; i < count - 1; i++) Consume(i);
            Wait(() => peer.VerifiedTick == count - 2, "prefix ACKs");
            Require(!seat.FinalAckSent && !peer.FinishReceived && seat.Buffered == 1);
            // There won't be another downstream packet. Hold the render
            // thread back exactly as a frozen desktop would.
            if (reset) socket.Client.LingerState = new LingerOption(true, 0);
            socket.Close();
            Wait(() => peer.Reconnecting && seat.Reconnecting, "idle terminal reader");
            var returns = new NativeReturns();
            using var reconnect = KeepListening(listener, peers, 111, world, ticks, returns);
            returns.StopReturns();
            Wait(() => peer.Recoveries == 1 && seat.Recoveries == 1, "terminal recovery");
            Require(!seat.FinalAckSent && !peer.FinishReceived && peer.VerifiedTick == count - 2);
            Consume(count - 1);
            Wait(() => seat.FinalAckSent && peer.VerifiedTick == count - 1 &&
                peer.FinishReceived == (ticks == 0), "terminal ACK");
            Require(peer.Duplicates == 0 && peer.Failure == null && seat.Failure == null &&
                peer.Recoveries == 1 && seat.Recoveries == 1);
        }

        sealed class CutWrite : MemoryStream
        {
            readonly Stream wire;
            readonly int prefix;
            internal CutWrite(Stream wire, int prefix = 3) { this.wire = wire; this.prefix = prefix; }
            public override int ReadTimeout { get; set; } = 10000;
            public override int Read(byte[] buffer, int offset, int count) => wire.Read(buffer, offset, count);
            public override void Write(byte[] buffer, int offset, int count)
            {
                wire.Write(buffer, offset, prefix);
                throw new IOException("Interrupted final write");
            }
            protected override void Dispose(bool disposing)
            {
                if (disposing) wire.Dispose();
                base.Dispose(disposing);
            }
        }

        static void PartialAckBatch()
        {
            Pair((oldHost, oldSeat) => Pair((nextHost, nextSeat) =>
            {
                using var peer = new Peer(oldHost, 1, 0, room: true, players: 1,
                    recoveryKey: Guid.NewGuid(), native: true);
                peer.Start();
                // Coalesce an input and enough ACKs to cross a buffer boundary.
                // Cut inside the second hash, before the last ACK and Finish.
                const int count = 250;
                var empty = new List<NetCommand>();
                using var replies = new MemoryStream();
                using var writer = new BinaryWriter(replies);
                int cut = 0;
                for (int i = 0; i < count; ++i)
                {
                    ulong hash = 0xFEDCBA9876543210UL + (ulong)i;
                    peer.Publish(i, hash, NativePacket.Append(Complete(i, hash, empty), i, hash, new byte[] { 1 }));
                    Ack(writer, i, hash);
                    if (i == 0) Submit(writer, 1, CmdKind.RepairAll, Array.Empty<byte>());
                    if (i == 1) cut = (int)replies.Length - 3;
                }
                peer.Finish(count);
                FinishReply(writer, count);
                using var seat = new ResumeStream(new CutWrite(oldSeat.GetStream(), cut), _ =>
                {
                    Require(peer.Reconnect(nextHost));
                    return nextSeat.GetStream();
                }, native: true);
                using var reader = new BinaryReader(seat);
                uint sequence = 0;
                for (int i = 0; i < count; ++i)
                {
                    var orders = Receive(reader, i, 1, ref sequence, out ulong hash, room: true, native: true);
                    Require(NativePacket.Read(reader, i, hash, orders, null).Length == 1);
                }
                Require(Receive(reader, count, 1, ref sequence, out _, room: true, allowFinish: true) == null);
                var batch = replies.ToArray();
                var write = Task.Run(() => seat.WriteTerminal(batch, batch.Length));
                Wait(() => peer.Reconnecting, "split ACK");
                Require(peer.VerifiedTick == 0 && !peer.FinishReceived && peer.LastRequest == 1);
                var monitor = Task.Run(seat.Drain);
                Require(Task.WaitAll(new[] { write, monitor }, 5000));
                Wait(() => peer.FinishReceived, "coalesced ACKs and finish");
                Require(peer.VerifiedTick == count - 1 && peer.Recoveries == 1 && seat.Restored == 1 &&
                    peer.Failure == null && peer.Duplicates == 0 && peer.Take()?.Seq == 1 && peer.Take() == null);
            }));
        }

        static void PartialReply()
        {
            Pair((oldHost, oldSeat) => Pair((nextHost, nextSeat) =>
            {
                using var host = new ResumeStream(oldHost.GetStream(), native: true, sharedPackets: true);
                using var seat = new ResumeStream(new CutWrite(oldSeat.GetStream()), _ =>
                {
                    Require(host.Offer(nextHost.GetStream()));
                    return nextSeat.GetStream();
                }, native: true);
                using var bytes = new MemoryStream();
                FinishReply(new BinaryWriter(bytes), 123);
                var reply = bytes.ToArray();
                var received = new byte[reply.Length];
                // The writer can fail before the socket reader enters Drain.
                var write = Task.Run(() => seat.WriteTerminal(reply, reply.Length));
                host.ReadExactly(received, 0, 3);
                Require(!write.IsCompleted);
                var read = Task.Run(() => host.ReadExactly(received, 3, received.Length - 3));
                var monitor = Task.Run(seat.Drain);
                Require(Task.WaitAll(new[] { write, read, monitor }, 5000));
                Require(received.AsSpan().SequenceEqual(reply) && nextHost.Available == 0 &&
                    host.Restored == 1 && seat.Restored == 1 && !seat.Recovering);
            }));
        }

        static void CloseWhileDraining()
        {
            Pair((_, client) =>
            {
                using var seat = new ResumeStream(client.GetStream(),
                    _ => throw new Exception("Unexpected reconnect after disposal"), native: true);
                var monitor = Task.Run(seat.Drain);
                Wait(() => client.ReceiveTimeout > 10000, "waiting on idle connection");
                seat.Dispose();
                Require(monitor.Wait(3000) && seat.Restored == 0 && !seat.Recovering);
            });
        }

        internal static void Run()
        {
            CutAfterEnd(0, true);
            CutAfterEnd(240, false);
            PartialReply();
            PartialAckBatch();
            CloseWhileDraining();
        }
    }
}
