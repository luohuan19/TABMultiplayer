using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using TABMP.MP;
using TABMP.Net;
using static TABMP.MP.AuthorityWire;

static partial class Program
{
    static void RoomEchoChecks()
    {
        Require(!EchoDue(0, 240) && EchoDue(1, 240) && !EchoDue(30, 240) &&
                EchoDue(31, 240) && !EchoDue(241, 242));
        long second = Stopwatch.Frequency;
        var rtt = new SeatConnection.RoundTrip();
        Require(rtt.At(0) == -1 && rtt.TakePeak() == -1);
        Require(rtt.Begin(1, second) && rtt.Begin(31, 2 * second));
        rtt.Echo(1, 3 * second);
        Require(rtt.At(3 * second) == 2000);
        rtt.Echo(31, 5 * second);
        Require(rtt.TakePeak() == 3000 && rtt.TakePeak() == -1);
        Require(rtt.At(10 * second) == 3000 && rtt.At(10 * second + 1) == -1);
        Reject(() => rtt.Echo(31, 11 * second));
        Require(rtt.TakePeak() == -1);
        Require(rtt.Begin(61, 12 * second) && rtt.Begin(91, 13 * second));
        Reject(() => rtt.Echo(91, 14 * second));

        // A spike may already have passed by the next display sample.
        var spike = new SeatConnection.RoundTrip();
        Require(spike.Begin(1, second));
        spike.Echo(1, 2 * second);
        Require(spike.Begin(31, 2 * second));
        spike.Echo(31, 2 * second + second / 25);
        Require(spike.At(3 * second) < 41 && spike.TakePeak() == 1000);
        Require(spike.At(4 * second) >= 0 && spike.TakePeak() == -1);
        Require(spike.Begin(61, 5 * second));
        spike.Echo(61, 5 * second + second / 25);
        Require(spike.TakePeak() == spike.At(6 * second));

        // A marker cannot bypass hash verification or opt legacy peers in.
        foreach (bool room in new[] { false, true })
            Pair((host, client) =>
            {
                using var peer = new Peer(host, 1, 240, room);
                peer.Start();
                var writer = new BinaryWriter(client.GetStream());
                peer.Publish(0, 42, Complete(0, 42, new List<NetCommand>()));
                peer.Publish(1, 43, Complete(1, 43, new List<NetCommand>()));
                Ack(writer, 0, 42);
                Ack(writer, 1, room ? 44UL : 43UL, echo: true);
                Require(SpinWait.SpinUntil(() => peer.Failure != null, 3000));
                Require(peer.VerifiedTick == 0);
            });
    }

    static void MayorVotes(SeatConnection client, TcpClient host)
    {
        using var peer = new Peer(host, 2, 240, room: true, players: 2);
        peer.Start();
        uint seq = 0;
        void Frame(int tick, NetCommand command = null)
        {
            var orders = new List<NetCommand>();
            if (command != null)
            {
                command.IssueTime = command.Seq = ++seq;
                orders.Add(command);
            }
            peer.Publish(tick, 42, Complete(tick, 42, orders));
            Require(SpinWait.SpinUntil(() => client.TryReceive(out _, out _, out _), 3000));
            Require(client.Ack(tick, 42));
            Require(SpinWait.SpinUntil(() => peer.VerifiedTick == tick, 3000));
        }
        NetCommand Take(uint id, bool ballot = false)
        {
            NetCommand command = null;
            Require(SpinWait.SpinUntil(() => (command = ballot ? peer.TakeVote() : peer.Take()) != null, 3000));
            Require(command.Seq == id && command.Player == 2);
            return command;
        }

        var first = MayorPayload();
        Require(!client.Submit(CmdKind.ChooseMayor, first) && client.PendingMayorRound == 0);
        Frame(0);
        Require(!client.Submit(CmdKind.ChooseMayor, MayorPayload(index: 2)));
        var hud = new byte[69];
        for (int i = 0; i < PendingLimit; i++) Require(client.Submit(CmdKind.HudExecute, hud));
        Require(!client.Submit(CmdKind.HudExecute, hud));
        Require(client.Submit(CmdKind.ChooseMayor, first));
        first[0] = 255;
        Require(client.PendingMayorRound == 1 && client.Outstanding == PendingLimit + 1);
        Require(!client.Submit(CmdKind.ChooseMayor, MayorPayload(index: 1)));
        Require(!client.Submit(CmdKind.ChooseMayor, MayorPayload(2)));
        // ACK 1 follows all submissions on the same FIFO. Both queue limits
        // must hold before the engine thread consumes any of the requests.
        Frame(1);
        var vote = Take(PendingLimit + 1, ballot: true);
        Require(vote.Kind == (ushort)CmdKind.ChooseMayor && vote.Data[0] == 0 && peer.TakeVote() == null);
        Require(client.MayorProgress(1) == "");
        // While the game thread is paused, the socket threads alone answer
        // more than a full window of heartbeats. No simulated ACKs or ticks.
        for (int i = 0; i <= VoteWindow; i++)
        {
            peer.VoteHeartbeat(1, 2, 3);
            Require(SpinWait.SpinUntil(() => peer.PendingVoteReplies == 0 && client.MayorProgress(1) == "已投 1/2 票", 3000));
            Require(client.MayorProgress(2) == "" && client.Buffered == 0 && peer.VerifiedTick == 1);
            Require(client.PendingMayorRound == 1 && client.Outstanding == PendingLimit + 1);
        }
        var order = Take(1);
        for (uint i = 2; i <= PendingLimit; ++i) Require(Take(i).Kind == (ushort)CmdKind.HudExecute);
        Require(peer.Take() == null);

        // The final decision names another voter and chooses the other ID.
        vote.Player = 1;
        vote.Data = MayorPayload(index: 1);
        Frame(2, vote);
        Require(client.PendingMayorRound == 0 && client.Outstanding == PendingLimit);
        Require(client.MayorProgress(1) == "" && client.TakeReceiveGap() == 0);
        Require(!client.Submit(CmdKind.ChooseMayor, MayorPayload()) && !client.Submit(CmdKind.HudExecute, hud));
        // A save can span many read timeouts between elections. Its replies
        // share the pause sequence but cannot change a vote or acknowledge a tick.
        for (int i = 0; i <= VoteWindow; i++)
        {
            peer.SaveHeartbeat();
            Require(SpinWait.SpinUntil(() => peer.PendingVoteReplies == 0, 3000));
            Require(client.Buffered == 0 && peer.VerifiedTick == 2 && client.MayorProgress(1) == "");
        }
        Frame(3, order);
        Require(client.Outstanding == PendingLimit - 1);
        Require(client.Submit(CmdKind.ChooseMayor, MayorPayload(2)) && client.PendingMayorRound == 2);
        var next = Take(PendingLimit + 2, ballot: true);
        peer.VoteHeartbeat(2, 2, 3);
        Require(SpinWait.SpinUntil(() => client.MayorProgress(2) == "已投 1/2 票", 3000));
        peer.VoteHeartbeat(2, 2, 2);
        Require(SpinWait.SpinUntil(() => client.MayorProgress(2) == "已投 1/1 票", 3000));
        Frame(4, next);
        Require(client.PendingMayorRound == 0 && client.Outstanding == PendingLimit - 1);
        Require(!client.Submit(CmdKind.ChooseMayor, MayorPayload(2)) && client.Failure == null);
        peer.RejectMayorVote();
        Require(peer.Failure != null && peer.TakeVote() == null);
    }

    static void DesktopSeats()
    {
        RoomEchoChecks();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        var directory = Directory.CreateTempSubdirectory();
        var previous = Environment.GetEnvironmentVariable("TABMP_SEAT_PORT");
        var previousAddress = Environment.GetEnvironmentVariable("TABMP_SEAT_ADDRESS");
        var previousPublic = Environment.GetEnvironmentVariable("TABMP_SEAT_PUBLIC");
        var token = Guid.NewGuid();
        const int ticks = 240;
        SeatTicket Ticket(string fields)
        {
            string text = $"TABMP-SEAT-1\n{fields}\n{token:D}\n";
            File.WriteAllText(Path.Combine(directory.FullName, "seat.txt"), text, Encoding.ASCII);
            return SeatTicket.Read(directory.FullName);
        }
        try
        {
            Environment.SetEnvironmentVariable("TABMP_SEAT_PORT", null);
            Environment.SetEnvironmentVariable("TABMP_SEAT_ADDRESS", null);
            Environment.SetEnvironmentVariable("TABMP_SEAT_PUBLIC", null);
            var solo = Ticket("1\n1\n240\n65535");
            Require(solo.Slot == 1 && solo.Players == 1 && solo.Ticks == 240 && solo.Port == 65535);
            Require(solo.Address.Equals(IPAddress.Loopback));
            foreach (string address in new[] { "100.64.0.0", "100.88.23.17", "100.127.255.255", "127.0.0.1" })
            {
                Environment.SetEnvironmentVariable("TABMP_SEAT_ADDRESS", address);
                Require(Ticket("1\n1\n240\n1").Address.ToString() == address);
            }
            foreach (string address in new[] { "127.1", "localhost", "127.0.0.2", "100.63.255.255",
                     "100.128.0.0", "100.64.0.1:1234", "::ffff:100.64.0.1", "100.64.00.1", "10.0.0.1" })
            {
                Environment.SetEnvironmentVariable("TABMP_SEAT_ADDRESS", address);
                Reject(() => Ticket("1\n1\n240\n1"));
            }
            Environment.SetEnvironmentVariable("TABMP_SEAT_ADDRESS", "127.0.0.1");
            foreach (string fields in new[] { "0\n2\n240\n1", "2\n1\n240\n1", "1\n7\n240\n1", "1\n1\n239\n1",
                     "1\n1\n100001\n1", "1\n1\n240\n65536", "1\n1\n240\n0", "1\n1\n240\n1\nextra",
                     "01\n1\n240\n1", "1\n1\n240\n1\0", new string('1', 129) })
                Reject(() => Ticket(fields));
            Environment.SetEnvironmentVariable("TABMP_SEAT_PORT", "invalid");
            Reject(() => Ticket("1\n1\n240\n1"));

            // A file alone cannot enable public transport. Both overrides
            // must match this exact archive when the player opts in.
            string path = Path.Combine(directory.FullName, "public.txt");
            string publicData = $"TABMP-PUBLIC-1\n8.8.8.8\n8212\n{new string('A', 64)}\n{Convert.ToBase64String(RoomProbe.Nonce())}\n";
            File.WriteAllText(path, publicData, Encoding.ASCII);
            Environment.SetEnvironmentVariable("TABMP_SEAT_PORT", "8212");
            Require(Ticket("1\n1\n240\n1").Gateway == null);
            Environment.SetEnvironmentVariable("TABMP_SEAT_ADDRESS", "8.8.8.8");
            Reject(() => Ticket("1\n1\n240\n1"));
            Environment.SetEnvironmentVariable("TABMP_SEAT_PUBLIC", "1");
            var internet = Ticket("1\n1\n240\n1");
            Require(internet.Gateway != null && internet.Address.ToString() == "8.8.8.8" && internet.Port == 8212);
            Environment.SetEnvironmentVariable("TABMP_SEAT_PORT", null);
            Reject(() => Ticket("1\n1\n240\n8212"));
            Environment.SetEnvironmentVariable("TABMP_SEAT_PORT", "8213");
            Reject(() => Ticket("1\n1\n240\n1"));
            Environment.SetEnvironmentVariable("TABMP_SEAT_PORT", "8212");
            Environment.SetEnvironmentVariable("TABMP_SEAT_ADDRESS", "127.0.0.1");
            Reject(() => Ticket("1\n1\n240\n1"));
            Environment.SetEnvironmentVariable("TABMP_SEAT_PUBLIC", null);

            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Environment.SetEnvironmentVariable("TABMP_SEAT_PORT", port.ToString());
            var ticket = Ticket("2\n2\n240\n1");
            Require(ticket.Port == port && ticket.Players == 2 && ticket.Slot == 2);
            void Connect(Action<SeatConnection, TcpClient> test)
            {
                var digest = new byte[32];
                using var client = new SeatConnection(ticket, 111, digest);
                digest[0] = 255;
                Require(SpinWait.SpinUntil(listener.Pending, 3000));
                using var host = listener.AcceptTcpClient();
                var admission = new Greeting(host, 0);
                admission.Challenge(new[] { Guid.NewGuid(), token }, 111, new byte[32]);
                Require(admission.Confirm(new Peer[2], ticks, RoomMs) && admission.Index == 1);
                test(client, host);
            }

            Connect(MayorVotes);
            foreach (var invalid in new[] { Waiting(1, 0, 1, 1), Waiting(1, 0, 3, 2) })
                Connect((client, host) =>
                {
                    var stream = host.GetStream();
                    stream.Write(Complete(0, 42, new List<NetCommand>()));
                    stream.Write(invalid);
                    Require(SpinWait.SpinUntil(() => client.Failure == "Unexpected voting heartbeat", 3000));
                    Require(client.MayorProgress(1) == "");
                });
            Connect((client, host) =>
            {
                using var peer = new Peer(host, 2, ticks, room: true);
                peer.Start();
                Require(client.RttMs == -1);
                var hud = new byte[77];
                hud[0] = 1;
                Require(!client.TryReceive(out _, out _, out _) && !client.Submit(CmdKind.HudExecute, hud));
                for (int i = 0; i < ticks; i++)
                {
                    var commands = new List<NetCommand>();
                    if (i > 0 && i <= PendingLimit + 1)
                    {
                        NetCommand command = null;
                        Require(SpinWait.SpinUntil(() => (command = peer.Take()) != null, 3000));
                        Require(command.Seq == i && command.Player == 2 && command.Data[4] == i);
                        command.IssueTime = i;
                        commands.Add(command);
                    }
                    ulong expected = (ulong)i + 42;
                    peer.Publish(i, expected, Complete(i, expected, commands));
                    long tick = -1;
                    ulong hash = 0;
                    List<NetCommand> orders = null;
                    Require(SpinWait.SpinUntil(() => client.TryReceive(out tick, out hash, out orders), 3000));
                    Require(tick == i && hash == expected && orders.Count == commands.Count);
                    if (i == 0) Require(!client.Submit(CmdKind.HudExecute, hud));
                    Require(!client.FinalAckSent && client.Ack(i, hash));
                    if (i == 0)
                    {
                        Require(!client.Submit(CmdKind.RepairAll, hud));
                        Require(!client.Submit(CmdKind.HudExecute, new byte[77]));
                        for (int n = 1; n <= PendingLimit; n++)
                        {
                            hud[4] = (byte)n;
                            Require(client.Submit(CmdKind.HudExecute, hud));
                        }
                        Require(!client.Submit(CmdKind.HudExecute, hud));
                    }
                    if (i == 1)
                    {
                        // Do not publish tick 2 until the networking threads
                        // alone have processed the reply for ACK 1.
                        Require(SpinWait.SpinUntil(() => client.RttMs >= 0, 3000));
                        Require(peer.VerifiedTick == 1 && client.Buffered == 0 && client.TakeReceiveGap() == 0);
                        hud[4] = PendingLimit + 1;
                        Require(client.Submit(CmdKind.HudRightClick, hud));
                    }
                }
                Require(SpinWait.SpinUntil(() => client.FinalAckSent && peer.VerifiedTick == ticks - 1, 3000));
                Require(!client.Submit(CmdKind.HudExecute, hud) && client.Failure == null && peer.Failure == null);
            });

            Connect((client, host) =>
            {
                new BinaryWriter(host.GetStream()).Write(~1L);
                Require(SpinWait.SpinUntil(() => client.Failure == "Unexpected room echo", 3000));
                Require(client.RttMs == -1 && client.Buffered == 0);
            });

            Connect((client, host) =>
            {
                var stream = host.GetStream();
                stream.Write(Complete(0, 42, new List<NetCommand>()));
                stream.Write(Complete(1, 43, new List<NetCommand>()));
                Require(SpinWait.SpinUntil(() => client.TryReceive(out _, out _, out _), 3000));
                Require(!client.TryReceive(out _, out _, out _));
                Require(!client.Ack(0, 43) && client.Failure != null && !client.FinalAckSent);
                Require(!client.TryReceive(out _, out _, out _));
            });
            Connect((client, host) =>
            {
                var early = new NetCommand { Player = 1, Kind = 1, Seq = 1, IssueTime = 1, Data = new byte[69] };
                host.GetStream().Write(Complete(0, 42, new List<NetCommand> { early }));
                Require(SpinWait.SpinUntil(() => client.Failure != null, 3000));
                Require(!client.TryReceive(out _, out _, out _));
            });
            Connect((client, host) =>
            {
                for (int i = 0; i <= Window; i++)
                    host.GetStream().Write(Complete(i, 42, new List<NetCommand>()));
                Require(SpinWait.SpinUntil(() => client.Failure == "Seat frame queue full", 3000));
            });
            Connect((client, host) =>
            {
                host.Close();
                Require(SpinWait.SpinUntil(() => client.Failure != null, 3000));
            });
        }
        finally
        {
            listener.Stop();
            Environment.SetEnvironmentVariable("TABMP_SEAT_PORT", previous);
            Environment.SetEnvironmentVariable("TABMP_SEAT_ADDRESS", previousAddress);
            Environment.SetEnvironmentVariable("TABMP_SEAT_PUBLIC", previousPublic);
            directory.Delete(true);
        }
    }
}
