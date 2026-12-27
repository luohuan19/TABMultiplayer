using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace TABMP.MP;

// Benchmark only. Real peer, transport and seat worker threads on loopback,
// with a single scheduler standing in for the display threads. The readers
// validate the complete frame and CRC. No second copy of the game is run.
internal sealed class NativeFanout : IDisposable
{
    const int Window = AuthorityWire.NativeWindow;
    const int TimeoutMs = 15000;
    readonly object gate = new object();
    readonly AuthorityWire.Peer[] peers;
    readonly Receiver[] seats;
    readonly long[] sent = new long[Window];
    readonly ulong[] hashes = new ulong[Window];
    readonly List<long> latencies = new List<long>(4096);
    readonly int rttMs;
    readonly long delay;
    readonly Thread scheduler;
    long last = -1, bytes;
    bool draining, stopped, finished;
    Exception failure;

    sealed class Receiver
    {
        internal readonly SeatConnection Link;
        internal readonly long[] Due = new long[Window];
        internal long Decoded = -1, Submitted = -1, Observed = -1;
        internal int MaxPending;
        internal Receiver(SeatConnection link) => Link = link;
    }

    internal NativeFanout(int players, int rttMs = 40)
    {
        if (players < 1 || players > AuthorityWire.MaxPlayers) throw new ArgumentOutOfRangeException(nameof(players));
        if (rttMs < 0 || rttMs > 1000) throw new ArgumentOutOfRangeException(nameof(rttMs));
#if !NET8_0_OR_GREATER
        if (!AuthorityBenchmark.Paced || !ReplayClock.Native || ReplayClock.Seat ||
            Environment.GetEnvironmentVariable("TABMP_ENGINE_PROBE") != "headless-benchmark")
            throw new InvalidOperationException("Fanout requires a paced native benchmark");
#endif
        // Never acquire a real return record or accept a redirected endpoint.
        foreach (string key in new[] { "TABMP_AUTHORITY_ROOM", "TABMP_RECALL_STAGE", "TABMP_SEAT_ADDRESS",
                                       "TABMP_SEAT_PORT", "TABMP_SEAT_PUBLIC" })
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
                throw new InvalidOperationException("Fanout requires an isolated local environment");
        this.rttMs = rttMs;
        delay = (Stopwatch.Frequency * rttMs + 999) / 1000;
        peers = new AuthorityWire.Peer[players];
        seats = new Receiver[players];
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start(players);
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var tokens = new Guid[players];
            const ulong seed = 451;
            var digest = new byte[32];
            for (int i = 0; i < players; i++)
            {
                tokens[i] = Guid.NewGuid();
                SeatTicket ticket = LocalTicket(tokens[i], i + 1, players, port);
                seats[i] = new Receiver(new SeatConnection(ticket, seed, digest, recover: true, native: true));
            }
            AuthorityWire.AdmitRoom(listener, tokens, peers, seed, digest, 0, _ => { }, TimeoutMs,
                                    recover: true, native: true);
            foreach (var peer in peers) peer.Start();
            scheduler = new Thread(Run) { IsBackground = true, Name = "Native benchmark receipts" };
            scheduler.Start();
        }
        catch { Dispose(); throw; }
        finally { listener.Stop(); }
    }

    // Use the ordinary parser, in a new private directory for each synthetic
    // seat. Nothing is read from the recording, launcher or player's profile.
    static SeatTicket LocalTicket(Guid token, int slot, int players, int port)
    {
        string folder = Path.Combine(Path.GetTempPath(), "tabmp-fanout-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(folder, "seat.txt");
        Directory.CreateDirectory(folder);
        try
        {
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(file, Encoding.ASCII))
                writer.Write(FormattableString.Invariant($"TABMP-SEAT-1\n{slot}\n{players}\n0\n{port}\n{token:D}\n"));
            var ticket = SeatTicket.Read(folder);
            if (!ticket.Address.Equals(IPAddress.Loopback) || ticket.Port != port || ticket.Gateway != null ||
                ticket.Slot != slot || ticket.Players != players || ticket.Token != token || ticket.Ticks != 0)
                throw new InvalidDataException("Invalid local benchmark seat");
            return ticket;
        }
        finally { File.Delete(path); Directory.Delete(folder); }
    }

    void Check()
    {
        if (stopped) throw new ObjectDisposedException(nameof(NativeFanout));
        if (failure != null) throw new InvalidDataException("Native fanout failed: " + failure.Message, failure);
        for (int i = 0; i < peers.Length; i++)
        {
            string error = seats[i].Link.Failure ?? peers[i].Failure;
            if (error != null) throw new InvalidDataException($"Fanout seat {i + 1}: {error}");
        }
    }

    // A single immutable publication, just as in the live room. No wait for
    // receipt or simulated network latency on the engine thread. Count only
    // game-frame bytes, excluding transport headers, echoes and handshakes.
    internal void Publish(long tick, ulong hash, byte[] frame)
    {
        lock (gate)
        {
            Check();
            if (draining || tick < 0 || tick != last + 1 || frame == null || frame.Length < 26 ||
                frame.Length > (tick == 0 ? NativePacket.MaxStartBytes : NativePacket.MaxPacketBytes))
                throw new InvalidDataException("Invalid native fanout publication");
            foreach (var seat in seats)
                if (tick - seat.Observed > Window) throw new InvalidDataException("Fanout receipt window full");
            sent[tick % Window] = Stopwatch.GetTimestamp();
            hashes[tick % Window] = hash;
            for (int i = 0; i < peers.Length; i++)
            {
                int pending = (int)(tick - peers[i].VerifiedTick);
                seats[i].MaxPending = Math.Max(seats[i].MaxPending, pending);
                peers[i].Publish(tick, hash, frame);
            }
            last = tick;
            bytes += (long)frame.Length * peers.Length;
            Monitor.Pulse(gate);
        }
    }

    // Delay each ACK independently after its socket reader has decoded the
    // packet. Successive frames overlap even when the RTT exceeds one tick.
    // The wire API exposes asynchronous counters, so when a socket is busy
    // observe it at 1 ms intervals, sleeping until the next due ACK otherwise.
    int Pump(Receiver seat, AuthorityWire.Peer peer)
    {
        long verified = peer.VerifiedTick;
        long now = Stopwatch.GetTimestamp();
        if (verified > seat.Submitted) throw new InvalidDataException("Unexpected native receipt");
        while (seat.Observed < verified)
        {
            long elapsed = now - sent[++seat.Observed % Window];
            latencies.Add(elapsed * 1000000 / Stopwatch.Frequency);
        }
        if (seat.Observed == last) return Timeout.Infinite;
        if (now - sent[(seat.Observed + 1) % Window] > TimeoutMs * Stopwatch.Frequency / 1000)
            throw new TimeoutException("Native fanout receipt timed out");
        long decoded = seat.Submitted + seat.Link.Buffered;
        if (decoded > last) throw new InvalidDataException("Unexpected native frame");
        while (seat.Decoded < decoded) seat.Due[++seat.Decoded % Window] = now + delay;
        while (seat.Submitted < seat.Decoded)
        {
            long next = seat.Submitted + 1;
            long wait = seat.Due[next % Window] - now;
            if (wait > 0)
            {
                if (seat.Observed == seat.Submitted && seat.Decoded == last)
                    return (int)((wait * 1000 + Stopwatch.Frequency - 1) / Stopwatch.Frequency);
                break;
            }
            if (!seat.Link.TryReceive(out long tick, out ulong hash, out _, out var payload) ||
                tick != next || hash != hashes[next % Window] || payload == null || !seat.Link.Ack(tick, hash))
                throw new InvalidDataException($"Native fanout verification failed at tick {next}");
            seat.Submitted = next;
        }
        return 1;
    }

    void Run()
    {
        lock (gate)
        {
            try
            {
                while (!stopped)
                {
                    Check();
                    int wait = Timeout.Infinite;
                    for (int i = 0; i < peers.Length; i++)
                    {
                        int next = Pump(seats[i], peers[i]);
                        if (next >= 0 && (wait < 0 || next < wait)) wait = next;
                    }
                    if (wait < 0 && draining) break;
                    Monitor.Wait(gate, wait);
                }
            }
            catch (Exception e) { failure = e; }
            finally { Monitor.PulseAll(gate); }
        }
    }

    internal string Summary { get; private set; }

    internal void Finish()
    {
        lock (gate)
        {
            Check();
            if (finished) return;
            if (draining || last < 0) throw new InvalidDataException("Invalid native fanout end");
            draining = true;
            Monitor.PulseAll(gate);
            var watch = Stopwatch.StartNew();
            long ticks = last + 1;
            void Wait(int ms)
            {
                if (watch.ElapsedMilliseconds >= TimeoutMs)
                    throw new TimeoutException("Native fanout final acknowledgement timed out");
                Monitor.Wait(gate, ms);
                Check();
            }
            while (latencies.Count != ticks * seats.Length) Wait(50);
            foreach (var peer in peers) peer.Finish(ticks);
            for (int i = 0; i < peers.Length; i++)
            {
                var link = seats[i].Link;
                while (!peers[i].FinishReceived || !link.FinalAckSent) Wait(1);
                if (peers[i].VerifiedTick != last || link.EndedAt != ticks || link.Buffered != 0)
                    throw new InvalidDataException("Incomplete native fanout receipt");
            }
            latencies.Sort();
            long p95 = latencies[(int)((95L * latencies.Count - 1) / 100)];
            string pending = string.Join(",", Array.ConvertAll(seats, s => s.MaxPending.ToString(CultureInfo.InvariantCulture)));
            Summary = FormattableString.Invariant($"seats={seats.Length} rttMs={rttMs} ticks={ticks} bytes={bytes} acks={latencies.Count} p95Us={p95} maxUs={latencies[latencies.Count - 1]} maxPending={pending}");
            finished = true;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (stopped) return;
            stopped = true;
            Monitor.PulseAll(gate);
        }
        foreach (var seat in seats) seat?.Link.Dispose();
        foreach (var peer in peers) peer?.Dispose();
        if (scheduler?.IsAlive == true) scheduler.Join(TimeoutMs);
    }
}
