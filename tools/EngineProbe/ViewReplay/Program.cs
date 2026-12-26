using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using TABMP.MP;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length > 0 && args[0] == "--") args = args[1..];
if (args.Length > 0 && args[0] == "--live") return LiveReader.Run(args);
int tps = 0;
if ((args.Length != 2 && args.Length != 4) ||
    !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int ticks) ||
    ticks < 1 || ticks > 100000 || (args.Length == 4 && (args[2] != "--poses" ||
    !int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out tps) || tps < 1 || tps > 80)))
{
    Console.Error.WriteLine("Usage: ViewReplay [--] <view.bin|-> <expectedTicks:1..100000> [--poses <inputTps:1..80>]");
    return 2;
}

int tick = 0;
try
{
    using var input = new BinaryReader(args[0] == "-" ? Console.OpenStandardInput() : File.OpenRead(args[0]));
    long remaining = 256 * 1024 * 1024;
    var reader = new ViewDelta.Reader();
    var poses = tps > 0 ? new PoseTiming(ticks, tps) : null;
    var sizes = new int[ticks];
    var decodeUs = new double[ticks];
    for (; tick < ticks; tick++)
    {
        int size = input.ReadInt32();
        remaining -= sizeof(int) + (long)size;
        if (size < 40 || size > ViewDelta.MaxBytes || remaining < 0 ||
            (input.BaseStream.CanSeek && size > input.BaseStream.Length - input.BaseStream.Position))
            throw new InvalidDataException("Invalid packet length");
        var packet = input.ReadBytes(size);
        if (packet.Length != size) throw new EndOfStreamException();

        long start = Stopwatch.GetTimestamp();
        reader.Apply(packet);
        decodeUs[tick] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        if (reader.Tick != tick || reader.IsKeyframe != (tick == 0))
            throw new InvalidDataException("Expected one initial keyframe and consecutive deltas");
        poses?.Measure(reader);
        sizes[tick] = size;
    }
    if (input.BaseStream.ReadByte() != -1) throw new InvalidDataException("Trailing data");

    long total = sizes.Sum(n => (long)n);
    int key = sizes[0], p95 = (95 * ticks - 1) / 100;
    double delta = ticks > 1 ? (total - key) / (double)(ticks - 1) : 0;
    Array.Sort(sizes);
    Array.Sort(decodeUs);
    // Project five copies per tick at 30 TPS, including each length prefix.
    double mbps = ticks > 1 ? (delta + 4) * 5 * 30 * 8 / 1_000_000 : 0;
    Console.WriteLine($"VIEW ticks={ticks} packetBytes={total} keyBytes={key} deltaAvgBytes={delta:F2} p95Bytes={sizes[p95]} steadyFiveAt30Mbps={mbps:F4}");
    poses?.Report();
    Console.WriteLine($"DECODE samples={ticks} avgUs={decodeUs.Average():F2} p95Us={decodeUs[p95]:F2}");
    Console.WriteLine($"FINAL tick={reader.Tick} count={reader.Count} entityHash={reader.EntityHash:X16}");
    return 0;
}
catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or OverflowException)
{
    Console.Error.WriteLine($"View replay failed at tick {tick}: {error.Message}");
    return 1;
}
