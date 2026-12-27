"""Use small synthetic archives to check the headless runtime selection."""

import hashlib
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest import TestCase
from zipfile import ZipFile

from select_runtime import prepare, runtime_config


CONFIG = b'<Simple name="TextureQuality" value="MQ" />'
GENERIC = b'type="DXVision.DXGameConfiguration, DXVision"'
SPECIFIC = b'type="ZX.ZXGameConfiguration, TheyAreBillions"'
ENGLISH = (b'\xef\xbb\xbf<?xml version="1.0"?>\r\n<Root ' + GENERIC + b'>\r\n' + CONFIG +
           b'\r\n<Simple name="Language" value="EN" />\r\n'
           b'<Simple name="AutoSelectGameLanguage" value="True" />\r\n'
           b'<Other ' + GENERIC + b' />\r\n</Root>')
BASE = ('TheyAreBillions.exe', 'Game.cfg', 'ZXGame.dxprj', 'DXPhysicsNative.dll',
        'Galaxy64.dll', 'GalaxyCSharp.dll', 'GalaxyCSharpGlue.dll',
        'ZXGame_Data/Levels/R01.dxlevel', 'ZXGame_Data/Animations/Rain_A.dxanim',
        'ZXGame_Data/Images/Interface/A_LQ.dat', 'ZXGame_Data/Sprites/A_LQ.dat')


class RuntimeTest(TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.archive = Path(tmp.name) / 'source.zip'
        self.output = Path(tmp.name) / 'runtime'

    def write(self, paths, prefix='', config=CONFIG):
        with ZipFile(self.archive, 'w') as z:
            for name in paths:
                z.writestr(prefix + name, config if name == 'Game.cfg' else name.encode())

    def test_low_quality_copy_and_sound_catalog_without_audio(self):
        keep = BASE + ('ZXGame_Data/Images/Default/Common.dxtexture',
                       'ZXGame_Data/Sprites/Common.dat', 'ZXGame_Data/Sprites/A_HQ.trans',
                       'ZXGame_Data/Images/Interface/A_MQ.dxatlas', 'SoundsFilesCache.zxsounds')
        stubs = ('ZXGame_Data/Sounds/Effects/1009218855.dxsound',
                 'ZXGame_Data/Sounds/UnitVoices/-1234567890.dxsound',
                 'ZXGame_Data/Sounds/Interface/1234.dxsound',
                 'ZXGame_Data/Sounds/Notifications/1234.dxsound',
                 'ZXGame_Data/Sounds/Ambient/1234.dxsound')
        omit = ('ZXGame_Data/Sprites/A_HQ.dat', 'ZXGame_Data/Images/Interface/A_MQ.dat',
                'ZXGame_Data/Sounds/Effects/clip.ogg', 'ZXGame_Data/Videos/intro.avi',
                'ZXGame_Data/Sounds/Effects/clip.dxsound', 'ZXGame_Data/Sounds/Effects/1234.dll',
                'ZXGame_Data/Sounds/Effects/1234.dxsound.exe', 'ZXGame_Data/Sounds/Effects/1/2.dxsound',
                'ZXGame_Data/Sounds/Other/1234.dxsound', 'ZXGame_Data/Sounds/Music/1234.dxsound',
                'ZXGame_Data/Sounds/Effects/1234\t.dxsound', 'ZXGame_Data/Sounds/1234.dxsound',
                'ZXGame_Data/Sounds/SoundsFilesCache.zxsounds', 'backup.zxsounds',
                'TABMP-0.20.2/TABMP.Multiplayer.dll', 'TABMP-0.20.2/logs/host/TABMP.log',
                'TABMP-0.20.2/runs/test/session.zxsav', 'My Games/They Are Billions/user.zxuser')
        for prefix, target in [('', 'flat'), ('They Are Billions/', 'wrapped')]:
            with self.subTest(prefix=prefix):
                self.write(keep + omit + stubs, prefix)
                before = self.archive.read_bytes()
                dest = self.output.with_name(target)
                count, size = prepare(self.archive, dest)
                self.assertEqual(self.archive.read_bytes(), before)
                self.assertEqual((dest / 'Configuration.txt').read_bytes(), CONFIG.replace(b'MQ', b'LQ'))
                game = dest / 'game'
                for name in keep:
                    self.assertTrue((game / name).is_file(), name)
                for name in omit:
                    self.assertFalse((game / name).exists(), name)
                for name in stubs:
                    self.assertEqual((game / name).read_bytes(), b'')
                self.assertEqual(list((game / 'ZXGame_Data/Sounds/Music').iterdir()), [])
                self.assertFalse((game / 'ZXGame_Data/Sounds/Other').exists())
                self.assertEqual((game / 'SoundsFilesCache.zxsounds').read_bytes(), b'SoundsFilesCache.zxsounds')
                self.assertEqual(count, len(keep) + len(stubs))
                self.assertEqual(size, sum((game / name).stat().st_size for name in keep))
                sums = (dest / 'SHA256SUMS').read_text().splitlines()
                self.assertEqual(len(sums), count + 1)
                for name in keep + stubs:
                    self.assertIn(f'{hashlib.sha256((game / name).read_bytes()).hexdigest()}  game/{name}', sums)

    def test_numbered_sound_files_require_a_root_index(self):
        self.write(BASE + ('ZXGame_Data/Sounds/Effects/-1234567890.dxsound',
                           'ZXGame_Data/Sounds/SoundsFilesCache.zxsounds'))
        with self.assertRaisesRegex(ValueError, 'SoundsFilesCache'):
            prepare(self.archive, self.output)
        self.assertFalse(self.output.exists())

    def test_profile_language_is_optional_and_does_not_change_game_config(self):
        self.write(BASE, config=ENGLISH)
        self.assertEqual(runtime_config(ENGLISH), ENGLISH.replace(b'MQ', b'LQ'))
        self.assertIn(b'value="False"', runtime_config(ENGLISH, 'EN'))
        prepare(self.archive, self.output, language='CHS')
        expected = (ENGLISH.replace(GENERIC, SPECIFIC, 1).replace(b'MQ', b'LQ')
                    .replace(b'EN', b'CHS').replace(b'True', b'False'))
        self.assertEqual((self.output / 'game/Game.cfg').read_bytes(), ENGLISH)
        self.assertEqual((self.output / 'Configuration.txt').read_bytes(), expected)
        self.assertEqual(runtime_config(expected, 'CHS'), expected)
        self.assertIn(f'{hashlib.sha256(expected).hexdigest()}  Configuration.txt',
                      (self.output / 'SHA256SUMS').read_text().splitlines())

    def test_invalid_or_ambiguous_language_does_not_publish_a_runtime(self):
        for config, language in ((ENGLISH, 'invalid'), (CONFIG, 'CHS'),
                                 (ENGLISH.replace(GENERIC, b'', 1), 'CHS'),
                                 (ENGLISH.replace(GENERIC, b'type="Other"', 1), 'CHS'),
                                 (ENGLISH.replace(b'AutoSelectGameLanguage', b'Unknown'), 'CHS'),
                                 (ENGLISH + b'<Simple name="Language" value="EN" />', 'CHS'),
                                 (ENGLISH.replace(b'True', b'Unknown'), 'CHS')):
            with self.subTest(config=config, language=language):
                self.write(BASE, config=config)
                with self.assertRaises(ValueError):
                    prepare(self.archive, self.output, language)
                self.assertFalse(self.output.exists())

    def test_rejects_ambiguous_incomplete_or_unsafe_input(self):
        for paths in (BASE[1:], tuple(n for n in BASE if n != 'ZXGame.dxprj'),
                      tuple(n for n in BASE if n != 'Galaxy64.dll'),
                      BASE[:-1] + ('ZXGame_Data/Sprites/A_LQ.dxatlas', 'ZXGame_Data/Sprites/A_HQ.dat'),
                      BASE + ('ZXGame_Data/Sprites/a_LQ.dat',),
                      BASE + ('ZXGame_Data/Sprites/../../../outside.dat',),
                      tuple(root + n for root in ('one/', 'two/') for n in BASE)):
            with self.subTest(paths=paths):
                self.write(paths)
                with self.assertRaises((ValueError, OSError)):
                    prepare(self.archive, self.output)
                self.assertFalse(self.output.exists())
                self.assertFalse(self.archive.with_name('outside.dat').exists())

    def test_failed_configuration_does_not_publish_an_incomplete_runtime(self):
        self.write(BASE)
        with self.assertRaises(FileNotFoundError):
            prepare(self.archive, self.output / 'missing-parent')
        self.write([p for p in BASE if p != 'Game.cfg'])
        with ZipFile(self.archive, 'a') as z:
            z.writestr('Game.cfg', CONFIG * 2)
        with self.assertRaises(ValueError):
            prepare(self.archive, self.output)
        self.assertEqual(list(self.archive.parent.iterdir()), [self.archive])

    def test_existing_destination_is_untouched(self):
        self.write(BASE)
        self.output.mkdir()
        config = self.output / 'Configuration.txt'
        config.write_bytes(b'original')
        with self.assertRaises((ValueError, OSError)):
            prepare(self.archive, self.output)
        self.assertEqual(config.read_bytes(), b'original')
        self.assertFalse((self.output / 'game').exists())
