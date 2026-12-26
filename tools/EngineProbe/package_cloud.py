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
SCRIPTS = ('room.py', 'room_bridge.py', 'public_room.py', 'run-headless.sh', 'check_replay.py',
           'rates.py', 'roundtrip.py', 'continuation.py', 'authority.py', 'benchmark.py',
           'extend.py', 'select_runtime.py', *IMPORT_TOOLS)
NOTICES = ('README.zh-CN.md', 'licenses/Harmony.txt', 'licenses/Mono.Cecil.txt')
FILES = (*PROGRAM, 'JoinRoom.exe', *SCRIPTS, *NOTICES, 'LICENSE')
LEGACY_FILES = tuple(name for name in FILES if name not in IMPORT_TOOLS)


def sums(files):
    return [f'{hashlib.sha256(files[name]).hexdigest()}  {name}' for name in FILES if name in files]


def read_room(path):
    """Require the complete room payload and never extract arbitrary ZIP paths."""
    with ZipFile(path) as archive:
        # An existing v3.6 room can still be joined. New imports need both tools.
        names = FILES if any(n in archive.namelist() for n in IMPORT_TOOLS) else LEGACY_FILES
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
        data = stream.read(161)
    match = re.fullmatch(rb'TABMP-SERVER-1\n([0-9.]{7,15})\n([1-9][0-9]{0,4})\n[A-F0-9]{64}\n', data)
    if not match or int(match[2]) > 65535:
        raise ValueError('Invalid RoomServer.txt')
    ip = ipaddress.IPv4Address(match[1].decode('ascii'))
    if (str(ip).encode() != match[1] or not ip.is_global or ip.is_multicast or ip.is_reserved
            or str(ip).startswith(('192.0.0.', '192.88.99.'))):
        raise ValueError('Expected a public IPv4 address in RoomServer.txt')
    return data


def stage(output, room_zip=None, server_config=None):
    profile = read_profile(server_config) if server_config else None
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
            room_zip = output.with_name(output.name + '-room.zip')
            archive.replace(room_zip)
        else:
            files = read_room(room_zip)
        staging = Path(work) / 'CloudRoom'
        for name, data in files.items():
            file = staging / name
            file.parent.mkdir(parents=True, exist_ok=True)
            file.write_bytes(data)
            if name.endswith('.sh'):
                file.chmod(0o755)
        if profile:
            (staging / 'RoomServer.txt').write_bytes(profile)
        staging.rename(destination)
    return room_zip


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('output', type=Path, help='Freshly assembled normal Mod directory')
    parser.add_argument('--room-zip', type=Path, help='Reuse the trusted ZIP from a matching server build')
    parser.add_argument('--server-config', type=Path, default=os.environ.get('TABMP_ROOM_SERVER_CONFIG') or None,
                        help='Include a trusted RoomServer.txt in the client only')
    args = parser.parse_args()
    try:
        room = stage(args.output, args.room_zip, args.server_config)
        print(f'CloudRoom staged from {room}')
    except (OSError, ValueError, BadZipFile, subprocess.CalledProcessError) as error:
        parser.error(str(error))


if __name__ == '__main__':
    main()
