using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Row = TABMP.Sim.Checksum.Row;
using Snapshot = TABMP.Sim.Checksum.Snapshot;

namespace TABMP.MP;

// Test-only side channel, local to the benchmark. No gameplay acknowledgments,
// save data, input or production sockets travel over this connection.
internal sealed class ViewLive : IDisposable
{
    readonly string directory;
    readonly Seat[] seats;
    readonly int window;
    readonly object gate = new object();
    readonly Queue<Snapshot> pending = new Queue<Snapshot>(3);
    readonly Stack<Row[]> free = new Stack<Row[]>();
    readonly Thread encoder;
    Frozen latest;
    long published = -1;
    bool finishing, drained;
    volatile bool stopped;
    Exception error;

    // The encoder owns the most recent frame. Readers borrow it briefly to
    // build a recovery key, releasing it BEFORE a potentially blocking send.
    sealed class Frozen
    {
        internal readonly Snapshot State;
        internal readonly Lazy<Packet> Key;
        internal int Users = 1; // under gate
        internal Frozen(Snapshot state)
        {
            State = state;
            Key = new Lazy<Packet>(() => new Packet(null, state));
        }
    }

    sealed class Packet
    {
        internal readonly byte[] Data;
        internal readonly long Tick;
        internal readonly ulong Hash;
        internal readonly int Count;
        internal readonly bool Key;
        internal Packet(Snapshot previous, Snapshot state)
        {
            Tick = state.Tick;
            Count = state.Count;
            Hash = state.EntityHash;
            Key = previous == null;
            Data = ViewDelta.Encode(previous, state);
        }
    }

    internal ViewLive(string directory, int players, int window = 1)
    {
        if (players < 1 || players > 6) throw new ArgumentOutOfRangeException(nameof(players));
        if (window < 1 || window > 6) throw new ArgumentOutOfRangeException(nameof(window));
        this.window = window;
        this.directory = directory;
        seats = new Seat[players];
        for (int i = 0; i < players; i++) seats[i] = new Seat(this, i + 1);
        encoder = Worker(Encode, "View encoder");
    }

    Thread Worker(Action action, string name, Seat seat = null) => new Thread(() =>
    {
        try { action(); }
        catch (Exception ex)
        {
            lock (gate)
            {
                // A rejected ACK or an expired seat cannot cancel the world
                // or other readers. Report it after their final drain.
                if (seat != null) seat.Failure = ex;
                else if (!stopped && error == null) error = ex;
                Monitor.PulseAll(gate);
            }
        }
    }) { Name = name, IsBackground = true };

    internal void Start()
    {
        foreach (var seat in seats) seat.Listen();
        var clock = Stopwatch.StartNew();
        foreach (var seat in seats) seat.Connect(clock, 30000);
        foreach (var seat in seats) seat.Sender.Start();
        encoder.Start();
    }

    void Check()
    {
        if (error != null) throw new InvalidDataException("Live view validation failed: " + error.Message, error);
        if (stopped) throw new ObjectDisposedException(nameof(ViewLive));
    }

    // Single producer. Never wait for a peer, compression or disk. Copy only
    // the live prefix while the engine still owns this tick's snapshot.
    internal void Publish(Snapshot source)
    {
        if (source == null || source.Tick != published + 1 || source.Count < 0 ||
            source.Count > ViewDelta.MaxRows || source.Buf == null || source.Count > source.Buf.Length)
            throw new InvalidDataException("Incomplete live view boundary");
        Row[] rows;
        lock (gate)
        {
            Check();
            if (finishing) throw new InvalidOperationException("Live view has ended");
            rows = free.Count > 0 ? free.Pop() : null;
        }
        if (rows == null || rows.Length < source.Count)
            rows = new Row[Math.Min(ViewDelta.MaxRows, source.Count + 256)];
        Array.Copy(source.Buf, rows, source.Count);
        var copy = new Snapshot { Tick = source.Tick, Count = source.Count, Buf = rows, EntityHash = source.EntityHash };
        lock (gate)
        {
            // If even the shared encoder falls behind, retain the opening
            // state, skip obsolete pending rows and restart with a keyframe.
            if (pending.Count == 3)
            {
                var first = pending.Dequeue();
                while (pending.Count > 0) free.Push(pending.Dequeue().Buf);
                if (first.Tick == 0) pending.Enqueue(first);
                else free.Push(first.Buf);
            }
            pending.Enqueue(copy);
            published = copy.Tick;
            Monitor.PulseAll(gate);
        }
    }

    void Release(Frozen frame)
    {
        if (--frame.Users == 0) free.Push(frame.State.Buf);
    }

    void Encode()
    {
        for (;;)
        {
            Frozen frame;
            lock (gate)
            {
                while (!stopped && error == null && !finishing && pending.Count == 0) Monitor.Wait(gate);
                if (stopped || error != null) return;
                if (pending.Count == 0)
                {
                    drained = true;
                    Monitor.PulseAll(gate);
                    return;
                }
                frame = new Frozen(pending.Dequeue());
            }
            var packet = latest == null || latest.State.Tick + 1 != frame.State.Tick
                ? frame.Key.Value : new Packet(latest.State, frame.State);
            lock (gate)
            {
                if (latest != null) Release(latest);
                latest = frame;
                foreach (var seat in seats) seat.Offer(packet);
                Monitor.PulseAll(gate);
            }
        }
    }

    internal void Finish()
    {
        lock (gate)
        {
            Check();
            if (published < 0 || finishing) throw new InvalidOperationException("No live run in progress");
            finishing = true;
            Monitor.PulseAll(gate);
        }
        try
        {
            // Admission and drain are both outside the simulation timer.
            var clock = Stopwatch.StartNew();
            Wait(encoder, clock);
            foreach (var seat in seats) Wait(seat.Sender, clock);
            foreach (var seat in seats)
                if (seat.Failure != null)
                    throw new InvalidDataException("Live view seat failed: " + seat.Failure.Message, seat.Failure);
        }
        finally
        {
            // FinishReplay can exit the process without unwinding the caller.
            Dispose();
        }
        using var report = new StreamWriter(Path.Combine(directory, "view-live.csv"));
        report.WriteLine("seat,frames,keys,skipped,final,count,hash,bytes,max_queue,connections,nacks");
        foreach (var seat in seats) report.WriteLine(seat.Summary());
    }

    void Wait(Thread thread, Stopwatch clock)
    {
        while (!thread.Join(100))
        {
            lock (gate) Check();
            if (clock.ElapsedMilliseconds > 25000) throw new TimeoutException("Live view final ACK timeout");
        }
        lock (gate) Check();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (stopped) return;
            stopped = true;
            Monitor.PulseAll(gate);
        }
        foreach (var seat in seats) seat.Close();
        if (encoder.IsAlive) encoder.Join(1000);
        foreach (var seat in seats) if (seat.Sender.IsAlive) seat.Sender.Join(1000);
    }

    sealed class Seat
    {
        readonly ViewLive host;
        readonly int slot;
        readonly string path;
        readonly string token = Guid.NewGuid().ToString("N");
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly Queue<Packet> queue = new Queue<Packet>(2);
        internal readonly Thread Sender;
        internal Exception Failure;
        TcpClient socket;
        Packet opening, confirmed;
        bool refresh;
        long attempted = -1, bytes;
        int frames, keys, peak, connections, nacks;

        internal Seat(ViewLive host, int slot)
        {
            this.host = host;
            this.slot = slot;
            path = Path.Combine(host.directory, $"view-{slot}.ready");
            Sender = host.Worker(() =>
            {
                try { Send(); }
                finally { socket?.Close(); }
            }, $"View seat {slot}", this);
        }

        internal void Listen()
        {
            listener.Start(2);
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            File.WriteAllText(path + ".tmp", $"{port} {token}", Encoding.ASCII);
            File.Move(path + ".tmp", path);
        }

        internal void Connect(Stopwatch clock, int timeout)
        {
            while (!listener.Pending())
            {
                if (host.stopped || clock.ElapsedMilliseconds >= timeout)
                    throw new TimeoutException($"Missing live reader {slot}");
                Thread.Sleep(10);
            }
            var client = listener.AcceptTcpClient();
            lock (host.gate)
            {
                if (host.stopped) { client.Close(); return; }
                socket = client;
            }
            client.NoDelay = true;
            client.ReceiveTimeout = client.SendTimeout = 10000;
            using var input = new BinaryReader(client.GetStream(), Encoding.ASCII, true);
            if (Encoding.ASCII.GetString(input.ReadBytes(32)) != token)
                throw new InvalidDataException($"Wrong live reader {slot}");
            connections++;
        }

        internal void Close()
        {
            listener.Stop();
            socket?.Close();
            File.Delete(path);
            File.Delete(path + ".tmp");
        }

        void Reset()
        {
            queue.Clear();
            refresh = true;
        }

        // Under host.gate. Retain no more than two pending deltas. Once
        // behind, do no more work for this reader until it requests data.
        internal void Offer(Packet packet)
        {
            if (Failure != null) return;
            if (packet.Tick == 0) opening = packet;
            else if (refresh) return;
            else if (queue.Count == 2) { Reset(); return; }
            else queue.Enqueue(packet);
            peak = Math.Max(peak, Math.Max(1, queue.Count));
        }

        Packet Take(int inFlight)
        {
            Frozen frame;
            lock (host.gate)
            {
                for (;;)
                {
                    if (host.stopped || host.error != null) return null;
                    // A reset discards queued deltas. Drain any earlier ACKs
                    // before choosing the latest possible keyframe.
                    if (inFlight > 0 && (inFlight == host.window || refresh ||
                        (host.drained && queue.Count == 0))) return null;
                    if (opening != null)
                    {
                        var first = opening;
                        opening = null;
                        return first;
                    }
                    if (refresh && host.latest != null && host.latest.State.Tick > attempted)
                    {
                        frame = host.latest;
                        frame.Users++;
                        refresh = false;
                        break;
                    }
                    if (queue.Count > 0) return queue.Dequeue();
                    if (host.drained)
                    {
                        if (confirmed == null || confirmed.Tick != host.published)
                            throw new InvalidDataException($"Missing final view ACK for seat {slot}");
                        return null;
                    }
                    Monitor.Wait(host.gate);
                }
            }
            try { return frame.Key.Value; }
            finally { lock (host.gate) host.Release(frame); }
        }

        void Send()
        {
            var sent = new Queue<Packet>(host.window);
            while (!host.stopped)
            {
                try
                {
                    var stream = socket.GetStream();
                    using var output = new BinaryWriter(stream, Encoding.ASCII, true);
                    using var input = new BinaryReader(stream, Encoding.ASCII, true);
                    while (!host.stopped)
                    {
                        // Keep several frames in flight so a 40 ms round trip
                        // doesn't impose a 25 Hz ceiling on a 30 Hz feed.
                        var packet = sent.Count > 0 && stream.DataAvailable ? null : Take(sent.Count);
                        if (packet != null)
                        {
                            attempted = packet.Tick;
                            output.Write(packet.Data.Length);
                            output.Write(packet.Data);
                            bytes += packet.Data.Length + 4;
                            sent.Enqueue(packet);
                            continue;
                        }
                        if (sent.Count == 0) return;
                        var expected = sent.Dequeue();
                        long tick = input.ReadInt64();
                        ulong hash = input.ReadUInt64();
                        // -1 rejected a corrupt/missing delta. -2 applied it
                        // but asks for a reset after a local display stall.
                        bool reset = tick == -2 && confirmed != null && !expected.Key;
                        if (tick == -1 && hash == 0 && confirmed != null && !expected.Key)
                            nacks++;
                        else
                        {
                            if ((!reset && tick != expected.Tick) || hash != expected.Hash)
                                throw new InvalidDataException($"Wrong live ACK for seat {slot} at {expected.Tick}");
                            confirmed = expected;
                            frames++;
                            if (expected.Key) keys++;
                            if (!reset) continue;
                        }
                        // The peer will discard the rest of this chain. A
                        // subsequent full frame supersedes those packets.
                        sent.Clear();
                        attempted = expected.Tick;
                        lock (host.gate) Reset();
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is SocketException)
                {
                    if (host.stopped) return;
                    if (connections >= 2 || confirmed == null) throw;
                    socket.Close();
                    sent.Clear();
                    attempted = confirmed.Tick + 1;
                    lock (host.gate) Reset();
                    Connect(Stopwatch.StartNew(), 10000);
                }
            }
        }

        internal string Summary() => FormattableString.Invariant(
            $"{slot},{frames},{keys},{host.published + 1 - frames},{confirmed.Tick},{confirmed.Count},{confirmed.Hash:X16},{bytes},{peak},{connections},{nacks}");
    }
}
