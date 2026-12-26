using System;
using System.Collections.Generic;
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
    static void DesktopSeats()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        var directory = Directory.CreateTempSubdirectory();
        var previous = Environment.GetEnvironmentVariable("TABMP_SEAT_PORT");
        var previousAddress = Environment.GetEnvironmentVariable("TABMP_SEAT_ADDRESS");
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

            Connect((client, host) =>
            {
                using var peer = new Peer(host, 2, ticks);
                peer.Start();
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
                        hud[4] = PendingLimit + 1;
                        Require(client.Submit(CmdKind.HudRightClick, hud));
                    }
                }
                Require(SpinWait.SpinUntil(() => client.FinalAckSent && peer.VerifiedTick == ticks - 1, 3000));
                Require(!client.Submit(CmdKind.HudExecute, hud) && client.Failure == null && peer.Failure == null);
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
            directory.Delete(true);
        }
    }
}
