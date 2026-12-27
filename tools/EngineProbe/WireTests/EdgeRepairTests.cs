using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using TABMP.MP;

static partial class Program
{
    static class EdgeRepairTests
    {
        static byte[] Pattern(int length)
        {
            var bytes = new byte[length];
            new Random(74056).NextBytes(bytes);
            return bytes;
        }

        static void Expect(Stream stream, byte[] expected, int start, int count)
        {
            var buffer = new byte[count + 2];
            buffer[0] = buffer[^1] = 0xEF;
            stream.ReadExactly(buffer, 1, count);
            Require(buffer[0] == 0xEF && buffer[^1] == 0xEF &&
                    buffer.AsSpan(1, count).SequenceEqual(expected.AsSpan(start, count)));
        }

        static byte[] Header(long end, int size = 0)
        {
            using var output = new MemoryStream();
            using var writer = new BinaryWriter(output);
            writer.Write(end);
            writer.Write(size);
            return output.ToArray();
        }

        static long Cursor(Stream spare, bool follow = false)
        {
            var buffer = new byte[8];
            spare.ReadExactly(buffer);
            long value = BitConverter.ToInt64(buffer);
            Require((value < 0) == follow);
            return value & long.MaxValue;
        }

        // Both paths use independent TCP sockets. The injected open function
        // connects the companion owned and cancelled by EdgeRepairStream.
        static void Connected(Action<TcpClient, TcpClient, EdgeRepairStream, Action> run)
        {
            Pair((server, client) =>
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    var accept = listener.AcceptTcpClientAsync();
                    string ended = null;
                    using var input = new EdgeRepairStream(client.GetStream(), companion =>
                    {
                        companion.Connect((IPEndPoint)listener.LocalEndpoint);
                        companion.NoDelay = true;
                        return companion.GetStream();
                    }, message =>
                    {
                        if (message.StartsWith("EDGE REPAIR ended=")) Volatile.Write(ref ended, message);
                    });
                    Require(accept.Wait(5000));
                    using var copy = accept.Result;
                    AuthorityWire.Configure(copy);
                    void Closed() => Require(SpinWait.SpinUntil(() => Volatile.Read(ref ended) != null, 5000));
                    run(server, copy, input, Closed);
                    input.Dispose();
                    Closed();
                }
                finally { listener.Stop(); }
            });
        }

        static void DelayedPrimary()
        {
            Connected((server, copy, input, closed) =>
            {
                var main = server.GetStream();
                var spare = copy.GetStream();
                var data = Pattern(32000);
                const int prefix = 1731, middle = 2511, stop = 12803, later = 19184;
                var notice = Header(stop);
                spare.Write(notice, 0, 5);
                // A stalled companion header cannot delay either primary direction.
                main.Write(data, 0, prefix);
                Expect(input, data, 0, prefix);
                input.WriteTimeout = 3000;
                input.Write(data, 42, 101);
                input.Flush();
                Require(input.WriteTimeout == 3000);
                Expect(main, data, 42, 101);
                spare.Write(notice, 5, 7);
                Require(Cursor(spare) == prefix);

                // A primary prefix overtakes a partial copy. Only the remaining
                // bytes of the hole should come from that copy.
                spare.Write(Header(stop, stop - prefix));
                spare.Write(data, prefix, 231);
                main.Write(data, prefix, middle - prefix);
                Expect(input, data, prefix, middle - prefix);
                spare.Write(data, prefix + 231, stop - prefix - 231);
                Require(Cursor(spare, true) == stop && input.RepairedBytes == stop - middle);
                Expect(input, data, middle, stop - middle);

                // The delayed original spans the repair boundary. A subsequent
                // unsolicited delay in the companion itself must not replay it.
                main.Write(data, middle, later - middle);
                Expect(input, data, stop, later - stop);
                spare.Write(Header(later, later - stop));
                spare.Write(data, stop, later - stop);
                Require(Cursor(spare) == later && input.RepairedBytes == stop - middle);
                main.Write(data, later, data.Length - later);
                server.Client.Shutdown(SocketShutdown.Send);
                Expect(input, data, later, data.Length - later);
                Require(input.ReadByte() == -1);
                closed();
                input.WriteByte(123); // A final ACK still uses the primary.
                Require(main.ReadByte() == 123);
            });
        }

        static void RingWrap()
        {
            Connected((server, copy, input, closed) =>
            {
                const int start = 512 * 1024 - 331, size = 96 * 1024;
                var bytes = Pattern(4 * 1024 * 1024 + 87);
                var main = server.GetStream();
                var spare = copy.GetStream();
                main.Write(bytes, 0, start);
                Expect(input, bytes, 0, start);
                spare.Write(Header(start + size));
                Require(Cursor(spare) == start);
                spare.Write(Header(start + size, size));
                spare.Write(bytes, start, size);
                Require(Cursor(spare, true) == start + size);
                var send = Task.Run(() =>
                {
                    main.Write(bytes, start, bytes.Length - start);
                    server.Client.Shutdown(SocketShutdown.Send);
                });
                Expect(input, bytes, start, bytes.Length - start);
                Require(input.ReadByte() == -1 && send.Wait(5000) && input.RepairedBytes == size);
            });
        }

        static void PrimaryOnly()
        {
            foreach (var failure in new Exception[] { new AuthenticationException(), new TimeoutException(),
                                                     new IOException(), new OperationCanceledException(),
                                                     new Exception("Failed optional dial") })
                Pair((server, client) =>
                {
                    using var input = new EdgeRepairStream(client.GetStream(), _ => throw failure);
                    server.GetStream().WriteByte(43);
                    Require(input.ReadByte() == 43 && input.RepairedBytes == 0);
                });

            foreach (byte[] bad in new[] { Header(1023), Header(1030, -1), Header(1024 + 98305, 98305),
                     Header(1030, 5), Header(1030, 6), Header(1030)[..8], Array.Empty<byte>() })
                Connected((server, copy, input, closed) =>
                {
                    var data = Pattern(2000);
                    var main = server.GetStream();
                    var spare = copy.GetStream();
                    main.Write(data, 0, 1024);
                    Expect(input, data, 0, 1024);
                    spare.Write(Header(1024));
                    Require(Cursor(spare) == 1024);
                    spare.Write(bad);
                    copy.Client.Shutdown(SocketShutdown.Send);
                    closed();
                    main.Write(data, 1024, data.Length - 1024);
                    Expect(input, data, 1024, data.Length - 1024);
                    Require(input.RepairedBytes == 0);
                });
        }

        static void PrivatePrefix()
        {
            foreach (int at in new[] { 0, 1023, 1024 })
                Connected((server, copy, input, closed) =>
                {
                    var data = Pattern(1040);
                    var main = server.GetStream();
                    var spare = copy.GetStream();
                    if (at > 0)
                    {
                        main.Write(data, 0, at);
                        Expect(input, data, 0, at);
                        spare.Write(Header(data.Length));
                        Require(Cursor(spare) == at);
                    }
                    // Even a correctly sized, contiguous copy cannot supply
                    // any part of the first 1024 downstream bytes.
                    var packet = Header(data.Length, data.Length - at);
                    Array.Resize(ref packet, 12 + data.Length - at);
                    data.AsSpan(at).CopyTo(packet.AsSpan(12));
                    spare.Write(packet);
                    if (at == 1024)
                    {
                        Require(Cursor(spare, true) == data.Length);
                        copy.Client.Shutdown(SocketShutdown.Send);
                    }
                    closed();
                    Require(input.RepairedBytes == (at == 1024 ? 16 : 0));
                    main.Write(data, at, data.Length - at);
                    server.Client.Shutdown(SocketShutdown.Send);
                    Expect(input, data, at, data.Length - at);
                    Require(input.ReadByte() == -1);
                });
        }

        static void FullRing()
        {
            Connected((server, copy, input, closed) =>
            {
                // Leave the consumer stopped until exactly one ring's worth
                // of main data has arrived. A copy cannot displace those bytes.
                const int capacity = 512 * 1024;
                var bytes = Pattern(capacity + 17);
                var main = server.GetStream();
                var spare = copy.GetStream();
                main.Write(bytes, 0, capacity);
                var clock = Stopwatch.StartNew();
                do
                {
                    Require(clock.ElapsedMilliseconds < 5000);
                    spare.Write(Header(capacity));
                } while (Cursor(spare) != capacity);
                spare.Write(Header(bytes.Length, 17));
                spare.Write(bytes, capacity, 17);
                closed();
                main.Write(bytes, capacity, 17);
                Expect(input, bytes, 0, bytes.Length);
                Require(input.RepairedBytes == 0);
            });
        }

        static void DeadlineAndClose()
        {
            Connected((server, copy, input, closed) =>
            {
                Require(input.CanTimeout && input.ReadTimeout == 10000);
                input.ReadTimeout = 40;
                var watch = Stopwatch.StartNew();
                try { input.ReadByte(); throw new Exception("Missing primary timeout"); }
                catch (IOException) { Require(watch.ElapsedMilliseconds >= 30); }
                server.GetStream().WriteByte(0x99);
                input.ReadTimeout = 3000;
                Require(input.ReadByte() == 0x99);
                input.ReadTimeout = Timeout.Infinite;
                using var started = new ManualResetEventSlim();
                var waiting = Task.Run(() =>
                {
                    started.Set();
                    try { input.ReadByte(); throw new Exception("Closed read succeeded"); }
                    catch (ObjectDisposedException) { }
                });
                Require(started.Wait(5000));
                input.Close();
                Require(waiting.Wait(5000));
                closed();
            });
        }

        internal static void Run()
        {
            DelayedPrimary();
            RingWrap();
            PrimaryOnly();
            PrivatePrefix();
            FullRing();
            DeadlineAndClose();
            Console.WriteLine("PASS  repair channel gaps, overlaps, ring wrap, fallback, deadlines and close");
        }
    }
}
