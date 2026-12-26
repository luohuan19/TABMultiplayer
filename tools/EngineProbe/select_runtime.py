"""Build a private low-quality headless test tree from the user's GOG install ZIP."""

import argparse
import hashlib
from pathlib import Path, PurePosixPath
import re
import stat
from tempfile import TemporaryDirectory
from zipfile import BadZipFile, ZipFile

REQUIRED = {'TheyAreBillions.exe', 'Game.cfg', 'ZXGame.dxprj', 'DXPhysicsNative.dll',
            'Galaxy64.dll', 'GalaxyCSharp.dll', 'GalaxyCSharpGlue.dll'}
ROOT = REQUIRED | set("""
TheyAreBillions.exe.config ZXGame.cfg ZXGame.dxgal Shaders.dxshader ZXRules.dat
ZXCampaign.dat ZXCampaignStrings.dat ZXStrings.dat SoldierEdition.dat SniperEdition.dat
AForge.dll AForge.Video.dll AForge.Video.DirectShow.dll AxInterop.WMPLib.dll
Bass.Net.dll bass.dll D3DCompiler_43.dll D3DX9_43.dll DirectShowLib.dll
hyperVLC.dll Interop.WMPLib.dll Ionic.Zip.dll
OpenTK.dll OpenTK.dll.config SDL2.dll SlimDX.dll SmartPropertyGrid.dll
System.Numerics.Vectors.dll System.ValueTuple.dll
""".split())
TYPES = {
    'Levels': {'.dxlevel'}, 'Animations': {'.dxanim'},
    'Images': {'.dxatlas', '.trans', '.dat', '.dxtexture'},
    'Sprites': {'.dxatlas', '.trans', '.dat', '.dxtexture'},
}
MAX_BYTES = 2 * 1024 ** 3


def category(path):
    """An allowlist. Never import old Mod binaries, profiles or saves."""
    if str(path) in ROOT or str(path) in ('x64/bass.dll', 'x64/SlimDX.dll'):
        return 'engine'
    if len(path.parts) == 2:
        if path.parts[0] == 'Fonts' and (path.suffix.lower() in {'.otf', '.ttf'} or
                                         path.match('Fonts/Config_*.txt')):
            return 'fonts'
        if path.parts[0] == 'Cursors' and path.suffix.lower() in {'.cur', '.png'}:
            return 'cursors'
        if path.parts[0] == 'ZXGame_Data' and path.name.startswith('Animations') and path.suffix == '.dxanim':
            return 'Animations'
    if len(path.parts) < 3 or path.parts[0] != 'ZXGame_Data':
        return None
    group = path.parts[1]
    if path.suffix.lower() not in TYPES.get(group, ()):
        return None
    # All qualities share discovery metadata. Filter only the image payloads.
    if path.name.lower().endswith(('_hq.dat', '_mq.dat', '_hq.dxtexture', '_mq.dxtexture')):
        return None
    return group


def inventory(archive):
    members = {}
    seen = set()
    for entry in archive.infolist():
        raw = entry.filename.replace('\\', '/').removesuffix('/')
        if (any(c in raw for c in ':\r\n') or any(p in ('', '.', '..') or p.endswith((' ', '.'))
                                                   for p in raw.split('/')) or
                stat.S_ISLNK(entry.external_attr >> 16)):
            raise ValueError('Unsafe path or symbolic link in archive')
        if raw.casefold() in seen:
            raise ValueError('Ambiguous archive paths')
        seen.add(raw.casefold())
        if not entry.is_dir():
            members[PurePosixPath(raw)] = entry
    roots = [p.parent for p in members if p.name.casefold() == 'theyarebillions.exe']
    if len(roots) != 1 or len(roots[0].parts) > 1:
        raise ValueError('Expected one game root, flat or inside one directory')
    root = roots[0]
    return {p.relative_to(root): entry for p, entry in members.items() if p.is_relative_to(root)}


def write_tree(archive, staging):
    entries = inventory(archive)
    selected = {p: f for p, f in entries.items() if category(p)}
    # Metadata alone lets the loader find the atlases but not open them.
    groups = {category(p) for p in selected if p.suffix.lower() not in ('.dxatlas', '.trans')}
    if not REQUIRED.issubset(map(str, selected)) or not TYPES.keys() <= groups:
        raise ValueError('Incomplete game root, levels, animations, images or sprites')
    total = sum(f.file_size for f in selected.values())
    if total > MAX_BYTES or any(not f.file_size or f.flag_bits & 1 for f in selected.values()):
        raise ValueError('Unexpected size, empty file or encrypted member')
    game = staging / 'game'
    # The loader enumerates sound categories even with the silent platform.
    (game / 'ZXGame_Data/Sounds').mkdir(parents=True)
    (game / 'ZXGame_Data/Videos').mkdir()
    for p in entries:
        if p.parts[:2] == ('ZXGame_Data', 'Sounds'):
            (game / p.parent).mkdir(parents=True, exist_ok=True)
    sums = []
    for p, entry in sorted(selected.items()):
        target = game / p
        target.parent.mkdir(parents=True, exist_ok=True)
        digest = hashlib.sha256()
        with archive.open(entry) as source, target.open('xb') as output:
            while chunk := source.read(1024 * 1024):
                digest.update(chunk)
                output.write(chunk)
        sums.append(f'{digest.hexdigest()}  game/{p}\n')
    config = (game / 'Game.cfg').read_bytes()
    config, changed = re.subn(rb'(name="TextureQuality"\s+value=")[LMH]Q"', rb'\g<1>LQ"', config)
    if changed != 1:
        raise ValueError('Missing or ambiguous TextureQuality setting')
    (staging / 'Configuration.txt').write_bytes(config)
    sums.append(f'{hashlib.sha256(config).hexdigest()}  Configuration.txt\n')
    (staging / 'SHA256SUMS').write_text(''.join(sums), encoding='utf-8')
    return len(selected), total


def prepare(archive, destination):
    destination = Path(destination)
    if destination.exists() or destination.is_symlink():
        raise FileExistsError(destination)
    with ZipFile(archive) as source, TemporaryDirectory(dir=destination.parent) as tmp:
        staging = Path(tmp)
        counts = write_tree(source, staging)
        staging.rename(destination)
    return counts


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('archive', type=Path)
    parser.add_argument('destination', type=Path)
    args = parser.parse_args()
    try:
        count, size = prepare(args.archive, args.destination)
        print(f'Prepared {count} game files, {size / 2**20:.2f} MiB')
    except (BadZipFile, ValueError, OSError) as exc:
        parser.exit(1, f'Cannot prepare runtime: {exc}\n')
