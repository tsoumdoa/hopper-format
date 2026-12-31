using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HopperFormat.Layout;

// Guardrails for the flat layout solver: a smoke golden, refusal without moves,
// and seeded random properties that must hold for every layout.
internal static partial class Program
{
    private static int failures;

    private static void Check(string name, Action action)
    {
        try { action(); Console.WriteLine("PASS " + name); }
        catch (Exception e) { failures++; Console.WriteLine("FAIL " + name + ": " + e.Message); }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Near(double actual, double expected, string message, double tolerance = 1e-8)
    {
        Assert(Math.Abs(actual - expected) <= tolerance, message + ": expected " + expected + ", got " + actual);
    }

    private static Guid Id(int i) { return new Guid(i, 0, 0, new byte[8]); }

    private static Node Component(int id, string label, double x, double y, int inputs = 2,
        double width = 90, double height = 44, int outputs = 1)
    {
        return new Node { Id = Id(id), Label = label, Width = width, Height = height,
            CurrentTop = new Vec2(x, y), PivotOffset = new Vec2(12, 7),
            Inputs = Enumerable.Range(0, inputs).Select(p => new Vec2(0, (p + 0.5) * height / inputs)).ToArray(),
            Outputs = Enumerable.Range(0, outputs).Select(p => new Vec2(width, (p + 0.5) * height / outputs)).ToArray() };
    }

    private static Edge Wire(Node from, Node to, int input = 0, int output = 0)
    {
        return new Edge { From = from.Id, To = to.Id, FromPort = output, ToPort = input };
    }

    private static Snapshot Make(Node[] nodes, params Edge[] edges) { return new Snapshot { Nodes = nodes, Edges = edges }; }

    private static Snapshot Applied(Snapshot snapshot, Result result)
    {
        return new Snapshot { Nodes = snapshot.Nodes.Select(n => new Node { Id = n.Id, Label = n.Label,
            CurrentTop = result.Tops[n.Id], PivotOffset = n.PivotOffset, Width = n.Width, Height = n.Height,
            Kind = n.Kind, Widget = n.Widget, ParamRole = n.ParamRole, AlignRight = n.AlignRight, Reserve = n.Reserve, NodeGaps = n.NodeGaps,
            Inputs = n.Inputs, Outputs = n.Outputs }).ToArray(), Edges = snapshot.Edges,
            Inbound = snapshot.Inbound, Outbound = snapshot.Outbound, Options = snapshot.Options };
    }

    private static Result Solve(Snapshot snapshot)
    {
        var result = LayoutSolver.Solve(snapshot);
        Assert(result.Success, result.Diagnostic);
        Assert(!result.Unstable, string.Join(" ", result.Log));
        return result;
    }

    private static void NoOverlap(Snapshot snapshot, Result result)
    {
        for (int i = 0; i < snapshot.Nodes.Count; i++)
            for (int j = i + 1; j < snapshot.Nodes.Count; j++)
            {
                var a = snapshot.Nodes[i]; var b = snapshot.Nodes[j];
                var at = result.Tops[a.Id]; var bt = result.Tops[b.Id];
                Assert(at.X + a.Width <= bt.X + 1e-8 || bt.X + b.Width <= at.X + 1e-8 ||
                    at.Y + a.Height <= bt.Y + 1e-8 || bt.Y + b.Height <= at.Y + 1e-8,
                    "overlap: " + a.Label + " and " + b.Label);
            }
    }

    private static void Dataflow(Snapshot snapshot, Result result)
    {
        var nodes = snapshot.Nodes.ToDictionary(n => n.Id);
        foreach (var edge in snapshot.Edges)
            Assert(result.Tops[edge.From].X + nodes[edge.From].Width <= result.Tops[edge.To].X + 1e-8,
                "backward wire: " + nodes[edge.From].Label + " -> " + nodes[edge.To].Label);
    }

    private static void Anchored(Snapshot snapshot, Result result)
    {
        if (snapshot.Nodes.Count == 0) return;
        if (!snapshot.Inbound.Any(e => Graph.Finite(e.SourceGripX)) && !snapshot.Outbound.Any(e => Graph.Finite(e.TargetGripX)))
            Near(result.Tops.Values.Min(t => t.X), snapshot.Nodes.Min(n => n.CurrentTop.X), "layout left drifted from anchor", 1);
        Near(result.Tops.Values.Min(t => t.Y), snapshot.Nodes.Min(n => n.CurrentTop.Y), "layout top drifted from anchor", 1);
    }

    private static void Idempotent(Snapshot snapshot, Result result)
    {
        var again = Solve(Applied(snapshot, result));
        Assert(again.Moves.Count == 0, "second solve moved " + again.Moves.Count + " nodes");
    }

    private static void WholeMembers(Snapshot snapshot, Result result)
    {
        var ids = new HashSet<Guid>(snapshot.Nodes.Select(n => n.Id));
        Assert(result.Moves.All(m => ids.Contains(m.Id)), "non-member moved");
        Assert(result.Moves.All(m => m.Pivot.X == Math.Round(m.Pivot.X) && m.Pivot.Y == Math.Round(m.Pivot.Y)), "fractional pivot");
    }

    private static void Guarantees(Snapshot snapshot, Result result)
    {
        NoOverlap(snapshot, result); Dataflow(snapshot, result); Anchored(snapshot, result);
        WholeMembers(snapshot, result); Idempotent(snapshot, result);
    }

    private static void Refused(Snapshot snapshot, string contains)
    {
        var result = LayoutSolver.Solve(snapshot);
        Assert(!result.Success && result.Moves.Count == 0 && result.Tops.Count == 0, "invalid snapshot accepted or moved");
        Assert(result.Diagnostic.IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0, "diagnostic: " + result.Diagnostic);
    }

    private static void BasicTests()
    {
        foreach (bool slider in new[] { false, true })
            Check((slider ? "Slider with an outside consumer" : "Externally wired param") + " sits beside its late consumer", () => {
                var a = Component(1, "A", 0, 0);
                var b = Component(2, "B", 100, 0);
                var c = Component(3, "C", 200, 0);
                var input = Component(4, "Input", 0, 100);
                input.Kind = NodeKind.Param;
                input.Widget = slider;
                var s = Make(new[] { a, b, c, input }, Wire(a, b), Wire(b, c), Wire(input, c, 1));
                if (slider) s.Outbound = new[] { new ExternalOutbound { Node = input.Id, TargetGripX = 500 } };
                else s.Inbound = new[] { new ExternalInbound { Node = input.Id, SourceGripX = -50 } };
                var r = Solve(s);
                Assert(r.Ranks[input.Id] == r.Ranks[c.Id] - 1 && r.Ranks[input.Id] == 1, "input stayed in column zero");
                Guarantees(s, r);
            });
        Check("Six-node chain: all wires horizontal", () => {
            var nodes = Enumerable.Range(1, 6).Select(i => Component(i, "Chain " + i, 100 - i * 10, i * 50, 1)).ToArray();
            var snapshot = Make(nodes, Enumerable.Range(0, 5).Select(i => Wire(nodes[i], nodes[i + 1])).ToArray());
            var result = Solve(snapshot);
            for (int i = 0; i < 5; i++)
                Near(result.Tops[nodes[i].Id].Y + nodes[i].Outputs[0].Y, result.Tops[nodes[i + 1].Id].Y + nodes[i + 1].Inputs[0].Y,
                    nodes[i].Label + " -> " + nodes[i + 1].Label + " horizontal");
            Guarantees(snapshot, result);
        });
        Check("Long fractional chain slides as one unit and refuses oversized conflicts without moves", () => {
            var nodes = Enumerable.Range(1, 750).Select(i => Component(i, "Chain", 0, i, 1, 80 + 1.0 / 1024)).ToArray();
            var snapshot = Make(nodes, nodes.Zip(nodes.Skip(1), (a, b) => Wire(a, b)).ToArray());
            snapshot.Outbound = nodes.TakeLast(500).Select(n => new ExternalOutbound { Node = n.Id, TargetGripX = 250 }).ToArray();
            var result = Solve(snapshot);
            Assert(LostClearance(snapshot, result) == 0, "lost 20 px clearance");
            Near(result.Tops[nodes[^1].Id].X, 149, "rightmost permissible whole position");
            Guarantees(snapshot, result);
            // This lower bound conflicts with the upper bounds. The general
            // solver would need more than Int32.MaxValue candidate slots.
            snapshot.Inbound = new[] { new ExternalInbound { Node = nodes[0].Id, SourceGripX = -20 } };
            Refused(snapshot, "smaller selection");
        });
        Check("Invalid snapshots are refused without moves", () => {
            var a = Component(1, "Circle", 0, 0); var b = Component(2, "Move", 100, 0);
            Refused(Make(new[] { a, b }, Wire(a, b), Wire(b, a)), "Cycle");
            Refused(Make(new[] { a, a }), "Duplicate");
            Refused(Make(new[] { a }, Wire(a, b)), "missing");
            Refused(Make(new[] { a, b }, Wire(a, b, 2)), "port");
            a.CurrentTop = new Vec2(double.NaN, 0); Refused(Make(new[] { a }), "coordinates");
        });
    }

    private static Snapshot RandomDag(int seed, int? size = null)
    {
        var random = new Random(seed);
        int count = size ?? random.Next(2, 31);
        var nodes = new Node[count];
        var partition = new int[count];
        for (int i = 0; i < count; i++)
        {
            int inputs = random.Next(1, 5), outputs = random.Next(1, 5);
            nodes[i] = Component(i + 1, "N" + i, random.Next(-300, 1000) + random.Next(4) * 0.25,
                random.Next(-300, 1000) + random.Next(4) * 0.25, inputs,
                random.Next(40, 201) + random.Next(4) * 0.25, random.Next(20, 161) + random.Next(4) * 0.25, outputs);
            nodes[i].PivotOffset = new Vec2(random.Next(20) + random.Next(4) * 0.25, random.Next(20) + random.Next(4) * 0.25);
            partition[i] = random.NextDouble() < 0.15 ? -1 : seed % 3 == 0 ? i % 2 : 0;
        }
        var edges = new List<Edge>();
        for (int i = 0; i < count; i++)
            for (int j = i + 1; j < count; j++)
                if (partition[i] >= 0 && partition[i] == partition[j] && random.NextDouble() < Math.Min(0.18, 6.0 / count))
                {
                    edges.Add(Wire(nodes[i], nodes[j], random.Next(nodes[j].Inputs.Length), random.Next(nodes[i].Outputs.Length)));
                    if (random.NextDouble() < 0.12)
                        edges.Add(Wire(nodes[i], nodes[j], random.Next(nodes[j].Inputs.Length), random.Next(nodes[i].Outputs.Length)));
                }
        foreach (var node in nodes)
            node.Widget = !edges.Any(e => e.To == node.Id) && random.NextDouble() < 0.6;
        var inbound = new List<ExternalInbound>(); var outbound = new List<ExternalOutbound>();
        foreach (var node in nodes)
        {
            if (random.NextDouble() < 0.22) inbound.Add(new ExternalInbound { Node = node.Id, Port = random.Next(node.Inputs.Length), SourceGripY = random.Next(-500, 1500) });
            if (random.NextDouble() < 0.25) outbound.Add(new ExternalOutbound { Node = node.Id, Port = random.Next(node.Outputs.Length), TargetGripY = random.Next(-500, 1500) });
        }
        foreach (var node in nodes)
        {
            node.Kind = (NodeKind)random.Next(3);
            node.Widget = node.Widget && node.Kind != NodeKind.Component && !inbound.Any(e => e.Node == node.Id);
        }
        return new Snapshot { Nodes = nodes, Edges = edges, Inbound = inbound, Outbound = outbound,
            Options = new Options { ReturnConstraint = seed % 4 != 0 } };
    }

    private static string Number(double value) { return value.ToString("R", CultureInfo.InvariantCulture); }

    private static string Fingerprint(Snapshot snapshot)
    {
        return string.Join(";", snapshot.Nodes.Select(n => n.Id + ":" + n.Kind + ":" + Number(n.CurrentTop.X) + "," + Number(n.CurrentTop.Y))) + "|" +
            string.Join(";", snapshot.Edges.Select(e => e.From + ":" + e.FromPort + ">" + e.To + ":" + e.ToPort));
    }

    private static string Moves(Result result)
    {
        return string.Join(";", result.Moves.Select(m => m.Id + ":" + Number(m.Pivot.X) + "," + Number(m.Pivot.Y)));
    }

    private static void SameResult(Result a, Result b)
    {
        Assert(a.Success == b.Success && a.Diagnostic == b.Diagnostic && a.Unstable == b.Unstable, "different status");
        Assert(Moves(a) == Moves(b), "different moves or move order");
        Assert(a.Log.SequenceEqual(b.Log), "different log");
    }

    private static Snapshot Shuffled(Snapshot s, Random random)
    {
        return new Snapshot { Nodes = Shuffle(s.Nodes, random), Edges = Shuffle(s.Edges, random),
            Inbound = Shuffle(s.Inbound, random), Outbound = Shuffle(s.Outbound, random), Options = s.Options };
    }

    private static T[] Shuffle<T>(IReadOnlyList<T> input, Random random)
    {
        var result = input.ToArray();
        for (int i = result.Length - 1; i > 0; i--)
        {
            int j = random.Next(i + 1); var item = result[i]; result[i] = result[j]; result[j] = item;
        }
        return result;
    }

    // Emitted layouts must be recognized as fixed points, with column gaps stretched by at most 150.
    private static void Recognized(Snapshot s, Result r)
    {
        var applied = Applied(s, r);
        Assert(Graph.TryCreate(applied, out var graph, out var diagnostic), diagnostic);
        Assert(FixedPoint.TryMatch(graph, new Vec2(applied.Nodes.Min(n => n.CurrentTop.X),
            applied.Nodes.Min(n => n.CurrentTop.Y)), out var ranks, out var islands, out _),
            "emitted layout was not recognized");
        if (s.Edges.Count == 0) return;
        foreach (var island in islands)
        {
            var columns = Enumerable.Range(0, island.Max(n => ranks[n.Id]) + 1)
                .Select(c => island.Where(n => ranks[n.Id] == c).ToArray()).ToArray();
            var geometry = ColumnWindows.Place(graph, columns, ColumnWindows.OldLeft(island));
            for (int c = 1; c < columns.Length; c++)
            {
                double stretch = geometry.Left[c] - geometry.Left[c - 1] - geometry.Packed[c] + geometry.Packed[c - 1];
                Assert(stretch >= -1e-8 && stretch <= 150 + 1e-8, "gap stretch " + stretch);
            }
        }
    }

    private static BackwardWireCounts BoundaryCounts(Snapshot s, Result r)
    {
        var nodes = s.Nodes.ToDictionary(n => n.Id);
        var wires = s.Inbound.Where(e => Graph.Finite(e.SourceGripX)).Select(e => new WireX(e.SourceObjectId,
            e.SourceGripX.Value, e.Node, nodes[e.Node].CurrentTop.X + nodes[e.Node].Inputs[e.Port].X))
            .Concat(s.Outbound.Where(e => Graph.Finite(e.TargetGripX)).Select(e => new WireX(e.Node,
                nodes[e.Node].CurrentTop.X + nodes[e.Node].Outputs[e.Port].X, e.TargetObjectId, e.TargetGripX.Value)));
        return BackwardWires.Count(wires, nodes.Values.ToDictionary(n => n.Id, n => r.Tops[n.Id].X - n.CurrentTop.X));
    }

    // Boundary wires that had 20 px of forward clearance and lost it.
    private static int LostClearance(Snapshot s, Result r)
    {
        var nodes = s.Nodes.ToDictionary(n => n.Id);
        return s.Inbound.Count(e => Graph.Finite(e.SourceGripX) &&
            nodes[e.Node].CurrentTop.X + nodes[e.Node].Inputs[e.Port].X - e.SourceGripX.Value >= 20 &&
            r.Tops[e.Node].X + nodes[e.Node].Inputs[e.Port].X - e.SourceGripX.Value < 20) +
            s.Outbound.Count(e => Graph.Finite(e.TargetGripX) &&
            e.TargetGripX.Value - (nodes[e.Node].CurrentTop.X + nodes[e.Node].Outputs[e.Port].X) >= 20 &&
            e.TargetGripX.Value - (r.Tops[e.Node].X + nodes[e.Node].Outputs[e.Port].X) < 20);
    }

    private static void Seeded(int count, int start, Action<int> test)
    {
        for (int i = 0; i < count; i++)
        {
            int seed = start + i * 7919;
            try { test(seed); }
            catch (Exception e) { throw new Exception("seed " + seed + ": " + e.Message); }
        }
    }

    private static void RandomTests()
    {
        Check("Random DAGs: 1000 seeds are valid, recognized, deterministic and leave input untouched", () => Seeded(1000, 17011, seed => {
            var s = RandomDag(seed); string before = Fingerprint(s);
            var r = Solve(s);
            Assert(before == Fingerprint(s), "Solve mutated its input");
            Guarantees(s, r); Recognized(s, r);
            SameResult(r, LayoutSolver.Solve(s));
            SameResult(r, LayoutSolver.Solve(Shuffled(s, new Random(seed))));
        }));
        Check("Random DAGs with outside X: 700 seeds never add backward wires or lose clearance versus ignoring X", () => Seeded(700, 30011, seed => {
            var s = RandomDag(seed); var random = new Random(seed);
            var withoutX = Solve(s);
            foreach (var e in s.Outbound) { e.TargetGripX = random.Next(-200, 1800) + random.Next(4) * .25; e.TargetObjectId = Id(500); }
            foreach (var e in s.Inbound) { e.SourceGripX = random.Next(-200, 1800) + random.Next(4) * .25; e.SourceObjectId = Id(501); }
            var r = Solve(s); Guarantees(s, r); Recognized(s, r);
            int oldCreated = BoundaryCounts(s, withoutX).Created, newCreated = BoundaryCounts(s, r).Created;
            Assert(newCreated <= oldCreated, "created more backward wires: " + oldCreated + " -> " + newCreated);
            Assert(newCreated < oldCreated || LostClearance(s, r) <= LostClearance(s, withoutX), "lost more clearance");
            SameResult(r, Solve(Shuffled(s, random)));
        }));
    }

    private static void Main(string[] args)
    {
        if (args.SequenceEqual(new[] { "--benchmark" })) { Benchmarks(); return; }
        BasicTests(); RandomTests();
        failures += HierarchyTests.Run();
        failures += FormatAllTests.Run();
        failures += FormatAllWireTests.Run();
        Environment.ExitCode = failures == 0 ? 0 : 1;
    }
}
