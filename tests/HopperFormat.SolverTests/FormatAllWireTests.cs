using System;
using System.Collections.Generic;
using System.Linq;
using HopperFormat.Layout;

internal static class FormatAllWireTests
{
    private static Guid Id(int i) => new Guid(i, 0, 0, new byte[8]);
    private static void Assert(bool value, string message) { if (!value) throw new Exception(message); }
    private static Node Node(int id, double x, double y, double width = 80) => new Node {
        Id = Id(id), CurrentTop = new Vec2(x, y), Width = width, Height = 40,
        Inputs = new[] { new Vec2(0, 10) }, Outputs = new[] { new Vec2(width, 10) } };
    private static FormatAllTarget Group(int id, params Node[] nodes) => new FormatAllTarget {
        Id = Id(id), Bounds = Envelope(nodes.Select(n => new Box(n.CurrentTop.X, n.CurrentTop.Y, n.Width, n.Height))),
        Hierarchy = new HierarchySnapshot { Groups = new[] { new HierarchyGroup { Id = Id(id), Nodes = nodes } },
            Edges = nodes.Zip(nodes.Skip(1), (a, b) => new Edge { From = a.Id, To = b.Id }).ToArray() } };
    private static Box Envelope(IEnumerable<Box> boxes) {
        var bs = boxes.ToArray(); double x = bs.Min(b => b.X), y = bs.Min(b => b.Y);
        return new Box(x, y, bs.Max(b => b.Right) - x, bs.Max(b => b.Bottom) - y);
    }
    private static Dictionary<Guid, Box> Members(FormatAllSnapshot s) => s.Targets.SelectMany(t => t.Hierarchy.Groups)
        .SelectMany(g => g.Nodes).Select(n => (n.Id, Bounds: new Box(n.CurrentTop.X, n.CurrentTop.Y, n.Width, n.Height)))
        .Concat(s.LooseObjects.Select(n => (n.Id, n.Bounds))).GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First().Bounds);
    private static WireX Wire(FormatAllSnapshot s, Guid from, Guid to) {
        var b = Members(s); return new WireX(from, b[from].Right, to, b[to].X);
    }
    private static Dictionary<Guid, double> Dx(FormatAllSnapshot s, Result r) {
        var before = Members(s); return r.Tops.ToDictionary(p => p.Key, p => p.Value.X - before[p.Key].X);
    }
    private static FormatAllSnapshot Applied(FormatAllSnapshot s, Result r) {
        var before = Members(s); var dx = Dx(s, r);
        Box M(Guid id, Box b) => r.Tops.TryGetValue(id, out var top) ? new Box(top.X, top.Y, b.Width, b.Height) : b;
        var loose = s.LooseObjects.Select(n => new NonNodeMember { Id = n.Id, Bounds = M(n.Id, n.Bounds), PivotOffset = n.PivotOffset }).ToArray();
        var obstacles = s.Obstacles.ToList();
        foreach (var n in s.LooseObjects) obstacles.Remove(n.Bounds);
        obstacles.AddRange(loose.Select(n => n.Bounds));
        return new FormatAllSnapshot { Options = s.Options, Obstacles = obstacles, LooseObjects = loose,
            Wires = s.Wires.Select(w => new WireX(w.From, w.OutputGripX + dx.GetValueOrDefault(w.From), w.To, w.InputGripX + dx.GetValueOrDefault(w.To))).ToArray(),
            Targets = s.Targets.Select(t => new FormatAllTarget { Id = t.Id, Bounds = r.GroupBoxes[t.Id],
                Hierarchy = new HierarchySnapshot { Edges = t.Hierarchy.Edges, Groups = t.Hierarchy.Groups.Select(g => new HierarchyGroup {
                    Id = g.Id, Nodes = g.Nodes.Select(n => new Node { Id = n.Id, CurrentTop = r.Tops[n.Id], Width = n.Width, Height = n.Height,
                        PivotOffset = n.PivotOffset, Inputs = n.Inputs, Outputs = n.Outputs }).ToArray() }).ToArray() } }).ToArray() };
    }
    private static Result Verify(FormatAllSnapshot s, string label) {
        var r = FormatAllSolver.Solve(s).Layout;
        Assert(r.Success && !r.Unstable, label + ": " + r.Diagnostic + " " + string.Join(";", r.Log));
        var before = Members(s);
        var offsets = s.Targets.SelectMany(t => t.Hierarchy.Groups).SelectMany(g => g.Nodes).ToDictionary(n => n.Id, n => n.PivotOffset);
        foreach (var n in s.LooseObjects) offsets.Add(n.Id, n.PivotOffset);
        foreach (var m in r.Moves) {
            double x = m.Pivot.X - before[m.Id].X - offsets[m.Id].X, y = m.Pivot.Y - before[m.Id].Y - offsets[m.Id].Y;
            Assert(Math.Abs(x - Math.Round(x)) < 1e-6 && Math.Abs(y - Math.Round(y)) < 1e-6, label + " fractional move");
        }
        var again = FormatAllSolver.Solve(Applied(s, r)).Layout;
        Assert(again.Success && !again.Unstable && again.Moves.Count == 0, label + " repeat: " + again.Diagnostic + " " +
            string.Join(";", again.Moves.Select(m => m.Id + " -> " + m.Pivot.X + "," + m.Pivot.Y)) +
            "\nInput: " + Dump(s) + "\nFirst: " + Dump(Applied(s, r)) + "\nSecond: " + (again.Success ? Dump(Applied(Applied(s, r), again)) : "failed"));
        var shuffled = new FormatAllSnapshot { Targets = s.Targets.Reverse().ToArray(), Obstacles = s.Obstacles.Reverse().ToArray(),
            Wires = s.Wires.Reverse().ToArray(), LooseObjects = s.LooseObjects.Reverse().ToArray(), Options = s.Options };
        var other = FormatAllSolver.Solve(shuffled).Layout;
        Assert(other.Success && r.Moves.Select(m => (m.Id, m.Pivot.X, m.Pivot.Y)).SequenceEqual(other.Moves.Select(m => (m.Id, m.Pivot.X, m.Pivot.Y))), label + " shuffle");
        var all = r.GroupBoxes.Values.Concat(s.LooseObjects.Where(n => r.Tops.ContainsKey(n.Id)).Select(n => {
            var top = r.Tops[n.Id]; return new Box(top.X, top.Y, n.Bounds.Width, n.Bounds.Height); })).ToArray();
        for (int i = 0; i < all.Length; i++) for (int j = i + 1; j < all.Length; j++) {
            var a = all[i]; var b = all[j];
            Assert(a.Right <= b.X || b.Right <= a.X || a.Bottom <= b.Y || b.Bottom <= a.Y, label + " overlap");
        }
        var fixedObstacles = s.Obstacles.ToList();
        foreach (var n in s.LooseObjects.Where(n => r.Tops.ContainsKey(n.Id))) fixedObstacles.Remove(n.Bounds);
        bool Clear(Box a, Box b) => a.Right <= b.X - s.Options.GroupGapX + 1e-7 || b.Right <= a.X - s.Options.GroupGapX + 1e-7 || a.Bottom <= b.Y - s.Options.GroupGapY + 1e-7 || b.Bottom <= a.Y - s.Options.GroupGapY + 1e-7;
        foreach (var a in all) foreach (var b in fixedObstacles) Assert(Clear(a, b), label + " fixed-obstacle clearance");
        foreach (var a in r.GroupBoxes) foreach (var b in r.GroupBoxes.Where(p => p.Key != a.Key)) Assert(Clear(a.Value, b.Value), label + " group clearance");
        return r;
    }
    private static string Dump(FormatAllSnapshot s) => string.Join(";", Members(s).OrderBy(p => p.Key).Select(p => p.Key.ToString().Substring(0, 8) + "=" + p.Value.X + "," + p.Value.Y)) +
        " Wires:" + string.Join(";", s.Wires.Select(w => w.From.ToString().Substring(0, 8) + "(" + w.OutputGripX + ")->" + w.To.ToString().Substring(0, 8) + "(" + w.InputGripX + ")"));
    internal static FormatAllSnapshot Scene(int seed, bool fractional, int? groupCount = null, int? nodesPerGroup = null)
    {
        var rng = new Random(seed);
        var groups = Enumerable.Range(1, groupCount ?? rng.Next(2, 7)).Select(i => {
            double x = rng.Next(-100, 600), y = rng.Next(0, 800); int count = nodesPerGroup ?? rng.Next(2, 6);
            return Group(i, Enumerable.Range(0, count).Select(j => {
                var n = Node(i * 100 + j, x + j * rng.Next(90, 250), y + rng.Next(80), fractional ? rng.Next(45, 150) + rng.NextDouble() : 80);
                if (fractional && seed % 2 != 0) { n.PivotOffset = new Vec2(rng.NextDouble(), rng.NextDouble()); n.CurrentTop = new Vec2(n.CurrentTop.X - n.PivotOffset.X, n.CurrentTop.Y - n.PivotOffset.Y); }
                return n;
            }).ToArray());
        }).ToArray();
        var loose = Enumerable.Range(0, rng.Next(2, 6)).Select(i => new NonNodeMember {
            Id = Id(10000 + i), Bounds = new Box(rng.Next(-100, 1000) - (fractional ? .35 : 0), rng.Next(-100, 800) - (fractional ? .65 : 0), 80, 40), PivotOffset = fractional ? new Vec2(.35, .65) : new Vec2(0, 0) }).ToArray();
        var s = new FormatAllSnapshot { Targets = groups, LooseObjects = loose, Obstacles = loose.Select(n => n.Bounds).ToArray() };
        var wires = groups.SelectMany(g => g.Hierarchy.Edges).Select(e => Wire(s, e.From, e.To)).ToList();
        foreach (var n in loose) {
            var g = groups[rng.Next(groups.Length)]; var node = g.Hierarchy.Groups[0].Nodes[rng.Next(g.Hierarchy.Groups[0].Nodes.Count)];
            wires.Add(rng.Next(2) == 0 ? Wire(s, n.Id, node.Id) : Wire(s, node.Id, n.Id));
            if (rng.Next(3) == 0) {
                var other = groups.First(t => t.Id != g.Id).Hierarchy.Groups[0].Nodes[0]; wires.Add(Wire(s, other.Id, n.Id));
            }
        }
        for (int i = 1; i < groups.Length; i++) wires.Add(Wire(s, groups[i - 1].Hierarchy.Groups[0].Nodes.Last().Id, groups[i].Hierarchy.Groups[0].Nodes[0].Id));
        if (seed % 3 == 0) wires.Add(Wire(s, loose[0].Id, loose[1].Id));
        s.Wires = wires;
        return s;
    }

    internal static int Run() {
        int failures = 0;
        void Check(string name, Action test) { try { test(); Console.WriteLine("PASS " + name); } catch (Exception e) { failures++; Console.WriteLine("FAIL " + name + ": " + e.Message); } }
        Check("Format all closes a whole row or stack evenly, wired or not", () => {
            foreach (bool wired in new[] { false, true })
                foreach (int gap in new[] { 60, 90 }) {
                    var row = Enumerable.Range(0, 5).Select(i => Group(i + 1, Node(100 * (i + 1), i * (80 + gap), 0))).ToArray();
                    var s = new FormatAllSnapshot { Targets = row };
                    if (wired) s.Wires = Enumerable.Range(1, 4).Select(i => Wire(s, Id(100 * i), Id(100 * (i + 1)))).ToArray();
                    var r = Verify(s, "row gap " + gap);
                    for (int i = 0; i < 5; i++) Assert(r.GroupBoxes[Id(i + 1)].X == i * 116, "uneven row, gap " + gap + ", wired " + wired);
                }
            foreach (int gap in new[] { 50, 70 }) {
                var stack = Enumerable.Range(0, 5).Select(i => Group(i + 1, Node(100 * (i + 1), 0, i * (40 + gap)))).ToArray();
                var r = Verify(new FormatAllSnapshot { Targets = stack }, "stack gap " + gap);
                for (int i = 0; i < 5; i++) Assert(r.GroupBoxes[Id(i + 1)].Y == i * 68, "uneven stack, gap " + gap);
            }
        });
        Check("Closing wired gaps respects current clearance, exact wire bounds and gaps the solve widened", () => {
            FormatAllTarget At(int id, double x, double y, double height = 40) {
                var n = Node(100 * id, x, y); n.Height = height; return Group(id, n);
            }
            static WireX In(double from, int id, double to) => new WireX(Guid.Empty, from, Id(100 * id), to);
            static WireX Out(int id, double from, double to) => new WireX(Id(100 * id), from, Guid.Empty, to);
            var s = new FormatAllSnapshot { Targets = new[] { At(1, -160, -21, 80), At(2, 0, 0, 80), At(3, 100, 0) },
                Obstacles = new[] { new Box(-160, -88, 80, 40) }, Wires = new[] { In(-20, 2, 0), Out(3, 180, 200) } };
            var r = Verify(s, "clearance after an earlier relaxed pass");
            Assert(r.Tops[Id(200)].X >= 0, "lost the 20 unit clearance");
            foreach (double x in new double[] { 15, 35 }) {
                double grip = (float)5e-8;
                s = new FormatAllSnapshot { Targets = new[] { At(1, x - 140, 0), At(2, x, 0) }, Wires = new[] { In(grip, 2, x) } };
                r = Verify(s, "tiny wire grip at " + x);
                Assert(r.Tops[Id(200)].X >= grip + (x >= 20 + grip ? 20 : 0), "wire bound rounded down");
            }
            s = new FormatAllSnapshot { Targets = new[] { At(1, 0, 0), At(2, 170, 0), At(3, 80, 300), At(4, 170, 300) },
                Wires = new[] { new WireX(Id(100), 80, Id(300), 80), Out(4, 250, 250) } };
            r = Verify(s, "gap widened by the solve");
            Assert(r.GroupBoxes[Id(2)].X - r.GroupBoxes[Id(1)].Right == 36, "widened gap stayed open");
        });
        Check("Format all closes a 90-unit horizontal gap to 36", () => {
            var left = Group(1, Node(100, 0, 0));
            var right = Group(2, Node(200, 170, 0));
            var r = Verify(new FormatAllSnapshot { Targets = new[] { left, right } }, "close-up");
            Assert(r.GroupBoxes[right.Id].X - r.GroupBoxes[left.Id].Right == 36, "90-unit gap left open");
        });
        Check("Format all: parallel threshold preserves ordered moves and logs", () => {
            var scene = Scene(17, false, 4, 16);
            var first = Verify(scene, "parallel");
            scene.Targets = scene.Targets.Reverse().ToArray();
            var second = FormatAllSolver.Solve(scene);
            Assert(second.Formatted == 4 && second.Layout.Tops.Count == first.Tops.Count &&
                first.Log.SequenceEqual(second.Layout.Log) && first.Notices.SequenceEqual(second.Layout.Notices),
                "inconsistent target order");
        });
        Check("Horizontal constraints: dense and sparse tables keep the tightest bound", () => {
            foreach (int size in new[] { 63, 64 }) {
                var shifts = HorizontalConstraints.Solve(Enumerable.Range(1, size).Select(Id), new[] {
                    new HorizontalConstraints.Bound(Guid.Empty, Id(1), 3.1),
                    new HorizontalConstraints.Bound(Guid.Empty, Id(1), 2),
                    new HorizontalConstraints.Bound(Id(1), Id(size), 5) });
                Assert(shifts[Id(1)] == 4 && shifts[Id(size)] == 9, "incorrect shifts at size " + size);
            }
        });
        Check("Format all falls back when two wired groups cannot keep preferred wire clearance", () => {
            var left = Group(2, Node(200, 0, 0), Node(201, 112, 0));
            var right = Group(1, Node(100, 228, 0), Node(101, 329, 0));
            var loose = new[] {
                new NonNodeMember { Id = Id(300), Bounds = new Box(12,-120,80,40) },
                new NonNodeMember { Id = Id(301), Bounds = new Box(429,-120,80,40) } };
            var s = new FormatAllSnapshot { Targets = new[] { left, right }, LooseObjects = loose,
                Obstacles = loose.Select(n => n.Bounds).ToArray() };
            s.Wires = new[] { Wire(s, Id(100), Id(101)), Wire(s, Id(200), Id(201)),
                Wire(s, Id(300), Id(201)), Wire(s, Id(101), Id(301)), Wire(s, Id(300), Id(301)) };
            var r = Verify(s, "infeasible wire clearance");
            Assert(r.WireFallback && r.Moves.Count == 3 && BackwardWires.Count(s.Wires, Dx(s,r)).Created == 0, "unexpected fallback");
        });
        Check("Horizontal constraints: exact L1 optima and hard-cycle infeasibility", () => {
            Assert(HorizontalConstraints.Solve(new[] { Id(1), Id(2) }, new[] {
                new HorizontalConstraints.Bound(Guid.Empty, Id(2), 2), new HorizontalConstraints.Bound(Id(1), Guid.Empty, 3),
                new HorizontalConstraints.Bound(Id(2), Id(1), -2) }) == null, "objective edges hid a hard cycle");
            Assert(HorizontalConstraints.Solve(new[] { Id(1), Id(2) }, new[] {
                new HorizontalConstraints.Bound(Id(1), Id(2), 1), new HorizontalConstraints.Bound(Id(2), Id(1), 1) }) == null, "hard cycle admitted");
            Assert(HorizontalConstraints.Solve(new[] { Id(1), Id(2) }, new[] {
                new HorizontalConstraints.Bound(Guid.Empty, Id(2), 151), new HorizontalConstraints.Bound(Id(1), Guid.Empty, -156),
                new HorizontalConstraints.Bound(Id(2), Guid.Empty, -285), new HorizontalConstraints.Bound(Id(2), Id(1), 552) }) == null,
                "hard capacity became finite after cancelling an objective cycle");
            for (int seed = 0; seed < 100; seed++) {
                var rng = new Random(seed); var bounds = new List<HorizontalConstraints.Bound>();
                var witness = new[] { 0, rng.Next(-4, 5), rng.Next(-4, 5), rng.Next(-4, 5) };
                for (int i = 0; i < 8; i++) {
                    int from = rng.Next(4), to = rng.Next(4);
                    bounds.Add(new HorizontalConstraints.Bound(Id(from), Id(to), witness[to] - witness[from] - rng.Next(3)));
                }
                var actual = HorizontalConstraints.Solve(new[] { Id(1), Id(2), Id(3) }, bounds);
                Assert(actual != null && bounds.All(b => actual.GetValueOrDefault(b.To) - actual.GetValueOrDefault(b.From) >= Math.Ceiling(b.Gap)), "infeasible optimum");
                double best = double.PositiveInfinity;
                for (int a = -8; a <= 8; a++) for (int b = -8; b <= 8; b++) for (int c = -8; c <= 8; c++) {
                    var xs = new Dictionary<Guid, double> { [Id(1)] = a, [Id(2)] = b, [Id(3)] = c };
                    if (bounds.All(e => xs.GetValueOrDefault(e.To) - xs.GetValueOrDefault(e.From) >= Math.Ceiling(e.Gap))) best = Math.Min(best, Math.Abs(a) + Math.Abs(b) + Math.Abs(c));
                }
                Assert(actual.Values.Sum(Math.Abs) == best, "not least movement at seed " + seed);
            }
        });
        foreach (bool fractional in new[] { false, true }) Check("Format all crossing wires: 1500 " + (fractional ? "fractional" : "integer") + " scenes, whole moves, clearance, shuffle and repeat", () => {
            for (int seed = 0; seed < 1500; seed++) {
                var s = Scene(seed, fractional);
                Verify(s, "seed " + seed);
            }
        });
        return failures;
    }
}
