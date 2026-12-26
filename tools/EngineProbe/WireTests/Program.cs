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

    static void BadClient(Action<BinaryWriter> send, bool verified = true)
    {
        Pair((host, client) =>
        {
            using var peer = new Peer(host, 1, 20);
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

    static void Main()
    {
        Pacing();
        SeatPacingTests.Run();
        SeatFrameTests.Run();
        SeatFrameLimiterTests.Run();
        SeatInterpolationTests.Run();
        EntityTests.Run();
        RoomChecks();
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
            Require(peer.Take()?.Player == 2 && peer.Take() == null);
            peer.Publish(1, 42, Complete(1, 42, new List<NetCommand>()));
            Ack(writer, 1, 43);
            Require(SpinWait.SpinUntil(() => peer.Failure != null, 2000));
            Require(peer.VerifiedTick == 0);
        });

        SixSeats();
        Console.WriteLine("PASS  authority and seat pacing, entity checks, authority protocol, room preflight and admission, desktop seats, malformed input, duplicate and six-seat backlog checks");
    }
}
