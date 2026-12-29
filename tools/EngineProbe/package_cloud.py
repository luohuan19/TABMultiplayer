"""Stage the matching room launcher, Mod and server files under CloudRoom/."""

import argparse
import hashlib
import ipaddress
import os
from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory
from zipfile import BadZipFile, ZIP_DEFLATED, ZipFile, ZipInfo

from authority import PROGRAM
from prepare import prepare


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
IMPORT_TOOLS = ('cloud-prepare.sh', 'cloud_archive.py')
EDGE_TOOLS = ('edge_link.py', 'edge_codec.py')
SCRIPTS = ('room.py', 'room_bridge.py', 'public_room.py', 'run-headless.sh', 'check_replay.py',
           'rates.py', 'roundtrip.py', 'continuation.py', 'authority.py', 'benchmark.py',
           'extend.py', 'select_runtime.py', *IMPORT_TOOLS, *EDGE_TOOLS)
NOTICES = ('README.zh-CN.md', 'licenses/Harmony.txt', 'licenses/Mono.Cecil.txt')
FILES = (*PROGRAM, 'JoinRoom.exe', *SCRIPTS, *NOTICES, 'LICENSE')
DIRECT_FILES = tuple(name for name in FILES if name not in EDGE_TOOLS)
LEGACY_FILES = tuple(name for name in DIRECT_FILES if name not in IMPORT_TOOLS)


def sums(files):
    return [f'{hashlib.sha256(files[name]).hexdigest()}  {name}' for name in FILES if name in files]


def read_room(path):
    """Require the complete room payload and never extract arbitrary ZIP paths."""
    with ZipFile(path) as archive:
        # An existing v3.6 room can still be joined. New imports need both tools.
        names = FILES if any(n in archive.namelist() for n in EDGE_TOOLS) else (
            DIRECT_FILES if any(n in archive.namelist() for n in IMPORT_TOOLS) else LEGACY_FILES)
        if sorted(archive.namelist()) != sorted((*names, 'SHA256SUMS')):
            raise ValueError('Unexpected, duplicate or missing file in the room ZIP')
        if any(not 0 < item.file_size <= 16 * 1024 * 1024 for item in archive.infolist()):
            raise ValueError('Invalid room file size')
        files = {name: archive.read(name) for name in names}
        manifest = archive.read('SHA256SUMS')
    if sorted(manifest.decode('ascii').splitlines()) != sorted(sums(files)):
        raise ValueError('Room ZIP does not match SHA256SUMS')
    files['SHA256SUMS'] = manifest
    return files


def check_room_generation(files):
    # Guard against accidentally mixing trusted builds when reusing a ZIP.
    # Both .NET assemblies define NativeRecall in their metadata string
    # heaps. The server must also understand the corresponding seat receipts.
    # The launcher still checks the actual types and the server's exact MVID.
    markers = (b'NativeRecall\0' in files['JoinRoom.exe'],
               b'NativeRecall\0' in files['TABMP.Multiplayer.dll'],
               b'NativePacket\0' in files['TABMP.Multiplayer.dll'],
               b'nativeOffline=' in files['room.py'])
    if any(markers) and not all(markers):
        raise ValueError('Mixed native and legacy CloudRoom files. Use the complete ZIP from the same build.')
    return all(markers)


def build_room():
    # The unmodified launcher and its own DLL stay in the main package.
    # Only this private source copy has the authority hooks installed.
    lab = prepare(ROOT)
    try:
        launcher = lab / 'mod' / 'TABMP.LS2.Launcher'
        for project in (launcher / 'TABMP.LS2.Launcher.csproj', HERE / 'JoinRoom.csproj'):
            subprocess.run(['dotnet', 'build', project, '-c', 'Release', '-nologo', '-v', 'q'],
                           cwd=ROOT, check=True)
        binary = launcher / 'bin' / 'Release' / 'net48'
        # Never recursively copy the build directory. It can contain game references.
        files = {name: (binary / name).read_bytes() for name in PROGRAM}
        files['JoinRoom.exe'] = (HERE / 'bin/Release/net48/JoinRoom.exe').read_bytes()
    finally:
        shutil.rmtree(lab)
    files['LICENSE'] = (ROOT / 'LICENSE').read_bytes().replace(b'\r\n', b'\n')
    for name in (*SCRIPTS, *NOTICES):
        files[name] = (HERE / name).read_bytes().replace(b'\r\n', b'\n')
    files['SHA256SUMS'] = ('\n'.join(sums(files)) + '\n').encode('ascii')
    return files


def write_room(path, files):
    with ZipFile(path, 'w', compression=ZIP_DEFLATED) as archive:
        for name in (*FILES, 'SHA256SUMS'):
            entry = ZipInfo(name)
            entry.create_system = 3
            entry.external_attr = (0o100755 if name.endswith('.sh') else 0o100644) << 16
            archive.writestr(entry, files[name], compress_type=ZIP_DEFLATED)


def read_profile(path):
    with path.open('rb') as stream:
        raw = stream.read(321)
    if len(raw) > 320:
        raise ValueError('Invalid RoomServer.txt')
    # Windows PowerShell 5.1 writes a BOM for Set-Content -Encoding UTF8
    # and UTF-16LE for Out-File. Keep the profile shipped to the launcher
    # byte-for-byte canonical even when the operator used these commands.
    data = raw.decode('utf-16' if raw.startswith(b'\xff\xfe') else 'utf-8-sig')
    data = data.replace('\r\n', '\n').encode('ascii')
    if not data.endswith(b'\n'):
        data += b'\n'
    match = re.fullmatch(rb'TABMP-SERVER-1\n([0-9.]{7,15})\n([1-9][0-9]{0,4})\n[A-F0-9]{64}\n', data)
    if not match or int(match[2]) > 65535:
        raise ValueError('Invalid RoomServer.txt')
    ip = ipaddress.IPv4Address(match[1].decode('ascii'))
    if (str(ip).encode() != match[1] or not ip.is_global or ip.is_multicast or ip.is_reserved
            or str(ip).startswith(('192.0.0.', '192.88.99.'))):
        raise ValueError('Expected a public IPv4 address in RoomServer.txt')
    return data


def stage(output, room_zip=None, server_config=None, entry_public=None):
    profile = read_profile(server_config) if server_config else None
    entry = None
    if entry_public is not None:
        if not profile:
            raise ValueError('A public entry requires the original RoomServer.txt')
        addr = ipaddress.IPv4Address(entry_public)
        if (str(addr) != entry_public or not addr.is_global or addr.is_multicast or addr.is_reserved
                or entry_public.startswith(('192.0.0.', '192.88.99.'))
                or entry_public.encode() == profile.splitlines()[1]):
            raise ValueError('Expected a distinct public IPv4 address for the distribution node')
        entry = (entry_public + '\n').encode('ascii')
    if not all((output / name).is_file() for name in PROGRAM):
        raise ValueError('Build the normal Mod and launcher before adding CloudRoom')
    destination = output / 'CloudRoom'
    if destination.exists() or destination.is_symlink():
        raise FileExistsError(f'Use a fresh staging directory, {destination} already exists')
    with TemporaryDirectory(dir=output.parent) as work:
        if room_zip is None:
            # Ship these exact bytes to the server. A separate build of the
            # same sources can still have a different module version ID.
            archive = Path(work) / 'room.zip'
            write_room(archive, build_room())
            files = read_room(archive)
            if not check_room_generation(files):
                raise ValueError('Expected native CloudRoom components from this build')
            room_zip = output.with_name(output.name + '-room.zip')
            archive.replace(room_zip)
        else:
            files = read_room(room_zip)
            if not check_room_generation(files):
                print('Using the explicitly supplied legacy CloudRoom ZIP. Native rooms require the matching native build.')
        staging = Path(work) / 'CloudRoom'
        for name, data in files.items():
            file = staging / name
            file.parent.mkdir(parents=True, exist_ok=True)
            file.write_bytes(data)
            if name.endswith('.sh'):
                file.chmod(0o755)
        if profile:
            (staging / 'RoomServer.txt').write_bytes(profile)
        if entry:
            (staging / 'RoomEntry.txt').write_bytes(entry)
        # Client-side reports have no role on a running server. Keep the
        # exact room ZIP and manifest intact, including for earlier builds.
        if b'FiveSeatExport\0' in files['JoinRoom.exe']:
            reports = staging / 'FiveSeatCheck'
            reports.mkdir()
            for name in ('five_seats.py', 'verify_native.py', 'room_timing.py'):
                (reports / name).write_bytes((HERE / name).read_bytes())
            (reports / 'README-zh-CN.md').write_bytes((ROOT / 'docs/windows-five.zh-CN.md').read_bytes())
        staging.rename(destination)
    return room_zip


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('output', type=Path, help='Freshly assembled normal Mod directory')
    parser.add_argument('--room-zip', type=Path, help='Reuse the trusted ZIP from a matching server build')
    parser.add_argument('--server-config', type=Path, default=os.environ.get('TABMP_ROOM_SERVER_CONFIG') or None,
                        help='Include a trusted RoomServer.txt in the client only')
    parser.add_argument('--entry-public', default=os.environ.get('TABMP_ROOM_ENTRY_PUBLIC') or None,
                        help='Prefer this paired public IPv4 for room invitations, retaining the original TLS pin')
    args = parser.parse_args()
    try:
        room = stage(args.output, args.room_zip, args.server_config, args.entry_public)
        print(f'CloudRoom staged from {room}')
        if not args.server_config:
            print('Room number invitations are disabled. Set TABMP_ROOM_SERVER_CONFIG to a trusted '
                  'RoomServer.txt before packaging to enable them.')
    except (OSError, ValueError, BadZipFile, subprocess.CalledProcessError) as error:
        parser.error(str(error))


if __name__ == '__main__':
    main()
