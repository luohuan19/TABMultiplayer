"""Optional loopback delay experiment. Run with Python 3.11+, OpenSSL and .NET 8.

Drive the real engine/edge multiplexers in memory and the .NET receivers over
pinned loopback TLS. Both player paths get 20 ms each way. Delay ordered writes
on each primary for 400, 1000 and 2500 ms. With --both, also run a third
trial holding both downstreams on the same clock. This models ordered
delivery delays only. There is no game or real ticket.
"""

import argparse
import asyncio
from collections import deque
from contextlib import AsyncExitStack, suppress
import hashlib
import os
from pathlib import Path
import random
import shutil
import socket
import struct
from tempfile import TemporaryDirectory
from unittest.mock import patch

import edge_link as edge
import public_room
from test_edge_link import Writer
from test_edge_tls import CLIENT, HERE, HOST, KEY


PLAYERS = 5
TICKS = 180
SIZE = 4500
HZ = 30
ONE_WAY = .020
HOLDS = ((.7, 1.1), (1.6, 2.6), (3.1, 5.6))

# Reuse the standard synthetic ticket fixture. Neither its game nor its edge
# address is dialled. ConnectSeat and the secondary both use loopback below.
RECEIVERS = r'''
bool enabled = Environment.GetEnvironmentVariable("LAB_REPAIR") == "1";
int count = int.Parse(Environment.GetEnvironmentVariable("LAB_PLAYERS"));
int size = int.Parse(Environment.GetEnvironmentVariable("LAB_SIZE"));
var expected = File.ReadAllBytes("frames.bin");
System.Threading.ThreadPool.SetMinThreads(48, 48);
System.Threading.Tasks.Parallel.For(0, count, seat => {
    var socket = new TcpClient(AddressFamily.InterNetwork);
    try {
        byte[] grant = null;
        using var main = RoomProbe.ConnectSeat(ref socket, dest.Address, dest.Port, 9000, dest,
            out _, out var path, connect: (s, ip, p) => s.ConnectAsync(IPAddress.Loopback, port),
            grant: enabled ? k => grant = k : null);
        if (enabled != (grant != null) || !dest.Edge.Address.Equals(path))
            throw new IOException("Unexpected transport");
        using var paired = enabled ? new EdgeRepairStream(main, peer => {
            peer.Connect(IPAddress.Loopback, port);
            peer.NoDelay = true;
            return dest.Edge.Protect(peer.GetStream(), 5000, attach: grant);
        }) : null;
        Stream stream = paired ?? main;
        stream.ReadTimeout = 12000;
        stream.WriteByte((byte)seat);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var data = new byte[size];
        var gaps = new double[expected.Length / size - 1];
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);
        double last = 0;
        for (int i = 0; i < expected.Length / size; ++i) {
            stream.ReadExactly(data);
            var now = watch.Elapsed.TotalMilliseconds;
            if (i > 0) gaps[i-1] = now - last;
            last = now;
            if (!data.AsSpan().SequenceEqual(expected.AsSpan(i * size, size)))
                throw new IOException($"Mismatch at seat {seat} frame {i}");
            hash.AppendData(data);
        }
        stream.Write(hash.GetHashAndReset());
        if (stream.ReadByte() != 80) throw new IOException("Missing digest receipt");
        Array.Sort(gaps);
        double P(double q) => gaps[(int)Math.Ceiling(q * gaps.Length) - 1];
        Console.WriteLine(FormattableString.Invariant(
            $"seat={seat+1} p95GapMs={P(.95):F1} p99GapMs={P(.99):F1} maxGapMs={gaps[^1]:F1} rescuedBytes={paired?.RepairedBytes ?? 0}"));
    }
    finally { socket?.Dispose(); }
});
'''


class LocalMux(Writer):
    def setsockopt(self, level, key, value):
        if level == socket.SOL_SOCKET:
            raise OSError('In-memory backhaul has no kernel pacer')
        super().setsockopt(level, key, value)


class DelayedPath:
    """Keep release order even when many records have the same deadline."""

    def __init__(self, reader, writer):
        self.reader, self.writer = reader, writer
        self.primary = None
        self.start = self.timer = None
        self.pending = deque()
        self.holds = set()

    def get_extra_info(self, *args):
        return self.writer.get_extra_info(*args)

    async def readexactly(self, count):
        data = await self.reader.readexactly(count)
        if self.primary is None:
            self.primary = data != edge.COPY_HELLO
        await asyncio.sleep(ONE_WAY)
        return data

    async def read(self, count):
        data = await self.reader.read(count)
        await asyncio.sleep(ONE_WAY)
        return data

    def write(self, block):
        now = asyncio.get_running_loop().time()
        due = now + ONE_WAY
        # The first primary record is ACCEPT (optionally followed by a grant).
        if self.primary and self.start is None and len(block) > 33:
            self.start = now
        if self.start is not None:
            for begin, end in HOLDS:
                if begin <= now - self.start < end:
                    due = self.start + end + ONE_WAY
                    self.holds.add(begin)
        if self.pending:
            due = max(due, self.pending[-1][0])
        self.pending.append((due, bytes(block)))
        if self.timer is None:
            self.timer = asyncio.get_running_loop().call_at(due, self.release)

    def release(self):
        self.timer = None
        loop = asyncio.get_running_loop()
        while self.pending and not self.writer.is_closing():
            due, data = self.pending[0]
            if due > loop.time():
                self.timer = loop.call_at(due, self.release)
                return
            self.pending.popleft()
            self.writer.write(data)

    async def drain(self):
        await self.writer.drain()

    def close(self):
        if self.timer is not None:
            self.timer.cancel()
        self.pending.clear()


async def trial(root, packets, repair, both=False):
    digest = hashlib.sha256(b''.join(packets)).digest()
    context, pin = public_room.identity('1.1.1.1')
    writers, paths, verified = {}, [], set()
    ready = asyncio.Event()
    start = None

    async def game(reader, writer):
        try:
            seat, = await reader.readexactly(1)
            if seat in writers or seat >= PLAYERS:
                raise ValueError('Duplicate or invalid seat')
            writers[seat] = writer
            if len(writers) == PLAYERS:
                ready.set()
            if await reader.readexactly(32) != digest:
                raise ValueError(f'Incorrect stream digest at seat {seat+1}')
            verified.add(seat)
            writer.write(b'P')
            await writer.drain()
            await reader.read(1)
        finally:
            await edge._close(writer)

    async def player(reader, writer):
        path = DelayedPath(reader, writer)
        if both:
            path.start = start  # A repair socket may attach after frame zero.
        paths.append(path)
        try:
            await gateway.accept_player(path, path, KEY)
        except (asyncio.IncompleteReadError, ConnectionError):
            # A completed seat can close while a final notice is in flight.
            # Earlier failures on either stream must abort the trial.
            if not verified:
                raise
        finally:
            path.close()
            await edge._close(writer)

    async with asyncio.TaskGroup() as group, AsyncExitStack() as stack:
        def accept(handler):
            return lambda r, w: group.create_task(handler(r, w))

        backend = await stack.enter_async_context(await asyncio.start_server(accept(game), HOST, 0))
        upstream, downstream = LocalMux(), LocalMux()
        engine = edge.Link(upstream.receiver, downstream, target=backend.sockets[0].getsockname()[1])
        gateway = edge.Link(downstream.receiver, upstream)
        jobs = [group.create_task(link.run()) for link in (engine, gateway)]
        front = await stack.enter_async_context(await asyncio.start_server(accept(player), HOST, 0, ssl=context))
        env = dict(os.environ, LAB_PLAYERS=str(PLAYERS), LAB_SIZE=str(SIZE), LAB_REPAIR=str(int(repair)),
                   TEST_PORT=str(front.sockets[0].getsockname()[1]), TEST_PIN=pin)
        proc = await asyncio.create_subprocess_exec(
            'dotnet', 'run', '--configuration', 'Release', cwd=root, env=env,
            stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.STDOUT)
        result = asyncio.create_task(proc.communicate())
        admitted = asyncio.create_task(ready.wait())
        try:
            await asyncio.wait((result, admitted), return_when=asyncio.FIRST_COMPLETED)
            if ready.is_set():
                loop = asyncio.get_running_loop()
                start = loop.time()
                if both:
                    for path in paths:
                        path.start = start
                for index, packet in enumerate(packets):
                    await asyncio.sleep(max(0, start + index / HZ - loop.time()))
                    for writer in writers.values():
                        writer.write(packet)
                    for writer in writers.values():
                        await writer.drain()
            output, _ = await asyncio.wait_for(asyncio.shield(result), 20)
            if proc.returncode or len(verified) != PLAYERS:
                raise RuntimeError(f'Client failed ({proc.returncode}): {output[-2000:].decode(errors="replace")}')
        finally:
            if proc.returncode is None:
                with suppress(ProcessLookupError):
                    proc.kill()
            await proc.wait()
            await edge._cancel([admitted, result, *jobs])

    primaries = [p for p in paths if p.primary]
    interrupted = paths if both else primaries
    if (engine.connections != PLAYERS or gateway.connections != PLAYERS or len(primaries) != PLAYERS
            or len(paths) != PLAYERS * (1 + repair) or any(len(p.holds) != len(HOLDS) for p in interrupted)):
        raise RuntimeError('Not all expected paths and interruptions were exercised')
    lines = sorted(line for line in output.decode().splitlines() if line.startswith('seat='))
    # When both paths stall together, the primary can arrive first for
    # every frame. Both paths still have to encounter every hold above.
    if len(lines) != PLAYERS or (not both and
            any((int(line.split('rescuedBytes=')[1]) > 0) != repair for line in lines)):
        raise RuntimeError(f'Unexpected recovery metrics: {lines}')
    if both:
        print('sharedDelays=True paths=' + str(len(interrupted)), flush=True)
    print(f'repair={repair} comparisons={PLAYERS * TICKS} digests={len(verified)} '
          f'rawBytes={engine.raw} encodedBytes={engine.encoded} '
          f'encodedMbpsAt30Hz={engine.encoded * 8 * HZ / TICKS / 1e6:.3f}', flush=True)
    print(*lines, sep='\n', flush=True)


async def main(both=False):
    preamble, marker, _ = CLIENT.partition('byte[] grant = null;')
    if not marker:
        raise RuntimeError('Update the client fixture in edge_delay_lab.py')
    rng = random.Random(44)
    packets = [struct.pack('<I', tick) + rng.randbytes(SIZE - 4) for tick in range(TICKS)]
    with TemporaryDirectory() as folder, patch.dict(os.environ, TABMP_EDGE_UPLINK_KBPS='5000'):
        root = Path(folder)
        for filename in ('RoomProbe.cs', 'EdgeRepairStream.cs'):
            shutil.copyfile(HERE / filename, root / filename)
        (root / 'Probe.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        (root / 'NuGet.Config').write_text('<configuration><packageSources><clear/></packageSources></configuration>')
        (root / 'Program.cs').write_text(preamble + RECEIVERS, encoding='utf-8')
        (root / 'frames.bin').write_bytes(b''.join(packets))
        for enabled in (False, True):
            async with asyncio.timeout(90):
                await trial(root, packets, enabled)
        if both:
            async with asyncio.timeout(90):
                await trial(root, packets, True, both=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--both', action='store_true',
                        help='Also delay both the primary and repair deliveries together')
    asyncio.run(main(parser.parse_args().both))
