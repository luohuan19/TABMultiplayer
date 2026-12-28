using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace TABMP.MP;

// One logical stream for a live game process. The sole reader owns recovery.
// Keep the packet parsers, input IDs and verified-tick queues intact even when
// the old transport ended halfway through a command or acknowledgement.
internal sealed class ResumeStream : Stream
{
    // 180 unverified frames, up to six full HUD orders per frame, plus
    // control messages. History is allocated only for actively used seats.
    internal const int Capacity = 2 * 1024 * 1024;
    readonly int graceMs;
    readonly byte[] history;
    readonly PacketHistory packets;
    readonly int receiveCapacity;
    readonly object sending = new object();
    readonly object handoff = new object();
    readonly Func<int, Stream> dial;
    readonly CancellationTokenSource closing = new CancellationTokenSource();
    bool Closed => closing.IsCancellationRequested;
    Stream current, candidate;
    byte[] tail;
    int tailIndex, restored;
    long written, consumed;
    volatile bool recovering, terminalSent;
    bool writingTerminal;
    int timeout;

    // The authority queues the same immutable frame to every active seat.
    // Retain references until acknowledged instead of making a 16 MiB copy
    // per seat. Byte offsets still allow a cut anywhere in the first frame.
    sealed class PacketHistory
    {
        const int Entries = AuthorityWire.NativeWindow * 2 + AuthorityWire.NativeVoteWindow + AuthorityWire.EchoWindow;
        readonly Queue<(byte[] Data, long End, long Through)> records = new(Entries);
        internal long Floor, Retired = -1;
        long through;

        internal void Remember(byte[] packet, long end, long tick)
        {
            long retired = Interlocked.Read(ref Retired);
            while (records.Count != 0 && (records.Peek().Through <= retired ||
                   records.Count == Entries || end - Floor > NativePacket.HistoryBytes))
                Floor = records.Dequeue().End;
            // A control record following K may still be unread at ACK K.
            if (tick >= 0) through = tick;
            records.Enqueue((packet, end, through));
            if (tick >= 0) through++;
        }

        internal void Replay(Stream stream, long seen)
        {
            foreach (var packet in records)
            {
                if (packet.End <= seen) continue;
                int n = (int)Math.Min(packet.Data.Length, packet.End - seen);
                stream.Write(packet.Data, packet.Data.Length - n, n);
            }
        }

        internal void Clear() => records.Clear();
    }

    internal ResumeStream(Stream initial, Func<int, Stream> dial = null, bool native = false,
                          bool sharedPackets = false, int graceMs = RoomProbe.RecoveryGraceMs)
    {
        if (graceMs <= 0 || graceMs > RoomProbe.RecoveryGraceMs)
            throw new ArgumentOutOfRangeException(nameof(graceMs));
        this.graceMs = graceMs;
        // Only the authority sends state payloads. A seat keeps the original
        // command/ACK ring even when receiving the larger downstream history.
        if (sharedPackets && native && dial == null) packets = new PacketHistory();
        else history = new byte[native && dial == null ? NativePacket.HistoryBytes : Capacity];
        receiveCapacity = native && dial != null ? NativePacket.HistoryBytes : Capacity;
        current = initial;
        this.dial = dial;
        timeout = initial.ReadTimeout;
    }

    internal bool Recovering => recovering;
    internal int Restored => Volatile.Read(ref restored);
    internal event Action RecoveryCompleted;

    // Called only after a fresh room handshake with the process-only key.
    // Closing the previous socket also wakes a reader on a half-open link.
    internal bool Offer(Stream replacement)
    {
        lock (handoff)
        {
            if (Closed || candidate != null || dial != null) return false;
            candidate = replacement;
            Monitor.PulseAll(handoff);
            current.Dispose();
            return true;
        }
    }

    Stream Next(int remaining)
    {
        if (dial != null) return dial(Math.Min(remaining, 3000));
        lock (handoff)
        {
            if (candidate == null && !Closed) Monitor.Wait(handoff, remaining);
            Stream next = candidate;
            candidate = null;
            return next ?? throw new TimeoutException("Seat recovery expired");
        }
    }

    static bool Interrupted(Exception ex) =>
        ex is IOException || ex is SocketException || ex is ObjectDisposedException || ex is TimeoutException;

    internal void Retire(long tick)
    {
        if (packets != null) Interlocked.Exchange(ref packets.Retired, tick);
    }

    internal void WritePacket(byte[] packet, long tick) => Send(packet, 0, packet.Length, tick);

    // The last ACK (or explicit FinishReply) is the final client write.
    // Do not mistake the authority closing its socket immediately afterwards
    // for another fault. The seat still marks FinalAckSent only on return.
    internal void WriteTerminal(byte[] buffer, int count) => Send(buffer, 0, count, -1, true);

    public override void Write(byte[] buffer, int offset, int count)
    {
        // Stream.Write callers may reuse the buffer immediately.
        if (packets != null)
        {
            if (count < 0 || count > NativePacket.MaxStartBytes) throw new InvalidDataException("Invalid packet");
            var copy = new byte[count];
            Buffer.BlockCopy(buffer, offset, copy, 0, count);
            Send(copy, 0, count, -1);
        }
        else Send(buffer, offset, count, -1);
    }

    void Send(byte[] buffer, int offset, int count, long tick, bool terminal = false)
    {
        if (count == 0) return;
        if (count < 0 || count > (history?.Length ?? NativePacket.MaxStartBytes))
            throw new InvalidDataException("Room write outside history window");
        lock (sending)
        {
            if (Closed) throw new ObjectDisposedException(nameof(ResumeStream));
            if (packets != null) packets.Remember(buffer, written + count, tick);
            else
            {
                int index = (int)(written % history.Length), n = Math.Min(count, history.Length - index);
                Buffer.BlockCopy(buffer, offset, history, index, n);
                if (n != count) Buffer.BlockCopy(buffer, offset + n, history, 0, count - n);
            }
            written += count;
            if (terminal) writingTerminal = true;
            try
            {
                current.Write(buffer, offset, count);
                if (terminal) terminalSent = true;
            }
            catch (Exception ex) when (Interrupted(ex) && !Closed)
            {
                // The peer may have received a prefix of this write. Its
                // consumed offset, never our TCP write status, decides replay.
                var failed = current;
                failed.Dispose();
                while (failed == current && !Closed)
                    if (!Monitor.Wait(sending, graceMs + 5000)) throw new IOException("Room write recovery expired");
                if (Closed) throw new IOException("Seat closed during recovery");
            }
        }
    }

    // The authority sends nothing after its last frame. The renderer can
    // still have many buffered frames to consume before acknowledging it.
    // Keep the same sole reader responsible for recovery until the last
    // client write. No acknowledgements or liveness traffic originate here.
    internal void Drain()
    {
        if (dial == null) throw new InvalidOperationException("Expected a seat stream");
        var watch = Stopwatch.StartNew();
        byte[] probe = new byte[1];
        const int deadline = 95000; // The authority bounds its entire drain at 90 s.
        while (!Closed && !terminalSent)
        {
            int remaining = deadline - (int)watch.ElapsedMilliseconds;
            if (remaining <= 0) throw new TimeoutException("Final acknowledgement timeout");
            if (tail != null) throw new InvalidDataException("Unexpected data after room end");
            int count = 0;
            try
            {
                current.ReadTimeout = remaining;
                count = current.Read(probe, 0, 1);
            }
            catch (Exception ex) when (Interrupted(ex)) { }
            if (count != 0) throw new InvalidDataException("Unexpected data after room end");
            // A successful write can overlap the peer's closing FIN. A
            // failed writer releases this lock while waiting for recovery.
            lock (sending)
                if (Closed || terminalSent) return;
            remaining = deadline - (int)watch.ElapsedMilliseconds;
            if (remaining <= 0) throw new TimeoutException("Final acknowledgement timeout");
            Restore(Math.Min(remaining, graceMs));
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count == 0) return 0;
        while (!Closed)
        {
            if (tail != null)
            {
                int n = Math.Min(count, tail.Length - tailIndex);
                Buffer.BlockCopy(tail, tailIndex, buffer, offset, n);
                tailIndex += n;
                if (tailIndex == tail.Length) tail = null;
                consumed += n;
                return n;
            }
            try
            {
                int n = current.Read(buffer, offset, count);
                if (n > 0) { consumed += n; return n; }
            }
            catch (Exception ex) when (Interrupted(ex) && !Closed) { }
            if (Closed) break;
            Restore(graceMs);
        }
        return 0;
    }

    static void CancelExchange(object state)
    {
        // A timer callback must not throw on a background thread.
        try { ((Stream)state).Dispose(); }
        catch (Exception) { }
    }

    void Restore(int budget)
    {
        recovering = true;
        var watch = Stopwatch.StartNew();
        // Socket timeouts apply to individual reads and writes. A trickle
        // must not keep the whole replay alive or indefinitely own sending.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        deadline.CancelAfter(budget);
        current.Dispose();
        while (!deadline.IsCancellationRequested)
        {
            Stream next = null;
            try
            {
                int remaining = budget - (int)watch.ElapsedMilliseconds;
                if (remaining <= 0) break;
                next = Next(remaining);
                remaining = budget - (int)watch.ElapsedMilliseconds;
                if (remaining <= 0 || !Monitor.TryEnter(sending, remaining)) break;
                try
                {
                    // Next has already removed this socket from candidate.
                    // Register it while neither current nor candidate owns it.
                    using var cancel = deadline.Token.Register(CancelExchange, next);
                    if (deadline.IsCancellationRequested) break;
                    next.ReadTimeout = next.WriteTimeout = Math.Min(remaining, 3000);
                    var writer = new BinaryWriter(next);
                    var reader = new BinaryReader(next);
                    writer.Write(consumed);
                    writer.Write(written);
                    long seen = reader.ReadInt64(), sent = reader.ReadInt64();
                    if (seen < (packets?.Floor ?? Math.Max(0L, written - history.Length)) || seen > written ||
                        sent < consumed || sent - consumed > receiveCapacity)
                        throw new InvalidDataException("Seat recovery window exceeded");

                    // Opposite send order allows both sides to owe more than
                    // one socket buffer. No application cursor changes until
                    // the whole exchange succeeds.
                    void Replay()
                    {
                        if (packets != null) { packets.Replay(next, seen); return; }
                        int start = (int)(seen % history.Length), count = (int)(written - seen);
                        int n = Math.Min(count, history.Length - start);
                        if (n != 0) next.Write(history, start, n);
                        if (n != count) next.Write(history, 0, count - n);
                    }
                    if (dial != null) Replay();
                    int missing = (int)(sent - consumed);
                    byte[] pending = reader.ReadBytes(missing);
                    if (pending.Length != missing) throw new EndOfStreamException();
                    if (dial == null) Replay();
                    next.ReadTimeout = timeout;
                    next.WriteTimeout = 10000;
                    // Detach before publishing. A late timer must never
                    // dispose the transport of a successful recovery.
                    cancel.Dispose();
                    lock (handoff)
                    {
                        if (Closed || deadline.IsCancellationRequested || watch.ElapsedMilliseconds >= budget)
                            break;
                        tail = missing > 0 ? pending : null;
                        tailIndex = 0;
                        current = next;
                        next = null;
                    }
                    Interlocked.Increment(ref restored);
                    recovering = false;
                    // Replay already covered the complete pending write,
                    // even if the writer has not yet woken up to return.
                    if (writingTerminal) terminalSent = true;
                    Monitor.PulseAll(sending);
                }
                finally { Monitor.Exit(sending); }
            }
            catch (Exception ex) when (Interrupted(ex) && !Closed)
            {
                if (dial != null) deadline.Token.WaitHandle.WaitOne(200);
                continue;
            }
            finally { next?.Dispose(); }
            // The active stream and both cursors are committed. Notify the
            // reader outside the write lock and the transport retry handler.
            RecoveryCompleted?.Invoke();
            return;
        }
        throw new IOException("连接恢复超时，未跳过任何校验帧。");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !Closed)
        {
            closing.Cancel();
            lock (handoff)
            {
                candidate?.Dispose();
                candidate = null;
                current.Dispose();
                Monitor.PulseAll(handoff);
            }
            lock (sending)
            {
                // Failed native peers remain as lightweight tombstones for
                // validation of the next process. Drop all packet ownership.
                packets?.Clear();
                Monitor.PulseAll(sending);
            }
        }
        base.Dispose(disposing);
    }

    public override int ReadTimeout { get => timeout; set { timeout = value; current.ReadTimeout = value; } }
    public override bool CanTimeout => true;
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Length => throw new NotSupportedException();
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
