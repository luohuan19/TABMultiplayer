"""Use small synthetic archives to check the headless runtime selection."""

from pathlib import Path
from tempfile import TemporaryDirectory
from unittest import TestCase
from zipfile import ZipFile

from select_runtime import prepare


CONFIG = b'<Simple name="TextureQuality" value="MQ" />'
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

    def write(self, paths, prefix=''):
        with ZipFile(self.archive, 'w') as z:
            for name in paths:
                z.writestr(prefix + name, CONFIG if name == 'Game.cfg' else name.encode())

    def test_low_quality_copy_and_empty_sound_categories(self):
        keep = BASE + ('ZXGame_Data/Images/Default/Common.dxtexture',
                       'ZXGame_Data/Sprites/Common.dat', 'ZXGame_Data/Sprites/A_HQ.trans',
                       'ZXGame_Data/Images/Interface/A_MQ.dxatlas')
        omit = ('ZXGame_Data/Sprites/A_HQ.dat', 'ZXGame_Data/Images/Interface/A_MQ.dat',
                'ZXGame_Data/Sounds/Effects/clip.ogg', 'ZXGame_Data/Videos/intro.avi',
                'TABMP-0.20.2/TABMP.Multiplayer.dll', 'TABMP-0.20.2/logs/host/TABMP.log',
                'TABMP-0.20.2/runs/test/session.zxsav', 'My Games/They Are Billions/user.zxuser')
        for prefix, target in [('', 'flat'), ('They Are Billions/', 'wrapped')]:
            with self.subTest(prefix=prefix):
                self.write(keep + omit, prefix)
                before = self.archive.read_bytes()
                dest = self.output.with_name(target)
                prepare(self.archive, dest)
                self.assertEqual(self.archive.read_bytes(), before)
                self.assertEqual((dest / 'Configuration.txt').read_bytes(), CONFIG.replace(b'MQ', b'LQ'))
                game = dest / 'game'
                for name in keep:
                    self.assertTrue((game / name).is_file(), name)
                for name in omit:
                    self.assertFalse((game / name).exists(), name)
                self.assertEqual(list((game / 'ZXGame_Data/Sounds/Effects').iterdir()), [])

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
