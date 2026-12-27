"""Two independent TLS endpoints, a private mTLS hop and the real room publisher."""

import asyncio
import base64
import os
from pathlib import Path
import shutil
import socket
import ssl
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
import zipfile

import edge_link as edge
import public_room as public
from test_public_room import packages, PUBLIC


LOCAL = '127.0.0.1'
PRIVATE = '127.0.0.2'
PUBLIC_FIXTURE = '127.0.0.4'


def identity(root, role, ports, name=None):
    directory = root / (name or role)
    subprocess.run(['bash', Path(__file__).with_name('init-edge.sh'), role, directory, PUBLIC,
                    '100.64.0.2', '100.64.0.3', *map(str, ports)], check=True, timeout=40,
                   capture_output=True)
    return directory


def trust(directory, peer):
    shutil.copyfile(peer / 'cert.pem', directory / 'peer.pem')
    (directory / 'peer.pem').chmod(0o600)


def port_pair():
    with socket.socket() as a, socket.socket() as b:
        a.bind(('0.0.0.0', 0))
        b.bind(('0.0.0.0', 0))
        return a.getsockname()[1], b.getsockname()[1]


async def until(condition):
    for _ in range(350):
        if condition():
            return
        await asyncio.sleep(.02)
    raise AssertionError('Timed out waiting for edge state')


@unittest.skipUnless(os.name == 'posix' and shutil.which('openssl') and shutil.which('bash'),
                     'Requires the Linux server tools')
class GatewayTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = TemporaryDirectory()
        cls.addClassCleanup(cls.temp.cleanup)
        root = Path(cls.temp.name)
        cls.server = identity(root, 'gateway', (25565, 25566))
        cls.client = identity(root, 'engine', (25565, 25566))
        cls.original = identity(root, 'gateway', (25565, 25566), 'original')
        trust(cls.client, cls.server)
        trust(cls.server, cls.client)
        cls.game_tls = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        cls.game_tls.load_verify_locations(cafile=str(cls.server / 'cert.pem'))
        cls.direct_tls = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        cls.direct_tls.load_verify_locations(cafile=str(cls.original / 'cert.pem'))

    def test_identity_and_profile(self):
        profile = edge.Profile.read(self.client)
        self.assertEqual(profile, edge.Profile(PUBLIC, '100.64.0.2', '100.64.0.3', 25565, 25566))
        self.assertEqual(edge.Identity(self.server, True).fingerprint,
                         edge.Identity(self.client, False).fingerprint)
        with TemporaryDirectory() as tmp:
            nested = Path(tmp) / 'fixture'
            shutil.copytree(self.client, nested)
            profile = nested / 'profile.txt'
            value = profile.read_bytes()
            for before, after in ((b'100.64.0.2', b'127.0.0.1'), (b'25565', b'025565'),
                                  (b'25565', b'25566'), (b'100.64.0.2', b'100.64.0.3'),
                                  (b'TABMP-EDGE-1', b'TABMP-EDGE-2'), (b'8.8.8.8', b'0.0.0.0')):
                profile.write_bytes(value.replace(before, after))
                with self.assertRaises(ValueError):
                    edge.Identity(nested, False)
            profile.write_bytes(value)
            (nested / 'key.pem').chmod(0o644)
            with self.assertRaises(ValueError):
                edge.Identity(nested, False)
            (nested / 'key.pem').chmod(0o600)
            trust(nested, self.client)
            with self.assertRaises(ValueError):
                edge.Identity(nested, False)

    def test_private_engine_public_setting(self):
        profile = edge.Profile.read(self.client)
        with TemporaryDirectory() as tmp:
            d = Path(tmp)
            flag = d / 'engine-public'
            self.assertIsNone(edge._public_engine(d, profile))
            flag.write_text('1.1.1.1\n')
            flag.chmod(0o600)
            self.assertEqual(edge._public_engine(d, profile), '1.1.1.1')
            for value in (PUBLIC, PRIVATE, '10.0.0.1', '224.0.0.9', '0.0.0.0',
                          '1.1.1.1:123', 'edge.test', '1.1.1.1\n2.2.2.2', '::1'):
                flag.write_text(value)
                self.assertIsNone(edge._public_engine(d, profile))
            flag.write_text('1.1.1.1')
            flag.chmod(0o644)
            self.assertIsNone(edge._public_engine(d, profile))

    def test_tickets_without_network(self):
        with TemporaryDirectory() as tmp:
            d = Path(tmp)
            packages(d, 3789, 6)
            engine = edge.Engine(edge.Identity(self.client, False), 3789)
            token = b'B' * 32
            public.publish(d, 3789, PUBLIC, 25565, 'A' * 64, token, edge=engine)
            self.assertNotEqual(engine.token, token)
            for i in range(1, 7):
                with zipfile.ZipFile(d / f'seat-{i}.zip') as z:
                    wire = z.read('public.txt')
                self.assertLessEqual(len(wire), 352)
                self.assertEqual(wire.splitlines(), [
                    b'TABMP-PUBLIC-2', PUBLIC.encode(), b'25565', b'A' * 64,
                    base64.b64encode(token), PUBLIC.encode(), b'100.64.0.2',
                    b'25565', engine.identity.fingerprint.encode(), base64.b64encode(engine.token)])

    def network(self, exercise):
        try:
            with socket.socket() as s:
                s.bind((PRIVATE, 0))
            ports = port_pair()
        except PermissionError:
            self.skipTest('Local sockets unavailable')
        # Only the addresses used in this test are replaced. Production
        # configuration explicitly refuses loopback and wildcard addresses.
        cfg = edge.Profile(PUBLIC, PRIVATE, LOCAL, *ports)
        with patch.object(edge.Profile, 'read', return_value=cfg):
            asyncio.run(asyncio.wait_for(exercise(cfg), 25))

    def reverse(self, kind):
        # Give the hosts different public loopback addresses with the same
        # game port. Keep both real TLS contexts, pins and certificate roles.
        async def run(cfg):
            cfg = edge.Profile(LOCAL, cfg.edge, cfg.engine, cfg.game_port, cfg.link_port)

            def host(d, _):
                if d == self.server and kind == 'mismatch':
                    return '127.0.0.5'
                return PUBLIC_FIXTURE

            with patch.object(edge.Profile, 'read', return_value=cfg), patch.object(
                    edge, '_public_engine', side_effect=host), patch.object(
                    public, 'check_address'), patch.object(edge, 'note') as report:
                gateway, service = await self.fixture(cfg)
                try:
                    if kind == 'blocked':
                        with patch.object(gateway, 'callback', side_effect=ConnectionRefusedError()):
                            await self.exercise(cfg, gateway, kind)
                    else:
                        await self.exercise(cfg, gateway, kind)
                    await until(lambda: gateway.current is None)
                finally:
                    await edge._cancel([service])
                messages = [call.args[0] for call in report.call_args_list]
                self.assertEqual(messages.count('data path=public'), 2 if kind == 'enabled' else 0)
                self.assertEqual(messages.count('data path=netbird'), 2 if kind == 'enabled' else 4)

        self.network(run)

    @unittest.skipUnless(hasattr(asyncio, 'timeout'), 'Uses Python 3.11 cancellation')
    def test_public_backhaul_and_private_reconnect(self):
        self.reverse('enabled')

    def test_public_backhaul_unreachable(self):
        self.reverse('blocked')

    def test_refuse_mismatched_public_address(self):
        self.reverse('mismatch')

    def test_room_and_recovery(self):
        self.network(self.room)

    @unittest.skipUnless(ssl.HAS_ALPN, 'Requires TLS ALPN')
    def test_history_requires_both_paired_nodes_and_excludes_player_tls(self):
        async def negotiate(cfg):
            player = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
            player.load_verify_locations(cafile=str(self.server / 'cert.pem'))
            player.set_alpn_protocols([edge.HISTORY_ALPN])
            for legacy in ('engine', 'gateway', None):
                gateway, service = await self.fixture(cfg)
                engine = edge.Engine(edge.Identity(self.client, False), 3789)
                link = None
                try:
                    if legacy:
                        peer = engine if legacy == 'engine' else gateway
                        peer.identity.context.set_alpn_protocols([])
                    link = await engine.connect()
                    for end in (link, gateway.current):
                        tls = end.writer.get_extra_info('ssl_object')
                        self.assertEqual(tls.selected_alpn_protocol(), None if legacy else edge.HISTORY_ALPN)
                        self.assertEqual(end.codec._cache_bytes, (1 if legacy else 4) * 1024 * 1024)
                    _, out = await self.open_player(LOCAL, cfg.game_port, player)
                    try:
                        self.assertIsNone(out.get_extra_info('ssl_object').selected_alpn_protocol())
                    finally:
                        await edge._close(out)
                finally:
                    if link is not None:
                        await edge._close(link.writer)
                    await edge._cancel([service])

        self.network(negotiate)

    def test_only_authenticated_senders_get_congestion_preference(self):
        # Neither the original host connection, local bridge, invalid player
        # nor the gateway's reverse control stream is a downstream sender.
        with patch.object(edge, '_prefer_bbr', return_value=True), patch.object(
                edge, 'Downstream', autospec=True) as sender:
            self.network(self.room)
        hops = [c.args[1] for c in sender.call_args_list]
        self.assertTrue(all(c.args[2] is True for c in sender.call_args_list))
        self.assertEqual(len(hops), 10)
        self.assertEqual(hops.count('engine-to-edge'), 2)
        for via in ('public', 'netbird'):
            self.assertEqual(sum(h.startswith(f'edge-to-player path={via} channel=') for h in hops), 4)

    def test_missing_distribution_node_preserves_direct_rooms(self):
        self.network(self.without_node)

    def test_reject_different_engine(self):
        self.network(self.wrong_engine)

    async def fixture(self, cfg):
        gateway = edge.Gateway(edge.Identity(self.server, True), LOCAL)
        service = asyncio.create_task(gateway.serve())
        await asyncio.sleep(0)
        return gateway, service

    async def wrong_engine(self, cfg):
        gateway, service = await self.fixture(cfg)
        try:
            with TemporaryDirectory() as tmp:
                untrusted = identity(Path(tmp), 'engine', (25565, 25566))
                trust(untrusted, self.server)
                engine = edge.Engine(edge.Identity(untrusted, False), 3789)
                with self.assertRaises(edge.EXCEPTIONS):
                    await engine.start()
                self.assertIsNone(gateway.current)
                with self.assertRaises(OSError):
                    await asyncio.open_connection(PRIVATE, cfg.game_port)
        finally:
            await edge._cancel([service])

    async def open_player(self, ip, port, tls):
        return await asyncio.open_connection(ip, port, ssl=tls, server_hostname='tabmp-room')

    async def room(self, cfg):
        gateway, service = await self.fixture(cfg)
        try:
            await self.exercise(cfg, gateway)
            await until(lambda: gateway.current is None)
            for ip in (LOCAL, PRIVATE):
                with self.assertRaises(OSError):
                    await asyncio.open_connection(ip, cfg.game_port)
        finally:
            await edge._cancel([service])

    async def without_node(self, cfg):
        await self.exercise(cfg, None)

    async def exercise(self, cfg, gateway, reverse=None):
        arrivals = asyncio.Queue()
        backend = await asyncio.start_server(lambda r, w: arrivals.put_nowait((r, w)), LOCAL, 0)
        target = backend.sockets[0].getsockname()[1]
        ready = asyncio.get_running_loop().create_future()
        writers = []
        with TemporaryDirectory() as tmp:
            directory = Path(tmp)
            packages(directory, target, 6)
            (directory / 'room.log').write_bytes(b'')
            address, name, game_port = (PUBLIC_FIXTURE, PUBLIC_FIXTURE, cfg.game_port) if reverse else (LOCAL, PUBLIC, 0)
            main = asyncio.create_task(public.serve(
                address, name, game_port, target, directory, ready.set_result,
                invite_identity=self.original, password=b'Test', managed=True, unlimited=True,
                edge_identity=self.client))
            try:
                done, _ = await asyncio.wait([ready, main], return_when=asyncio.FIRST_COMPLETED)
                if main in done:
                    main.result()
                    self.fail('Room unexpectedly exited')
                port = ready.result()
                with zipfile.ZipFile(directory / 'seat-1.zip') as archive:
                    spec = archive.read('public.txt').splitlines()
                with zipfile.ZipFile(directory / 'invited' / 'seat-6.zip') as archive:
                    self.assertEqual(archive.read('public.txt').splitlines(), spec)
                self.assertEqual(spec[0], b'TABMP-PUBLIC-2' if gateway else b'TABMP-PUBLIC-1')
                # Public preflight and direct gameplay never require the second node.
                player, host = await self.open_player(address, port, self.direct_tls)
                writers.append(host)
                host.write(base64.b64decode(spec[4]) + b'direct')
                upstream, sim = await arrivals.get()
                writers.append(sim)
                self.assertEqual(await upstream.readexactly(6), b'direct')
                if gateway is None:
                    return
                expected = (4 if ssl.HAS_ALPN else 1) * 1024 * 1024
                self.assertEqual(gateway.current.codec._cache_bytes, expected)
                peer = gateway.current.writer.get_extra_info('peername')
                if reverse == 'enabled':
                    self.assertEqual(peer, (address, port))
                else:
                    self.assertEqual(peer[0], cfg.engine)
                key = base64.b64decode(spec[9])
                # A primary token cannot open a game connection here.
                bad, out = await self.open_player(PRIVATE, cfg.game_port, self.game_tls)
                writers.append(out)
                out.write(base64.b64decode(spec[4]))
                self.assertEqual(await bad.read(1), b'')
                self.assertTrue(arrivals.empty())

                async def join(i):
                    incoming, outgoing = await self.open_player(
                        PRIVATE if i % 2 else LOCAL, cfg.game_port, self.game_tls)
                    writers.append(outgoing)
                    # The first game bytes can arrive in the same TLS record.
                    outgoing.write(key + bytes([i]))
                    self.assertEqual(await incoming.readexactly(1), edge.ACCEPT)
                    origin, destination = await arrivals.get()
                    writers.append(destination)
                    self.assertEqual(await origin.readexactly(1), bytes([i]))
                    return incoming, outgoing, origin, destination

                seats = [await join(i) for i in range(6)]
                shared = os.urandom(21000)
                for i, (_, _, _, sender) in enumerate(seats):
                    sender.write(bytes([i]) + shared)
                for i, (receive, send, _, _) in enumerate(seats):
                    self.assertEqual(await receive.readexactly(21001), bytes([i]) + shared)
                    send.write(b'ACK' + bytes([i]))
                for i, (_, _, receive, _) in enumerate(seats):
                    self.assertEqual(await receive.readexactly(4), b'ACK' + bytes([i]))
                await edge._close(seats[2][1])
                self.assertEqual(await seats[2][2].read(1), b'')
                for i, (receive, _, _, sender) in enumerate(seats):
                    if i != 2:
                        sender.write(shared)
                        self.assertEqual(await receive.readexactly(len(shared)), shared)
                seats[2] = await join(2)
                previous = gateway.current
                previous.writer.transport.abort()
                await until(lambda: gateway.current is not None and gateway.current is not previous)
                # The data dictionary belongs to the old link. Invitations and
                # the original game ticket survive a transport interruption.
                self.assertEqual(gateway.current.writer.get_extra_info('peername')[0], cfg.engine)
                self.assertEqual(gateway.current.codec._cache_bytes, expected)
                after = await join(5)
                after[3].write(shared)
                self.assertEqual(await after[0].readexactly(len(shared)), shared)
                sim.write(b'same room')
                self.assertEqual(await player.readexactly(9), b'same room')
                self.assertFalse(main.done())
            finally:
                await edge._cancel([main])
                backend.close()
                await backend.wait_closed()
                await asyncio.gather(*(edge._close(w) for w in writers))


if __name__ == '__main__':
    unittest.main()
