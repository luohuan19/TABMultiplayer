"""Run the SSH helper with a local fake Docker CLI and synthetic checkpoints."""

import hashlib
from concurrent.futures import ThreadPoolExecutor
from io import BytesIO
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import tarfile
from tempfile import TemporaryDirectory
import time
from unittest import TestCase
import zipfile


HERE = Path(__file__).parent
ID = '01ab' * 8
CONTAINER = 'ab' * 32
ROOM = 'logs/room-Ab12Cd34'
LABELS = f'{CONTAINER} managed {ID} {ROOM} true'
SECRET = b'private-ticket-value'
GAME = ('name=共享 基地\ntheme=6\nseed=-127\nduration=3\npopulation=5\nscale=8\n'
        'spread=2\ntypes=1\nextras=1\nquick=2\n').encode()


class CloudHostTest(TestCase):
    def test_cpu_budget_is_separate_from_game_workers(self):
        script = (HERE / 'try-room.sh').read_text()
        options = script[script.index('cpu_limit='):script.index('route_args=()')]
        self.assertIn('--cpus="$cpu_limit"', script)
        command = options + 'printf "%s %s" "$cpu_limit" "$workers"'
        for limit, threads, expected in [('', '0', '3.5 3'), ('4', '0', '4 3'),
                                         ('4', '3', '4 3'),
                                         ('4', '2', '4 2'), ('3.5', '4', '3.5 4'),
                                         ('4', '8', '4 4'), ('4 --privileged', '3', None)]:
            result = subprocess.run(['bash', '-eu', '-c', command], capture_output=True,
                                    env={'TABMP_CLOUD_CPUS': limit, 'TABMP_CLOUD_THREADS': threads},
                                    text=True)
            self.assertEqual(result.returncode, 2 if expected is None else 0, result.stderr)
            self.assertEqual(result.stdout, expected or '')

    def test_dedicated_cpu_polling_preserves_manual_worker_settings(self):
        script = (HERE / 'try-room.sh').read_text()
        options = script[script.index('cpu_limit='):script.index('route_args=()')]
        for cpus, workers, full in [('4', '0', True), ('4', '4', True), ('4', '6', True),
                                    ('4', '3', False), ('4', '2', False),
                                    ('3.5', '4', False), ('3.5', '0', False)]:
            args = subprocess.check_output(
                ['bash', '-eu', '-c', options + 'printf "%s\\n" "${runtime_env[@]}"'],
                env={'TABMP_CLOUD_CPUS': cpus, 'TABMP_CLOUD_THREADS': workers},
                text=True).splitlines()
            self.assertIn('TABMP_CLOUD_NO_NGEN=1', args)
            self.assertIn('COMPlus_gcConcurrent=0', args)
            self.assertIn('TABMP_PROBE_COVERAGE=1', args)
            self.assertEqual('TABMP_PROBE_ELASTIC=1' in args, full)
            self.assertEqual('TABMP_PROBE_SPIN_US=2000' in args, full)
            self.assertEqual('TABMP_PROBE_SHORT_CHECK=1' in args, full)
            self.assertEqual('TABMP_PROBE_CLASSIFY=1' in args, full)
            self.assertEqual('TABMP_PROBE_BATCH_ROUTES=1' in args, full)
            self.assertEqual('TABMP_PROBE_ROUTE_HEAP=1' in args, full)
            self.assertEqual('TABMP_PROBE_HANDLER_KEYS=1' in args, full)
            self.assertEqual('TABMP_PROBE_LOCAL_MERGE=1' in args, full)
            self.assertEqual('TABMP_PROBE_GEOMETRY=1' in args, full)
            self.assertEqual('TABMP_PROBE_COORD_US=500' in args, full)
            self.assertEqual([a for a in args if a.startswith('TABMP_PROBE_SHARED_COORD_US=')],
                             ['TABMP_PROBE_SHARED_COORD_US=5000'] if cpus == '4' and workers == '0' else [])
            for option in ('PLAIN_READ', 'CAPTURE_OVERLAP', 'ROUTE_DEDUP', 'MIXED_ROUTES', 'REMOTE_HITS',
                           'SHARED_LOOP', 'COVERAGE_SCAN', 'THREE_CELLS', 'ROUTE_BURST', 'ROUTE_ASSIST',
                           'UNIT_LOOP', 'TILE_BALANCE', 'CHECK_BALANCE', 'ROUTE_COMPARE', 'ROUTE_VISITED',
                           'ROUTE_STEPS'):
                self.assertEqual(f'TABMP_PROBE_{option}=1' in args, cpus == '4' and workers == '0', option)
            # Do not expand speculation across traversal masks in rooms.
            self.assertFalse(any(a.startswith(('TABMP_PROBE_ROUTE_PEAK=', 'COMPlus_gcServer=')) for a in args))
            self.assertFalse(any(a.startswith('TABMP_PROBE_NEAR_COORD_US=') for a in args))
            self.assertEqual(len({a.split('=')[0] for a in args}), len(args))
        self.assertEqual(script.count('probe env "${runtime_env[@]}"'), 2)

    def test_unit_and_physics_trials_are_independent_and_four_core_auto_only(self):
        script = (HERE / 'try-room.sh').read_text()
        options = script[script.index('cpu_limit='):script.index('route_args=()')]
        (self.tools / 'room-identity-v39').mkdir(mode=0o700, exist_ok=True)
        names = ('UNIT_COSTS', 'BODY_WRITEBACK', 'BODY_READAHEAD', 'EVENT_SLOTS',
                 'SPRITE_LOOP', 'COLLECT_LOAD', 'GC_GEN0')
        for cpus, threads in [(4, 0), (4, 3), (4, 4), (3.5, 0)]:
            for active in [(), *((name,) for name in names), names]:
                env = dict(n='5', public_mode='1', cloud_id=ID, TABMP_CLOUD_PRIVATE='1',
                           TABMP_CLOUD_INVITE='0', TABMP_CLOUD_CPUS=str(cpus), TABMP_CLOUD_THREADS=str(threads))
                env.update({'TABMP_CLOUD_' + name: '1' for name in active})
                args = subprocess.check_output(
                    ['bash', '-eu', '-c', options + 'printf "%s\\n" "${runtime_env[@]}"'],
                    cwd=self.root, text=True, env=env).splitlines()
                for name in names:
                    value = 'COMPlus_GCgen0size=2000000' if name == 'GC_GEN0' else f'TABMP_PROBE_{name}=1'
                    self.assertEqual(args.count(value),
                                     int((cpus, threads) == (4, 0) and name in active))

    def test_wave_options_are_explicit_and_direct_compression_excludes_paired_rooms(self):
        script = (HERE / 'try-room.sh').read_text()
        options = script[script.index('cpu_limit='):script.index('route_args=()')]
        (self.tools / 'room-identity-v39').mkdir(mode=0o700, exist_ok=True)

        def flags(n=5, public=1, invite=0, workers=0, enabled=1):
            args = subprocess.check_output(
                ['bash', '-eu', '-c', options + 'printf "%s\\n" "${runtime_env[@]}"'],
                cwd=self.root, text=True, env=dict(n=str(n), public_mode=str(public), cloud_id=ID,
                    TABMP_CLOUD_PRIVATE='1', TABMP_CLOUD_INVITE=str(invite), TABMP_CLOUD_CPUS='4',
                    TABMP_CLOUD_THREADS=str(workers), TABMP_CLOUD_ASSIST=str(enabled),
                    TABMP_CLOUD_COMPACT=str(enabled))).splitlines()
            budget = '1000' if workers == 0 and enabled else '500'
            self.assertEqual([a for a in args if a.startswith('TABMP_PROBE_COORD_US=')],
                             ['TABMP_PROBE_COORD_US=' + budget] if workers == 0 else [])
            return {a for a in args if a in (compact, check, capture)}

        compact = 'TABMP_PROBE_COMPACT_DELTAS=1'
        check, capture = 'TABMP_PROBE_CHECK_ASSIST=1', 'TABMP_PROBE_CAPTURE_ASSIST=1'
        self.assertEqual(flags(enabled=0), set())
        self.assertEqual(flags(workers=3), {compact})
        self.assertEqual(flags(n=3), {check, capture})
        self.assertEqual(flags(public=0), {check, capture})
        self.assertEqual(flags(invite=1), {check, capture, compact})
        (self.tools / 'room-edge-v4').mkdir(exist_ok=True)
        self.assertEqual(flags(invite=1), {check, capture})
        self.assertEqual(flags(n=4), {check, capture, compact})

    def test_horde_trial_matches_replay_without_enabling_other_experiments(self):
        script = (HERE / 'try-room.sh').read_text()
        options = script[script.index('cpu_limit='):script.index('route_args=()')]
        def flags(cpus='4', workers='0', **extra):
            env = dict(TABMP_CLOUD_CPUS=cpus, TABMP_CLOUD_THREADS=workers, **extra)
            return set(subprocess.check_output(
                ['bash', '-eu', '-c', options + 'printf "%s\\n" "${runtime_env[@]}"'],
                cwd=self.root, env=env, text=True).splitlines())
        expected = {'TABMP_PROBE_EVENT_SLOTS=1', 'TABMP_PROBE_SPRITE_LOOP=1',
                    'TABMP_PROBE_COLLECT_LOAD=1', 'COMPlus_GCgen0size=2000000',
                    'TABMP_PROBE_BODY_READAHEAD=1', 'TABMP_PROBE_BODY_WRITEBACK=1'}
        self.assertEqual(flags(TABMP_CLOUD_WAVE='1') - flags(), expected)
        self.assertEqual(flags(TABMP_CLOUD_WAVE='1', TABMP_CLOUD_GC_GEN0='0') - flags(),
                         expected - {'COMPlus_GCgen0size=2000000'})
        self.assertEqual(flags(TABMP_CLOUD_WAVE='true'), flags())
        self.assertEqual(flags(TABMP_CLOUD_STATS_LISTS='1'), flags() | {'TABMP_PROBE_STATS_LISTS=1'})
        self.assertEqual(flags(TABMP_CLOUD_STATS_LISTS='true'), flags())
        server_gc = 'TABMP_PROBE_SERVER_GC=1'
        self.assertNotIn(server_gc, flags())
        self.assertEqual(flags(TABMP_CLOUD_SERVER_GC='1'), flags() | {server_gc})
        self.assertEqual(flags(TABMP_CLOUD_SERVER_GC='true'), flags())
        for cpus, workers in (('4', '3'), ('4', '4'), ('3.5', '0')):
            self.assertEqual(flags(cpus, workers, TABMP_CLOUD_SERVER_GC='1'), flags(cpus, workers))
            self.assertEqual(flags(cpus, workers, TABMP_CLOUD_STATS_LISTS='1'), flags(cpus, workers))
            self.assertEqual(flags(cpus, workers, TABMP_CLOUD_WAVE='1'), flags(cpus, workers))

    def test_room_timing_retains_only_recent_numeric_samples(self):
        script = (HERE / 'try-room.sh').read_text()
        fn = script[script.index('room_timing() {'):script.index('cleanup() {')]
        export, = (line for line in script.splitlines() if line.strip().startswith('room_timing '))
        summary = self.root / 'timing.log'
        summary.write_text('finite room summary')

        def read():
            # Run the actual export locally, with sh standing in for docker exec.
            subprocess.run(['bash', '-ec', 'probe() { "$@"; }\n' + fn +
                            'd=$1; room=$1\n' + export, 'test', str(self.root)], check=True)
            self.assertEqual(summary.read_text(), 'finite room summary')
            return (self.root / 'engine-stats.log').read_text()

        self.assertEqual(read(), '')
        scratch = self.root / 'tmp123/0/bin/logs/TABMP_replay_woven_example.log'
        scratch.parent.mkdir(parents=True)
        stamp = '12:40:53.237 [INF] [T6] '
        speed = (stamp + 'stats: logic 29.9 ticks/s, 0.0 fps, game time x1.00 of wall, '
                 'tick 300, entities 53000, tick 10.9 ms avg, paused=False')
        cost = (stamp + 'stats+: tick 10.9 ms avg / 56 ms max over 301 ticks '
                "(of it: waiting for the frame's scene update 0.0 ms, checksum 2.03 ms)")
        scratch.write_text(f'{stamp}AUTH READY slot=0\n{speed}, private\r\n{cost}; private\r\n')
        self.assertEqual(read(), f'{speed}\n{cost}\n')
        gc = cost + '; frames waiting for the other player +4; GCs gen0 +11, gen1 +3, gen2 +1; cores 4'
        scratch.write_text(f'{gc}; private\r\n{gc.replace("gen1 +3", "gen1 +private")}\n')
        self.assertEqual(read(), f'{gc}\n{cost}\n')
        moved = self.root / 'world-0/logs' / scratch.name
        moved.parent.mkdir(parents=True)
        moved.write_text(f'{speed}\n' + f'{cost}\n' * 240)
        self.assertEqual(read(), f'{cost}\n' * 240)
        flag = stamp + 'COVERAGE geometry enabled'
        binding = stamp + 'COVERAGE typed getters bound=True'
        moved.write_bytes((f'{flag} private\n{binding}X\n{flag}\r\n{binding}\n{flag}\n' +
                           f'{cost}\n' * 245).encode('ascii'))
        self.assertEqual(read(), f'{flag}\n{binding}\n' + f'{cost}\n' * 240)
        markers = [stamp + name for name in (
            'BODY READAHEAD distance=6', 'BODY WRITEBACK enabled', 'UNIT COSTS enabled',
            'EVENT SLOTS width=5', 'SPRITE LOOP enabled')]
        exact = '\r\n'.join(markers) + '\r\n'
        moved.write_text(f'{markers[0]}0\n{markers[1]} private\n{markers[2]}X\n' +
                         exact * 2 + f'{cost}\n' * 245)
        self.assertEqual(read(), '\n'.join(markers) + '\n' + f'{cost}\n' * 240)
        collected = stamp + 'LOAD GC beforeMiB=1485 afterMiB=502 elapsedMs=252'
        moved.write_text(f'{collected} private\n{collected}\r\n{collected}\n')
        self.assertEqual(read(), collected + '\n')
        mode = stamp + 'LOAD GC server=True'
        moved.write_text(f'{mode} private\n{mode}\r\n{mode}\n')
        self.assertEqual(read(), mode + '\n')

    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.home = Path(tmp.name)
        self.root = self.home / 'tabmp-check'
        self.base = self.root / 'cloud' / ID
        self.tools = self.root / 'tools'
        self.tools.mkdir(parents=True)
        self.cloud = self.home / 'probe' / 'cloud'
        self.cloud.mkdir(parents=True)
        self.env = dict(os.environ, HOME=str(self.home), PATH=str(self.tools) + ':' + os.environ['PATH'])
        shutil.copyfile(HERE / 'cloud_archive.py', self.tools / 'cloud_archive.py')
        (self.tools / 'try-room-v4411j.sh').write_text('''
            if [[ -f cloud/$TABMP_CLOUD_ID/password ]]; then
                stat -c "%a %s" "cloud/$TABMP_CLOUD_ID/password" > password-info
                [[ $TABMP_CLOUD_PRIVATE == 1 && $# == 3 && ! -e cloud/$TABMP_CLOUD_ID/input/password ]] || exit 2
            else
                [[ $TABMP_CLOUD_PRIVATE == 0 ]] || exit 2
            fi
            if [[ -e stop-launch ]]; then
                cat stop-launch
                echo private-ticket-value >&2
                exit 3
            fi
            printf "%s %s %s %s\\n" "$TABMP_CLOUD_ID" "$1" "$2" "$3" > launch
            printf "%s %s\\n" "$TABMP_CLOUD_DELAY" "$TABMP_CLOUD_THREADS" > options
            printf "%s" "$TABMP_CLOUD_QUICK" > quick
            echo private-ticket-value
            echo private-ticket-value >&2
            if [[ $TABMP_CLOUD_INVITE == 1 ]]; then
                echo 'TABMP_CODE invalid'
                echo 'TABMP_CODE 12345678 private-ticket-value'
                echo 'TABMP_CODE 12345678'
            fi
            echo TABMP_READY
            if [[ -e finish-launch ]]; then cat finish-launch; fi
        ''')
        docker = self.tools / 'docker'
        docker.write_text('''#!/usr/bin/env bash
            set -eu
            [[ $DOCKER_HOST == unix:///var/run/docker.sock ]]
            case $1 in
              inspect)
                [[ ! -e removed && ! -e unavailable ]] || exit 125
                if [[ $3 != *tabmp.cloud* && $3 == *tabmp.room* && $3 == *State.Running* ]]; then
                    [[ $4 == "$(cat expected)" ]]
                    awk '{print $4, $5}' labels
                    exit 0
                fi
                [[ $2 == --format && $3 == *tabmp.cloud* && $3 == *tabmp.room* &&
                    $3 == *tabmp.check* && $3 == *State.Running* && $4 == "$(cat expected)" ]]
                cat labels ;;
              ps)
                [[ $# == 5 && $2 == -aq && $3 == --no-trunc && $4 == --filter &&
                    $5 == "id=$(cat expected)" && ! -e unavailable ]] || exit 125
                if [[ ! -e removed ]]; then cat expected; fi ;;
              exec)
                [[ $2 == -u && $3 == 1000:1000 && $4 == -w && $5 == /home/probe &&
                    $6 == "$(cat expected)" ]]
                echo private-ticket-value >&2
                echo exec >> calls
                if [[ ${!#} == session.zxcheck && -e fail-copy ]]; then
                    echo check >> copy-attempts
                    if [[ $(<fail-copy) != four || $(wc -l < copy-attempts) -le 4 ]]; then exit 125; fi
                fi
                if [[ -e hold-copy && ${!#} == session.zxcheck ]]; then
                    touch copying
                    while [[ -e hold-copy ]]; do sleep .02; done
                fi
                if [[ $* == *"echo prior"* && -f fail-marker ]]; then
                    echo marker >> retries
                    if [[ $(<fail-marker) == once ]]; then unlink fail-marker; fi
                    exit 125
                fi
                shift 6
                cd "$HOME/probe"
                exec "$@" ;;
              cp)
                prefix="$(cat expected):/home/probe/cloud/"
                if [[ $# == 3 && $2 == "${prefix%/}" && $3 == - ]]; then
                    echo manifest >> copies
                    if [[ -e override-manifest ]]; then cat override-manifest
                    else tar -C "$HOME/probe" -cf - -- cloud; fi
                    [[ ! -e fail-manifest ]]
                    exit
                fi
                [[ $# == 3 && $2 == "$prefix"* && $3 == - ]]
                path=${2#"$prefix"}
                [[ $path == latest || $path == finished ||
                    $path =~ ^saves/([a-f0-9]{32}|final)/checkpoint/session[.](zxsav|zxcheck)$ ]]
                echo "$path" >> copies
                echo private-ticket-value >&2
                name=${path##*/}
                if [[ $name == session.zxcheck && -e fail-copy || $name == finished && -e fail-marker ]]; then
                    exit 125
                fi
                if [[ -e "override-$name" ]]; then cat "override-$name"; exit 0; fi
                tar -C "$HOME/probe/cloud/$(dirname "$path")" -cf - -- "$name" ;;
              stop)
                [[ $# == 4 && $2 == -t && $3 == 6 && $4 == "$(cat expected)" ]]
                echo stop >> lifecycle
                [[ ! -e fail-stop && ! -e removed ]] || exit 125
                sed -i 's/ true$/ false/' labels
                touch stopped ;;
              rm)
                [[ $# == 2 && $2 == "$(cat expected)" && ( -e stopped || $(<labels) == *" false" ) ]]
                echo rm >> lifecycle
                [[ ! -e fail-rm && ! -e removed ]] || exit 125
                touch removed ;;
              *) exit 1 ;;
            esac
        ''')
        docker.chmod(0o700)
        data = BytesIO()
        with zipfile.ZipFile(data, 'w') as archive:
            archive.writestr('slot.txt', '共享 基地'.encode())
            archive.writestr('session.zxsav', b'initial')
            archive.writestr('session.zxcheck', b'check')
        self.upload = data.getvalue()

    def command(self, action, *args, ident=ID):
        return ['bash', str(HERE / 'cloud-host.sh'), action, ident, *args]

    def call(self, action, *args, ident=ID, data=b'', success=True):
        result = subprocess.run(self.command(action, *args, ident=ident), env=self.env,
                                input=data, capture_output=True, timeout=10)
        self.assertEqual(result.returncode == 0, success, result.stderr)
        self.assertNotIn(SECRET, result.stdout + result.stderr)
        if not success or action in ('upload', 'new', 'verify'):
            self.assertEqual(result.stdout, b'')
        elif action == 'collect':
            self.assertIn(result.stdout, (b'', b'finished\n'))
        return result.stdout

    def active(self):
        self.call('upload', data=self.upload)
        (self.root / ROOM).mkdir(parents=True)
        (self.root / 'current').symlink_to(ROOM)
        (self.root / 'expected').write_text(CONTAINER)
        (self.root / 'labels').write_text(LABELS)
        (self.root / ROOM / 'container.id').write_text(CONTAINER + '\n')
        (self.base / 'container').write_text(CONTAINER)
        (self.base / 'room').write_text(ROOM + '\n')
        (self.base / 'options').write_text('2 0\n')
        (self.cloud / 'started').write_text('1')

    def test_host_join_checks_exact_first_seat_of_the_managed_room(self):
        self.active()
        first = self.root / ROOM / 'seat-1.zip'
        second = self.root / ROOM / 'seat-2.zip'
        expected = hashlib.sha256(SECRET).hexdigest()
        self.call('verify')
        self.call('verify', expected, success=False)
        second.write_bytes(SECRET)
        first.write_bytes(b'wrong room')
        self.call('verify', expected, success=False)
        first.write_bytes(SECRET)
        self.call('verify', expected)
        for invalid in (expected[:-1], expected.upper(), expected + '\n', '*'):
            self.call('verify', invalid, success=False)
        self.call('verify', expected, 'extra', success=False)
        first.unlink()
        first.symlink_to(second)
        self.call('verify', expected, success=False)
        first.unlink()
        first.write_bytes(SECRET)
        (self.root / 'current').unlink()
        (self.root / 'current').symlink_to('logs/room-other123')
        self.call('verify', expected, success=False)

    def test_match_only_supplied_native_requests_of_this_running_container(self):
        pending = 'd' * 32
        unknown = 'b' * 32
        miss = b'TABMP_NO_MATCH\n'
        self.assertEqual(self.call('match', ident=unknown), miss)
        self.active()
        self.call('upload', data=self.upload, ident=pending)
        expected = ('TABMP_MATCH ' + ID + '\n').encode()
        self.assertEqual(self.call('match', unknown, ident=pending), miss)
        self.assertEqual(self.call('match', pending, ID, ident=unknown), expected)
        self.assertEqual(self.call('match', *([unknown] * 30 + [ID]), ident=pending), expected)
        self.call('match', *([unknown] * 32), success=False)
        for malformed in (ID.upper(), ID + '\n', '', '*', '../cloud/' + ID):
            self.call('match', malformed, success=False)
        # A path alone is not an ownership check, even when it matches current.
        labels = self.root / 'labels'
        for corrupt in (LABELS.replace(ID, pending), LABELS.replace('true', 'false'),
                        LABELS.replace(ROOM, 'logs/room-Other123')):
            labels.write_text(corrupt)
            self.call('match', success=False)
        labels.write_text(LABELS)
        (self.root / ROOM / 'container.id').write_text('9' * 64)
        self.call('match', success=False)
        (self.root / ROOM / 'container.id').write_text(CONTAINER)
        (self.root / 'current').unlink()
        (self.root / 'current').symlink_to('logs/room-Other123')
        self.assertEqual(self.call('match'), miss)
        self.assertFalse((self.root / 'calls').exists())
        self.assertFalse(list(self.cloud.glob('*.request*')))

    def test_legacy_live_room_is_not_controlled_and_archives_still_download(self):
        self.active()
        self.complete('c' * 32, b'previous')
        self.call('collect')
        calls = (self.root / 'calls').read_bytes()
        marker = self.base / 'protocol'
        self.assertEqual(marker.read_text(), 'native\n')
        marker.unlink()
        for bad in (None, 'legacy\n', 'native\nother\n'):
            if bad is not None:
                marker.write_text(bad)
            for action in ('status', 'save', 'pause', 'resume', 'cancel', 'finish', 'collect', 'verify', 'match'):
                self.call(action, success=False)
            self.assertEqual(calls, (self.root / 'calls').read_bytes())
            self.verify(self.call('fetch'), b'previous')
        marker.unlink()
        marker.symlink_to(self.base / 'latest')
        self.call('verify', success=False)

    def begin_save(self):
        return self.begin_transfer('save')

    def begin_transfer(self, action):
        process = subprocess.Popen(self.command(action), env=self.env, stdin=subprocess.DEVNULL,
                                   stdout=subprocess.PIPE, stderr=subprocess.PIPE, start_new_session=True)

        def cleanup():
            if process.poll() is None:
                os.killpg(process.pid, 9)
            process.communicate()

        self.addCleanup(cleanup)
        return process

    def request(self, process):
        path = self.cloud / 'save.request'
        deadline = time.monotonic() + 5
        while not path.exists() and process.poll() is None and time.monotonic() < deadline:
            time.sleep(.01)
        self.assertTrue(path.is_file(), 'No save.request was received')
        req = path.read_text()
        self.assertIsNotNone(re.fullmatch('[0-9a-f]{32}', req))
        self.assertFalse((self.cloud / 'save.request.tmp').exists())
        return req

    def complete(self, req, save=b'progress', check=b'check'):
        root = self.cloud / 'saves' / req
        pending = root / 'preparing'
        pending.mkdir(parents=True)
        (pending / 'session.zxsav').write_bytes(save)
        (pending / 'session.zxcheck').write_bytes(check)
        (pending / 'other').write_bytes(SECRET)
        pending.rename(root / 'checkpoint')
        (self.cloud / 'latest').write_text(req)
        (self.cloud / 'save.request').unlink(missing_ok=True)

    def verify(self, data, expected):
        self.assertNotIn(SECRET, data)
        with zipfile.ZipFile(BytesIO(data)) as archive:
            self.assertCountEqual(archive.namelist(), ['TABMP_Rec.zxsav', 'TABMP_Rec.zxcheck'])
            self.assertEqual(archive.read('TABMP_Rec.zxsav'), expected)
            self.assertEqual(archive.read('TABMP_Rec.zxcheck'), b'check')

    def result(self, process, expected=None):
        out, err = process.communicate(timeout=10)
        self.assertNotIn(SECRET, err)
        if expected is None:
            self.assertNotEqual(process.returncode, 0)
            self.assertEqual(out, b'')
        else:
            self.assertEqual(process.returncode, 0, err)
            self.verify(out, expected)

    def test_upload_start_and_argument_validation(self):
        for bad in ('', '..', 'x' * 32, ID.upper(), ID + '\n', '../' + ID, ID + ' ', ID[:-1]):
            self.call('upload', ident=bad, data=self.upload, success=False)
        self.assertFalse((self.root / 'cloud').exists())
        self.call('upload', data=b'not a zip', success=False)
        self.assertFalse(self.base.exists())
        self.call('upload', data=self.upload)
        self.call('upload', data=self.upload, success=False)
        self.assertEqual((self.base / 'input/slot.txt').read_text(), '共享 基地')
        self.assertEqual(self.base.stat().st_mode & 0o777, 0o700)
        self.call('fetch', success=False)
        self.call('finish', success=False)
        self.call('save', 'extra', success=False)
        for args in ((), ('7', '9000'), ('1', '239'), ('1', '100001'), ('1', '1+999'), ('1', '9000', '--public')):
            self.call('start', *args, success=False)
        self.assertFalse((self.root / 'launch').exists())
        self.assertEqual(self.call('start', '6', '100000'), b'TABMP_READY\n')
        self.assertEqual((self.root / 'launch').read_text(), f'{ID} 6 100000 --public\n')
        self.assertEqual((self.root / 'options').read_text(), '0 0\n')
        self.assertEqual((self.root / 'quick').read_text(), '0')

    def test_loaded_save_quick_start_and_private_flag_are_independent(self):
        self.call('upload', data=self.upload)
        args = ('start', '2', '9000', '3', '4')
        for extra in (('0',), ('2', '1'), ('1', '3'), ('0', '01'), ('1', ''), ('0', '1', '2')):
            self.call(*args, *extra, data=SECRET, success=False)
        self.assertFalse((self.root / 'launch').exists())
        for flag in ('0', '1'):
            for quick in ('0', '1', '2'):
                password = SECRET if flag == '1' else b''
                self.assertEqual(self.call(*args, flag, quick, data=password), b'TABMP_READY\n')
                self.assertEqual((self.root / 'quick').read_text(), quick)
                self.assertFalse((self.base / 'password').exists())

    def test_unlimited_start_stays_alive_after_ssh_disconnect(self):
        self.call('upload', data=self.upload)
        for bad in ('00', '-1', '0\n', '0.0', ' 0', '001', '1'):
            self.call('start', '2', bad, success=False)
        # A stand-in room must stay alive and retain its launch lock while
        # the original SSH session and all its foreground processes exit.
        (self.tools / 'try-room-v4411j.sh').write_text('''
            [[ $1 == 2 && $2 == 0 && $3 == --public ]] || exit 1
            echo TABMP_READY
            for i in {1..100}; do
                if [[ -e end-room ]]; then
                    echo last-tick > completed
                    exit 0
                fi
                sleep .05
            done
            exit 1
        ''')
        observer = subprocess.Popen(self.command('start', '2', '0'), env=self.env, stdin=subprocess.DEVNULL,
                                    stdout=subprocess.PIPE, stderr=subprocess.PIPE, start_new_session=True)
        try:
            import select
            self.assertTrue(select.select([observer.stdout], [], [], 3)[0])
            self.assertEqual(observer.stdout.readline(), b'TABMP_READY\n')
            self.assertEqual((self.base / 'options').read_text(), '2 0\n')
            os.killpg(observer.pid, signal.SIGHUP)
            observer.communicate(timeout=3)
            self.call('start', '2', '0', success=False)
        finally:
            (self.root / 'end-room').touch()
            if observer.poll() is None:
                observer.kill()
            observer.communicate(timeout=3)
        deadline = time.monotonic() + 2
        while not (self.root / 'completed').is_file() and time.monotonic() < deadline:
            time.sleep(.02)
        self.assertEqual((self.root / 'completed').read_text(), 'last-tick\n')

    def test_invitation_requires_private_multiplayer_lobby(self):
        self.call('upload', data=self.upload)
        for args in [('1', '1', '1'), ('2', '0', '1'), ('2', '1', '0'), ('2', '1', '2')]:
            players, private, invite = args
            self.call('start', players, '0', '3', '3', private, '0', invite, data=b'pw', success=False)
        self.call('start', '2', '0', '3', '3', '1', '0', '1', success=False)
        response = self.call('start', '6', '0', '3', '3', '1', '0', '1', data='房间密码'.encode())
        self.assertEqual(response, b'TABMP_CODE 12345678\nTABMP_READY\n')
        self.assertFalse((self.base / 'password').exists())

    def test_invitation_status_strict_metadata(self):
        self.active()
        (self.cloud / 'started').unlink()
        path = self.root / ROOM / 'code'
        path.write_bytes(b'87654321')
        self.assertEqual(self.call('status'), b'TABMP_LOBBY\nTABMP_OPTIONS 2 0\nTABMP_CODE 87654321\n')
        for code in (b'01234567', b'12345678\nmore', b'123', b'12345678\0'):
            path.write_bytes(code)
            self.call('status', success=False)
        path.unlink()
        path.symlink_to(self.base / 'options')
        self.call('status', success=False)

    def test_status_reports_only_known_server_route_transitions(self):
        self.active()
        path = self.root / ROOM / 'public.log'
        status = b'TABMP_RUNNING\nTABMP_OPTIONS 2 0\n'
        for log, expected in (
                ('EDGE data path=public extra\nprivate\n', b''),
                ('EDGE data path=public\nEDGE link ready\n', b'PUBLIC'),
                ('EDGE sessions=6 raw=65536 encoded=13142\n', b'RECONNECTING'),
                ('EDGE data path=netbird\nEDGE other\n', b'NETBIRD'),
                ('EDGE unavailable, using direct connections\n', b'DIRECT')):
            with path.open('a') as output:
                output.write(log)
            self.assertEqual(self.call('status'), status + (b'TABMP_EDGE_' + expected + b'\n' if expected else b''))
        (self.base / 'options').write_text('1 0')
        self.assertEqual(self.call('status'), b'TABMP_RUNNING\nTABMP_OPTIONS 1 0\n')
        (self.base / 'options').write_text('2 0')
        path.rename(path.with_suffix('.bak'))
        path.symlink_to(path.with_suffix('.bak'))
        self.assertEqual(self.call('status'), status)

    def test_lobby_status_and_managed_control_guards(self):
        self.active()
        self.assertEqual(self.call('status'), b'TABMP_RUNNING\nTABMP_OPTIONS 2 0\n')
        (self.cloud / 'started').unlink()
        self.assertEqual(self.call('status'), b'TABMP_LOBBY\nTABMP_OPTIONS 2 0\n')
        for action in ('pause', 'resume', 'finish'):
            self.call(action, success=False)
            self.call(action, '1', success=False)
        self.assertFalse(list(self.cloud.glob('*.request')))
        for value in ('7 0', '2 00', '2 1', '2 100001', '1 1;echo', '2 300\nextra'):
            (self.base / 'options').write_text(value)
            self.call('status', success=False)
        (self.base / 'options').write_text('6 100000')
        self.assertEqual(self.call('status'), b'TABMP_LOBBY\nTABMP_OPTIONS 6 100000\n')
        (self.root / 'current').unlink()
        (self.root / 'current').symlink_to(ROOM.replace('Ab','zz'))
        self.assertEqual(self.call('status'), b'TABMP_CLOSED\n')
        (self.cloud / 'started').write_text('1')
        for action in ('pause', 'resume', 'finish', 'cancel'):
            self.call(action, success=False)
        self.assertFalse(list(self.cloud.glob('*.request')))

    def test_vote_keeps_status_rejoin_and_previous_downloads_available(self):
        self.active()
        self.complete('a' * 32, b'prior')
        self.call('collect')
        (self.root / ROOM / 'code').write_bytes(b'12345678')
        ballot = self.cloud / 'voting'
        ballot.write_bytes(b'1')

        def console():
            result = subprocess.run(['bash', str(HERE / 'try-room.sh'), '--status'],
                                    env=self.env, capture_output=True, timeout=5)
            self.assertEqual(result.returncode, 0)
            self.assertNotIn(SECRET, result.stdout + result.stderr)
            return result.stdout.decode()

        status = b'TABMP_RUNNING\nTABMP_OPTIONS 2 0\nTABMP_VOTING\nTABMP_CODE 12345678\n'
        self.assertEqual(self.call('status'), status)
        self.assertIn('执政官投票中', console())
        self.call('verify')
        self.verify(self.call('fetch'), b'prior')
        for action in ('save', 'finish', 'pause', 'resume'):
            result = subprocess.run(self.command(action), env=self.env, capture_output=True, timeout=5)
            self.assertEqual(result.returncode, 75, result.stderr)
            self.assertEqual(result.stdout, b'')
            self.assertIn('先在游戏内完成投票', result.stderr.decode())
            self.assertNotIn(SECRET, result.stderr)
        self.assertFalse(list(self.cloud.glob('*.request*')))
        self.assertEqual(ballot.read_bytes(), b'1')
        self.assertEqual(self.call('status'), status)
        # A finish requested just before the ballot must stay queued. The
        # launcher must allow a return to vote even in this state.
        pending = self.cloud / 'finish.request'
        pending.write_text('1')
        self.assertEqual(self.call('status'), status.replace(b'RUNNING', b'ENDING'))
        self.assertIn('完成执政官投票', console())
        self.call('verify')
        self.assertEqual(pending.read_text(), '1')
        ballot.unlink()
        self.assertEqual(self.call('status'), status.replace(b'RUNNING', b'ENDING').replace(b'TABMP_VOTING\n', b''))
        pending.unlink()
        self.assertEqual(self.call('status'), status.replace(b'TABMP_VOTING\n', b''))
        self.assertNotIn('投票', console())
        save = self.begin_save()
        self.complete(self.request(save), b'after')
        self.result(save, b'after')

    def test_vote_racing_with_save_returns_promptly_without_deleting_engine_requests(self):
        self.active()
        save = self.begin_save()
        req = self.request(save)
        ballot = self.cloud / 'voting'
        ballot.write_bytes(b'1')
        out, err = save.communicate(timeout=3)
        self.assertEqual(save.returncode, 75, err)
        self.assertEqual(out, b'')
        self.assertEqual((self.cloud / 'save.request').read_text(), req)
        self.assertIn(b'TABMP_VOTING', self.call('status'))
        self.assertFalse((self.base / 'latest').exists())

    def test_abandon_requires_current_empty_vote_confirmation_and_engine_ack(self):
        self.active()
        vacancy = '0123abcd' * 4
        action = ('abandon', '--discard-unsaved', vacancy)
        ballot, empty = self.cloud / 'voting', self.cloud / 'voting.empty'
        request = self.cloud / 'abandon.request'
        self.call(*action, success=False)
        empty.write_text(vacancy)
        self.call(*action, success=False)
        ballot.write_bytes(b'1')
        status = ('TABMP_RUNNING\nTABMP_OPTIONS 2 0\nTABMP_VOTING\nTABMP_VOTING_EMPTY ' + vacancy + '\n').encode()
        self.assertEqual(self.call('status'), status)
        console = subprocess.run(['bash', str(HERE / 'try-room.sh'), '--status'], env=self.env,
                                 capture_output=True, timeout=5, check=True)
        self.assertIn('当前无人在线', console.stdout.decode())
        self.assertNotIn(vacancy.encode(), console.stdout)
        self.assertFalse(request.exists())
        for args in ((), (vacancy,), ('--discard-unsaved',), ('yes', vacancy), ('--discard-unsaved', 'x' * 32),
                     ('--discard-unsaved', '0' * 32), ('--discard-unsaved', 'e' * 32), (*action[1:], 'extra')):
            self.call('abandon', *args, success=False)
            self.assertFalse(request.exists())
        self.call('cancel', success=False)
        self.assertFalse((self.cloud / 'cancel.request').exists())
        self.assertIn(b'TABMP_VOTING_EMPTY', self.call('status'))
        for path in (request, self.cloud / 'abandon.request.tmp'):
            path.symlink_to(empty)
            self.call(*action, success=False)
            self.assertEqual(empty.read_text(), vacancy)
            path.unlink()

        def submit():
            proc = subprocess.Popen(self.command(*action), env=self.env, stdin=subprocess.DEVNULL,
                                    stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            deadline = time.monotonic() + 3
            while not request.exists() and proc.poll() is None and time.monotonic() < deadline:
                time.sleep(.01)
            self.assertIsNone(proc.poll())
            self.assertEqual(request.read_text(), vacancy)
            return proc

        # A player returns. No ACK and no closure. A later vacancy uses
        # a fresh token even if the same ballot remains on screen.
        with submit() as pending:
            empty.unlink()
            self.result(pending)
        request.unlink()
        self.assertNotIn(b'TABMP_VOTING_EMPTY', self.call('status'))
        self.assertFalse((self.base / 'abandoned').exists())
        self.call(*action, success=False)
        empty.write_text('e' * 32)
        self.call(*action, success=False)
        self.assertFalse(request.exists())
        vacancy = 'e' * 32
        action = ('abandon', '--discard-unsaved', vacancy)
        (self.cloud / 'finish.request').write_bytes(b'1')
        self.assertIn(b'TABMP_VOTING_EMPTY', self.call('status'))
        with submit() as pending:
            (self.cloud / 'abandoned').write_bytes(b'1')
            empty.unlink()
            self.assertEqual(pending.communicate(timeout=3), (b'TABMP_ENDING\n', b''))
            self.assertEqual(pending.returncode, 0)
        self.assertEqual(self.call('status'), b'TABMP_ENDING\nTABMP_OPTIONS 2 0\n')
        self.assertFalse((self.base / 'abandoned').exists())
        self.assertFalse((self.cloud / 'cancelled').exists())
        self.assertFalse((self.cloud / 'finished').exists())
        ballot.unlink()
        (self.cloud / 'finish.request').unlink()
        for action in ('cancel', 'save', 'finish', 'pause', 'resume'):
            self.call(action, success=False)
        self.assertFalse((self.cloud / 'finish.request').exists())
        self.assertFalse((self.cloud / 'save.request').exists())

    def test_invalid_empty_ballot_metadata_does_not_disable_rejoin_or_enable_abandonment(self):
        self.active()
        (self.cloud / 'voting').write_bytes(b'1')
        empty = self.cloud / 'voting.empty'
        for value in (b'0' * 32, b'A' * 32, b'a' * 32 + b'\n', SECRET, None):
            if value is None:
                empty.symlink_to(self.cloud / 'started')
            else:
                empty.write_bytes(value)
            self.assertEqual(self.call('status'), b'TABMP_RUNNING\nTABMP_OPTIONS 2 0\nTABMP_VOTING\n')
            self.call('verify')
            self.call('abandon', '--discard-unsaved', 'a' * 32, success=False)
            self.assertFalse((self.cloud / 'abandon.request').exists())
            empty.unlink()

    def test_invalid_vote_files_cannot_trigger_requests_or_leak_data(self):
        self.active()
        ballot = self.cloud / 'voting'
        for value in (b'0', b'11', SECRET, None):
            if value is None:
                ballot.symlink_to(self.cloud / 'started')
            else:
                ballot.write_bytes(value)
            self.call('status', success=False)
            self.call('finish', success=False)
            self.assertFalse((self.cloud / 'finish.request').exists())
            ballot.unlink()
        self.assertEqual(self.call('status'), b'TABMP_RUNNING\nTABMP_OPTIONS 2 0\n')

    def test_host_seat_may_be_reclaimed_before_start(self):
        self.active()
        log = self.root / ROOM / 'room.log'
        log.write_text('TAKEN  1\n')
        self.assertEqual(self.call('status'), b'TABMP_RUNNING\nTABMP_OPTIONS 2 0\n')
        (self.cloud / 'started').unlink()
        lobby = b'TABMP_LOBBY\nTABMP_OPTIONS 2 0\n'
        taken = lobby + b'TABMP_HOST_TAKEN\n'
        self.assertEqual(self.call('status'), taken)
        with log.open('a') as stream:
            stream.write('TAKEN  2\nVACANT  1\nTAKEN  1 private-ticket-value\n')
            stream.flush()
            self.assertEqual(self.call('status'), lobby)
            stream.write('TAKEN  1\nVACANT  2\n')
            stream.flush()
            self.assertEqual(self.call('status'), taken)
        log.unlink()
        log.symlink_to(self.base / 'options')
        self.assertEqual(self.call('status'), lobby)

    def test_early_begin_needs_an_invite_and_an_engine_ack(self):
        self.active()
        (self.cloud / 'started').unlink()
        self.call('begin', success=False)
        (self.root / ROOM / 'code').write_bytes(b'12345678')
        request = self.cloud / 'start.request'
        accepted = self.cloud / 'start.accepted'
        request.symlink_to(self.root / ROOM / 'code')
        self.call('begin', success=False)
        self.assertTrue(request.is_symlink())
        request.unlink()
        self.call('begin', 'extra', success=False)
        for approve in (False, True):
            with subprocess.Popen(self.command('begin'), env=self.env, stdout=subprocess.PIPE,
                                  stderr=subprocess.PIPE) as command:
                deadline = time.monotonic() + 3
                while not request.exists() and command.poll() is None and time.monotonic() < deadline:
                    time.sleep(.01)
                self.assertEqual(request.read_bytes(), b'1')
                if approve:
                    accepted.write_bytes(b'1')
                else:
                    request.unlink()
                stdout, stderr = command.communicate(timeout=4)
                if approve:
                    self.assertEqual((stdout, stderr, command.returncode), (b'TABMP_STARTING\n', b'', 0))
                else:
                    self.assertNotEqual(command.returncode, 0)
                    self.assertEqual(stdout, b'')
                    self.assertNotIn(b'private-ticket-value', stderr)
            self.assertFalse(request.exists())
        self.assertEqual(self.call('begin'), b'TABMP_STARTING\n')
        (self.cloud / 'started').write_bytes(b'1')
        self.call('begin', success=False)
        self.assertFalse(request.exists())
        self.assertEqual(self.call('status'), b'TABMP_RUNNING\nTABMP_OPTIONS 2 0\nTABMP_CODE 12345678\n')

    def test_guest_pipe_is_separate_from_logs_password_and_room_lock(self):
        script = (HERE / 'try-room.sh').read_text()
        self.assertIn('if (( invite )); then room_env+=(TABMP_CLOUD_DROPIN=1); fi', script)
        part = script[script.index('    (\n        if (( invite )); then'):script.index('    gateway=$!')]
        (self.root / 'test').mkdir()
        (self.root / 'test' / 'public_room.py').write_text('''
import sys, os
assert "--guest-feed" in sys.argv
assert sys.stdin.buffer.read() == b"password"
assert os.read(3, 1000) == b"guest-data"
print("ready")
''')
        (self.root / 'password').write_bytes(b'password')
        start = '''
            set -euo pipefail
            exec 9>room.lock
            probe() {
                if [[ -e /proc/self/fd/9 ]]; then exit 2; fi
                printf guest-data
            }
            d=test; room=/home/probe/active/room-test; port=1234; n=3; invite=1
            public_ip=192.0.2.1; bind_ip=127.0.0.1; public_port=25565
            route_args=(); invite_args=(); invite_input=password
        '''
        completed = subprocess.run(['bash', '-c', start + part + 'wait "$!"'], capture_output=True,
                                   cwd=self.root, timeout=5)
        self.assertEqual((completed.returncode, completed.stderr, completed.stdout), (0, b'', b''))
        self.assertEqual((self.root / 'test' / 'public.log').read_bytes(), b'ready\n')

    def wait_cancel(self, command):
        request = self.cloud / 'cancel.request'
        deadline = time.monotonic() + 3
        while not request.exists() and command.poll() is None and time.monotonic() < deadline:
            time.sleep(.01)
        self.assertIsNone(command.poll())
        self.assertEqual(request.read_bytes(), b'1')
        self.assertFalse((self.cloud / 'cancel.request.tmp').exists())

    def test_first_frame_recall_is_a_cancellable_lobby_until_started(self):
        self.active()
        log = self.root / ROOM / 'room.log'
        log.write_text('TAKEN  1\nRECALL  1\nRECALL  2\nTAKEN  1 extra\n')
        self.assertEqual(self.call('status'), b'TABMP_RUNNING\nTABMP_OPTIONS 2 0\n')
        (self.cloud / 'started').unlink()
        lobby = b'TABMP_LOBBY\nTABMP_OPTIONS 2 0\n'
        self.assertEqual(self.call('status'), lobby + b'TABMP_HOST_RECALL\n')
        for action in ('save', 'finish'):
            self.call(action, success=False)
            self.assertFalse((self.cloud / (action + '.request')).exists())
        with log.open('a') as stream:
            stream.write('VACANT  1\n')
            stream.flush()
            self.assertEqual(self.call('status'), lobby)
            stream.write('RECALL  1\n')
        with subprocess.Popen(self.command('cancel'), env=self.env, stdout=subprocess.PIPE,
                              stderr=subprocess.PIPE) as command:
            self.wait_cancel(command)
            (self.cloud / 'cancelled').write_bytes(b'1')
            self.assertEqual(command.communicate(timeout=3), (b'TABMP_ENDING\n', b''))
            self.assertEqual(command.returncode, 0)
        self.assertEqual(self.call('status'), b'TABMP_ENDING\nTABMP_OPTIONS 2 0\n')

    def test_lobby_cancel_waits_for_engine_then_reports_persistent_outcome(self):
        self.active()
        (self.cloud / 'started').unlink()
        with subprocess.Popen(self.command('cancel'), env=self.env, stdout=subprocess.PIPE,
                              stderr=subprocess.PIPE) as command:
            self.wait_cancel(command)
            self.assertEqual(self.call('status'), b'TABMP_LOBBY\nTABMP_OPTIONS 2 0\n')
            (self.cloud / 'cancelled').write_bytes(b'1')
            self.assertEqual(command.communicate(timeout=3), (b'TABMP_ENDING\n', b''))
            self.assertEqual(command.returncode, 0)
        self.assertFalse(list(self.cloud.glob('*.request')))
        self.assertEqual(self.call('status'), b'TABMP_ENDING\nTABMP_OPTIONS 2 0\n')
        self.assertEqual(self.call('cancel'), b'TABMP_ENDING\n')
        (self.root / 'current').unlink()
        marker = self.base / 'cancelled'
        marker.write_bytes(b'1')
        self.assertEqual(self.call('status'), b'TABMP_CANCELLED\n')
        self.assertEqual((self.base / 'input/session.zxsav').read_bytes(), b'initial')
        self.assertFalse((self.base / 'latest').exists())
        marker.write_bytes(b'1\n')
        self.call('status', success=False)
        marker.unlink()
        marker.symlink_to(self.cloud / 'cancelled')
        self.call('status', success=False)

    def test_cancel_never_ends_a_started_game_or_uses_untrusted_files(self):
        self.active()
        self.call('cancel', 'extra', success=False)
        (self.cloud / 'cancel.request').write_bytes(b'1')
        (self.root / ROOM / 'room.log').write_bytes(b'CANCELLED\n')
        self.call('cancel', success=False)
        self.assertFalse(list(self.cloud.glob('*.request')))
        (self.root / ROOM / 'room.log').unlink()
        started = self.cloud / 'started'
        started.unlink()
        with subprocess.Popen(self.command('cancel'), env=self.env, stdout=subprocess.PIPE,
                              stderr=subprocess.PIPE, start_new_session=True) as command:
            self.wait_cancel(command)
            started.write_bytes(b'1')
            self.result(command)
        self.assertFalse(list(self.cloud.glob('*.request')))
        self.assertEqual(self.call('status'), b'TABMP_RUNNING\nTABMP_OPTIONS 2 0\n')
        started.unlink()
        target = self.cloud / 'target'
        target.write_bytes(b'1')
        for name in ('cancel.request', 'cancel.request.tmp', 'cancelled', 'started', 'finish.request', 'finished'):
            path = self.cloud / name
            path.symlink_to(target)
            self.call('cancel', success=False)
            self.assertTrue(path.is_symlink())
            path.unlink()
        self.assertEqual(target.read_bytes(), b'1')
        self.assertFalse(list(self.cloud.glob('*.request')))

    def test_cancel_acknowledgement_survives_container_teardown_only_on_exact_marker(self):
        self.active()
        (self.cloud / 'started').unlink()
        log = self.root / ROOM / 'room.log'
        # Docker's exec exits without returning the acknowledgement.
        (self.tools / 'docker').write_text((self.tools / 'docker').read_text().replace(
            'exec "$@" ;;', 'exit 1 ;;'))
        log.write_bytes(b'CANCELLED private-ticket-value\n')
        self.call('cancel', success=False)
        log.write_bytes(b'TAKEN  1\nCANCELLED\n')
        self.assertEqual(self.call('cancel'), b'TABMP_ENDING\n')

    def test_pause_resume_wait_for_engine_then_finish_can_retry(self):
        self.active()
        request = self.cloud / 'pause.request'
        paused = self.cloud / 'paused'
        for verb, marker in (('pause', b'TABMP_PAUSED\n'), ('resume', b'TABMP_RUNNING\n')):
            with subprocess.Popen(self.command(verb), env=self.env, stdout=subprocess.PIPE,
                                  stderr=subprocess.PIPE) as command:
                deadline = time.monotonic() + 3
                while request.exists() != (verb == 'pause') and time.monotonic() < deadline:
                    time.sleep(.01)
                self.assertIsNone(command.poll())
                if verb == 'pause':
                    self.assertEqual(request.read_text(), '1')
                    paused.write_text('1')
                else:
                    paused.unlink()
                self.assertEqual(command.communicate(timeout=3), (marker, b''))
                self.assertEqual(command.returncode, 0)
            self.assertEqual(self.call('status'), marker + b'TABMP_OPTIONS 2 0\n')
            self.assertEqual(self.call(verb), marker)
        # Disallow other requests until the engine either closes or reports
        # a failed final save. A failed finish must be retryable.
        for _ in range(2):
            self.assertEqual(self.call('finish'), b'TABMP_ENDING\n')
            self.assertEqual((self.cloud / 'finish.request').read_text(), '1')
            self.assertEqual(self.call('status'), b'TABMP_ENDING\nTABMP_OPTIONS 2 0\n')
        for action in ('pause','resume','save'):
            self.call(action, success=False)
        (self.cloud / 'finish.failed').write_text('1')
        (self.cloud / 'finish.request').unlink()
        self.assertEqual(self.call('status'), b'TABMP_RUNNING\nTABMP_OPTIONS 2 0\nTABMP_FINISH_FAILED\n')
        self.assertEqual(self.call('finish'), b'TABMP_ENDING\n')
        self.assertFalse((self.cloud / 'finish.failed').exists())
        self.complete('final')
        (self.cloud / 'finished').write_text('final')
        (self.root / 'current').unlink()
        self.assertEqual(self.call('collect'), b'finished\n')
        self.assertEqual(self.call('status'), b'TABMP_CLOSED\n')
        (self.base / 'finished').write_text('final\n')
        self.assertEqual(self.call('status'), b'TABMP_FINAL\n')
        (self.base / 'finished').write_text('e' * 32)
        self.call('status', success=False)

    def test_empty_room_keeps_manual_intent_save_finish_and_rejoin(self):
        self.active()
        marker = self.cloud / 'waiting.empty'
        pause = self.cloud / 'pause.request'
        marker.write_text('1')
        for manual in (False, True):
            if manual:
                pause.write_text('1')
            base = b'TABMP_PAUSED' if manual else b'TABMP_RUNNING'
            self.assertEqual(self.call('status'), base + b'\nTABMP_OPTIONS 2 0\nTABMP_EMPTY\n')
            for action in ('pause', 'resume'):
                result = subprocess.run(self.command(action), env=self.env, capture_output=True, timeout=5)
                self.assertEqual(result.returncode, 76, result.stderr)
                self.assertIn('全员离线', result.stderr.decode())
                self.assertEqual(pause.exists(), manual)
        self.call('verify')
        process = self.begin_save()
        self.complete(self.request(process))
        self.result(process, b'progress')
        self.verify(self.call('fetch'), b'progress')
        self.assertEqual(pause.read_text(), '1')
        self.assertEqual(self.call('finish'), b'TABMP_ENDING\n')
        self.assertEqual(self.call('status'), b'TABMP_ENDING\nTABMP_OPTIONS 2 0\n')
        (self.cloud / 'finish.failed').write_text('1')
        (self.cloud / 'finish.request').unlink()
        self.assertEqual(self.call('status'),
                         b'TABMP_PAUSED\nTABMP_OPTIONS 2 0\nTABMP_EMPTY\nTABMP_FINISH_FAILED\n')
        (self.cloud / 'finish.failed').unlink()
        (self.cloud / 'voting').write_text('1')
        self.assertEqual(self.call('status'), b'TABMP_RUNNING\nTABMP_OPTIONS 2 0\nTABMP_VOTING\n')
        self.call('finish', success=False)
        (self.cloud / 'voting').unlink()
        marker.unlink()
        (self.cloud / 'paused').write_text('1')
        self.assertEqual(self.call('status'), b'TABMP_PAUSED\nTABMP_OPTIONS 2 0\n')

    def test_disconnect_before_ack_does_not_leave_a_new_pause_or_drop_an_old_one(self):
        self.active()
        marker = self.cloud / 'waiting.empty'
        pause = self.cloud / 'pause.request'
        for action in ('pause', 'resume'):
            if action == 'resume':
                pause.write_text('1')
                (self.cloud / 'paused').write_text('1')
            with subprocess.Popen(self.command(action), env=self.env, stdout=subprocess.PIPE,
                                  stderr=subprocess.PIPE) as proc:
                deadline = time.monotonic() + 3
                while pause.exists() != (action == 'pause') and time.monotonic() < deadline:
                    time.sleep(.01)
                marker.write_text('1')
                out, err = proc.communicate(timeout=3)
                self.assertEqual(proc.returncode, 76, err)
                self.assertEqual(out, b'')
                self.assertEqual(pause.exists(), action == 'resume')
                marker.unlink()
        marker.symlink_to(pause)
        self.call('status', success=False)
        self.call('resume', success=False)
        self.assertEqual(pause.read_text(), '1')

    def test_lobby_save_rejected_without_leaving_a_request(self):
        self.active()
        marker = self.cloud / 'started'
        marker.unlink()
        for value in (None, '0', '11'):
            if value is not None:
                marker.write_text(value)
            result = subprocess.run(self.command('save'), env=self.env, capture_output=True, timeout=5)
            self.assertNotEqual(result.returncode, 0)
            self.assertEqual(result.stderr.decode(), '对局尚未开始，请等待所有玩家入场后再保存。\n')
            self.assertEqual(result.stdout, b'')
            self.assertFalse((self.cloud / 'save.request').exists())

    def test_final_status_requires_a_matching_archived_checkpoint(self):
        self.active()
        revision = 'a' * 32
        self.complete(revision, b'previous')
        self.assertEqual(self.call('collect'), b'')
        marker = self.cloud / 'finished'
        marker.write_text('final')
        self.assertEqual(self.call('collect'), b'')
        self.verify(self.call('fetch'), b'previous')
        marker.write_text(revision)
        self.assertEqual(self.call('collect'), b'finished\n')
        self.complete('final', b'last')
        self.assertEqual(self.call('collect'), b'')
        marker.unlink()
        marker.symlink_to(self.cloud / 'latest')
        self.assertEqual(self.call('collect'), b'')
        marker.unlink()
        marker.write_text('final')
        self.assertEqual(self.call('collect'), b'finished\n')
        self.verify(self.call('fetch'), b'last')

    def test_status_rechecks_markers_published_before_launch_lock_release(self):
        self.active()
        revision = 'a' * 32
        self.complete(revision, b'last')
        self.call('collect')
        (self.root / 'current').unlink()
        (self.base / 'closing').touch()
        calls = (self.root / 'calls').read_bytes()
        # Publish at the exact point between the initial marker lookup
        # and acquisition of the real launch lock. No timing assumptions.
        self.env['REAL_FLOCK'] = shutil.which('flock')
        shim = self.tools / 'flock'
        shim.write_text('''#!/usr/bin/env bash
            set -eu
            if [[ $* == "-n 7" ]]; then mv -T "$MARKER.pending" "$MARKER"; fi
            exec "$REAL_FLOCK" "$@"
        ''')
        shim.chmod(0o700)
        for name, value, expected in [('finished', revision, b'TABMP_FINAL\n'),
                                      ('finished', 'b' * 32, None),
                                      ('result', 'WON', b'TABMP_WON\n'),
                                      ('abandoned', '1', b'TABMP_ABANDONED\n')]:
            with self.subTest(name=name, value=value):
                marker = self.base / name
                self.env['MARKER'] = str(marker)
                (self.base / (name + '.pending')).write_text(value)
                try:
                    self.assertEqual(self.call('status', success=expected is not None), expected or b'')
                finally:
                    marker.unlink(missing_ok=True)
        self.assertEqual((self.root / 'calls').read_bytes(), calls)

    def test_gui_receives_only_exact_room_status_markers(self):
        self.call('upload', data=self.upload)
        for marker in ('TABMP_FINAL', 'TABMP_CANCELLED', 'TABMP_WON', 'TABMP_LOST', 'TABMP_ABANDONED'):
            (self.root / 'finish-launch').write_text(f'{marker} private-ticket-value\n{marker}\n')
            self.assertEqual(self.call('start', '1', '9000'), f'TABMP_READY\n{marker}\n'.encode())

    def test_preparation_events_follow_real_steps_and_only_stream_before_ready(self):
        import select
        script = (HERE / 'try-room.sh').read_text()
        positions = [script.index(fragment) for fragment in (
            'echo TABMP_PREP_RUNTIME', 'docker run "${remove_on_exit[@]}" --init',
            'echo TABMP_PREP_WORLD', 'bash bin/cloud-prepare.sh',
            'echo TABMP_PREP_ENGINE', 'python3 -B bin/room.py',
            'echo TABMP_PREP_SEATS', 'python3 -B "$d/room_bridge.py"',
            'ln -sT "$d" current', 'echo TABMP_READY')]
        self.assertEqual(positions, sorted(positions))
        self.call('upload', data=self.upload)
        options = script[script.index('route_args=()'):script.index('expected=${TABMP_ROOM_SHA256:-}')]
        for cloud_id, expected in [('', b'--rm'), (ID, b'')]:
            flags = subprocess.check_output(
                ['bash', '-eu', '-c', options + 'printf %s "${remove_on_exit[@]}"'],
                env=dict(self.env, cloud_id=cloud_id), cwd=self.root)
            self.assertEqual(flags, expected)
        (self.tools / 'try-room-v4411j.sh').write_text('''
            echo "TABMP_PREP_WORLD $(cat cloud/$TABMP_CLOUD_ID/password)"
            echo 'TABMP_PREP_RUNTIME /private/path'
            echo 'TABMP_PREP_SHELL'
            echo 'progress: TABMP_PREP_ENGINE'
            echo 'TABMP_PREP_SEATS '
            echo TABMP_PREP_RUNTIME
            for i in {1..100}; do
                [[ -e advance ]] && break
                sleep .05
            done
            [[ -e advance ]] || exit 1
            echo TABMP_PREP_WORLD
            echo TABMP_PREP_ENGINE
            echo TABMP_PREP_SEATS
            echo TABMP_CODE 12345678
            echo TABMP_READY
            echo TABMP_PREP_WORLD
            echo TABMP_CANCELLED
        ''')
        with subprocess.Popen(self.command('start', '2', '0', '3', '3', '1', '0', '1'),
                              env=self.env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              stderr=subprocess.PIPE) as process:
            process.stdin.write(SECRET)
            process.stdin.close()
            try:
                self.assertTrue(select.select([process.stdout], [], [], 3)[0])
                self.assertEqual(process.stdout.readline(), b'TABMP_PREP_RUNTIME\n')
            finally:
                (self.root / 'advance').touch()
            self.assertEqual(process.wait(timeout=5), 0)
            self.assertEqual(process.stdout.read(), b'TABMP_PREP_WORLD\nTABMP_PREP_ENGINE\nTABMP_PREP_SEATS\n'
                                                    b'TABMP_CODE 12345678\nTABMP_READY\nTABMP_CANCELLED\n')
            self.assertEqual(process.stderr.read(), b'')

    def room_cleanup(self):
        self.active()
        script = (HERE / 'try-room.sh').read_text()
        cleanup = script[script.index('cleanup() {'):script.index("trap 'exit 130' HUP INT TERM")]
        result = script[script.index('rc=0; wait "$pid"'):script.index('if [[ $rc == 0 && -n $cloud_id ]]')]
        shutil.copyfile(HERE / 'cloud-host.sh', self.tools / 'cloud-host-v4411j.sh')
        start = '''
            set -euo pipefail
            d=$1; cloud_id=$2; c=$3; base=cloud/$2
            room=room-test; gateway=; bridge=; n=1; invite=0; cpu_limit=4; workers=4; outcome=
            probe() { (cd "$HOME/probe"; "$@"); }
            timeout() { shift; "$@"; }
            docker() {
                case $1 in
                    inspect)
                        echo inspect >> inspections
                        if [[ -e wrong-label ]]; then echo wrong; return 0; fi
                        if [[ -e fail-inspect ]]; then
                            if [[ $(<fail-inspect) == once ]]; then unlink fail-inspect; fi
                            return 125
                        fi
                        DOCKER_HOST=unix:///var/run/docker.sock command docker "$@";;
                    stop|rm) DOCKER_HOST=unix:///var/run/docker.sock command docker "$@";;
                    *) exit 9;;
                esac
            }
            sleep() { true; }
            (exit "$4") &
            pid=$!
        '''
        def run(line, code=0, interrupted=False):
            # Some tests run several independent supervisor exits against the
            # same synthetic host. Give each one a new running fixture.
            if (self.root / 'stopped').exists():
                for path in ('lifecycle', 'stopped', 'removed'):
                    (self.root / path).unlink(missing_ok=True)
                (self.root / 'labels').write_text(LABELS)
            (self.root / ROOM / 'room.log').write_text('COMPLETE\n' + line + '\n')
            finish = 'rc=0; exit 130' if interrupted else result + '\nexit "$rc"'
            return subprocess.run(['bash', '-c', start + cleanup + finish,
                                   'try-room', ROOM, ID, CONTAINER, str(code)],
                                  env=self.env, cwd=self.root, capture_output=True, timeout=8)

        return run

    def test_docker_retries_keep_the_final_revision_and_never_stop_an_unknown_room(self):
        run = self.room_cleanup()
        self.complete('final', b'last')
        (self.cloud / 'finished').write_text('final')
        bad = self.root / 'wrong-label'
        bad.touch()
        self.assertNotEqual(run('normal').returncode, 0)
        self.assertEqual((self.root / 'inspections').read_text().splitlines(), ['inspect'])
        self.assertFalse((self.root / 'stopped').exists())
        self.assertFalse((self.base / 'latest').exists())
        bad.unlink()
        (self.root / 'fail-inspect').write_text('always')
        self.assertNotEqual(run('normal').returncode, 0)
        self.assertFalse((self.root / 'stopped').exists())
        self.assertFalse((self.base / 'latest').exists())
        (self.root / 'fail-inspect').write_text('once')
        (self.root / 'fail-marker').write_text('once')
        done = run('normal')
        self.assertEqual(done.returncode, 0, done.stderr)
        self.assertIn(b'TABMP_FINAL', done.stdout)
        self.assertEqual(len((self.root / 'inspections').read_text().splitlines()), 6)
        self.assertEqual((self.root / 'retries').read_text().splitlines(), ['marker'])
        self.assertTrue((self.root / 'stopped').exists())
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['stop', 'rm'])
        self.assertEqual(self.call('status'), b'TABMP_FINAL\n')
        self.verify(self.call('fetch'), b'last')

    def test_four_transient_copy_errors_still_publish_before_cleanup(self):
        run = self.room_cleanup()
        self.complete('final', b'last')
        (self.cloud / 'finished').write_text('final')
        (self.root / 'fail-copy').write_text('four')
        done = run('normal')
        self.assertEqual(done.returncode, 0, done.stderr)
        self.assertEqual((self.root / 'copy-attempts').read_text().splitlines(), ['check'] * 5)
        self.assertIn(b'TABMP_FINAL\n', done.stdout)
        self.assertNotIn(b'TABMP_ARCHIVE_PENDING', done.stdout)
        self.assertFalse((self.base / 'recovery').exists())
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['stop', 'rm'])
        self.assertEqual(self.call('status'), b'TABMP_FINAL\n')
        self.verify(self.call('fetch'), b'last')

    def test_expired_lobby_without_checkpoint_does_not_retain_container(self):
        run = self.room_cleanup()
        (self.cloud / 'started').unlink()
        expired = run('expired', code=1)
        self.assertNotEqual(expired.returncode, 0)
        self.assertNotIn(b'TABMP_ARCHIVE_PENDING', expired.stdout)
        self.assertFalse((self.base / 'recovery').exists())
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['stop', 'rm'])
        self.assertEqual(self.call('status'), b'TABMP_CLOSED\n')

    def test_only_confirmed_container_identity_and_state_allow_supervisor_stop(self):
        run = self.room_cleanup()
        for old, new in [(CONTAINER, '0' * 64), ('managed', 'other'), (ID, 'c' * 32),
                         (ROOM, 'logs/room-Other123'), ('true', 'unknown')]:
            with self.subTest(label=old):
                (self.root / 'labels').write_text(LABELS.replace(old, new))
                self.assertNotEqual(run('normal').returncode, 0)
                self.assertFalse((self.root / 'lifecycle').exists())
                self.assertFalse((self.base / 'stop').exists())

    def test_interrupted_supervisor_cannot_retire_a_potentially_live_engine(self):
        run = self.room_cleanup()
        self.complete('a' * 32, b'previous')
        self.assertNotEqual(run('in progress', interrupted=True).returncode, 0)
        self.call('recover', success=False)
        self.assertFalse((self.root / 'lifecycle').exists())
        self.assertFalse((self.base / 'stop').exists())
        self.assertFalse((self.base / 'latest').exists())
        (self.root / 'labels').write_text(LABELS.replace(' true', ' false'))
        self.fetch_archive(b'previous', unconfirmed=True)
        self.assertEqual(self.call('status'), b'TABMP_CLOSED\n')
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['rm'])

    def test_release_retry_checks_archive_and_leaves_a_new_room_alone(self):
        run = self.room_cleanup()
        self.complete('final', b'last')
        (self.cloud / 'finished').write_text('final')
        (self.root / 'fail-stop').touch()
        self.assertNotEqual(run('normal').returncode, 0)
        self.assertEqual(self.call('status'), b'TABMP_FINAL\n')
        self.assertTrue((self.base / 'retire').exists())
        self.assertFalse((self.base / 'recovery').exists())
        calls = (self.root / 'calls').read_bytes()
        (self.root / 'fail-stop').unlink()
        current = self.root / 'current'
        current.symlink_to(ROOM)
        self.call('recover', success=False)
        current.unlink()
        current.symlink_to('logs/room-Other123')
        (self.root / 'labels').write_text(LABELS.replace(ID, 'c' * 32))
        self.call('recover', success=False)
        (self.root / 'labels').write_text(LABELS)
        backup = self.base / 'saves/final/session.zxsav'
        backup.write_bytes(b'changed')
        self.call('recover', success=False)
        self.call('fetch', success=False)
        backup.write_bytes(b'last')
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['stop'])
        self.fetch_archive(b'last')
        self.fetch_archive(b'last')
        self.assertEqual(os.readlink(current), 'logs/room-Other123')
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['stop', 'stop', 'rm'])
        self.assertFalse((self.base / 'retire').exists())
        self.assertEqual((self.root / 'calls').read_bytes(), calls)
        self.assertFalse((self.root / 'copies').exists())

    def test_expired_lobby_retries_removal_without_offering_a_save(self):
        run = self.room_cleanup()
        (self.cloud / 'started').unlink()
        (self.root / 'fail-rm').touch()
        self.assertNotEqual(run('expired', code=1).returncode, 0)
        self.assertEqual((self.base / 'retire').read_text().strip(), 'empty')
        (self.root / 'fail-rm').unlink()
        self.call('fetch', success=False)
        self.assertFalse((self.base / 'retire').exists())
        self.assertFalse((self.base / 'latest').exists())
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['stop', 'rm', 'rm'])

    def test_missing_container_requires_positive_absence_not_a_docker_outage(self):
        run = self.room_cleanup()
        self.complete('final', b'last')
        (self.cloud / 'finished').write_text('final')
        (self.root / 'fail-rm').touch()
        self.assertNotEqual(run('normal').returncode, 0)
        (self.root / 'unavailable').touch()
        self.fetch_archive(b'last')
        self.assertTrue((self.base / 'retire').exists())
        (self.root / 'unavailable').unlink()
        (self.root / 'removed').touch()
        self.fetch_archive(b'last')
        self.assertFalse((self.base / 'retire').exists())
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['stop', 'rm'])
        self.assertFalse((self.root / 'copies').exists())

    def test_retained_stop_and_removal_failures_resume_at_the_right_step(self):
        run = self.room_cleanup()
        self.complete('c' * 32, b'last')
        (self.root / 'fail-copy').touch()
        (self.root / 'fail-stop').touch()
        self.assertNotEqual(run('failed', code=1).returncode, 0)
        self.assertEqual((self.base / 'stop').read_text().strip(), CONTAINER)
        (self.root / 'fail-copy').unlink()
        self.call('recover', success=False)
        self.assertFalse((self.root / 'copies').exists())
        (self.root / 'fail-stop').unlink()
        (self.root / 'fail-rm').touch()
        self.fetch_archive(b'last', unconfirmed=True)
        self.assertFalse((self.base / 'stop').exists())
        self.assertTrue((self.base / 'retire').exists())
        self.assertFalse((self.base / 'recovery').exists())
        self.assertEqual(self.call('status'), b'TABMP_CLOSED\n')
        copies = (self.root / 'copies').read_bytes()
        (self.root / 'fail-rm').unlink()
        self.fetch_archive(b'last', unconfirmed=True)
        self.assertFalse((self.base / 'retire').exists())
        self.assertEqual((self.root / 'copies').read_bytes(), copies)
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(),
                         ['stop', 'stop', 'stop', 'rm', 'rm'])

    def test_natural_result_survives_failed_collection_of_the_previous_save(self):
        run = self.room_cleanup()
        self.complete('a' * 32, b'previous')
        (self.root / 'fail-copy').touch()
        self.assertNotEqual(run('RESULT WON').returncode, 0)
        self.assert_retained()
        (self.root / 'fail-copy').unlink()
        self.fetch_archive(b'previous')
        self.assertEqual(self.call('status'), b'TABMP_WON\n')
        self.assertFalse((self.base / 'finished').exists())

    def empty_outcome(self, outcome):
        run = self.room_cleanup()
        if outcome == 'ABANDONED':
            (self.cloud / 'abandoned').write_text('1')
        (self.cloud / 'runner.alive').touch()
        (self.cloud / 'input').mkdir()
        (self.cloud / 'input/settings.txt').write_bytes(GAME)
        (self.cloud / 'prepared').mkdir()
        (self.cloud / 'prepared/session.zxsav').write_bytes(b'opening copy')
        (self.cloud / 'prepare-logs-abc123_x/engine').mkdir(parents=True)
        (self.cloud / 'prepare-logs-abc123_x/engine/test.log').write_bytes(SECRET)
        (self.cloud / 'prepare-logs-abc123_x/engine/ZXLog_record_woven_probe1.txt').write_bytes(SECRET)
        outage = self.root / 'fail-inspect'
        outage.touch()
        failed = run(outcome if outcome == 'ABANDONED' else 'RESULT ' + outcome)
        self.assertNotEqual(failed.returncode, 0)
        self.assertEqual((self.base / 'recovery').read_text().strip(), outcome)
        outage.unlink()
        self.call('recover', success=False)
        self.assertFalse((self.root / 'copies').exists())
        self.assertFalse((self.root / 'lifecycle').exists())
        (self.root / 'labels').write_text(LABELS.replace(' true', ' false'))

    def test_recover_verified_empty_victory_after_inspect_outage(self):
        self.empty_outcome('WON')
        accepted = self.cloud / 'start.accepted'
        accepted.write_bytes(b'0')
        self.call('recover', success=False)
        self.assertFalse((self.root / 'lifecycle').exists())
        accepted.write_bytes(b'1')
        self.call('fetch', success=False)  # no checkpoint to download
        self.assertEqual(self.call('status'), b'TABMP_WON\n')
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['rm'])
        self.assertFalse((self.base / 'recovery').exists())
        self.assertFalse((self.base / 'latest').exists())

    def test_failed_first_save_can_finish_without_publishing_an_archive(self):
        run = self.room_cleanup()
        (self.cloud / 'saves').mkdir()
        (self.cloud / 'save.failed').write_bytes(b'a' * 32)
        done = run('RESULT LOST')
        self.assertEqual(done.returncode, 0, done.stderr)
        self.assertEqual(self.call('status'), b'TABMP_LOST\n')
        self.assertFalse((self.base / 'latest').exists())
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['stop', 'rm'])

    def test_empty_failure_cannot_retire_unidentified_or_nonempty_saves(self):
        run = self.room_cleanup()
        saves = self.cloud / 'saves'
        saves.mkdir()
        notice = self.cloud / 'save.failed'
        (self.cloud / 'finish.failed').write_bytes(b'1')
        notice.write_bytes(b'not-a-revision')
        self.assertNotEqual(run('RESULT WON').returncode, 0)
        self.assert_retained()
        notice.write_bytes(b'a' * 32)
        request = self.cloud / 'save.request'
        request.write_bytes(b'b' * 32)
        self.assertNotEqual(run('RESULT WON').returncode, 0)
        self.assert_retained()
        request.unlink()
        orphan = saves / '.pending-orphan'
        orphan.write_bytes(b'partial')
        self.assertNotEqual(run('RESULT WON').returncode, 0)
        self.assert_retained()
        self.assertEqual(orphan.read_bytes(), b'partial')
        self.assertFalse((self.base / 'result').exists())

    def test_recover_verified_abandonment_after_failed_first_finish(self):
        self.empty_outcome('ABANDONED')
        saves = self.cloud / 'saves'
        saves.mkdir()
        failed = self.cloud / 'finish.failed'
        failed.write_bytes(b'0')
        self.call('recover', success=False)
        failed.write_bytes(b'1')
        notice = self.cloud / 'save.failed'
        notice.write_bytes(b'z' * 32)
        self.call('recover', success=False)
        notice.write_bytes(b'f' * 32)
        orphan = saves / '.pending-orphan'
        orphan.mkdir()
        self.call('recover', success=False)
        self.assertFalse((self.root / 'lifecycle').exists())
        orphan.rmdir()
        self.assertEqual(self.call('recover'), b'')
        self.assertEqual(self.call('status'), b'TABMP_ABANDONED\n')
        self.assertFalse((self.base / 'latest').exists())
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['rm'])

    def test_missing_pointer_never_retires_an_orphaned_checkpoint(self):
        run = self.room_cleanup()
        self.complete('c' * 32, b'checkpoint')
        (self.cloud / 'latest').unlink()
        self.assertNotEqual(run('RESULT WON').returncode, 0)
        self.assert_retained()
        result = subprocess.run(self.command('fetch'), env=self.env, capture_output=True, timeout=5)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(result.stdout, b'')
        self.assertIn('末帧归档暂未确认', result.stderr.decode())
        self.assert_retained()
        self.assertTrue((self.base / 'recovery').exists())
        (self.cloud / 'latest').write_text('c' * 32)
        self.fetch_archive(b'checkpoint')
        self.assertEqual(self.call('status'), b'TABMP_WON\n')

    def test_recover_verified_empty_abandonment_retries_only_removal(self):
        self.empty_outcome('ABANDONED')
        (self.root / 'fail-rm').touch()
        self.assertEqual(self.call('recover'), b'')
        self.assertEqual(self.call('status'), b'TABMP_ABANDONED\n')
        self.assertEqual((self.base / 'retire').read_text().strip(), 'empty')
        copies = (self.root / 'copies').read_bytes()
        # Recover a disconnect after the receipt, before retiring the claim.
        (self.base / 'recovered').rename(self.base / 'recovery')
        (self.root / 'fail-rm').unlink()
        self.call('recover')
        self.assertEqual((self.root / 'copies').read_bytes(), copies)
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['rm', 'rm'])
        self.assertFalse((self.base / 'retire').exists())
        self.assertFalse((self.base / 'recovery').exists())

    def test_no_empty_recovery_without_a_complete_consistent_manifest(self):
        self.empty_outcome('LOST')

        def retained():
            self.call('recover', success=False)
            self.assertFalse((self.root / 'lifecycle').exists())
            self.assertTrue((self.base / 'recovery').exists())
            self.assertFalse((self.base / 'result').exists())
            self.assertFalse((self.base / 'retire').exists())

        (self.root / 'fail-manifest').touch()
        retained()  # even a complete stream needs a successful Docker exit
        (self.root / 'fail-manifest').unlink()
        manifest = self.root / 'override-manifest'
        with tarfile.open(manifest, 'w', format=tarfile.USTAR_FORMAT) as archive:
            archive.add(self.cloud, arcname='cloud')
            end = archive.offset
        raw = manifest.read_bytes()
        for data in (b'', raw[:end], raw[:end + 512], raw[:end] + b'?' * 512 + bytes(1024),
                     raw + b'hidden', raw[:end] + raw):
            manifest.write_bytes(data)
            retained()
        manifest.unlink()
        for name in ('saves', 'latest', 'finished', 'abandoned', 'unknown'):
            path = self.cloud / name
            if name == 'saves':
                path.mkdir()
                retained()
                path.rmdir()
            else:
                path.write_text('1')
                retained()
                path.unlink()
        (self.cloud / 'started').unlink()
        retained()
        (self.cloud / 'started').symlink_to('runner.alive')
        retained()
        (self.cloud / 'started').unlink()
        (self.cloud / 'started').write_text('1')
        (self.base / 'latest').write_text('a' * 32)
        retained()
        (self.base / 'latest').unlink()
        (self.base / 'saves/unknown').touch()
        retained()
        (self.base / 'saves/unknown').unlink()
        with tarfile.open(manifest, 'w', format=tarfile.PAX_FORMAT) as archive:
            archive.add(self.cloud, arcname='cloud')
        self.assertEqual(self.call('recover'), b'')
        self.assertEqual(self.call('status'), b'TABMP_LOST\n')
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['rm'])

    def pending_archive(self, req='final', code=0, previous=False, finished=True, unobserved=False):
        run = self.room_cleanup()
        if previous:
            self.complete('a' * 32, b'previous')
            self.call('collect')
        self.complete(req, b'last')
        if finished:
            (self.cloud / 'finished').write_text(req)
        (self.root / 'fail-copy').touch()
        if unobserved:
            (self.root / 'fail-inspect').write_text('always')
        failed = run('normal', code)
        self.assertNotEqual(failed.returncode, 0)
        self.assertIn(b'TABMP_ARCHIVE_PENDING\n', failed.stdout)
        self.assertNotIn(b'TABMP_FINAL', failed.stdout)
        self.assertEqual((self.base / 'recovery').read_text().strip(), 'prior' if code else 'final')
        self.assertFalse((self.base / 'finished').exists())
        if unobserved:
            (self.root / 'fail-inspect').unlink()
            self.assertFalse((self.root / 'lifecycle').exists())
        else:
            self.assert_retained()
        self.assertFalse((self.base / 'saves' / req).exists())
        self.assertEqual(self.call('status'), b'TABMP_CLOSED\n')

    def assert_retained(self):
        # A stopped managed container still supports docker cp. It must
        # neither occupy a running-room slot nor be removed before recovery.
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['stop'])
        self.assertTrue((self.root / 'stopped').exists())
        self.assertFalse((self.root / 'removed').exists())

    def fetch_archive(self, expected, unconfirmed=False):
        result = subprocess.run(self.command('fetch'), env=self.env, capture_output=True, timeout=10)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stderr, b'TABMP_ARCHIVE_UNCONFIRMED\n' if unconfirmed else b'')
        self.assertTrue(result.stdout.startswith(b'PK\x03\x04'))
        self.verify(result.stdout, expected)

    def archive_rate(self, kbps):
        edge = self.tools / 'room-edge-v4'
        edge.mkdir(mode=0o700)
        path = edge / 'archive-kbps'
        path.write_text(f'{kbps}\n')
        path.chmod(0o600)
        return path

    def test_live_save_and_fetch_pace_the_zip_after_releasing_both_locks(self):
        import fcntl
        import select

        self.active()
        self.archive_rate(192)
        data = os.urandom(18913)
        for action in ('save', 'fetch'):
            with self.subTest(action=action):
                transfer = self.begin_transfer(action)
                if action == 'save':
                    self.complete(self.request(transfer), data)
                self.assertTrue(select.select([transfer.stdout], [], [], 6)[0])
                prefix = os.read(transfer.stdout.fileno(), 4096)
                self.assertTrue(prefix.startswith(b'PK'))
                first = time.monotonic()
                for path in (self.base, self.base / 'saves'):
                    fd = os.open(path, os.O_RDONLY | os.O_DIRECTORY)
                    try:
                        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                    finally:
                        os.close(fd)
                rest, err = transfer.communicate(timeout=8)
                elapsed = time.monotonic() - first
                self.assertEqual((transfer.returncode, err), (0, b''))
                self.verify(prefix + rest, data)
                # 192 decimal kbps is 24,000 bytes/s. Allow scheduling slack
                # before reading the prefix, but reject a single delayed burst.
                self.assertGreater(elapsed, len(rest) / 24000 - .20)

    def test_room_close_releases_live_and_later_downloads(self):
        import select

        self.active()
        data = os.urandom(16384)
        self.complete('b' * 32, data)
        self.call('collect')
        self.archive_rate(1)  # Would take over two minutes at the live rate.
        transfer = self.begin_transfer('fetch')
        self.assertTrue(select.select([transfer.stdout], [], [], 6)[0])
        prefix = os.read(transfer.stdout.fileno(), 16)
        self.assertTrue(prefix)
        (self.root / 'current').unlink()
        rest, err = transfer.communicate(timeout=6)
        self.assertEqual((transfer.returncode, err), (0, b''))
        self.verify(prefix + rest, data)
        self.fetch_archive(data)

    def test_live_rate_reserves_time_for_the_ssh_command_deadline(self):
        self.active()
        data = bytes(2 * 1024 * 1024)
        self.complete('a' * 32, data)
        self.call('collect')
        self.archive_rate(1)
        # The two inputs need a higher rate to fit the transfer window.
        # Compression makes the actual ZIP small enough for this fast test.
        self.fetch_archive(data)

    def test_archive_rate_rejects_nonprivate_linked_and_malformed_settings(self):
        self.active()
        data = os.urandom(4096)
        self.complete('d' * 32, data)
        self.call('collect')
        path = self.archive_rate(1)
        path.chmod(0o644)
        self.fetch_archive(data)
        path.chmod(0o600)
        path.parent.chmod(0o755)
        self.fetch_archive(data)
        path.parent.chmod(0o700)
        other = path.with_name('other')
        os.link(path, other)
        self.fetch_archive(data)
        path.unlink()
        path.symlink_to(other)
        self.fetch_archive(data)
        path.unlink()
        other.rename(path)
        for bad in ('0', '-1', '01', '1\n1\n', '1\x00', '1e2', '1; exit 1'):
            path.write_text(bad)
            self.fetch_archive(data)

    def test_paced_download_preserves_packer_failure(self):
        self.active()
        self.complete('a' * 32)
        self.call('collect')
        self.archive_rate(1000)
        pair = self.base / 'saves' / ('a' * 32)
        os.link(pair / 'session.zxcheck', pair / 'extra-link')
        self.call('fetch', success=False)

    def test_fetch_during_final_copy_marks_the_previous_archive_as_a_backup(self):
        run = self.room_cleanup()
        self.complete('a' * 32, b'previous')
        self.call('collect')
        self.complete('b' * 32, b'last')
        (self.cloud / 'finished').write_text('b' * 32)
        # Hold the second Docker read while the real supervisor owns the
        # save lock. A second host window can still request the prior pair.
        gate = self.root / 'hold-copy'
        gate.touch()
        with ThreadPoolExecutor(max_workers=1) as pool:
            cleanup = pool.submit(run, 'normal')
            try:
                deadline = time.monotonic() + 3
                while not (self.root / 'copying').exists() and time.monotonic() < deadline:
                    time.sleep(.01)
                self.assertTrue((self.root / 'copying').exists())
                self.assertTrue((self.base / 'closing').exists())
                self.assertFalse((self.base / 'recovery').exists())
                self.assertFalse((self.base / 'finished').exists())
                self.fetch_archive(b'previous', unconfirmed=True)
            finally:
                gate.unlink()
            self.assertEqual(cleanup.result().returncode, 0)
        self.assertEqual(self.call('status'), b'TABMP_FINAL\n')
        self.fetch_archive(b'last')

    def test_fetch_retries_retained_final_before_downloading_previous_save(self):
        # The final tick may complete a manual save with a non-literal revision.
        req = 'b' * 32
        self.pending_archive(req, previous=True)
        (self.root / 'labels').write_text(LABELS.replace(' true', ' false'))
        calls = (self.root / 'calls').read_bytes()
        self.fetch_archive(b'previous', unconfirmed=True)
        self.assertEqual((self.base / 'latest').read_text().strip(), 'a' * 32)
        self.assert_retained()
        self.assertFalse((self.base / 'finished').exists())
        (self.root / 'fail-copy').unlink()
        current = self.root / 'current'
        current.symlink_to('logs/room-Other123')
        self.fetch_archive(b'last')
        self.assertEqual(os.readlink(current), 'logs/room-Other123')
        self.assertEqual((self.base / 'latest').read_text().strip(), req)
        self.assertEqual((self.base / 'finished').read_text().strip(), req)
        self.assertEqual((self.base / 'saves' / ('a' * 32) / 'session.zxsav').read_bytes(), b'previous')
        self.assertFalse((self.base / 'recovery').exists())
        self.assertEqual(self.call('status'), b'TABMP_FINAL\n')
        copies = (self.root / 'copies').read_bytes()
        self.fetch_archive(b'last')
        self.assertEqual((self.root / 'copies').read_bytes(), copies)
        self.assertEqual((self.root / 'calls').read_bytes(), calls)
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['stop', 'rm'])

    def test_recovery_requires_an_exact_final_marker_before_stopping_running_container(self):
        self.pending_archive(unobserved=True)
        self.call('fetch', success=False)
        (self.root / 'fail-copy').unlink()
        latest = self.cloud / 'latest'
        for invalid in (b'fi\0nal', b'final\n\n'):
            latest.write_bytes(invalid)
            self.call('recover', success=False)
        latest.write_bytes(b'final\n')
        marker = self.cloud / 'finished'
        for invalid in (b'c' * 32, b'final\n', b'fi\0nal'):
            with self.subTest(invalid=invalid):
                marker.write_bytes(invalid)
                self.call('recover', success=False)
                self.assertFalse((self.base / 'latest').exists())
                self.assertFalse((self.base / 'finished').exists())
                self.assertFalse((self.root / 'lifecycle').exists())
        marker.write_bytes(b'final')
        self.assertEqual(self.call('recover'), b'finished\n')
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['stop', 'rm'])
        self.assertEqual(self.call('status'), b'TABMP_FINAL\n')
        self.fetch_archive(b'last')

    def test_failed_runner_recovers_manual_checkpoint_only_after_stop(self):
        self.pending_archive('c' * 32, code=1, previous=True, finished=False, unobserved=True)
        (self.root / 'fail-copy').unlink()
        self.fetch_archive(b'previous', unconfirmed=True)
        self.assertFalse((self.root / 'copies').exists())
        self.assertFalse((self.root / 'lifecycle').exists())
        (self.root / 'labels').write_text(LABELS.replace(' true', ' false'))
        # The last manual checkpoint can predate the failed game's end.
        # Recovering its files must not clear the Windows backup warning.
        self.fetch_archive(b'last', unconfirmed=True)
        self.assertEqual((self.base / 'latest').read_text().strip(), 'c' * 32)
        self.assertFalse((self.base / 'finished').exists())
        self.assertFalse((self.base / 'recovery').exists())
        self.assertEqual((self.base / 'recovered').read_text().strip(), 'prior')
        self.fetch_archive(b'last', unconfirmed=True)
        self.assertEqual(self.call('status'), b'TABMP_CLOSED\n')
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['rm'])

    def test_retained_finished_marker_cannot_promote_failed_runner(self):
        self.pending_archive(code=1)
        (self.root / 'fail-copy').unlink()
        (self.root / 'labels').write_text(LABELS.replace(' true', ' false'))
        self.assertEqual(self.call('recover'), b'')
        self.assertFalse((self.base / 'finished').exists())
        self.assertEqual(self.call('status'), b'TABMP_CLOSED\n')
        self.fetch_archive(b'last', unconfirmed=True)

    def test_recover_resumes_after_publication_without_replacing_the_terminal_marker(self):
        self.pending_archive()
        (self.root / 'fail-copy').unlink()
        marker = self.base / 'finished'
        marker.write_text('b' * 32)
        self.call('recover', success=False)
        self.assert_retained()
        marker.write_text('final')
        inode = marker.stat().st_ino
        (self.root / 'fail-rm').touch()
        self.fetch_archive(b'last')
        self.assertEqual(marker.stat().st_ino, inode)
        self.assertEqual(self.call('status'), b'TABMP_FINAL\n')
        # A fetch interrupted between publishing the receipt and renaming
        # recovery must not copy the checkpoint or announce a new result.
        (self.base / 'recovered').rename(self.base / 'recovery')
        (self.root / 'fail-rm').unlink()
        copies = (self.root / 'copies').read_bytes()
        (self.base / 'result').write_text('LOST')
        self.call('recover', success=False)
        self.assertTrue((self.base / 'recovery').exists())
        self.assertFalse((self.root / 'removed').exists())
        (self.base / 'result').unlink()
        self.fetch_archive(b'last')
        self.assertEqual(marker.stat().st_ino, inode)
        self.assertEqual((self.root / 'copies').read_bytes(), copies)
        self.assertFalse((self.base / 'recovery').exists())
        self.assertFalse((self.base / 'retire').exists())

    def test_retained_copy_requires_closed_room_and_matching_container_identity(self):
        self.pending_archive(unobserved=True)
        (self.root / 'fail-copy').unlink()
        current = self.root / 'current'
        current.symlink_to(ROOM)
        self.call('recover', success=False)
        current.unlink()
        bound = self.root / ROOM / 'container.id'
        bound.write_text('0' * 64)
        self.call('recover', success=False)
        bound.write_text(CONTAINER)
        for old, new in [(CONTAINER, '0' * 64), ('managed', 'unmanaged'), (ID, 'c' * 32),
                         (ROOM, 'logs/room-Other123'), ('true', 'unknown')]:
            with self.subTest(label=old):
                (self.root / 'labels').write_text(LABELS.replace(old, new))
                self.call('recover', success=False)
        self.assertFalse((self.root / 'copies').exists())
        self.assertFalse((self.root / 'lifecycle').exists())
        self.assertTrue((self.base / 'recovery').exists())
        self.assertFalse((self.base / 'latest').exists())
        self.assertFalse((self.base / 'finished').exists())

    def test_retained_copy_rejects_partial_extra_or_nonregular_members(self):
        self.pending_archive(previous=True)
        (self.root / 'fail-copy').unlink()
        (self.root / 'labels').write_text(LABELS.replace(' true', ' false'))
        name = 'session.zxcheck'
        override = self.root / ('override-' + name)
        for kind in ('symlink', 'hardlink', 'directory', 'wrong-name', 'empty', 'extra', 'partial'):
            with self.subTest(kind=kind):
                member = tarfile.TarInfo('wrong' if kind == 'wrong-name' else name)
                member.type = {'symlink': tarfile.SYMTYPE, 'hardlink': tarfile.LNKTYPE,
                               'directory': tarfile.DIRTYPE}.get(kind, tarfile.REGTYPE)
                if member.issym() or member.islnk():
                    member.linkname = 'other'
                if member.isfile() and kind != 'empty':
                    member.size = len(b'check')
                with tarfile.open(override, 'w') as archive:
                    archive.addfile(member, BytesIO(b'check') if member.size else None)
                    if kind == 'extra':
                        archive.addfile(tarfile.TarInfo('other'))
                if kind == 'partial':
                    override.write_bytes(member.tobuf() + b'ch')
                self.call('recover', success=False)
                self.assertEqual((self.base / 'latest').read_text().strip(), 'a' * 32)
                self.assertEqual([p.name for p in (self.base / 'saves').iterdir()], ['a' * 32])
                self.assertTrue((self.base / 'recovery').exists())
                self.assertFalse((self.base / 'finished').exists())
                self.assert_retained()
        override.unlink()
        self.fetch_archive(b'last')

    def test_recovery_of_existing_revision_requires_both_members_to_match(self):
        run = self.room_cleanup()
        self.complete('final', b'last')
        (self.cloud / 'finished').write_text('final')
        # The pair reached the host, but reading the final marker failed.
        (self.root / 'fail-marker').touch()
        self.assertNotEqual(run('normal').returncode, 0)
        (self.root / 'fail-marker').unlink()
        for name, original in [('session.zxsav', b'last'), ('session.zxcheck', b'check')]:
            with self.subTest(member=name):
                retained = self.cloud / 'saves/final/checkpoint' / name
                retained.write_bytes(b'different')
                self.call('recover', success=False)
                self.assertEqual((self.base / 'saves/final' / name).read_bytes(), original)
                self.assertFalse((self.base / 'finished').exists())
                self.assert_retained()
                retained.write_bytes(original)
        self.fetch_archive(b'last')
        self.assertEqual(self.call('status'), b'TABMP_FINAL\n')
        self.assertEqual([p.name for p in (self.base / 'saves').iterdir()], ['final'])

    def test_no_cleanup_success_on_unconfirmed_revision(self):
        run = self.room_cleanup()
        req = 'e' * 32
        self.complete(req, b'prior')
        (self.cloud / 'finished').write_text(req)
        fail = self.root / 'fail-marker'
        fail.write_text('always')
        self.call('collect', success=False)
        for transport_error in (True, False):
            if not transport_error:
                fail.unlink()
                (self.cloud / 'finished').unlink()
            result = run('normal')
            self.assertNotEqual(result.returncode, 0)
            self.assertNotIn(b'TABMP_FINAL', result.stdout)
            self.assert_retained()
            self.assertFalse((self.base / 'finished').exists())
            self.fetch_archive(b'prior', unconfirmed=True)
            self.assert_retained()

    def test_room_cleanup_respects_a_verified_end_and_keeps_prior_saves(self):
        run = self.room_cleanup()
        # A failed runner cannot assert an outcome or declare that there
        # was no checkpoint to retrieve just by printing the final text.
        for line, code in [('RESULT LOST', 1), ('RESULT WON extra', 0), ('no result', 0),
                           ('ABANDONED', 1), ('ABANDONED extra', 0)]:
            failed = run(line, code)
            self.assertNotEqual(failed.returncode, 0)
            self.assert_retained()
            self.assertFalse((self.base / 'result').exists())
            self.assertFalse((self.base / 'abandoned').exists())
        won = run('RESULT WON')
        self.assertEqual(won.returncode, 0, won.stderr)
        self.assertIn(b'TABMP_WON\n', won.stdout)
        self.assertTrue((self.root / 'stopped').exists())
        self.assertEqual((self.root / 'lifecycle').read_text().splitlines(), ['stop', 'rm'])
        self.assertEqual(self.call('status'), b'TABMP_WON\n')
        self.assertFalse((self.base / 'latest').exists())
        (self.base / 'result').unlink()
        self.complete('e' * 32, b'prior')
        lost = run('RESULT LOST')
        self.assertEqual(lost.returncode, 0, lost.stderr)
        self.assertIn(b'TABMP_LOST\n', lost.stdout)
        self.assertNotIn(b'TABMP_FINAL', lost.stdout)
        self.assertEqual(self.call('status'), b'TABMP_LOST\n')
        self.verify(self.call('fetch'), b'prior')
        self.assertEqual((self.base / 'input/session.zxsav').read_bytes(), b'initial')
        (self.base / 'result').unlink()
        abandoned = run('ABANDONED')
        self.assertEqual(abandoned.returncode, 0, abandoned.stderr)
        self.assertIn(b'TABMP_ABANDONED\n', abandoned.stdout)
        self.assertNotIn(b'TABMP_FINAL', abandoned.stdout)
        self.assertNotIn(b'TABMP_CANCELLED', abandoned.stdout)
        self.assertEqual(self.call('status'), b'TABMP_ABANDONED\n')
        self.verify(self.call('fetch'), b'prior')
        self.assertEqual((self.base / 'input/session.zxsav').read_bytes(), b'initial')
        marker = self.base / 'abandoned'
        marker.write_bytes(b'1\n')
        self.call('status', success=False)
        marker.write_bytes(b'1')
        (self.base / 'cancelled').write_bytes(b'1')
        self.call('status', success=False)

    def test_verified_result_survives_reopen_without_claiming_a_final_save(self):
        self.active()
        result = self.base / 'result'
        for value in ('WON', 'LOST'):
            result.write_text(value + '\n')
            self.assertEqual(self.call('status'), f'TABMP_{value}\n'.encode())
            self.call('fetch', success=False)
        self.complete('b' * 32, b'prior')
        self.call('collect')
        self.verify(self.call('fetch'), b'prior')
        self.assertEqual(self.call('status'), b'TABMP_LOST\n')
        (self.base / 'finished').write_text('b' * 32)
        self.call('status', success=False)
        (self.base / 'finished').unlink()
        for malformed in ('WON\nLOST', 'END', 'WON MORE', '', 'LOST\n\n'):
            result.write_text(malformed)
            self.call('status', success=False)
        result.unlink()
        result.symlink_to(self.base / 'latest')
        self.call('status', success=False)

    def test_new_room_uses_only_settings_and_validated_host_options(self):
        self.call('new', 'unexpected', data=GAME, success=False)
        self.call('new', data=self.upload, success=False)
        self.call('new', data=GAME + SECRET, success=False)
        self.assertFalse(self.base.exists())
        self.call('new', data=GAME)
        self.call('upload', data=self.upload, success=False)
        self.call('new', data=GAME, success=False)
        path = self.base / 'input/settings.txt'
        self.assertEqual(list(path.parent.iterdir()), [path])
        self.assertEqual(path.read_bytes(), GAME)
        self.assertEqual(path.stat().st_mode & 0o777, 0o600)
        for options in (('3',), ('1', '0'), ('3', '5'), ('0', '1'), ('9', '02'), ('', ''), ('0', '0', '0')):
            self.call('start', '2', '9000', *options, success=False)
        self.assertFalse((self.root / 'launch').exists())
        for delay, threads in [('0', '2'), ('3', '3'), ('6', '4'), ('9', '6'), ('3', '8')]:
            self.assertEqual(self.call('start', '2', '9000', delay, threads), b'TABMP_READY\n')
            self.assertEqual((self.root / 'launch').read_text(), f'{ID} 2 9000 --public\n')
            self.assertEqual((self.root / 'options').read_text(), f'{delay} {threads}\n')
        (path.parent / 'session.zxsav').write_bytes(b'not a new game')
        self.call('start', '2', '9000', success=False)

    def test_fetch_recovers_committed_pair_after_failed_host_transfer(self):
        self.active()
        failed = self.root / 'fail-copy'
        revisions = {}
        for data in (b'first', b'second'):
            failed.touch()
            save = self.begin_save()
            revision = self.request(save)
            self.complete(revision, data)
            # The second file fails to cross the Docker boundary. Do not
            # move a partial archive or advance the host publication pointer.
            self.result(save)
            # A failed retry must emit neither a partial ZIP nor an older
            # revision in place of the known, committed one.
            self.call('fetch', success=False)
            self.assertCountEqual((self.base / 'saves').iterdir(),
                                  [self.base / 'saves' / name for name in revisions])
            self.assertEqual((self.cloud / 'latest').read_text(), revision)
            self.assertFalse((self.cloud / 'save.request').exists())
            failed.unlink()
            archive = self.call('fetch')
            self.assertTrue(archive.startswith(b'PK\x03\x04'))
            self.verify(archive, data)
            self.assertEqual((self.base / 'latest').read_text().strip(), revision)
            self.assertFalse((self.base / 'finished').exists())
            self.assertFalse(list(self.cloud.glob('*.request*')))
            revisions[revision] = data
            for name, expected in revisions.items():
                self.assertEqual((self.base / 'saves' / name / 'session.zxsav').read_bytes(), expected)
        # A different room can now be live under this same SSH alias.
        calls = (self.root / 'calls').read_bytes()
        (self.root / 'current').unlink()
        (self.root / 'current').symlink_to('logs/room-Other123')
        (self.root / 'labels').unlink()
        self.verify(self.call('fetch'), b'second')
        self.assertEqual((self.root / 'calls').read_bytes(), calls)

    def test_simultaneous_fetches_get_the_same_recovered_revision(self):
        self.active()
        self.complete('c' * 32, b'previous')
        self.call('collect')
        self.complete('d' * 32, b'new')
        gate = self.root / 'hold-copy'
        gate.touch()
        first = self.begin_transfer('fetch')
        deadline = time.monotonic() + 5
        while not (self.root / 'copying').exists() and time.monotonic() < deadline:
            time.sleep(.01)
        self.assertTrue((self.root / 'copying').exists())
        second = self.begin_transfer('fetch')
        # The second request must join recovery, not return the stale pointer.
        with self.assertRaises(subprocess.TimeoutExpired):
            second.wait(timeout=.3)
        gate.unlink()
        self.result(first, b'new')
        self.result(second, b'new')
        self.assertEqual((self.base / 'latest').read_text().strip(), 'd' * 32)
        self.assertFalse(list((self.base / 'saves').glob('.partial-*')))

    def test_fetch_never_promotes_pending_failed_or_foreign_revision(self):
        self.active()
        previous = 'c' * 32
        self.complete(previous, b'previous')
        self.call('collect')
        revision = 'd' * 32
        self.complete(revision, b'new')
        for marker, value in (('save.request', revision), ('save.failed', revision),
                              ('finished', previous), ('finish.request', '1')):
            path = self.cloud / marker
            path.write_text(value)
            self.verify(self.call('fetch'), b'previous')
            self.assertEqual((self.base / 'latest').read_text().strip(), previous)
            self.assertFalse((self.base / 'saves' / revision).exists())
            path.unlink()
        calls = (self.root / 'calls').read_bytes()
        (self.root / 'labels').write_text(LABELS.replace(ID, '0' * 32))
        self.call('fetch', success=False)
        self.assertEqual((self.root / 'calls').read_bytes(), calls)
        self.assertEqual((self.base / 'latest').read_text().strip(), previous)
        (self.root / 'labels').write_text(LABELS)
        # A transport error while checking the live pointer is not proof
        # that the earlier archive is still current.
        (self.root / 'expected').write_text('0' * 64)
        self.call('fetch', success=False)
        self.assertEqual((self.base / 'latest').read_text().strip(), previous)
        (self.root / 'expected').write_text(CONTAINER)
        # An old error on a different request must not mask a newer save.
        (self.cloud / 'save.failed').write_text(previous)
        self.verify(self.call('fetch'), b'new')

    def test_two_serial_saves_fetch_while_saving_and_final_collection(self):
        self.active()
        self.call('verify')
        first = self.begin_save()
        one = self.request(first)
        self.call('verify')
        second = self.begin_save()
        self.complete(one, b'first')
        self.result(first, b'first')
        two = self.request(second)
        self.assertNotEqual(one, two)
        calls = (self.root / 'calls').read_bytes()
        self.fetch_archive(b'first')
        self.assertEqual((self.root / 'calls').read_bytes(), calls)
        self.assertEqual((self.cloud / 'save.request').read_text(), two)
        self.complete(two, b'second')
        self.result(second, b'second')
        self.assertEqual((self.base / 'latest').read_text().strip(), two)
        self.assertEqual((self.base / 'saves' / one / 'session.zxsav').read_bytes(), b'first')
        (self.root / 'current').unlink()
        self.call('verify', success=False)
        self.complete('final', b'final')
        self.call('collect')
        self.call('collect')
        self.assertFalse((self.cloud / 'save.request').exists())
        (self.root / 'labels').unlink()
        self.verify(self.call('fetch'), b'final')

    def test_optional_password_stdin_bounds_private_mode_and_cleanup(self):
        self.call('new', data=GAME)
        password = self.base / 'password'
        info = self.root / 'password-info'
        args = ('start', '2', '9000', '3', '2')
        for data in (b'', b'a' * 257, b'\xff', b'\xef\xbb\xbftest', b'embedded\x00',
                     b'a\n', b'a\r', b'a\t', b'\x7f', b'\xc2\x9f', '中'.encode() * 86):
            self.call(*args, '1', data=data, success=False)
            self.assertFalse(password.exists())
        for bad in ('0', '01', 'password'):
            self.call(*args, bad, data=SECRET, success=False)
        self.assertFalse(info.exists())
        self.assertFalse((self.root / 'launch').exists())
        for data in (b' ', SECRET, ' 测试🚀 '.encode(), b'a' * 256):
            self.assertEqual(self.call(*args, '1', data=data), b'TABMP_READY\n')
            self.assertEqual(info.read_text().strip(), f'600 {len(data)}')
            self.assertFalse(password.exists())
        (self.root / 'stop-launch').touch()
        self.call(*args, '1', data=SECRET, success=False)
        self.assertFalse(password.exists())
        password.symlink_to(self.base / 'input/settings.txt')
        self.call(*args, '1', data=SECRET, success=False)
        self.call(*args, success=False)
        self.assertTrue(password.is_symlink())
        self.assertEqual(password.read_bytes(), GAME)

    def test_managed_start_refusals_never_publish_a_new_room(self):
        import fcntl
        self.call('new', data=GAME)
        shutil.copyfile(HERE / 'try-room.sh', self.tools / 'try-room-v4411j.sh')
        self.env.update(TABMP_PUBLIC_IP='192.0.2.7', REAL_AWK=shutil.which('awk'))
        # Run both actual scripts, stopping before any Docker or network work.
        for tool, body in {
                'ip': '''echo '[{"addr_info":[{"family":"inet","scope":"global","local":"192.0.2.7"}]}]' ''',
                'ss': 'if [[ $STOP == port ]]; then echo busy; fi',
                'docker': '[[ $1 == ps ]] || exit 125; if [[ $STOP == managed ]]; then echo managed; fi',
                'df': 'if [[ $STOP == disk ]]; then echo "dev 0 0 5499"; else echo "dev 0 0 5500"; fi',
                'awk': 'if [[ ${!#} == /proc/meminfo ]]; then echo 4249999; else exec "$REAL_AWK" "$@"; fi',
                'openssl': 'exit 125'}.items():
            (self.tools / tool).write_text('#!/usr/bin/env bash\nset -eu\n' + body + '\n')
            (self.tools / tool).chmod(0o700)

        def refused(step, hint):
            result = subprocess.run(self.command('start', '1', '0', '0', '0', '1'),
                                    env=dict(self.env, STOP=step), input=SECRET,
                                    capture_output=True, timeout=10)
            self.assertNotEqual(result.returncode, 0)
            self.assertEqual(result.stdout, b'')
            self.assertTrue(result.stderr.decode().startswith('本次未开房。'), result.stderr)
            self.assertIn(hint, result.stderr.decode())
            self.assertNotIn(SECRET, result.stderr)
            for name in ('password', 'room', 'container'):
                self.assertFalse((self.base / name).exists())

        with (self.tools / 'room.lock').open('a') as stream:
            fcntl.flock(stream, fcntl.LOCK_EX)
            refused('locked', '查找本机活动房间')
        refused('managed', '接管已有房间')
        refused('port', '端口已被占用')
        refused('disk', '5500 MiB')
        refused('memory', '4.1 GiB')
        (self.root / 'current').symlink_to(ROOM)
        refused('pending', '席位尚未释放')
        self.assertEqual(os.readlink(self.root / 'current'), ROOM)

    def test_only_known_room_errors_reach_gui_stderr(self):
        self.call('new', data=GAME)
        for marker, expected in (
                ('TABMP_THEME_LOCKED', '云端未解锁该地图，请选择幽深森林或改用本地存档。'),
                ('TABMP_MULTI_BASE', '云端暂不支持独立基地，请选择共享基地存档。'),
                ('TABMP_PREPARE_FAILED', '云端生成地图或读取存档失败，请核对设置与存档。'),
                ('TABMP_ARCHIVE_PENDING', '末帧归档暂未确认，请保留存档 ID 并点击“取回最近存档”重试。'),
                ('TABMP_ROOM_BUSY private-ticket-value', '房间未能正常运行，请检查云端运行日志。'),
                ('TABMP_THEME_LOCKED private-ticket-value', '房间未能正常运行，请检查云端运行日志。')):
            (self.root / 'stop-launch').write_text(marker + '\n')
            result = subprocess.run(self.command('start', '1', '9000', '0', '0', '1'),
                                    env=self.env, input=SECRET, capture_output=True, timeout=10)
            self.assertNotEqual(result.returncode, 0)
            self.assertEqual(result.stdout, b'')
            self.assertEqual(result.stderr.decode(), expected + '\n')
            self.assertFalse((self.base / 'password').exists())

    def test_rejected_or_partial_save_keeps_previous_version_and_can_retry(self):
        self.active()
        self.call('collect', success=False)
        self.complete('c' * 32, b'previous')
        self.call('collect')
        failed = self.begin_save()
        req = self.request(failed)
        (self.cloud / 'save.failed').write_text(req)
        (self.cloud / 'save.request').unlink()
        self.result(failed)
        broken = self.begin_save()
        self.complete(self.request(broken), check=b'')
        self.result(broken)
        self.assertEqual([p.name for p in (self.base / 'saves').iterdir()], ['c' * 32])
        self.verify(self.call('fetch'), b'previous')
        retry = self.begin_save()
        self.complete(self.request(retry))
        self.result(retry, b'progress')

    def test_renamed_checkpoint_needs_engine_publication_before_download(self):
        self.active()
        previous = 'c' * 32
        self.complete(previous, b'previous')
        self.call('collect')
        # The rename can succeed while updating latest fails. On a full
        # disk even the failure marker may not have been created. A failure
        # between latest and finished still has a matching failure marker.
        for published, failed in ((False, True), (False, False), (True, True)):
            process = self.begin_save()
            req = self.request(process)
            directory = self.cloud / 'saves' / req / 'checkpoint'
            directory.mkdir(parents=True)
            (directory / 'session.zxsav').write_bytes(b'preserve this')
            (directory / 'session.zxcheck').write_bytes(b'check')
            if published:
                (self.cloud / 'latest').write_text(req)
            if failed:
                (self.cloud / 'save.failed').write_text(req)
            (self.cloud / 'save.request').unlink()
            self.result(process)
            self.assertEqual((directory / 'session.zxsav').read_bytes(), b'preserve this')
            self.assertEqual((self.base / 'latest').read_text().strip(), previous)
            self.assertFalse((self.base / 'saves' / req).exists())
            self.verify(self.call('fetch'), b'previous')
        retry = self.begin_save()
        self.complete(self.request(retry), b'retry')
        self.result(retry, b'retry')
        self.assertEqual((self.base / 'saves' / previous / 'session.zxsav').read_bytes(), b'previous')

    def test_request_racing_last_tick_releases_lock_for_final_snapshot(self):
        self.active()
        saving = self.begin_save()
        self.request(saving)
        (self.root / 'current').unlink()
        self.complete('c' * 32, b'natural end')
        (self.cloud / 'finished').write_text('c' * 32)
        self.call('collect')
        self.result(saving)
        self.verify(self.call('fetch'), b'natural end')

    def test_wrong_owner_inactive_room_bad_metadata_and_links_cannot_access_container(self):
        self.active()
        self.call('start', '1', '240', success=False)
        for value in (LABELS.replace(ID, 'c' * 32), LABELS.replace(ROOM, 'logs/room-Ab12Cd35'),
                      LABELS.replace('true', 'false'), LABELS.replace('managed', 'other')):
            (self.root / 'labels').write_text(value)
            self.call('verify', success=False)
            self.call('save', success=False)
            self.call('cancel', success=False)
            self.call('collect', success=False)
        (self.root / 'labels').write_text(LABELS)
        (self.root / 'current').unlink()
        (self.root / 'current').symlink_to('logs/room-XXXXXXXX')
        self.call('verify', success=False)
        (self.root / 'current').unlink()
        self.call('save', success=False)
        for bad in ('../room', ROOM + '\n\n', ROOM + '\0', ROOM + '/..'):
            (self.base / 'room').write_text(bad)
            self.call('collect', success=False)
        (self.base / 'room').write_text(ROOM)
        (self.root / ROOM / 'container.id').write_text('c' * 64)
        self.call('collect', success=False)
        (self.base / 'container').unlink()
        (self.base / 'container').symlink_to(self.root / 'expected')
        self.call('collect', success=False)
        self.assertFalse((self.root / 'calls').exists())
        (self.base / 'latest').write_text('../../other')
        self.call('fetch', success=False)

    def test_reject_container_links_and_forbidden_revision(self):
        self.active()
        (self.cloud / 'latest').write_text('../bad')
        self.call('collect', success=False)
        self.complete('final')
        saved = self.cloud / 'saves/final/checkpoint'
        (saved / 'session.zxcheck').unlink()
        (saved / 'session.zxcheck').symlink_to(saved / 'other')
        self.call('collect', success=False)
        self.assertFalse((self.base / 'latest').exists())
        self.assertFalse(list((self.base / 'saves').iterdir()))
