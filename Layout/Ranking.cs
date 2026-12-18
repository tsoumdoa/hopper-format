using System;
using System.Collections.Generic;
using System.Linq;

namespace HopperFormat.Layout
{
    internal static class Ranking
    {
        // X can change independently in each island. It must never break a
        // vertical ordering tie or choose which connected island owns orphans.
        private static int CompareIslands(List<Node> a, List<Node> b)
        {
            double ay = double.PositiveInfinity;
            Guid aId = Guid.Empty;
            for (int i = 0; i < a.Count; i++)
            {
                var n = a[i];
                double y = n.CurrentTop.Y;
                if (y < ay || (y == ay && n.Id.CompareTo(aId) < 0)) { ay = y; aId = n.Id; }
            }
            double by = double.PositiveInfinity;
            Guid bId = Guid.Empty;
            for (int i = 0; i < b.Count; i++)
            {
                var n = b[i];
                double y = n.CurrentTop.Y;
                if (y < by || (y == by && n.Id.CompareTo(bId) < 0)) { by = y; bId = n.Id; }
            }
            int c = ay.CompareTo(by);
            return c != 0 ? c : aId.CompareTo(bId);
        }

        private static bool ParamLike(Node n) => n.Kind == NodeKind.Param || n.ParamRole;

        internal static List<List<Node>> Assign(Graph graph, out Dictionary<Guid, int> ranks, bool recoverColumns = false)
            => Assign(graph, out ranks, out _, recoverColumns);

        internal static List<List<Node>> Assign(Graph graph, out Dictionary<Guid, int> ranks, out bool hasOrphans, bool recoverColumns = false)
        {
            int nodeCount = graph.Nodes.Length;
            var assigned = new Dictionary<Guid, int>(nodeCount);
            ranks = assigned;
            var islands = new List<List<Node>>();
            var orphans = new List<Node>();
            hasOrphans = false;

            if (graph.Edges.Length == 0)
            {
                for (int i = 0; i < nodeCount; i++)
                {
                    var node = graph.Nodes[i];
                    assigned[node.Id] = 0;
                    orphans.Add(node);
                }
                if (orphans.Count > 0) islands.Add(orphans);
                return islands;
            }

            var islandOf = new int[nodeCount];
            Array.Fill(islandOf, -1);
            var queue = new Queue<int>();
            var indexById = graph.IndexById;
            var inEdges = graph.InEdges;
            var outEdges = graph.OutEdges;
            var inStart = graph.InStart;
            var outStart = graph.OutStart;
            var nodes = graph.Nodes;

            for (int i = 0; i < nodeCount; i++)
            {
                if (inStart[i + 1] - inStart[i] + outStart[i + 1] - outStart[i] == 0)
                {
                    orphans.Add(nodes[i]);
                    continue;
                }
                if (islandOf[i] >= 0) continue;
                int islandIdx = islands.Count;
                var members = new List<Node>();
                islandOf[i] = islandIdx;
                queue.Enqueue(i);
                while (queue.Count > 0)
                {
                    int cur = queue.Dequeue();
                    members.Add(nodes[cur]);
                    int inEnd = inStart[cur + 1];
                    for (int e = inStart[cur]; e < inEnd; e++)
                    {
                        int fromIdx = indexById[inEdges[e].From];
                        if (islandOf[fromIdx] < 0) { islandOf[fromIdx] = islandIdx; queue.Enqueue(fromIdx); }
                    }
                    int outEnd = outStart[cur + 1];
                    for (int e = outStart[cur]; e < outEnd; e++)
                    {
                        int toIdx = indexById[outEdges[e].To];
                        if (islandOf[toIdx] < 0) { islandOf[toIdx] = islandIdx; queue.Enqueue(toIdx); }
                    }
                }
                members.Sort(Graph.CompareNodes);
                islands.Add(members);
            }

            if (islands.Count == 0)
            {
                for (int i = 0; i < orphans.Count; i++) assigned[orphans[i].Id] = 0;
                if (orphans.Count > 0) islands.Add(orphans);
                return islands;
            }

            hasOrphans = orphans.Count > 0;

            HashSet<Guid> externalInputs = null;
            if (graph.Options.ReturnConstraint && graph.Snapshot.Inbound.Count > 0)
            {
                var inbound = graph.Snapshot.Inbound;
                externalInputs = new HashSet<Guid>(inbound.Count);
                for (int i = 0; i < inbound.Count; i++) externalInputs.Add(inbound[i].Node);
            }

            // Bucket topological order per island in a single O(N) pass.
            var topoByIsland = new List<int>[islands.Count];
            for (int k = 0; k < islands.Count; k++) topoByIsland[k] = new List<int>(islands[k].Count);
            var topo = graph.Topological;
            for (int i = 0; i < topo.Count; i++)
            {
                int idx = indexById[topo[i].Id];
                int isl = islandOf[idx];
                if (isl >= 0) topoByIsland[isl].Add(idx);
            }

            var rankByIdx = new int[nodeCount];
            var pinned = new bool[nodeCount];
            bool returnConstraint = graph.Options.ReturnConstraint;
            for (int isl = 0; isl < islands.Count; isl++)
            {
                var order = topoByIsland[isl];
                int maximum = 0;
                for (int i = 0; i < order.Count; i++)
                {
                    int idx = order[i];
                    int rank = 0;
                    int inEnd = inStart[idx + 1];
                    for (int e = inStart[idx]; e < inEnd; e++)
                    {
                        int r = rankByIdx[indexById[inEdges[e].From]] + 1;
                        if (r > rank) rank = r;
                    }
                    rankByIdx[idx] = rank;
                    if (rank > maximum) maximum = rank;
                }
                if (returnConstraint)
                {
                    for (int i = 0; i < order.Count; i++)
                    {
                        int idx = order[i];
                        var next = nodes[idx];
                        if (outStart[idx] == outStart[idx + 1] &&
                            (graph.Returns.Contains(next.Id) || (ParamLike(next) && inStart[idx] < inStart[idx + 1])))
                        {
                            rankByIdx[idx] = maximum;
                            pinned[idx] = true;
                        }
                    }
                }
                for (int i = order.Count - 1; i >= 0; i--)
                {
                    int idx = order[i];
                    int outS = outStart[idx], outE = outStart[idx + 1];
                    if (outS == outE || pinned[idx]) continue;
                    var next = nodes[idx];
                    if (graph.Returns.Contains(next.Id)) continue;
                    if (returnConstraint && ParamLike(next) && inStart[idx] == inStart[idx + 1] &&
                        externalInputs != null && externalInputs.Contains(next.Id)) continue;
                    int minTo = int.MaxValue;
                    for (int e = outS; e < outE; e++)
                    {
                        int r = rankByIdx[indexById[outEdges[e].To]];
                        if (r < minTo) minTo = r;
                    }
                    rankByIdx[idx] = minTo - 1;
                }
                for (int i = 0; i < order.Count; i++)
                {
                    int idx = order[i];
                    assigned[nodes[idx].Id] = rankByIdx[idx];
                }
            }

            islands.Sort((a, b) => {
                int c = b.Count.CompareTo(a.Count);
                return c != 0 ? c : CompareIslands(a, b);
            });
            var main = islands[0];
            if (orphans.Count > 0)
            {
                bool[] rankGroupsOnly = null;
                if (recoverColumns)
                {
                    int maxRank = 0;
                    for (int i = 0; i < main.Count; i++)
                    {
                        int r = assigned[main[i].Id];
                        if (r > maxRank) maxRank = r;
                    }
                    rankGroupsOnly = new bool[maxRank + 1];
                    Array.Fill(rankGroupsOnly, true);
                    for (int i = 0; i < main.Count; i++)
                    {
                        var m = main[i];
                        if (!Placement.PureGroup(m)) rankGroupsOnly[assigned[m.Id]] = false;
                    }
                }
                for (int o = 0; o < orphans.Count; o++)
                {
                    var orphan = orphans[o];
                    Node nearest = null;
                    double nearestDist = double.PositiveInfinity;
                    for (int i = 0; i < main.Count; i++)
                    {
                        var n = main[i];
                        double d = Math.Abs(n.CurrentTop.X - orphan.CurrentTop.X);
                        if (nearest == null || d < nearestDist || (d == nearestDist && Graph.CompareNodes(n, nearest) < 0))
                        {
                            nearest = n;
                            nearestDist = d;
                        }
                    }
                    if (recoverColumns)
                    {
                        // A wide orphan can be farther from its column's real nodes on
                        // the left after right alignment. Recover a formatted column
                        // by its common right edge, or left edge for group-only columns.
                        // The caller must verify the complete rounded geometry.
                        bool orphanPureGroup = Placement.PureGroup(orphan);
                        double orphanAlign = Placement.AlignEdge(orphan);
                        Node aligned = null;
                        double alignedDist = double.PositiveInfinity;
                        for (int i = 0; i < main.Count; i++)
                        {
                            var n = main[i];
                            bool groupsOnly = orphanPureGroup && rankGroupsOnly[assigned[n.Id]];
                            double d = Math.Abs(n.CurrentTop.X - orphan.CurrentTop.X +
                                (groupsOnly ? 0 : Placement.AlignEdge(n) - orphanAlign));
                            if (d < 1 && (aligned == null || d < alignedDist || (d == alignedDist && Graph.CompareNodes(n, aligned) < 0)))
                            {
                                aligned = n;
                                alignedDist = d;
                            }
                        }
                        if (aligned != null) nearest = aligned;
                    }
                    assigned[orphan.Id] = assigned[nearest.Id];
                }
                // Orphans do not influence the main-island choice or one another's ranks.
                main.AddRange(orphans);
                main.Sort(Graph.CompareNodes);
            }
            if (islands.Count > 2)
                islands.Sort(1, islands.Count - 1, Comparer<List<Node>>.Create(CompareIslands));
            return islands;
        }
    }
}
