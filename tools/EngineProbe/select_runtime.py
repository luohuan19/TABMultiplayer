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
ZXCampaign.dat ZXCampaignStrings.dat ZXStrings.dat SoldierEdition.dat SniperEdition.dat SoundsFilesCache.zxsounds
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
SOUND_BANKS = ('Effects', 'Interface', 'UnitVoices', 'Notifications', 'Ambient')
LANGUAGES = ('EN', 'CHS')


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


def sound_stubs(entries):
    """Return relative names only. No game audio is read or copied."""
    return sorted(p for p in entries if len(p.parts) == 4 and
                  p.parts[:2] == ('ZXGame_Data', 'Sounds') and p.parts[2] in SOUND_BANKS and
                  re.fullmatch(r'-?[0-9]{1,10}\.dxsound', p.name))


def runtime_config(config, language=None):
    """Set only the headless profile's quality and optional language override."""
    def replace(data, name, pattern, value):
        setting = rb'(\sname="' + name.encode('ascii') + rb'"\s+value=")' + pattern + rb'"'
        data, changed = re.subn(setting, rb'\g<1>' + value + b'"', data)
        if changed != 1:
            raise ValueError(f'Missing or ambiguous {name} setting')
        return data

    config = replace(config, 'TextureQuality', rb'[LMH]Q', b'LQ')
    if language is not None:
        if language not in LANGUAGES:
            raise ValueError('Unsupported game language')
        # GOG's Game.cfg is a generic DXVision profile. When used as the
        # player's Configuration.txt, the game discards that type and writes
        # its defaults. Change only the root type on an explicit override.
        generic = b'type="DXVision.DXGameConfiguration, DXVision"'
        specific = b'type="ZX.ZXGameConfiguration, TheyAreBillions"'
        root = re.search(rb'<[A-Za-z_][^>]*>', config)
        if not root or re.findall(rb'(?<=\s)type="[^"]*"', root[0]) not in ([generic], [specific]):
            raise ValueError('Unsupported game configuration root type')
        config = config[:root.start()] + root[0].replace(generic, specific) + config[root.end():]
        config = replace(config, 'Language', rb'[^"]*', language.encode('ascii'))
        config = replace(config, 'AutoSelectGameLanguage', rb'(?:True|False)', b'False')
    return config


def write_tree(archive, staging, language=None):
    entries = inventory(archive)
    selected = {p: f for p, f in entries.items() if category(p)}
    # Metadata alone lets the loader find the atlases but not open them.
    groups = {category(p) for p in selected if p.suffix.lower() not in ('.dxatlas', '.trans')}
    if not REQUIRED.issubset(map(str, selected)) or not TYPES.keys() <= groups:
        raise ValueError('Incomplete game root, levels, animations, images or sprites')
    stubs = sound_stubs(entries)
    if stubs and PurePosixPath('SoundsFilesCache.zxsounds') not in selected:
        raise ValueError('Numbered sound files require SoundsFilesCache.zxsounds in the game root')
    total = sum(f.file_size for f in selected.values())
    if total > MAX_BYTES or any(not f.file_size or f.flag_bits & 1 for f in selected.values()):
        raise ValueError('Unexpected size, empty file or encrypted member')
    game = staging / 'game'
    # The silent platform needs the original directory entries to enumerate
    # gameplay sound variants. Music keeps only its empty category directory.
    for bank in (*SOUND_BANKS, 'Music'):
        (game / 'ZXGame_Data/Sounds' / bank).mkdir(parents=True)
    (game / 'ZXGame_Data/Videos').mkdir()
    sums = []
    empty = hashlib.sha256(b'').hexdigest()
    for p in stubs:
        (game / p).touch(exist_ok=False)
        sums.append(f'{empty}  game/{p}\n')
    for p, entry in sorted(selected.items()):
        target = game / p
        target.parent.mkdir(parents=True, exist_ok=True)
        digest = hashlib.sha256()
        with archive.open(entry) as source, target.open('xb') as output:
            while chunk := source.read(1024 * 1024):
                digest.update(chunk)
                output.write(chunk)
        sums.append(f'{digest.hexdigest()}  game/{p}\n')
    config = runtime_config((game / 'Game.cfg').read_bytes(), language)
    (staging / 'Configuration.txt').write_bytes(config)
    sums.append(f'{hashlib.sha256(config).hexdigest()}  Configuration.txt\n')
    (staging / 'SHA256SUMS').write_text(''.join(sums), encoding='utf-8')
    return len(selected) + len(stubs), total


def prepare(archive, destination, language=None):
    destination = Path(destination)
    if destination.exists() or destination.is_symlink():
        raise FileExistsError(destination)
    with ZipFile(archive) as source, TemporaryDirectory(dir=destination.parent) as tmp:
        staging = Path(tmp)
        counts = write_tree(source, staging, language)
        staging.rename(destination)
    return counts


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('archive', type=Path)
    parser.add_argument('destination', type=Path)
    parser.add_argument('--language', choices=LANGUAGES,
                        help='Set the server language and disable automatic selection (default: keep Game.cfg)')
    args = parser.parse_args()
    try:
        count, size = prepare(args.archive, args.destination, args.language)
        print(f'Prepared {count} game files, {size / 2**20:.2f} MiB')
    except (BadZipFile, ValueError, OSError) as exc:
        parser.exit(1, f'Cannot prepare runtime: {exc}\n')
