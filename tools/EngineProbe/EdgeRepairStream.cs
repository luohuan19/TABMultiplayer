using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace TABMP.MP;

// The primary is the original full-duplex TLS stream. An independent TLS
// connection to the same pinned relay can fill holes in its downstream bytes.
// Only contiguous bytes reach the game, including its reconnect byte counter.
// All seat writes, final ACKs and close semantics belong to the primary.
internal sealed class EdgeRepairStream : Stream
{
    const int MaxCopy = 96 * 1024;
    const int GraceMs = 24;
    readonly Stream primary;
    readonly TcpClient companion = new TcpClient(AddressFamily.InterNetwork);
    readonly Action<string> report;
    readonly byte[] ring = new byte[512 * 1024];
    long consumed, received, primaryReceived, copied, notices;
    int timeout;
    bool closed, ended;
    Exception error;

    internal static EdgeRepairStream Open(Stream primary, IPAddress address, PublicRoom edge,
                                          byte[] grant, Action<string> report)
    {
        if (edge?.Overlay == null || !(edge.Address.Equals(address) || edge.Overlay.Equals(address)))
            throw new IOException("Unexpected repair endpoint");
        return new EdgeRepairStream(primary, socket =>
        {
            var watch = Stopwatch.StartNew();
            RoomProbe.WaitFor(socket.ConnectAsync(address, edge.Port), 1600, "分发补传连接超时");
            socket.NoDelay = true;
            return edge.Protect(socket.GetStream(), RoomProbe.Remaining(watch, 4500), attach: grant);
        }, report);
    }

    internal EdgeRepairStream(Stream main, Func<TcpClient, Stream> open, Action<string> report = null)
    {
        primary = main;
        this.report = report;
        timeout = main.ReadTimeout;
        // The single consumer below enforces the room's changing deadlines.
        // NetworkStream.ReadTimeout cannot shorten a read already in flight.
        main.ReadTimeout = Timeout.Infinite;
        try
        {
            new Thread(Pump) { IsBackground = true, Name = "TABMP edge receive" }.Start();
            new Thread(() => Repair(open)) { IsBackground = true, Name = "TABMP edge repair" }.Start();
        }
        catch { Dispose(); throw; }
    }

    internal long RepairedBytes => Interlocked.Read(ref copied);

    void Pump()
    {
        var buffer = new byte[32768];
        long position = 0;
        Exception failure = null;
        try
        {
            while (true)
            {
                int count = primary.Read(buffer, 0, buffer.Length);
                if (count == 0 || !Append(position, buffer, count, false)) break;
                position += count;
            }
        }
        // Exceptions on a dedicated .NET Framework thread would terminate
        // the game. Surface them to the normal seat recovery reader instead.
        catch (Exception ex) { failure = ex; }
        finally
        {
            lock (ring)
            {
                error = failure;
                ended = true;
                Monitor.PulseAll(ring);
            }
            companion.Close();
        }
    }

    void Note(string message)
    {
        // Diagnostics can close before a background reader finishes.
        try { report?.Invoke(message); }
        catch (Exception) { }
    }

    bool Append(long start, byte[] buffer, int count, bool repair)
    {
        lock (ring)
        {
            if (!repair) primaryReceived = start + count;
            while (!closed && !ended)
            {
                if (start > received) throw new InvalidDataException("Noncontiguous edge data");
                // Re-evaluate after every wait. A delayed primary read can
                // be entirely stale, or can straddle the end of a copy.
                if (received - start >= count) return true;
                int skip = (int)(received - start), size = count - skip;
                if (received - consumed + size > ring.Length)
                {
                    // A local backlog cannot benefit from extra network data.
                    if (repair) return false;
                    Monitor.Wait(ring);
                    continue;
                }
                int at = (int)(received % ring.Length), n = Math.Min(size, ring.Length - at);
                Buffer.BlockCopy(buffer, skip, ring, at, n);
                if (n < size) Buffer.BlockCopy(buffer, skip + n, ring, 0, size - n);
                received += size;
                if (repair) Interlocked.Add(ref copied, size);
                Monitor.PulseAll(ring);
                return true;
            }
            return false;
        }
    }

    static void Exact(Stream input, byte[] buffer, int length)
    {
        for (int i = 0; i < length;)
        {
            int n = input.Read(buffer, i, length - i);
            if (n <= 0) throw new EndOfStreamException();
            i += n;
        }
    }

    void Repair(Func<TcpClient, Stream> open)
    {
        string result = "closed";
        try
        {
            using var path = open(companion);
            path.ReadTimeout = 640000;
            path.WriteTimeout = 5000;
            var header = new byte[12];
            var buffer = new byte[MaxCopy];
            var reply = new byte[8];
            long cursor = 0;
            Note("EDGE REPAIR ready");
            while (true)
            {
                Exact(path, header, header.Length);
                long end = BitConverter.ToInt64(header, 0);
                int size = BitConverter.ToInt32(header, 8);
                // Match RepairWindow.PRIVATE_PREFIX. Only the primary can deliver the admission bytes.
                if (size < 0 || size > MaxCopy || end < cursor || (size != 0 && (cursor < 1024 || end - cursor != size)))
                    throw new InvalidDataException("Invalid edge repair offset");
                if (size != 0)
                {
                    Exact(path, buffer, size);
                    if (!Append(cursor, buffer, size, true)) break;
                }
                bool follow;
                lock (ring)
                {
                    // A notice can overtake an intact primary by a few ms.
                    // Only the companion waits. The renderer and game reader
                    // continue to consume the primary without added latency.
                    if (received < end && !closed && !ended)
                    {
                        var watch = Stopwatch.StartNew();
                        while (received < end && !closed && !ended)
                        {
                            int left = GraceMs - (int)watch.ElapsedMilliseconds;
                            if (left <= 0) break;
                            Monitor.Wait(ring, left);
                        }
                    }
                    if (closed || ended) break;
                    cursor = Math.Min(received, end);
                    follow = size > 0 && primaryReceived < end;
                }
                for (int i = 0; i < reply.Length; ++i) reply[i] = (byte)(cursor >> (8 * i));
                // Avoid a second notice and round trip on each batch while
                // the original connection is still stuck behind a hole.
                if (follow) reply[7] |= 0x80;
                path.Write(reply, 0, reply.Length);
                if (++notices == 1 || notices % 100 == 0)
                    Note($"EDGE REPAIR notices={notices} recoveredBytes={RepairedBytes}");
            }
        }
        // This lane is optional. Closing a .NET Framework TcpClient while
        // ConnectAsync completes can also raise non-I/O exceptions.
        catch (Exception e) { result = e.GetType().Name; }
        finally
        {
            companion.Close();
            Note($"EDGE REPAIR ended={result} notices={notices} recoveredBytes={RepairedBytes}");
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (buffer == null) throw new ArgumentNullException(nameof(buffer));
        if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException();
        if (count == 0) return 0;
        lock (ring)
        {
            if (received == consumed && !ended && !closed)
            {
                var watch = Stopwatch.StartNew();
                while (received == consumed && !ended && !closed)
                {
                    long left = timeout - watch.ElapsedMilliseconds;
                    if (timeout > 0 && left <= 0) throw new IOException("分发数据接收超时");
                    Monitor.Wait(ring, timeout > 0 ? (int)left : Timeout.Infinite);
                }
            }
            if (closed) throw new ObjectDisposedException(nameof(EdgeRepairStream));
            if (received == consumed)
            {
                if (error != null) throw new IOException("分发连接中断", error);
                return 0;
            }
            int size = Math.Min(count, (int)(received - consumed)), at = (int)(consumed % ring.Length);
            int n = Math.Min(size, ring.Length - at);
            Buffer.BlockCopy(ring, at, buffer, offset, n);
            if (n < size) Buffer.BlockCopy(ring, 0, buffer, offset + n, size - n);
            consumed += size;
            Monitor.PulseAll(ring);
            return size;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (ring) { if (closed) return; closed = true; Monitor.PulseAll(ring); }
            companion.Close();
            primary.Dispose();
        }
        base.Dispose(disposing);
    }

    public override int ReadTimeout { get => timeout; set => timeout = value; }
    public override int WriteTimeout { get => primary.WriteTimeout; set => primary.WriteTimeout = value; }
    public override void Write(byte[] data, int offset, int count) => primary.Write(data, offset, count);
    public override void Flush() => primary.Flush();
    public override bool CanTimeout => true;
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Length => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
