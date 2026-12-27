using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TABMP.MP;
using static TABMP.MP.AuthorityWire;

static partial class Program
{
    static void CheckRoomWaits()
    {
        var reused = Task.CompletedTask;
        for (int i = 0; i < 3; i++) RoomProbe.WaitFor(reused, 100, "unexpected timeout");
        Require(((IAsyncResult)reused).AsyncWaitHandle.WaitOne(0));
        var pending = new TaskCompletionSource<bool>();
        try
        {
            RoomProbe.WaitFor(pending.Task, 1, "timed out");
            throw new Exception("Missing room timeout");
        }
        catch (TimeoutException error) { Require(error.Message == "timed out"); }
        pending.SetResult(true);
        RoomProbe.WaitFor(pending.Task, 100, "unexpected timeout");
        var original = new IOException("test");
        try
        {
            RoomProbe.WaitFor(Task.FromException(original), 100, "unexpected timeout");
            throw new Exception("Missing connection failure");
        }
        catch (IOException error) { Require(ReferenceEquals(error, original)); }
    }

    static void CheckSeatDownloadWait()
    {
        // Model the scp process and a monotonic clock without SSH or sleeps.
        long now = 0;
        bool Copy(long exitAt, Func<long, long> size)
        {
            now = 0;
            bool Wait(int delay)
            {
                Require(delay >= 0 && delay <= 1000 && now + delay <= 420_000);
                now = Math.Min(exitAt, now + delay);
                return now == exitAt;
            }
            return SeatDownload.WaitForCopy(Wait, () => now, () => size(now));
        }

        // An early exit, including an scp error, goes straight to the usual
        // exit code and diagnostic handling without needing a local file.
        Require(Copy(130, _ => throw new Exception("Unexpected size check")) && now == 130);
        Require(!Copy(long.MaxValue, _ => 0) && now == 60_000);
        Require(Copy(203_500, t => t / 45_000) && now == 203_500);
        // A transiently unreadable file followed by the same size is stale.
        Require(!Copy(long.MaxValue, t => t == 40_000 ? 0 : Math.Min(t, 30_000)) && now == 90_000);
        Require(!Copy(long.MaxValue, t => t) && now == 420_000);
    }

    static void RoomChecks()
    {
        CheckRoomWaits();
        CheckSeatDownloadWait();
        PublicRoomChecks();
        RecoveryChecks();
        Require(RoomMs == 600000 && LobbyMs == 180000);
        Require(RoomTunnel.Alias("test.room-1") == "test.room-1");
        foreach (string alias in new[] { "", "-V", "two words", "host:other", "room\n", new string('x', 64) })
        {
            try { SeatDownload.Fetch(alias, 1, out _); }
            catch (ArgumentException) { continue; }
            throw new Exception("Accepted an invalid SSH alias");
        }
        foreach (int id in new[] { 0, 7 })
        {
            try { SeatDownload.Fetch("test", id, out _); }
            catch (ArgumentOutOfRangeException) { continue; }
            throw new Exception("Accepted an invalid download slot");
        }
        Require(!RoomTunnel.Error("Permission denied for private-name").Contains("private-name"));
        foreach (string ip in new[] { "127.0.0.1", "100.64.0.0", "100.127.255.255" })
            Require(RoomProbe.Allowed(IPAddress.Parse(ip)));
        foreach (string ip in new[] { "::1", "127.0.0.2", "0.0.0.0", "100.63.255.255", "100.128.0.0" })
            Require(!RoomProbe.Allowed(IPAddress.Parse(ip)));
        const int ticks = 240;
        var module = typeof(AuthorityWire).Module.ModuleVersionId;
        var tickets = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var world = new byte[32];
        world[31] = 42;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        void Check(Guid token, int slot, Guid version, int players = 2, int limit = ticks)
            => RoomProbe.Check(IPAddress.Loopback, port, token, slot, players, limit, version, 2500);
        void Deny(Action call, string reason)
        {
            try { call(); }
            catch (InvalidDataException ex) when (ex.Message.Contains(reason)) { return; }
            throw new Exception("Expected a signed rejection");
        }
        TcpClient Connect()
        {
            var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            Configure(client);
            return client;
        }

        // Close the server's send side at each read boundary. Exercise the
        // actual preflight wrapper, including which stage survives a short read.
        void Interrupt(string stage, Action<TcpClient> respond)
        {
            var probe = Task.Run(() =>
            {
                try { Check(tickets[0], 1, module); }
                catch (IOException ex) when (ex.InnerException is EndOfStreamException)
                {
                    Require(ex.Message.Contains("本机隧道") && ex.Message.Contains(stage) &&
                            ex.Message.Contains("连接提前关闭") && !ex.Message.Contains("127.0.0.1") &&
                            !ex.Message.Contains(tickets[0].ToString()));
                    return;
                }
                throw new Exception("Accepted an incomplete preflight");
            });
            Require(SpinWait.SpinUntil(listener.Pending, 3000));
            using var host = listener.AcceptTcpClient();
            Configure(host);
            respond(host);
            host.Client.Shutdown(SocketShutdown.Send);
            Require(probe.Wait(3000));
        }
        void ReadHello(TcpClient host) => host.GetStream().ReadExactly(new byte[RoomProbe.HelloSize]);
        void ReadProof(TcpClient host)
        {
            new Greeting(host, 0).Challenge(tickets, 111, world);
            host.GetStream().ReadExactly(new byte[RoomProbe.MacSize]);
        }
        Interrupt("等候房间应答", ReadHello);
        Interrupt("接收房间签名", host =>
        {
            ReadHello(host);
            host.GetStream().Write(RoomProbe.Nonce());
        });
        Interrupt("等候席位结果", ReadProof);
        Interrupt("接收席位确认", host =>
        {
            ReadProof(host);
            host.GetStream().Write(BitConverter.GetBytes((int)RoomProbe.Status.Ready));
        });

        // Inspect a real launcher greeting before answering. No ticket bytes
        // go to a server that hasn't shown it can authenticate the greeting.
        var wrongServer = Task.Run(() => Reject(() => Check(tickets[0], 1, module)));
        Require(SpinWait.SpinUntil(listener.Pending, 3000));
        using (var host = listener.AcceptTcpClient())
        {
            Configure(host);
            byte[] hello = new BinaryReader(host.GetStream()).ReadBytes(RoomProbe.HelloSize);
            Require(hello.Length == 68 && hello.AsSpan().IndexOf(tickets[0].ToByteArray()) < 0);
            host.GetStream().Write(new byte[64]);
            Require(wrongServer.Wait(3000));
            Require(host.GetStream().ReadByte() == -1);
        }

        var peers = new Peer[2];
        int admitted = 0;
        var room = Task.Run(() => AdmitRoom(listener, tickets, peers, 111, world, ticks,
            slot => Interlocked.Increment(ref admitted)));
        try
        {
            // An unfinished greeting must not delay the other sockets.
            using var slow = Connect();
            slow.GetStream().WriteByte(1);
            using (var legacy = Connect())
            {
                Join(legacy, tickets[0], 111, world, ticks);
                Require(legacy.GetStream().ReadByte() == -1);
            }
            for (int i = 0; i < 2; i++) Check(tickets[0], 1, module);
            Deny(() => Check(tickets[0], 1, Guid.NewGuid()), "版本");
            Deny(() => Check(tickets[0], 1, module, 1), "人数");
            Deny(() => Check(tickets[0], 1, module, 2, ticks + 1), "帧数");
            Reject(() => Check(Guid.NewGuid(), 1, module));
            Reject(() => Check(tickets[0], 2, module));
            using (var different = Connect())
                Reject(() => JoinSeat(different, tickets[0], 111, new byte[32], ticks, 1, 2));
            Require(Volatile.Read(ref admitted) == 0);
            using var first = Connect();
            JoinSeat(first, tickets[0], 111, world, ticks, 1, 2);
            Deny(() => Check(tickets[0], 1, module), "已被使用");
            using (var duplicate = Connect())
                Deny(() => JoinSeat(duplicate, tickets[0], 111, world, ticks, 1, 2), "已被使用");
            Check(tickets[1], 2, module);
            Require(Volatile.Read(ref admitted) == 1);
            using var second = Connect();
            JoinSeat(second, tickets[1], 111, world, ticks, 2, 2);
            Require(room.Wait(3000) && admitted == 2);
        }
        finally
        {
            foreach (var peer in peers) peer?.Dispose();
        }

        // A cancelled waiting room must reject the remaining connections.
        // The first socket stays mid-handshake while the host authenticates.
        using (var cancel = new CancellationTokenSource())
        {
            var waiting = new Peer[2];
            var admission = Task.Run(() =>
            {
                try
                {
                    AdmitRoom(listener, tickets, waiting, 111, world, ticks, slot => Require(slot == 1),
                        recover: true, checkLobby: () => cancel.Token.ThrowIfCancellationRequested());
                    throw new Exception("Cancelled lobby started a game");
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
                finally { foreach (var peer in waiting) peer?.Dispose(); }
            });
            try
            {
                using var stalled = Connect();
                using var host = Connect();
                JoinSeat(host, tickets[0], 111, world, ticks, 1, 2);
                cancel.Cancel();
                Require(admission.Wait(3000));
                Require(waiting[0] != null && waiting[1] == null);
                Require(stalled.GetStream().ReadByte() == -1 && host.GetStream().ReadByte() == -1);
            }
            finally { cancel.Cancel(); }
        }

        // Only a disconnected host can reclaim slot 1 before tick zero.
        // Queue a cancellation at the exact point the final guest is admitted.
        // The lobby must already have stopped processing cancellation requests.
        using (var cancel = new CancellationTokenSource())
        {
            var waiting = new Peer[2];
            int hosts = 0, departures = 0;
            var admission = Task.Run(() => AdmitRoom(listener, tickets, waiting, 111, world, ticks,
                slot =>
                {
                    if (slot == 1) hosts++;
                    else cancel.Cancel();
                },
                recover: true, checkLobby: () => cancel.Token.ThrowIfCancellationRequested(),
                hostLeft: () => Interlocked.Increment(ref departures)));
            try
            {
                using (var host = Connect())
                {
                    JoinSeat(host, tickets[0], 111, world, ticks, 1, 2);
                    using var duplicate = Connect();
                    Deny(() => JoinSeat(duplicate, tickets[0], 111, world, ticks, 1, 2), "已被使用");
                }
                Require(SpinWait.SpinUntil(() => Volatile.Read(ref departures) == 1, 3000));
                Check(tickets[0], 1, module);
                using var replacement = Connect();
                JoinSeat(replacement, tickets[0], 111, world, ticks, 1, 2);
                Deny(() => Check(tickets[0], 1, module), "已被使用");
                using var guest = Connect();
                JoinSeat(guest, tickets[1], 111, world, ticks, 2, 2);
                Require(admission.Wait(3000) && cancel.IsCancellationRequested);
                Require(hosts == 2 && departures == 1 && waiting[0] != null && waiting[1] != null);
            }
            finally
            {
                cancel.Cancel();
                foreach (var peer in waiting) peer?.Dispose();
            }
        }

        // A fresh launcher should be warned when little loading time is left.
        // A player who already loaded can still use the remaining window.
        var last = new Peer[1];
        var solo = Task.Run(() => AdmitRoom(listener, new[] { tickets[0] }, last, 111, world, ticks,
            slot => Require(slot == 1), 10000));
        try
        {
            Deny(() => Check(tickets[0], 1, module, 1), "不足 30 秒");
            using var ready = Connect();
            JoinSeat(ready, tickets[0], 111, world, ticks, 1, 1);
            Require(solo.Wait(3000));
        }
        finally { last[0]?.Dispose(); }

        try { AdmitRoom(listener, tickets, new Peer[2], 111, world, ticks, _ => { }, 0); }
        catch (TimeoutException) { return; }
        throw new Exception("Room did not expire");
    }
}
