"""The actual C# receiver and Python gateway on two pinned TLS loopback sockets."""
import asyncio
from contextlib import suppress
import os
from pathlib import Path
import shutil
from tempfile import TemporaryDirectory
import unittest

import edge_link as edge
import public_room
from test_edge_link import Writer


HERE = Path(__file__).resolve().parent
HOST = '127.0.0.1'
KEY = bytes(range(32))


class HeldPrimary:
    """Deliver the first 2 KiB then hold the primary until a real client receipt."""

    def __init__(self, writer):
        self.writer = writer
        self.held = []
        self.release = asyncio.Event()

    def get_extra_info(self, *args):
        return self.writer.get_extra_info(*args)

    def write(self, block):
        if len(block) == 4500:
            self.held.append(bytes(block))
        else:
            self.writer.write(block)

    async def drain(self):
        if self.held:
            await self.release.wait()
            for data in self.held:
                self.writer.write(data)
            self.held.clear()
        await self.writer.drain()


@unittest.skipUnless(shutil.which("dotnet") and shutil.which("openssl"), "Needs .NET 8 and OpenSSL")
class PinnedPair(unittest.IsolatedAsyncioTestCase):
    async def test_unmodified_input_and_rescued_output_over_tls(self):
        context, pin = public_room.identity('1.1.1.1')
        released, admitted = asyncio.Event(), asyncio.Event()
        async def game(reader, writer):
            try:
                await reader.readexactly(1)
                writer.write(b'A' * 2048)
                await writer.drain()
                if await reader.readexactly(1) != b'B':
                    return
                # These are independently submitted, ordered game-sized writes.
                for i in range(18):
                    writer.write(bytes([i]) * 4500)
                    await writer.drain()
                    await asyncio.sleep(.015)
                if await reader.readexactly(1) != b'C':
                    return
                released.set()
                # A later primary-only sentinel follows all the duplicates.
                await admitted.wait()
                writer.write(b'Z')
                await writer.drain()
                await reader.read(1)
            finally:
                await edge._close(writer)

        local = await asyncio.start_server(game, HOST, 0)
        up, down = Writer(), Writer()
        engine = edge.Link(up.receiver, down, target=local.sockets[0].getsockname()[1])
        gateway = edge.Link(down.receiver, up)
        jobs = [asyncio.create_task(link.run()) for link in (engine, gateway)]
        players = set()
        paths = []

        async def seat(reader, writer):
            players.add(asyncio.current_task())
            paths.append(writer)
            target = writer if len(paths) > 1 else HeldPrimary(writer)
            async def release():
                await released.wait()
                target.release.set()
                while target.held:
                    await asyncio.sleep(.01)
                admitted.set()
            if isinstance(target, HeldPrimary):
                jobs.append(asyncio.create_task(release()))
            try:
                await gateway.accept_player(reader, target, KEY)
            finally:
                players.discard(asyncio.current_task())
                await edge._close(writer)

        front = await asyncio.start_server(seat, HOST, 0, ssl=context)
        try:
            with TemporaryDirectory() as folder:
                root = Path(folder)
                for f in ('RoomProbe.cs', 'EdgeRepairStream.cs'):
                    shutil.copyfile(HERE / f, root / f)
                (root / 'Probe.csproj').write_text(
                    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                    '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
                (root / 'Program.cs').write_text(CLIENT, encoding='utf-8')
                env = dict(os.environ, TEST_PORT=str(front.sockets[0].getsockname()[1]), TEST_PIN=pin)
                proc = await asyncio.create_subprocess_exec(
                    'dotnet', 'run', '--configuration', 'Release', cwd=root, env=env,
                    stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.STDOUT)
                try:
                    output, _ = await asyncio.wait_for(proc.communicate(), 90)
                    self.assertEqual(proc.returncode, 0, output[-1500:])
                    self.assertIn(b'rescued=81000', output)
                finally:
                    if proc.returncode is None:
                        with suppress(ProcessLookupError):
                            proc.kill()
                        await proc.wait()
                self.assertTrue(released.is_set())
                self.assertEqual(len(paths), 2)
                self.assertEqual(engine.connections, 1)
                self.assertEqual(gateway.connections, 1)
        finally:
            for server in (front, local):
                server.close()
                await server.wait_closed()
            await edge._cancel([*jobs, *players])


CLIENT = r'''
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TABMP.MP;

int port = int.Parse(Environment.GetEnvironmentVariable("TEST_PORT"));
var pin = Environment.GetEnvironmentVariable("TEST_PIN");
var token = new byte[32];
for (int i = 0; i < token.Length; i++) token[i] = (byte)i;
var text = "TABMP-PUBLIC-2\n8.8.8.8\n25565\n" + new string('A', 64) + "\n" +
    Convert.ToBase64String(new byte[32]) + "\n1.1.1.1\n100.96.0.4\n25565\n" + pin +
    "\n" + Convert.ToBase64String(token) + "\n";
var dest = PublicRoom.Parse(Encoding.ASCII.GetBytes(text));
byte[] grant = null;
var socket = new TcpClient(AddressFamily.InterNetwork);
using var main = RoomProbe.ConnectSeat(ref socket, dest.Address, dest.Port, 8000, dest, out _, out var path,
    connect: (s, ip, p) => s.ConnectAsync(IPAddress.Loopback, port), grant: k => grant = k);
if (grant == null || !path.Equals(dest.Edge.Address)) throw new IOException("No paired gateway");
using var joined = new EdgeRepairStream(main, peer => {
    peer.Connect(IPAddress.Loopback, port);
    return dest.Edge.Protect(peer.GetStream(), 4000, attach: grant);
});
joined.ReadTimeout = 5000;
void Expect(int length, byte value)
{
    var data = new byte[length];
    joined.ReadExactly(data);
    foreach (var b in data) if (b != value) throw new IOException("Duplicate or gap");
}
joined.WriteByte((byte)'A');
Expect(2048, (byte)'A');
joined.WriteByte((byte)'B');
for (byte i = 0; i < 18; i++) Expect(4500, i);
Console.WriteLine("rescued=" + joined.RepairedBytes);
joined.WriteByte((byte)'C');
Expect(1, (byte)'Z');
'''
