using System;
using System.Collections.Generic;
using System.Linq;

namespace HopperFormat.Layout
{
    internal static class FixedPoint
    {
        internal static bool TryMatch(Graph graph, Vec2 anchor, out Dictionary<Guid, int> ranks)
        {
            return TryMatch(graph, anchor, out ranks, out _, out _, out _);
        }

        internal static bool TryMatch(Graph graph, Vec2 anchor, out Dictionary<Guid, int> ranks,
            out List<List<Node>> islands, out Dictionary<Guid, int> assignedRanks)
        {
            return TryMatch(graph, anchor, out ranks, out islands, out assignedRanks, out _);
        }

        internal static bool TryMatch(Graph graph, Vec2 anchor, out Dictionary<Guid, int> ranks,
            out List<List<Node>> islands, out Dictionary<Guid, int> assignedRanks, out bool windowsPrepared)
        {
            windowsPrepared = false;
            islands = Ranking.Assign(graph, out assignedRanks, out bool hasOrphans);
            ranks = assignedRanks;
            if (!HasIntegralPivots(graph)) return false;
            if (Matches(graph, islands, ranks, anchor, out bool prepared1))
            {
                windowsPrepared = prepared1;
                return true;
            }
            windowsPrepared = prepared1;
            if (!hasOrphans) return false;
            var recoveredIslands = Ranking.Assign(graph, out ranks, out _, true);
            bool ranksChanged = false;
            for (int i = 0; i < graph.Nodes.Length; i++)
            {
                var id = graph.Nodes[i].Id;
                if (ranks[id] != assignedRanks[id]) { ranksChanged = true; break; }
            }
            if (!ranksChanged) return false;
            if (Matches(graph, recoveredIslands, ranks, anchor, out bool prepared2))
                return true;
            if (prepared2) windowsPrepared = false;
            return false;
        }

        private static bool HasIntegralPivots(Graph graph)
        {
            var nodes = graph.Nodes;
            for (int i = 0; i < nodes.Length; i++)
            {
                var n = nodes[i];
                if (Math.Abs(n.CurrentTop.X + n.PivotOffset.X - LayoutSolver.Round(n.CurrentTop.X + n.PivotOffset.X)) > 1e-8 ||
                    Math.Abs(n.CurrentTop.Y + n.PivotOffset.Y - LayoutSolver.Round(n.CurrentTop.Y + n.PivotOffset.Y)) > 1e-8)
                    return false;
            }
            return true;
        }

        // Recover only visible rigid structure. Bent long wires leave no virtual
        // positions to reconstruct, and accidental level wires can join several
        // alignment chains into one group. No alignment priorities are replayed.
        internal static bool Matches(Graph graph, List<List<Node>> islands,
            Dictionary<Guid, int> ranks, Vec2 anchor)
            => Matches(graph, islands, ranks, anchor, out _);

        private static bool Matches(Graph graph, List<List<Node>> islands,
            Dictionary<Guid, int> ranks, Vec2 anchor, out bool windowsPrepared)
        {
            windowsPrepared = false;
            if (!HasIntegralPivots(graph)) return false;
            int nodeCount = graph.Nodes.Length;
            var nodes = graph.Nodes;
            double lowY = -0.5, highY = 0.5;

            if (graph.Edges.Length == 0)
            {
                double y = anchor.Y;
                for (int i = 0; i < nodeCount; i++)
                {
                    var node = nodes[i];
                    double dy = node.CurrentTop.Y - y;
                    if (dy - 0.5 > lowY) lowY = dy - 0.5;
                    if (dy + 0.5 < highY) highY = dy + 0.5;
                    if (lowY >= highY - 1e-8) return false;
                    y += node.Height + Placement.UnconnectedGap(graph, i);
                }

                ColumnWindows.Prepare(graph, islands, ranks, anchor.X);
                windowsPrepared = true;
                double x = ColumnWindows.Place(graph, new[] { nodes }, anchor.X, true).Left[0];
                double lowX = -0.5, highX = 0.5;
                var windowTops = graph.WindowTops;
                for (int i = 0; i < nodeCount; i++)
                {
                    var node = nodes[i];
                    if (windowTops != null && windowTops.ContainsKey(node.Id) &&
                        LayoutSolver.Round(x + node.PivotOffset.X) !=
                        LayoutSolver.Round(node.CurrentTop.X + node.PivotOffset.X)) return false;
                    double dx = node.CurrentTop.X - x;
                    if (dx - 0.5 > lowX) lowX = dx - 0.5;
                    if (dx + 0.5 < highX) highX = dx + 0.5;
                    if (lowX >= highX - 1e-8) return false;
                }
                return true;
            }

            // First reconstruct and verify Y across all islands before computing expensive column windows.
            var islandRealCols = new Node[islands.Count][][];
            double curY = anchor.Y;
            double? previousBottom = null;
            List<Node> previous = null;
            for (int idx = 0; idx < islands.Count; idx++)
            {
                var island = islands[idx];
                double currentMin = double.PositiveInfinity;
                for (int i = 0; i < island.Count; i++)
                {
                    double v = island[i].CurrentTop.Y - island[i].Reserve.Top;
                    if (v < currentMin) currentMin = v;
                }
                // Island envelopes also contain independently rounded bounds.
                // Recover near-tight island contacts without accumulating their
                // rounding errors across every island in the selection.
                if (previousBottom.HasValue &&
                    Math.Abs(currentMin - previousBottom.Value - Placement.IslandGap(graph, previous, island)) < 1)
                    curY = currentMin;

                if (!ReconstructY(graph, island, ranks, out var realCols, out var itemById)) return false;
                islandRealCols[idx] = realCols;

                double minY = double.PositiveInfinity;
                bool hasPrev = previousBottom.HasValue;
                for (int i = 0; i < island.Count; i++)
                {
                    var n = island[i];
                    var item = itemById[n.Id];
                    double py = item.Block.Top + item.Offset - (hasPrev ? n.Reserve.Top : 0);
                    if (py < minY) minY = py;
                }
                double maxRawBottom = double.NegativeInfinity;
                double maxCurBottom = double.NegativeInfinity;
                for (int i = 0; i < island.Count; i++)
                {
                    var n = island[i];
                    var item = itemById[n.Id];
                    double rawY = item.Block.Top + item.Offset + curY - minY;
                    double dy = n.CurrentTop.Y - rawY;
                    if (dy - 0.5 > lowY) lowY = dy - 0.5;
                    if (dy + 0.5 < highY) highY = dy + 0.5;
                    if (lowY >= highY - 1e-8) return false;
                    double rb = rawY + n.Height + n.Reserve.Bottom;
                    if (rb > maxRawBottom) maxRawBottom = rb;
                    double cb = n.CurrentTop.Y + n.Height + n.Reserve.Bottom;
                    if (cb > maxCurBottom) maxCurBottom = cb;
                }
                var nextIsland = idx + 1 < islands.Count ? islands[idx + 1] : null;
                curY = maxRawBottom + Placement.IslandGap(graph, island, nextIsland);
                previous = island;
                previousBottom = maxCurBottom;
            }

            // Y matched: now compute column windows and verify X.
            ColumnWindows.Prepare(graph, islands, ranks, anchor.X);
            windowsPrepared = true;
            var wt = graph.WindowTops;
            for (int idx = 0; idx < islands.Count; idx++)
            {
                var island = islands[idx];
                double islandX = ColumnWindows.OldLeft(island);
                bool islandWindows = ColumnWindows.HasOutsideX(graph, island);
                var realCols = islandRealCols[idx];
                var geometry = ColumnWindows.Place(graph, realCols, islandX);
                double shiftX = 0;
                if (!islandWindows)
                {
                    double minX = double.PositiveInfinity;
                    for (int c = 0; c < realCols.Length; c++)
                    {
                        var col = realCols[c];
                        double leftC = geometry.Left[c];
                        for (int i = 0; i < col.Length; i++)
                        {
                            double x = leftC + geometry.Indent[col[i].Id];
                            if (x < minX) minX = x;
                        }
                    }
                    shiftX = islandX - minX;
                }
                double lowX = -0.5, highX = 0.5;
                for (int c = 0; c < realCols.Length; c++)
                {
                    var col = realCols[c];
                    double leftC = geometry.Left[c];
                    for (int i = 0; i < col.Length; i++)
                    {
                        var node = col[i];
                        double expectedX = leftC + geometry.Indent[node.Id] + shiftX;
                        // Outside X fixes the canvas frame: an inferred horizontal
                        // rounding translation could cross a wire's exact threshold.
                        if (wt != null && wt.ContainsKey(node.Id) &&
                            LayoutSolver.Round(expectedX + node.PivotOffset.X) !=
                            LayoutSolver.Round(node.CurrentTop.X + node.PivotOffset.X)) return false;
                        double dx = node.CurrentTop.X - expectedX;
                        if (dx - 0.5 > lowX) lowX = dx - 0.5;
                        if (dx + 0.5 < highX) highX = dx + 0.5;
                        if (lowX >= highX - 1e-8) return false;
                    }
                }
            }
            return true;
        }

        private static bool IsVisibleLane(Graph graph, Edge edge, int fromRank, int toRank, List<OrderItem>[] realColumns)
        {
            var from = graph.ById[edge.From];
            var to = graph.ById[edge.To];
            if (from.Kind == NodeKind.Group || to.Kind == NodeKind.Group) return false;
            double y = from.CurrentTop.Y + from.Outputs[edge.FromPort].Y;
            if (Math.Abs(y - to.CurrentTop.Y - to.Inputs[edge.ToPort].Y) > 1) return false;
            double gapY = graph.Options.GapY;
            for (int c = fromRank + 1; c < toRank; c++)
            {
                var col = realColumns[c];
                for (int i = 0; i < col.Count; i++)
                {
                    var n = col[i].Node;
                    if (y > n.CurrentTop.Y - n.Reserve.Top - gapY + 1 + 1e-8 &&
                        y < n.CurrentTop.Y + n.Height + n.Reserve.Bottom + gapY - 1 - 1e-8)
                        return false;
                }
            }
            return true;
        }

        private static bool ReconstructY(Graph graph, List<Node> members,
            Dictionary<Guid, int> ranks, out Node[][] realCols, out Dictionary<Guid, OrderItem> items)
        {
            realCols = null;
            int maxRank = 0;
            for (int i = 0; i < members.Count; i++)
            {
                int r = ranks[members[i].Id];
                if (r > maxRank) maxRank = r;
            }
            int colCount = maxRank + 1;
            var columns = new List<OrderItem>[colCount];
            var realOnly = new List<OrderItem>[colCount];
            for (int c = 0; c < colCount; c++)
            {
                columns[c] = new List<OrderItem>();
                realOnly[c] = new List<OrderItem>();
            }
            items = new Dictionary<Guid, OrderItem>(members.Count);
            for (int i = 0; i < members.Count; i++)
            {
                var node = members[i];
                int col = ranks[node.Id];
                var item = new OrderItem { Node = node, Column = col };
                item.Root = item;
                items.Add(node.Id, item);
                columns[col].Add(item);
                realOnly[col].Add(item);
            }
            static OrderItem FindRoot(OrderItem item)
            {
                var root = item;
                while (root.Root != root) root = root.Root;
                while (item.Root != root) { var next = item.Root; item.Root = root; item = next; }
                return root;
            }
            static void Link(OrderItem from, OrderItem to) { FindRoot(to).Root = FindRoot(from); }

            var edges = graph.Edges;
            for (int i = 0; i < edges.Length; i++)
            {
                var edge = edges[i];
                if (!items.TryGetValue(edge.From, out var from)) continue;
                var to = items[edge.To];
                bool groupLink = Placement.GroupLink(from.Node, to.Node);
                double y = from.Node.CurrentTop.Y + (groupLink ? 0 : from.Node.Outputs[edge.FromPort].Y);
                double targetY = to.Node.CurrentTop.Y + (groupLink ? 0 : to.Node.Inputs[edge.ToPort].Y);
                if (Math.Abs(y - targetY) > 1) continue;
                if (to.Column - from.Column > 1)
                {
                    if (!IsVisibleLane(graph, edge, from.Column, to.Column, realOnly)) continue;
                    for (int c = from.Column + 1; c < to.Column; c++)
                    {
                        var lane = new OrderItem { Virtual = true, Column = c,
                            Node = new Node { CurrentTop = new Vec2(0, y) } };
                        lane.Root = lane;
                        columns[c].Add(lane);
                        Link(from, lane);
                    }
                }
                Link(from, to);
            }
            for (int c = 0; c < colCount; c++)
            {
                var col = columns[c];
                if (col.Count > 1)
                    col.Sort((a, b) => {
                        int comparison = a.Node.CurrentTop.Y.CompareTo(b.Node.CurrentTop.Y);
                        if (comparison == 0) comparison = a.Virtual.CompareTo(b.Virtual);
                        return comparison == 0 ? a.Node.Id.CompareTo(b.Node.Id) : comparison;
                    });
            }
            for (int c = 0; c < colCount; c++)
            {
                var col = columns[c];
                for (int i = 0; i < col.Count; i++)
                {
                    var item = col[i];
                    var root = FindRoot(item);
                    // Preserve the visible, rounded offsets. Requiring exact grip
                    // equality would distort groups joined by accidental level wires.
                    item.Offset = item.Node.CurrentTop.Y - root.Node.CurrentTop.Y;
                }
            }
            // The shared compactor also balances unlinked single-node source
            // groups. Sources with visible level links already belong to their
            // target's rigid group; no alignment priorities are reconstructed.
            if (!Placement.CompactY(graph, columns, true)) return false;

            realCols = new Node[colCount][];
            for (int c = 0; c < colCount; c++)
            {
                var col = columns[c];
                int rCount = realOnly[c].Count;
                var arr = new Node[rCount];
                int k = 0;
                for (int i = 0; i < col.Count; i++)
                    if (!col[i].Virtual) arr[k++] = col[i].Node;
                realCols[c] = arr;
            }
            return true;
        }
    }
}
