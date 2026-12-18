using System;
using System.Collections.Generic;
using System.Linq;

namespace HopperFormat.Layout
{
    internal sealed class OrderItem
    {
        internal Node Node;
        internal bool Virtual;
        internal int Column;
        internal double Slot;
        internal int Position;
        internal double BarySum, Bary;
        internal int BaryCount;
        internal OrderItem Root;
        internal double Offset;
        internal Placement.Block Block;
        internal Segment Pred;
        internal bool Used;
    }

    internal sealed class Segment
    {
        internal OrderItem From, To;
        internal double FromY, ToY;
        internal Edge Edge;
    }

    internal sealed class Ordering
    {
        private readonly struct EdgePair : IComparable<EdgePair>
        {
            internal readonly double From, To;
            internal EdgePair(double from, double to) { From = from; To = to; }
            public int CompareTo(EdgePair other)
            {
                int c = From.CompareTo(other.From);
                return c != 0 ? c : To.CompareTo(other.To);
            }
        }

        internal List<OrderItem>[] Columns;
        internal List<Segment>[] Segments;
        internal int Before, After;
        private readonly Graph graph;
        private readonly Dictionary<Guid, double> inboundMeans, outboundMeans;
        private readonly List<OrderItem> activeBuf;
        private EdgePair[] edgePairs = Array.Empty<EdgePair>();
        private double[] targetsBuf = Array.Empty<double>();
        private int[] ranksBuf = Array.Empty<int>();
        private int[] treeBuf = Array.Empty<int>();

        internal Ordering(Graph graph, List<Node> members, Dictionary<Guid, int> ranks, bool reduce = true)
        {
            this.graph = graph;
            if (reduce)
            {
                if (graph.Snapshot.Inbound.Count > 0)
                    inboundMeans = graph.Snapshot.Inbound.GroupBy(e => e.Node).ToDictionary(g => g.Key,
                        g => g.OrderBy(e => e.Port).ThenBy(e => e.SourceGripY).Average(e => e.SourceGripY));
                if (graph.Snapshot.Outbound.Count > 0)
                    outboundMeans = graph.Snapshot.Outbound.GroupBy(e => e.Node).ToDictionary(g => g.Key,
                        g => g.OrderBy(e => e.Port).ThenBy(e => e.TargetGripY).Average(e => e.TargetGripY));
            }
            int maxRank = 0;
            for (int i = 0; i < members.Count; i++)
            {
                int r = ranks[members[i].Id];
                if (r > maxRank) maxRank = r;
            }
            int count = maxRank + 1;
            Columns = new List<OrderItem>[count];
            for (int c = 0; c < count; c++) Columns[c] = new List<OrderItem>();
            Segments = new List<Segment>[count - 1];
            for (int c = 0; c < count - 1; c++) Segments[c] = new List<Segment>();
            var items = new Dictionary<Guid, OrderItem>(members.Count);
            for (int i = 0; i < members.Count; i++)
            {
                var node = members[i];
                var item = new OrderItem { Node = node, Column = ranks[node.Id] };
                items.Add(node.Id, item);
                Columns[item.Column].Add(item);
            }
            var edges = graph.Edges;
            for (int index = 0; index < edges.Length; index++)
            {
                var edge = edges[index];
                if (!items.TryGetValue(edge.From, out var from)) continue;
                var to = items[edge.To];
                var previous = from;
                int span = to.Column - from.Column;
                for (int c = from.Column + 1; c <= to.Column; c++)
                {
                    OrderItem next;
                    if (c == to.Column) next = to;
                    else
                    {
                        double t = (double)(c - from.Column) / span;
                        // One identity per wire and intermediate column, including parallel wires.
                        // Unreduced crossing metrics use absolute wire Y rather than
                        // node tops, including a wire passing below a tall node.
                        Guid id = BitConverter.IsLittleEndian
                            ? new Guid(index, (short)c, (short)(c >> 16), 0, 0, 0, 0, 0, 0, 0, 0)
                            : VirtualGuid(index, c);
                        next = new OrderItem { Virtual = true, Column = c, Node = new Node {
                            Id = id, CurrentTop = new Vec2(
                                from.Node.CurrentTop.X * (1 - t) + to.Node.CurrentTop.X * t,
                                (from.Node.CurrentTop.Y + (reduce ? 0 : from.Node.Outputs[edge.FromPort].Y)) * (1 - t) +
                                (to.Node.CurrentTop.Y + (reduce ? 0 : to.Node.Inputs[edge.ToPort].Y)) * t) } };
                        Columns[c].Add(next);
                    }
                    Segments[c - 1].Add(new Segment { From = previous, To = next, Edge = edge,
                        FromY = previous == from ? from.Node.Outputs[edge.FromPort].Y : 0,
                        ToY = next == to ? to.Node.Inputs[edge.ToPort].Y : 0 });
                    previous = next;
                }
            }
            for (int c = 0; c < count; c++)
            {
                var col = Columns[c];
                if (col.Count > 1)
                {
                    if (reduce && ((c == 0 && inboundMeans != null) || (c == count - 1 && outboundMeans != null)))
                    {
                        int column = c;
                        col.Sort((a, b) => {
                            int result = InitialKey(a, column, count).CompareTo(InitialKey(b, column, count));
                            return result != 0 ? result : Compare(a, b);
                        });
                    }
                    else
                    {
                        col.Sort((a, b) => {
                            int result = a.Node.CurrentTop.Y.CompareTo(b.Node.CurrentTop.Y);
                            return result != 0 ? result : Compare(a, b);
                        });
                    }
                }
            }
            StackSlots();
            Before = CountCrossings();
            After = Before;
            if (!reduce || Before == 0) return;
            activeBuf = new List<OrderItem>();
            var best = CopyColumns();
            int pairStart = Before;
            for (int sweep = 0; sweep < 8; sweep++)
            {
                bool forward = sweep % 2 == 0;
                for (int i = 0; i < count - 1; i++)
                {
                    int c = forward ? i + 1 : count - 2 - i;
                    SweepColumn(c, forward);
                }
                int crossings = CountCrossings();
                if (crossings < After)
                {
                    After = crossings;
                    best = CopyColumns();
                    if (After == 0) break;
                }
                // Give each direction a turn before testing for improvement.
                if (!forward)
                {
                    if (After >= pairStart) break;
                    pairStart = After;
                }
            }
            Columns = best;
            StackSlots();
        }

        private static Guid VirtualGuid(int index, int c)
        {
            var bytes = new byte[16];
            Array.Copy(BitConverter.GetBytes(index), 0, bytes, 0, 4);
            Array.Copy(BitConverter.GetBytes(c), 0, bytes, 4, 4);
            return new Guid(bytes);
        }

        private double InitialKey(OrderItem item, int column, int count)
        {
            if (!item.Virtual && column == 0 && inboundMeans != null)
            {
                if (inboundMeans.TryGetValue(item.Node.Id, out var hint)) return hint;
            }
            if (!item.Virtual && column == count - 1 && outboundMeans != null)
            {
                if (outboundMeans.TryGetValue(item.Node.Id, out var hint)) return hint;
            }
            return item.Node.CurrentTop.Y;
        }

        private static int Compare(OrderItem a, OrderItem b)
        {
            int c = a.Virtual.CompareTo(b.Virtual);
            return c != 0 ? c : Graph.CompareNodes(a.Node, b.Node);
        }

        private List<OrderItem>[] CopyColumns()
        {
            var copy = new List<OrderItem>[Columns.Length];
            for (int c = 0; c < Columns.Length; c++) copy[c] = new List<OrderItem>(Columns[c]);
            return copy;
        }

        private void StackColumn(int c)
        {
            var column = Columns[c];
            double y = 0;
            double gapY = graph.Options.GapY;
            for (int i = 0; i < column.Count; i++)
            {
                var item = column[i];
                item.Slot = y;
                y += item.Node.Height + gapY;
            }
        }

        private void StackSlots()
        {
            for (int c = 0; c < Columns.Length; c++) StackColumn(c);
        }

        private void SweepColumn(int c, bool forward)
        {
            var col = Columns[c];
            int colCount = col.Count;
            if (colCount <= 1) return;
            for (int i = 0; i < colCount; i++)
            {
                var item = col[i];
                item.BarySum = 0;
                item.BaryCount = 0;
            }
            var segments = Segments[forward ? c - 1 : c];
            if (forward)
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    var s = segments[i];
                    s.To.BarySum += s.From.Slot + s.FromY - s.ToY;
                    s.To.BaryCount++;
                }
            }
            else
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    var s = segments[i];
                    s.From.BarySum += s.To.Slot + s.ToY - s.FromY;
                    s.From.BaryCount++;
                }
            }
            // Only occupied slots participate: disconnected nodes retain their slots.
            activeBuf.Clear();
            for (int i = 0; i < colCount; i++)
            {
                var item = col[i];
                if (item.BaryCount > 0)
                {
                    item.Bary = item.BarySum / item.BaryCount;
                    activeBuf.Add(item);
                }
            }
            if (activeBuf.Count <= 1) return;
            activeBuf.Sort((a, b) => {
                int result = a.Bary.CompareTo(b.Bary);
                return result != 0 ? result : Compare(a, b);
            });
            int j = 0;
            for (int i = 0; i < colCount; i++)
                if (col[i].BaryCount > 0) col[i] = activeBuf[j++];
            StackColumn(c);
        }

        internal int CountCrossings()
        {
            int total = 0;
            Span<double> smallFrom = stackalloc double[32];
            Span<double> smallTo = stackalloc double[32];
            for (int p = 0; p < Segments.Length; p++)
            {
                var pair = Segments[p];
                int m = pair.Count;
                if (m <= 1) continue;
                if (m <= 32)
                {
                    for (int i = 0; i < m; i++)
                    {
                        var s = pair[i];
                        smallFrom[i] = s.From.Slot + s.FromY;
                        smallTo[i] = s.To.Slot + s.ToY;
                    }
                    for (int i = 0; i < m - 1; i++)
                    {
                        double fi = smallFrom[i], ti = smallTo[i];
                        for (int j = i + 1; j < m; j++)
                        {
                            double fj = smallFrom[j], tj = smallTo[j];
                            if ((fi < fj && ti > tj) || (fi > fj && ti < tj)) total++;
                        }
                    }
                    continue;
                }
                if (edgePairs.Length < m)
                {
                    edgePairs = new EdgePair[m];
                    targetsBuf = new double[m];
                    ranksBuf = new int[m];
                }
                for (int i = 0; i < m; i++)
                {
                    var s = pair[i];
                    double fy = s.From.Slot + s.FromY;
                    double ty = s.To.Slot + s.ToY;
                    edgePairs[i] = new EdgePair(fy, ty);
                    targetsBuf[i] = ty;
                }
                // Strict inversions: sharing either grip is not a crossing. Group equal
                // source coordinates before inserting targets into the Fenwick tree.
                Array.Sort(edgePairs, 0, m);
                Array.Sort(targetsBuf, 0, m);
                int unique = 0;
                for (int i = 0; i < m; i++)
                    if (i == 0 || targetsBuf[i] != targetsBuf[i - 1])
                        targetsBuf[unique++] = targetsBuf[i];
                int treeLen = unique + 1;
                if (treeBuf.Length < treeLen) treeBuf = new int[treeLen];
                else Array.Clear(treeBuf, 0, treeLen);
                int inserted = 0;
                for (int i = 0; i < m;)
                {
                    int end = i + 1;
                    double source = edgePairs[i].From;
                    while (end < m && edgePairs[end].From == source) end++;
                    for (int j = i; j < end; j++)
                    {
                        int rank = Array.BinarySearch(targetsBuf, 0, unique, edgePairs[j].To) + 1;
                        ranksBuf[j] = rank;
                        int below = 0;
                        for (int k = rank; k > 0; k -= k & -k) below += treeBuf[k];
                        total += inserted - below;
                    }
                    for (int j = i; j < end; j++)
                    {
                        for (int k = ranksBuf[j]; k < treeLen; k += k & -k) treeBuf[k]++;
                        inserted++;
                    }
                    i = end;
                }
            }
            return total;
        }
    }
}
