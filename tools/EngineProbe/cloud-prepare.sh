#!/usr/bin/env bash
# Create a survival map or import a save in the offline container before room.py.
set -euo pipefail
umask 077
if (( $# < 1 || $# > 2 )); then
    echo "Usage: $0 GAME_DIRECTORY [CLOUD_DIRECTORY]" >&2
    exit 2
fi
here=$(cd "$(dirname "$0")" && pwd -P)
exec python3 -B - "$here" "$1" "${2:-/home/probe/cloud}" <<'PY'
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tempfile

here = Path(sys.argv[1])
sys.path.insert(0, str(here))
import authority
import cloud_archive
import room


def check(path, limit):
    info = path.lstat()
    if not stat.S_ISREG(info.st_mode) or not 0 < info.st_size <= limit:
        raise ValueError(f'Invalid cloud file {path.name}')
    return info.st_size


def prepare(game, root):
    source = root / 'input'
    destination = root / 'prepared'
    if destination.exists() or destination.is_symlink():
        raise FileExistsError('Use a fresh room for each import')
    if source.is_symlink():
        raise ValueError('Expected a private input directory')
    entries = sorted(p.name for p in source.iterdir())
    if entries == ['settings.txt']:
        check(source / 'settings.txt', cloud_archive.MAX_SETTINGS)
        settings = (source / 'settings.txt').read_bytes()
        cloud_archive.validate_settings(settings)
        phases = ('new',)
    elif entries == sorted(cloud_archive.UPLOAD):
        check(source / 'slot.txt', cloud_archive.MAX_STEM)
        slot = (source / 'slot.txt').read_bytes()
        phases = ('prepare',) if cloud_archive.validate_slot(slot) == 'TABMP_Rec' else ('convert', 'prepare')
        remaining = cloud_archive.MAX_RAW
        for name in cloud_archive.PAIR:
            remaining -= check(source / name, min(cloud_archive.MAX_FILE, remaining))
    else:
        raise ValueError('Expected map settings or one save pair and its slot')
    prefix = Path(os.environ['WINEPREFIX']).resolve(strict=True)
    program = Path(os.environ.get('TABMP_PROBE_BIN', here)).resolve(strict=True)
    if root.is_relative_to(prefix) or not (prefix / 'system.reg').is_file():
        raise ValueError('Choose a separate, prepared test prefix')

    logs = Path(tempfile.mkdtemp(prefix='prepare-logs-', dir=root))
    print(f'Cloud import diagnostics: {logs}', flush=True)
    with tempfile.TemporaryDirectory(dir=root) as tmp:
        scratch = Path(tmp)
        if 'convert' in phases:
            (scratch / 'slot.txt').write_bytes(slot)
        env = authority.clone(prefix, program, scratch, 0)
        if Path(env['WINEPREFIX']).resolve(strict=True) != scratch / '0/prefix':
            raise ValueError('Expected a private import prefix')
        process = None
        try:
            for phase in phases:
                recording = scratch / phase
                recording.mkdir()
                if phase == 'new':
                    (recording / 'settings.txt').write_bytes(settings)
                else:
                    for name in cloud_archive.PAIR:
                        check(source / name, cloud_archive.MAX_FILE)
                        shutil.copyfile(source / name, recording / name)
                # One is the recorder's minimum limit. CloudImport exits
                # before unpausing and run-headless verifies zero ticks.
                args = ['bash', here / 'run-headless.sh', game, recording, '1', '--record']
                env['TABMP_CLOUD_IMPORT'] = phase
                with (logs / f'{phase}.log').open('wb') as log:
                    process = subprocess.Popen(args, env=env, stdout=log, stderr=subprocess.STDOUT)
                    code = process.wait(timeout=270)
                if code:
                    raise ValueError(f'Cloud {phase} failed with {code}. See {logs}')
                source = recording / 'checkpoint'
        finally:
            if process is not None:
                try:
                    room.stop_engine(process, env)
                finally:
                    engine_logs = Path(env['TABMP_PROBE_BIN']) / 'logs'
                    if engine_logs.exists():
                        engine_logs.rename(logs / 'engine')

        # Publish exactly what room.py hands to the joining seats, atomically.
        if b'updateorder=tiles' not in (recording / 'header.txt').read_bytes().splitlines():
            raise ValueError('Expected the host multi-core simulation order')
        ready = scratch / 'ready'
        ready.mkdir()
        remaining = cloud_archive.MAX_RAW
        for name in authority.START:
            limit = 1024 * 1024 if name == 'header.txt' else cloud_archive.MAX_FILE
            remaining -= check(recording / name, min(limit, remaining))
            (recording / name).rename(ready / name)
        ready.rename(destination)
    print(f'Cloud start prepared at tick 0: {destination}', flush=True)


try:
    prepare(Path(sys.argv[2]).resolve(strict=True), Path(sys.argv[3]).resolve(strict=True))
except (KeyError, OSError, ValueError, subprocess.SubprocessError) as error:
    sys.exit(f'Cloud preparation failed: {error}')
PY
