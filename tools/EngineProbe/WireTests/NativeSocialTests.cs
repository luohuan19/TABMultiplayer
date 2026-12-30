using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using TABMP.MP;
using TABMP.Net;
using static TABMP.MP.AuthorityWire;

static partial class Program
{
    static class NativeSocialTests
    {
        static void Wait(Func<bool> condition) => Require(SpinWait.SpinUntil(condition, 5000));

        static void Codec()
        {
            string emoji = "\U0001F40B";
            Require(NativeSocial.Clean(null) == "" && NativeSocial.Clean("  州\r长\t\n\u202E ") == "州长");
            Require(NativeSocial.Clean(new string('兵', 23) + emoji) == new string('兵', 23));
            Require(NativeSocial.Clean(new string('兵', 22) + emoji + "x") == new string('兵', 22) + emoji);
            Require(NativeSocial.Clean("A\uDE00B\uD800C") == "ABC");

            int queued = 0;
            var send = new NativeSocial.Outbox(() => { queued++; return true; });
            var source = new NativeSocial.Source();
            Require(send.SetName(new string('中', 26)) && !send.SetName("again"));
            Require(!send.Ping(0, float.NaN) && !send.Ping(float.PositiveInfinity, 0) && !send.Ping(1000001, 0));
            Require(send.Ping(20, -25) && !send.Ping(21, 2) && send.Pause(true) && send.Pause(false));
            foreach (var area in new[] { new RectangleF(0, 0, 1, 0), new RectangleF(float.NaN, 0, 1, 1),
                       new RectangleF(0, 4097, 1, 1), new RectangleF(0, 0, 20.1f, 1), new RectangleF(0, 0, 1, -1) })
                Require(!send.Ghost(true, area, true, 0, 0));
            var last = new RectangleF(-4096, 4096, 20, 20);
            for (int i = 0; i < 10000; i++) Require(send.Ghost(true, last, false, (ulong)i, ulong.MaxValue));
            Require(queued == 1);
            using var data = new MemoryStream();
            send.Write(new BinaryWriter(data));
            var bytes = data.ToArray();
            Require(bytes[0] == NativeSocial.Message && bytes.Length < 128);
            BinaryReader Read(byte[] b, int n) => new BinaryReader(new MemoryStream(b, 1, n - 1));
            for (int n = 1; n < bytes.Length; n++)
            {
                var partial = new NativeSocial.Source();
                Reject(() => partial.Read(Read(bytes, n)));
                Require(partial.Name == null && partial.Ghost == null && partial.Ping == null);
            }
            source.Read(Read(bytes, bytes.Length));
            Require(source.TakePause() == false && source.TakePause() == null);
            Require(source.Name == new string('中', 24) && source.Ping.X == 20 && source.Ping.Y == -25);
            Require(source.Ghost.Area == last && !source.Ghost.Valid && source.Ghost.Bad0 == 9999 &&
                    source.Ghost.Bad1 == ulong.MaxValue);
            Reject(() => source.Read(Read(bytes, bytes.Length))); // Can't rename another client or even this process.
            // A held key cannot fill the command FIFO. After the burst
            // the last requested state survives until the next UI flush.
            bool pending = false;
            var autorepeat = new NativeSocial.Outbox(() => { Require(!pending); return pending = true; });
            void Dispatch()
            {
                if (!pending) return;
                pending = false;
                using var packet = new MemoryStream();
                autorepeat.Write(new BinaryWriter(packet));
                packet.Position = 1;
                source.Read(new BinaryReader(packet));
            }
            for (int i = 0; i < 5000; i++)
            {
                Require(autorepeat.Pause((i & 1) == 0));
                Dispatch();
            }
            source.TakePause();
            Require(autorepeat.Pause(true));
            Wait(() => { autorepeat.Flush(); Dispatch(); return source.TakePause() == true; });
            source.Read(new BinaryReader(new MemoryStream(new byte[] {8})));
            source.Read(new BinaryReader(new MemoryStream(new byte[] {16})));
            Require(source.TakePause() == false && source.TakePause() == null);
            foreach (var bad in new byte[][] { new byte[] { 0 }, new byte[] { 24 }, new byte[] { 1, 73 },
                          new byte[] { 1, 1, 255 }, new byte[] { 1, 1, 10 }, new byte[] { 4, 255 } })
                Reject(() => new NativeSocial.Source().Read(new BinaryReader(new MemoryStream(bad))));
            void BadBatch(params byte[] b) =>
                Reject(() => new NativeSocial.Inbox(1, 2).Read(new BinaryReader(new MemoryStream(b))));
            BadBatch(0, 0, 0); // Empty batch.
            BadBatch(0, 1, 0); // Sender not announced.
            BadBatch(130, 0, 0, 0, 0); // Own seat not in the room.
            BadBatch(135, 0, 0, 0, 0); // Third seat in a two-seat room.
            BadBatch(129, 0, 0, 2, 0); // Offline peer sent a ping.
            BadBatch(129, 0, 0, 0, 2); // Offline peer sent a preview.
            BadBatch(129, 0, 0, 0, 1, 2); // Truncated cursor.
            BadBatch(131, 0, 255, 0, 0); // An online player cannot be vacant.
            BadBatch(129, 255, 0, 0, 0); // Nor can the host.
            Reject(() => new NativeSocial.Inbox(2, 2).Read(
                new BinaryReader(new MemoryStream(new byte[] { 130, 255, 0, 0, 0 }))));
            Reject(() => new NativeSocial.Source().Read(
                new BinaryReader(new MemoryStream(new byte[] { 1, 255 }))));
            var roster = new NativeSocial.Inbox(1, 2);
            var updates = new List<(string, bool)>();
            void Roster(params byte[] b)
            {
                roster.Read(new BinaryReader(new MemoryStream(b)));
                roster.Drain((slot, name, active) => { if (slot == 2) updates.Add((name, active)); },
                    (_, _, _) => throw new Exception("Stale player ping"), null);
            }
            Roster(129, 0, 255, 0, 0); // Empty.
            Roster(131, 0, 1, 65, 0, 0); // A joins.
            Roster(129, 0, 1, 65, 0, 0); // Disconnected.
            Roster(131, 0, 1, 65, 0, 0); // Returns.
            // A recent ping must not belong to a new occupant if the UI
            // sees the vacancy and replacement in one display frame.
            roster.Read(new BinaryReader(new MemoryStream(new byte[] { 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0 })));
            roster.Read(new BinaryReader(new MemoryStream(new byte[] { 129, 0, 255, 0, 0 })));
            Roster(131, 0, 1, 66, 0, 0); // B joins.
            Roster(129, 0, 255, 0, 0); // Voluntary exit.
            Require(updates.SequenceEqual(new (string, bool)[] {
                (null, false), ("A", true), ("A", false), ("A", true), ("B", true), (null, false)
            }));
            var flood = new NativeSocial.Source();
            Reject(() => {
                using var r = new BinaryReader(new MemoryStream(Enumerable.Repeat(new byte[] { 4, 0 }, 512)
                    .SelectMany(packet => packet).ToArray()));
                for (int i = 0; i < 512; i++) flood.Read(r);
            });
            BadClient(w => w.Write(NativeSocial.Message), room: true); // Legacy cannot use the new protocol.
            Pair((host, client) =>
            {
                using var peer = new Peer(host, 1, 0, true, 1, native: true);
                peer.Start();
                new BinaryWriter(client.GetStream()).Write(NativeSocial.Message);
                Wait(() => peer.Failure != null);
                Require(peer.VerifiedTick == -1 && peer.LastRequest == 0);
            });
        }

        sealed class Display
        {
            internal readonly Dictionary<int, (string Name, bool Online)> Players = new();
            internal readonly Dictionary<int, (float X, float Y)> Pings = new();
            internal readonly Dictionary<int, (bool On, RectangleF Area, bool Valid, ulong Bad0, ulong Bad1)> Ghosts = new();
            internal int PingCount, Changes;
            internal void Drain(SeatConnection seat) => seat.ReadSocial(
                (slot, name, active) => { Players[slot] = (name, active); Changes++; },
                (slot, x, y) => { Pings[slot] = (x, y); PingCount++; },
                (slot, on, area, valid, lo, hi) => Ghosts[slot] = (on, area, valid, lo, hi));
        }

        static void SixPlayers()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var world = new byte[32];
            var tokens = Enumerable.Range(0, MaxPlayers).Select(_ => Guid.NewGuid()).ToArray();
            var peers = new Peer[MaxPlayers];
            var clients = new SeatConnection[MaxPlayers];
            var ui = Enumerable.Range(0, MaxPlayers).Select(_ => new Display()).ToArray();
            var returns = new NativeReturns();
            byte[] data = { 10, 20 };
            var active = new RectangleF(3.25f, -42, 7, 20);
            try
            {
                SeatConnection Open(int i, Guid key, bool back = false) =>
                    new SeatConnection(LoopbackSeat(listener, key, i + 1, MaxPlayers), 111, world,
                                       recover: true, native: true, rejoin: back);
                for (int i = 0; i < MaxPlayers; i++) clients[i] = Open(i, tokens[i]);
                AdmitRoom(listener, tokens, peers, 111, world, 0, _ => {}, recover: true, native: true);
                using var live = KeepListening(listener, peers, 111, world, 0, returns);
                foreach (var peer in peers) peer.Start();
                var social = new NativeSocial(peers);
                social.Pump();
                void Drain()
                {
                    social.Pump();
                    for (int i = 0; i < MaxPlayers; i++) ui[i].Drain(clients[i]);
                }
                void Consume(int i, long tick, int orders)
                {
                    var seat = clients[i];
                    Wait(() => seat.Buffered != 0);
                    Require(seat.TryReceive(out long t, out ulong h, out var list, out var payload) && t == tick &&
                            h == 42 && list.Count == orders && payload.SequenceEqual(data) && seat.Ack(t, h));
                    Wait(() => peers[i].VerifiedTick == tick);
                }
                foreach (var seat in clients)
                    Require(!seat.SetName("early") && !seat.Ping(1, 1) && !seat.Ghost(true, active, true, 0, 0) &&
                            !seat.Pause(true));
                var frame = NativePacket.Append(Complete(0, 42, new List<NetCommand>()), 0, 42, data);
                foreach (var peer in peers) peer.Publish(0, 42, frame);
                for (int i = 0; i < MaxPlayers; i++)
                {
                    Consume(i, 0, 0);
                    Require(clients[i].SetName(i == 0 ? "" : "队员" + i));
                    Require(clients[i].Ping(23 + i, -2 - i));
                    Require(clients[i].Ghost(true, active, true, (ulong)i, ulong.MaxValue));
                }
                Wait(() => peers.All(p => p.Social.Name != null && p.Social.Ping != null && p.Social.Ghost != null));
                Wait(() => {
                    Drain();
                    return ui.All(v => v.Players.Count == MaxPlayers && v.Pings.Count == MaxPlayers && v.Ghosts.Count == MaxPlayers);
                });
                foreach (var view in ui)
                {
                    Require(view.PingCount == MaxPlayers && view.Changes == MaxPlayers);
                    for (int i = 0; i < MaxPlayers; i++)
                    {
                        Require(view.Players[i + 1] == (i == 0 ? "" : "队员" + i, true));
                        Require(view.Pings[i + 1] == (23 + i, -2 - i));
                        Require(view.Ghosts[i + 1] == (true, active, true, (ulong)i, ulong.MaxValue));
                    }
                }
                Require(peers.All(p => p.LastRequest == 0 && p.Take() == null && p.TakeVote() == null && p.VerifiedTick == 0));
                Require(clients.All(c => c.Outstanding == 0 && c.Buffered == 0));

                // Full order queue, ballot and save controls keep their own sequence.
                for (int i = 0; i < PendingLimit; i++) Require(clients[1].Submit(CmdKind.RepairAll, Array.Empty<byte>()));
                Require(clients[1].Submit(CmdKind.ChooseMayor, MayorPayload(1)));
                Wait(() => peers[1].LastRequest == PendingLimit + 1 && peers[1].TakeVote() != null);
                Require(clients[1].Pause(true));
                Wait(() => peers[1].TakePause() == true);
                Require(peers.All(p => p.TakePause() == null));
                foreach (var peer in peers) peer.VoteHeartbeat(1, 2, 63);
                Wait(() => peers.All(p => p.PendingVoteReplies == 0));
                foreach (var peer in peers) peer.SaveHeartbeat(paused: true);
                Wait(() => peers.All(p => p.PendingVoteReplies == 0) && clients.All(c => c.HostPaused));
                Require(clients[3].Pause(false));
                Wait(() => peers[3].TakePause() == false);
                for (int i = 0; i < 5000; i++) clients[1].Ghost(true, active, false, (ulong)i, 0);
                Require(clients[1].Ghost(false, default, false, 0, 0));
                Wait(() => { Drain(); return ui.All(v => !v.Ghosts[2].On); });
                Require(clients[1].Outstanding == PendingLimit + 1 && peers[1].LastRequest == PendingLimit + 1);
                var order = peers[1].Take();
                Require(order != null && order.Seq == 1);
                order.IssueTime = order.Seq;
                frame = NativePacket.Append(Complete(1, 42, new List<NetCommand> { order }), 1, 42, data);
                foreach (var peer in peers) peer.Publish(1, 42, frame);
                for (int i = 0; i < MaxPlayers; i++) Consume(i, 1, 1);
                Require(clients[1].Outstanding == PendingLimit);

                // A new seat gets the complete roster without replaying stale pings.
                Guid key = NativeReturns.Credential(peers[5].RecoveryKey, 6);
                Require(clients[5].Pause(true));
                Require(clients[5].Submit(CmdKind.RepairAll, Array.Empty<byte>()));
                Wait(() => peers[5].LastRequest == 1);
                peers[5].ExpireFinish();
                Require(peers[5].TakePause() == null);
                clients[5].Dispose();
                Wait(() => { Drain(); return ui.Take(5).All(v => v.Players[6] == ("队员5", false)); });
                ui[5] = new Display();
                clients[5] = Open(5, key, true);
                Wait(() => returns.Pending);
                Require(returns.Apply(1, 42, 1, () => data, paused: true) == 1);
                Consume(5, 1, 0);
                Require(clients[5].SetName("归队") && clients[5].Ping(8.5f, 11));
                Wait(() => {
                    Drain();
                    return ui.All(v => v.Players.Count == 6 && v.Players[6] == ("归队", true) &&
                        v.Pings.TryGetValue(6, out var point) && point == (8.5f, 11));
                });
                Require(ui[5].PingCount == 1 && ui[5].Players[3] == ("队员2", true) && ui[5].Ghosts.Count == 0);
                Require(ui[0].PingCount == 7 && peers[5].LastRequest == 1 && clients[5].Outstanding == 0 &&
                        peers[5].TakePause() == null && peers[5].Take() == null);
                foreach (var peer in peers) peer.Finish(2);
                Wait(() => peers.All(p => p.FinishReceived && p.Failure == null));
                Require(clients.All(c => c.Failure == null));
            }
            finally
            {
                foreach (var c in clients) c?.Dispose();
                foreach (var p in peers) p?.Dispose();
            }
        }

        internal static void Run()
        {
            Codec();
            SixPlayers();
            Console.WriteLine("PASS  native presence, pings, previews, congestion, pause, vote and process return");
        }
    }
}
