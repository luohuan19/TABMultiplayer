using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TABMP.MP;
using Row = TABMP.Sim.Checksum.Row;
using Snapshot = TABMP.Sim.Checksum.Snapshot;

internal static class ViewLiveTests
{
    const int TimeoutMs = 5000;

    static void Check(bool valid, string detail)
    {
        if (!valid) throw new Exception("Live view: " + detail);
    }

    static Task Guest(string directory, int seat, Action<BinaryReader, BinaryWriter> test) => Task.Run(() =>
    {
        string ready = Path.Combine(directory, $"view-{seat}.ready");
        Check(SpinWait.SpinUntil(() => File.Exists(ready), TimeoutMs), $"seat {seat} missing endpoint");
        string[] parts = File.ReadAllText(ready).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        Check(parts.Length == 2 && parts[1].Length == 32, "invalid loopback endpoint");
        using var client = new TcpClient(AddressFamily.InterNetwork) {
            NoDelay = true, ReceiveTimeout = TimeoutMs, SendTimeout = TimeoutMs
        };
        client.Connect(IPAddress.Loopback, int.Parse(parts[0]));
        var stream = client.GetStream();
        using var input = new BinaryReader(stream, Encoding.UTF8, true);
        using var output = new BinaryWriter(stream, Encoding.UTF8, true);
        output.Write(Encoding.ASCII.GetBytes(parts[1]));
        test(input, output);
    });

    static void Publish(ViewLive link, Row[] pool, int tick)
    {
        pool[0] = new Row { Id = 10, Type = 2, X = (uint)tick };
        pool[1] = new Row { Id = 0 }; // stale tail outside Count
        var snapshot = new Snapshot { Tick = tick, Count = 1, Buf = pool, EntityHash = ViewDelta.Hash(pool, 1) };
        link.Publish(snapshot);
        // The game may recycle both the snapshot and its storage immediately.
        Array.Clear(pool);
        snapshot.Count = 0;
        snapshot.EntityHash = 0;
        snapshot.Tick = -1;
    }

    static void Read(BinaryReader input, ViewDelta.Reader view, int tick, bool key)
    {
        int size = input.ReadInt32();
        Check(size >= 40 && size <= ViewDelta.MaxBytes, "bad frame size");
        view.Apply(input.ReadBytes(size));
        Check(view.Tick == tick && view.IsKeyframe == key, $"expected tick {tick}, key={key}, got {view.Tick}");
        Check(view.Count == 1 && view.Rows[0].Id == 10 && view.Rows[0].Type == 2 &&
              view.Rows[0].X == tick && view.Rows[0].Y == 0, "snapshot storage was reused");
    }

    static void Ack(BinaryWriter output, ViewDelta.Reader view)
    {
        output.Write(view.Tick);
        output.Write(view.EntityHash);
    }

    static void SlowSeat(string directory)
    {
        const int last = 8;
        using var paced = new AutoResetEvent(false);
        using var stalled = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var link = new ViewLive(directory, 2);
        // The first seat stalls. Passing that seat is required to reach the
        // second one in the publisher's normal iteration order.
        var healthy = Guest(directory, 2, (input, output) =>
        {
            var view = new ViewDelta.Reader();
            for (int i = 0; i <= last; i++)
            {
                Read(input, view, i, i == 0);
                Ack(output, view);
                paced.Set();
            }
        });
        var slow = Guest(directory, 1, (input, output) =>
        {
            var view = new ViewDelta.Reader();
            Read(input, view, 0, true);
            Ack(output, view);
            Read(input, view, 1, false);
            stalled.Set();
            Check(release.Wait(TimeoutMs), "a delayed ACK blocked the producer");
            Ack(output, view);
            Read(input, view, last, true);
            Ack(output, view);
        });
        try
        {
            link.Start();
            var pool = new Row[2];
            for (int tick = 0; tick <= last; tick++)
            {
                Publish(link, pool, tick);
                Check(paced.WaitOne(TimeoutMs), $"healthy reader blocked at {tick}");
                if (tick == 1) Check(stalled.Wait(TimeoutMs), "slow reader never reached tick 1");
            }
        }
        finally { release.Set(); }
        // There is no extra Publish to trigger recovery after the stalled ACK.
        link.Finish();
        Check(Directory.GetFiles(directory, "*.ready").Length == 0, "endpoint left after finish");
        Task.WhenAll(healthy, slow).WaitAsync(TimeSpan.FromMilliseconds(TimeoutMs)).GetAwaiter().GetResult();
        var rows = File.ReadAllLines(Path.Combine(directory, "view-live.csv")).Skip(1)
            .Select(line => line.Split(',')).ToDictionary(row => row[0]);
        Check(rows.Count == 2 && rows["2"][1] == "9" && rows["2"][2] == "1" && rows["2"][3] == "0",
              "healthy seat lost frames");
        Check(rows["1"][1] == "3" && rows["1"][2] == "2" && rows["1"][3] == "6" &&
              rows["1"][4] == "8" && rows["2"][6] == rows["1"][6], "recovery summary mismatch");
        Check(rows.Values.All(row => int.Parse(row[8]) is >= 1 and <= 2), "unbounded pending views");
    }

    static void PipelinedAcks(string directory)
    {
        const int window = 6, ticks = 10;
        using var received = new AutoResetEvent(false);
        using var link = new ViewLive(directory, 1, window);
        var guest = Guest(directory, 1, (input, output) =>
        {
            var view = new ViewDelta.Reader();
            var hashes = new ulong[ticks];
            for (int first = 0; first < ticks; first += window)
            {
                int end = Math.Min(first + window, ticks);
                for (int i = first; i < end; i++)
                {
                    Read(input, view, i, i == 0);
                    hashes[i] = view.EntityHash;
                    // Only the publisher sees this signal. The sender must
                    // transmit the entire batch before receiving any ACK.
                    received.Set();
                }
                for (int i = first; i < end; i++)
                {
                    output.Write((long)i);
                    output.Write(hashes[i]);
                }
            }
        });
        link.Start();
        var pool = new Row[2];
        for (int tick = 0; tick < ticks; tick++)
        {
            Publish(link, pool, tick);
            Check(received.WaitOne(TimeoutMs), $"pipelined sender blocked before tick {tick}");
        }
        link.Finish();
        guest.WaitAsync(TimeSpan.FromMilliseconds(TimeoutMs)).GetAwaiter().GetResult();
        var row = File.ReadLines(Path.Combine(directory, "view-live.csv")).Skip(1).Single().Split(',');
        Check(row[1] == "10" && row[2] == "1" && row[3] == "0" && row[4] == "9",
              "pipelined ACKs did not confirm every frame");
    }

    static void WrongHash(string directory)
    {
        using var link = new ViewLive(directory, 2);
        using var received = new AutoResetEvent(false);
        var healthy = Guest(directory, 2, (input, output) =>
        {
            var view = new ViewDelta.Reader();
            for (int i = 0; i < 4; i++)
            {
                Read(input, view, i, i == 0);
                Ack(output, view);
                received.Set();
            }
        });
        var guest = Guest(directory, 1, (input, output) =>
        {
            var view = new ViewDelta.Reader();
            Read(input, view, 0, true);
            output.Write(view.Tick);
            output.Write(view.EntityHash ^ 1UL);
            Check(input.BaseStream.ReadByte() < 0, "wrong ACK did not close its seat");
        });
        link.Start();
        var pool = new Row[2];
        Publish(link, pool, 0);
        guest.WaitAsync(TimeSpan.FromMilliseconds(TimeoutMs)).GetAwaiter().GetResult();
        for (int tick = 1; tick < 4; tick++)
        {
            Check(received.WaitOne(TimeoutMs), "a failed peer blocked the healthy reader");
            Publish(link, pool, tick);
        }
        bool rejected = false;
        try { link.Finish(); }
        catch (InvalidDataException) { rejected = true; }
        healthy.WaitAsync(TimeSpan.FromMilliseconds(TimeoutMs)).GetAwaiter().GetResult();
        Check(rejected && !File.Exists(Path.Combine(directory, "view-live.csv")), "accepted a wrong ACK");
    }

    internal static void Run()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            foreach (int invalid in new[] { 0, 7 })
            {
                try { using var link = new ViewLive(temp.FullName, invalid); }
                catch (ArgumentOutOfRangeException) { continue; }
                catch (InvalidDataException) { continue; }
                throw new Exception($"Live view accepted {invalid} seats");
            }
            SlowSeat(temp.CreateSubdirectory("slow").FullName);
            PipelinedAcks(temp.CreateSubdirectory("pipeline").FullName);
            WrongHash(temp.CreateSubdirectory("wrong").FullName);
        }
        finally { temp.Delete(true); }
    }
}
