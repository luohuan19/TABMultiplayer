"""Exercise the right-hand army counter ordering without the GOG renderer."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class NativeArmyTests(TestCase):
    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_stable_counters(self):
        # Isolate the production sorter from the Harmony installer.
        source = Path(__file__).with_name('NativeArmyCounters.cs').read_text(encoding='utf-8')
        start = source.index('static void Sort<T>(')
        end = source.index('\n    }', start) + len('\n    }')
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / 'Program.cs').write_text(HARNESS.replace('/* sorter */', source[start:end]), encoding='utf-8')
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Linq;
using Row = System.ValueTuple<Template, int>;

sealed class Template
{
    internal readonly int Id;
    internal Template(int id) { Id = id; }
}

static class Test
{
    /* sorter */

    static readonly Comparison<Row> ByCount = (a, b) => b.Item2.CompareTo(a.Item2);

    static List<Row> Create(int n) =>
        Enumerable.Range(0, n).Select(id => new Row(new Template(id), 0)).ToList();

    // Class54.method_37 recounts the same list each frame. Its visible rows
    // supply both the icon and the template tag read by method_90 on click.
    static void Frame(List<Row> rows, int[] counts, params int[] visible)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            Template type = rows[i].Item1;
            rows[i] = (type, counts[type.Id]);
        }
        var expected = rows.OrderByDescending(r => r.Item2).ToArray();
        Sort(rows, ByCount);
        if (rows.Count != expected.Length) throw new Exception("Lost army templates");
        for (int i = 0; i < rows.Count; i++)
        {
            var (tag, count) = rows[i];
            if (!ReferenceEquals(tag, expected[i].Item1) || count != expected[i].Item2)
                throw new Exception($"Wrong slot or detached count at {i}");
            if ((count > 0) != (i < visible.Length) || count > 0 && tag.Id != visible[i])
                throw new Exception($"Unexpected click target at {i}");
        }
    }

    static void Reorder(List<Row> rows)
    {
        // Exercise actual movement as well as ties in the measured loop.
        rows[0] = (rows[0].Item1, 0);
        rows[rows.Count - 1] = (rows[rows.Count - 1].Item1, 3);
        Sort(rows, ByCount);
        Sort(rows, ByCount);
    }

    static void Main()
    {
        Frame(Create(0), Array.Empty<int>());
        Frame(Create(1), new[] { 1 }, 0);
        var army = Create(8);
        var counts = new int[8];
        Frame(army, counts);
        counts[0] = counts[1] = 4;
        for (int i = 0; i < 100; i++) Frame(army, counts, 0, 1);
        counts[1]++;
        Frame(army, counts, 1, 0);
        counts[0]++;
        for (int i = 0; i < 100; i++) Frame(army, counts, 1, 0);
        counts[2] = 6;
        Frame(army, counts, 2, 1, 0);
        counts[1] = 0;
        Frame(army, counts, 2, 0);
        counts[1] = counts[2] = 5;
        Frame(army, counts, 2, 0, 1);

        // A longer list exposes unstable ties even on runtimes where the
        // stock sort happens to preserve order in small arrays.
        Frame(Create(40), Enumerable.Repeat(1, 40).ToArray(), Enumerable.Range(0, 40).ToArray());
        for (int i = 0; i < 512; i++) Reorder(army);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 4096; i++) Reorder(army);
        if (GC.GetAllocatedBytesForCurrentThread() != before)
            throw new Exception("Army counter sort allocated in the frame loop");
    }
}
'''
