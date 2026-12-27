using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using TABMP.MP;
using TABMP.Net;

static partial class Program
{
    static class NativeFanoutTests
    {
        const ulong Hash = 0xFEDCBA9876543210UL;

        static byte[] Frame(int tick, ulong hash, byte[] payload, int players = 1)
        {
            var orders = new List<NetCommand>();
            if (tick == 1)
                for (byte i = 1; i <= players; i++)
                    orders.Add(new NetCommand { Player = i, Seq = i, IssueTime = i,
                        Kind = (ushort)CmdKind.HudRightClick, Data = new byte[69] });
            return NativePacket.Append(AuthorityWire.Complete(tick, hash, orders), tick, hash, payload);
        }

        static void Transfer(int players, int rtt)
        {
            const int ticks = 40;
            using var fanout = new NativeFanout(players, rtt);
            Require(fanout.Summary == null);
            Reject(() => fanout.Finish());
            Reject(() => fanout.Publish(1, Hash, Frame(1, Hash, new byte[1])));
            long bytes = 0;
            for (int i = 0; i < ticks; i++)
            {
                ulong hash = Hash + (ulong)i;
                var payload = new byte[i == 0 && players == 5 ? NativePacket.MaxPacketBytes + 1 : i * 128 + 1];
                new Random(i).NextBytes(payload);
                var packet = Frame(i, hash, payload, players);
                bytes += players * packet.Length;
                fanout.Publish(i, hash, packet);
            }
            fanout.Finish();
            fanout.Finish();
            Reject(() => fanout.Publish(ticks, Hash, Frame(ticks, Hash, new byte[1])));
            var summary = Regex.Match(fanout.Summary, $@"^seats={players} rttMs={rtt} ticks={ticks} bytes={bytes} " +
                $@"acks={players * ticks} p95Us=(\d+) maxUs=(\d+) maxPending=([\d,]+)$");
            Require(summary.Success);
            long p95 = long.Parse(summary.Groups[1].Value);
            Require(p95 >= rtt * 1000 && p95 <= long.Parse(summary.Groups[2].Value));
            var pending = summary.Groups[3].Value.Split(',').Select(int.Parse).ToArray();
            Require(pending.Length == players && pending.All(count => count >= 1 && count <= ticks));
        }

        static void BadFrame(bool corrupt)
        {
            using var fanout = new NativeFanout(1, 0);
            var packet = Frame(0, corrupt ? Hash : Hash + 1, new byte[8]);
            if (corrupt) packet[packet.Length - 1] ^= 1;
            fanout.Publish(0, Hash, packet);
            Reject(() => fanout.Finish());
            Require(fanout.Summary == null);
        }

        internal static void Run()
        {
            foreach (var (seats, rtt) in new[] { (0, 0), (7, 40), (1, -1), (1, 1001) })
            {
                try { using var invalid = new NativeFanout(seats, rtt); }
                catch (ArgumentOutOfRangeException) { continue; }
                throw new Exception("Invalid fanout options accepted");
            }
            Transfer(5, 0);
            Transfer(6, 40);
            BadFrame(corrupt: true);
            BadFrame(corrupt: false);
        }
    }
}
