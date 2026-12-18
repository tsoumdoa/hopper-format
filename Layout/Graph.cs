using System;
using System.Collections.Generic;
using System.Linq;

namespace HopperFormat.Layout
{
    // Dictionaries and sets are lookup tables only; traversal uses sorted lists.
    internal sealed class Graph
    {
        internal Node[] Nodes;
        internal Edge[] Edges;
        internal Snapshot Snapshot;
        internal Options Options;
        internal Dictionary<Guid, Node> ById;
        internal Dictionary<Guid, int> IndexById;
        internal Edge[] InEdges, OutEdges;
        internal int[] InStart, OutStart;
        internal HashSet<Guid> Returns;
        internal bool HasOutsideX;
        internal HashSet<Guid> OutsideXNodes;
        internal List<Node> Topological;
        internal Dictionary<Guid, double> WindowTops;

        internal static int CompareNodes(Node a, Node b)
        {
            int c = a.CurrentTop.Y.CompareTo(b.CurrentTop.Y);
            if (c == 0) c = a.CurrentTop.X.CompareTo(b.CurrentTop.X);
            return c == 0 ? a.Id.CompareTo(b.Id) : c;
        }

        private static int CompareEdges(Edge a, Edge b)
        {
            int c = a.From.CompareTo(b.From);
            if (c != 0) return c;
            c = a.FromPort.CompareTo(b.FromPort);
            if (c != 0) return c;
            c = a.To.CompareTo(b.To);
            return c != 0 ? c : a.ToPort.CompareTo(b.ToPort);
        }

        internal static bool Finite(double value) { return !double.IsNaN(value) && !double.IsInfinity(value); }
        internal static bool Finite(double? value) { return value.HasValue && Finite(value.Value); }
        private static string MessageLabel(Node node) => node.Kind == NodeKind.Group ? node.Label : "'" + node.Label + "'";
        private static bool Finite(Vec2 value) { return Finite(value.X) && Finite(value.Y); }

        internal static bool TryCreate(Snapshot snapshot, out Graph graph, out string diagnostic, bool computeTopological = true)
        {
            graph = null;
            diagnostic = string.Empty;
            if (snapshot == null || snapshot.Nodes == null || snapshot.Edges == null ||
                snapshot.Inbound == null || snapshot.Outbound == null || snapshot.Options == null)
                return Fail("Snapshot collections and options must be present.", out diagnostic);
            int nodeCount = snapshot.Nodes.Count;
            int edgeCount = snapshot.Edges.Count;
            int inboundCount = snapshot.Inbound.Count;
            int outboundCount = snapshot.Outbound.Count;
            var nodes = new Node[nodeCount];
            for (int i = 0; i < nodeCount; i++)
            {
                var n = snapshot.Nodes[i];
                if (n == null) return Fail("Snapshot contains a null entry.", out diagnostic);
                nodes[i] = n;
            }
            var edges = new Edge[edgeCount];
            for (int i = 0; i < edgeCount; i++)
            {
                var e = snapshot.Edges[i];
                if (e == null) return Fail("Snapshot contains a null entry.", out diagnostic);
                edges[i] = e;
            }
            for (int i = 0; i < inboundCount; i++)
                if (snapshot.Inbound[i] == null) return Fail("Snapshot contains a null entry.", out diagnostic);
            for (int i = 0; i < outboundCount; i++)
                if (snapshot.Outbound[i] == null) return Fail("Snapshot contains a null entry.", out diagnostic);

            Array.Sort(nodes, CompareNodes);
            var byId = new Dictionary<Guid, Node>(nodeCount);
            var indexById = new Dictionary<Guid, int>(nodeCount);
            for (int i = 0; i < nodeCount; i++)
            {
                var n = nodes[i];
                if (!byId.TryAdd(n.Id, n))
                    return Fail("Duplicate node identifiers.", out diagnostic);
                indexById.Add(n.Id, i);
            }
            var options = snapshot.Options;
            if (!Finite(options.GapX) || !Finite(options.GapY) || !Finite(options.StackGap) ||
                !Finite(options.GroupGapX) || !Finite(options.GroupGapY) ||
                options.GroupGapX < 0 || options.GroupGapY < 0 ||
                options.GapX < 0 || options.GapY < 0 || options.StackGap < 0)
                return Fail("Gaps must be finite and non-negative.", out diagnostic);
            for (int i = 0; i < nodeCount; i++)
            {
                var node = nodes[i];
                if (!Finite(node.Width) || !Finite(node.Height) || node.Width <= 0 || node.Height <= 0)
                    return Fail("Non-positive or non-finite size for " + MessageLabel(node) + ".", out diagnostic);
                var reserve = node.Reserve;
                if (!Finite(reserve.Left) || reserve.Left < 0 || !Finite(reserve.Top) || reserve.Top < 0 ||
                    !Finite(reserve.Right) || reserve.Right < 0 || !Finite(reserve.Bottom) || reserve.Bottom < 0)
                    return Fail("Invalid clearance reserve for " + MessageLabel(node) + ".", out diagnostic);
                if (!Finite(node.CurrentTop) || !Finite(node.PivotOffset) || node.Inputs == null || node.Outputs == null)
                    return Fail("Invalid coordinates or grips for " + MessageLabel(node) + ".", out diagnostic);
                var inputs = node.Inputs;
                for (int p = 0; p < inputs.Length; p++)
                    if (!Finite(inputs[p]))
                        return Fail("Invalid coordinates or grips for " + MessageLabel(node) + ".", out diagnostic);
                var outputs = node.Outputs;
                for (int p = 0; p < outputs.Length; p++)
                    if (!Finite(outputs[p]))
                        return Fail("Invalid coordinates or grips for " + MessageLabel(node) + ".", out diagnostic);
            }

            Array.Sort(edges, CompareEdges);
            for (int i = 0; i < edgeCount; i++)
            {
                var edge = edges[i];
                if (!byId.TryGetValue(edge.From, out var fromNode) || !byId.TryGetValue(edge.To, out var toNode))
                    return Fail("An internal edge refers to a missing node.", out diagnostic);
                if (edge.FromPort < 0 || edge.FromPort >= fromNode.Outputs.Length ||
                    edge.ToPort < 0 || edge.ToPort >= toNode.Inputs.Length)
                    return Fail("Bad port index between " + MessageLabel(fromNode) + " and " + MessageLabel(toNode) + ".", out diagnostic);
            }

            bool hasOutsideX = false;
            HashSet<Guid> outsideXNodes = null;
            bool inboundError = false;
            for (int i = 0; i < inboundCount; i++)
            {
                var external = snapshot.Inbound[i];
                if (!byId.TryGetValue(external.Node, out var node) ||
                    external.Port < 0 || external.Port >= node.Inputs.Length || !Finite(external.SourceGripY) ||
                    (external.SourceGripX.HasValue && double.IsInfinity(external.SourceGripX.Value)))
                {
                    inboundError = true;
                    break;
                }
                if (Finite(external.SourceGripX))
                {
                    hasOutsideX = true;
                    (outsideXNodes ??= new HashSet<Guid>()).Add(external.Node);
                }
            }
            if (inboundError)
            {
                foreach (var external in snapshot.Inbound.OrderBy(e => e.Node).ThenBy(e => e.Port).ThenBy(e => e.SourceGripY))
                {
                    if (!byId.TryGetValue(external.Node, out var node)) return Fail("An external inbound refers to a missing node.", out diagnostic);
                    if (external.Port < 0 || external.Port >= node.Inputs.Length || !Finite(external.SourceGripY) ||
                        (external.SourceGripX.HasValue && double.IsInfinity(external.SourceGripX.Value)))
                        return Fail("Bad external input port or grip for " + MessageLabel(node) + ".", out diagnostic);
                }
            }

            var returns = new HashSet<Guid>(outboundCount);
            bool outboundError = false;
            for (int i = 0; i < outboundCount; i++)
            {
                var external = snapshot.Outbound[i];
                if (!byId.TryGetValue(external.Node, out var node) ||
                    external.Port < 0 || external.Port >= node.Outputs.Length || !Finite(external.TargetGripY) ||
                    (external.TargetGripX.HasValue && double.IsInfinity(external.TargetGripX.Value)))
                {
                    outboundError = true;
                    break;
                }
                returns.Add(external.Node);
                if (Finite(external.TargetGripX))
                {
                    hasOutsideX = true;
                    (outsideXNodes ??= new HashSet<Guid>()).Add(external.Node);
                }
            }
            if (outboundError)
            {
                foreach (var external in snapshot.Outbound.OrderBy(e => e.Node).ThenBy(e => e.Port).ThenBy(e => e.TargetGripY))
                {
                    if (!byId.TryGetValue(external.Node, out var node)) return Fail("An external outbound refers to a missing node.", out diagnostic);
                    if (external.Port < 0 || external.Port >= node.Outputs.Length || !Finite(external.TargetGripY) ||
                        (external.TargetGripX.HasValue && double.IsInfinity(external.TargetGripX.Value)))
                        return Fail("Bad external output port or grip for " + MessageLabel(node) + ".", out diagnostic);
                }
            }

            var outStart = new int[nodeCount + 1];
            var edgeFromIdx = new int[edgeCount];
            var inStart = computeTopological ? new int[nodeCount + 1] : null;
            var edgeToIdx = computeTopological ? new int[edgeCount] : null;
            for (int i = 0; i < edgeCount; i++)
            {
                var edge = edges[i];
                int f = indexById[edge.From];
                edgeFromIdx[i] = f;
                outStart[f + 1]++;
                if (computeTopological)
                {
                    int t = indexById[edge.To];
                    edgeToIdx[i] = t;
                    inStart[t + 1]++;
                }
            }
            for (int i = 0; i < nodeCount; i++)
            {
                outStart[i + 1] += outStart[i];
                if (computeTopological) inStart[i + 1] += inStart[i];
            }
            var outEdges = new Edge[edgeCount];
            var outCursor = new int[nodeCount];
            Array.Copy(outStart, outCursor, nodeCount);
            var inEdges = computeTopological ? new Edge[edgeCount] : null;
            var inCursor = computeTopological ? new int[nodeCount] : null;
            if (computeTopological) Array.Copy(inStart, inCursor, nodeCount);
            for (int i = 0; i < edgeCount; i++)
            {
                var edge = edges[i];
                outEdges[outCursor[edgeFromIdx[i]]++] = edge;
                if (computeTopological) inEdges[inCursor[edgeToIdx[i]]++] = edge;
            }

            var g = new Graph
            {
                Nodes = nodes,
                Edges = edges,
                Snapshot = snapshot,
                Options = options,
                ById = byId,
                IndexById = indexById,
                InEdges = inEdges,
                OutEdges = outEdges,
                InStart = inStart,
                OutStart = outStart,
                Returns = returns,
                HasOutsideX = hasOutsideX,
                OutsideXNodes = outsideXNodes,
                Topological = computeTopological ? new List<Node>(nodeCount) : null
            };

            if (edgeCount == 0)
            {
                if (computeTopological)
                    for (int i = 0; i < nodeCount; i++) g.Topological.Add(nodes[i]);
                graph = g;
                return true;
            }

            // Iterative DFS reports an actual back edge, including self cycles.
            var colors = new byte[nodeCount];
            var stack = new Stack<(int Node, int EdgePos)>();
            for (int root = 0; root < nodeCount; root++)
            {
                if (colors[root] != 0) continue;
                colors[root] = 1;
                stack.Push((root, outStart[root]));
                while (stack.Count > 0)
                {
                    var frame = stack.Pop();
                    if (frame.EdgePos == outStart[frame.Node + 1]) { colors[frame.Node] = 2; continue; }
                    var edge = outEdges[frame.EdgePos];
                    stack.Push((frame.Node, frame.EdgePos + 1));
                    int toIdx = indexById[edge.To];
                    if (colors[toIdx] == 1)
                        return Fail("Cycle between " + MessageLabel(nodes[frame.Node]) + " and " + MessageLabel(nodes[toIdx]) + ".", out diagnostic);
                    if (colors[toIdx] == 0)
                    {
                        colors[toIdx] = 1;
                        stack.Push((toIdx, outStart[toIdx]));
                    }
                }
            }

            if (!computeTopological)
            {
                graph = g;
                return true;
            }

            var remaining = new int[nodeCount];
            var ready = new PriorityQueue<int, int>(nodeCount);
            for (int i = 0; i < nodeCount; i++)
            {
                int deg = inStart[i + 1] - inStart[i];
                remaining[i] = deg;
                if (deg == 0) ready.Enqueue(i, i);
            }
            while (ready.Count > 0)
            {
                int index = ready.Dequeue();
                var next = nodes[index];
                g.Topological.Add(next);
                int end = outStart[index + 1];
                for (int pos = outStart[index]; pos < end; pos++)
                {
                    int toIdx = indexById[outEdges[pos].To];
                    if (--remaining[toIdx] == 0) ready.Enqueue(toIdx, toIdx);
                }
            }
            graph = g;
            return true;
        }

        internal static bool TryWithTops(Graph original, Dictionary<Guid, Vec2> tops, out Graph graph, out string diagnostic)
        {
            graph = null;
            diagnostic = string.Empty;
            var srcNodes = original.Nodes;
            int nodeCount = srcNodes.Length;
            var nodes = new Node[nodeCount];
            for (int i = 0; i < nodeCount; i++)
            {
                var n = srcNodes[i];
                var top = tops[n.Id];
                if (!Finite(top))
                    return Fail("Invalid coordinates or grips for " + MessageLabel(n) + ".", out diagnostic);
                nodes[i] = new Node
                {
                    Id = n.Id, Label = n.Label, Width = n.Width, Height = n.Height,
                    PivotOffset = n.PivotOffset, CurrentTop = top, Kind = n.Kind,
                    Widget = n.Widget, ParamRole = n.ParamRole, AlignRight = n.AlignRight,
                    Reserve = n.Reserve, NodeGaps = n.NodeGaps, Inputs = n.Inputs, Outputs = n.Outputs
                };
            }
            Array.Sort(nodes, CompareNodes);
            var byId = new Dictionary<Guid, Node>(nodeCount);
            var indexById = new Dictionary<Guid, int>(nodeCount);
            for (int i = 0; i < nodeCount; i++)
            {
                var n = nodes[i];
                byId.Add(n.Id, n);
                indexById.Add(n.Id, i);
            }
            var edges = original.Edges;
            int edgeCount = edges.Length;
            var inStart = new int[nodeCount + 1];
            var outStart = new int[nodeCount + 1];
            var edgeFromIdx = new int[edgeCount];
            var edgeToIdx = new int[edgeCount];
            for (int i = 0; i < edgeCount; i++)
            {
                var edge = edges[i];
                int f = indexById[edge.From];
                int t = indexById[edge.To];
                edgeFromIdx[i] = f;
                edgeToIdx[i] = t;
                outStart[f + 1]++;
                inStart[t + 1]++;
            }
            for (int i = 0; i < nodeCount; i++)
            {
                inStart[i + 1] += inStart[i];
                outStart[i + 1] += outStart[i];
            }
            var inEdges = new Edge[edgeCount];
            var outEdges = new Edge[edgeCount];
            var inCursor = new int[nodeCount];
            var outCursor = new int[nodeCount];
            Array.Copy(inStart, inCursor, nodeCount);
            Array.Copy(outStart, outCursor, nodeCount);
            for (int i = 0; i < edgeCount; i++)
            {
                var edge = edges[i];
                outEdges[outCursor[edgeFromIdx[i]]++] = edge;
                inEdges[inCursor[edgeToIdx[i]]++] = edge;
            }
            var g = new Graph
            {
                Nodes = nodes,
                Edges = edges,
                Snapshot = original.Snapshot,
                Options = original.Options,
                ById = byId,
                IndexById = indexById,
                InEdges = inEdges,
                OutEdges = outEdges,
                InStart = inStart,
                OutStart = outStart,
                Returns = original.Returns,
                HasOutsideX = original.HasOutsideX,
                OutsideXNodes = original.OutsideXNodes,
                Topological = new List<Node>(nodeCount)
            };
            if (edgeCount == 0)
            {
                for (int i = 0; i < nodeCount; i++) g.Topological.Add(nodes[i]);
                graph = g;
                return true;
            }
            var remaining = new int[nodeCount];
            var ready = new PriorityQueue<int, int>(nodeCount);
            for (int i = 0; i < nodeCount; i++)
            {
                int deg = inStart[i + 1] - inStart[i];
                remaining[i] = deg;
                if (deg == 0) ready.Enqueue(i, i);
            }
            while (ready.Count > 0)
            {
                int index = ready.Dequeue();
                g.Topological.Add(nodes[index]);
                int end = outStart[index + 1];
                for (int pos = outStart[index]; pos < end; pos++)
                {
                    int toIdx = indexById[outEdges[pos].To];
                    if (--remaining[toIdx] == 0) ready.Enqueue(toIdx, toIdx);
                }
            }
            graph = g;
            return true;
        }

        private static bool Fail(string message, out string diagnostic) { diagnostic = message; return false; }
    }
}
