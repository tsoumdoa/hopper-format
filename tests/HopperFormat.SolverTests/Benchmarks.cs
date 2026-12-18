using System;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using HopperFormat.Layout;

internal static partial class Program
{
    // dotnet run -c Release --project tests/HopperFormat.SolverTests -- --benchmark
    // Generate inputs and hash results outside timed sections. Use process-wide
    // allocation counts so Format All workers are included.
    private static void Benchmarks()
    {
        Console.WriteLine("suite,median_ms,median_allocated_bytes,sha256");
        Measure("small_dags_500", 500, i => RandomDag(17011 + i * 7919), LayoutSolver.Solve);
        Measure("small_outx_300", 300, i => Outside(30011 + i * 7919), LayoutSolver.Solve);
        Measure("large_dags_20", 20, i => RandomDag(421 + i, 80 + i * 37 % 71), LayoutSolver.Solve);
        Measure("large_outx_15", 15, i => Outside(810 + i, 40 + i * 17 % 41), LayoutSolver.Solve);
        Measure("small_hier_300", 300, HierarchyTests.RandomTree, HierarchySolver.Solve);
        Measure("large_hier_20", 20, LargeTree, HierarchySolver.Solve);
        Measure("small_formatall_400", 400, i => FormatAllWireTests.Scene(i, i % 2 == 0), FormatAllSolver.Solve);
        Measure("large_formatall_15", 15, i => FormatAllWireTests.Scene(i, i % 2 == 0, 20 + i, 5), FormatAllSolver.Solve);
    }

    private static Snapshot Outside(int seed, int? size = null)
    {
        var s = RandomDag(seed, size);
        var random = new Random(seed);
        foreach (var e in s.Outbound) e.TargetGripX = random.Next(-200, 1800) + random.Next(4) * .25;
        foreach (var e in s.Inbound) e.SourceGripX = random.Next(-200, 1800) + random.Next(4) * .25;
        return s;
    }

    private static HierarchySnapshot LargeTree(int seed)
    {
        var dag = RandomDag(seed + 913, 96);
        int groupId = 1000;
        HierarchyGroup Build(Node[] nodes)
        {
            var group = new HierarchyGroup { Id = Id(groupId++), Padding = new Padding(10, 20, 10, 10) };
            if (nodes.Length <= 3) group.Nodes = nodes;
            else group.Children = nodes.Chunk(nodes.Length / 2).Select(Build).ToArray();
            return group;
        }
        return new HierarchySnapshot { Groups = new[] { Build(dag.Nodes.ToArray()) }, Edges = dag.Edges };
    }

    private static void Measure<T, TResult>(string name, int count, Func<int, T> generate, Func<T, TResult> solve)
    {
        var inputs = Enumerable.Range(0, count).Select(generate).ToArray();
        var options = new JsonSerializerOptions { IncludeFields = true };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var input in inputs)
        {
            var output = solve(input);
            var layout = output is FormatAllResult all ? all.Layout : (Result)(object)output;
            Assert(layout.Success, name + " failed " + layout.Diagnostic);
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(output, options));
        }

        const int samples = 5;
        var elapsed = new double[samples];
        var allocated = new long[samples];
        for (int i = 0; i < samples; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long before = GC.GetTotalAllocatedBytes(true);
            long start = Stopwatch.GetTimestamp();
            foreach (var input in inputs) solve(input);
            elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            allocated[i] = GC.GetTotalAllocatedBytes(true) - before;
        }
        Array.Sort(elapsed);
        Array.Sort(allocated);
        string digest = Convert.ToHexString(hash.GetHashAndReset());
        Console.WriteLine(FormattableString.Invariant($"{name},{elapsed[samples / 2]:F2},{allocated[samples / 2]},{digest}"));
    }
}
