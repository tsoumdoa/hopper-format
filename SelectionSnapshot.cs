using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using HopperFormat.Layout;

namespace HopperFormat
{
    internal sealed class SelectionSnapshot
    {
        // Grasshopper grows a blob group's content boxes by this much per nesting level.
        private const float BlobInflate = 10;
        internal Snapshot Snapshot { get; private set; }
        internal GroupMembership.Index Membership { get; private set; }
        internal HierarchySnapshot Hierarchy { get; private set; }
        internal bool ContainsGroups { get; private set; }
        internal string Diagnostic { get; private set; }
        internal FailureKind Failure { get; private set; }
        internal GroupMembership.SharedObject Shared { get; private set; }
        internal readonly Dictionary<Guid, IGH_DocumentObject> Objects = new Dictionary<Guid, IGH_DocumentObject>();
        internal readonly Dictionary<Guid, Size> PanelSizes = new Dictionary<Guid, Size>();
        internal readonly List<Guid> CandidateIds = new List<Guid>();
        internal readonly List<string> Skipped = new List<string>();

        internal static bool IsNode(IGH_DocumentObject obj) => !(obj is HopperFormatComponent)
            && (obj is IGH_Component || obj is IGH_Param param && param.Kind == GH_ParamKind.floating);

        internal static string Label(IGH_DocumentObject obj) =>
            string.IsNullOrWhiteSpace(obj.NickName) ? obj.Name : obj.NickName;

        // Read existing geometry only: ownership preflight must never invoke group layout.
        internal static string DescribeGroup(GH_Document document, GH_Group group, GroupMembership.Index membership = null)
        {
            if (!string.IsNullOrWhiteSpace(group.NickName) && group.NickName != "Group")
                return $"'{group.NickName}'";
            membership = membership ?? new GroupMembership.Index(document);
            var ids = membership.Descendants(group);
            var nodes = ids.Where(membership.Objects.ContainsKey).Select(id => membership.Objects[id]).Where(IsNode)
                .OrderBy(o => o.Attributes?.Bounds.Top ?? float.PositiveInfinity)
                .ThenBy(o => o.Attributes?.Bounds.Left ?? float.PositiveInfinity).ThenBy(o => o.InstanceGuid).ToArray();
            var description = nodes.Length == 0 ? "empty group" : "group [" +
                string.Join(", ", nodes.Take(3).Select(Label)) + (nodes.Length > 3 ? ", …" : "") + "]";
            var bounds = group.Attributes?.Bounds;
            return bounds.HasValue && FormatAllSolver.Measurable(new Box(bounds.Value.X, bounds.Value.Y, bounds.Value.Width, bounds.Value.Height))
                ? description + string.Format(CultureInfo.InvariantCulture, " at ({0:0}, {1:0})",
                    LayoutSolver.Round(bounds.Value.X), LayoutSolver.Round(bounds.Value.Y))
                : description;
        }

        internal static string SkippedMessage(GH_Document document, IGH_DocumentObject obj, string reason, GroupMembership.Index membership = null)
        {
            if (!(obj is GH_Group group)) return $"Skipped {obj.GetType().Name} '{Label(obj)}': {reason}";
            var label = DescribeGroup(document, group, membership);
            if (reason.StartsWith(label + ": ", StringComparison.Ordinal)) reason = reason.Substring(label.Length + 2);
            return $"Skipped {label}: {reason}";
        }

        internal sealed class CaptureCache
        {
            internal readonly HashSet<Guid> LaidOut = new HashSet<Guid>();
            internal readonly Dictionary<Guid, Vec2> TagSizes = new Dictionary<Guid, Vec2>();
            internal Dictionary<IGH_Param, IGH_Component> ParamOwners;
        }

        private static void LayoutObject(GH_Document document, IGH_DocumentObject obj, GroupMembership.Index membership)
        {
            if (obj.Attributes == null) obj.CreateAttributes();
            if (obj.Attributes == null) throw new InvalidOperationException(obj is GH_Group group
                ? $"{DescribeGroup(document, group, membership)}: no attributes" : $"No attributes for {Label(obj)}");
            obj.Attributes.ExpireLayout();
            obj.Attributes.PerformLayout();
        }

        private static int OutputPortIndex(IGH_DocumentObject owner, IGH_Param source) =>
            owner is IGH_Component component ? component.Params.Output.IndexOf(source)
            : ReferenceEquals(owner, source) ? 0 : -1;
        private static Vec2 Relative(PointF point, RectangleF bounds) => new Vec2(point.X - bounds.X, point.Y - bounds.Y);

        internal static SelectionSnapshot Capture(GH_Document document, Options options) => Capture(document, options, document.SelectedObjects());

        internal static SelectionSnapshot Capture(GH_Document document, Options options, IEnumerable<IGH_DocumentObject> selection,
            GroupMembership.Index membership = null, CaptureCache cache = null)
        {
            var capture = new SelectionSnapshot();
            var selected = selection.ToArray();
            // Format all supplies only a root group, even when the document has a selection.
            var selectedPanels = selected.OfType<GH_Panel>().ToHashSet();
            var selectedGroups = selected.OfType<GH_Group>().ToArray();
            capture.ContainsGroups = selectedGroups.Length > 0;
            membership = membership ?? new GroupMembership.Index(document);
            capture.Membership = membership;
            var byId = membership.Objects;
            var descendants = new HashSet<Guid>();
            void Expand(GH_Group group)
            {
                foreach (var id in membership.Members[group.InstanceGuid])
                    if (descendants.Add(id) && byId.TryGetValue(id, out var member) && member is GH_Group child) Expand(child);
            }
            foreach (var g in selectedGroups) Expand(g);
            var targets = selected.Concat(descendants.Where(byId.ContainsKey).OrderBy(id => membership.ObjectOrder[id]).Select(id => byId[id]))
                .GroupBy(o => o.InstanceGuid).Select(g => g.First()).ToArray();
            capture.CandidateIds.AddRange(targets.Where(o => IsNode(o) || o is GH_Group || descendants.Contains(o.InstanceGuid)).Select(o => o.InstanceGuid));
            if (selectedGroups.Length > 0)
            {
                var check = membership.OwnershipDiagnostic(capture.CandidateIds);
                capture.Diagnostic = check.Message;
                capture.Failure = check.Kind;
                capture.Shared = check.Shared;
            }
            // Refuse group cycles before attempting Grasshopper's recursive group layout.
            if (capture.Diagnostic != null) return capture;

            var laidOut = cache?.LaidOut ?? new HashSet<Guid>();
            void EnsureLayout(IGH_DocumentObject obj)
            {
                if (laidOut.Contains(obj.InstanceGuid)) return;
                LayoutObject(document, obj, membership);
                laidOut.Add(obj.InstanceGuid);
            }

            var nodes = new List<Node>();
            var nonNodes = new Dictionary<Guid, NonNodeMember>();
            foreach (var obj in targets)
            {
                if (obj is GH_Group) continue;
                bool node = IsNode(obj);
                if (!node && !descendants.Contains(obj.InstanceGuid))
                {
                    capture.Skipped.Add(SkippedMessage(document, obj, "not a formattable node", membership));
                    continue;
                }
                EnsureLayout(obj);
                var bounds = obj.Attributes.Bounds;
                if (bounds.Width <= 0 || bounds.Height <= 0)
                {
                    capture.Skipped.Add(SkippedMessage(document, obj, "empty bounds after layout", membership));
                    continue;
                }
                capture.Objects.Add(obj.InstanceGuid, obj);
                if (!node)
                {
                    nonNodes.Add(obj.InstanceGuid, new NonNodeMember { Id = obj.InstanceGuid, Label = Label(obj),
                        Bounds = new Box(bounds.X, bounds.Y, bounds.Width, bounds.Height), PivotOffset = Relative(obj.Attributes.Pivot, bounds) });
                    continue;
                }
                Vec2[] inGrips, outGrips;
                Vec2? currentSize = null;
                if (obj is IGH_Component comp)
                {
                    var compIn = comp.Params.Input;
                    inGrips = new Vec2[compIn.Count];
                    for (int i = 0; i < compIn.Count; i++) inGrips[i] = Relative(compIn[i].Attributes.InputGrip, bounds);
                    var compOut = comp.Params.Output;
                    outGrips = new Vec2[compOut.Count];
                    for (int i = 0; i < compOut.Count; i++) outGrips[i] = Relative(compOut[i].Attributes.OutputGrip, bounds);
                }
                else if (obj is GH_Panel panel && selectedPanels.Contains(panel) && PanelFit.Measure(panel) is Size size)
                {
                    if (bounds.Size != size)
                    {
                        capture.PanelSizes.Add(obj.InstanceGuid, size);
                        currentSize = new Vec2(bounds.Width, bounds.Height);
                    }
                    bounds.Size = size;
                    inGrips = new[] { new Vec2(0, size.Height / 2) };
                    outGrips = new[] { new Vec2(size.Width, size.Height / 2) };
                }
                else
                {
                    var p = (IGH_Param)obj;
                    inGrips = new[] { Relative(p.Attributes.InputGrip, bounds) };
                    outGrips = new[] { Relative(p.Attributes.OutputGrip, bounds) };
                }
                nodes.Add(new Node {
                    Id = obj.InstanceGuid, Label = Label(obj),
                    Kind = obj is IGH_Component ? NodeKind.Component :
                        obj is Grasshopper.Kernel.Special.GH_Panel ? NodeKind.Panel : NodeKind.Param,
                    CurrentTop = new Vec2(bounds.X, bounds.Y),
                    // A panel's pivot is its top-left. Grasshopper floors the bounds, so a
                    // fractional offset would vanish once a whole pivot is applied.
                    PivotOffset = obj is GH_Panel ? default : Relative(obj.Attributes.Pivot, bounds),
                    Width = bounds.Width, Height = bounds.Height, CurrentSize = currentSize,
                    Widget = obj is IGH_Param param && param.SourceCount == 0,
                    Inputs = inGrips,
                    Outputs = outGrips
                });
            }

            var nodeIds = new HashSet<Guid>(nodes.Count);
            for (int i = 0; i < nodes.Count; i++) nodeIds.Add(nodes[i].Id);
            var edges = new List<Edge>();
            var inbound = new List<ExternalInbound>();
            var outbound = new List<ExternalOutbound>();
            Dictionary<IGH_Param, IGH_Component> paramOwners = cache?.ParamOwners;
            IGH_DocumentObject Owner(IGH_Param param)
            {
                // Connected external objects may not have been painted yet either.
                IGH_DocumentObject owner;
                if (param.Attributes == null && param.Kind != GH_ParamKind.floating)
                {
                    if (paramOwners == null)
                    {
                        paramOwners = new Dictionary<IGH_Param, IGH_Component>();
                        var docObjects = document.Objects;
                        for (int i = 0; i < docObjects.Count; i++)
                            if (docObjects[i] is IGH_Component component)
                            {
                                var compIn = component.Params.Input;
                                for (int p = 0; p < compIn.Count; p++) paramOwners[compIn[p]] = component;
                                var compOut = component.Params.Output;
                                for (int p = 0; p < compOut.Count; p++) paramOwners[compOut[p]] = component;
                            }
                        if (cache != null) cache.ParamOwners = paramOwners;
                    }
                    if (!paramOwners.TryGetValue(param, out var componentOwner))
                        throw new InvalidOperationException($"Cannot resolve owning component of param '{Label(param)}'");
                    owner = componentOwner;
                }
                else
                {
                    if (param.Attributes == null) param.CreateAttributes();
                    owner = param.Attributes.GetTopLevel.DocObject;
                }
                EnsureLayout(owner);
                return owner;
            }
            void CaptureInput(IGH_DocumentObject obj, IGH_Param input, int q)
            {
                var sources = input.Sources;
                for (int s = 0; s < sources.Count; s++)
                {
                    var source = sources[s];
                    var owner = Owner(source);
                    if (nodeIds.Contains(owner.InstanceGuid))
                    {
                        int port = OutputPortIndex(owner, source);
                        if (port < 0) throw new InvalidOperationException($"Cannot resolve output port of '{Label(owner)}'");
                        edges.Add(new Edge { From = owner.InstanceGuid, FromPort = port, To = obj.InstanceGuid, ToPort = q });
                    }
                    else inbound.Add(new ExternalInbound { Node = obj.InstanceGuid, Port = q, SourceGripY = source.Attributes.OutputGrip.Y,
                        SourceGripX = source.Attributes.OutputGrip.X, SourceObjectId = owner.InstanceGuid });
                }
            }
            void CaptureOutput(IGH_DocumentObject obj, IGH_Param output, int p)
            {
                var recipients = output.Recipients;
                for (int r = 0; r < recipients.Count; r++)
                {
                    var recipient = recipients[r];
                    var owner = Owner(recipient);
                    if (!nodeIds.Contains(owner.InstanceGuid))
                        outbound.Add(new ExternalOutbound { Node = obj.InstanceGuid, Port = p, TargetGripY = recipient.Attributes.InputGrip.Y,
                            TargetGripX = recipient.Attributes.InputGrip.X, TargetObjectId = owner.InstanceGuid });
                }
            }
            foreach (var obj in capture.Objects.Values)
            {
                if (!IsNode(obj)) continue;
                if (obj is IGH_Component comp)
                {
                    var compIn = comp.Params.Input;
                    for (int q = 0; q < compIn.Count; q++) CaptureInput(obj, compIn[q], q);
                    var compOut = comp.Params.Output;
                    for (int p = 0; p < compOut.Count; p++) CaptureOutput(obj, compOut[p], p);
                }
                else
                {
                    var floating = (IGH_Param)obj;
                    CaptureInput(obj, floating, 0);
                    CaptureOutput(obj, floating, 0);
                }
            }
            capture.Snapshot = new Snapshot { Nodes = nodes, Edges = edges, Inbound = inbound, Outbound = outbound, Options = options };
            if (capture.ContainsGroups)
            {
                var selectedIds = new HashSet<Guid>(selectedGroups.Select(g => g.InstanceGuid));
                var roots = selectedGroups.Where(g => !membership.AncestorIds(g.InstanceGuid).Any(selectedIds.Contains)).OrderBy(g => g.InstanceGuid).ToArray();
                var nodeById = new Dictionary<Guid, Node>(nodes.Count);
                for (int i = 0; i < nodes.Count; i++) nodeById.Add(nodes[i].Id, nodes[i]);
                var built = new Dictionary<Guid, HierarchyGroup>();
                var memberIdsCache = new Dictionary<Guid, HashSet<Guid>>();
                HashSet<Guid> MemberIds(HierarchyGroup g)
                {
                    if (memberIdsCache.TryGetValue(g.Id, out var cached)) return cached;
                    var set = new HashSet<Guid>();
                    for (int i = 0; i < g.Nodes.Count; i++) set.Add(g.Nodes[i].Id);
                    for (int i = 0; i < g.NonNodes.Count; i++) set.Add(g.NonNodes[i].Id);
                    for (int i = 0; i < g.Children.Count; i++) set.UnionWith(MemberIds(g.Children[i]));
                    return memberIdsCache[g.Id] = set;
                }
                // Mirrors GH_Group.ContentBoxes: a blob child contributes its own
                // content boxes, grown per level, instead of its blob outline.
                void CollectContentBoxes(GH_Group group, float inflate, List<Box> output)
                {
                    var gMembers = membership.Members[group.InstanceGuid];
                    for (int i = 0; i < gMembers.Length; i++)
                    {
                        if (!byId.TryGetValue(gMembers[i], out var o)) continue;
                        if (o is GH_Group child && child.Border == GH_GroupBorder.Blob)
                            CollectContentBoxes(child, inflate + BlobInflate, output);
                        else if (o.Attributes != null && !o.Attributes.Bounds.IsEmpty)
                        {
                            var b = o.Attributes.Bounds;
                            output.Add(new Box(b.X - inflate, b.Y - inflate, b.Width + 2 * inflate, b.Height + 2 * inflate));
                        }
                    }
                }
                var tagSizes = cache?.TagSizes;
                HierarchyGroup Build(GH_Group group)
                {
                    if (built.TryGetValue(group.InstanceGuid, out var previous)) return previous;
                    var childGroups = membership.Members[group.InstanceGuid].Where(byId.ContainsKey).Select(id => byId[id]).OfType<GH_Group>().ToArray();
                    var childGroupIds = new HashSet<Guid>(childGroups.Select(c => c.InstanceGuid));
                    var children = childGroups.Where(c => !membership.AncestorIds(c.InstanceGuid).Any(childGroupIds.Contains)).Select(Build).ToArray();
                    var childIds = new HashSet<Guid>();
                    for (int i = 0; i < children.Length; i++) childIds.UnionWith(MemberIds(children[i]));
                    var direct = membership.Members[group.InstanceGuid].Where(id => !childIds.Contains(id)).Distinct().ToArray();
                    var g = new HierarchyGroup { Id = group.InstanceGuid, Children = children.Where(c => MemberIds(c).Count > 0).ToArray(),
                        Nodes = direct.Where(nodeById.ContainsKey).Select(id => nodeById[id]).ToArray(),
                        NonNodes = direct.Where(nonNodes.ContainsKey).Select(id => nonNodes[id]).ToArray(),
                        Locked = GroupMembership.IsLocked(group),
                        MemberPadding = group.Border == GH_GroupBorder.Blob ? new Padding(BlobInflate, BlobInflate, BlobInflate, BlobInflate) : (Padding?)null };
                    LayoutObject(document, group, membership);
                    if (tagSizes != null)
                    {
                        if (!tagSizes.TryGetValue(group.InstanceGuid, out var tag))
                            tagSizes[group.InstanceGuid] = tag = GroupTag.Measure(group);
                        g.TagSize = tag;
                    }
                    else g.TagSize = GroupTag.Measure(group);
                    g.Label = DescribeGroup(document, group, membership);
                    if (MemberIds(g).Count == 0) { built.Add(g.Id, g); return g; }
                    // Measure padding against the same raw boxes Grasshopper outlines,
                    // so excluded rectangles never turn into expanding padding.
                    var envelope = new List<Box>();
                    CollectContentBoxes(group, 0, envelope);
                    if (envelope.Count == 0) throw new InvalidOperationException(g.Label + ": no measurable members.");
                    double minX = envelope[0].X, minY = envelope[0].Y, maxR = envelope[0].Right, maxB = envelope[0].Bottom;
                    for (int i = 1; i < envelope.Count; i++)
                    {
                        var eb = envelope[i];
                        if (eb.X < minX) minX = eb.X;
                        if (eb.Y < minY) minY = eb.Y;
                        if (eb.Right > maxR) maxR = eb.Right;
                        if (eb.Bottom > maxB) maxB = eb.Bottom;
                    }
                    var bounds = group.Attributes.Bounds;
                    g.Padding = new Padding(minX - bounds.Left, minY - bounds.Top,
                        bounds.Right - maxR, bounds.Bottom - maxB);
                    built.Add(g.Id, g);
                    return g;
                }
                HierarchyGroup[] forest;
                try { forest = roots.Select(Build).ToArray(); }
                catch (InvalidOperationException error) { capture.Diagnostic = error.Message; capture.Failure = FailureKind.Other; return capture; }
                var covered = new HashSet<Guid>();
                for (int i = 0; i < forest.Length; i++) covered.UnionWith(MemberIds(forest[i]));
                capture.Hierarchy = new HierarchySnapshot { Groups = forest, LooseNodes = nodes.Where(n => !covered.Contains(n.Id)).ToArray(),
                    Edges = edges, Inbound = inbound, Outbound = outbound, Options = options };
            }
            return capture;
        }
    }
}
