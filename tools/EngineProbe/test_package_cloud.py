"""Check the distribution boundary without a game install, Go or .NET."""

import hashlib
import os
from pathlib import Path
import ssl
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase
from unittest.mock import patch
from zipfile import ZipFile

import package_cloud as package


class CloudPackageTest(TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.output = self.root / '普通 Mod'
        self.output.mkdir()
        for name in package.PROGRAM:
            (self.output / name).write_bytes(b'normal')
        self.destination = self.output / 'CloudRoom'
        self.archive = self.root / 'server room.zip'
        self.files = {name: name.encode() for name in package.FILES}
        self.files['SHA256SUMS'] = b''.join(
            hashlib.sha256(data).hexdigest().encode() + b'  ' + name.encode() + b'\n'
            for name, data in sorted(self.files.items()))

    def assertPayload(self, expected):
        self.assertEqual({path.relative_to(self.destination).as_posix(): path.read_bytes()
                          for path in self.destination.rglob('*') if path.is_file()}, expected)
        for name in package.PROGRAM:
            self.assertEqual((self.output / name).read_bytes(), b'normal')

    def test_five_seat_checks_are_client_only(self):
        self.files['JoinRoom.exe'] += b'\0FiveSeatExport\0'
        self.files['SHA256SUMS'] = ('\n'.join(package.sums(self.files)) + '\n').encode('ascii')
        package.write_room(self.archive, self.files)
        package.stage(self.output, self.archive)
        self.assertEqual(package.read_room(self.archive), self.files)
        self.assertPayload(self.files | {
            'FiveSeatCheck/five_seats.py': (package.HERE / 'five_seats.py').read_bytes(),
            'FiveSeatCheck/verify_native.py': (package.HERE / 'verify_native.py').read_bytes(),
            'FiveSeatCheck/room_timing.py': (package.HERE / 'room_timing.py').read_bytes(),
            'FiveSeatCheck/README-zh-CN.md': (package.ROOT / 'docs/windows-five.zh-CN.md').read_bytes(),
        })

    def test_reuse_trusted_payload_without_building(self):
        package.write_room(self.archive, self.files)
        with patch.object(package, 'build_room', side_effect=AssertionError):
            package.stage(self.output, self.archive)
        self.assertPayload(self.files)
        with self.assertRaises(FileExistsError):
            package.stage(self.output, self.archive)
        self.assertPayload(self.files)

    def test_issuer_and_public_profile_client_only(self):
        tools = self.root / 'tabmp-check/tools'
        tools.mkdir(parents=True)
        issue = ['bash', package.HERE / 'init-room-identity.sh', '8.8.8.8', '25565']
        env = dict(os.environ, HOME=str(self.root))
        subprocess.run(issue, check=True, env=env, capture_output=True)
        directory = tools / 'room-identity-v39'
        profile = directory / 'RoomServer.txt'
        cert = ssl.PEM_cert_to_DER_cert((directory / 'cert.pem').read_text())
        pin = hashlib.sha256(cert).hexdigest().upper()
        self.assertEqual((directory / 'key.pem').stat().st_mode & 0o777, 0o600)
        self.assertNotEqual(subprocess.run(issue, env=env, capture_output=True).returncode, 0)
        data = f'TABMP-SERVER-1\n8.8.8.8\n25565\n{pin}\n'.encode()
        self.assertEqual(package.read_profile(profile), data)
        package.write_room(self.archive, self.files)
        for bad in (data + b'extra', data.replace(b'8.8.8.8', b'127.0.0.1'),
                    data.replace(b'25565', b'65536'), data.lower(), b'x' * 2048):
            profile.write_bytes(bad)
            with self.assertRaises(ValueError):
                package.stage(self.output, self.archive, profile)
            self.assertFalse(self.destination.exists())
        profile.write_bytes(data)
        package.stage(self.output, self.archive, profile)
        self.assertPayload(dict(self.files, **{'RoomServer.txt': data}))
        self.assertEqual(package.read_room(self.archive), self.files)

    def test_older_server_requires_neither_import_tool(self):
        files = {name: self.files[name] for name in package.LEGACY_FILES}
        for partial in (True, False):
            if partial:
                files['cloud_archive.py'] = b'partial'
            else:
                del files['cloud_archive.py']
            files['SHA256SUMS'] = ('\n'.join(package.sums(files)) + '\n').encode('ascii')
            with ZipFile(self.archive, 'w') as archive:
                for name, data in files.items():
                    archive.writestr(name, data)
            if partial:
                with self.assertRaises(ValueError):
                    package.stage(self.output, self.archive)
            else:
                package.stage(self.output, self.archive)
                self.assertPayload(files)

    def test_optional_entry_has_no_credentials_and_does_not_replace_primary(self):
        profile = self.root / 'RoomServer.txt'
        data = b'TABMP-SERVER-1\n8.8.8.8\n25565\n' + b'AB' * 32 + b'\n'
        profile.write_bytes(data)
        package.write_room(self.archive, self.files)
        with self.assertRaises(ValueError):
            package.stage(self.output, self.archive, entry_public='1.1.1.1')
        for bad in ('', '1.1.1.1\n', '8.8.8.8', '1.1.1.1:25565', '127.0.0.1',
                    '10.0.0.1', '224.0.0.1', '100.64.0.2', '::1', '192.0.0.9'):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                package.stage(self.output, self.archive, profile, bad)
            self.assertFalse(self.destination.exists())
        package.stage(self.output, self.archive, profile, '1.1.1.1')
        self.assertPayload(self.files | {'RoomEntry.txt': b'1.1.1.1\n', 'RoomServer.txt': data})
        self.assertEqual(package.read_room(self.archive), self.files)

    def test_windows_powershell_profile_is_canonicalized_before_staging(self):
        profile = self.root / 'RoomServer.txt'
        data = 'TABMP-SERVER-1\n8.8.8.8\n25565\n' + 'AB' * 32 + '\n'
        crlf = data.replace('\n', '\r\n')
        for raw in (crlf.encode(), crlf.encode('utf-8-sig'), crlf.rstrip().encode(),
                    b'\xff\xfe' + crlf.encode('utf-16le')):
            profile.write_bytes(raw)
            self.assertEqual(package.read_profile(profile), data.encode())
        package.write_room(self.archive, self.files)
        package.stage(self.output, self.archive, profile)
        self.assertPayload(dict(self.files, **{'RoomServer.txt': data.encode()}))
        for raw in ((crlf + '\r\n').encode(), data.replace('\n', '\r').encode(),
                    crlf.encode('utf-16le'), b'\xff\xfe' + crlf.encode('utf-16le') + b'\0',
                    (crlf + 'unexpected').encode('utf-8-sig')):
            profile.write_bytes(raw)
            with self.assertRaises(ValueError):
                package.read_profile(profile)

    def test_reject_incomplete_tampered_or_unexpected_files_before_staging(self):
        missing = self.files.copy()
        del missing['JoinRoom.exe']
        for files in [missing, self.files | {'JoinRoom.exe': b'altered'},
                      self.files | {'seat-1.zip': b'ticket'},
                      self.files | {'../outside': b'outside'}]:
            with self.subTest(names=set(self.files) ^ set(files)):
                with ZipFile(self.archive, 'w') as archive:
                    for name, data in files.items():
                        archive.writestr(name, data)
                with self.assertRaises(ValueError):
                    package.stage(self.output, self.archive)
                self.assertFalse(self.destination.exists())
                self.assertFalse((self.output / 'outside').exists())

    def test_reuse_legacy_files_as_build_input_but_stage_only_complete_generations(self):
        package.write_room(self.archive, self.files)
        files = package.read_room(self.archive)
        native = {'JoinRoom.exe': b'MZ..NativeRecall\0',
                  'TABMP.Multiplayer.dll': b'MZ..NativeRecall\0NativePacket\0',
                  'room.py': (package.HERE / 'room.py').read_bytes()}
        for old in native:
            mixed = {**files, **native, old: files[old]}
            mixed['SHA256SUMS'] = ('\n'.join(package.sums(mixed)) + '\n').encode('ascii')
            package.write_room(self.archive, mixed)
            self.assertEqual(package.read_room(self.archive), mixed)
            with self.assertRaisesRegex(ValueError, 'Mixed native'):
                package.stage(self.output, self.archive)
            self.assertFalse(self.destination.exists())
        files.update(native)
        files['SHA256SUMS'] = ('\n'.join(package.sums(files)) + '\n').encode('ascii')
        package.write_room(self.archive, files)
        package.stage(self.output, self.archive)
        self.assertPayload(files)

    def test_source_build_exports_only_matching_files(self):
        lab = self.root / 'isolated'
        here = self.root / 'tools' / 'EngineProbe'
        for name in (*package.SCRIPTS, *package.NOTICES):
            file = here / name
            file.parent.mkdir(parents=True, exist_ok=True)
            file.write_bytes((package.HERE / name).read_bytes())

        def fake_dotnet(args, cwd, check):
            project = args[2]
            target = project.parent / 'bin/Release/net48'
            target.mkdir(parents=True)
            for name in (('JoinRoom.exe',) if project.name == 'JoinRoom.csproj' else package.PROGRAM):
                (target / name).write_bytes(b'cloud\0NativeRecall\0NativePacket\0')
            (target / 'DXVision.woven.dll').write_bytes(b'game')
            (target / 'seat-1.zip').write_bytes(b'private')

        with patch.object(package, 'HERE', here), patch.object(package, 'prepare', return_value=lab), \
                patch.object(package.subprocess, 'run', side_effect=fake_dotnet):
            package.stage(self.output)
        server = self.root / (self.output.name + '-room.zip')
        files = package.read_room(server)
        self.assertPayload(files)
        self.assertEqual(files['TABMP.Multiplayer.dll'], b'cloud\0NativeRecall\0NativePacket\0')
        self.assertNotIn('DXVision.woven.dll', files)
        self.assertNotIn('seat-1.zip', files)
        self.assertFalse(lab.exists())
        with ZipFile(server) as archive:
            self.assertTrue(archive.getinfo('run-headless.sh').external_attr >> 16 & 0o100)
            self.assertTrue(archive.getinfo('cloud-prepare.sh').external_attr >> 16 & 0o100)
