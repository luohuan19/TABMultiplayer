using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using TABMP.MP;
using TABMP.Net;
using static TABMP.MP.AuthorityWire;

static partial class Program
{
    static class NativeLeaveTests
    {
        static void Wait(Func<bool> condition) => Require(SpinWait.SpinUntil(condition, 5000));

        static void VerifyFirst(SeatConnection client, Peer peer)
        {
            byte[] data = NativePacket.Append(Complete(0, 42, new List<NetCommand>()), 0, 42, new byte[] { 8 });
            peer.Start();
            peer.Publish(0, 42, data);
            Wait(() => client.Buffered == 1);
            Require(!client.Leave() && !client.Leaving);
            Require(client.TryReceive(out long tick, out ulong hash, out _) && tick == 0 && hash == 42);
            Require(client.Ack(tick, hash));
            Wait(() => peer.VerifiedTick == 0);
        }

        static void FromLobby(bool open, bool unsolicited = false)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var world = new byte[32];
            var tokens = new[] { Guid.NewGuid(), Guid.NewGuid() };
            var peers = new Peer[2];
            using var host = new SeatConnection(LoopbackSeat(listener, tokens[0], 1, 2), 111, world, true, true);
            using var guest = new SeatConnection(LoopbackSeat(listener, tokens[1], 2, 2), 111, world, true, true);
            int released = 0;
            try
            {
                AdmitRoom(listener, tokens, peers, 111, world, 0, _ => { }, timeoutMs: 5000,
                    recover: true, native: true, startEarly: open ? _ => false : null);
                var returns = open ? new NativeReturns(_ => { }, slot =>
                {
                    Require(slot == 2);
                    Interlocked.Increment(ref released);
                    return Guid.NewGuid();
                }) : new NativeReturns();
                returns.Open(peers, 0);
                VerifyFirst(host, peers[0]);
                VerifyFirst(guest, peers[1]);
                Require(!host.Releasable && !host.Leave() && !host.Leaving);
                Require(!guest.LateJoin && guest.Releasable == open && !guest.Released);
                if (unsolicited)
                {
                    peers[1].Publish(1, 42, BitConverter.GetBytes(LeaveHeader));
                    Wait(() => guest.Failure != null);
                    Require(!guest.Released && !guest.Leaving);
                }
                else if (open)
                {
                    var roster = new NativeSocial(peers);
                    string name = null;
                    bool online = false;
                    void Pump()
                    {
                        roster.Pump();
                        host.ReadSocial((slot, value, active) =>
                        {
                            if (slot == 2) { name = value; online = active; }
                        }, null);
                    }
                    Require(guest.SetName("队友"));
                    Wait(() => { Pump(); return online && name == "队友"; });
                    peers[1].SaveHeartbeat(paused: true, manual: true);
                    Wait(() => guest.HostPaused);
                    Require(guest.Leave() && guest.Leaving && !guest.Leave());
                    Require(!guest.CanQueueOrders && !guest.CanVote && !guest.Pause(false));
                    Wait(() => guest.Released && peers[1].Vacant && Volatile.Read(ref released) == 1);
                    Wait(() => { Pump(); return !online && name == null; });
                    Require(guest.Failure == null && guest.EndedAt == 0 && !guest.FinalAckSent);
                }
                else Require(!guest.Leave() && !guest.Leaving);
                guest.Dispose();
                var next = NativePacket.Append(Complete(1, 42, new List<NetCommand>()), 1, 42, new byte[] { 9 });
                peers[0].Publish(1, 42, next);
                Wait(() => host.Buffered == 1);
                Require(host.TryReceive(out long tick, out ulong hash, out _) && tick == 1 && host.Ack(tick, hash));
                Wait(() => peers[0].VerifiedTick == 1);
                Require(Volatile.Read(ref released) == (open && !unsolicited ? 1 : 0));
            }
            finally { foreach (var peer in peers) peer?.Dispose(); }
        }

        internal static void Run()
        {
            FromLobby(false);
            FromLobby(true);
            FromLobby(true, unsolicited: true);
            Console.WriteLine("PASS  authenticated guest departure, paused room, host and fixed seats preserved");
        }
    }
}
