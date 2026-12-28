using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TABMP.MP;
using TABMP.Net;
using static TABMP.MP.AuthorityWire;

static partial class Program
{
    static SeatTicket LoopbackSeat(TcpListener listener, Guid token, int slot, int count)
    {
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var directory = Directory.CreateTempSubdirectory();
        string[] settings = { "TABMP_SEAT_ADDRESS", "TABMP_SEAT_PORT", "TABMP_SEAT_PUBLIC" };
        var previous = Array.ConvertAll(settings, name => Environment.GetEnvironmentVariable(name));
        try
        {
            foreach (string name in settings) Environment.SetEnvironmentVariable(name, null);
            File.WriteAllText(Path.Combine(directory.FullName, "seat.txt"),
                $"TABMP-SEAT-1\n{slot}\n{count}\n0\n{port}\n{token:D}\n", Encoding.ASCII);
            return SeatTicket.Read(directory.FullName);
        }
        finally
        {
            for (int i = 0; i < settings.Length; i++) Environment.SetEnvironmentVariable(settings[i], previous[i]);
            directory.Delete(true);
        }
    }

    static void RecoveryCommitChecks()
    {
        Pair((original, seat) => Pair((broken, first) => Pair((replacement, second) =>
        {
            // Both candidates reach the offset exchange. The first promises
            // two replay bytes but drops after one, so it must not be reported
            // as the last working route or advance either application cursor.
            void Respond(TcpClient peer, bool truncate)
            {
                var writer = new BinaryWriter(peer.GetStream());
                writer.Write(0L);
                writer.Write(2L);
                writer.Write((byte)(truncate ? 99 : 41));
                if (truncate) peer.Client.Shutdown(SocketShutdown.Send);
                else writer.Write((byte)42);
            }
            Respond(broken, true);
            Respond(replacement, false);
            int attempts = 0, commits = 0;
            using var stream = new ResumeStream(seat.GetStream(), _ =>
            {
                Require(commits == 0 && attempts < 2);
                return ++attempts == 1 ? first.GetStream() : second.GetStream();
            }, native: true);
            stream.RecoveryCompleted += () =>
            {
                Require(attempts == 2 && ++commits == 1 && stream.Restored == 1 && !stream.Recovering);
                // A slow observer must not hold the writer's lock.
                Require(Task.Run(() => stream.WriteByte(43)).Wait(3000));
            };
            original.Client.Shutdown(SocketShutdown.Send);
            Require(stream.ReadByte() == 41 && stream.ReadByte() == 42 && commits == 1);
            var received = new BinaryReader(replacement.GetStream());
            Require(received.ReadInt64() == 0 && received.ReadInt64() == 0 && received.ReadByte() == 43);
        })));
    }

    static void RecoveryDeadlineChecks()
    {
        foreach (bool close in new[] { false, true })
        Pair((original, client) => Pair((replacement, seat) =>
        {
            // The next socket is no longer queued, but it hasn't become
            // current either. Both cancellation paths must wake its reader.
            int commits = 0;
            using var link = new ResumeStream(client.GetStream(), _ => seat.GetStream(),
                native: true, graceMs: close ? 5000 : 500);
            link.RecoveryCompleted += () => Interlocked.Increment(ref commits);
            var response = new BinaryWriter(replacement.GetStream());
            response.Write(0L);
            response.Write(2048L);
            response.Write((byte)1);
            original.Client.Shutdown(SocketShutdown.Send);
            var read = Task.Factory.StartNew(() =>
            {
                try { link.ReadByte(); return false; }
                catch (IOException) { return true; }
                catch (ObjectDisposedException) when (close) { return true; }
            }, TaskCreationOptions.LongRunning);
            var request = new BinaryReader(replacement.GetStream());
            Require(request.ReadInt64() == 0 && request.ReadInt64() == 0);
            if (close)
                Require(Task.Run(link.Dispose).Wait(1500));
            else
            {
                // Every read makes progress well inside the socket timeout.
                // Only the deadline for the entire exchange can stop it.
                for (int i = 0; i < 60 && !read.Wait(25); i++)
                {
                    try { response.Write((byte)2); }
                    catch (IOException) { break; }
                }
            }
            Require(read.Wait(500) && read.Result && commits == 0 && link.Restored == 0);
        }));
    }

    static void RecoveryChecks()
    {
        RecoveryDeadlineChecks();
        RecoveryCommitChecks();
        var shared = SharedRoomOrders();
        // Neither reader has consumed a complete packet when both ends close.
        // Replay must start at different byte offsets in the two directions.
        Pair((oldHost, oldSeat) => Pair((newHost, newSeat) =>
        {
            using var host = new ResumeStream(oldHost.GetStream());
            using var seat = new ResumeStream(oldSeat.GetStream(), _ =>
            {
                Require(host.Offer(newHost.GetStream()));
                return newSeat.GetStream();
            });
            byte[] frame = { 1, 2, 3, 4, 5 }, ack = { 6, 7, 8, 9 };
            host.Write(frame);
            seat.Write(ack);
            var gotFrame = new byte[frame.Length];
            var gotAck = new byte[ack.Length];
            host.ReadExactly(gotAck, 0, 1);
            seat.ReadExactly(gotFrame, 0, 3);
            oldHost.Close();
            oldSeat.Close();
            var receive = Task.Run(() => host.ReadExactly(gotAck, 1, ack.Length - 1));
            seat.ReadExactly(gotFrame, 3, frame.Length - 3);
            Require(receive.Wait(3000) && host.Restored == 1 && seat.Restored == 1);
            Require(gotFrame.AsSpan().SequenceEqual(frame) && gotAck.AsSpan().SequenceEqual(ack));
            host.WriteByte(10);
            seat.WriteByte(11);
            Require(seat.ReadByte() == 10 && host.ReadByte() == 11);
        }));

        using var front = new TcpListener(IPAddress.Loopback, 0);
        using var room = new TcpListener(IPAddress.Loopback, 0);
        front.Start();
        room.Start();
        Guid token = Guid.NewGuid();
        var ticket = LoopbackSeat(front, token, 1, 1);

        // Relay only the first connection. Stop partway through the first
        // HUD command, then let the normal recovery listener take over.
        var world = new byte[32];
        using var client = new SeatConnection(ticket, 111, world, recover: true);
        Require(SpinWait.SpinUntil(front.Pending, 3000));
        using var local = front.AcceptTcpClient();
        using var remote = new TcpClient();
        remote.Connect((IPEndPoint)room.LocalEndpoint);
        int cut = 0;
        async Task Relay(NetworkStream source, NetworkStream target, bool upstream)
        {
            byte[] buffer = new byte[1024];
            try
            {
                while (true)
                {
                    int n = await source.ReadAsync(buffer);
                    if (n == 0) return;
                    bool stop = upstream && Volatile.Read(ref cut) != 0;
                    target.Write(buffer, 0, stop ? Math.Min(7, n) : n);
                    if (stop) return;
                }
            }
            catch (Exception ex) when (!upstream && (ex is IOException || ex is ObjectDisposedException)) { }
        }
        var upload = Relay(local.GetStream(), remote.GetStream(), true);
        var download = Relay(remote.GetStream(), local.GetStream(), false);
        var peers = new Peer[1];
        AdmitRoom(room, new[] { token }, peers, 111, world, 0, slot => Require(slot == 1), 5000, recover: true);
        using var peer = peers[0];
        using var reconnect = KeepListening(front, peers, 111, world, 0);
        peer.Start();
        void Frame(int tick, NetCommand order = null, bool finish = false)
        {
            var commands = new List<NetCommand>();
            if (order != null)
            {
                order.IssueTime = order.Seq;
                commands.Add(order);
            }
            ulong hash = (ulong)tick + 42;
            peer.Publish(tick, hash, Complete(tick, hash, commands));
            if (finish)
            {
                peer.Finish(tick + 1);
                Require(SpinWait.SpinUntil(() => client.EndedAt == tick + 1, 3000));
                Require(!client.FinalAckSent && !peer.FinishReceived && peer.VerifiedTick == tick - 1);
            }
            Require(SpinWait.SpinUntil(() => client.Buffered == 1, 3000));
            Require(client.TryReceive(out long received, out ulong expected, out var orders));
            Require(received == tick && expected == hash && orders.Count == commands.Count);
            if (order != null) Require(orders[0].Seq == order.Seq && orders[0].Kind == order.Kind &&
                                       orders[0].Data.AsSpan().SequenceEqual(order.Data));
            Require(client.Ack(tick, hash));
            Require(SpinWait.SpinUntil(() => peer.VerifiedTick == tick, 3000));
        }
        Frame(0);
        var hud = new byte[69];
        peer.SaveHeartbeat(paused: true);
        Require(SpinWait.SpinUntil(() => client.HostPaused && peer.PendingVoteReplies == 0, 3000));
        Require(!client.Submit(CmdKind.HudExecute, hud) && peer.VerifiedTick == 0 && client.Buffered == 0);
        Frame(1);
        Require(!client.HostPaused && SpinWait.SpinUntil(() => client.RttMs >= 0, 3000));
        using (var duplicate = new TcpClient())
        {
            duplicate.Connect((IPEndPoint)front.LocalEndpoint);
            Reject(() => JoinSeat(duplicate, token, 111, world, 0, 1, 1));
        }

        Volatile.Write(ref cut, 1);
        hud[4] = 1;
        Require(client.Submit(CmdKind.HudExecute, hud) && upload.Wait(3000));
        remote.Close();
        local.Close();
        Require(download.Wait(3000));
        Require(SpinWait.SpinUntil(() => peer.Recoveries == 1 && client.Recoveries == 1 &&
            !peer.Reconnecting && !client.Reconnecting, 5000));
        Require(peer.VerifiedTick == 1 && client.Outstanding == 1);
        hud[4] = 2;
        Require(client.Submit(CmdKind.HudExecute, hud));
        for (int id = 1; id <= 2; id++)
        {
            NetCommand order = null;
            Require(SpinWait.SpinUntil(() => (order = peer.Take()) != null, 3000));
            Require(order.Player == 1 && order.Seq == id && order.Data[4] == id);
            Frame(id + 1, order);
        }
        Require(!client.Submit(CmdKind.TestEnd, new byte[] { 1 }) && client.Outstanding == 0);
        for (int i = 0; i < shared.Length; i++)
        {
            var (kind, data) = shared[i];
            Require(client.Submit(kind, data) && client.Outstanding == 1);
            NetCommand order = null;
            Require(SpinWait.SpinUntil(() => (order = peer.Take()) != null, 3000));
            Require(order.Seq == 3 + i && order.Kind == (ushort)kind && order.Data.AsSpan().SequenceEqual(data));
            Frame(4 + i, order, finish: i == shared.Length - 1);
        }
        Require(SpinWait.SpinUntil(() => peer.FinishReceived && client.FinalAckSent, 3000));
        Require(client.Outstanding == 0 && !client.Submit(CmdKind.HudExecute, hud));
        Require(peer.Duplicates == 0 && peer.Take() == null && peer.Failure == null && client.Failure == null);
        SixSeatRecovery();
    }
}
