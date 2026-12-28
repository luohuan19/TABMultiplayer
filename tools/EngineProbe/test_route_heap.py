"""Compare the production route frontier with the original swap-based heap."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class RouteHeapTests(TestCase):
    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_frontier_matches_original_heap(self):
        source = Path(__file__).with_name('RouteHeap.cs').read_text(encoding='utf-8')
        start = source.index('internal sealed class RouteHeap')
        end = source.index('    // Engine binding', start)
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / 'RouteHeap.cs').write_text(
                'using System;\nusing System.Collections.Generic;\n'
                'using System.Runtime.CompilerServices;\nnamespace TABMP.Sim;\n'
                + source[start:end] + '}\n', encoding='utf-8')
            (root / 'Program.cs').write_text(HARNESS, encoding='utf-8')
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (root / 'NuGet.Config').write_text(
                '<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using TABMP.Sim;

class Tests
{
    // Compare the exact heap layout through insertion positions and pop order.
    // Sorting would hide tie breaks and implicitly repair changed priorities.
    static readonly List<int> nodes = new();
    static readonly RouteHeap actual = new();
    static IComparer<int> order;
    static int step;

    static void Check(int got, int expected, string op)
    {
        step++;
        if (got != expected || actual.Count != nodes.Count)
            throw new Exception($"Step {step} {op}: got {got}, expected {expected}, " +
                                $"count {actual.Count}, expected {nodes.Count}");
    }

    static void Reset(IComparer<int> comparer)
    {
        nodes.Clear();
        order = comparer;
        actual.Reset(comparer);
        Check(actual.Count, 0, "Reset");
    }

    static void Swap(int a, int b)
    {
        int temp = nodes[a];
        nodes[a] = nodes[b];
        nodes[b] = temp;
    }

    static void Push(int value)
    {
        int i = nodes.Count;
        nodes.Add(value);
        while (i > 0)
        {
            int parent = (i - 1) / 2;
            if (order.Compare(nodes[i], nodes[parent]) >= 0) break;
            Swap(i, parent);
            i = parent;
        }
        Check(actual.Push(value), i, "Push");
    }

    static void Pop()
    {
        int first = nodes[0];
        nodes[0] = nodes[nodes.Count - 1];
        nodes.RemoveAt(nodes.Count - 1);
        int i = 0;
        while (i * 2 + 1 < nodes.Count)
        {
            int left = i * 2 + 1, right = left + 1, best = i;
            if (order.Compare(nodes[left], nodes[best]) < 0) best = left;
            if (right < nodes.Count && order.Compare(nodes[right], nodes[best]) < 0) best = right;
            if (best == i) break;
            Swap(i, best);
            i = best;
        }
        Check(actual.Pop(), first, "Pop");
    }

    static void Drain()
    {
        while (nodes.Count > 0) Pop();
    }

    static void Main()
    {
        var weights = new int[4096];
        var cheap = Comparer<int>.Create((a, b) => 17 * weights[a].CompareTo(weights[b]));
        var expensive = Comparer<int>.Create((a, b) => cheap.Compare(b, a));
        Reset(cheap);
        Push(0);
        Pop();
        foreach (int id in new[] { 6, 1, 7, 4, 2, 4, 6, 0, 0 }) Push(id);
        Drain();

        // Equal left/right children beat the replacement. Left must win.
        weights[0] = -1;
        weights[3] = 4;
        foreach (int id in new[] { 0, 1, 2, 3 }) Push(id);
        Drain();
        foreach (int id in new[] { 0, 1, 2, 3 }) Push(id);
        weights[2] = -5; // No rebuild. The current root still pops first.
        Drain();

        Reset(Comparer<int>.Default);
        for (int i = 65536; i >= 0; i--) Push(i);
        Drain();
        for (int i = 0; i < 4096; i++) Push(i);
        Reset(expensive); // Discard an unfinished search and reuse storage.
        Push(2);
        Push(3);
        Drain();

        var random = new Random(71307);
        for (int batch = 0; batch < 100; batch++)
        {
            Reset((batch & 1) == 0 ? cheap : expensive);
            for (int i = 0; i < 2000; i++)
            {
                if (nodes.Count > 0 && random.Next(5) == 0)
                    weights[nodes[random.Next(nodes.Count)]] = random.Next(-4, 5);
                if (nodes.Count == 0 || random.Next(100) < 57) Push(random.Next(256));
                else Pop();
            }
            if (batch % 3 != 0) Drain();
        }
        Console.WriteLine($"RouteHeap matched {step} operations");
    }
}
'''
