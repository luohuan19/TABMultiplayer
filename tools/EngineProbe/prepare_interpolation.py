"""Install the desktop interpolation fast path only in the isolated build."""

from pathlib import Path
import shutil
import textwrap


def apply(lab):
    smooth = lab / 'TABMP.Sim/Smooth.cs'
    source = smooth.read_text(encoding='utf-8')

    def wrap(start, end, fast):
        nonlocal source
        if source.count(start) != 1 or source.count(end) != 1:
            raise ValueError('Unexpected Smooth interpolation loop')
        left = source.index(start)
        right = source.index(end, left)
        original = source[left:right]
        source = (source[:left] +
                  '\t\t\tif (ReplayClock.SmoothSeat && SeatInterpolation.Capture != null)\n'
                  '\t\t\t{\n' + textwrap.indent(fast, '\t' * 4) +
                  '\t\t\t}\n\t\t\telse\n\t\t\t{\n' +
                  textwrap.indent(original, '\t') + '\t\t\t}\n' + source[right:])

    wrap('\t\t\tint num2 = 0;', '\t\t\tGridMovesSkipped = _templates.Count;',
         '_n = SeatInterpolation.Capture(list, count, _ents, _pos, _cell, _templates);\n'
         'if (_n < 0)\n{\n\t_n = ~_n;\n\tSkipped++;\n'
         '\tRestoreTemplates();\n\tClear();\n\treturn;\n}\n')
    wrap('\t\t\tfor (int i = 0; i < _n; i++)\n\t\t\t{\n\t\t\t\tDXEntity instance',
         '\t\t\t_n = 0;\n\t\t\tif (current != null)',
         'SeatInterpolation.Restore(null, _n, _ents, _pos, _cell, null);\n')
    smooth.write_text(source, encoding='utf-8')
    shutil.copyfile(Path(__file__).with_name('SeatInterpolation.cs'), lab / 'SeatInterpolation.cs')
