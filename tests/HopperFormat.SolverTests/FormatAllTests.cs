using System;
using System.Collections.Generic;
using System.Linq;
using HopperFormat.Layout;

internal static class FormatAllTests
{
    private static Guid Id(int i) => new Guid(i, 0, 0, new byte[8]);
    private static void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }
    private static string Coordinates(Result r) => string.Join("; ", r.GroupBoxes.Select(p => $"{p.Key.ToString().Substring(0, 8)}=({p.Value.X},{p.Value.Y}) {p.Value.Width}x{p.Value.Height}"));
    private static bool Whole(double value) => Math.Abs(value - Math.Round(value)) <= 1e-6;
    private static void Clearance(Result result, FormatAllSnapshot snapshot, string context)
    {
        var gaps = snapshot.Options;
        foreach (var p in result.GroupBoxes) foreach (var other in result.GroupBoxes.Where(q => q.Key != p.Key).Select(q => q.Value).Concat(snapshot.Obstacles)) {
            var b = p.Value;
            Assert(b.Right <= other.X - gaps.GroupGapX + 1e-7 || other.Right <= b.X - gaps.GroupGapX + 1e-7 || b.Bottom <= other.Y - gaps.GroupGapY + 1e-7 || other.Bottom <= b.Y - gaps.GroupGapY + 1e-7,
                context + " clearance against (" + other.X + "," + other.Y + "): " + Coordinates(result));
        }
    }
    private static IEnumerable<HierarchyGroup> Groups(HierarchyGroup g) => new[] { g }.Concat(g.Children.SelectMany(Groups));
    private static void WholeMoves(FormatAllSnapshot snapshot, Result result, string context)
    {
        var groups = snapshot.Targets.SelectMany(t => t.Hierarchy.Groups.SelectMany(Groups)).ToArray();
        var pivots = groups.SelectMany(g => g.Nodes).Select(n => (n.Id, Pivot: new Vec2(n.CurrentTop.X + n.PivotOffset.X,n.CurrentTop.Y + n.PivotOffset.Y)))
            .Concat(groups.SelectMany(g => g.NonNodes).Select(n => (n.Id, Pivot: new Vec2(n.Bounds.X + n.PivotOffset.X,n.Bounds.Y + n.PivotOffset.Y))))
            .GroupBy(p => p.Id).ToDictionary(g => g.Key,g => g.First().Pivot);
        foreach (var top in result.Tops) {
            var member = groups.SelectMany(g => g.Nodes).FirstOrDefault(n => n.Id == top.Key);
            var note = member == null ? groups.SelectMany(g => g.NonNodes).First(n => n.Id == top.Key) : null;
            var offset = member == null ? note.PivotOffset : member.PivotOffset;
            Assert(Whole(top.Value.X + offset.X - pivots[top.Key].X) && Whole(top.Value.Y + offset.Y - pivots[top.Key].Y),context + " fractional descendant delta");
        }
        foreach (var move in result.Moves) Assert(Whole(move.Pivot.X - pivots[move.Id].X) && Whole(move.Pivot.Y - pivots[move.Id].Y),
            context + " fractional pivot delta: " + move.Id + " (" + (move.Pivot.X - pivots[move.Id].X) + "," + (move.Pivot.Y - pivots[move.Id].Y) + ")");
    }
    internal static int Run()
    {
        int failures = 0;
        void Check(string name, Action test) { try { test(); Console.WriteLine("PASS " + name); } catch (Exception e) { failures++; Console.WriteLine("FAIL " + name + ": " + e.Message); } }
        Check("Group tidy keeps its snap ranges and respects larger requested gaps", () => {
            void Pair(double x, double y, double expectedX, double expectedY, Options options) {
                var boxes = new Dictionary<Guid, Box> {
                    [Id(1)] = new Box(0, 0, 100, 200), [Id(2)] = new Box(x, y, 100, 200)
                };
                var r = GroupTidy.Solve(boxes, Array.Empty<Box>(), options);
                var b = r.GroupBoxes[Id(2)];
                Assert(r.Success && !r.Unstable && b.X == expectedX && b.Y == expectedY, "unexpected snap " + Coordinates(r));
                var again = GroupTidy.Solve(r.GroupBoxes, Array.Empty<Box>(), options);
                Assert(again.Success && !again.Unstable && Coordinates(again) == Coordinates(r), "second tidy changed positions");
            }
            var defaults = new Options();
            Pair(25, 270, 0, 200 + defaults.GroupGapY, defaults);
            Pair(190, 40, 100 + defaults.GroupGapX, 0, defaults);
            Pair(26, 280, 26, 280, defaults);
            Pair(200, 0, 200, 0, defaults);
            var large = new Options { GroupGapX = 140, GroupGapY = 120 };
            Pair(210, 0, 240, 0, large);
            Pair(0, 290, 0, 320, large);
        });
        Check("Shared label tags clear obstacles and protect fixed labels", () => {
            var node = TestNode(10, 10, 10);
            FormatAllTarget Label(int id) => new FormatAllTarget { Id = Id(id), Bounds = new Box(0,0,100,60),
                Hierarchy = new HierarchySnapshot { Groups = new[] { new HierarchyGroup { Id = Id(id), Nodes = new[] { node },
                    Padding = new Padding(10,10,10,10) } } } };
            var owner = Label(1); var label = Label(2);
            var tag = new Vec2(500,30);
            var obstacle = new Box(180,-20,80,30);
            var s = new FormatAllSnapshot { Targets = new[] { owner, label }, Obstacles = new[] { obstacle },
                GroupTags = new Dictionary<Guid, Vec2> { [label.Id] = tag } };
            var r = FormatAllSolver.Solve(s);
            Assert(r.Formatted == 2 && GroupFootprint.IncludeTag(r.Layout.GroupBoxes[label.Id], tag).Y >= obstacle.Bottom + s.Options.GroupGapY,
                "shared tag overlaps obstacle");
            Assert(FormatAllSolver.Solve(Reapply(s,r.Layout)).Layout.Moves.Count == 0, "shared tag moved again");
            label.Fixed = true;
            var other = new HierarchyGroup { Id = Id(3), Nodes = new[] { TestNode(11,180,-20) } };
            s.Targets = new[] { owner, label, new FormatAllTarget { Id = other.Id, Bounds = obstacle,
                Hierarchy = new HierarchySnapshot { Groups = new[] { other } } } };
            s.Obstacles = Array.Empty<Box>();
            r = FormatAllSolver.Solve(s);
            Assert(r.Skipped == 2 && r.Layout.GroupBoxes[other.Id].Y >= label.Bounds.Bottom + s.Options.GroupGapY, "fixed label did not protect its tag");
        });
        Check("Shared note owners stay fixed even when the note is on an alias", () => {
            var a = TestNode(10, 0, 0); var b = TestNode(11, 240, 0);
            var note = new NonNodeMember { Id = Id(12), Bounds = new Box(120,0,50,20) };
            FormatAllTarget Target(int id, Node n, params NonNodeMember[] notes) => new FormatAllTarget {
                Id = Id(id), Bounds = new Box(n.CurrentTop.X,0,80,40),
                Hierarchy = new HierarchySnapshot { Groups = new[] { new HierarchyGroup { Id = Id(id), Nodes = new[] { n }, NonNodes = notes } } } };
            var r = FormatAllSolver.Solve(new FormatAllSnapshot { Targets = new[] { Target(1,a), Target(2,a,note), Target(3,b,note) } });
            Assert(!r.Layout.Success && r.Skipped == 3 && r.Layout.Moves.Count == 0, "shared note drifted");
        });
        Check("Random format-all recovery: 300 seeds, nested cycles, empty groups, label overlaps and fixed obstacles", () => {
            for (int seed = 0; seed < 300; seed++) {
                var random = new Random(seed);
                var targets = Enumerable.Range(1,3).Select(i => {
                    var a = TestNode(100 + i*10,random.Next(500),random.Next(500));
                    var b = TestNode(101 + i*10,random.Next(500),random.Next(500));
                    var c = TestNode(102 + i*10,random.Next(500),random.Next(500));
                    var root = new HierarchyGroup { Id = Id(i), Label = "Root" + i, Nodes = new[] { b },
                        Children = new[] { new HierarchyGroup { Id = Id(200+i), Label = "Child" + i, Nodes = new[] { a,c } },
                            new HierarchyGroup { Id = Id(300+i), Nodes = new[] { a } }, new HierarchyGroup { Id = Id(400+i) } } };
                    return new FormatAllTarget { Id = root.Id, Hierarchy = new HierarchySnapshot { Groups = new[] { root },
                        Edges = new[] { new Edge { From = a.Id,To = b.Id },new Edge { From = b.Id,To = c.Id } } } };
                }).ToArray();
                var obstacles = new[] { new Box(random.Next(500),random.Next(500),100,80) };
                var s = new FormatAllSnapshot { Targets = targets, Obstacles = obstacles };
                var r = FormatAllSolver.Solve(s);
                Assert(r.Layout.Success && !r.Layout.Unstable && r.Skipped == 0 && r.Layout.Log.Count(l => l.Contains("its wires leave and re-enter it")) == 3,"seed " + seed + " recovery failed");
                WholeMoves(s,r.Layout,"recovery " + seed);
                Clearance(new Result { GroupBoxes = targets.ToDictionary(t => t.Id,t => r.Layout.GroupBoxes[t.Id]) },s,"recovery " + seed);
                var again = FormatAllSolver.Solve(Reapply(s,r.Layout));
                Assert(again.Layout.Success && !again.Layout.Unstable && again.Layout.Moves.Count == 0,"seed " + seed + " recovery not fixed");
                var shuffle = FormatAllSolver.Solve(new FormatAllSnapshot { Targets = targets.Reverse().ToArray(), Obstacles = obstacles });
                Assert(Coordinates(r.Layout) == Coordinates(shuffle.Layout) && r.Layout.Log.SequenceEqual(shuffle.Layout.Log),"seed " + seed + " recovery shuffle");
            }
        });
        Check("Random format-all composition: 1000 seeds, fractional hierarchy geometry, whole moves, clearance, shuffle and reapply", () => {
            for (int seed = 0; seed < 1000; seed++) {
                var random = new Random(seed); int id = 100;
                Node Make(double x, double y) { var n = new Node { Id = Id(++id), Label = "N" + id,
                    CurrentTop = new Vec2(x,y), Width = random.Next(30,150) + random.NextDouble(), Height = random.Next(20,90) + random.NextDouble(),
                    PivotOffset = new Vec2(random.NextDouble()*10,random.NextDouble()*10),
                    Inputs = new[] { new Vec2(0,10) }, Outputs = new[] { new Vec2(40,10) } };
                    // Fractional bounds and offsets, with whole host pivots.
                    n.CurrentTop = new Vec2(Math.Round(x) - n.PivotOffset.X,Math.Round(y) - n.PivotOffset.Y); return n; }
                var targets = Enumerable.Range(1,random.Next(2,8)).Select(i => {
                    var a = Make(random.Next(1000),random.Next(800)); var b = Make(a.CurrentTop.X + random.Next(100),a.CurrentTop.Y + random.Next(100));
                    var root = new HierarchyGroup { Id = Id(i), Label = "G" + i, Nodes = new[] { a,b },
                        Padding = new Padding(10 + random.NextDouble(),20 + random.NextDouble(),12 + random.NextDouble(),14 + random.NextDouble()) };
                    return new FormatAllTarget { Id = root.Id, Label = root.Label, Bounds = new Box(a.CurrentTop.X,a.CurrentTop.Y,200,150),
                        Hierarchy = new HierarchySnapshot { Groups = new[] { root }, Edges = new[] { new Edge { From = a.Id,To = b.Id } } } };
                }).ToArray();
                var obstacles = Enumerable.Range(0,random.Next(4)).Select(_ => new Box(random.Next(1000),random.Next(800),random.Next(40,180),random.Next(30,100))).ToArray();
                var snapshot = new FormatAllSnapshot { Targets = targets, Obstacles = obstacles };
                var r = FormatAllSolver.Solve(snapshot);
                Assert(r.Layout.Success && !r.Layout.Unstable && r.Skipped == 0, "seed " + seed + " refused: " + Coordinates(r.Layout) + " " + string.Join(";", r.Layout.Log));
                WholeMoves(snapshot,r.Layout,"seed " + seed);
                Clearance(r.Layout,snapshot,"seed " + seed);
                var shuffled = FormatAllSolver.Solve(new FormatAllSnapshot { Obstacles = obstacles.Reverse().ToArray(),
                    Targets = targets.Reverse().Select(t => new FormatAllTarget { Id = t.Id, Label = t.Label, Bounds = t.Bounds,
                        Hierarchy = new HierarchySnapshot { Groups = t.Hierarchy.Groups.Select(g => new HierarchyGroup { Id = g.Id, Label = g.Label,
                            Padding = g.Padding, Nodes = g.Nodes.Reverse().ToArray() }).ToArray(), Edges = t.Hierarchy.Edges.Reverse().ToArray() } }).ToArray() });
                Assert(Coordinates(r.Layout) == Coordinates(shuffled.Layout) && r.Layout.Moves.Select(m => (m.Id,m.Pivot.X,m.Pivot.Y))
                    .SequenceEqual(shuffled.Layout.Moves.Select(m => (m.Id,m.Pivot.X,m.Pivot.Y))), "seed " + seed + " composition shuffle");
                var next = new FormatAllSnapshot { Obstacles = obstacles, Targets = targets.Select(t => new FormatAllTarget {
                    Id = t.Id, Label = t.Label, Bounds = r.Layout.GroupBoxes[t.Id], Hierarchy = Applied(t.Hierarchy,r.Layout) }).ToArray() };
                var again = FormatAllSolver.Solve(next);
                Assert(again.Layout.Success && !again.Layout.Unstable && again.Layout.Moves.Count == 0,
                    "seed " + seed + " composition not fixed: " + Coordinates(r.Layout) + " -> " + Coordinates(again.Layout));
            }
        });
        return failures;
    }

    private static Node TestNode(int id, double x, double y) => new Node { Id = Id(id), CurrentTop = new Vec2(x,y), Width = 80,Height = 40,
        Inputs = new[] { new Vec2(0,10) }, Outputs = new[] { new Vec2(80,10) } };
    private static FormatAllSnapshot Reapply(FormatAllSnapshot s, Result r) => new FormatAllSnapshot { Options = s.Options, Obstacles = s.Obstacles, GroupTags = s.GroupTags,
        Targets = s.Targets.Select(t => new FormatAllTarget { Id = t.Id, Label = t.Label, Bounds = r.GroupBoxes[t.Id], Fixed = t.Fixed,
            SkipReason = t.SkipReason, Hierarchy = Applied(t.Hierarchy,r) }).ToArray() };

    private static HierarchySnapshot Applied(HierarchySnapshot s, Result r)
    {
        HierarchyGroup Group(HierarchyGroup g) => new HierarchyGroup { Id = g.Id, Label = g.Label, Padding = g.Padding, MemberPadding = g.MemberPadding, Locked = g.Locked, TagSize = g.TagSize,
            Nodes = g.Nodes.Select(n => new Node { Id = n.Id, Label = n.Label, CurrentTop = r.Tops[n.Id], PivotOffset = n.PivotOffset,
                Kind = n.Kind, Widget = n.Widget, Width = n.Width, Height = n.Height, Inputs = n.Inputs, Outputs = n.Outputs }).ToArray(),
            NonNodes = g.NonNodes.Select(n => new NonNodeMember { Id = n.Id, Label = n.Label, PivotOffset = n.PivotOffset,
                Bounds = new Box(r.Tops[n.Id].X,r.Tops[n.Id].Y,n.Bounds.Width,n.Bounds.Height) }).ToArray(), Children = g.Children.Select(Group).ToArray() };
        return new HierarchySnapshot { Groups = s.Groups.Select(Group).ToArray(), Edges = s.Edges, Inbound = s.Inbound, Outbound = s.Outbound, Options = s.Options };
    }
}
