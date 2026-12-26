"""Receive a host's save pair or new-game settings and return snapshots over SSH."""

import os
from pathlib import Path
import re
import shutil
import stat
import struct
import sys
import tempfile
import unicodedata
import zipfile


PAIR = ('session.zxsav', 'session.zxcheck')
UPLOAD = (*PAIR, 'slot.txt')
MIB = 1024 * 1024
MAX_FILE = 128 * MIB
MAX_RAW = 256 * MIB - 288
MAX_ZIP = 258 * MIB
MAX_STEM = 255 - len('.zxcheck')
MAX_SETTINGS = 2048
SETTINGS = ('name', 'theme', 'seed', 'duration', 'population', 'scale', 'spread', 'types', 'extras', 'quick')
CHOICES = {
    'theme': '123456', 'duration': '0123', 'population': '012345', 'scale': '45678',
    'spread': '012', 'types': '01', 'extras': '01', 'quick': '012',
}
DEVICE = re.compile(r'CON|PRN|AUX|NUL|CLOCK\$|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³]', re.I)


def validate_settings(data):
    """Parse the exact GUI format without treating any value as a shell argument."""
    if not 0 < len(data) <= MAX_SETTINGS:
        raise ValueError('Invalid settings size')
    lines = data.decode('utf-8').split('\n')
    if len(lines) != len(SETTINGS) + 1 or lines[-1]:
        raise ValueError('Expected one LF-terminated line per setting')
    settings = {}
    for key, line in zip(SETTINGS, lines):
        field, sep, value = line.partition('=')
        if field != key or not sep:
            raise ValueError('Unexpected setting')
        settings[key] = value
    # Match the launcher's Char.IsLetterOrDigit check on UTF-16 characters.
    name = settings['name']
    if (not 1 <= len(name) <= 16 or name != name.strip(' ')
            or any(ord(c) > 0xffff or not (c.isalpha() or c.isdecimal() or c in ' -') for c in name)):
        raise ValueError('Invalid colony name')
    seed = settings['seed']
    if seed and (not re.fullmatch(r'-?[0-9]{1,10}', seed) or not -2147483648 <= int(seed) <= 2147483647):
        raise ValueError('Invalid map seed')
    for key, choices in CHOICES.items():
        if len(settings[key]) != 1 or settings[key] not in choices:
            raise ValueError('Invalid game option')
    return settings


def new_room(destination, input_stream):
    data = input_stream.read(MAX_SETTINGS + 1)
    validate_settings(data)
    destination = _path(destination)
    destination.mkdir(mode=0o700)
    try:
        with (destination / 'settings.txt').open('xb') as target:
            os.fchmod(target.fileno(), 0o600)
            target.write(data)
    except BaseException:
        shutil.rmtree(destination)
        raise


def validate_slot(data):
    """Keep the exact original stem. Wine and Windows must both accept it."""
    name = data.decode('utf-8')
    if (not name or len(data) > MAX_STEM or len(name.encode('utf-16-le')) > 2 * MAX_STEM
            or name != name.strip() or name.endswith('.')
            or any(not c.isprintable() and unicodedata.category(c) != 'Zs' for c in name)
            or any(c in name for c in '<>:"/\\|?*')
            or DEVICE.fullmatch(name.split('.', 1)[0].rstrip(' '))):
        raise ValueError('Invalid save slot')
    return name


def _path(path):
    path = Path(path)
    if '..' in path.parts or any(p.is_symlink() for p in (path, *path.parents)):
        raise ValueError('Expected a private directory')
    return path


def _copy(source, target, maximum):
    size = 0
    while True:
        chunk = source.read(min(65536, maximum - size + 1))
        if not chunk:
            return size
        size += len(chunk)
        if size > maximum:
            raise ValueError('Save transfer too large')
        target.write(chunk)


def _check_directory(stream, size):
    # The GUI writes a single-volume, classic ZIP with no archive comment.
    # Cap the directory before ZipFile allocates a ZipInfo for every entry.
    end = struct.Struct('<4s4H2IH')
    if size < end.size + 20:
        raise ValueError('Missing ZIP directory')
    stream.seek(size - end.size - 20)
    locator = stream.read(20)
    magic, disk, first, count, total, length, offset, comment = end.unpack(stream.read(end.size))
    if (locator.startswith(b'PK\x06\x07') or magic != b'PK\x05\x06' or disk or first or comment
            or count != len(UPLOAD) or total != count or length > 4096
            or offset + length != size - end.size):
        raise ValueError('Invalid ZIP directory')


def _members(archive):
    entries = archive.infolist()
    if (len(entries) != len(UPLOAD) or {e.filename for e in entries} != set(UPLOAD)
            or any(e.orig_filename != e.filename for e in entries)
            or min(e.header_offset for e in entries) != 0):
        raise ValueError('Expected one save pair and one slot')
    remaining = MAX_RAW
    for entry in entries:
        maximum = MAX_STEM if entry.filename == 'slot.txt' else MAX_FILE
        # DOS directory/reparse points and Unix non-regular files are invalid.
        if (entry.external_attr & 0x410 or stat.S_IFMT(entry.external_attr >> 16) not in (0, stat.S_IFREG)
                or entry.flag_bits & 1 or entry.compress_type not in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED)
                or not 0 < entry.file_size <= min(remaining, maximum)
                or not 0 < entry.compress_size <= MAX_ZIP
                or (entry.compress_type == zipfile.ZIP_STORED and entry.file_size != entry.compress_size)):
            raise ValueError('Invalid save entry')
        remaining -= entry.file_size
    return entries


def upload(destination, input_stream):
    """Consume one bounded ZIP into a new private directory, never an existing one."""
    destination = _path(destination)
    destination.mkdir(mode=0o700)
    try:
        with tempfile.TemporaryFile(dir=destination) as compressed:
            size = _copy(input_stream, compressed, MAX_ZIP)
            _check_directory(compressed, size)
            with zipfile.ZipFile(compressed) as archive:
                for entry in _members(archive):
                    path = destination / entry.filename
                    with archive.open(entry) as source, path.open('xb') as target:
                        os.fchmod(target.fileno(), 0o600)
                        if _copy(source, target, entry.file_size) != entry.file_size:
                            raise ValueError('Truncated save entry')
                validate_slot((destination / 'slot.txt').read_bytes())
    except BaseException:
        shutil.rmtree(destination)
        raise


def send(source, output_stream):
    """Return only the two fixed TABMP_Rec files, without logs or slot metadata."""
    source = _path(source)
    remaining = MAX_RAW
    # Finish validating and packing both inputs before writing to SSH stdout.
    with tempfile.TemporaryFile() as compressed:
        with zipfile.ZipFile(compressed, 'w', zipfile.ZIP_DEFLATED, compresslevel=1) as archive:
            for name in PAIR:
                fd = os.open(source / name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
                with os.fdopen(fd, 'rb') as stream:
                    info = os.fstat(fd)
                    if (not stat.S_ISREG(info.st_mode) or info.st_nlink != 1
                            or not 0 < info.st_size <= min(MAX_FILE, remaining)):
                        raise ValueError('Invalid save file')
                    remaining -= info.st_size
                    with archive.open('TABMP_Rec' + Path(name).suffix, 'w') as target:
                        if _copy(stream, target, info.st_size) != info.st_size:
                            raise ValueError('Save file changed during transfer')
        if compressed.tell() > MAX_ZIP:
            raise ValueError('Save transfer too large')
        compressed.seek(0)
        shutil.copyfileobj(compressed, output_stream)


def main(args):
    if len(args) != 2 or args[0] not in ('upload', 'new', 'send'):
        print('Usage: cloud_archive.py upload DEST | new DEST | send SOURCE', file=sys.stderr)
        return 2
    try:
        if args[0] == 'upload':
            upload(args[1], sys.stdin.buffer)
        elif args[0] == 'new':
            new_room(args[1], sys.stdin.buffer)
        else:
            send(args[1], sys.stdout.buffer)
            sys.stdout.buffer.flush()
    except Exception:
        # Exceptions can include private paths or text supplied by the ZIP.
        if args[0] == 'new':
            print('TABMP new game settings rejected.', file=sys.stderr)
        else:
            print('TABMP save transfer failed. Check save pair, slot name and size.', file=sys.stderr)
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
