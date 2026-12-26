"""Run the SSH helper with a local fake Docker CLI and synthetic checkpoints."""

from io import BytesIO
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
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
        for limit, threads, expected in [('', '0', '3.5 3'), ('4', '0', '4 4'),
                                         ('4', '3', '4 3'),
                                         ('4', '2', '4 2'), ('3.5', '4', '3.5 4'),
                                         ('4', '8', '4 4'), ('4 --privileged', '3', None)]:
            result = subprocess.run(['bash', '-eu', '-c', command], capture_output=True,
                                    env={'TABMP_CLOUD_CPUS': limit, 'TABMP_CLOUD_THREADS': threads},
                                    text=True)
            self.assertEqual(result.returncode, 2 if expected is None else 0, result.stderr)
            self.assertEqual(result.stdout, expected or '')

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
        moved = self.root / 'world-0/logs' / scratch.name
        moved.parent.mkdir(parents=True)
        moved.write_text(f'{speed}\n' + f'{cost}\n' * 240)
        self.assertEqual(read(), f'{cost}\n' * 240)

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
        (self.tools / 'try-room-v394.sh').write_text('''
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
                [[ $2 == --format && $3 == *tabmp.cloud* && $3 == *tabmp.room* &&
                    $3 == *tabmp.check* && $3 == *State.Running* && $4 == "$(cat expected)" ]]
                cat labels ;;
              exec)
                [[ $2 == -u && $3 == 1000:1000 && $4 == -w && $5 == /home/probe &&
                    $6 == "$(cat expected)" ]]
                echo private-ticket-value >&2
                echo exec >> calls
                shift 6
                cd "$HOME/probe"
                exec "$@" ;;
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

    def begin_save(self):
        process = subprocess.Popen(self.command('save'), env=self.env, stdin=subprocess.DEVNULL,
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
        (self.tools / 'try-room-v394.sh').write_text('''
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

    def wait_cancel(self, command):
        request = self.cloud / 'cancel.request'
        deadline = time.monotonic() + 3
        while not request.exists() and command.poll() is None and time.monotonic() < deadline:
            time.sleep(.01)
        self.assertIsNone(command.poll())
        self.assertEqual(request.read_bytes(), b'1')
        self.assertFalse((self.cloud / 'cancel.request.tmp').exists())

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

    def test_gui_receives_only_exact_room_status_markers(self):
        self.call('upload', data=self.upload)
        for marker in ('TABMP_FINAL', 'TABMP_CANCELLED'):
            (self.root / 'finish-launch').write_text(f'{marker} private-ticket-value\n{marker}\n')
            self.assertEqual(self.call('start', '1', '9000'), f'TABMP_READY\n{marker}\n'.encode())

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
        self.verify(self.call('fetch'), b'first')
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

    def test_only_known_room_errors_reach_gui_stderr(self):
        self.call('new', data=GAME)
        for marker, expected in (
                ('TABMP_THEME_LOCKED', '云端未解锁该地图，请选择幽深森林或改用本地存档。'),
                ('TABMP_MULTI_BASE', '云端暂不支持独立基地，请选择共享基地存档。'),
                ('TABMP_PREPARE_FAILED', '云端生成地图或读取存档失败，请核对设置与存档。'),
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
