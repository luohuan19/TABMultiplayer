"""Ensure the fast path stays isolated and retains the original fallback."""

from pathlib import Path
from tempfile import TemporaryDirectory
from unittest import TestCase

import prepare_interpolation


class InterpolationHooks(TestCase):
    def test_capture_restore_pair(self):
        root = Path(__file__).resolve().parents[2]
        source = Path('TABMP.Sim/Smooth.cs')
        original = (root / 'mod/TABMP.LS2' / source).read_text()
        with TemporaryDirectory() as directory:
            lab = Path(directory)
            smooth = lab / source
            smooth.parent.mkdir()
            smooth.write_text(original)
            prepare_interpolation.apply(lab)
            code = smooth.read_text()
            self.assertTrue((lab / 'SeatInterpolation.cs').is_file())
            self.assertEqual(code.count('ReplayClock.SmoothSeat && SeatInterpolation.Capture != null'), 2)
            self.assertIn('SeatInterpolation.Restore(null, _n, _ents, _pos, _cell, null)', code)
            self.assertIn('_n = ~_n;', code)
            self.assertIn('_pos[num2] = _position(dXEntity);', code)
            self.assertIn('_cellRef(instance) = _cell[i];', code)
            # A change upstream must not install only half of the patch.
            changed = original.replace('DXEntity instance = _ents[i];', 'var item = _ents[i];')
            smooth.write_text(changed)
            with self.assertRaises(ValueError):
                prepare_interpolation.apply(lab)
            self.assertEqual(smooth.read_text(), changed)
