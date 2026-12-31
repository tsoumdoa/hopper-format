using System;
using System.Collections.Generic;
using System.Linq;
using HopperFormat.Layout;

internal static class HierarchyTests
{
    private static int failures;
    private static Guid Id(int i) => new Guid(i, 0, 0, new byte[8]);
    private static Node N(int i, double x = 0, double y = 0, double width = 80, double height = 40) => new Node {
        Id = Id(i), Label = "N" + i, CurrentTop = new Vec2(x, y), Width = width, Height = height,
        PivotOffset = new Vec2(7, 9), Inputs = new[] { new Vec2(0, 12) }, Outputs = new[] { new Vec2(width, height - 10) } };
    private static Edge E(Node a, Node b, int input = 0, int output = 0) => new Edge {
        From = a.Id, To = b.Id, FromPort = output, ToPort = input };
    private static HierarchyGroup G(int id, Node[] nodes, params HierarchyGroup[] children) => new HierarchyGroup {
        Id = Id(id), Label = "'G" + id + "'", Nodes = nodes, Children = children, Padding = new Padding(10, 20, 12, 14) };
    private static IEnumerable<Node> Nodes(HierarchyGroup g) => g.Nodes.Concat(g.Children.SelectMany(Nodes)).GroupBy(n => n.Id).Select(a => a.First());
    private static IEnumerable<HierarchyGroup> Groups(HierarchyGroup g) => new[] { g }.Concat(g.Children.SelectMany(Groups));
    // Geometry fixtures do not share a labelled node with an unrelated group.
    private static bool SeeThrough(HierarchyGroup g) => Nodes(g).Count() == 1 &&
        !Groups(g).SelectMany(c => c.NonNodes).Any() && !Groups(g).Any(c => c.TagSize.X > 0 && c.TagSize.Y > 0);
    private static void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }
    private static void Near(double a, double b, string message) => Assert(Math.Abs(a - b) < 1e-7, message + ": " + a + " != " + b);
    private static void Check(string name, Action test)
    { try { test(); Console.WriteLine("PASS " + name); } catch (Exception e) { failures++; Console.WriteLine("FAIL " + name + ": " + e.Message); } }
    private static Result Solve(HierarchySnapshot s)
    { var r = HierarchySolver.Solve(s); Assert(r.Success, r.Diagnostic); Assert(!r.Unstable, string.Join(" ", r.Log)); return r; }
    private static Node AppliedNode(Node n, Result r) => new Node { Id = n.Id, Label = n.Label, Kind = n.Kind, Widget = n.Widget,
        CurrentTop = r.Tops[n.Id], PivotOffset = n.PivotOffset, Width = n.Width, Height = n.Height, Inputs = n.Inputs, Outputs = n.Outputs };
    private static HierarchySnapshot Applied(HierarchySnapshot s, Result r, Random shuffle = null)
    {
        T[] Order<T>(IEnumerable<T> items) => shuffle == null ? items.ToArray() : items.OrderBy(_ => shuffle.Next()).ToArray();
        var copies = new Dictionary<HierarchyGroup, HierarchyGroup>();
        HierarchyGroup Copy(HierarchyGroup g)
        {
            if (copies.TryGetValue(g, out var copy)) return copy;
            return copies[g] = new HierarchyGroup { Id = g.Id, Label = g.Label, Padding = g.Padding, MemberPadding = g.MemberPadding, Locked = g.Locked, TagSize = g.TagSize,
                Nodes = Order(g.Nodes.Select(n => AppliedNode(n, r))), Children = Order(g.Children.Select(Copy)),
                NonNodes = Order(g.NonNodes.Select(n => new NonNodeMember { Id = n.Id, Label = n.Label, PivotOffset = n.PivotOffset,
                    Bounds = new Box(r.Tops[n.Id].X, r.Tops[n.Id].Y, n.Bounds.Width, n.Bounds.Height) })) };
        }
        return new HierarchySnapshot { Groups = Order(s.Groups.Select(Copy)), LooseNodes = Order(s.LooseNodes.Select(n => AppliedNode(n, r))),
            Edges = Order(s.Edges), Inbound = Order(s.Inbound), Outbound = Order(s.Outbound), Options = s.Options };
    }
    private static string Fingerprint(Result r) => string.Join(";", r.Tops.OrderBy(p => p.Key).Select(p => p.Key + ":" + p.Value.X + "," + p.Value.Y));
    private static void Stable(HierarchySnapshot s, Result r)
    { var again = Solve(Applied(s, r)); Assert(again.Moves.Count == 0, "second FF moved " + string.Join(",", again.Moves.Select(m => m.Id + "=" + m.Pivot.X + "," + m.Pivot.Y + " (top delta " + (again.Tops[m.Id].X - r.Tops[m.Id].X) + "," + (again.Tops[m.Id].Y - r.Tops[m.Id].Y) + ")"))); }
    internal static int Run()
    {
        Check("Nested groups use node gaps and top-level groups use group gaps", () => {
            var a = G(100, new[] { N(1), N(2, 100) });
            var b = G(101, new[] { N(3, 400, 300), N(4, 500, 300) });
            var parent = G(102, Array.Empty<Node>(), a, b);
            foreach (bool nested in new[] { false, true })
            foreach (bool horizontal in new[] { false, true }) {
                var s = new HierarchySnapshot { Groups = nested ? new[] { parent } : new[] { a, b } };
                if (horizontal) s.Edges = new[] { E(a.Nodes[1], b.Nodes[0]) };
                void Gap(double expected) {
                    var r = Solve(s);
                    var first = r.GroupBoxes[a.Id]; var second = r.GroupBoxes[b.Id];
                    Near(horizontal ? second.X - first.Right : second.Y - first.Bottom, expected, "group gap");
                    Stable(s, r);
                }
                Gap(nested ? (horizontal ? 24 : 16) : (horizontal ? 36 : 28));
                s.Options = new Options { GapX = 41, GapY = 27 };
                Gap(nested ? (horizontal ? 41 : 27) : (horizontal ? 36 : 28));
            }
        });
        Check("A late param with an outside source does not displace the entire group", () => {
            var chain = Enumerable.Range(0, 6).Select(i => N(i + 1, i * 100, 0, 74)).ToArray();
            var input = N(7, 420, 100, 74); input.Kind = NodeKind.Param;
            var s = new HierarchySnapshot {
                Groups = new[] { G(100, chain.Append(input).ToArray()) },
                Edges = chain.Zip(chain.Skip(1), (a, b) => E(a, b)).Append(E(input, chain.Last())).ToArray(),
                Inbound = new[] { new ExternalInbound { Node = input.Id, SourceGripX = 390, SourceGripY = 112 } }
            };
            var result = Solve(s);
            Near(result.Tops[input.Id].X, 410, "outside clearance");
            Near(result.Tops[chain[0].Id].X, 18, "first component displacement");
            Stable(s, result);
        });
        Check("An unnamed wrapper reserves its nested name tag with node spacing", () => {
            var a = N(1); var b = N(2, 0, 200);
            var label = G(100, new[] { b }); label.TagSize = new Vec2(250, 24);
            var wrapper = G(101, Array.Empty<Node>(), label);
            var s = new HierarchySnapshot { Groups = new[] { G(102, new[] { a }, wrapper) } };
            var r = Solve(s);
            Near(r.GroupFootprints[label.Id].Y - Placed(a, r).Bottom, s.Options.GapY, "nested tag gap");
            Stable(s, r);
        });
        Check("A shared label's own notes keep their offset after the owner formats its nodes", () => {
            foreach (int labelId in new[] { 99, 101 })
            {
                var a = N(1); var b = N(2, 500, 200);
                var note = new NonNodeMember { Id = Id(77), Bounds = new Box(490, 265, 25, 30) };
                var label = G(labelId, new[] { b }); label.NonNodes = new[] { note };
                var s = new HierarchySnapshot { Groups = new[] { label, G(100, new[] { a, b }) }, Edges = new[] { E(a, b) } };
                var r = Solve(s);
                Near(r.Tops[note.Id].X, r.Tops[b.Id].X - 10, "shared note X");
                Near(r.Tops[note.Id].Y, r.Tops[b.Id].Y + 65, "shared note Y");
                Stable(s, r);
            }
        });
        Check("Two labels sharing the same note carry it once with their node", () => {
            var a = N(1); var b = N(2, 500, 200);
            var note = new NonNodeMember { Id = Id(77), Bounds = new Box(490, 265, 25, 30) };
            var first = G(99, new[] { b }); var second = G(101, new[] { b });
            first.NonNodes = second.NonNodes = new[] { note };
            var roots = new[] { first, G(100, new[] { a, b }), second };
            foreach (var groups in new[] { roots, new[] { G(102, Array.Empty<Node>(), roots) } })
            {
                var s = new HierarchySnapshot { Groups = groups, Edges = new[] { E(a, b) } };
                var r = Solve(s);
                Near(r.Tops[note.Id].X, r.Tops[b.Id].X - 10, "shared note X");
                Near(r.Tops[note.Id].Y, r.Tops[b.Id].Y + 65, "shared note Y");
                Assert(r.Moves.Count(m => m.Id == note.Id) == 1, "note must move exactly once");
                Stable(s, r);
            }
        });
        foreach (bool labelChild in new[] { true, false })
            Check("Shared child with nested notes preserves all paths, label child = " + labelChild, () => {
                foreach (int wrapperId in new[] { 99, 101 })
                {
                    var a = N(1); var b = N(2, 500, 200);
                    var notes = G(103, Array.Empty<Node>());
                    notes.NonNodes = new[] { new NonNodeMember { Id = Id(77), Bounds = new Box(490, 265, 25, 30) } };
                    var child = G(102, labelChild ? new[] { b } : Array.Empty<Node>(), notes);
                    var owner = G(100, labelChild ? new[] { a } : new[] { a, b }, child);
                    var wrapper = G(wrapperId, labelChild ? Array.Empty<Node>() : new[] { b }, child);
                    var s = new HierarchySnapshot { Groups = new[] { owner, wrapper }, Edges = new[] { E(a, b) } };
                    var r = Solve(s);
                    Assert(r.GroupBoxes.ContainsKey(notes.Id), "missing nested notes");
                    Stable(s, r);
                    var root = G(104, Array.Empty<Node>(), owner, wrapper);
                    s.Groups = new[] { root };
                    var all = FormatAllSolver.Solve(new FormatAllSnapshot { Targets = new[] {
                        new FormatAllTarget { Id = root.Id, Hierarchy = s } } });
                    Assert(all.Layout.Success && all.Formatted == 1 && all.Skipped == 0, "format all incorrectly rejected shared child");
                }
            });
        Check("Direct hierarchy rejects a label sharing a note with an unrelated group", () => {
            var label = G(100, new[] { N(1) });
            foreach (var other in new[] { G(101, new[] { N(2), N(3) }), G(102, Array.Empty<Node>()) })
            {
                label.NonNodes = other.NonNodes = new[] { new NonNodeMember { Id = Id(77), Bounds = new Box(10,10,25,30) } };
                var r = HierarchySolver.Solve(new HierarchySnapshot { Groups = new[] { label, other } });
                Assert(!r.Success && r.FailureKind == FailureKind.Overlap, "unrelated note owner accepted");
            }
        });
        Check("A shared label follows its node when selected roots collapse to one unit", () => {
            foreach (int labelId in new[] { 99, 101 })
            {
                var a = N(1);
                var b = N(2, 500, 200);
                var label = G(labelId, new[] { b });
                var owner = G(100, new[] { a, b });
                var result = Solve(new HierarchySnapshot { Groups = new[] { label, owner }, Edges = new[] { E(a, b) } });
                var top = result.Tops[b.Id];
                Assert(top.X != b.CurrentTop.X && top.Y != b.CurrentTop.Y, "fixture must move the shared node");
                foreach (var box in new[] { result.GroupBoxes[label.Id], result.GroupFootprints[label.Id] })
                {
                    Near(box.X, top.X - label.Padding.Left, "shared label X");
                    Near(box.Y, top.Y - label.Padding.Top, "shared label Y");
                }
            }
        });
        Check("Random hierarchy recovery: 300 seeds, contracted children, label overlaps and empty descendants", () => {
            for (int seed = 0; seed < 300; seed++) {
                var random = new Random(seed);
                var a = N(1,random.Next(200),random.Next(200)); var b = N(2,random.Next(200),random.Next(200)); var c = N(3,random.Next(200),random.Next(200));
                var root = G(100,new[] { b },G(101,new[] { a,c },G(103,Array.Empty<Node>())),G(104,new[] { a }));
                var s = new HierarchySnapshot { Groups = new[] { root }, Edges = new[] { E(a,b),E(b,c) } };
                var r = Solve(s); Stable(s,r); WholeUnitMoves(s,r);
                Assert(r.Log.Count(l => l.Contains("its wires leave and re-enter it")) == 1,"seed " + seed + " dissolve count");
                var shuffled = Applied(s,new Result { Tops = new[] { a,b,c }.ToDictionary(n => n.Id,n => n.CurrentTop) },random);
                var other = Solve(shuffled);
                Assert(Fingerprint(r) == Fingerprint(other) && r.Log.SequenceEqual(other.Log),"seed " + seed + " nondeterministic recovery");
                var nodes = new[] { a,b,c }.Select(n => Placed(n,r)).ToArray();
                for (int i = 0; i < nodes.Length; i++) for (int j = i + 1; j < nodes.Length; j++) Assert(!Overlap(nodes[i],nodes[j]),"recovery overlapped nodes");
            }
        });
        Check("Random hierarchy properties: 1000 seeds, depth 0-3, labels, scribbles, DAGs, stable and deterministic", () => {
            for (int seed = 0; seed < 1000; seed++)
            {
                try {
                    var s = RandomTree(seed);
                    var jsonOptions = new System.Text.Json.JsonSerializerOptions { IncludeFields = true };
                    var before = System.Text.Json.JsonSerializer.Serialize(s, jsonOptions);
                    var r = Solve(s);
                    Assert(before == System.Text.Json.JsonSerializer.Serialize(s, jsonOptions), "solver mutated its input");
                    Assert(r.Moves.Select(m => m.Id).SequenceEqual(r.Moves.Select(m => m.Id).Distinct().OrderBy(id => id)), "move order or duplicate");
                    Stable(s, r); Geometry(s, r); NotesClear(s, r);
                    Assert(Fingerprint(r) == Fingerprint(Solve(s)), "repeat differs");
                    var initial = new Result { Tops = s.Groups.SelectMany(Nodes).Concat(s.LooseNodes).GroupBy(n => n.Id).Select(g => g.First()).ToDictionary(n => n.Id, n => n.CurrentTop) };
                    var allTops = initial.Tops.ToDictionary(p => p.Key, p => p.Value);
                    foreach (var m in s.Groups.SelectMany(Groups).SelectMany(g => g.NonNodes)) allTops[m.Id] = new Vec2(m.Bounds.X, m.Bounds.Y);
                    initial.Tops = allTops;
                    Assert(Fingerprint(r) == Fingerprint(Solve(Applied(s, initial, new Random(seed + 9999)))), "shuffle differs");
                    Assert(r.Moves.All(m => allTops.ContainsKey(m.Id)) && r.Tops.Count == allTops.Count, "non-target moved");
                    // Preserve the original fractional-pivot fixtures above. Whole-unit
                    // deltas assume node pivots start on the canvas's whole-unit grid.
                    var integralTops = new Dictionary<Guid, Vec2>(allTops);
                    foreach (var n in s.Groups.SelectMany(Nodes).Concat(s.LooseNodes))
                        integralTops[n.Id] = new Vec2(LayoutSolver.Round(n.CurrentTop.X + n.PivotOffset.X) - n.PivotOffset.X,
                            LayoutSolver.Round(n.CurrentTop.Y + n.PivotOffset.Y) - n.PivotOffset.Y);
                    var integral = Applied(s, new Result { Tops = integralTops });
                    var integralResult = Solve(integral);
                    WholeUnitMoves(integral, integralResult);
                    Stable(integral, integralResult); Geometry(integral, integralResult); NotesClear(integral, integralResult);
                } catch (Exception e) { throw new Exception("seed " + seed + ": " + e.Message); }
            }
        });
        return failures;
    }

    private static Box Placed(Node n, Result r) => new Box(r.Tops[n.Id].X, r.Tops[n.Id].Y, n.Width, n.Height);
    private static void WholeUnitMoves(HierarchySnapshot s, Result r)
    {
        var pivots = s.Groups.SelectMany(Nodes).Concat(s.LooseNodes).GroupBy(n => n.Id).Select(g => g.First()).ToDictionary(n => n.Id,
            n => new Vec2(n.CurrentTop.X + n.PivotOffset.X, n.CurrentTop.Y + n.PivotOffset.Y));
        foreach (var n in s.Groups.SelectMany(Groups).SelectMany(g => g.NonNodes))
            pivots[n.Id] = new Vec2(n.Bounds.X + n.PivotOffset.X, n.Bounds.Y + n.PivotOffset.Y);
        foreach (var move in r.Moves)
        {
            double dx = move.Pivot.X - pivots[move.Id].X, dy = move.Pivot.Y - pivots[move.Id].Y;
            Assert(Math.Abs(dx - Math.Round(dx)) <= 1e-6 && Math.Abs(dy - Math.Round(dy)) <= 1e-6,
                "fractional pivot delta for " + move.Id + ": " + dx + "," + dy);
        }
    }
    private static bool Overlap(Box a, Box b) => a.Right > b.X + 1e-7 && b.Right > a.X + 1e-7 && a.Bottom > b.Y + 1e-7 && b.Bottom > a.Y + 1e-7;
    private static Box Envelope(IEnumerable<Box> source)
    {
        var boxes = source.ToArray(); double x = boxes.Min(b => b.X), y = boxes.Min(b => b.Y);
        return new Box(x, y, boxes.Max(b => b.Right) - x, boxes.Max(b => b.Bottom) - y);
    }
    private static Box InitialBox(HierarchyGroup g)
    {
        var b = Envelope(g.Nodes.Select(n => new Box(n.CurrentTop.X, n.CurrentTop.Y, n.Width, n.Height))
            .Concat(g.NonNodes.Select(n => n.Bounds)).Concat(g.Children.Select(InitialBox)));
        return new Box(b.X - g.Padding.Left, b.Y - g.Padding.Top,
            b.Width + g.Padding.Left + g.Padding.Right, b.Height + g.Padding.Top + g.Padding.Bottom);
    }
    private static Box InitialUnits(HierarchyGroup g)
    {
        var indirect = new HashSet<Guid>(g.Children.SelectMany(Nodes).Select(n => n.Id));
        return Envelope(g.Nodes.Where(n => !indirect.Contains(n.Id)).Concat(g.Children.Where(c => SeeThrough(c)).SelectMany(Nodes))
            .Select(n => new Box(n.CurrentTop.X, n.CurrentTop.Y, n.Width, n.Height))
            .Concat(g.Children.Where(c => !SeeThrough(c)).Select(InitialBox)));
    }
    private static void NotesClear(HierarchySnapshot s, Result r)
    {
        foreach (var g in s.Groups.SelectMany(Groups).Where(g => Nodes(g).Any()))
        {
            var nodes = Nodes(g).ToArray();
            var old = InitialUnits(g);
            foreach (var note in g.NonNodes.Where(n => n.Bounds.Right <= old.X || n.Bounds.Bottom <= old.Y ||
                n.Bounds.Y >= old.Bottom || n.Bounds.X >= old.Right))
            {
                var top = r.Tops[note.Id]; var bounds = new Box(top.X, top.Y, note.Bounds.Width, note.Bounds.Height);
                Assert(nodes.All(n => !Overlap(Placed(n, r), bounds)), "node overlaps outside note " + note.Id + " in " + g.Label +
                    " (nodes " + string.Join(",", Nodes(g).Select(n => n.Label)) + "; old units " + old.X + "," + old.Y + "," + old.Right + "," + old.Bottom +
                    "; old note " + note.Bounds.X + "," + note.Bounds.Y + "; new note " + top.X + "," + top.Y +
                    "; overlaps " + string.Join(",", nodes.Where(n => Overlap(Placed(n, r), bounds)).Select(n => n.Label)) + ")");
            }
        }
    }
    private static void Geometry(HierarchySnapshot s, Result r)
    {
        Box B(Node n) => new Box(r.Tops[n.Id].X, r.Tops[n.Id].Y, n.Width, n.Height);
        void Apart(Box[] boxes) { for (int i = 0; i < boxes.Length; i++) for (int j = i + 1; j < boxes.Length; j++) Assert(!Overlap(boxes[i], boxes[j]), "overlapping sibling boxes"); }
        var nodes = s.Groups.SelectMany(Nodes).Concat(s.LooseNodes).GroupBy(n => n.Id).Select(a => a.First()).ToArray();
        Apart(nodes.Select(B).ToArray());
        foreach (var g in s.Groups.SelectMany(Groups))
        {
            var box = r.GroupBoxes[g.Id];
            foreach (var n in Nodes(g)) { var b = B(n); Assert(b.X >= box.X - 1e-7 && b.Y >= box.Y - 1e-7 && b.Right <= box.Right + 1e-7 && b.Bottom <= box.Bottom + 1e-7, "node outside group"); }
            // A blob child's outline may bulge past its parent; its nodes may not.
            foreach (var child in g.Children.Where(c => c.MemberPadding == null)) { var b = r.GroupBoxes[child.Id]; Assert(b.X >= box.X - 1e-7 && b.Y >= box.Y - 1e-7 && b.Right <= box.Right + 1e-7 && b.Bottom <= box.Bottom + 1e-7, "child box outside parent"); }
            foreach (var n in g.NonNodes) { var t = r.Tops[n.Id]; Assert(t.X >= box.X && t.Y >= box.Y && t.X + n.Bounds.Width <= box.Right && t.Y + n.Bounds.Height <= box.Bottom, "scribble outside group"); }
            var real = g.Children.Where(c => !SeeThrough(c)).ToArray();
            var indirect = new HashSet<Guid>(g.Children.SelectMany(Nodes).Select(n => n.Id));
            Apart(real.Select(c => r.GroupBoxes[c.Id]).Concat(g.Nodes.Where(n => !indirect.Contains(n.Id)).Select(B))
                .Concat(g.Children.Where(c => SeeThrough(c)).SelectMany(Nodes).Select(B)).ToArray());
        }
        Apart(s.Groups.Select(g => SeeThrough(g) ? B(Nodes(g).Single()) : r.GroupBoxes[g.Id]).Concat(s.LooseNodes.Select(B)).ToArray());
    }
    internal static HierarchySnapshot RandomTree(int seed)
    {
        var random = new Random(seed); int id = 0, gid = 10000, mid = 20000;
        // Separate stream, so blob children leave the other seeded trees unchanged.
        var blobs = new Random(seed * 7919 + 1);
        var all = new List<Node>();
        Node Make() {
            var n = N(++id, random.Next(-100, 700) + random.NextDouble(), random.Next(-100, 500) + random.NextDouble(),
                random.Next(30, 160) + random.NextDouble(), random.Next(20, 90) + random.NextDouble());
            n.PivotOffset = new Vec2(random.NextDouble() * 12, random.NextDouble() * 10);
            n.Inputs = Enumerable.Range(0, random.Next(1, 5)).Select(p => new Vec2(-3.25, (p + 1) * n.Height / 5)).ToArray();
            n.Outputs = Enumerable.Range(0, random.Next(1, 4)).Select(p => new Vec2(n.Width + 4.5, (p + 1) * n.Height / 4)).ToArray();
            if (random.Next(4) == 0) n.Kind = NodeKind.Param;
            all.Add(n); return n;
        }
        HierarchyGroup Build(int depth)
        {
            var children = new List<HierarchyGroup>(); var direct = new List<Node>();
            int count = random.Next(1, 5);
            for (int i = 0; i < count; i++) { if (depth > 0 && random.Next(3) == 0) children.Add(Build(depth - 1)); else direct.Add(Make()); }
            foreach (var child in children.Where(_ => blobs.Next(3) == 0))
            {
                // A blob outline bulges well past the content its parent measures.
                child.MemberPadding = new Padding(10, 10, 10, 10);
                child.Padding = new Padding(10 + blobs.Next(20), 30 + blobs.Next(40), 10 + blobs.Next(20), 30 + blobs.Next(40));
            }
            var g = G(++gid, direct.ToArray(), children.ToArray());
            g.Padding = new Padding(8 + random.NextDouble(), 18 + random.NextDouble(), 12 + random.NextDouble(), 14 + random.NextDouble());
            if (random.Next(4) == 0)
            {
                var units = InitialUnits(g);
                int position = random.Next(4);
                double x = position == 0 ? units.X - 60 : position == 2 ? units.Right + 10 : units.X + 5;
                double y = position == 0 ? units.Y - 40 : position == 1 ? units.Bottom + 10 : units.Y + 5;
                g.NonNodes = new[] { new NonNodeMember { Id = Id(++mid), Label = "Scribble", Bounds = new Box(x, y, 50, 30), PivotOffset = new Vec2(0, 0) } };
            }
            return g;
        }
        int depth = seed % 4;
        var roots = Enumerable.Range(0, random.Next(1, 4)).Select(_ => Build(depth)).ToArray();
        var loose = Enumerable.Range(0, random.Next(3)).Select(_ => Make()).ToArray();
        var edges = new List<Edge>();
        for (int i = 0; i < all.Count; i++) for (int j = i + 1; j < all.Count; j++) if (j == i + 1 && seed % 3 == 0 || random.Next(8) == 0)
                edges.Add(E(all[i], all[j], random.Next(all[j].Inputs.Length), random.Next(all[i].Outputs.Length)));
        return new HierarchySnapshot { Groups = roots, LooseNodes = loose, Edges = edges,
            Inbound = all.Where(_ => random.Next(5) == 0).Select(n => new ExternalInbound { Node = n.Id, Port = random.Next(n.Inputs.Length), SourceGripY = random.Next(-200, 800) }).ToArray(),
            Outbound = all.Where(_ => random.Next(5) == 0).Select(n => new ExternalOutbound { Node = n.Id, Port = random.Next(n.Outputs.Length), TargetGripY = random.Next(-200, 800) }).ToArray() };
    }
}
