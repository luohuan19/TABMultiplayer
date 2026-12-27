"""Exercise the two independent room identities without opening sockets."""

import os
from pathlib import Path
import shutil
import ssl
import stat
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


SCRIPT = Path(__file__).resolve().with_name('init-edge.sh')
ADDRESSES = ('8.8.8.8', '100.64.1.7', '100.127.1.9')


def issue(role, directory, *args, env=None):
    return subprocess.run(['bash', SCRIPT, role, directory, *args], timeout=45,
                          stdin=subprocess.DEVNULL, capture_output=True, env=env)


def connect(server, client, hostname):
    # Pass TLS records between two memory BIOs. Both sides use only the
    # manually installed peer certificate, without system trust stores.
    incoming, outgoing = ssl.MemoryBIO(), ssl.MemoryBIO()
    server_in, server_out = ssl.MemoryBIO(), ssl.MemoryBIO()
    left = client.wrap_bio(incoming, outgoing, server_hostname=hostname)
    right = server.wrap_bio(server_in, server_out, server_side=True)
    for _ in range(12):
        done = True
        for side, source, dest in ((left, outgoing, server_in), (right, server_out, incoming)):
            try:
                side.do_handshake()
            except ssl.SSLWantReadError:
                done = False
            if source.pending:
                dest.write(source.read())
        if done:
            return left.getpeercert(True), right.getpeercert(True)
    raise AssertionError('TLS handshake did not finish')


@skipUnless(os.name == 'posix' and shutil.which('bash') and shutil.which('openssl'),
            'Requires Bash, OpenSSL and POSIX file permissions')
class EdgeIdentityTest(TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def create(self, role, *ports):
        directory = self.root / ('local ' + role) / 'room-edge-v4'
        directory.parent.mkdir()
        result = issue(role, directory, *ADDRESSES, *ports)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertNotIn(b'PRIVATE KEY', result.stdout + result.stderr)
        self.assertEqual(stat.S_IMODE(directory.stat().st_mode), 0o700)
        self.assertEqual({p.name for p in directory.iterdir()}, {'key.pem', 'cert.pem', 'profile.txt'})
        for p in directory.iterdir():
            self.assertEqual(p.stat().st_uid, os.getuid())
            self.assertEqual(stat.S_IMODE(p.stat().st_mode), 0o600)
        return directory

    def test_profiles_and_mutual_tls(self):
        gateway, engine = self.create('gateway'), self.create('engine')
        profile = b'TABMP-EDGE-1\n8.8.8.8\n100.64.1.7\n100.127.1.9\n25565\n25566\n'
        certs, keys = [], []
        for own, peer, dns, purpose in ((gateway, engine, 'tabmp-room', 'sslserver'),
                                        (engine, gateway, 'tabmp-engine', 'sslclient')):
            self.assertEqual((own / 'profile.txt').read_bytes(), profile)
            cert = own / 'cert.pem'
            certs.append(ssl.PEM_cert_to_DER_cert(cert.read_text(encoding='ascii')))
            keys.append(subprocess.check_output(['openssl', 'x509', '-in', cert, '-noout', '-pubkey']))
            subprocess.run(['openssl', 'verify', '-x509_strict', '-trusted', cert, '-purpose', purpose,
                            '-verify_hostname', dns, cert], check=True, capture_output=True)
            dates = subprocess.check_output(['openssl', 'x509', '-in', cert, '-noout', '-dates'], text=True)
            start, end = (ssl.cert_time_to_seconds(line.split('=', 1)[1]) for line in dates.splitlines())
            self.assertEqual(end - start, 825 * 86400)
            shutil.copy(cert, peer / 'peer.pem')
        self.assertNotEqual(keys[0], keys[1])
        for version in (ssl.TLSVersion.TLSv1_2, ssl.TLSVersion.TLSv1_3):
            server = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            client = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
            for context, identity in ((server, gateway), (client, engine)):
                context.minimum_version = context.maximum_version = version
                context.load_cert_chain(identity / 'cert.pem', identity / 'key.pem', password=b'')
                context.verify_mode = ssl.CERT_REQUIRED
                context.load_verify_locations(identity / 'peer.pem')
            for host in ('tabmp-room', ADDRESSES[0]):
                self.assertEqual(connect(server, client, host), tuple(certs))
            with self.assertRaises(ssl.SSLCertVerificationError):
                connect(server, client, ADDRESSES[1])
            stranger = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
            stranger.load_verify_locations(engine / 'cert.pem')
            with self.assertRaises(ssl.SSLCertVerificationError):
                connect(server, stranger, 'tabmp-room')

    def test_custom_ports_no_overwrite(self):
        directory = self.create('engine', '25000', '25001')
        self.assertTrue((directory / 'profile.txt').read_bytes().endswith(b'\n25000\n25001\n'))
        before = {p.name: p.read_bytes() for p in directory.iterdir()}
        self.assertNotEqual(issue('gateway', directory, *ADDRESSES).returncode, 0)
        self.assertEqual({p.name: p.read_bytes() for p in directory.iterdir()}, before)
        link = self.root / 'reserved'
        link.symlink_to(self.root / 'missing')
        self.assertNotEqual(issue('engine', link, *ADDRESSES).returncode, 0)
        self.assertTrue(link.is_symlink())
        self.assertFalse(link.exists())

    def test_reject_invalid_configuration(self):
        directory = self.root / 'new'
        public, gateway, engine = ADDRESSES
        for args in ((), ('10.0.0.1', gateway, engine), ('224.1.1.1', gateway, engine),
                     (public, engine, engine), (public, '100.63.255.255', engine),
                     (public, gateway, '100.128.0.1'), (public, gateway, '100.64.1.2\n3'),
                     (*ADDRESSES, '25566'), (*ADDRESSES, '0'), (*ADDRESSES, '02000'),
                     (*ADDRESSES, '123', '65536'), (*ADDRESSES, '1', '2', '3')):
            with self.subTest(args=args):
                self.assertNotEqual(issue('engine', directory, *args).returncode, 0)
                self.assertFalse(directory.exists())
        self.assertNotEqual(issue('invalid', directory, *ADDRESSES).returncode, 0)
        self.assertFalse(directory.exists())

    def test_failed_generation_can_retry(self):
        fake = self.root / 'openssl'
        fake.write_text('#!/bin/sh\necho incomplete > key.pem\nexit 1\n', encoding='ascii')
        fake.chmod(0o700)
        env = dict(os.environ, PATH=str(self.root) + os.pathsep + os.environ['PATH'])
        directory = self.root / 'room-edge-v4'
        self.assertNotEqual(issue('gateway', directory, *ADDRESSES, env=env).returncode, 0)
        self.assertFalse(directory.exists())
        self.assertEqual(issue('gateway', directory, *ADDRESSES, '25000').returncode, 0)
        self.assertTrue((directory / 'profile.txt').read_bytes().endswith(b'\n25000\n25566\n'))
