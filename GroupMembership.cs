using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using HopperFormat.Layout;

namespace HopperFormat
{
    internal static class GroupMembership
    {
        internal enum SharedObject { None, Node, Group, Other }
        internal readonly record struct Check(FailureKind Kind, string Message, SharedObject Shared = SharedObject.None);

        // One read-only membership graph per capture/preflight. Geometry may change
        // during capture, so descriptions are deliberately not cached here.
        internal sealed class Index
        {
            internal readonly GH_Document Document;
            internal readonly Dictionary<Guid, IGH_DocumentObject> Objects;
            internal readonly Dictionary<Guid, int> ObjectOrder;
            internal readonly Dictionary<Guid, GH_Group> Groups;
            internal readonly Dictionary<Guid, Guid[]> Members;
            internal readonly GH_Group[] Roots;
            private readonly Dictionary<Guid, List<Guid>> parents = new Dictionary<Guid, List<Guid>>();
            private readonly Dictionary<Guid, HashSet<Guid>> descendants = new Dictionary<Guid, HashSet<Guid>>();
            private readonly Dictionary<Guid, HashSet<Guid>> ancestors = new Dictionary<Guid, HashSet<Guid>>();
            private readonly Dictionary<Guid, Guid?> labelNodes = new Dictionary<Guid, Guid?>();
            private readonly Dictionary<Guid, bool> conflicts = new Dictionary<Guid, bool>();

            internal Index(GH_Document document)
            {
                Document = document;
                var docObjects = document.Objects;
                int count = docObjects.Count;
                Objects = new Dictionary<Guid, IGH_DocumentObject>(count);
                ObjectOrder = new Dictionary<Guid, int>(count);
                Groups = new Dictionary<Guid, GH_Group>();
                for (int i = 0; i < count; i++)
                {
                    var o = docObjects[i];
                    var id = o.InstanceGuid;
                    Objects.Add(id, o);
                    ObjectOrder.Add(id, i);
                    if (o is GH_Group g) Groups.Add(id, g);
                }
                Members = new Dictionary<Guid, Guid[]>(Groups.Count);
                foreach (var group in Groups.Values)
                {
                    var ids = group.ObjectIDs.ToArray();
                    Members.Add(group.InstanceGuid, ids);
                    for (int i = 0; i < ids.Length; i++)
                    {
                        if (!parents.TryGetValue(ids[i], out var list)) parents[ids[i]] = list = new List<Guid>(1);
                        list.Add(group.InstanceGuid);
                    }
                }
                var roots = new List<GH_Group>();
                foreach (var group in Groups.Values)
                    if (!parents.ContainsKey(group.InstanceGuid)) roots.Add(group);
                roots.Sort((a, b) => a.InstanceGuid.CompareTo(b.InstanceGuid));
                Roots = roots.ToArray();
            }

            internal HashSet<Guid> Descendants(GH_Group root)
            {
                if (descendants.TryGetValue(root.InstanceGuid, out var cached)) return cached;
                var seen = new HashSet<Guid>();
                var queue = new Queue<Guid>(Members.TryGetValue(root.InstanceGuid, out var direct) ? direct : root.ObjectIDs.ToArray());
                while (queue.Count > 0)
                {
                    var id = queue.Dequeue();
                    if (seen.Add(id) && Members.TryGetValue(id, out var children))
                        foreach (var child in children) queue.Enqueue(child);
                }
                return descendants[root.InstanceGuid] = seen;
            }

            internal HashSet<Guid> AncestorIds(Guid id)
            {
                if (ancestors.TryGetValue(id, out var cached)) return cached;
                var seen = new HashSet<Guid>();
                var queue = new Queue<Guid>(); queue.Enqueue(id);
                while (queue.Count > 0)
                    if (parents.TryGetValue(queue.Dequeue(), out var owners))
                        foreach (var owner in owners) if (seen.Add(owner)) queue.Enqueue(owner);
                return ancestors[id] = seen;
            }

            internal IReadOnlyList<GH_Group> Ancestors(IEnumerable<Guid> ids) => ids.SelectMany(AncestorIds)
                .Distinct().OrderBy(id => id).Select(id => Groups[id]).ToArray();

            private Guid? LabelNode(Guid id)
            {
                if (labelNodes.TryGetValue(id, out var node)) return node;
                foreach (var member in Descendants(Groups[id]))
                {
                    if (!Objects.TryGetValue(member, out var obj) || !SelectionSnapshot.IsNode(obj)) continue;
                    if (node.HasValue) return labelNodes[id] = null;
                    node = member;
                }
                return labelNodes[id] = node;
            }

            private bool ConflictingOwners(Guid id)
            {
                if (conflicts.TryGetValue(id, out var conflict)) return conflict;
                var containers = AncestorIds(id);
                if (containers.Count > 1 && !SelectionSnapshot.IsNode(Objects[id]))
                {
                    // A shared note (possibly inside a note-only child) cannot
                    // follow two labels that move with different nodes.
                    var anchor = containers.Select(LabelNode).FirstOrDefault(node => node.HasValue);
                    if (anchor.HasValue)
                    {
                        var anchorOwners = AncestorIds(anchor.Value);
                        foreach (var other in containers)
                            if (!anchorOwners.Contains(other) && !AncestorIds(other).Any(parent => LabelNode(parent).HasValue))
                                return conflicts[id] = true;
                    }
                }
                // Non-label owners must form a single ancestry chain. Checking
                // adjacent owners in depth order avoids comparing every pair.
                var owners = containers.Where(owner => !LabelNode(owner).HasValue)
                    .OrderBy(owner => AncestorIds(owner).Count).ThenBy(owner => owner).ToArray();
                for (int i = 1; i < owners.Length; i++)
                    if (!AncestorIds(owners[i]).Contains(owners[i - 1])) return conflicts[id] = true;
                return conflicts[id] = false;
            }

            internal Check OwnershipDiagnostic(IEnumerable<Guid> ids)
            {
                var targets = new HashSet<Guid>(ids);
                var relevant = Ancestors(targets).Concat(targets.Where(Groups.ContainsKey).Select(id => Groups[id]))
                    .Distinct().OrderBy(g => g.InstanceGuid);
                foreach (var group in relevant)
                    if (AncestorIds(group.InstanceGuid).Contains(group.InstanceGuid))
                        return new Check(FailureKind.MembershipCycle, $"{SelectionSnapshot.DescribeGroup(Document, group, this)}: group membership cycle");
                foreach (var obj in targets.Where(Objects.ContainsKey).Select(id => Objects[id])
                    .OrderBy(o => SelectionSnapshot.IsNode(o) ? 0 : o is GH_Group ? 2 : 1).ThenBy(o => o.InstanceGuid))
                    if (ConflictingOwners(obj.InstanceGuid))
                        return obj is GH_Group group
                            ? new Check(FailureKind.Overlap, $"{SelectionSnapshot.DescribeGroup(Document, group, this)}: Overlapping membership", SharedObject.Group)
                            : new Check(FailureKind.Overlap, $"Overlapping membership for '{SelectionSnapshot.Label(obj)}'",
                                SelectionSnapshot.IsNode(obj) ? SharedObject.Node : SharedObject.Other);
                return default;
            }

            internal string LockedDiagnostic(IEnumerable<Guid> ids)
            {
                var selected = new HashSet<Guid>(ids);
                var locked = Ancestors(selected).Concat(selected.Where(Groups.ContainsKey).Select(id => Groups[id]).OrderBy(g => ObjectOrder[g.InstanceGuid]))
                    .FirstOrDefault(IsLocked);
                return locked == null ? null : $"{SelectionSnapshot.DescribeGroup(Document, locked, this)}: Selection belongs to locked group";
            }

            internal Check FormatAllDiagnostic(GH_Group root)
            {
                var ids = Descendants(root).Concat(new[] { root.InstanceGuid }).ToArray();
                var ownership = OwnershipDiagnostic(ids);
                if (ownership.Kind != FailureKind.None) return ownership;
                var locked = LockedDiagnostic(ids);
                return locked == null ? default : new Check(FailureKind.Locked, locked);
            }

            // A root and all labels on its nodes move together. A conflict in
            // either direction fixes the entire set, including sibling labels.
            internal Dictionary<Guid, Check> FormatAllChecks()
            {
                var checks = new Dictionary<Guid, Check>(Roots.Length);
                var blocked = new Queue<GH_Group>();
                foreach (var root in Roots)
                {
                    var check = FormatAllDiagnostic(root);
                    checks.Add(root.InstanceGuid, check);
                    if (check.Kind != FailureKind.None) blocked.Enqueue(root);
                }
                var visited = new HashSet<Guid>();
                while (blocked.TryDequeue(out var root))
                {
                    foreach (var id in Descendants(root))
                    {
                        if (!visited.Add(id) || !Objects.TryGetValue(id, out var obj) || !SelectionSnapshot.IsNode(obj)) continue;
                        foreach (var owner in AncestorIds(id))
                        {
                            if (!checks.TryGetValue(owner, out var check) || check.Kind != FailureKind.None) continue;
                            checks[owner] = checks[root.InstanceGuid];
                            blocked.Enqueue(Groups[owner]);
                        }
                    }
                }
                return checks;
            }
        }

        internal static GH_Group[] TopLevelGroups(GH_Document document)
        {
            var groups = document.Objects.OfType<GH_Group>().ToArray();
            var contained = new HashSet<Guid>(groups.SelectMany(g => g.ObjectIDs));
            return groups.Where(g => !contained.Contains(g.InstanceGuid)).OrderBy(g => g.InstanceGuid).ToArray();
        }
        internal static bool IsLocked(GH_Group group) =>
            (group.NickName ?? string.Empty).IndexOf("[lock]", StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
