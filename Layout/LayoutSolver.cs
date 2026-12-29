using System;
using System.Collections.Generic;

namespace HopperFormat.Layout
{
    public static class LayoutSolver
    {
        public static Result Solve(Snapshot snapshot)
        {
            try { return SolveCore(snapshot); }
            catch (ColumnWindows.WindowLimitException)
            {
                return new Result { FailureKind = FailureKind.WireLimit, Diagnostic = "Too many external wire constraints. Format a smaller selection." };
            }
        }

        private static Result SolveCore(Snapshot snapshot)
        {
            Graph original;
            string diagnostic;
            if (!Graph.TryCreate(snapshot, out original, out diagnostic, out var failure))
                return new Result { FailureKind = failure, Diagnostic = diagnostic };
            var anchor = MinTop(original.Nodes);
            var result = new Result { Success = true, Anchor = anchor };
            var log = new List<string>();
            var graph = original;
            bool windows = original.HasOutsideX;
            Dictionary<Guid, Vec2> tops = new Dictionary<Guid, Vec2>(original.Nodes.Length);
            var matched = FixedPoint.TryMatch(graph, anchor, out var fixedRanks, out var islands, out var ranks, out bool windowsPrepared);
            var originalIslands = islands;
            result.IslandCount = originalIslands.Count;
            var roundAnchor = anchor;
            for (int round = 1; round <= 3; round++)
            {
                if (round == 1 && matched)
                {
                    for (int i = 0; i < graph.Nodes.Length; i++)
                    {
                        var n = graph.Nodes[i];
                        tops[n.Id] = n.CurrentTop;
                    }
                    result.Ranks = fixedRanks;
                    result.Rounds = round;
                    int crossings = 0;
                    if (graph.Edges.Length > 0)
                        for (int idx = 0; idx < islands.Count; idx++)
                            crossings += new Ordering(graph, islands[idx], fixedRanks, false).Before;
                    result.CrossingsBefore = result.CrossingsAfter = crossings;
                    log.Add("Round " + round + ": crossings " + result.CrossingsBefore + " -> " +
                        result.CrossingsAfter + "; rounded column layout is a fixed point.");
                    break;
                }
                tops = new Dictionary<Guid, Vec2>(graph.Nodes.Length);
                if (!windowsPrepared)
                    ColumnWindows.Prepare(graph, islands, ranks, roundAnchor.X);
                int before = 0, after = 0;
                if (graph.Edges.Length == 0)
                {
                    double y = roundAnchor.Y;
                    double x = ColumnWindows.Place(graph, new[] { graph.Nodes }, roundAnchor.X, true).Left[0];
                    for (int i = 0; i < graph.Nodes.Length; i++)
                    {
                        var node = graph.Nodes[i];
                        tops[node.Id] = new Vec2(x, y);
                        y += node.Height + Placement.UnconnectedGap(graph, i);
                    }
                }
                else
                {
                    double nextY = roundAnchor.Y;
                    bool firstIsland = true;
                    for (int idx = 0; idx < islands.Count; idx++)
                    {
                        var island = islands[idx];
                        var ordering = new Ordering(graph, island, ranks);
                        bool islandWindows = ColumnWindows.HasOutsideX(graph, island);
                        // Feedback needed by a different island must not rephase
                        // this island's packed X. Keep its original anchor while
                        // settling Y; the next public solve recognizes the output.
                        // Keep the legacy feedback phase for a single island.
                        double islandX;
                        if (islandWindows || islands.Count == 1)
                            islandX = ColumnWindows.OldLeft(island);
                        else
                        {
                            islandX = double.PositiveInfinity;
                            for (int i = 0; i < island.Count; i++)
                            {
                                double ox = original.ById[island[i].Id].CurrentTop.X;
                                if (ox < islandX) islandX = ox;
                            }
                        }
                        var placed = Placement.Place(graph, ordering, ranks, islandX);
                        if (placed == null)
                            return new Result { Success = false, Diagnostic = "Layout compaction failed: constraint cycle." };
                        before += ordering.Before;
                        after += ordering.After;
                        // Keep the first island's raw anchor; later islands clear
                        // the previous envelope from their own tag tops.
                        double minY = double.PositiveInfinity;
                        double minX = double.PositiveInfinity;
                        for (int i = 0; i < island.Count; i++)
                        {
                            var node = island[i];
                            var p = placed[node.Id];
                            double py = p.Y - (firstIsland ? 0 : node.Reserve.Top);
                            if (py < minY) minY = py;
                            if (p.X < minX) minX = p.X;
                        }
                        double shiftX = islandWindows ? 0 : islandX - minX;
                        double maxBottom = double.NegativeInfinity;
                        for (int i = 0; i < island.Count; i++)
                        {
                            var node = island[i];
                            var p = placed[node.Id];
                            var top = new Vec2(p.X + shiftX, p.Y + nextY - minY);
                            tops[node.Id] = top;
                            double b = top.Y + node.Height + node.Reserve.Bottom;
                            if (b > maxBottom) maxBottom = b;
                        }
                        var nextIsland = idx + 1 < islands.Count ? islands[idx + 1] : null;
                        nextY = maxBottom + Placement.IslandGap(graph, island, nextIsland);
                        firstIsland = false;
                    }
                }
                if (tops.Count > 0)
                {
                    double minTopX = double.PositiveInfinity, minTopY = double.PositiveInfinity;
                    var nodes = graph.Nodes;
                    for (int i = 0; i < nodes.Length; i++)
                    {
                        var t = tops[nodes[i].Id];
                        if (t.X < minTopX) minTopX = t.X;
                        if (t.Y < minTopY) minTopY = t.Y;
                    }
                    double dx = graph.Edges.Length == 0 && !windows ? roundAnchor.X - minTopX : 0;
                    double dy = roundAnchor.Y - minTopY;
                    for (int i = 0; i < nodes.Length; i++)
                    {
                        var node = nodes[i];
                        var top = tops[node.Id];
                        tops[node.Id] = new Vec2(Round(top.X + dx + node.PivotOffset.X) - node.PivotOffset.X,
                            Round(top.Y + dy + node.PivotOffset.Y) - node.PivotOffset.Y);
                    }
                }
                result.Rounds = round;
                result.Ranks = ranks;
                if (round == 1) result.CrossingsBefore = before;
                result.CrossingsAfter = after;
                log.Add("Round " + round + ": crossings " + before + " -> " + after + ".");
                bool unchanged = true;
                for (int i = 0; i < graph.Nodes.Length; i++)
                {
                    var n = graph.Nodes[i];
                    if (!Same(n.CurrentTop, tops[n.Id])) { unchanged = false; break; }
                }
                if (unchanged) break;
                if (!Graph.TryWithTops(original, tops, out graph, out diagnostic))
                    return new Result { Success = false, Diagnostic = "Rounded layout is invalid: " + diagnostic };
                // Rounding may move the union by a fraction of a unit. A feedback
                // snapshot must use its own union, just as the next public Solve does.
                var placedAnchor = graph.Nodes.Length == 0 ? anchor : MinTop(graph.Nodes);
                if (FixedPoint.TryMatch(graph, placedAnchor, out fixedRanks, out islands, out ranks, out windowsPrepared))
                {
                    result.Ranks = fixedRanks;
                    log.Add("Verified rounded fixed point.");
                    break;
                }
                roundAnchor = placedAnchor;
                if (round == 3)
                {
                    result.Unstable = true;
                    log.Add("Unstable: layout did not settle within three rounds.");
                    result.Notices = new[] { log[log.Count - 1] };
                    break;
                }
            }
            if (tops.Count > 0)
            {
                // Correct accumulated rounding drift against the original envelope.
                // Integral translations preserve integral pivots and fixed points.
                double minTopX = double.PositiveInfinity, minTopY = double.PositiveInfinity;
                foreach (var t in tops.Values)
                {
                    if (t.X < minTopX) minTopX = t.X;
                    if (t.Y < minTopY) minTopY = t.Y;
                }
                double dx = graph.Edges.Length == 0 && !windows ? Round(anchor.X - minTopX) : 0;
                double dy = Round(anchor.Y - minTopY);
                if (original.Edges.Length > 0)
                {
                    for (int idx = 0; idx < originalIslands.Count; idx++)
                    {
                        var island = originalIslands[idx];
                        if (ColumnWindows.HasOutsideX(original, island)) continue;
                        double minIslandX = double.PositiveInfinity;
                        for (int i = 0; i < island.Count; i++)
                        {
                            double x = tops[island[i].Id].X;
                            if (x < minIslandX) minIslandX = x;
                        }
                        double islandDx = Round(ColumnWindows.OldLeft(island) - minIslandX);
                        if (islandDx != 0)
                            for (int i = 0; i < island.Count; i++)
                            {
                                var id = island[i].Id;
                                var t = tops[id];
                                tops[id] = new Vec2(t.X + islandDx, t.Y);
                            }
                    }
                }
                if (dx != 0 || dy != 0)
                {
                    var origNodes = original.Nodes;
                    for (int i = 0; i < origNodes.Length; i++)
                    {
                        var id = origNodes[i].Id;
                        var t = tops[id];
                        tops[id] = new Vec2(t.X + dx, t.Y + dy);
                    }
                }
            }
            result.Tops = new SortedDictionary<Guid, Vec2>(tops);
            var moves = new List<Move>();
            var origSorted = new Node[original.Nodes.Length];
            Array.Copy(original.Nodes, origSorted, original.Nodes.Length);
            Array.Sort(origSorted, (a, b) => a.Id.CompareTo(b.Id));
            for (int i = 0; i < origSorted.Length; i++)
            {
                var n = origSorted[i];
                var top = tops[n.Id];
                double newPx = Round(top.X + n.PivotOffset.X);
                double newPy = Round(top.Y + n.PivotOffset.Y);
                if (Round(n.CurrentTop.X + n.PivotOffset.X) != newPx ||
                    Round(n.CurrentTop.Y + n.PivotOffset.Y) != newPy)
                    moves.Add(new Move { Id = n.Id, Pivot = new Vec2(newPx, newPy) });
            }
            result.Moves = moves.ToArray();
            result.Log = log.ToArray();
            return result;
        }

        private static Vec2 MinTop(Node[] nodes)
        {
            if (nodes.Length == 0) return new Vec2(0, 0);
            double minX = nodes[0].CurrentTop.X, minY = nodes[0].CurrentTop.Y;
            for (int i = 1; i < nodes.Length; i++)
            {
                var t = nodes[i].CurrentTop;
                if (t.X < minX) minX = t.X;
                if (t.Y < minY) minY = t.Y;
            }
            return new Vec2(minX, minY);
        }

        // Translation-invariant tie breaking, including negative canvas coordinates.
        internal static double Round(double value) { return Math.Floor(value + 0.5); }

        private static bool Same(Vec2 a, Vec2 b) { return Math.Abs(a.X - b.X) < 1e-8 && Math.Abs(a.Y - b.Y) < 1e-8; }
    }
}

