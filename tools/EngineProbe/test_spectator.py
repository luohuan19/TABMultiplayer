import hashlib
import json
from pathlib import Path
import re
from tempfile import TemporaryDirectory
from unittest import TestCase
from unittest.mock import patch

import spectator as view


def sample(tick, **overrides):
    unit = dict(id=1, kind='Ranger', x=0, y=9.5, hp=4, max=5, building=False)
    unit.update(overrides)
    return {**dict.fromkeys(view.STOCKS, None), 'tick': tick, 'units': [unit]}


def line(value):
    return (json.dumps(value) + '\n').encode()


class Projection(TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.work = Path(tmp.name)
        replay = self.work / 'replay-demo'
        replay.mkdir()
        self.file = replay / 'spectator.jsonl'
        self.marker = self.work / 'spectator.verified'

    def test_allowlist_matches_projection(self):
        text = Path(__file__).with_name('SpectatorFeed.cs').read_text()
        for field, expected in [('Army', view.ARMY), ('Buildings', view.BUILDINGS)]:
            declaration = re.search(rf'const string {field} = ([^;]+);', text)[1]
            self.assertEqual(set(''.join(re.findall(r'"(.*?)"', declaration)).split()), expected)
        self.assertIn('!Ownership.IsPlayers(entity)', text)
        self.assertIn('!allowed.TryGetValue(entity.GetType()', text)
        self.assertIn('!Equals(infected.GetValue(entity), false)', text)
        self.assertIn('ReferenceEquals(old.entity, entity)', text)

    def test_schema_and_exclusions(self):
        data = sample(0)
        self.assertEqual(view.parse_frame(line(data), 0), data)
        for unit in [dict(kind='ZombieWeak'), dict(kind='DoomBuilding', building=True),
                     dict(kind='Ranger</script>'), dict(kind='CommandCenter'), dict(id=True),
                     dict(x=1e20), dict(y=float('nan')), dict(hp=10), dict(max=0),
                     dict(id=0), dict(rawId=7), dict(building=0)]:
            with self.subTest(unit=unit), self.assertRaises(ValueError):
                view.parse_frame(line(sample(0, **unit)), 0)
        for raw in [line(data)[:-1], line(sample(1)), line(dict(data, units=[])),
                    line(dict(data, units=data['units'] * 2)), line(dict(data, gold=True)),
                    line(dict(data, entityHash='secret')), line(data).replace(b'{', b'{"tick":2,', 1)]:
            with self.subTest(), self.assertRaises(ValueError):
                view.parse_frame(raw, 0)

    def test_contiguous_alias_lifetimes(self):
        removed = dict(sample(1), units=[])
        for data in [line(sample(0, id=55)), line(sample(0)) + line(sample(1, kind='Titan')),
                     line(sample(0)) + line(removed) + line(sample(2)), line(sample(0)) + b'junk']:
            self.file.write_bytes(data)
            with self.assertRaises(ValueError):
                view.verify_capture(self.work, data.count(b'\n'))
            self.assertFalse(self.marker.exists())
        self.file.write_bytes(line(sample(0)) + line(removed) + line(sample(2, id=2)))
        self.assertIn('hpSamples=2', view.verify_capture(self.work, 3))
        self.assertEqual(self.marker.read_text(), f'3 {hashlib.sha256(self.file.read_bytes()).hexdigest()}\n')

    def test_bind_export_to_exact_verified_bytes(self):
        target = self.work / 'changed.html'
        original = line(sample(0)).replace(b'\n', b'\r\n')
        self.file.write_bytes(original)
        view.verify_capture(self.work, 1)
        self.assertEqual(view.verification(self.marker), (1, hashlib.sha256(original).hexdigest()))
        for changed in (line(sample(0)), line(sample(0, hp=3)).replace(b'\n', b'\r\n')):
            self.file.write_bytes(changed)
            with self.assertRaisesRegex(ValueError, 'changed after verification'):
                view.pack(self.work, target)
            self.assertFalse(target.exists())
        self.file.write_bytes(original)
        marker = self.marker.read_bytes()
        for invalid in (b'1\n', marker[:-1], marker + b'extra', marker.replace(b'1 ', b'1801 ')):
            self.marker.write_bytes(invalid)
            with self.assertRaisesRegex(ValueError, 'Invalid verification marker'):
                view.pack(self.work, target)
            self.assertFalse(target.exists())

    def test_private_standalone_export(self):
        target = self.work / 'portable.html'
        self.file.write_bytes(line(sample(0)) + line(sample(1)))
        (self.work / 'session.zxsav').write_bytes(b'private-save')
        with self.assertRaises(ValueError):
            view.pack(self.work, target)
        view.verify_capture(self.work, 2)
        with patch('builtins.print'):
            view.pack(self.work, target)
        page = target.read_text(encoding='utf-8')
        self.assertIn('window.spectator.push(f)', page)
        self.assertNotIn('private-save', page)
        self.assertNotIn('<!--TABMP_SOURCE-->', page)
        self.assertNotIn('new EventSource(', page)
        with self.assertRaises(FileExistsError):
            view.pack(self.work, target)
        self.file.write_bytes(line(sample(0)) + line(sample(1, kind='Zombie')))
        with self.assertRaises(ValueError):
            view.pack(self.work, self.work / 'invalid.html')
