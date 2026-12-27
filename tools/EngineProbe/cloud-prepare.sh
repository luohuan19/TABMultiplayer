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
import signal
import stat
import subprocess
import sys
import tempfile
import time

here = Path(sys.argv[1])
sys.path.insert(0, str(here))
import authority
import cloud_archive
import room


stopped = False


def interrupt(signum, frame):
    global stopped
    stopped = True


def active(root, deadline=None):
    if stopped or any(os.path.lexists(root / name) for name in ('cancel.request', 'cancelled')):
        raise KeyboardInterrupt
    if deadline is not None:
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError('Cloud preparation phase exceeded 270 seconds')
        return remaining


def shutdown(process, env, logs):
    try:
        room.stop_engine(process, env)
    finally:
        engine_logs = Path(env['TABMP_PROBE_BIN']) / 'logs'
        if engine_logs.exists():
            engine_logs.rename(logs / 'engine')


def unpublished(root, scratch, logs, recording, phase):
    # Retry only the private offline copy. Any control, output, checkpoint,
    # nonempty journal or completed import makes this a different failure.
    allowed = {'input', 'password', scratch.name, logs.name}
    if any(p.name not in allowed for p in root.iterdir()):
        return False
    inputs = ('settings.txt',) if phase == 'new' else cloud_archive.PAIR
    for path in recording.iterdir():
        info = path.lstat()
        if not stat.S_ISREG(info.st_mode):
            return False
        if path.name in inputs or path.name in ('hashes.bin', 'commands.bin') and not info.st_size:
            continue
        if path.name != 'probe-record.log' or info.st_size > 4 * 1024 * 1024:
            return False
        text = path.read_bytes()
        if any(marker in text for marker in (b'CLOUD IMPORT', b'is locked for this account', b'[ERR]')):
            return False
    return True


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
        scratch = work = Path(tmp)
        process = env = None
        retried = False
        try:
            for phase in phases:
                deadline = None
                while True:
                    active(root, deadline)
                    if env is None:
                        env = authority.clone(prefix, program, work, 0)
                        if Path(env['WINEPREFIX']).resolve(strict=True) != work / '0/prefix':
                            raise ValueError('Expected a private import prefix')
                    if phase == 'convert':
                        (work / 'slot.txt').write_bytes(slot)
                    recording = work / phase
                    recording.mkdir()
                    if phase == 'new':
                        (recording / 'settings.txt').write_bytes(settings)
                    else:
                        for name in cloud_archive.PAIR:
                            check(source / name, cloud_archive.MAX_FILE)
                            shutil.copyfile(source / name, recording / name)
                    # Preserve the existing 270 s per phase across both attempts,
                    # including the first shutdown and any second prefix clone.
                    if deadline is None:
                        deadline = time.monotonic() + 270
                    active(root, deadline)
                    args = ['bash', here / 'run-headless.sh', game, recording, '1', '--record']
                    env['TABMP_CLOUD_IMPORT'] = phase
                    console = logs / f'{phase}.log'
                    with console.open('xb') as log:
                        process = subprocess.Popen(args, env=env, stdout=log, stderr=subprocess.STDOUT)
                        while True:
                            try:
                                code = process.wait(timeout=min(1, active(root, deadline)))
                                break
                            except subprocess.TimeoutExpired:
                                pass
                    active(root, deadline)
                    if not code:
                        break
                    failure = f'Cloud {phase} failed with {code}. See {logs}'
                    if not room.import_clr_crash(code, console):
                        raise ValueError(failure)
                    # The container is disposable. Keep the exact signature
                    # and the attempt number in the supervisor's import.log too.
                    print(f'Cloud {phase} attempt {1 + retried}: Wine exit {code}, CLR 80131506', flush=True)
                    if retried or not unpublished(root, scratch, logs, recording, phase):
                        raise ValueError(failure)
                    prior = logs / 'first'
                    prior.mkdir()
                    console.rename(prior / console.name)
                    old, process = process, None
                    shutdown(old, env, prior)
                    active(root, deadline)
                    if not unpublished(root, scratch, logs, recording, phase):
                        raise ValueError(failure)
                    # Keep the previous phase's validated checkpoint, never
                    # reuse the failed phase's copy, binary tree or Wine state.
                    shutil.rmtree(work / '0')
                    work = scratch / 'retry'
                    work.mkdir()
                    env = None
                    retried = True
                    print(f'Cloud {phase}: retrying once with a clean Wine prefix', flush=True)
                source = recording / 'checkpoint'
        finally:
            if process is not None:
                shutdown(process, env, logs)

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
        active(root)
        ready.rename(destination)
    print(f'Cloud start prepared at tick 0: {destination}', flush=True)


for sig in (signal.SIGINT, signal.SIGTERM, signal.SIGHUP):
    signal.signal(sig, interrupt)
try:
    prepare(Path(sys.argv[2]).resolve(strict=True), Path(sys.argv[3]).resolve(strict=True))
except KeyboardInterrupt:
    print('Cloud preparation interrupted', file=sys.stderr)
    sys.exit(130)
except (KeyError, OSError, ValueError, subprocess.SubprocessError) as error:
    sys.exit(f'Cloud preparation failed: {error}')
PY
