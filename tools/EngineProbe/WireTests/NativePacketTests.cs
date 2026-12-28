using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    static class NativePacketTests
    {
        const ulong Hash = 0xFEDCBA9876543210UL;
        static readonly List<NetCommand> Empty = new();

        static void Wait(Func<bool> condition) => Require(SpinWait.SpinUntil(condition, 5000));

        static byte[] Data(int length)
        {
            var bytes = new byte[length];
            new Random(length).NextBytes(bytes);
            return bytes;
        }

        static byte[] DecodeNative(byte[] packet, long tick)
        {
            using var reader = new BinaryReader(new MemoryStream(packet));
            byte[] offer = null;
            uint sequence = 0;
            var orders = Receive(reader, tick, 1, ref sequence, out ulong hash, room: true, offer: p => offer = p);
            var payload = NativePacket.Read(reader, tick, hash, orders, offer);
            Require(reader.BaseStream.Position == packet.Length);
            return payload;
        }

        static void Codec()
        {
            // Independent CRC-32 vector for LE tick 7, Hash, zero commands
            // and an empty native suffix. Do not rely only on a round trip.
            var golden = NativePacket.Append(Complete(7, Hash, Empty), 7, Hash, Array.Empty<byte>());
            Require(golden.AsSpan(18).SequenceEqual(new byte[] { 0, 0, 0x40, 0x4E, 0x30, 0x91, 0x55, 0xEE }));
            const long tick = 0x1020304050607080;
            var standard = Complete(tick, Hash, Empty);
            var data = Data(17);
            var packet = NativePacket.Append(standard, tick, Hash, data);
            Require(packet.AsSpan(0, standard.Length).SequenceEqual(standard));
            Require(DecodeNative(packet, tick).AsSpan().SequenceEqual(data));
            for (int i = 0; i < packet.Length; i++)
            {
                Reject(() => DecodeNative(packet[..i], tick));
                packet[i] ^= 1;
                Reject(() => DecodeNative(packet, tick));
                packet[i] ^= 1;
            }
            Reject(() => DecodeNative(packet, tick + 1));
            Reject(() => NativePacket.Append(standard, tick, Hash + 1, data));
            Reject(() => NativePacket.Append(standard, tick + 1, Hash, data));
            Reject(() => NativePacket.Append(standard, tick, Hash, null));
            Reject(() => NativePacket.Append(null, tick, Hash, data));
            // A valid suffix from another tick must not verify when spliced.
            Complete(tick + 1, Hash, Empty).CopyTo(packet, 0);
            Reject(() => DecodeNative(packet, tick + 1));
            var maximum = Data(NativePacket.MaxPacketBytes - standard.Length - 8);
            var full = NativePacket.Append(standard, tick, Hash, maximum);
            Require(full.Length == NativePacket.MaxPacketBytes && DecodeNative(full, tick).AsSpan().SequenceEqual(maximum));
            Reject(() => NativePacket.Append(standard, tick, Hash, new byte[maximum.Length + 1]));
            full[standard.Length]++; // The length now exceeds the cap by one.
            Reject(() => DecodeNative(full, tick));

            var cmd = new NetCommand { Player = 1, Kind = (ushort)CmdKind.HudRightClick,
                IssueTime = 1, Seq = 1, Data = new byte[69] };
            standard = Complete(tick, Hash, new List<NetCommand> { cmd }, MayorPayload());
            packet = NativePacket.Append(standard, tick, Hash, data);
            Require(DecodeNative(packet, tick).AsSpan().SequenceEqual(data));
            packet[standard.Length - 69 + 4] ^= 1; // Syntactically valid HUD order, wrong CRC.
            Reject(() => DecodeNative(packet, tick));
        }

        static byte[] Selection(int count)
        {
            using var b = new MemoryStream();
            using var writer = new BinaryWriter(b);
            writer.Write(count);
            for (uint i = 0; i < count; i++) writer.Write(0xED12345600000000UL + i);
            writer.Write(new byte[65]);
            return b.ToArray();
        }

        static void SlotIdentity()
        {
            const ulong id = 0xFFEEDDCCBBAA9988UL;
            var plain = Selection(1);
            plain[^5] = 1; // Flag
            plain[^4] = 7; // Shift, Ctrl and Alt
            plain[^3] = 1; // feedback already played
            var original = (byte[])plain.Clone();
            var bonus = NativePacket.WithSlot(plain, NativePacket.BonusSlot, id);
            var tower = NativePacket.WithSlot(plain, NativePacket.GarrisonSlot, id);
            var offer = NativePacket.WithSlot(plain, NativePacket.MercenarySlot, id);
            Require(plain.AsSpan().SequenceEqual(original));
            Require(ValidRoomOrder(CmdKind.HudExecute, plain) && ValidRoomOrder(CmdKind.HudExecute, plain, true));
            Require(bonus.AsSpan(bonus.Length - 16).SequenceEqual(new byte[] {
                0x42, 0x4E, 0x53, 0x31, 0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 7, 1, 0, 0 }));
            Require(tower.AsSpan(tower.Length - 16, 4).SequenceEqual(new byte[] { 0x47, 0x41, 0x52, 0x31 }));
            Require(offer.AsSpan(offer.Length - 16, 4).SequenceEqual(new byte[] { 0x4D, 0x52, 0x43, 0x31 }));
            foreach (var data in new[] { bonus, tower, offer })
            {
                Require(data.Length == plain.Length + 12 &&
                        data.AsSpan(0, plain.Length - 4).SequenceEqual(plain.AsSpan(0, plain.Length - 4)));
                Require(ValidRoomOrder(CmdKind.HudExecute, data, true));
                Require(!ValidRoomOrder(CmdKind.HudExecute, data) && !ValidRoomOrder(CmdKind.HudRightClick, data, true));
                Reject(() => NativePacket.WithSlot(data, NativePacket.BonusSlot, id));
            }
            Reject(() => NativePacket.WithSlot(null, NativePacket.BonusSlot, id));
            Reject(() => NativePacket.WithSlot(plain, 0, id));
            Reject(() => NativePacket.WithSlot(plain, NativePacket.BonusSlot, 0));
            Reject(() => NativePacket.WithSlot(Selection(NativeSelectionLimit + 1), NativePacket.BonusSlot, id));
            foreach (int count in new[] { 0, 2 })
            {
                Reject(() => NativePacket.WithSlot(Selection(count), NativePacket.GarrisonSlot, id));
                Reject(() => NativePacket.WithSlot(Selection(count), NativePacket.MercenarySlot, id));
                var other = NativePacket.WithSlot(Selection(count), NativePacket.BonusSlot, id);
                Require(ValidRoomOrder(CmdKind.HudExecute, other, true));
                BitConverter.GetBytes(NativePacket.GarrisonSlot).CopyTo(other, other.Length - 16);
                Require(!ValidRoomOrder(CmdKind.HudExecute, other, true));
                BitConverter.GetBytes(NativePacket.MercenarySlot).CopyTo(other, other.Length - 16);
                Require(!ValidRoomOrder(CmdKind.HudExecute, other, true));
            }
            void Invalid(int offset, byte[] replacement)
            {
                var data = (byte[])tower.Clone();
                replacement.CopyTo(data, offset);
                Require(!ValidRoomOrder(CmdKind.HudExecute, data, true));
            }
            Invalid(20, BitConverter.GetBytes(float.NaN));
            Invalid(tower.Length - 17, new byte[] { 2 });
            Invalid(tower.Length - 16, new byte[4]);
            Invalid(tower.Length - 12, new byte[8]);
            Invalid(tower.Length - 4, new byte[] { 8 });
            Require(!ValidRoomOrder(CmdKind.HudExecute, tower[..^1], true));
            Array.Resize(ref tower, tower.Length + 1);
            Require(!ValidRoomOrder(CmdKind.HudExecute, tower, true));
        }

        static void LargeSelection()
        {
            var group = Selection(NativeSelectionLimit);
            foreach (var kind in new[] { CmdKind.HudExecute, CmdKind.HudRightClick })
            {
                Require(ValidRoomOrder(kind, Selection(128)) && !ValidRoomOrder(kind, Selection(129)));
                Require(ValidRoomOrder(kind, group, native: true) && !ValidRoomOrder(kind, group));
                Require(!ValidRoomOrder(kind, Selection(NativeSelectionLimit + 1), native: true));
                var malformed = (byte[])group.Clone();
                BitConverter.GetBytes(int.MaxValue).CopyTo(malformed, 0);
                Require(!ValidRoomOrder(kind, malformed, native: true));
            }
            group = NativePacket.WithSlot(group, NativePacket.BonusSlot, Hash);
            var orders = new List<NetCommand>();
            for (byte slot = 1; slot <= MaxPlayers; slot++)
                orders.Add(new NetCommand { Player = slot, Kind = (ushort)CmdKind.HudExecute,
                    Seq = slot, IssueTime = slot, Data = group });
            byte[] offer = MayorPayload(male: new string('a', 120), female: new string('b', 120));
            var standard = Complete(55, Hash, orders, offer);
            Require(standard.Length == NativePacket.MaxStandard);
            var payload = Data(NativePacket.MaxPacketBytes - NativePacket.MaxStandard - 8);
            var packet = NativePacket.Append(standard, 55, Hash, payload);
            Require(packet.Length == NativePacket.MaxPacketBytes);
            // A six-order frame including a mayor offer must use exactly the
            // same CRC and wire bytes when built from a larger scratch stream.
            var scratch = new byte[payload.Length + 256];
            int used = payload.Length - orders.Count;
            Buffer.BlockCopy(payload, 0, scratch, 0, used);
            var receipts = payload[used..];
            var direct = NativePacket.Append(standard, 55, Hash, scratch, used, receipts);
            Reject(() => NativePacket.Append(standard, 55, Hash, scratch, used + 1, receipts));
            Array.Clear(scratch);
            Array.Clear(receipts);
            Require(direct.AsSpan().SequenceEqual(packet));
            Reject(() => NativePacket.Append(standard, 55, Hash, new byte[payload.Length + 1]));
            using var legacy = new BinaryReader(new MemoryStream(packet));
            uint sequence = 0;
            Reject(() => Receive(legacy, 55, MaxPlayers, ref sequence, out _, room: true, offer: _ => {}));
            sequence = 0;
            using var reader = new BinaryReader(new MemoryStream(packet));
            byte[] seen = null;
            var accepted = Receive(reader, 55, MaxPlayers, ref sequence, out ulong hash, room: true,
                offer: pair => seen = pair, native: true);
            Require(accepted.Count == MaxPlayers && sequence == MaxPlayers && seen.AsSpan().SequenceEqual(offer));
            foreach (var command in accepted) Require(command.Data.AsSpan().SequenceEqual(group));
            var result = NativePacket.Read(reader, 55, hash, accepted, seen, out int charged);
            Require(charged == packet.Length && reader.BaseStream.Position == charged &&
                    result.AsSpan().SequenceEqual(payload));
        }

        static void OrderTiming()
        {
            var timings = new SeatConnection.OrderTimings();
            long ms = Stopwatch.Frequency / 1000;
            int epoch = timings.Epoch;
            timings.Interrupt();
            timings.Applied(ms, epoch, ms * 3, ms * 4); // interrupted in flight
            timings.Applied(0, timings.Epoch, ms * 3, ms * 4); // admitted under a pause
            Require(timings.Report() == "");
            void Sample(int n) => timings.Applied(ms, timings.Epoch, ms * n, ms * (n + 1));
            for (int n = 20; n >= 1; n--) Sample(n);
            Require(timings.Report() == " orderReplyMs=20/10.5/19.0/20.0/1.0");
            for (int i = 0; i < 128; i++) Sample(100);
            Require(timings.Report() == " orderReplyMs=128/100.0/100.0/100.0/1.0");
            Require(ReferenceEquals(timings.Report(), timings.Report()));
        }

        static void MultiOrderCodec()
        {
            Require(NativePacket.OrderLimit == 16 && NativePacket.OrderBytes == 6 * (20 + 69 + 4096 * 8 + 12));
            NetCommand Command(int player, uint sequence, CmdKind kind = CmdKind.RepairAll, byte[] data = null) =>
                new() { Player = (byte)player, Seq = sequence, IssueTime = sequence,
                        Kind = (ushort)kind, Data = data ?? Array.Empty<byte>() };
            void Decode(List<NetCommand> batch, bool native = true, uint start = 0)
            {
                using var reader = new BinaryReader(new MemoryStream(Complete(21, Hash, batch)));
                uint sequence = start;
                var result = Receive(reader, 21, 3, ref sequence, out ulong hash, room: true, native: native);
                Require(result.Count == batch.Count && sequence == start + batch.Count && hash == Hash &&
                        reader.BaseStream.Position == reader.BaseStream.Length);
                for (int i = 0; i < result.Count; i++)
                    Require(result[i].Player == batch[i].Player && result[i].Seq == batch[i].Seq &&
                            result[i].Data.AsSpan().SequenceEqual(batch[i].Data));
            }
            var burst = new List<NetCommand>();
            for (uint i = 1; i <= 16; i++) burst.Add(Command(i % 3 == 0 ? 1 : 3, 100 + i));
            Decode(burst, start: 100);
            burst.Add(Command(2, 117));
            Reject(() => Decode(burst, start: 100));
            foreach (int second in new[] { 1, 2 })
            {
                var pair = new List<NetCommand> { Command(2, 1), Command(second, 2) };
                Decode(pair);
                Reject(() => Decode(pair, native: false));
            }
            foreach (var bad in new[] { Command(0, 2), Command(4, 2), Command(1, 1), Command(2, 3),
                                        Command(2, 2, CmdKind.ChooseMayor, MayorPayload()) })
                Reject(() => Decode(new() { Command(1, 1), bad }));
            Reject(() => Decode(new() { Command(1, 0) }, start: uint.MaxValue));
            var skew = Command(3, 1);
            skew.IssueTime++;
            Reject(() => Decode(new() { skew }));
            var mayor = Command(3, 1, CmdKind.ChooseMayor, MayorPayload());
            Decode(new() { mayor });
            Reject(() => Decode(new() { mayor, Command(1, 2) }));

            // The seventh header fits if the receiver forgets the receipt
            // per command. Shrinking the last selection by two frees only
            // 16 bytes, four short of an empty RepairAll plus its receipt.
            var max = NativePacket.WithSlot(Selection(4096), NativePacket.BonusSlot, Hash);
            var large = new List<NetCommand>();
            for (uint i = 1; i <= 6; i++) large.Add(Command(2, i, CmdKind.HudExecute, max));
            Decode(large);
            large[5].Data = NativePacket.WithSlot(Selection(4094), NativePacket.BonusSlot, Hash);
            large.Add(Command(1, 7));
            Reject(() => Decode(large));
            large[5].Data = NativePacket.WithSlot(Selection(4093), NativePacket.BonusSlot, Hash);
            Decode(large);
        }

        static void MergeOrders()
        {
            Pair((host1, client1) => Pair((host2, client2) =>
            {
                using var one = new Peer(host1, 1, 0, room: true, players: 2, native: true);
                using var two = new Peer(host2, 2, 0, room: true, players: 2, native: true);
                var peers = new[] { two, one }; // Deliberately reversed to exercise the tie breaker.
                using var first = new BinaryWriter(client1.GetStream());
                using var second = new BinaryWriter(client2.GetStream());
                byte[] Frame(int tick) => NativePacket.Append(Complete(tick, Hash, Empty), tick, Hash, new byte[] { 1 });
                List<NetCommand> Collect(long tick, int delay = 0)
                {
                    var batch = new List<NetCommand>();
                    CollectNative(peers, tick, delay, batch);
                    Require(one.Failure == null && two.Failure == null);
                    return batch;
                }
                foreach (var peer in peers) { peer.Start(); peer.Publish(0, Hash, Frame(0)); }
                Ack(first, 0, Hash);
                Ack(second, 0, Hash);
                Wait(() => one.VerifiedTick == 0 && two.VerifiedTick == 0);
                // A later arrival from slot 2 was queued on the desktop
                // before slot 1 clicked. Never compare machine clock origins.
                long old = Stopwatch.GetTimestamp() - 30 * Stopwatch.Frequency;
                var clock = Stopwatch.StartNew();
                Wait(() => clock.ElapsedMilliseconds >= 3);
                Submit(first, 1, CmdKind.HudExecute, Selection(1));
                Wait(() => one.PendingAtBoundary == 1);
                Submit(second, 1, CmdKind.HudRightClick, Selection(2), old);
                Submit(first, 2, CmdKind.RepairAll, Array.Empty<byte>(), old);
                Submit(first, 3, CmdKind.ChooseMayor, MayorPayload());
                Wait(() => one.PendingAtBoundary == 2 && two.PendingAtBoundary == 1);
                NetCommand vote = null;
                Wait(() => (vote = one.TakeVote()) != null);
                Require(vote.Seq == 3 && one.TakeVote() == null && Collect(3, 3).Count == 0);
                var merged = Collect(4, 3);
                Require(merged.Count == 3 && merged[0].Player == 2 && merged[0].Seq == 1 &&
                        merged[1].Player == 1 && merged[1].Seq == 1 && merged[2].Player == 1 && merged[2].Seq == 2 &&
                        merged[0].IssueTime < merged[1].IssueTime && merged[1].IssueTime == merged[2].IssueTime);
                Require(Collect(4, 3).Count == 0);

                // Freeze the two queue heads at the same millisecond
                // without depending on kernel packet scheduling.
                Submit(second, 2, CmdKind.RepairAll, Array.Empty<byte>());
                Submit(first, 4, CmdKind.RepairAll, Array.Empty<byte>());
                Wait(() => one.PendingAtBoundary == 1 && two.PendingAtBoundary == 1);
                one.Peek(5, 0).IssueTime = two.Peek(5, 0).IssueTime;
                var tie = Collect(5);
                Require(tie.Count == 2 && tie[0].Player == 1 && tie[1].Player == 2);

                // Only slot 1 has verified frame 1. An ineligible queue
                // head must not stall the other seat, nor be consumed.
                one.Publish(1, Hash, Frame(1));
                Ack(first, 1, Hash);
                Wait(() => one.VerifiedTick == 1);
                Submit(first, 5, CmdKind.RepairAll, Array.Empty<byte>());
                Submit(second, 3, CmdKind.RepairAll, Array.Empty<byte>());
                Wait(() => one.PendingAtBoundary == 1 && two.PendingAtBoundary == 1);
                var ready = Collect(4, 3);
                Require(ready.Count == 1 && ready[0].Player == 2 && one.PendingAtBoundary == 1);
                var later = Collect(5, 3);
                Require(later.Count == 1 && later[0].Player == 1);

                // Simultaneous bursts must leave a FIFO tail for the next frame.
                for (uint i = 1; i <= 10; i++)
                {
                    Submit(first, 5 + i, CmdKind.RepairAll, Array.Empty<byte>());
                    Submit(second, 3 + i, CmdKind.RepairAll, Array.Empty<byte>());
                }
                Wait(() => one.PendingAtBoundary == 10 && two.PendingAtBoundary == 10);
                var burst = Collect(6);
                Require(burst.Count == 16 && one.PendingAtBoundary + two.PendingAtBoundary == 4);
                burst.AddRange(Collect(7));
                uint a = 5, b = 3;
                foreach (var cmd in burst) Require(cmd.Seq == (cmd.Player == 1 ? ++a : ++b));
                Require(a == 15 && b == 13 && Collect(8).Count == 0);

                var max = NativePacket.WithSlot(Selection(4096), NativePacket.BonusSlot, Hash);
                for (uint id = 16; id <= 22; id++) Submit(first, id, CmdKind.HudExecute, max);
                Submit(first, 23, CmdKind.RepairAll, Array.Empty<byte>());
                Wait(() => one.PendingAtBoundary == 8);
                var full = Collect(9);
                Require(full.Count == 6 && full[5].Seq == 21 && one.PendingAtBoundary == 2);
                var tail = Collect(10);
                Require(tail.Count == 2 && tail[0].Seq == 22 && tail[1].Seq == 23 && Collect(11).Count == 0);
            }));
        }

        static void BatchAcks()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var tokens = new[] { Guid.NewGuid(), Guid.NewGuid() };
            var world = new byte[32];
            var peers = new Peer[2];
            using var one = new SeatConnection(LoopbackSeat(listener, tokens[0], 1, 2), 111, world, true, true);
            using var two = new SeatConnection(LoopbackSeat(listener, tokens[1], 2, 2), 111, world, true, true);
            AdmitRoom(listener, tokens, peers, 111, world, 0, _ => { }, 5000, recover: true, native: true);
            using var first = peers[0];
            using var second = peers[1];
            first.Start();
            second.Start();
            uint sequence = 0;
            void Frame(int tick, int expected)
            {
                var orders = new List<NetCommand>();
                CollectNative(peers, tick, 0, orders);
                Require(orders.Count == expected);
                foreach (var order in orders) order.IssueTime = order.Seq = ++sequence;
                // Alternate acceptance and refusal receipts. Both free a
                // slot, only for the player that submitted the command.
                var suffix = new byte[1 + orders.Count];
                for (int i = 0; i < orders.Count; i++) suffix[i + 1] = (byte)(i % 2 == 0 ? 0xd0 : 0xd7);
                var packet = NativePacket.Append(Complete(tick, Hash, orders), tick, Hash, suffix);
                foreach (var peer in peers) peer.Publish(tick, Hash, packet);
                foreach (var seat in new[] { one, two })
                {
                    Wait(() => seat.Buffered == 1);
                    string timings = seat.OrderReport();
                    Require(seat.TryReceive(out long index, out ulong hash, out var decoded, out var data) &&
                            index == tick && hash == Hash && decoded.Count == orders.Count &&
                            data.AsSpan().SequenceEqual(suffix) && timings == seat.OrderReport());
                    for (int i = 0; i < orders.Count; i++)
                        Require(decoded[i].Player == orders[i].Player && decoded[i].Seq == orders[i].Seq &&
                                decoded[i].Data.AsSpan().SequenceEqual(orders[i].Data));
                    Require(seat.Ack(index, hash));
                }
                Wait(() => first.VerifiedTick == tick && second.VerifiedTick == tick);
            }
            Frame(0, 0);
            for (int i = 1; i <= 11; i++) Require(one.Submit(CmdKind.HudRightClick, Selection(i)));
            for (int i = 1; i <= 5; i++) Require(two.Submit(CmdKind.HudExecute, Selection(i)));
            Wait(() => first.PendingAtBoundary == 11 && second.PendingAtBoundary == 5);
            Frame(1, 16);
            Require(one.OrderReport().StartsWith(" orderReplyMs=11/") && two.OrderReport().StartsWith(" orderReplyMs=5/"));
            Require(one.PendingBytes == 0 && two.PendingBytes == 0 && one.Outstanding == 0 && two.Outstanding == 0);
            string live = one.OrderReport();
            first.SaveHeartbeat(paused: true, manual: true);
            Wait(() => first.PendingVoteReplies == 0 && one.HostPaused && one.CanQueueOrders);
            for (int i = 0; i < 20; i++) Require(one.Submit(CmdKind.RepairAll, Array.Empty<byte>()));
            Wait(() => first.PendingAtBoundary == 16);
            Require(one.Unsent == 4 && one.PendingBytes == 20 * 15);
            Frame(2, 16);
            Wait(() => first.PendingAtBoundary == 4);
            Require(one.InFlight == 4 && one.Unsent == 0 && one.PendingBytes == 4 * 15 && one.PauseBacklog);
            Frame(3, 4);
            Require(one.PendingBytes == 0 && !one.PauseBacklog && one.Outstanding == 0 && one.OrderReport() == live);
        }

        static void Session(bool native)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var token = Guid.NewGuid();
            var world = new byte[32];
            var peers = new Peer[1];
            var ticket = LoopbackSeat(listener, token, 1, 1);
            using var seat = new SeatConnection(ticket, 111, world, recover: true, native: native);
            AdmitRoom(listener, new[] { token }, peers, 111, world, 0, _ => { }, 5000, recover: true, native: native);
            using var peer = peers[0];
            peer.Start();
            void Frame(int tick, byte[] data, NetCommand cmd = null, byte[] offer = null, bool finish = false)
            {
                ulong expected = Hash + (ulong)tick;
                if (cmd != null) cmd.IssueTime = cmd.Seq;
                var packet = Complete(tick, expected, cmd == null ? Empty : new List<NetCommand> { cmd }, offer);
                if (native) packet = NativePacket.Append(packet, tick, expected, data);
                peer.Publish(tick, expected, packet);
                if (finish)
                {
                    peer.Finish(tick + 1);
                    Wait(() => seat.EndedAt == tick + 1);
                    Require(seat.Draining == native && !peer.FinishReceived && !seat.FinalAckSent);
                }
                Wait(() => seat.Buffered == 1);
                string before = seat.OrderReport();
                Require(seat.TryReceive(out long index, out ulong hash, out var orders, out var payload));
                Require(index == tick && hash == expected && orders.Count == (cmd == null ? 0 : 1));
                if (cmd != null) Require(orders[0].Kind == cmd.Kind && orders[0].Data.AsSpan().SequenceEqual(cmd.Data));
                Require(native ? payload != null && payload.AsSpan().SequenceEqual(data) : payload == null);
                Require(!seat.TryReceive(out _, out _, out _, out var other) && other == null);
                Require(seat.OrderReport() == before); // not applied yet
                Require(seat.Ack(index, hash));
                Wait(() => peer.VerifiedTick == tick);
            }
            Frame(0, Array.Empty<byte>());
            if (!native)
                Require(!seat.Pause(true) && !seat.SetName("legacy") && !seat.Ping(1, 2) &&
                        !seat.Ghost(false, default, false, 0, 0));
            peer.SaveHeartbeat(paused: true, manual: !native);
            Wait(() => seat.HostPaused && peer.PendingVoteReplies == 0);
            Require(!seat.Submit(CmdKind.RepairAll, Array.Empty<byte>()));
            Frame(1, Data(61000), offer: MayorPayload());
            Wait(() => seat.RttMs >= 0);
            Require(!seat.HostPaused && seat.Candidates.AsSpan().SequenceEqual(MayorPayload()));
            Require(seat.CanQueueOrders == !native && seat.CanVote);
            peer.VoteHeartbeat(1, 0, 1);
            Wait(() => peer.PendingVoteReplies == 0 && seat.MayorProgress(1).Length != 0);
            Require(seat.CanQueueOrders == !native && seat.CanVote);
            Require(seat.Submit(CmdKind.ChooseMayor, MayorPayload(index: 1)));
            NetCommand vote = null;
            Wait(() => (vote = peer.TakeVote()) != null);
            Frame(2, Data(15 * 1024), vote);
            Require(seat.PendingMayorRound == 0 && seat.MayorProgress(1) == "" && seat.CanQueueOrders);
            peer.SaveHeartbeat();
            Wait(() => peer.PendingVoteReplies == 0);
            Require(seat.CanQueueOrders == !native && !seat.HostPaused);
            if (native) Require(!seat.Submit(CmdKind.RepairAll, Array.Empty<byte>()));
            Frame(3, Data(1234)); // The first normal frame clears the save hold.
            Require(seat.OrderReport() == ""); // election is not an order sample
            Require(seat.Submit(CmdKind.RepairAll, Array.Empty<byte>()));
            NetCommand repair = null;
            Wait(() => (repair = peer.Take()) != null);
            Frame(4, Data(130000), repair);
            var group = Selection(native ? NativeSelectionLimit : 128);
            Require(!seat.Submit(CmdKind.HudRightClick, Selection((native ? NativeSelectionLimit : 128) + 1)));
            Require(seat.Submit(CmdKind.HudRightClick, group));
            NetCommand move = null;
            Wait(() => (move = peer.Take()) != null);
            Require(move.Seq == 3 && move.Data.AsSpan().SequenceEqual(group));
            Frame(5, Data(30000), move, finish: !native);
            Require(native ? seat.OrderReport().StartsWith(" orderReplyMs=2/") : seat.OrderReport() == "");
            if (native)
            {
                string live = seat.OrderReport();
                peer.SaveHeartbeat(paused:true, manual:true);
                Wait(() => seat.HostPaused && peer.PendingVoteReplies == 0);
                Require(seat.CanQueueOrders && !seat.CanVote);
                for (int i = 0; i < PendingLimit / 2; i++)
                    Require(seat.Submit(CmdKind.HudRightClick, Selection(i + 1)));
                Wait(() => peer.LastRequest == 3 + PendingLimit / 2);
                peer.SaveHeartbeat();
                peer.SaveHeartbeat();
                Wait(() => peer.PendingVoteReplies == 0);
                Require(seat.HostPaused && !seat.CanQueueOrders && !seat.Submit(CmdKind.HudExecute, Selection(1)));
                peer.SaveHeartbeat(paused:true); // Automatic hold, no new orders.
                Wait(() => peer.PendingVoteReplies == 0);
                Require(seat.HostPaused && !seat.CanQueueOrders && !seat.Submit(CmdKind.RepairAll, Array.Empty<byte>()));
                peer.SaveHeartbeat(paused:true, manual:true);
                Wait(() => peer.PendingVoteReplies == 0);
                Require(seat.HostPaused && seat.CanQueueOrders);
                const int burst = 20;
                for (int i = PendingLimit / 2; i < burst; i++)
                    Require(seat.Submit(CmdKind.HudRightClick, Selection(i + 1)));
                Require(seat.InFlight == PendingLimit && seat.Unsent == burst - PendingLimit);
                Wait(() => peer.LastRequest == 3 + PendingLimit);
                Require(seat.Buffered == 0 && peer.VerifiedTick == 5 && peer.Duplicates == 0);
                // Resume: no special replay or renumbering occurs. The ordinary
                // delay and slot FIFO operate once on every paused order.
                Require(peer.Take(8, 3) == null);
                for (int i = 6; i < 9; i++) Frame(i, Data(20));
                Require(!seat.HostPaused && seat.CanQueueOrders && seat.Outstanding == burst);
                for (int i = 0; i <= burst; i++)
                {
                    NetCommand order = null;
                    Wait(() => (order = peer.Take(9 + i, 3)) != null);
                    Require(order != null && order.Seq == i + 4 && order.Data.AsSpan().SequenceEqual(Selection(i + 1)));
                    Frame(9 + i, Data(20), order, finish:i == burst);
                    if (i + 1 == burst - PendingLimit)
                    {
                        Require(seat.Unsent == 0 && seat.InFlight == PendingLimit && seat.PauseBacklog);
                        Require(seat.Submit(CmdKind.HudRightClick, Selection(burst + 1)));
                    }
                    Require(seat.Outstanding == burst - i - (i + 1 < burst - PendingLimit ? 1 : 0) &&
                            seat.InFlight <= PendingLimit);
                }
                Require(peer.Take() == null && !seat.PauseBacklog && live == seat.OrderReport());
            }
            Wait(() => peer.FinishReceived && seat.FinalAckSent);
            Require(seat.Outstanding == 0 && peer.Failure == null && seat.Failure == null &&
                    !seat.CanQueueOrders && !seat.CanVote);
        }

        static void PauseBurst()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var token = Guid.NewGuid();
            var world = new byte[32];
            var peers = new Peer[1];
            using var seat = new SeatConnection(LoopbackSeat(listener, token, 1, 1), 111, world, true, true);
            Wait(listener.Pending);
            using var socket = listener.AcceptTcpClient();
            var greeting = new Greeting(socket, 0);
            greeting.Challenge(new[] { token }, 111, world);
            Require(greeting.Confirm(peers, 0, RoomMs));
            using var peer = peers[0] = new Peer(socket, 1, 0, true, 1, greeting.RecoveryKey, native:true);
            peer.Start();
            int tick = -1;
            void Frame(NetCommand order = null, bool offer = false)
            {
                tick++;
                if (order != null) order.IssueTime = order.Seq = (uint)tick;
                var standard = Complete(tick, Hash, order == null ? Empty : new() { order }, offer ? MayorPayload() : null);
                peer.Publish(tick, Hash, NativePacket.Append(standard, tick, Hash, new byte[] { 1 }));
                Wait(() => seat.Buffered != 0);
                Require(seat.TryReceive(out long frame, out ulong hash, out _, out _) && frame == tick);
                Require(seat.Ack(frame, hash));
                Wait(() => peer.VerifiedTick == tick);
            }
            void Manual()
            {
                peer.SaveHeartbeat(paused:true, manual:true);
                Wait(() => peer.PendingVoteReplies == 0 && seat.HostPaused && seat.CanQueueOrders);
            }
            Frame();
            Manual();
            int effects = 0;
            bool Flash() { effects++; return true; }
            byte[] OrderAt(int tile)
            {
                byte[] data = Selection(1);
                BitConverter.GetBytes((float)tile).CopyTo(data, 48); // Target.Pos.X
                data[^4] = 1; // Shift
                // Exercise feedback on both sides of the in-flight queue
                // boundary. The original bytes must survive a reconnect.
                if (tile == 0) return NativePacket.WithSlot(data, NativePacket.BonusSlot, Hash);
                if (tile == PendingLimit) return NativePacket.WithSlot(data, NativePacket.GarrisonSlot, Hash);
                return data;
            }
            const int count = SeatConnection.PauseOrderLimit;
            Require(count == 256 && PendingLimit == 16);
            Require(!seat.Submit(CmdKind.HudExecute, Selection(NativeSelectionLimit + 1), Flash) && effects == 0);
            for (int i = 0; i < count; i++)
            {
                byte[] bytes = OrderAt(i);
                Require(seat.Submit(CmdKind.HudExecute, bytes, Flash) && bytes[^3] == 0);
                Array.Clear(bytes); // The seat must own both deferred and in-flight inputs.
            }
            Require(!seat.Submit(CmdKind.HudExecute, OrderAt(count), Flash) && seat.QueueFull && effects == count);
            Require(seat.Outstanding == count && seat.InFlight == PendingLimit && seat.Unsent == count - PendingLimit);
            Wait(() => peer.LastRequest == PendingLimit);
            socket.Close();
            Wait(() => peer.Reconnecting && seat.Reconnecting);
            Require(!seat.Submit(CmdKind.HudExecute, OrderAt(count), Flash) && effects == count);
            using var resume = KeepListening(listener, peers, 111, world, 0);
            Wait(() => seat.Recoveries == 1 && peer.Recoveries == 1);
            Manual();
            Require(seat.Outstanding == count && peer.LastRequest == PendingLimit);
            for (int i = 0; i <= count; i++)
            {
                NetCommand order = null;
                Wait(() => (order = peer.Take()) != null);
                uint id = (uint)(i < PendingLimit ? i + 1 : i + 2); // a ballot took request 17
                byte[] expected = OrderAt(i);
                expected[^3] = 1;
                Require(order.Seq == id && order.Kind == (ushort)CmdKind.HudExecute &&
                        order.Data.AsSpan().SequenceEqual(expected));
                Frame(order, offer:i == 0);
                if (i == 0)
                {
                    peer.VoteHeartbeat(1, 0, 1);
                    Wait(() => peer.PendingVoteReplies == 0 && seat.CanVote);
                    Require(!seat.CanQueueOrders && !seat.Submit(CmdKind.HudExecute, OrderAt(count), Flash));
                    Require(seat.Submit(CmdKind.ChooseMayor, MayorPayload(index:1)));
                    NetCommand vote = null;
                    Wait(() => (vote = peer.TakeVote()) != null);
                    Require(vote.Seq == PendingLimit + 1 && seat.InFlight == PendingLimit - 1);
                    Frame(vote);
                    Require(seat.CanQueueOrders && seat.Submit(CmdKind.HudExecute, OrderAt(count), Flash));
                }
                Require(seat.InFlight <= PendingLimit && seat.Outstanding == count - i);
            }
            Require(effects == count + 1 && seat.PendingBytes == 0 && peer.Duplicates == 0 && peer.Take() == null);
            Require(seat.OrderReport() == "");
            Manual();
            byte[] group = Selection(NativeSelectionLimit);
            int size = group.Length + 15; // timed input includes the desktop queue age
            int groups = SeatConnection.PauseByteLimit / size;
            for (int i = 0; i < groups; ++i) Require(seat.Submit(CmdKind.HudRightClick, group, Flash));
            Require(!seat.Submit(CmdKind.HudRightClick, group, Flash) && seat.QueueFull);
            Require(effects == count + 1 + groups && seat.PendingBytes == groups * size && seat.Outstanding == groups);
            // Finishing during a pause must not flush deferred orders.
            uint last = (uint)(count + 2 + PendingLimit);
            Wait(() => peer.LastRequest == last);
            peer.Finish(tick + 1);
            Wait(() => peer.FinishReceived && seat.FinalAckSent);
            Require(seat.Unsent == groups - PendingLimit && peer.LastRequest == last);
            Require(!seat.Submit(CmdKind.HudExecute, OrderAt(0), Flash) && peer.Failure == null);
        }

        static void DamagedOffer()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var token = Guid.NewGuid();
            var world = new byte[32];
            var peers = new Peer[1];
            var ticket = LoopbackSeat(listener, token, 1, 1);
            using var seat = new SeatConnection(ticket, 111, world, native: true);
            AdmitRoom(listener, new[] { token }, peers, 111, world, 0, _ => { }, 5000, native: true);
            using var peer = peers[0];
            peer.Start();
            var packet = NativePacket.Append(Complete(0, Hash, Empty, MayorPayload()), 0, Hash, Data(12));
            packet[^1] ^= 1;
            peer.Publish(0, Hash, packet);
            Wait(() => seat.Failure != null);
            Require(seat.Candidates == null && seat.Buffered == 0 && peer.VerifiedTick == -1);
        }

        static void RejoinDuringPause()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var token = Guid.NewGuid();
            var world = new byte[32];
            var peers = new Peer[1];
            var ticket = LoopbackSeat(listener, token, 1, 1);
            using var seat = new SeatConnection(ticket, 111, world, recover: true, native: true);
            Wait(listener.Pending);
            using var socket = listener.AcceptTcpClient();
            var greeting = new Greeting(socket, 0);
            greeting.Challenge(new[] { token }, 111, world);
            Require(greeting.Confirm(peers, 0, RoomMs));
            using var peer = peers[0] = new Peer(socket, 1, 0, true, 1, greeting.RecoveryKey, native: true);
            peer.Start();
            var data = Data(60000);
            void Publish(int i) => peer.Publish(i, Hash, NativePacket.Append(Complete(i, Hash, Empty), i, Hash, data));
            void Verify(int i)
            {
                Wait(() => seat.Buffered > 0);
                Require(seat.TryReceive(out long index, out ulong hash, out var orders, out var payload));
                Require(index == i && hash == Hash && orders.Count == 0 && payload.AsSpan().SequenceEqual(data));
                Require(seat.Ack(index, hash));
            }
            Publish(0);
            Verify(0);
            Wait(() => peer.VerifiedTick == 0);
            peer.SaveHeartbeat(paused: true);
            Wait(() => seat.HostPaused && peer.PendingVoteReplies == 0);
            socket.Close();
            Wait(() => seat.Reconnecting && peer.Reconnecting);
            Require(!seat.Submit(CmdKind.RepairAll, Array.Empty<byte>()));
            const int batch = 48;
            for (int i = 1; i <= batch; i++) Publish(i);
            using var recovery = KeepListening(listener, peers, 111, world, 0);
            // Wrap both the tick and byte windows. Retired frames must never
            // count against a later batch, including on the replacement link.
            for (int start = 1; start <= batch * 6; start += batch)
            {
                if (start != 1)
                    for (int i = start; i < start + batch; i++) Publish(i);
                for (int i = start; i < start + batch; i++) Verify(i);
                Wait(() => peer.VerifiedTick == start + batch - 1);
            }
            peer.Finish(batch * 6 + 1);
            Wait(() => peer.FinishReceived && seat.FinalAckSent);
            Require(seat.Recoveries == 1 && peer.Recoveries == 1 && !seat.HostPaused);
            Require(peer.Failure == null && seat.Failure == null);
        }

        static void History()
        {
            Pair((oldHost, oldSeat) => Pair((newHost, newSeat) =>
            {
                using var host = new ResumeStream(oldHost.GetStream(), native: true);
                using var seat = new ResumeStream(oldSeat.GetStream(), _ =>
                {
                    Require(host.Offer(newHost.GetStream()));
                    return newSeat.GetStream();
                }, native: true);
                var standard = Complete(0, Hash, Empty);
                var payload = Data(NativePacket.MaxPacketBytes - standard.Length - 8);
                var packet = NativePacket.Append(standard, 0, Hash, payload);
                var second = NativePacket.Append(Complete(1, Hash, Empty), 1, Hash, payload);
                var third = NativePacket.Append(Complete(2, Hash, Empty), 2, Hash, payload);
                var got = new byte[packet.Length];
                // Position the ring one packet before wrap. Consume a prefix
                // of the next one, then discard bytes below the logical stream.
                const int prefix = 32768;
                int warmup = NativePacket.HistoryBytes / packet.Length - 1;
                var send = Task.Run(() =>
                {
                    for (int i = 0; i < warmup; i++) host.Write(packet, 0, packet.Length);
                    host.Write(packet, 0, packet.Length);
                    host.Write(second, 0, second.Length);
                    host.Write(third, 0, third.Length);
                });
                for (int i = 0; i < warmup; i++) seat.ReadExactly(got);
                seat.ReadExactly(got, 0, prefix);
                var transport = oldSeat.GetStream();
                var discard = new byte[packet.Length];
                transport.ReadExactly(discard, 0, packet.Length - prefix);
                transport.ReadExactly(discard);
                transport.ReadExactly(discard);
                Require(send.Wait(5000));
                byte[] ack = { 4, 3, 2, 1 };
                seat.Write(ack, 0, ack.Length);
                Require(host.ReadByte() == 4);
                oldHost.Close();
                oldSeat.Close();
                var receive = Task.Run(() =>
                {
                    var rest = new byte[3];
                    host.ReadExactly(rest);
                    Require(rest.AsSpan().SequenceEqual(ack.AsSpan(1)));
                });
                seat.ReadExactly(got, prefix, got.Length - prefix);
                for (int i = 0; i < 3; i++)
                {
                    if (i > 0) seat.ReadExactly(got);
                    Require(DecodeNative(got, i).AsSpan().SequenceEqual(payload));
                }
                Require(receive.Wait(5000) && seat.Restored == 1 && host.Restored == 1);
            }));
            Pair((host, _) =>
            {
                using var peer = new Peer(host, 1, 0, room: true, native: true);
                var packet = new byte[NativePacket.MaxPacketBytes];
                int count = NativePacket.WindowBytes / packet.Length;
                for (int i = 0; i < count; i++) peer.Publish(i, Hash, packet);
                Require(peer.Failure == null);
                peer.Publish(count, Hash, packet);
                Require(peer.Failure != null && peer.VerifiedTick == -1);
            });
        }

        // The graphics process can stop drawing while its reader is still
        // receiving. Reproduce a 40s backlog at 30 TPS, then cross the ring
        // boundary twice. No re-login or unverified frame skipping.
        static void SlowRenderer()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var token = Guid.NewGuid();
            var world = new byte[32];
            var peers = new Peer[1];
            using var seat = new SeatConnection(LoopbackSeat(listener, token, 1, 1), 111, world,
                                                recover: true, native: true);
            AdmitRoom(listener, new[] { token }, peers, 111, world, 0, _ => { }, 5000, recover: true, native: true);
            using var peer = peers[0];
            peer.Start();
            const int batch = 40 * 30;
            var payload = Data(11200);
            for (int start = 0; start < NativeWindow * 2; start += batch)
            {
                for (int i = start; i < start + batch; i++)
                {
                    ulong hash = Hash + (ulong)i;
                    peer.Publish(i, hash, NativePacket.Append(Complete(i, hash, Empty), i, hash, payload));
                }
                Wait(() => seat.Buffered == batch);
                Require(peer.Failure == null && peer.VerifiedTick == start - 1 && seat.Failure == null);
                for (int i = start; i < start + batch; i++)
                {
                    Require(seat.TryReceive(out long tick, out ulong hash, out var orders, out byte[] data));
                    Require(tick == i && Hash + (ulong)i == hash && orders.Count == 0 &&
                            data.AsSpan().SequenceEqual(payload) && seat.Ack(tick, hash));
                }
                Wait(() => peer.VerifiedTick == start + batch - 1);
            }
            Require(peer.Recoveries == 0 && seat.Recoveries == 0 && peer.Failure == null && seat.Failure == null);
        }

        internal static void Run()
        {
            OrderTiming();
            Codec();
            SlotIdentity();
            LargeSelection();
            MultiOrderCodec();
            MergeOrders();
            BatchAcks();
            Session(false);
            Session(true);
            PauseBurst();
            DamagedOffer();
            RejoinDuringPause();
            History();
            SlowRenderer();
        }
    }
}
