using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using TABMP.Sim;

namespace TABMP.MP;

// Benchmark-only capture. Keep disk I/O off the measured path. Never keep
// pooled snapshots, mutate entities or feed this result back into gameplay.
internal sealed class ViewTrace
{
    const int Budget = 256 * 1024 * 1024;
    int bytes;
    readonly ViewDelta.Reader replica = new ViewDelta.Reader();
    readonly List<(byte[] packet, int rows, long encodeUs, long decodeUs)> frames = new();

    internal void Record(int tick)
    {
        var current = Checksum.Get(tick);
        var previous = tick == 0 ? null : Checksum.Get(tick - 1);
        if (tick != frames.Count || current == null || current.Tick != tick ||
            (tick > 0 && previous == null))
            throw new InvalidDataException("Missing entity view snapshot");

        long start = Stopwatch.GetTimestamp();
        var packet = ViewDelta.Encode(previous, current);
        long encoded = Stopwatch.GetTimestamp();
        if (packet.Length + 4 > Budget - bytes)
            throw new InvalidDataException("View capture exceeds 256 MiB. Use a shorter fixture.");
        replica.Apply(packet);
        long decoded = Stopwatch.GetTimestamp();

        if (replica.Tick != tick || replica.EntityHash != current.EntityHash || replica.Count != current.Count)
            throw new InvalidDataException($"View metadata mismatch at tick {tick}");
        for (int i = 0; i < current.Count; i++)
        {
            ref var a = ref current.Buf[i];
            ref var b = ref replica.Rows[i];
            if (a.Id != b.Id || a.Type != b.Type || a.X != b.X || a.Y != b.Y)
                throw new InvalidDataException($"View row mismatch at tick {tick}, index {i}");
        }
        bytes += packet.Length + 4;
        frames.Add((packet, current.Count, (encoded - start) * 1000000 / Stopwatch.Frequency,
                    (decoded - encoded) * 1000000 / Stopwatch.Frequency));
    }

    internal void Write(string directory)
    {
        using var output = new BinaryWriter(File.Create(Path.Combine(directory, "view.bin")));
        using var csv = new StreamWriter(Path.Combine(directory, "view.csv"));
        csv.WriteLine("tick,rows,bytes,encode_us,decode_us");
        for (int i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            output.Write(frame.packet.Length);
            output.Write(frame.packet);
            csv.WriteLine(FormattableString.Invariant(
                $"{i},{frame.rows},{frame.packet.Length},{frame.encodeUs},{frame.decodeUs}"));
        }
    }
}
