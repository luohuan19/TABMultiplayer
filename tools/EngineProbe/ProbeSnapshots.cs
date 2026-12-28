using System;
using System.Globalization;
using System.IO;
using TABMP.Sim;

namespace TABMP.MP;

// Opt-in evidence for short, private authority recordings and benchmarks.
// Managed cloud rooms and ordinary player processes never write these files.
internal sealed class ProbeSnapshots
{
    readonly long? target;
    long remaining = 128L * 1024 * 1024;

    ProbeSnapshots(long? target) => this.target = target;

    internal static ProbeSnapshots Open(long ticks)
    {
        string value = Environment.GetEnvironmentVariable("TABMP_PROBE_SNAPSHOT_TICK");
        if (string.IsNullOrEmpty(value) || ticks <= 0 ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TABMP_CLOUD_STORAGE")))
            return null;
        if (value == "all")
        {
            if (ticks > 600) throw new InvalidDataException("Full snapshot capture is limited to 600 ticks");
            return new ProbeSnapshots(null);
        }
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long tick) ||
            tick < 0 || tick >= ticks)
            throw new InvalidDataException("Snapshot tick must be within the bounded authority run");
        return new ProbeSnapshots(tick);
    }

    internal void Capture(string directory, long tick)
    {
        if (target.HasValue && tick != target.Value) return;
        // Read the previous state from the checksum ring only after the
        // suspect frame completes. Avoid extra I/O before that boundary.
        long first = target.HasValue && tick > 0 ? tick - 1 : tick;
        for (long i = first; i <= tick; i++)
        {
            var snapshot = Checksum.Get(i) ?? throw new InvalidDataException($"Missing checksum at tick {i}");
            byte[] bytes = Checksum.Serialize(snapshot);
            if (bytes.Length > remaining)
                throw new InvalidDataException("Diagnostic tick snapshots exceeded 128 MiB");
            remaining -= bytes.Length;
            using var output = new FileStream(Path.Combine(directory, $"probe-tick-{i}.bin"),
                FileMode.CreateNew, FileAccess.Write);
            output.Write(bytes, 0, bytes.Length);
        }
    }
}
