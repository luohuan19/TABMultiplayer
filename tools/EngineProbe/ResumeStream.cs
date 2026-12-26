using System;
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
    const int GraceMs = 12000;
    readonly byte[] history = new byte[Capacity];
    readonly object sending = new object();
    readonly object handoff = new object();
    readonly Func<int, Stream> dial;
    readonly ManualResetEventSlim closed = new ManualResetEventSlim();
    Stream current, candidate;
    byte[] tail;
    int tailIndex, restored;
    long written, consumed;
    volatile bool recovering;
    int timeout;

    internal ResumeStream(Stream initial, Func<int, Stream> dial = null)
    {
        current = initial;
        this.dial = dial;
        timeout = initial.ReadTimeout;
    }

    internal bool Recovering => recovering;
    internal int Restored => Volatile.Read(ref restored);

    // Called only after a fresh room handshake with the process-only key.
    // Closing the previous socket also wakes a reader on a half-open link.
    internal bool Offer(Stream replacement)
    {
        lock (handoff)
        {
            if (closed.IsSet || candidate != null || dial != null) return false;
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
            if (candidate == null && !closed.IsSet) Monitor.Wait(handoff, remaining);
            Stream next = candidate;
            candidate = null;
            return next ?? throw new TimeoutException("Seat recovery expired");
        }
    }

    static bool Interrupted(Exception ex) =>
        ex is IOException || ex is SocketException || ex is ObjectDisposedException || ex is TimeoutException;

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (count == 0) return;
        if (count < 0 || count > Capacity) throw new InvalidDataException("Room write outside history window");
        lock (sending)
        {
            if (closed.IsSet) throw new ObjectDisposedException(nameof(ResumeStream));
            int index = (int)(written % Capacity), n = Math.Min(count, Capacity - index);
            Buffer.BlockCopy(buffer, offset, history, index, n);
            if (n != count) Buffer.BlockCopy(buffer, offset + n, history, 0, count - n);
            written += count;
            try { current.Write(buffer, offset, count); }
            catch (Exception ex) when (Interrupted(ex) && !closed.IsSet)
            {
                // The peer may have received a prefix of this write. Its
                // consumed offset, never our TCP write status, decides replay.
                var failed = current;
                failed.Dispose();
                while (failed == current && !closed.IsSet)
                    if (!Monitor.Wait(sending, GraceMs + 5000)) throw new IOException("Room write recovery expired");
                if (closed.IsSet) throw new IOException("Seat closed during recovery");
            }
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count == 0) return 0;
        while (!closed.IsSet)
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
            catch (Exception ex) when (Interrupted(ex) && !closed.IsSet) { }
            if (closed.IsSet) break;
            Restore();
        }
        return 0;
    }

    void Restore()
    {
        recovering = true;
        var watch = Stopwatch.StartNew();
        current.Dispose();
        while (!closed.IsSet && watch.ElapsedMilliseconds < GraceMs)
        {
            Stream next = null;
            try
            {
                next = Next(GraceMs - (int)watch.ElapsedMilliseconds);
                lock (sending)
                {
                    next.ReadTimeout = next.WriteTimeout = 3000;
                    var writer = new BinaryWriter(next);
                    var reader = new BinaryReader(next);
                    writer.Write(consumed);
                    writer.Write(written);
                    long seen = reader.ReadInt64(), sent = reader.ReadInt64();
                    if (seen < Math.Max(0L, written - Capacity) || seen > written ||
                        sent < consumed || sent - consumed > Capacity)
                        throw new InvalidDataException("Seat recovery window exceeded");

                    // Opposite send order allows both sides to owe more than
                    // one socket buffer. No application cursor changes until
                    // the whole exchange succeeds.
                    void Replay()
                    {
                        int start = (int)(seen % Capacity), count = (int)(written - seen);
                        int n = Math.Min(count, Capacity - start);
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
                    lock (handoff)
                    {
                        if (closed.IsSet) throw new ObjectDisposedException(nameof(ResumeStream));
                        tail = missing > 0 ? pending : null;
                        tailIndex = 0;
                        current = next;
                        next = null;
                    }
                    Interlocked.Increment(ref restored);
                    recovering = false;
                    Monitor.PulseAll(sending);
                    return;
                }
            }
            catch (Exception ex) when (Interrupted(ex) && !closed.IsSet)
            {
                if (dial != null) closed.Wait(200);
            }
            finally { next?.Dispose(); }
        }
        throw new IOException("连接恢复超时，未跳过任何校验帧。");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !closed.IsSet)
        {
            closed.Set();
            lock (handoff)
            {
                candidate?.Dispose();
                candidate = null;
                current.Dispose();
                Monitor.PulseAll(handoff);
            }
            lock (sending) Monitor.PulseAll(sending);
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
