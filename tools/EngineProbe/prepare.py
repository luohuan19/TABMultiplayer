"""Prepare a separate diagnostic build tree without changing the regular Mod."""

import shutil
import tempfile
from pathlib import Path


def prepare(root):
    mod = root / 'mod' / 'TABMP.LS2'
    boot = (mod / 'TABMP' / 'Boot.cs').read_text(encoding='utf-8')
    anchor = 'private static void InstallHarness(Assembly game, Config cfg)'
    prefix, body = boot.split(anchor)
    hook = 'Patches.Install();'
    if body.count(hook) != 1:
        raise ValueError('Expected one patch installation in InstallHarness')
    probes = ('SceneDrawProbe', 'ReplayClock')
    body = body.replace(hook, hook + ''.join(f'\n\t\t{name}.Install(cfg);' for name in probes))

    output = root / 'dist'
    output.mkdir(exist_ok=True)
    project = Path(tempfile.mkdtemp(prefix='engine-probe-', dir=output))
    for name in ('TABMP.LS2', 'TABMP.LS2.Launcher'):
        shutil.copytree(root / 'mod' / name, project / 'mod' / name,
                        ignore=shutil.ignore_patterns('bin', 'obj', 'logs', 'runs'))

    lab = project / 'mod' / 'TABMP.LS2'
    (lab / 'TABMP' / 'Boot.cs').write_text(prefix + anchor + body, encoding='utf-8')
    for name in (*probes, 'NullPlatform'):
        shutil.copyfile(root / 'tools' / 'EngineProbe' / f'{name}.cs', lab / f'{name}.cs')

    # Reference the user's existing engine without copying it into dist.
    csproj = lab / 'TABMP.LS2.csproj'
    text = csproj.read_text(encoding='utf-8')
    ref = '$(MSBuildThisFileDirectory)../../refs/DXVision.woven.dll'
    if text.count(ref) != 1:
        raise ValueError('Unexpected engine reference in TABMP.LS2.csproj')
    csproj.write_text(text.replace(ref, ref.replace('../../', '../../../../')), encoding='utf-8')
    return project


if __name__ == '__main__':
    print(prepare(Path(__file__).resolve().parents[2]))
