using System;
using System.Collections.Generic;
using System.Linq;

namespace HopperFormat.Layout
{
    internal static class Placement
    {
        internal static Dictionary<Guid, Vec2> Place(Graph graph, Ordering ordering,
            Dictionary<Guid, int> ranks, double anchorX)
        {
            var srcCols = ordering.Columns;
            bool hasVirtual = false;
            bool hasGroup = false;
            for (int c = 0; c < srcCols.Length; c++)
            {
                var col = srcCols[c];
                for (int i = 0; i < col.Count; i++)
                {
                    var item = col[i];
                    if (item.Virtual) hasVirtual = true;
                    else if (item.Node.Kind == NodeKind.Group) hasGroup = true;
                }
            }
            List<OrderItem>[] columns;
            List<Segment>[] segments;
            if (!hasVirtual)
            {
                // No virtual items exist, so Place never mutates columns or segments.
                columns = srcCols;
                segments = ordering.Segments;
            }
            else
            {
                columns = new List<OrderItem>[srcCols.Length];
                for (int c = 0; c < srcCols.Length; c++) columns[c] = new List<OrderItem>(srcCols[c]);
                segments = new List<Segment>[ordering.Segments.Length];
                for (int c = 0; c < ordering.Segments.Length; c++) segments[c] = new List<Segment>(ordering.Segments[c]);
            }

            // Keep group long edges in Ordering, but never reserve their lanes.
            if (hasVirtual && hasGroup)
            {
                HashSet<Edge> unlaned = null;
                var edges = graph.Edges;
                for (int i = 0; i < edges.Length; i++)
                {
                    var e = edges[i];
                    if (ranks.TryGetValue(e.From, out int rf) && ranks[e.To] - rf > 1 &&
                        (graph.ById[e.From].Kind == NodeKind.Group || graph.ById[e.To].Kind == NodeKind.Group))
                        (unlaned ??= new HashSet<Edge>()).Add(e);
                }
                if (unlaned != null)
                {
                    var virtuals = new HashSet<OrderItem>();
                    for (int c = 0; c < segments.Length; c++)
                    {
                        var pair = segments[c];
                        for (int i = 0; i < pair.Count; i++)
                        {
                            var s = pair[i];
                            if (unlaned.Contains(s.Edge))
                            {
                                if (s.From.Virtual) virtuals.Add(s.From);
                                if (s.To.Virtual) virtuals.Add(s.To);
                            }
                        }
                    }
                    if (virtuals.Count > 0)
                        for (int c = 0; c < columns.Length; c++) columns[c].RemoveAll(virtuals.Contains);
                    for (int c = 0; c < segments.Length; c++) segments[c].RemoveAll(s => unlaned.Contains(s.Edge));
                }
            }

            while (true)
            {
                Align(columns, segments, ranks, hasVirtual);
                if (!hasVirtual) break;
                HashSet<Edge> bent = null;
                for (int c = 0; c < segments.Length; c++)
                {
                    var pair = segments[c];
                    for (int i = 0; i < pair.Count; i++)
                    {
                        var s = pair[i];
                        if ((s.From.Virtual || s.To.Virtual) && s.To.Pred != s)
                            (bent ??= new HashSet<Edge>()).Add(s.Edge);
                    }
                }
                if (bent == null) break;
                // A bent Grasshopper wire is one bezier, not a routed polyline.
                // Its virtual items count crossings but must not reserve empty lanes.
                var removed = new HashSet<OrderItem>();
                for (int c = 0; c < segments.Length; c++)
                {
                    var pair = segments[c];
                    for (int i = 0; i < pair.Count; i++)
                    {
                        var s = pair[i];
                        if (bent.Contains(s.Edge))
                        {
                            if (s.From.Virtual) removed.Add(s.From);
                            if (s.To.Virtual) removed.Add(s.To);
                        }
                    }
                }
                if (removed.Count > 0)
                {
                    hasVirtual = false;
                    for (int c = 0; c < columns.Length; c++)
                    {
                        var col = columns[c];
                        col.RemoveAll(removed.Contains);
                        if (!hasVirtual)
                            for (int i = 0; i < col.Count; i++)
                                if (col[i].Virtual) { hasVirtual = true; break; }
                    }
                }
                for (int c = 0; c < segments.Length; c++) segments[c].RemoveAll(s => bent.Contains(s.Edge));
            }

            for (int c = 0; c < columns.Length; c++)
            {
                var col = columns[c];
                for (int i = 0; i < col.Count; i++)
                {
                    var item = col[i];
                    var segment = item.Pred;
                    if (segment != null)
                    {
                        item.Root = segment.From.Root;
                        item.Offset = segment.From.Offset +
                            (GroupLink(segment.From.Node, item.Node) ? 0 : segment.FromY - segment.ToY);
                    }
                    else
                    {
                        item.Root = item;
                        item.Offset = 0;
                    }
                }
            }
            return Compact(graph, columns, anchorX, false);
        }

        private static void Align(List<OrderItem>[] columns,
            List<Segment>[] segments, Dictionary<Guid, int> ranks, bool hasVirtual)
        {
            Dictionary<Guid, OrderItem> realItems = hasVirtual ? new Dictionary<Guid, OrderItem>() : null;
            for (int c = 0; c < columns.Length; c++)
            {
                var column = columns[c];
                for (int i = 0; i < column.Count; i++)
                {
                    var item = column[i];
                    item.Position = i;
                    item.Pred = null;
                    item.Used = false;
                    if (hasVirtual && !item.Virtual) realItems.Add(item.Node.Id, item);
                }
            }

            // One incoming and one outgoing alignment per item make rigid chains.
            // Decide each pair once: lane segments claim their endpoints first.
            var accepted = new List<(int From, int To)>();
            for (int c = 0; c < segments.Length; c++)
            {
                var pair = segments[c];
                if (pair.Count == 0) continue;
                accepted.Clear();
                bool AlignSeg(Segment segment)
                {
                    if (segment.From.Used || segment.To.Pred != null) return false;
                    int sf = segment.From.Position, st = segment.To.Position;
                    for (int i = 0; i < accepted.Count; i++)
                    {
                        var a = accepted[i];
                        if ((a.From < sf && a.To > st) || (a.From > sf && a.To < st)) return false;
                    }
                    accepted.Add((sf, st));
                    segment.From.Used = true;
                    segment.To.Pred = segment;
                    return true;
                }

                if (hasVirtual)
                {
                    bool pairHasVirtual = false;
                    for (int i = 0; i < pair.Count; i++)
                        if (pair[i].From.Virtual || pair[i].To.Virtual) { pairHasVirtual = true; break; }
                    if (pairHasVirtual)
                    {
                        foreach (var segment in pair.Where(s => s.From.Virtual || s.To.Virtual)
                            .GroupBy(s => (s.Edge.From, s.Edge.To))
                            .Select(g => g.OrderBy(s => s.Edge.ToPort).ThenBy(s => s.Edge.FromPort)
                                .ElementAt((g.Count() - 1) / 2))
                            .OrderBy(s => s.From.Position).ThenBy(s => s.Edge.FromPort)
                            .ThenByDescending(s => ranks[s.Edge.To] - ranks[s.Edge.From])
                            .ThenBy(s => realItems[s.Edge.To].Position)
                            .ThenBy(s => s.Edge.ToPort).ThenBy(s => s.Edge.To))
                            AlignSeg(segment);
                    }
                }

                var nextCol = columns[c + 1];
                int nextCount = nextCol.Count;
                // CSR bucket incoming real segments by target position (zero per-node List allocations).
                var inStart = new int[nextCount + 1];
                int realSegCount = 0;
                for (int i = 0; i < pair.Count; i++)
                {
                    var s = pair[i];
                    if (!s.From.Virtual && !s.To.Virtual) { inStart[s.To.Position + 1]++; realSegCount++; }
                }
                if (realSegCount == 0) continue;
                for (int i = 0; i < nextCount; i++) inStart[i + 1] += inStart[i];
                var inSegs = new Segment[realSegCount];
                var inCur = new int[nextCount];
                Array.Copy(inStart, inCur, nextCount);
                for (int i = 0; i < pair.Count; i++)
                {
                    var s = pair[i];
                    if (!s.From.Virtual && !s.To.Virtual) inSegs[inCur[s.To.Position]++] = s;
                }

                for (int pos = 0; pos < nextCount; pos++)
                {
                    var item = nextCol[pos];
                    if (item.Virtual || item.Pred != null) continue;
                    int segStart = inStart[pos], segEnd = inStart[pos + 1];
                    int len = segEnd - segStart;
                    if (len == 0) continue;
                    if (len == 1)
                    {
                        AlignSeg(inSegs[segStart]);
                        continue;
                    }
                    Array.Sort(inSegs, segStart, len, RealSegmentComparer);
                    int median = (len - 1) / 2;
                    bool TryCandidate(int offset)
                    {
                        var from = inSegs[segStart + offset].From;
                        int pCount = 0;
                        for (int j = segStart; j < segEnd; j++) if (inSegs[j].From == from) pCount++;
                        int targetOrdinal = (pCount - 1) / 2;
                        int seen = 0;
                        for (int j = segStart; j < segEnd; j++)
                        {
                            if (inSegs[j].From == from)
                            {
                                if (seen == targetOrdinal) return AlignSeg(inSegs[j]);
                                seen++;
                            }
                        }
                        return false;
                    }
                    // Keep predecessor selection unchanged, but centre parallel
                    // wires from that predecessor on their upper-median input.
                    if (TryCandidate(median)) continue;
                    for (int d = 1; median - d >= 0 || median + d < len; d++)
                    {
                        if (median - d >= 0 && TryCandidate(median - d)) break;
                        if (median + d < len && TryCandidate(median + d)) break;
                    }
                }
            }
        }

        private static readonly Comparer<Segment> RealSegmentComparer = Comparer<Segment>.Create((a, b) =>
        {
            int cmp = a.Edge.ToPort.CompareTo(b.Edge.ToPort);
            if (cmp != 0) return cmp;
            cmp = a.From.Position.CompareTo(b.From.Position);
            return cmp != 0 ? cmp : a.Edge.FromPort.CompareTo(b.Edge.FromPort);
        });

        internal static bool CompactY(Graph graph, List<OrderItem>[] columns, bool rounded)
        {
            var blockOrder = new List<Block>();
            var compactOrder = new List<Block>();
            for (int c = 0; c < columns.Length; c++)
            {
                var column = columns[c];
                for (int i = 0; i < column.Count; i++) column[i].Block = null;
            }
            for (int c = 0; c < columns.Length; c++)
            {
                var column = columns[c];
                for (int i = 0; i < column.Count; i++)
                {
                    var item = column[i];
                    var root = item.Root;
                    var block = root.Block;
                    if (block == null)
                    {
                        block = new Block();
                        root.Block = block;
                        blockOrder.Add(block);
                    }
                    item.Block = block;
                    block.Members.Add(item);
                }
            }

            // Each upper neighbour imposes a lower bound on this block's top.
            // Non-crossing chains preserve column order, so these dependencies
            // form a DAG. Keeping every constraint lets tall nodes push whole lanes.
            for (int c = 0; c < columns.Length; c++)
            {
                var column = columns[c];
                for (int i = 1; i < column.Count; i++)
                {
                    var above = column[i - 1];
                    var item = column[i];
                    double separation = above.Node.Height + Separation(graph, above, item);
                    double observed = item.Node.CurrentTop.Y - above.Node.CurrentTop.Y;
                    if (item.Block == above.Block)
                    {
                        if (rounded && !(above.Virtual && item.Virtual) && observed < separation - 1) return false;
                        continue;
                    }
                    // Recognition retains measured offsets inside visible groups.
                    // A tight separation can differ by <1 after pivot rounding;
                    // recover that contact instead of accumulating rounding errors
                    // through every block on a long constraint path.
                    if (rounded && Math.Abs(observed - separation) < 1)
                        separation = observed;
                    double distance = above.Offset + separation - item.Offset;
                    item.Block.Above.Add(new Constraint(above.Block, distance));
                    above.Block.Below.Add(new Constraint(item.Block, distance));
                }
            }
            for (int i = 0; i < blockOrder.Count; i++)
                if (!Compact(blockOrder[i], compactOrder)) return false;

            // Lower blocks settle first, so every downward move respects the final
            // position of its neighbours, including virtual lanes. Only unaligned
            // single-node sources can move independently of their rigid block.
            bool roundedOutsideX = rounded && graph.HasOutsideX;
            double[] desiredBuf = null;
            Dictionary<Guid, OrderItem> realItems = null;
            var inStart = graph.InStart;
            var outStart = graph.OutStart;
            var outEdges = graph.OutEdges;
            for (int i = compactOrder.Count - 1; i >= 0; i--)
            {
                var block = compactOrder[i];
                if (block.Members.Count != 1) continue;
                var item = block.Members[0];
                if (item.Virtual) continue;
                int nodeIdx = graph.IndexById[item.Node.Id];
                if (inStart[nodeIdx] != inStart[nodeIdx + 1]) continue;
                int outS = outStart[nodeIdx], outE = outStart[nodeIdx + 1];
                int outCount = outE - outS;
                if (outCount == 0) continue;
                if (realItems == null)
                {
                    realItems = new Dictionary<Guid, OrderItem>();
                    for (int c = 0; c < columns.Length; c++)
                    {
                        var col = columns[c];
                        for (int j = 0; j < col.Count; j++)
                            if (!col[j].Virtual) realItems.Add(col[j].Node.Id, col[j]);
                    }
                }
                if (desiredBuf == null || desiredBuf.Length < outCount) desiredBuf = new double[outCount];
                for (int e = 0; e < outCount; e++)
                {
                    var edge = outEdges[outS + e];
                    var target = realItems[edge.To];
                    double alignment = GroupLink(item.Node, target.Node) ? 0 : target.Node.Inputs[edge.ToPort].Y -
                        item.Node.Outputs[edge.FromPort].Y;
                    if (roundedOutsideX)
                    {
                        double observed = item.Node.CurrentTop.Y - target.Node.CurrentTop.Y;
                        // Window solves retain their fixed canvas frame, including
                        // the packed shortcut. Recover this visible Y contact rather
                        // than adding another independent rounding error.
                        if (Math.Abs(observed - alignment) < 1) alignment = observed;
                    }
                    desiredBuf[e] = target.Block.Top + target.Offset + alignment - item.Offset;
                }
                if (outCount > 1) Array.Sort(desiredBuf, 0, outCount);
                double limit = double.PositiveInfinity;
                var below = block.Below;
                for (int b = 0; b < below.Count; b++)
                {
                    double lim = below[b].Block.Top - below[b].Distance;
                    if (lim < limit) limit = lim;
                }
                double targetTop = Math.Min(desiredBuf[(outCount - 1) / 2], limit);
                if (targetTop > block.Top) block.Top = targetTop;
            }
            return true;
        }

        internal static Dictionary<Guid, Vec2> Compact(Graph graph, List<OrderItem>[] columns, double anchorX, bool rounded = false)
        {
            if (!CompactY(graph, columns, rounded)) return null;
            var realColumns = new Node[columns.Length][];
            int totalReal = 0;
            for (int c = 0; c < columns.Length; c++)
            {
                var col = columns[c];
                int rCount = 0;
                for (int i = 0; i < col.Count; i++) if (!col[i].Virtual) rCount++;
                var arr = new Node[rCount];
                int k = 0;
                for (int i = 0; i < col.Count; i++) if (!col[i].Virtual) arr[k++] = col[i].Node;
                realColumns[c] = arr;
                totalReal += rCount;
            }
            var tops = new Dictionary<Guid, Vec2>(totalReal);
            var geometry = ColumnWindows.Place(graph, realColumns, anchorX);
            for (int c = 0; c < columns.Length; c++)
            {
                var column = columns[c];
                double leftC = geometry.Left[c];
                for (int i = 0; i < column.Count; i++)
                {
                    var item = column[i];
                    if (item.Virtual) continue;
                    tops.Add(item.Node.Id, new Vec2(leftC + geometry.Indent[item.Node.Id], item.Block.Top + item.Offset));
                }
            }
            return tops;
        }

        private static double Separation(Graph graph, OrderItem a, OrderItem b)
        {
            if (a.Virtual && b.Virtual) return graph.Options.StackGap;
            if (a.Virtual || b.Virtual) return graph.Options.GapY + a.Node.Reserve.Bottom + b.Node.Reserve.Top;
            return Gap(graph, a.Node, b.Node) + a.Node.Reserve.Bottom + b.Node.Reserve.Top;
        }

        internal static double Gap(Graph graph, Node a, Node b)
        {
            if (GroupGaps(a) || GroupGaps(b)) return graph.Options.GroupGapY;
            if (a.Widget && b.Widget)
            {
                int idxA = graph.IndexById[a.Id];
                int idxB = graph.IndexById[b.Id];
                int sA = graph.OutStart[idxA], eA = graph.OutStart[idxA + 1];
                int sB = graph.OutStart[idxB], eB = graph.OutStart[idxB + 1];
                if (sA < eA && sB < eB)
                {
                    var outEdges = graph.OutEdges;
                    Guid target = outEdges[sA].To;
                    bool same = true;
                    for (int i = sA + 1; i < eA; i++)
                        if (outEdges[i].To != target) { same = false; break; }
                    if (same)
                    {
                        for (int i = sB; i < eB; i++)
                            if (outEdges[i].To != target) { same = false; break; }
                        if (same) return graph.Options.StackGap;
                    }
                }
            }
            return graph.Options.GapY;
        }

        internal static double AlignEdge(Node n) => n.AlignRight > 0 ? n.AlignRight : n.Width;
        internal static bool GroupGaps(Node n) => n != null && n.Kind == NodeKind.Group && !n.NodeGaps;
        // Group-only columns align left edges; a labelled param keeps its param alignment.
        internal static bool PureGroup(Node n) => n.Kind == NodeKind.Group && !n.ParamRole;

        internal static bool GroupLink(Node a, Node b) => a.Kind == NodeKind.Group && b.Kind == NodeKind.Group;

        internal static double UnconnectedGap(Graph graph, int index)
        {
            var node = graph.Nodes[index];
            var next = index + 1 < graph.Nodes.Length ? graph.Nodes[index + 1] : null;
            return (GroupGaps(node) || GroupGaps(next) ? graph.Options.GroupGapY : graph.Options.GapY)
                + node.Reserve.Bottom + (next?.Reserve.Top ?? 0);
        }

        internal static double IslandGap(Graph graph, List<Node> a, List<Node> b)
        {
            for (int i = 0; i < a.Count; i++)
                if (GroupGaps(a[i])) return graph.Options.GroupGapY;
            if (b != null)
                for (int i = 0; i < b.Count; i++)
                    if (GroupGaps(b[i])) return graph.Options.GroupGapY;
            return 2 * graph.Options.GapY;
        }

        internal readonly struct Constraint
        {
            internal readonly Block Block;
            internal readonly double Distance;
            internal Constraint(Block block, double distance) { Block = block; Distance = distance; }
        }

        internal sealed class Block
        {
            internal readonly List<OrderItem> Members = new List<OrderItem>();
            internal readonly List<Constraint> Above = new List<Constraint>();
            internal readonly List<Constraint> Below = new List<Constraint>();
            internal double Top;
            internal bool Placed;
            internal bool Visiting;
        }

        private static bool Compact(Block block, List<Block> order)
        {
            if (block.Placed) return true;
            if (block.Visiting) return false;
            block.Visiting = true;
            block.Top = block.Above.Count == 0 ? 0 : double.NegativeInfinity;
            var above = block.Above;
            for (int i = 0; i < above.Count; i++)
            {
                var constraint = above[i];
                if (!Compact(constraint.Block, order)) return false;
                double cand = constraint.Block.Top + constraint.Distance;
                if (cand > block.Top) block.Top = cand;
            }
            block.Placed = true;
            order.Add(block);
            return true;
        }
    }
}
