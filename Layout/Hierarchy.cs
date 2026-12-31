using System;
using System.Collections.Generic;
using System.Linq;

namespace HopperFormat.Layout
{
    public sealed class NonNodeMember
    {
        public Guid Id { get; set; }
        public string Label { get; set; } = string.Empty;
        public Box Bounds { get; set; }
        public Vec2 PivotOffset { get; set; }
    }

    public sealed class HierarchyGroup
    {
        public Guid Id { get; set; }
        // Complete message description supplied by the host, including any quotes.
        public string Label { get; set; } = string.Empty;
        public IReadOnlyList<Node> Nodes { get; set; } = Array.Empty<Node>();
        public IReadOnlyList<HierarchyGroup> Children { get; set; } = Array.Empty<HierarchyGroup>();
        public IReadOnlyList<NonNodeMember> NonNodes { get; set; } = Array.Empty<NonNodeMember>();
        public Padding Padding { get; set; }
        // When set, a parent measures this group as its content envelope grown by
        // this padding instead of its own box. Grasshopper does this for blob
        // outlines, which may bulge past the parent's box.
        public Padding? MemberPadding { get; set; }
        // Balloon width and total height above the raw box, including its pointer.
        public Vec2 TagSize { get; set; }
        public bool Locked { get; set; }
    }

    public sealed class HierarchySnapshot
    {
        // Selected roots only. The host validates ownership against unselected groups too.
        public IReadOnlyList<HierarchyGroup> Groups { get; set; } = Array.Empty<HierarchyGroup>();
        public IReadOnlyList<Node> LooseNodes { get; set; } = Array.Empty<Node>();
        public IReadOnlyList<Edge> Edges { get; set; } = Array.Empty<Edge>();
        public IReadOnlyList<ExternalInbound> Inbound { get; set; } = Array.Empty<ExternalInbound>();
        public IReadOnlyList<ExternalOutbound> Outbound { get; set; } = Array.Empty<ExternalOutbound>();
        public Options Options { get; set; } = new Options();
    }

    public static class HierarchySolver
    {
        public static Result Solve(HierarchySnapshot snapshot)
        {
            try
            {
                if (snapshot != null && snapshot.Groups != null && snapshot.Groups.Count == 0)
                {
                    return LayoutSolver.Solve(new Snapshot { Nodes = snapshot.LooseNodes, Edges = snapshot.Edges,
                        Inbound = snapshot.Inbound, Outbound = snapshot.Outbound, Options = snapshot.Options });
                }
                return new Run(snapshot).Solve();
            }
            catch (HierarchyFailure error) { return new Result { Diagnostic = error.Message, FailureKind = error.Kind }; }
            catch (Exception error) { return new Result { Diagnostic = error.Message, FailureKind = FailureKind.Other }; }
        }

        private sealed class HierarchyFailure : InvalidOperationException
        {
            internal readonly FailureKind Kind;
            internal HierarchyFailure(FailureKind kind, string message) : base(message) { Kind = kind; }
        }

        private sealed class Unit
        {
            internal Node Node;
            internal HashSet<Guid> Members;
            internal Dictionary<(Guid, int), int> Inputs = new Dictionary<(Guid, int), int>();
            internal Dictionary<(Guid, int), int> Outputs = new Dictionary<(Guid, int), int>();
        }

        private sealed class Run
        {
            private readonly HierarchySnapshot snapshot;
            private readonly Dictionary<Guid, Node> nodes = new Dictionary<Guid, Node>();
            private readonly Dictionary<Guid, NonNodeMember> nonNodes = new Dictionary<Guid, NonNodeMember>();
            private readonly Dictionary<Guid, HierarchyGroup> groups = new Dictionary<Guid, HierarchyGroup>();
            private readonly Dictionary<Guid, HashSet<Guid>> members = new Dictionary<Guid, HashSet<Guid>>();
            private readonly Dictionary<Guid, List<Guid[]>> owners = new Dictionary<Guid, List<Guid[]>>();
            private readonly Dictionary<Guid, Vec2> tops = new Dictionary<Guid, Vec2>();
            private readonly Dictionary<Guid, Box> boxes = new Dictionary<Guid, Box>();
            private readonly Dictionary<Guid, Box> curContentBoxes = new Dictionary<Guid, Box>();
            private readonly Dictionary<Guid, Box> originalBoxes = new Dictionary<Guid, Box>();
            private readonly Dictionary<Guid, Box> origContentBoxes = new Dictionary<Guid, Box>();
            private readonly Dictionary<Guid, bool> labelGroupCache = new Dictionary<Guid, bool>();
            private readonly HashSet<Guid> taggedSubtrees = new HashSet<Guid>();
            private readonly Dictionary<Guid, bool> seeThroughCache = new Dictionary<Guid, bool>();
            private readonly Dictionary<Guid, Guid[]> physicalIdsCache = new Dictionary<Guid, Guid[]>();
            private readonly Dictionary<Guid, HierarchyGroup[]> measurableChildrenCache = new Dictionary<Guid, HierarchyGroup[]>();
            private readonly Dictionary<Guid, List<Edge>> edgesByFrom = new Dictionary<Guid, List<Edge>>();
            private readonly Dictionary<Guid, List<Edge>> edgesByTo = new Dictionary<Guid, List<Edge>>();
            private readonly Dictionary<Guid, List<ExternalInbound>> inboundByNode = new Dictionary<Guid, List<ExternalInbound>>();
            private readonly Dictionary<Guid, List<ExternalOutbound>> outboundByNode = new Dictionary<Guid, List<ExternalOutbound>>();
            private readonly List<string> log = new List<string>();
            private readonly List<string> notices = new List<string>();
            private readonly HashSet<Guid> dissolved = new HashSet<Guid>();
            private readonly Dictionary<Guid, int> depths = new Dictionary<Guid, int>();
            private readonly HashSet<Guid> excluded = new HashSet<Guid>();
            private bool unstable;
            private int rounds, noteOverlaps;

            internal Run(HierarchySnapshot snapshot)
            {
                this.snapshot = snapshot ?? throw new InvalidOperationException("Missing hierarchy snapshot.");
                if (snapshot.Groups == null || snapshot.LooseNodes == null || snapshot.Edges == null ||
                    snapshot.Inbound == null || snapshot.Outbound == null || snapshot.Options == null)
                    throw new InvalidOperationException("Hierarchy collections and options must be present.");
                for (int i = 0; i < snapshot.Groups.Count; i++)
                    if (snapshot.Groups[i] == null) throw new InvalidOperationException("Null hierarchy group.");
                foreach (var group in snapshot.Groups.OrderBy(g => g.Id)) Collect(group, Array.Empty<Guid>());
                foreach (var node in snapshot.LooseNodes.OrderBy(n => n == null ? Guid.Empty : n.Id)) AddNode(node);
                if (excluded.Count > 0)
                {
                    this.snapshot = new HierarchySnapshot { Groups = snapshot.Groups, LooseNodes = snapshot.LooseNodes.Where(n => !excluded.Contains(n.Id)).ToArray(),
                        Edges = snapshot.Edges.Where(e => e == null || !excluded.Contains(e.From) && !excluded.Contains(e.To)).ToArray(),
                        Inbound = snapshot.Inbound.Where(e => e == null || !excluded.Contains(e.Node)).ToArray(),
                        Outbound = snapshot.Outbound.Where(e => e == null || !excluded.Contains(e.Node)).ToArray(), Options = snapshot.Options };
                    snapshot = this.snapshot;
                }

                // Precompute immutable group metadata.
                foreach (var pair in groups)
                {
                    var g = pair.Value;
                    var m = members[g.Id];
                    int nodeCount = 0;
                    foreach (var id in m)
                        if (nodes.ContainsKey(id)) { nodeCount++; if (nodeCount > 1) break; }
                    labelGroupCache[g.Id] = nodeCount == 1;
                }

                var sharedObj = new Dictionary<Guid, bool>(owners.Count);
                foreach (var entry in owners)
                {
                    var paths = entry.Value;
                    bool isShared = false;
                    if (paths.Count > 1)
                    {
                        if (nonNodes.ContainsKey(entry.Key) && !CompatibleNoteOwners(paths))
                            throw new HierarchyFailure(FailureKind.Overlap, "Overlapping membership for '" + Label(entry.Key) + "'.");
                        for (int i = 0; i < paths.Count; i++)
                            for (int j = i + 1; j < paths.Count; j++)
                            {
                                var pa = paths[i];
                                var pb = paths[j];
                                if (!isShared && !IsPrefix(pa, pb) && !IsPrefix(pb, pa)) isShared = true;
                                if (!NonLabelPrefixCompatible(pa, pb))
                                    throw new HierarchyFailure(FailureKind.Overlap, "Overlapping membership for '" + Label(entry.Key) + "'.");
                            }
                    }
                    sharedObj[entry.Key] = isShared;
                }

                foreach (var pair in groups)
                {
                    var g = pair.Value;
                    var m = members[g.Id];
                    if (!labelGroupCache[g.Id])
                    {
                        seeThroughCache[g.Id] = false;
                    }
                    else
                    {
                        bool hasNonNode = false, hasShared = false;
                        foreach (var id in m)
                        {
                            if (!hasNonNode && nonNodes.ContainsKey(id)) hasNonNode = true;
                            if (!hasShared && sharedObj[id]) hasShared = true;
                        }
                        seeThroughCache[g.Id] = (!hasNonNode && !taggedSubtrees.Contains(g.Id)) || hasShared;
                    }

                    // Cache measurable children and direct physical ids.
                    var mChildren = new List<HierarchyGroup>(g.Children.Count);
                    HashSet<Guid> indirect = null;
                    for (int i = 0; i < g.Children.Count; i++)
                    {
                        var child = g.Children[i];
                        var cm = members[child.Id];
                        if (cm.Count > 0) mChildren.Add(child);
                        if (cm.Count > 0)
                        {
                            indirect ??= new HashSet<Guid>();
                            indirect.UnionWith(cm);
                        }
                    }
                    measurableChildrenCache[g.Id] = mChildren.Count == 0 ? Array.Empty<HierarchyGroup>() : mChildren.ToArray();
                    var phys = new List<Guid>(g.Nodes.Count + g.NonNodes.Count);
                    var seenPhys = new HashSet<Guid>();
                    for (int i = 0; i < g.Nodes.Count; i++)
                    {
                        var id = g.Nodes[i].Id;
                        if (!excluded.Contains(id) && (indirect == null || !indirect.Contains(id)) && seenPhys.Add(id)) phys.Add(id);
                    }
                    for (int i = 0; i < g.NonNodes.Count; i++)
                    {
                        var id = g.NonNodes[i].Id;
                        if (!excluded.Contains(id) && (indirect == null || !indirect.Contains(id)) && seenPhys.Add(id)) phys.Add(id);
                    }
                    physicalIdsCache[g.Id] = phys.Count == 0 ? Array.Empty<Guid>() : phys.ToArray();
                }

                // Validate the original port-level DAG before contraction.
                var flat = new Snapshot { Nodes = nodes.Values.ToArray(), Edges = snapshot.Edges,
                    Inbound = snapshot.Inbound, Outbound = snapshot.Outbound, Options = snapshot.Options };
                if (!Graph.TryCreate(flat, out _, out var diagnostic, out var failure, computeTopological: false))
                    throw new HierarchyFailure(failure, diagnostic);

                // Index edges and external wires once by endpoint node.
                for (int i = 0; i < snapshot.Edges.Count; i++)
                {
                    var e = snapshot.Edges[i];
                    if (!edgesByFrom.TryGetValue(e.From, out var fromList)) edgesByFrom.Add(e.From, fromList = new List<Edge>());
                    fromList.Add(e);
                    if (!edgesByTo.TryGetValue(e.To, out var toList)) edgesByTo.Add(e.To, toList = new List<Edge>());
                    toList.Add(e);
                }
                for (int i = 0; i < snapshot.Inbound.Count; i++)
                {
                    var e = snapshot.Inbound[i];
                    if (!inboundByNode.TryGetValue(e.Node, out var list)) inboundByNode.Add(e.Node, list = new List<ExternalInbound>());
                    list.Add(e);
                }
                for (int i = 0; i < snapshot.Outbound.Count; i++)
                {
                    var e = snapshot.Outbound[i];
                    if (!outboundByNode.TryGetValue(e.Node, out var list)) outboundByNode.Add(e.Node, list = new List<ExternalOutbound>());
                    list.Add(e);
                }

                foreach (var node in nodes.Values) tops.Add(node.Id, node.CurrentTop);
                foreach (var item in nonNodes.Values)
                {
                    var b = item.Bounds;
                    if (!Graph.Finite(b.X) || !Graph.Finite(b.Y) || !Graph.Finite(b.Width) || !Graph.Finite(b.Height) ||
                        b.Width <= 0 || b.Height <= 0 || !Graph.Finite(item.PivotOffset.X) || !Graph.Finite(item.PivotOffset.Y))
                        throw new InvalidOperationException("Invalid bounds for '" + item.Label + "'.");
                    tops.Add(item.Id, new Vec2(b.X, b.Y));
                }
                for (int i = 0; i < snapshot.Groups.Count; i++) OriginalBox(snapshot.Groups[i]);
            }

            private static bool IsPrefix(Guid[] a, Guid[] b)
            {
                if (a.Length > b.Length) return false;
                for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
                return true;
            }

            private bool CompatibleNoteOwners(List<Guid[]> paths)
            {
                // A note in a label follows its node. Every other owner must
                // contain that node or be a child of a label on the same node.
                Guid? anchor = null;
                var labelChildren = new HashSet<Guid>();
                foreach (var path in paths)
                {
                    bool inLabel = false;
                    foreach (var id in path)
                    {
                        if (inLabel) { labelChildren.Add(id); continue; }
                        if (!labelGroupCache[id]) continue;
                        var node = SingleNodeId(groups[id]);
                        if (anchor.HasValue && anchor.Value != node) return false;
                        anchor = node;
                        inLabel = true;
                    }
                }
                if (!anchor.HasValue) return true;
                foreach (var path in paths)
                    foreach (var id in path)
                        if (!labelChildren.Contains(id) && !members[id].Contains(anchor.Value)) return false;
                return true;
            }

            private bool NonLabelPrefixCompatible(Guid[] a, Guid[] b)
            {
                // For a shared child, compare the paths to its parents. The
                // child itself cannot be an independent owner of its contents.
                int endA = a.Length, endB = b.Length;
                while (endA > 0 && endB > 0 && a[endA - 1] == b[endB - 1]) { endA--; endB--; }
                int ia = 0, ib = 0;
                while (true)
                {
                    while (ia < endA && labelGroupCache[a[ia]]) ia++;
                    while (ib < endB && labelGroupCache[b[ib]]) ib++;
                    if (ia >= endA || ib >= endB) return true;
                    if (a[ia] != b[ib]) return false;
                    ia++; ib++;
                }
            }

            private string Label(Guid id) => nodes.TryGetValue(id, out var n) ? n.Label : nonNodes[id].Label;
            private void AddNode(Node n)
            {
                if (n == null) throw new InvalidOperationException("Null hierarchy node.");
                if (Graph.Finite(n.Width) && Graph.Finite(n.Height) && (n.Width <= 0 || n.Height <= 0))
                {
                    if (excluded.Add(n.Id)) log.Add("Skipped node '" + n.Label + "': empty bounds after layout");
                    return;
                }
                if (nonNodes.ContainsKey(n.Id) || groups.ContainsKey(n.Id)) throw new InvalidOperationException("Duplicate object identifier.");
                if (!nodes.ContainsKey(n.Id)) nodes.Add(n.Id, n);
            }
            private HashSet<Guid> Collect(HierarchyGroup group, Guid[] path)
            {
                if (group == null) throw new InvalidOperationException("Null hierarchy group.");
                if (group.Nodes == null || group.NonNodes == null || group.Children == null)
                    throw new InvalidOperationException(group.Label + ": invalid members.");
                for (int i = 0; i < group.Children.Count; i++)
                    if (group.Children[i] == null) throw new InvalidOperationException(group.Label + ": invalid members.");
                for (int i = 0; i < group.NonNodes.Count; i++)
                    if (group.NonNodes[i] == null) throw new InvalidOperationException(group.Label + ": invalid members.");
                for (int i = 0; i < path.Length; i++)
                    if (path[i] == group.Id) throw new InvalidOperationException(group.Label + ": group membership cycle.");
                var next = new Guid[path.Length + 1];
                Array.Copy(path, next, path.Length);
                next[path.Length] = group.Id;
                // Capture reuses a label or note group when two parents reference it.
                // Register the full path to each direct member on every visit.
                // Flattening the shared subtree here loses the common suffix.
                if (groups.TryGetValue(group.Id, out var previous) && ReferenceEquals(previous, group)
                    && members.TryGetValue(group.Id, out var shared) && shared.Count(nodes.ContainsKey) <= 1)
                {
                    foreach (var node in group.Nodes)
                        if (!excluded.Contains(node.Id)) Own(node.Id, next);
                    foreach (var note in group.NonNodes) Own(note.Id, next);
                    foreach (var child in group.Children) Collect(child, next);
                    return shared;
                }
                if (groups.ContainsKey(group.Id) || nodes.ContainsKey(group.Id) || nonNodes.ContainsKey(group.Id))
                    throw new InvalidOperationException(group.Label + ": duplicate group identifier.");
                if (group.Locked) throw new HierarchyFailure(FailureKind.Locked, group.Label + ": Selection belongs to locked group.");
                var p = group.Padding;
                if (!Graph.Finite(p.Left) || p.Left < 0 || !Graph.Finite(p.Top) || p.Top < 0 ||
                    !Graph.Finite(p.Right) || p.Right < 0 || !Graph.Finite(p.Bottom) || p.Bottom < 0)
                    throw new InvalidOperationException(group.Label + ": invalid padding.");
                if (group.MemberPadding is Padding m && (!Graph.Finite(m.Left) || m.Left < 0 || !Graph.Finite(m.Top) || m.Top < 0 ||
                    !Graph.Finite(m.Right) || m.Right < 0 || !Graph.Finite(m.Bottom) || m.Bottom < 0))
                    throw new InvalidOperationException(group.Label + ": invalid member padding.");
                if (!Graph.Finite(group.TagSize.X) || group.TagSize.X < 0 || !Graph.Finite(group.TagSize.Y) || group.TagSize.Y < 0)
                    throw new InvalidOperationException(group.Label + ": invalid tag size.");
                groups.Add(group.Id, group);
                depths.Add(group.Id, path.Length);
                var ids = new HashSet<Guid>();
                foreach (var n in group.Nodes.OrderBy(n => n == null ? Guid.Empty : n.Id))
                {
                    AddNode(n);
                    if (!excluded.Contains(n.Id)) { ids.Add(n.Id); Own(n.Id, next); }
                }
                for (int i = 0; i < group.NonNodes.Count; i++)
                {
                    var item = group.NonNodes[i];
                    if (nodes.ContainsKey(item.Id) || groups.ContainsKey(item.Id)) throw new InvalidOperationException("Duplicate object identifier.");
                    if (!nonNodes.ContainsKey(item.Id)) nonNodes.Add(item.Id, item);
                    ids.Add(item.Id); Own(item.Id, next);
                }
                foreach (var child in group.Children.OrderBy(g => g.Id)) ids.UnionWith(Collect(child, next));
                if (ids.Count > 0 && ((group.TagSize.X > 0 && group.TagSize.Y > 0) || group.Children.Any(c => taggedSubtrees.Contains(c.Id))))
                    taggedSubtrees.Add(group.Id);
                members.Add(group.Id, ids);
                return ids;
            }
            private void Own(Guid id, Guid[] path)
            {
                if (!owners.TryGetValue(id, out var list)) owners.Add(id, list = new List<Guid[]>());
                list.Add(path);
            }
            // Ownership: a single-node group never creates a second layout owner.
            private bool LabelGroup(HierarchyGroup group) => labelGroupCache[group.Id];
            // Layout: a label is see-through only while its node's footprint is its whole
            // visible content. Notes or a name tag give it a footprint of its own,
            // so it reserves its box like a real group, unless a member also belongs
            // to an unrelated group: that space is not the label's alone, so it follows
            // its node instead.
            private bool SeeThrough(HierarchyGroup group) => seeThroughCache[group.Id];
            private Box ObjectBox(Guid id, bool original = false)
            {
                var t = tops[id];
                if (original && nodes.TryGetValue(id, out var old) && old.CurrentSize is Vec2 size) return new Box(t.X, t.Y, size.X, size.Y);
                return nodes.TryGetValue(id, out var n) ? new Box(t.X, t.Y, n.Width, n.Height) :
                    new Box(t.X, t.Y, nonNodes[id].Bounds.Width, nonNodes[id].Bounds.Height);
            }
            private static Box Envelope(List<Box> b)
            {
                if (b.Count == 0) throw new InvalidOperationException("Group has no measurable members.");
                var first = b[0];
                double x = first.X, y = first.Y, r = first.Right, bot = first.Bottom;
                for (int i = 1; i < b.Count; i++)
                {
                    var cur = b[i];
                    if (cur.X < x) x = cur.X;
                    if (cur.Y < y) y = cur.Y;
                    if (cur.Right > r) r = cur.Right;
                    if (cur.Bottom > bot) bot = cur.Bottom;
                }
                return new Box(x, y, r - x, bot - y);
            }
            private static Box Pad(Box b, Padding p) => new Box(b.X - p.Left, b.Y - p.Top,
                b.Width + p.Left + p.Right, b.Height + p.Top + p.Bottom);
            private Box OriginalBox(HierarchyGroup g)
            {
                var children = measurableChildrenCache[g.Id];
                for (int i = 0; i < children.Length; i++) OriginalBox(children[i]);
                if (members[g.Id].Count == 0) return default;
                var content = Content(g, originalBoxes, origContentBoxes, true);
                origContentBoxes[g.Id] = content;
                return originalBoxes[g.Id] = Pad(content, g.Padding);
            }
            // The envelope a group's padding is measured against: its physical
            // members plus each child as its parent sees it.
            private Box Content(HierarchyGroup g, Dictionary<Guid, Box> source, Dictionary<Guid, Box> contentSource, bool original = false)
            {
                var phys = physicalIdsCache[g.Id];
                var children = measurableChildrenCache[g.Id];
                if (phys.Length == 0 && children.Length == 0) throw new InvalidOperationException("Group has no measurable members.");
                double x = double.PositiveInfinity, y = double.PositiveInfinity;
                double r = double.NegativeInfinity, bot = double.NegativeInfinity;
                for (int i = 0; i < phys.Length; i++)
                {
                    var b = ObjectBox(phys[i], original);
                    if (b.X < x) x = b.X;
                    if (b.Y < y) y = b.Y;
                    if (b.Right > r) r = b.Right;
                    if (b.Bottom > bot) bot = b.Bottom;
                }
                for (int i = 0; i < children.Length; i++)
                {
                    var c = children[i];
                    var b = c.MemberPadding is Padding p ? Pad(contentSource[c.Id], p) : source[c.Id];
                    if (b.X < x) x = b.X;
                    if (b.Y < y) y = b.Y;
                    if (b.Right > r) r = b.Right;
                    if (b.Bottom > bot) bot = b.Bottom;
                }
                return new Box(x, y, r - x, bot - y);
            }
            private Box ComputeFootprint(HierarchyGroup g, Dictionary<Guid, Box> footprints)
            {
                if (footprints.TryGetValue(g.Id, out var cached)) return cached;
                // See-through labels retain their node's layout role and reserve no tag.
                var b = GroupFootprint.IncludeTag(boxes[g.Id], SeeThrough(g) ? default : g.TagSize);
                var children = measurableChildrenCache[g.Id];
                for (int i = 0; i < children.Length; i++)
                    b = GroupFootprint.Union(b, ComputeFootprint(children[i], footprints));
                return footprints[g.Id] = b;
            }
            private Box Footprint(HierarchyGroup g)
            {
                // See-through labels retain their node's layout role and reserve no tag.
                var b = GroupFootprint.IncludeTag(boxes[g.Id], SeeThrough(g) ? default : g.TagSize);
                var children = measurableChildrenCache[g.Id];
                for (int i = 0; i < children.Length; i++)
                    b = GroupFootprint.Union(b, Footprint(children[i]));
                return b;
            }
            private void CollectLayoutChildren(HierarchyGroup g, List<HierarchyGroup> result)
            {
                var children = measurableChildrenCache[g.Id];
                for (int i = 0; i < children.Length; i++)
                {
                    var c = children[i];
                    if (dissolved.Contains(c.Id)) CollectLayoutChildren(c, result);
                    else result.Add(c);
                }
            }
            private List<HierarchyGroup> LayoutChildren(HierarchyGroup g)
            {
                var result = new List<HierarchyGroup>();
                CollectLayoutChildren(g, result);
                return result;
            }
            private List<HierarchyGroup> RealChildren(HierarchyGroup g)
            {
                var layout = LayoutChildren(g);
                if (layout.Count == 0) return layout;
                var result = new List<HierarchyGroup>(layout.Count);
                for (int i = 0; i < layout.Count; i++)
                    if (!SeeThrough(layout[i])) result.Add(layout[i]);
                return result;
            }
            private void CollectLayoutPhysicalIds(HierarchyGroup g, HashSet<Guid> result)
            {
                var phys = physicalIdsCache[g.Id];
                for (int i = 0; i < phys.Length; i++) result.Add(phys[i]);
                for (int i = 0; i < g.Children.Count; i++)
                {
                    var c = g.Children[i];
                    if (dissolved.Contains(c.Id)) CollectLayoutPhysicalIds(c, result);
                }
            }
            private List<Guid> DirectIds(HierarchyGroup g, List<HierarchyGroup> realChildren)
            {
                HashSet<Guid> childIds = null;
                if (realChildren.Count > 0)
                {
                    childIds = new HashSet<Guid>();
                    for (int i = 0; i < realChildren.Count; i++) childIds.UnionWith(members[realChildren[i].Id]);
                }
                var m = members[g.Id];
                var result = new List<Guid>(m.Count);
                foreach (var id in m)
                    if (childIds == null || !childIds.Contains(id)) result.Add(id);
                result.Sort();
                return result;
            }

            // Dissolution changes only the layout tree. Visible boxes still follow
            // the original membership tree, including all padding and label boxes.
            private void DissolveCycles()
            {
                if (snapshot.Edges.Count == 0) return;
                while (true)
                {
                    var candidates = new List<(HierarchyGroup Child, HierarchyGroup Parent)>();
                    foreach (var parent in groups.Values)
                    {
                        if (dissolved.Contains(parent.Id)) continue;
                        var children = RealChildren(parent);
                        if (children.Count == 0) continue;
                        var parentMembers = members[parent.Id];
                        var owner = new Dictionary<Guid, Guid>(parentMembers.Count);
                        foreach (var id in parentMembers) owner[id] = id;
                        for (int i = 0; i < children.Count; i++)
                        {
                            var cid = children[i].Id;
                            foreach (var id in members[cid]) owner[id] = cid;
                        }
                        var adj = new Dictionary<Guid, HashSet<Guid>>();
                        foreach (var id in parentMembers)
                        {
                            if (!edgesByFrom.TryGetValue(id, out var outs)) continue;
                            var fromOwner = owner[id];
                            for (int i = 0; i < outs.Count; i++)
                            {
                                var e = outs[i];
                                if (!owner.TryGetValue(e.To, out var toOwner) || fromOwner == toOwner) continue;
                                if (!adj.TryGetValue(fromOwner, out var set)) adj.Add(fromOwner, set = new HashSet<Guid>());
                                set.Add(toOwner);
                            }
                        }
                        if (adj.Count == 0) continue;
                        var seen = new HashSet<Guid>();
                        var queue = new Queue<Guid>();
                        for (int i = 0; i < children.Count; i++)
                        {
                            var child = children[i];
                            if (!adj.TryGetValue(child.Id, out var firstNeighbors)) continue;
                            seen.Clear();
                            queue.Clear();
                            foreach (var n in firstNeighbors) queue.Enqueue(n);
                            while (queue.Count > 0)
                            {
                                var id = queue.Dequeue();
                                if (id == child.Id) { candidates.Add((child, parent)); break; }
                                if (seen.Add(id) && adj.TryGetValue(id, out var nextNeighbors))
                                    foreach (var n in nextNeighbors) queue.Enqueue(n);
                            }
                        }
                    }
                    if (candidates.Count == 0) return;
                    var next = candidates[0];
                    for (int i = 1; i < candidates.Count; i++)
                    {
                        var c = candidates[i];
                        int cmp = depths[c.Child.Id].CompareTo(depths[next.Child.Id]);
                        if (cmp == 0) cmp = c.Child.Id.CompareTo(next.Child.Id);
                        if (cmp == 0) cmp = c.Parent.Id.CompareTo(next.Parent.Id);
                        if (cmp < 0) next = c;
                    }
                    dissolved.Add(next.Child.Id);
                    log.Add(next.Child.Label + " was laid out with " + next.Parent.Label + ": its wires leave and re-enter it");
                    notices.Add(log[log.Count - 1]);
                }
            }

            private Unit[] UniqueUnits(List<Unit> source)
            {
                source.Sort((a, b) =>
                {
                    int cmp = (a.Node.Kind == NodeKind.Group ? 0 : 1).CompareTo(b.Node.Kind == NodeKind.Group ? 0 : 1);
                    return cmp != 0 ? cmp : a.Node.Id.CompareTo(b.Node.Id);
                });
                var result = new List<Unit>(source.Count);
                for (int i = 0; i < source.Count; i++)
                {
                    var unit = source[i];
                    Unit previous = null;
                    for (int j = 0; j < result.Count; j++)
                        if (result[j].Members.Contains(unit.Node.Id)) { previous = result[j]; break; }
                    if (previous != null)
                    {
                        // The owner has already laid out the shared node. Apply
                        // that inner displacement to the label's own notes once.
                        if (unit.Members.Count > 1 && nodes.TryGetValue(unit.Node.Id, out var node))
                        {
                            var top = tops[node.Id];
                            foreach (var id in unit.Members)
                                if (nonNodes.TryGetValue(id, out var note) && !previous.Members.Contains(id))
                                    tops[id] = new Vec2(note.Bounds.X + LayoutSolver.Round(top.X - node.CurrentTop.X),
                                        note.Bounds.Y + LayoutSolver.Round(top.Y - node.CurrentTop.Y));
                        }
                        previous.Members.UnionWith(unit.Members);
                        continue;
                    }
                    unit.Members = new HashSet<Guid>(unit.Members);
                    result.Add(unit);
                }
                return result.ToArray();
            }

            internal Result Solve()
            {
                DissolveCycles();
                var roots = new List<HierarchyGroup>(snapshot.Groups.Count);
                var covered = new HashSet<Guid>();
                for (int i = 0; i < snapshot.Groups.Count; i++)
                {
                    var g = snapshot.Groups[i];
                    var m = members[g.Id];
                    if (m.Count > 0) roots.Add(g);
                    covered.UnionWith(m);
                }
                var loose = new List<Node>();
                for (int i = 0; i < snapshot.LooseNodes.Count; i++)
                {
                    var n = snapshot.LooseNodes[i];
                    if (!covered.Contains(n.Id)) loose.Add(n);
                }
                loose.Sort((a, b) => a.Id.CompareTo(b.Id));
                var originalUnits = new List<Box>(roots.Count + loose.Count);
                for (int i = 0; i < roots.Count; i++)
                {
                    var g = roots[i];
                    originalUnits.Add(SeeThrough(g) ? ObjectBox(SingleNodeId(g)) : originalBoxes[g.Id]);
                }
                for (int i = 0; i < loose.Count; i++) originalUnits.Add(ObjectBox(loose[i].Id));

                var sortedRoots = new List<HierarchyGroup>(roots);
                sortedRoots.Sort((a, b) => a.Id.CompareTo(b.Id));
                for (int i = 0; i < sortedRoots.Count; i++) SolveGroup(sortedRoots[i]);

                var rawUnits = new List<Unit>(roots.Count + loose.Count);
                for (int i = 0; i < roots.Count; i++) rawUnits.Add(GroupUnit(roots[i]));
                for (int i = 0; i < loose.Count; i++) rawUnits.Add(NodeUnit(loose[i]));
                var units = UniqueUnits(rawUnits);
                Vec2 anchor = new Vec2(0, 0);
                if (originalUnits.Count > 0)
                {
                    double minX = originalUnits[0].X, minY = originalUnits[0].Y;
                    for (int i = 1; i < originalUnits.Count; i++)
                    {
                        if (originalUnits[i].X < minX) minX = originalUnits[i].X;
                        if (originalUnits[i].Y < minY) minY = originalUnits[i].Y;
                    }
                    anchor = new Vec2(minX, minY);
                }
                if (units.Length > 1 || snapshot.Groups.Count == 0)
                    SolveLevel(units, anchor, "Selection", true, null);
                else if (roots.Count > 1)
                    // A later root may have moved a shared node after its label was measured.
                    RefreshBoxes();
                LogNoteOverlaps();
                var sortedTops = new SortedDictionary<Guid, Vec2>(tops);
                var moves = new List<Move>();
                foreach (var p in sortedTops)
                {
                    if (nodes.TryGetValue(p.Key, out var n))
                    {
                        double newPx = LayoutSolver.Round(p.Value.X + n.PivotOffset.X);
                        double newPy = LayoutSolver.Round(p.Value.Y + n.PivotOffset.Y);
                        if (newPx != LayoutSolver.Round(n.CurrentTop.X + n.PivotOffset.X) ||
                            newPy != LayoutSolver.Round(n.CurrentTop.Y + n.PivotOffset.Y))
                            moves.Add(new Move { Id = p.Key, Pivot = new Vec2(newPx, newPy) });
                    }
                    else
                    {
                        var non = nonNodes[p.Key];
                        if (Math.Abs(p.Value.X - non.Bounds.X) > 1e-8 || Math.Abs(p.Value.Y - non.Bounds.Y) > 1e-8)
                            moves.Add(new Move { Id = p.Key, Pivot = new Vec2(p.Value.X + non.PivotOffset.X, p.Value.Y + non.PivotOffset.Y) });
                    }
                }
                var footprints = new Dictionary<Guid, Box>(boxes.Count);
                foreach (var g in groups.Values)
                    if (boxes.ContainsKey(g.Id)) ComputeFootprint(g, footprints);
                return new Result { Success = true, Tops = sortedTops, Moves = moves.ToArray(),
                    GroupBoxes = new SortedDictionary<Guid, Box>(boxes),
                    GroupFootprints = footprints,
                    Log = log.ToArray(), Notices = notices.ToArray(),
                    DissolvedCount = dissolved.Count, NoteOverlaps = noteOverlaps, Unstable = unstable, Rounds = rounds,
                    Anchor = anchor };
            }
            private Guid SingleNodeId(HierarchyGroup g)
            {
                foreach (var id in members[g.Id]) if (nodes.ContainsKey(id)) return id;
                throw new InvalidOperationException("Expected single node in label group.");
            }
            private void SolveGroup(HierarchyGroup g)
            {
                // A shared label follows the owner's solve. Laying out its
                // note-only children here could move the same node twice.
                if (SeeThrough(g) && members[g.Id].Count > 1) { RefreshBox(g); return; }
                var children = RealChildren(g);
                var direct = DirectIds(g, children);
                // Measure before the children grow, excluding notes and see-through label boxes.
                var oldUnits = new List<Box>(direct.Count + children.Count);
                for (int i = 0; i < direct.Count; i++)
                    if (nodes.ContainsKey(direct[i])) oldUnits.Add(ObjectBox(direct[i], true));
                for (int i = 0; i < children.Count; i++) oldUnits.Add(originalBoxes[children[i].Id]);

                if (children.Count > 1) children.Sort((a, b) => a.Id.CompareTo(b.Id));
                for (int i = 0; i < children.Count; i++) SolveGroup(children[i]);

                bool refreshed = false;
                if (oldUnits.Count > 0)
                {
                    var before = Envelope(oldUnits);
                    // A see-through label uses only its node's footprint, while all
                    // of its members still translate together at this outer level.
                    var layoutChildren = LayoutChildren(g);
                    HashSet<Guid> labelIds = null;
                    for (int i = 0; i < layoutChildren.Count; i++)
                    {
                        var lc = layoutChildren[i];
                        if (SeeThrough(lc))
                        {
                            labelIds ??= new HashSet<Guid>();
                            labelIds.UnionWith(members[lc.Id]);
                        }
                    }
                    var rawUnits = new List<Unit>(direct.Count + layoutChildren.Count);
                    for (int i = 0; i < direct.Count; i++)
                    {
                        var id = direct[i];
                        if (nodes.TryGetValue(id, out var n) && (labelIds == null || !labelIds.Contains(id)))
                            rawUnits.Add(NodeUnit(n));
                    }
                    for (int i = 0; i < layoutChildren.Count; i++) rawUnits.Add(GroupUnit(layoutChildren[i]));
                    var units = UniqueUnits(rawUnits);
                    bool fixedFrame = snapshot.Groups.Count == 1 && snapshot.Groups[0].Id == g.Id;
                    if (fixedFrame)
                    {
                        var gm = members[g.Id];
                        for (int i = 0; i < snapshot.LooseNodes.Count; i++)
                            if (!gm.Contains(snapshot.LooseNodes[i].Id)) { fixedFrame = false; break; }
                    }
                    SolveLevel(units, new Vec2(before.X, before.Y), g.Label, fixedFrame, g);
                    refreshed = true;

                    var afterBoxes = new List<Box>(direct.Count + children.Count);
                    for (int i = 0; i < direct.Count; i++)
                        if (nodes.ContainsKey(direct[i])) afterBoxes.Add(ObjectBox(direct[i]));
                    for (int i = 0; i < children.Count; i++) afterBoxes.Add(boxes[children[i].Id]);
                    var after = Envelope(afterBoxes);
                    double growthX = Math.Max(0, Math.Ceiling(after.Right - before.Right - 1e-7)),
                        growthY = Math.Max(0, Math.Ceiling(after.Bottom - before.Bottom - 1e-7));
                    if (growthX > 0 || growthY > 0)
                    {
                        var layoutPhys = new HashSet<Guid>();
                        CollectLayoutPhysicalIds(g, layoutPhys);
                        var noteIds = new List<Guid>();
                        foreach (var id in layoutPhys) if (nonNodes.ContainsKey(id)) noteIds.Add(id);
                        if (noteIds.Count > 0)
                        {
                            noteIds.Sort();
                            bool anyNoteMoved = false;
                            for (int i = 0; i < noteIds.Count; i++)
                            {
                                var id = noteIds[i];
                                var note = ObjectBox(id);
                                double nx = note.X + (note.X >= before.Right ? growthX : 0);
                                double ny = note.Y + (note.Y >= before.Bottom ? growthY : 0);
                                if (nx != note.X || ny != note.Y) anyNoteMoved = true;
                                tops[id] = new Vec2(nx, ny);
                            }
                            if (anyNoteMoved) refreshed = false;
                        }
                    }
                }
                if (!refreshed) RefreshBox(g);
            }
            private void LogNoteOverlaps()
            {
                if (nonNodes.Count == 0) return;
                foreach (var g in groups.Values.OrderBy(g => g.Id))
                {
                    var phys = physicalIdsCache[g.Id];
                    List<Guid> noteIds = null;
                    for (int i = 0; i < phys.Length; i++)
                        if (nonNodes.ContainsKey(phys[i])) (noteIds ??= new List<Guid>()).Add(phys[i]);
                    if (noteIds == null) continue;
                    noteIds.Sort();
                    var m = members[g.Id];
                    var formattedNodes = new List<Box>(m.Count);
                    foreach (var id in m)
                        if (nodes.ContainsKey(id)) formattedNodes.Add(ObjectBox(id));
                    for (int i = 0; i < noteIds.Count; i++)
                    {
                        var id = noteIds[i];
                        var note = ObjectBox(id);
                        for (int j = 0; j < formattedNodes.Count; j++)
                        {
                            var n = formattedNodes[j];
                            if (n.Right > note.X + 1e-7 && note.Right > n.X + 1e-7 &&
                                n.Bottom > note.Y + 1e-7 && note.Bottom > n.Y + 1e-7)
                            {
                                noteOverlaps++;
                                log.Add("Note '" + nonNodes[id].Label + "' overlaps formatted nodes in " + g.Label);
                                break;
                            }
                        }
                    }
                }
            }
            private void RefreshBoxes()
            {
                for (int i = 0; i < snapshot.Groups.Count; i++) RefreshBox(snapshot.Groups[i]);
            }
            private Box RefreshBox(HierarchyGroup g)
            {
                var children = measurableChildrenCache[g.Id];
                for (int i = 0; i < children.Length; i++) RefreshBox(children[i]);
                if (members[g.Id].Count == 0) return default;
                var content = Content(g, boxes, curContentBoxes);
                curContentBoxes[g.Id] = content;
                return boxes[g.Id] = Pad(content, g.Padding);
            }
            private Unit NodeUnit(Node n) => new Unit { Node = new Node { Id = n.Id, Label = n.Label, Kind = n.Kind,
                Width = n.Width, Height = n.Height, CurrentTop = tops[n.Id], PivotOffset = n.PivotOffset,
                Inputs = n.Inputs, Outputs = n.Outputs, Widget = n.Widget }, Members = new HashSet<Guid> { n.Id } };
            private Unit GroupUnit(HierarchyGroup g)
            {
                if (SeeThrough(g))
                {
                    var labelUnit = NodeUnit(nodes[SingleNodeId(g)]);
                    labelUnit.Members = members[g.Id];
                    return labelUnit;
                }
                var b = boxes[g.Id];
                var m = members[g.Id];
                // Refer to a descendant pivot, making every outer translation integral.
                Guid minNodeId = Guid.Empty;
                bool foundNode = false;
                foreach (var k in m)
                    if (nodes.ContainsKey(k) && (!foundNode || k.CompareTo(minNodeId) < 0)) { minNodeId = k; foundNode = true; }
                var pivot = foundNode ? new Vec2(tops[minNodeId].X + nodes[minNodeId].PivotOffset.X, tops[minNodeId].Y + nodes[minNodeId].PivotOffset.Y) :
                    new Vec2(LayoutSolver.Round(b.X), LayoutSolver.Round(b.Y));
                var u = new Unit { Members = m, Node = new Node { Id = g.Id, Label = g.Label, Kind = NodeKind.Group,
                    CurrentTop = new Vec2(b.X, b.Y), Width = b.Width, Height = b.Height,
                    Reserve = GroupFootprint.Margins(b, Footprint(g)),
                    PivotOffset = new Vec2(pivot.X - b.X, pivot.Y - b.Y) } };
                if (LabelGroup(g))
                {
                    // A label with notes or a tag reserves its whole box but keeps its node's role.
                    var only = nodes[minNodeId];
                    bool hasNonNode = false;
                    foreach (var k in m) if (nonNodes.ContainsKey(k)) { hasNonNode = true; break; }
                    u.Node.NodeGaps = !hasNonNode && taggedSubtrees.Contains(g.Id);
                    u.Node.ParamRole = only.Kind == NodeKind.Param;
                    u.Node.AlignRight = tops[only.Id].X + only.Width - b.X;
                }
                // Synthetic port indices follow their visible vertical order. Endpoint
                // identities remain separate, including parallel wires on different ports.
                var inputSet = new HashSet<(Guid, int)>();
                var outputSet = new HashSet<(Guid, int)>();
                foreach (var memberId in m)
                {
                    if (edgesByTo.TryGetValue(memberId, out var ins))
                        for (int i = 0; i < ins.Count; i++)
                        {
                            var e = ins[i];
                            if (!m.Contains(e.From)) inputSet.Add((e.To, e.ToPort));
                        }
                    if (inboundByNode.TryGetValue(memberId, out var extIn))
                        for (int i = 0; i < extIn.Count; i++)
                            inputSet.Add((extIn[i].Node, extIn[i].Port));
                    if (edgesByFrom.TryGetValue(memberId, out var outs))
                        for (int i = 0; i < outs.Count; i++)
                        {
                            var e = outs[i];
                            if (!m.Contains(e.To)) outputSet.Add((e.From, e.FromPort));
                        }
                    if (outboundByNode.TryGetValue(memberId, out var extOut))
                        for (int i = 0; i < extOut.Count; i++)
                            outputSet.Add((extOut[i].Node, extOut[i].Port));
                }
                if (inputSet.Count > 0)
                {
                    var inputs = new (Guid Node, int Port, Vec2 Grip)[inputSet.Count];
                    int k = 0;
                    foreach (var p in inputSet) inputs[k++] = (p.Item1, p.Item2, Grip(p.Item1, p.Item2, true, b));
                    Array.Sort(inputs, (x, y) =>
                    {
                        int cmp = x.Grip.Y.CompareTo(y.Grip.Y);
                        if (cmp == 0) cmp = x.Node.CompareTo(y.Node);
                        return cmp != 0 ? cmp : x.Port.CompareTo(y.Port);
                    });
                    var grips = new Vec2[inputs.Length];
                    for (int i = 0; i < inputs.Length; i++)
                    {
                        u.Inputs.Add((inputs[i].Node, inputs[i].Port), i);
                        grips[i] = inputs[i].Grip;
                    }
                    u.Node.Inputs = grips;
                }
                if (outputSet.Count > 0)
                {
                    var outputs = new (Guid Node, int Port, Vec2 Grip)[outputSet.Count];
                    int k = 0;
                    foreach (var p in outputSet) outputs[k++] = (p.Item1, p.Item2, Grip(p.Item1, p.Item2, false, b));
                    Array.Sort(outputs, (x, y) =>
                    {
                        int cmp = x.Grip.Y.CompareTo(y.Grip.Y);
                        if (cmp == 0) cmp = x.Node.CompareTo(y.Node);
                        return cmp != 0 ? cmp : x.Port.CompareTo(y.Port);
                    });
                    var grips = new Vec2[outputs.Length];
                    for (int i = 0; i < outputs.Length; i++)
                    {
                        u.Outputs.Add((outputs[i].Node, outputs[i].Port), i);
                        grips[i] = outputs[i].Grip;
                    }
                    u.Node.Outputs = grips;
                }
                return u;
            }
            private Vec2 Grip(Guid id, int port, bool input, Box relative)
            {
                var g = input ? nodes[id].Inputs[port] : nodes[id].Outputs[port];
                return new Vec2(tops[id].X + g.X - relative.X, tops[id].Y + g.Y - relative.Y);
            }
            private void SolveLevel(Unit[] units, Vec2 anchor, string label, bool fixedFrame, HierarchyGroup scope)
            {
                if (units.Length == 0) return;
                var owner = new Dictionary<Guid, Unit>(units.Length);
                for (int i = 0; i < units.Length; i++)
                {
                    var unit = units[i];
                    if (unit.Members.Count == 1)
                    {
                        foreach (var id in unit.Members)
                            if (!owner.TryAdd(id, unit))
                                log.Add("Shared member '" + Label(id) + "': later owner ignored in " + label);
                    }
                    else
                    {
                        var sortedMembers = new List<Guid>(unit.Members);
                        sortedMembers.Sort();
                        for (int j = 0; j < sortedMembers.Count; j++)
                        {
                            var id = sortedMembers[j];
                            if (!owner.TryAdd(id, unit))
                                log.Add("Shared member '" + Label(id) + "': later owner ignored in " + label);
                        }
                    }
                }
                static int Port(Unit u, Guid id, int port, bool input) => u.Node.Kind != NodeKind.Group ? port :
                    (input ? u.Inputs : u.Outputs)[(id, port)];
                var edges = new List<Edge>(); var inbound = new List<ExternalInbound>(); var outbound = new List<ExternalOutbound>();
                bool hasOutsideX = false;
                foreach (var pair in owner)
                {
                    var memberId = pair.Key;
                    var u = pair.Value;
                    if (edgesByFrom.TryGetValue(memberId, out var outs))
                    {
                        for (int i = 0; i < outs.Count; i++)
                        {
                            var e = outs[i];
                            if (owner.TryGetValue(e.To, out var b))
                            {
                                if (u != b) edges.Add(new Edge { From = u.Node.Id, To = b.Node.Id,
                                    FromPort = Port(u, e.From, e.FromPort, false), ToPort = Port(b, e.To, e.ToPort, true) });
                            }
                            else
                            {
                                outbound.Add(new ExternalOutbound { Node = u.Node.Id, Port = Port(u, e.From, e.FromPort, false),
                                    TargetGripY = tops[e.To].Y + nodes[e.To].Inputs[e.ToPort].Y, TargetObjectId = e.To });
                            }
                        }
                    }
                    if (edgesByTo.TryGetValue(memberId, out var ins))
                    {
                        for (int i = 0; i < ins.Count; i++)
                        {
                            var e = ins[i];
                            if (!owner.ContainsKey(e.From))
                                inbound.Add(new ExternalInbound { Node = u.Node.Id, Port = Port(u, e.To, e.ToPort, true),
                                    SourceGripY = tops[e.From].Y + nodes[e.From].Outputs[e.FromPort].Y, SourceObjectId = e.From });
                        }
                    }
                    if (inboundByNode.TryGetValue(memberId, out var extIn))
                    {
                        for (int i = 0; i < extIn.Count; i++)
                        {
                            var e = extIn[i];
                            double? sx = fixedFrame ? e.SourceGripX : null;
                            if (Graph.Finite(sx)) hasOutsideX = true;
                            inbound.Add(new ExternalInbound { Node = u.Node.Id, Port = Port(u, e.Node, e.Port, true),
                                SourceGripY = e.SourceGripY, SourceGripX = sx, SourceObjectId = e.SourceObjectId });
                        }
                    }
                    if (outboundByNode.TryGetValue(memberId, out var extOut))
                    {
                        for (int i = 0; i < extOut.Count; i++)
                        {
                            var e = extOut[i];
                            double? tx = fixedFrame ? e.TargetGripX : null;
                            if (Graph.Finite(tx)) hasOutsideX = true;
                            outbound.Add(new ExternalOutbound { Node = u.Node.Id, Port = Port(u, e.Node, e.Port, false),
                                TargetGripY = e.TargetGripY, TargetGripX = tx, TargetObjectId = e.TargetObjectId });
                        }
                    }
                }
                var levelNodes = new Node[units.Length];
                for (int i = 0; i < units.Length; i++) levelNodes[i] = units[i].Node;
                var level = new Snapshot { Nodes = levelNodes, Edges = edges,
                    Inbound = inbound, Outbound = outbound, Options = scope == null ? snapshot.Options : snapshot.Options.InsideGroup() };
                var result = LayoutSolver.Solve(level);
                if (!result.Success) throw new HierarchyFailure(result.FailureKind, label + ": contracted graph: " + result.Diagnostic);
                unstable |= result.Unstable; rounds = Math.Max(rounds, result.Rounds);
                for (int i = 0; i < result.Log.Count; i++) log.Add(label + ": " + result.Log[i]);
                for (int i = 0; i < result.Notices.Count; i++) notices.Add(label + ": " + result.Notices[i]);
                bool windows = fixedFrame && hasOutsideX;
                // A shared correction would couple independently anchored islands
                // after child growth. Keep legacy anchoring for a single island
                // and the all-unconnected column; otherwise trust LayoutSolver X.
                bool independentIslands = edges.Count > 0 && result.IslandCount > 1;
                double minResX = double.PositiveInfinity, minResY = double.PositiveInfinity;
                foreach (var t in result.Tops.Values)
                {
                    if (t.X < minResX) minResX = t.X;
                    if (t.Y < minResY) minResY = t.Y;
                }
                double dx = windows || independentIslands ? 0 : LayoutSolver.Round(anchor.X - minResX),
                    dy = LayoutSolver.Round(anchor.Y - minResY);
                for (int i = 0; i < units.Length; i++)
                {
                    var u = units[i];
                    var t = result.Tops[u.Node.Id];
                    double tx = t.X + dx - u.Node.CurrentTop.X, ty = t.Y + dy - u.Node.CurrentTop.Y;
                    if (tx != 0 || ty != 0)
                        foreach (var id in u.Members)
                            if (owner[id] == u)
                            {
                                var cur = tops[id];
                                tops[id] = new Vec2(cur.X + tx, cur.Y + ty);
                            }
                }
                if (scope != null) RefreshBox(scope); else RefreshBoxes();
            }
        }
    }
}
