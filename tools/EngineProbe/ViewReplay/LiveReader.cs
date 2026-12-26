using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TABMP.MP;

// One isolated, read-only benchmark seat. A view ACK confirms the decoded
// position stream only. It never participates in the game's lockstep.
internal static class LiveReader
{
    internal static int Run(string[] args)
    {
        int delayMs = 0;
        if (args.Length is not (5 or 6) ||
            !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out int seat) ||
            seat < 1 || seat > 6 ||
            !int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out int ticks) ||
            ticks < 1 || ticks > 100000 ||
            args[4] is not ("clean" or "stall" or "drop" or "corrupt" or "disconnect") ||
            (args.Length == 6 && (args[4] != "clean" ||
                !int.TryParse(args[5], NumberStyles.None, CultureInfo.InvariantCulture, out delayMs) ||
                delayMs < 1 || delayMs > 160)))
        {
            Console.Error.WriteLine("Usage: ViewReplay --live <workDir> <seat:1..6> <ticks:1..100000> <clean [delayMs:1..160]|stall|drop|corrupt|disconnect>");
            return 2;
        }
        try
        {
            Receive(args[1], seat, ticks, args[4], delayMs);
            return 0;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or OperationCanceledException or SocketException or TimeoutException)
        {
            Console.Error.WriteLine($"Live view seat {seat} failed: {e.Message}");
            return 1;
        }
    }

    static (int Port, byte[] Token) WaitForEndpoint(string work, int seat)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < 240)
        {
            string path = Directory.EnumerateDirectories(work, "replay-*")
                .Select(dir => Path.Combine(dir, $"view-{seat}.ready")).Where(File.Exists).SingleOrDefault();
            if (path != null)
            {
                string[] fields = File.ReadAllText(path).Trim().Split(' ');
                if (fields.Length != 2 ||
                    !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
                    port < 1 || port > 65535 || fields[1].Length != 32 || !Guid.TryParseExact(fields[1], "N", out _))
                    throw new InvalidDataException("Invalid live view endpoint");
                return (port, Encoding.ASCII.GetBytes(fields[1]));
            }
            Thread.Sleep(50);
        }
        throw new TimeoutException("Timed out waiting for the live view endpoint");
    }

    static byte[] ReadPacket(NetworkStream stream)
    {
        Span<byte> prefix = stackalloc byte[4];
        stream.ReadExactly(prefix);
        int size = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (size < 40 || size > ViewDelta.MaxBytes) throw new InvalidDataException("Invalid live view packet size");
        var packet = new byte[size];
        stream.ReadExactly(packet);
        return packet;
    }

    static void Reply(NetworkStream stream, long tick, ulong hash)
    {
        Span<byte> ack = stackalloc byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(ack, tick);
        BinaryPrimitives.WriteUInt64LittleEndian(ack[8..], hash);
        stream.Write(ack);
    }

    // Each ACK becomes due relative to receipt. Waiting on the reader thread
    // or sleeping for a full delay per write would serialize the six in flight.
    sealed class DelayedReplies : IDisposable
    {
        readonly BlockingCollection<(long Due, long Tick, ulong Hash)> pending = new(6);
        readonly Task writer;
        readonly int delay;

        internal DelayedReplies(NetworkStream stream, int delayMs)
        {
            delay = delayMs;
            writer = Task.Run(() =>
            {
                try
                {
                    foreach (var ack in pending.GetConsumingEnumerable())
                    {
                        long wait = ack.Due - Environment.TickCount64;
                        if (wait > 0) Thread.Sleep((int)wait);
                        Reply(stream, ack.Tick, ack.Hash);
                    }
                }
                catch
                {
                    stream.Dispose(); // Wake a reader waiting for another frame.
                    throw;
                }
            });
        }

        internal void Enqueue(long tick, ulong hash)
        {
            if (!pending.TryAdd((Environment.TickCount64 + delay, tick, hash)))
                throw new InvalidDataException("Exceeded live view ACK window");
        }

        public void Dispose()
        {
            pending.CompleteAdding();
            try { writer.GetAwaiter().GetResult(); }
            finally { pending.Dispose(); }
        }
    }

    static void CheckRejection(ViewDelta.Reader reader, byte[] packet)
    {
        long previous = reader.Tick;
        ulong hash = reader.EntityHash;
        packet[28] ^= 1; // First byte of the expected entity hash in TMV1.
        try { reader.Apply(packet); }
        catch (InvalidDataException) when (reader.Tick == previous && reader.EntityHash == hash) { return; }
        throw new InvalidDataException("Corrupt view was accepted");
    }

    static void Receive(string work, int seat, int ticks, string mode, int delayMs)
    {
        var (port, token) = WaitForEndpoint(work, seat);
        var reader = new ViewDelta.Reader();
        var poses = new ViewPoses();
        int frames = 0, keys = 0;
        long fault = -1, recovered = -1;
        while (reader.Tick < ticks - 1)
        {
            using var client = new TcpClient(AddressFamily.InterNetwork)
                { NoDelay = true, ReceiveTimeout = 30000, SendTimeout = 10000 };
            using (var deadline = new CancellationTokenSource(5000))
                client.ConnectAsync(IPAddress.Loopback, port, deadline.Token).AsTask().GetAwaiter().GetResult();
            using var stream = client.GetStream();
            stream.Write(token);
            using var delayed = delayMs > 0 ? new DelayedReplies(stream, delayMs) : null;
            while (reader.Tick < ticks - 1)
            {
                byte[] packet = ReadPacket(stream);
                long tick = BinaryPrimitives.ReadInt64LittleEndian(packet.AsSpan(4));
                bool recovering = fault >= 0 && recovered < 0;
                if (tick <= reader.Tick || tick >= ticks || (frames == 0 && tick != 0) ||
                    (recovering && tick <= fault))
                    throw new InvalidDataException("Unexpected live view tick");
                // After a reset, up to five already-sent deltas still rely on
                // the discarded baseline. The sender has retired their ACKs.
                if (recovering && mode != "disconnect" &&
                    BinaryPrimitives.ReadInt64LittleEndian(packet.AsSpan(12)) != -1) continue;
                if (mode != "clean" && fault < 0 && tick >= 60)
                {
                    fault = tick;
                    if (mode == "disconnect") break; // Reconnect with the same seat and retained decoder.
                    if (mode is "drop" or "corrupt")
                    {
                        if (mode == "corrupt") CheckRejection(reader, packet);
                        Reply(stream, -1, 0);
                        continue;
                    }
                }

                reader.Apply(packet);
                if ((frames == 0 || recovering) && !reader.IsKeyframe)
                    throw new InvalidDataException("Expected a complete live view");
                poses.Accept(reader);
                if (poses.Sample(0.5).Length != reader.Count)
                    throw new InvalidDataException("Incomplete live pose sample");
                if (recovering) recovered = tick;
                if (reader.IsKeyframe) keys++;
                frames++;
                if (mode == "stall" && tick == fault)
                {
                    Thread.Sleep(2000);
                    Reply(stream, -2, reader.EntityHash); // Applied, requesting a fresh baseline.
                }
                else if (delayed != null) delayed.Enqueue(reader.Tick, reader.EntityHash);
                else Reply(stream, reader.Tick, reader.EntityHash);
            }
        }
        if (mode != "clean" && (fault < 0 || recovered <= fault))
            throw new InvalidDataException("Missing injected fault or recovery");
        string suffix = delayMs > 0 ? $" ackMs={delayMs}" : "";
        Console.WriteLine($"LIVE seat={seat} mode={mode} frames={frames} keys={keys} skipped={ticks-frames} fault={fault} recovered={recovered} final={reader.Tick} count={reader.Count} hash={reader.EntityHash:X16}{suffix}");
    }
}
