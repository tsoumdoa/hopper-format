using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace HopperFormat.Layout
{
    public sealed class FormatAllTarget
    {
        public Guid Id { get; set; }
        // Complete message description supplied by the host, including any quotes.
        public string Label { get; set; } = string.Empty;
        public Box Bounds { get; set; }
        public HierarchySnapshot Hierarchy { get; set; }
        public string SkipReason { get; set; }
        public bool Fixed { get; set; }
        public IReadOnlyList<Guid> RigidNodeIds { get; set; } = Array.Empty<Guid>();
        // Captured independently of inner formatting, so failed roots can move rigidly.
        public IReadOnlyList<NonNodeMember> RigidMembers { get; set; } = Array.Empty<NonNodeMember>();
        public IReadOnlyDictionary<Guid, Box> RigidGroupBoxes { get; set; } = new Dictionary<Guid, Box>();
    }

    public sealed class FormatAllSnapshot
    {
        public IReadOnlyList<FormatAllTarget> Targets { get; set; } = Array.Empty<FormatAllTarget>();
        public IReadOnlyList<Box> Obstacles { get; set; } = Array.Empty<Box>();
        // LooseObjects also appear in Obstacles until promoted to satellites.
        public IReadOnlyList<NonNodeMember> LooseObjects { get; set; } = Array.Empty<NonNodeMember>();
        public IReadOnlyList<WireX> Wires { get; set; } = Array.Empty<WireX>();
        // Includes fixed/rigid groups which have no usable hierarchy snapshot.
        public IReadOnlyDictionary<Guid, Vec2> GroupTags { get; set; } = new Dictionary<Guid, Vec2>();
        public Options Options { get; set; } = new Options();
    }

    public sealed class FormatAllResult
    {
        public Result Layout { get; set; } = new Result();
        public int Formatted { get; set; }
        public int Skipped { get; set; }
        internal FailureKind FirstInnerFailure { get; set; }
    }

    // Independent inner solves deliberately exclude a dataflow solve between roots.
    public static class FormatAllSolver
    {
        public static FormatAllResult Solve(FormatAllSnapshot snapshot)
        {
            var solved = new List<(FormatAllTarget Target, Result Result)>();
            var obstacles = new List<Box>(snapshot.Obstacles);
            var log = new List<string>();
            var notices = new List<string>();
            void Notice(string line) { log.Add(line); notices.Add(line); }
            int skipped = 0, formatted = 0;

            var sortedTargets = new FormatAllTarget[snapshot.Targets.Count];
            for (int i = 0; i < snapshot.Targets.Count; i++) sortedTargets[i] = snapshot.Targets[i];
            Array.Sort(sortedTargets, (a, b) => a.Id.CompareTo(b.Id));

            var targetGroups = new Dictionary<Guid, HierarchyGroup[]>(sortedTargets.Length);
            var nodeIds = new Dictionary<Guid, Guid[]>(sortedTargets.Length);
            var failures = new Dictionary<Guid, string>();
            var physicalMembers = new Dictionary<Guid, Dictionary<Guid, NonNodeMember>>(sortedTargets.Length);
            var originalBoxes = new Dictionary<Guid, Dictionary<Guid, Box>>(sortedTargets.Length);
            var targetsByNode = new Dictionary<Guid, List<FormatAllTarget>>();
            var hasLockedGroup = new Dictionary<Guid, bool>(sortedTargets.Length);

            for (int ti = 0; ti < sortedTargets.Length; ti++)
            {
                var target = sortedTargets[ti];
                try
                {
                    HierarchyGroup[] groups;
                    if (target.Hierarchy == null || target.Hierarchy.Groups.Count == 0)
                        groups = Array.Empty<HierarchyGroup>();
                    else
                    {
                        var gList = new List<HierarchyGroup>();
                        var seenG = new Dictionary<Guid, HierarchyGroup>();
                        for (int i = 0; i < target.Hierarchy.Groups.Count; i++)
                            CollectGroups(target.Hierarchy.Groups[i], seenG, gList);
                        groups = gList.ToArray();
                    }
                    targetGroups[target.Id] = groups;

                    bool anyLocked = false;
                    var nSet = new HashSet<Guid>();
                    for (int i = 0; i < groups.Length; i++)
                    {
                        var g = groups[i];
                        if (g.Locked) anyLocked = true;
                        for (int j = 0; j < g.Nodes.Count; j++) nSet.Add(g.Nodes[j].Id);
                    }
                    for (int i = 0; i < target.RigidNodeIds.Count; i++) nSet.Add(target.RigidNodeIds[i]);
                    var nArr = new Guid[nSet.Count];
                    nSet.CopyTo(nArr);
                    nodeIds[target.Id] = nArr;
                    hasLockedGroup[target.Id] = anyLocked;
                    physicalMembers[target.Id] = PhysicalMembers(target, groups);
                    if (target.RigidGroupBoxes == null) throw new ArgumentNullException(nameof(target.RigidGroupBoxes));
                }
                catch (Exception error)
                {
                    failures[target.Id] = error.Message;
                    targetGroups[target.Id] = Array.Empty<HierarchyGroup>();
                    var nArr = new Guid[target.RigidNodeIds.Count];
                    for (int i = 0; i < nArr.Length; i++) nArr[i] = target.RigidNodeIds[i];
                    nodeIds[target.Id] = nArr;
                    hasLockedGroup[target.Id] = false;
                    var pm = new Dictionary<Guid, NonNodeMember>(target.RigidMembers.Count);
                    for (int i = 0; i < target.RigidMembers.Count; i++) pm.TryAdd(target.RigidMembers[i].Id, target.RigidMembers[i]);
                    physicalMembers[target.Id] = pm;
                    var ob = new Dictionary<Guid, Box>(target.RigidGroupBoxes);
                    ob[target.Id] = target.Bounds;
                    originalBoxes[target.Id] = ob;
                }

                var tNodes = nodeIds[target.Id];
                for (int i = 0; i < tNodes.Length; i++)
                {
                    if (!targetsByNode.TryGetValue(tNodes[i], out var list)) targetsByNode.Add(tNodes[i], list = new List<FormatAllTarget>(1));
                    list.Add(target);
                }
            }

            // A non-nested label is an annotation on its node, not a second
            // independently movable owner. Use the containing root (or stable label).
            var aliases = new Dictionary<Guid, Guid>();
            for (int ti = 0; ti < sortedTargets.Length; ti++)
            {
                var target = sortedTargets[ti];
                var tNodes = nodeIds[target.Id];
                if (tNodes.Length != 1) continue;
                var candidates = targetsByNode[tNodes[0]];
                FormatAllTarget owner = null;
                for (int i = 0; i < candidates.Count; i++)
                {
                    var cand = candidates[i];
                    if (owner == null) { owner = cand; continue; }
                    int cSingle = (nodeIds[cand.Id].Length == 1 ? 1 : 0).CompareTo(nodeIds[owner.Id].Length == 1 ? 1 : 0);
                    if (cSingle < 0 || (cSingle == 0 && cand.Id.CompareTo(owner.Id) < 0)) owner = cand;
                }
                if (owner != null && owner.Id != target.Id) aliases.Add(target.Id, owner.Id);
            }

            var objectOwner = new Dictionary<Guid, Guid>();
            var ownership = new HashSet<Guid>();
            var lockedNodes = new HashSet<Guid>();
            for (int ti = 0; ti < sortedTargets.Length; ti++)
            {
                var target = sortedTargets[ti];
                if (target.Fixed || hasLockedGroup[target.Id])
                {
                    var tNodes = nodeIds[target.Id];
                    for (int i = 0; i < tNodes.Length; i++) lockedNodes.Add(tNodes[i]);
                }
                // Labels on the same node move together. Labels on different
                // nodes still conflict if they share a note or a child group.
                var ownerId = aliases.TryGetValue(target.Id, out var resolved) ? resolved : target.Id;
                foreach (var id in physicalMembers[target.Id].Keys) RecordOwnership(id, ownerId);
                var groups = targetGroups[target.Id];
                for (int gi = 0; gi < groups.Length; gi++)
                    RecordOwnership(groups[gi].Id, ownerId);
            }
            void RecordOwnership(Guid objId, Guid targetId)
            {
                if (!objectOwner.TryAdd(objId, targetId))
                {
                    var first = objectOwner[objId];
                    if (first != targetId)
                    {
                        ownership.Add(first);
                        ownership.Add(targetId);
                    }
                }
            }

            int targetCount = sortedTargets.Length;
            var preReasons = new string[targetCount];
            var sharedLocks = new bool[targetCount];
            var toSolve = new List<int>(targetCount);
            for (int ti = 0; ti < targetCount; ti++)
            {
                var target = sortedTargets[ti];
                if (aliases.ContainsKey(target.Id)) continue;
                bool sharedLock = false;
                if (lockedNodes.Count > 0)
                {
                    var tNodes = nodeIds[target.Id];
                    for (int i = 0; i < tNodes.Length; i++)
                        if (lockedNodes.Contains(tNodes[i])) { sharedLock = true; break; }
                }
                sharedLocks[ti] = sharedLock;
                var reason = target.SkipReason ?? (failures.TryGetValue(target.Id, out var failure) ? failure : null) ?? (ownership.Contains(target.Id) ? "Overlapping membership between top-level groups" :
                    sharedLock ? "Selection belongs to locked or fixed group" : null);
                preReasons[ti] = reason;
                if (reason == null && target.Hierarchy != null) toSolve.Add(ti);
            }

            var innerResults = new Result[targetCount];
            var innerErrors = new string[targetCount];
            void SolveOne(int ti)
            {
                var target = sortedTargets[ti];
                try
                {
                    var h = target.Hierarchy;
                    // Tidy will move these roots after their independent solves.
                    var strippedIn = h.Inbound.Count == 0 ? Array.Empty<ExternalInbound>() : new ExternalInbound[h.Inbound.Count];
                    for (int i = 0; i < strippedIn.Length; i++)
                    {
                        var e = h.Inbound[i];
                        strippedIn[i] = new ExternalInbound { Node = e.Node, Port = e.Port, SourceGripY = e.SourceGripY, SourceObjectId = e.SourceObjectId };
                    }
                    var strippedOut = h.Outbound.Count == 0 ? Array.Empty<ExternalOutbound>() : new ExternalOutbound[h.Outbound.Count];
                    for (int i = 0; i < strippedOut.Length; i++)
                    {
                        var e = h.Outbound[i];
                        strippedOut[i] = new ExternalOutbound { Node = e.Node, Port = e.Port, TargetGripY = e.TargetGripY, TargetObjectId = e.TargetObjectId };
                    }
                    innerResults[ti] = HierarchySolver.Solve(new HierarchySnapshot { Groups = h.Groups, LooseNodes = h.LooseNodes,
                        Edges = h.Edges, Options = h.Options, Inbound = strippedIn, Outbound = strippedOut });
                }
                catch (Exception error) { innerErrors[ti] = error.Message; }
            }
            int totalSolveNodes = 0;
            for (int idx = 0; idx < toSolve.Count; idx++) totalSolveNodes += nodeIds[sortedTargets[toSolve[idx]].Id].Length;
            if (toSolve.Count >= 4 && totalSolveNodes >= 64 && Environment.ProcessorCount > 1)
                Parallel.For(0, toSolve.Count, idx => SolveOne(toSolve[idx]));
            else
                for (int idx = 0; idx < toSolve.Count; idx++) SolveOne(toSolve[idx]);

            var firstInnerFailure = FailureKind.None;
            for (int ti = 0; ti < targetCount; ti++)
            {
                var target = sortedTargets[ti];
                if (aliases.ContainsKey(target.Id)) continue;
                bool sharedLock = sharedLocks[ti];
                var result = innerResults[ti];
                var reason = preReasons[ti] ?? innerErrors[ti] ?? (result == null ? "Missing hierarchy snapshot" : result.Success ? null : result.Diagnostic);
                if (reason == null && !result.GroupBoxes.ContainsKey(target.Id)) reason = "no measurable members";
                bool fixedTarget = target.Fixed || sharedLock || ownership.Contains(target.Id) || hasLockedGroup[target.Id]
                    || result?.FailureKind == FailureKind.Overlap || result?.FailureKind == FailureKind.Locked;
                if (reason != null)
                {
                    if (firstInnerFailure == FailureKind.None && (!fixedTarget || result?.Success == false))
                        firstInnerFailure = result != null && result.FailureKind != FailureKind.None
                            ? result.FailureKind : FailureKind.Other;
                    skipped++;
                    Notice(Skipped(target, reason) + (fixedTarget ? " (fixed)" :
                        Measurable(target.Bounds) ? " (moves rigidly)" : " (no measurable outline)"));
                    if (fixedTarget)
                    {
                        if (Measurable(target.Bounds))
                            obstacles.Add(Footprint(target, GetOriginalBoxes(target)));
                        continue;
                    }
                    if (!Measurable(target.Bounds)) continue;
                    var pm = physicalMembers[target.Id];
                    var rigidTops = new Dictionary<Guid, Vec2>(pm.Count);
                    foreach (var p in pm) rigidTops.Add(p.Key, new Vec2(p.Value.Bounds.X, p.Value.Bounds.Y));
                    result = new Result { Success = true, Tops = rigidTops, GroupBoxes = GetOriginalBoxes(target) };
                }
                else formatted++;
                solved.Add((target, result));
                log.AddRange(result.Log);
                notices.AddRange(result.Notices);
            }
            if (solved.Count == 0)
            {
                for (int ti = 0; ti < sortedTargets.Length; ti++)
                {
                    var alias = sortedTargets[ti];
                    if (!aliases.ContainsKey(alias.Id)) continue;
                    skipped++; Notice(Skipped(alias, alias.SkipReason ?? "its node belongs to a fixed group") + " (fixed)");
                }
                Notice("Format all: 0 formatted, " + skipped + " skipped, 0 dissolved");
                return new FormatAllResult { Skipped = skipped, FirstInnerFailure = firstInnerFailure, Layout = new Result {
                    FailureKind = FailureKind.NoTargets, Diagnostic = "No groups to format", Log = log.ToArray(), Notices = log.ToArray() } };
            }

            var boxes = new Dictionary<Guid, Box>(solved.Count);
            var alignmentBoxes = new Dictionary<Guid, Box>(solved.Count);
            var solvedPairs = new (Guid Id, Result Result)[solved.Count];
            for (int i = 0; i < solved.Count; i++)
            {
                var s = solved[i];
                solvedPairs[i] = (s.Target.Id, s.Result);
                boxes.Add(s.Target.Id, s.Result.GroupFootprints.TryGetValue(s.Target.Id, out var footprint)
                    ? footprint : Footprint(s.Target, s.Result.GroupBoxes));
                alignmentBoxes.Add(s.Target.Id, s.Result.GroupBoxes[s.Target.Id]);
            }
            // A shared label moves with its node after the inner solve. Reserve
            // the translated tag and notes before tidy, keeping raw snap edges.
            if (aliases.Count > 0)
            {
                var byOwner = solved.ToDictionary(s => s.Target.Id, s => s.Result);
                foreach (var alias in sortedTargets)
                {
                    if (!aliases.TryGetValue(alias.Id, out var ownerId)) continue;
                    var node = physicalMembers[alias.Id][nodeIds[alias.Id][0]];
                    if (!byOwner.TryGetValue(ownerId, out var owner) || !owner.Tops.TryGetValue(node.Id, out var top))
                    {
                        var obstacle = Footprint(alias, GetOriginalBoxes(alias));
                        if (Measurable(obstacle)) obstacles.Add(obstacle);
                        continue;
                    }
                    var delta = new Vec2(LayoutSolver.Round(top.X - node.Bounds.X), LayoutSolver.Round(top.Y - node.Bounds.Y));
                    // Exclusive notes translate with the label. A note also in
                    // the owner may have moved independently during its solve.
                    if (alias.Hierarchy != null && physicalMembers[alias.Id].Keys.Any(id => id != node.Id && owner.Tops.ContainsKey(id)))
                        originalBoxes[alias.Id] = MeasureBoxes(alias, owner.Tops, delta);
                    var footprint = Footprint(alias, GetOriginalBoxes(alias));
                    if (Measurable(footprint))
                        boxes[ownerId] = GroupFootprint.Union(boxes[ownerId], Translate(footprint, delta.X, delta.Y));
                }
            }
            // Preserve the existing geometric fixed point, including an ordinary
            // tidy result retained when rigid wire constraints were infeasible.
            // With no inner or outer moves there can be no newly backward wire.
            Result ordinary = null;
            bool innerStill = true;
            if (snapshot.Wires.Count > 0)
            {
                for (int i = 0; i < solved.Count && innerStill; i++)
                {
                    var s = solved[i];
                    var pm = physicalMembers[s.Target.Id];
                    foreach (var p in s.Result.Tops)
                    {
                        var b = pm[p.Key].Bounds;
                        if (!SamePivot(p.Value.X, b.X) || !SamePivot(p.Value.Y, b.Y)) { innerStill = false; break; }
                    }
                }
            }
            if (snapshot.Wires.Count > 0 && innerStill) ordinary = GroupTidy.Solve(boxes, obstacles, snapshot.Options, null, alignmentBoxes);
            bool fixedPoint = ordinary != null && ordinary.Success;
            if (fixedPoint)
            {
                foreach (var p in boxes)
                {
                    var ob = ordinary.GroupBoxes[p.Key];
                    if (!SamePivot(p.Value.X, ob.X) || !SamePivot(p.Value.Y, ob.Y)) { fixedPoint = false; break; }
                }
            }
            WireTidyPlan Plan(bool enabled) => WireTidyPlan.Create(enabled ? snapshot : new FormatAllSnapshot(),
                solvedPairs, physicalMembers, boxes, obstacles, aliases, nodeIds, alignmentBoxes);
            var wirePlan = Plan(!fixedPoint);
            var tidy = GroupTidy.Solve(wirePlan.Boxes, wirePlan.Obstacles, snapshot.Options, wirePlan, wirePlan.AlignmentBoxes);
            bool fallback = !tidy.Success && wirePlan.HasBounds;
            if (fallback)
            {
                // This subset changes only rigid group placement, not inner gaps.
                // Keep the exact old result when those rigid constraints conflict.
                // The ordinary geometric fixed point above makes that fallback
                // stable on the next capture without session state or markers.
                wirePlan = Plan(false);
                tidy = ordinary ?? GroupTidy.Solve(boxes, obstacles, snapshot.Options, null, alignmentBoxes);
                Notice("Wire-aware tidy: conflicting rigid bounds; kept ordinary tidy (satellites fixed).");
            }
            if (!tidy.Success) return new FormatAllResult { Skipped = skipped, FirstInnerFailure = firstInnerFailure, Layout = tidy };
            log.AddRange(tidy.Log);
            notices.AddRange(tidy.Notices);
            var tops = new SortedDictionary<Guid, Vec2>();
            var groupBoxes = new SortedDictionary<Guid, Box>();
            var moves = new SortedDictionary<Guid, Move>();
            int dissolved = 0, noteOverlaps = 0;
            bool anyUnstable = tidy.Unstable;
            for (int si = 0; si < solved.Count; si++)
            {
                var item = solved[si];
                dissolved += item.Result.DissolvedCount;
                noteOverlaps += item.Result.NoteOverlaps;
                anyUnstable |= item.Result.Unstable;
                var before = wirePlan.Boxes[item.Target.Id]; var after = tidy.GroupBoxes[item.Target.Id];
                double dx = after.X - before.X, dy = after.Y - before.Y;
                var physical = physicalMembers[item.Target.Id];
                foreach (var pair in item.Result.Tops)
                {
                    var top = new Vec2(pair.Value.X + dx, pair.Value.Y + dy);
                    if (!tops.TryAdd(pair.Key, top))
                    {
                        log.Add("Shared member '" + physical[pair.Key].Label + "': later owner ignored in " + item.Target.Label);
                        continue;
                    }
                    var member = physical[pair.Key]; var old = member.Bounds; var offset = member.PivotOffset;
                    if (!SamePivot(top.X + offset.X, old.X + offset.X) || !SamePivot(top.Y + offset.Y, old.Y + offset.Y))
                        moves.Add(pair.Key, new Move { Id = pair.Key, Pivot = new Vec2(top.X + offset.X, top.Y + offset.Y) });
                }
                foreach (var pair in item.Result.GroupBoxes)
                    groupBoxes.Add(pair.Key, Translate(pair.Value, dx, dy));
            }
            int satellitesMoved = 0;
            if (wirePlan.Satellites.Count > 0)
            {
                var sortedSat = new List<WireTidyPlan.Satellite>(wirePlan.Satellites);
                sortedSat.Sort((a, b) => a.Member.Id.CompareTo(b.Member.Id));
                for (int i = 0; i < sortedSat.Count; i++)
                {
                    var satellite = sortedSat[i];
                    var before = wirePlan.Boxes[satellite.Owner]; var after = tidy.GroupBoxes[satellite.Owner];
                    var top = new Vec2(satellite.Bounds.X + after.X - before.X, satellite.Bounds.Y + after.Y - before.Y);
                    tops.Add(satellite.Member.Id, top);
                    var old = satellite.Member.Bounds; var offset = satellite.Member.PivotOffset;
                    if (!SamePivot(top.X + offset.X, old.X + offset.X) || !SamePivot(top.Y + offset.Y, old.Y + offset.Y))
                    {
                        moves.Add(satellite.Member.Id, new Move { Id = satellite.Member.Id, Pivot = new Vec2(top.X + offset.X, top.Y + offset.Y) });
                        satellitesMoved++;
                    }
                }
                Notice("Satellites: " + satellitesMoved + " loose objects moved");
            }
            if (aliases.Count > 0)
            {
                for (int ti = 0; ti < sortedTargets.Length; ti++)
                {
                    var alias = sortedTargets[ti];
                    if (!aliases.ContainsKey(alias.Id)) continue;
                    var node = physicalMembers[alias.Id][nodeIds[alias.Id][0]];
                    if (!tops.TryGetValue(node.Id, out var top))
                    { skipped++; Notice(Skipped(alias, alias.SkipReason ?? "its node belongs to a fixed group") + " (fixed)"); continue; }
                    if (alias.SkipReason == null) formatted++;
                    else { skipped++; Notice(Skipped(alias, alias.SkipReason) + " (moves rigidly with its node)"); }
                    double dx = LayoutSolver.Round(top.X - node.Bounds.X), dy = LayoutSolver.Round(top.Y - node.Bounds.Y);
                    foreach (var pair in GetOriginalBoxes(alias)) groupBoxes[pair.Key] = Translate(pair.Value, dx, dy);
                    foreach (var member in physicalMembers[alias.Id].Values)
                    {
                        if (tops.ContainsKey(member.Id))
                        {
                            if (member.Id != node.Id) log.Add("Shared member '" + member.Label + "': later owner ignored in " + alias.Label);
                            continue;
                        }
                        var moved = new Vec2(member.Bounds.X + dx, member.Bounds.Y + dy);
                        tops.Add(member.Id, moved);
                        if (!SamePivot(moved.X + member.PivotOffset.X, member.Bounds.X + member.PivotOffset.X)
                            || !SamePivot(moved.Y + member.PivotOffset.Y, member.Bounds.Y + member.PivotOffset.Y)) moves.Add(member.Id, new Move { Id = member.Id,
                            Pivot = new Vec2(moved.X + member.PivotOffset.X, moved.Y + member.PivotOffset.Y) });
                    }
                }
            }
            Notice("Format all: " + formatted + " formatted, " + skipped + " skipped, " + dissolved + " dissolved");
            var moveArr = new Move[moves.Count];
            moves.Values.CopyTo(moveArr, 0);
            return new FormatAllResult { Formatted = formatted, Skipped = skipped, FirstInnerFailure = firstInnerFailure, Layout = new Result {
                Success = true, Tops = tops, GroupBoxes = groupBoxes, Moves = moveArr,
                Rounds = tidy.Rounds, Unstable = anyUnstable, Log = log.ToArray(),
                NoteOverlaps = noteOverlaps, WireFallback = fallback || tidy.WireFallback,
                Notices = notices.ToArray(), DissolvedCount = dissolved } };

            Dictionary<Guid, Box> GetOriginalBoxes(FormatAllTarget target)
            {
                if (!originalBoxes.TryGetValue(target.Id, out var ob))
                    originalBoxes[target.Id] = ob = MeasureBoxes(target);
                return ob;
            }

            Box Footprint(FormatAllTarget target, IReadOnlyDictionary<Guid, Box> rawBoxes)
            {
                var b = rawBoxes.TryGetValue(target.Id, out var root) ? root : target.Bounds;
                var tGroups = targetGroups[target.Id];
                foreach (var pair in rawBoxes)
                {
                    if (!Measurable(pair.Value)) continue;
                    Vec2 tag;
                    if (!snapshot.GroupTags.TryGetValue(pair.Key, out tag))
                    {
                        tag = default;
                        for (int i = 0; i < tGroups.Length; i++)
                            if (tGroups[i].Id == pair.Key) { tag = tGroups[i].TagSize; break; }
                    }
                    b = GroupFootprint.Union(b, GroupFootprint.IncludeTag(pair.Value, tag));
                }
                return b;
            }
        }

        private static string Skipped(FormatAllTarget target, string reason)
        {
            // Inner diagnostics already carry their group context. Keep it once when
            // the failed group is also the format-all target; retain distinct child context.
            if (reason.StartsWith(target.Label + ": ", StringComparison.Ordinal)) reason = reason.Substring(target.Label.Length + 2);
            return "Skipped " + target.Label + ": " + reason;
        }

        private static Dictionary<Guid, NonNodeMember> PhysicalMembers(FormatAllTarget target, HierarchyGroup[] groups)
        {
            var result = new Dictionary<Guid, NonNodeMember>(target.RigidMembers.Count);
            for (int i = 0; i < target.RigidMembers.Count; i++)
            {
                var m = target.RigidMembers[i];
                result.TryAdd(m.Id, m);
            }
            for (int gi = 0; gi < groups.Length; gi++)
            {
                var g = groups[gi];
                for (int i = 0; i < g.NonNodes.Count; i++)
                {
                    var nn = g.NonNodes[i];
                    result.TryAdd(nn.Id, nn);
                }
                for (int i = 0; i < g.Nodes.Count; i++)
                {
                    var n = g.Nodes[i];
                    if (!result.ContainsKey(n.Id))
                        result.Add(n.Id, new NonNodeMember { Id = n.Id, Label = n.Label,
                            Bounds = new Box(n.CurrentTop.X, n.CurrentTop.Y, n.Width, n.Height), PivotOffset = n.PivotOffset });
                }
            }
            return result;
        }
        // Keep boxes in the original node frame for the final rigid translation.
        private static Dictionary<Guid, Box> MeasureBoxes(FormatAllTarget target,
            IReadOnlyDictionary<Guid, Vec2> ownerTops = null, Vec2 nodeDelta = default)
        {
            var boxes = ownerTops == null ? new Dictionary<Guid, Box>(target.RigidGroupBoxes) : new Dictionary<Guid, Box>();
            if (target.Hierarchy != null)
            {
                var contentCache = new Dictionary<Guid, Box?>();
                static Box Pad(Box b, Padding p) => new Box(b.X - p.Left, b.Y - p.Top, b.Width + p.Left + p.Right, b.Height + p.Top + p.Bottom);
                Box? Content(HierarchyGroup g)
                {
                    if (contentCache.TryGetValue(g.Id, out var cached)) return cached;
                    bool any = false;
                    double x = double.PositiveInfinity, y = double.PositiveInfinity;
                    double r = double.NegativeInfinity, bot = double.NegativeInfinity;
                    void Include(Box b)
                    {
                        if (b.Width <= 0 || b.Height <= 0) return;
                        any = true;
                        if (b.X < x) x = b.X;
                        if (b.Y < y) y = b.Y;
                        if (b.Right > r) r = b.Right;
                        if (b.Bottom > bot) bot = b.Bottom;
                    }
                    for (int i = 0; i < g.Nodes.Count; i++)
                    {
                        var n = g.Nodes[i];
                        Include(new Box(n.CurrentTop.X, n.CurrentTop.Y, n.Width, n.Height));
                    }
                    for (int i = 0; i < g.NonNodes.Count; i++)
                    {
                        var note = g.NonNodes[i];
                        var b = note.Bounds;
                        if (ownerTops != null && ownerTops.TryGetValue(note.Id, out var top))
                            b = new Box(top.X - nodeDelta.X, top.Y - nodeDelta.Y, b.Width, b.Height);
                        Include(b);
                    }
                    for (int i = 0; i < g.Children.Count; i++)
                    {
                        var cb = AsMember(g.Children[i]);
                        if (cb.HasValue) Include(cb.Value);
                    }
                    Box? res = any ? new Box(x, y, r - x, bot - y) : (Box?)null;
                    contentCache[g.Id] = res;
                    return res;
                }
                // A parent sees a blob child as its content grown by MemberPadding, not as its own box.
                Box? AsMember(HierarchyGroup g)
                {
                    var own = Measure(g);
                    if (!(g.MemberPadding is Padding p)) return own;
                    var content = Content(g);
                    return content.HasValue ? Pad(content.Value, p) : (Box?)null;
                }
                Box? Measure(HierarchyGroup g)
                {
                    var content = Content(g);
                    if (!content.HasValue) return null;
                    if (!boxes.ContainsKey(g.Id)) boxes.Add(g.Id, Pad(content.Value, g.Padding));
                    return boxes[g.Id];
                }
                for (int i = 0; i < target.Hierarchy.Groups.Count; i++) Measure(target.Hierarchy.Groups[i]);
            }
            if (ownerTops == null && target.Bounds.Width > 0 && target.Bounds.Height > 0) boxes[target.Id] = target.Bounds;
            return boxes;
        }
        private static void CollectGroups(HierarchyGroup g, Dictionary<Guid, HierarchyGroup> seen, List<HierarchyGroup> output)
        {
            // A completed child can occur under more than one parent. The inner
            // solver checks ownership. A reference to an active ancestor is a cycle.
            if (g == null) throw new InvalidOperationException("Invalid or cyclic hierarchy group.");
            if (!seen.TryAdd(g.Id, null))
            {
                if (ReferenceEquals(seen[g.Id], g)) return;
                throw new InvalidOperationException("Invalid or cyclic hierarchy group.");
            }
            output.Add(g);
            for (int i = 0; i < g.Children.Count; i++) CollectGroups(g.Children[i], seen, output);
            seen[g.Id] = g;
        }
        internal static bool Measurable(Box b) => Graph.Finite(b.X) && Graph.Finite(b.Y) && Graph.Finite(b.Width) && Graph.Finite(b.Height)
            && Graph.Finite(b.Right) && Graph.Finite(b.Bottom) && b.Width > 0 && b.Height > 0;
        private static bool SamePivot(double a, double b) => Math.Abs(a - b) <= FloatTolerance(b);
        private static double FloatTolerance(double value) => Math.Max(1e-7, 2 * Math.Abs((double)MathF.BitIncrement((float)value) - (float)value));
        internal static Box Translate(Box b, double dx, double dy) => new Box(b.X + dx, b.Y + dy, b.Width, b.Height);
    }

    public static class GroupTidy
    {
        private const double CloseUpX = 100, CloseUpY = 80;
        private const double ColumnSnap = 25, RowSnap = 40;
        private const double Epsilon = 1e-7;
        private const int MaxPasses = 20;
        private sealed class Row
        {
            internal readonly List<Guid> Members = new List<Guid>();
            internal double Top, FirstHeight;
        }

        public static Result Solve(IReadOnlyDictionary<Guid, Box> targets, IReadOnlyList<Box> obstacles, Options options)
            => Solve(targets, obstacles, options, null);

        internal static Result Solve(IReadOnlyDictionary<Guid, Box> targets, IReadOnlyList<Box> obstacles, Options options, WireTidyPlan wires,
            IReadOnlyDictionary<Guid, Box> alignmentBoxes = null)
        {
            double gx = options.GroupGapX, gy = options.GroupGapY;
            if (!Graph.Finite(gx) || !Graph.Finite(gy) || gx < 0 || gy < 0)
                return new Result { Diagnostic = "Group gaps must be finite and non-negative." };
            foreach (var b in targets.Values)
                if (!FormatAllSolver.Measurable(b))
                    return new Result { Diagnostic = "Group and obstacle bounds must be finite and measurable." };
            for (int i = 0; i < obstacles.Count; i++)
                if (!FormatAllSolver.Measurable(obstacles[i]))
                    return new Result { Diagnostic = "Group and obstacle bounds must be finite and measurable." };

            double reachX = Math.Max(CloseUpX, gx), reachY = Math.Max(CloseUpY, gy);
            int count = targets.Count;
            // Pre-tag boxes (raw groups unioned with satellites) define rows,
            // columns and snap references. Tags participate only in clearance.
            var originals = alignmentBoxes ?? targets;
            var reserve = new Dictionary<Guid, Padding>(count);
            var boxes = new Dictionary<Guid, Box>(count);
            var translations = new Dictionary<Guid, Vec2>(count);
            var keys = new Guid[count];
            int ki = 0;
            foreach (var p in targets)
            {
                var orig = originals[p.Key];
                reserve.Add(p.Key, GroupFootprint.Margins(orig, p.Value));
                boxes.Add(p.Key, orig);
                // All coordinates are reconstructed from the starting box and an integer
                // translation, including across passes. Fractional padding stays rigid.
                translations.Add(p.Key, new Vec2(0, 0));
                keys[ki++] = p.Key;
            }
            Box Footprint(Guid id, Box box) => GroupFootprint.Expand(box, reserve[id]);
            double SnapX(Guid id, double x) => originals[id].X + LayoutSolver.Round(x - originals[id].X);
            double SnapY(Guid id, double y) => originals[id].Y + LayoutSolver.Round(y - originals[id].Y);
            double GapX(Guid id, double x) => originals[id].X + Math.Ceiling(x - originals[id].X - Epsilon);
            double GapY(Guid id, double y) => originals[id].Y + Math.Ceiling(y - originals[id].Y - Epsilon);
            bool changed = false, relaxedClearance = false;
            int rounds = 0;
            bool constrained = wires != null && wires.HasBounds;
            var orderY = new Guid[count];
            var orderX = new Guid[count];
            for (; rounds < MaxPasses;)
            {
                rounds++;
                Array.Copy(keys, orderY, count);
                Array.Sort(orderY, (a, b) =>
                {
                    var ba = boxes[a]; var bb = boxes[b];
                    int c = ba.Y.CompareTo(bb.Y);
                    if (c == 0) c = ba.X.CompareTo(bb.X);
                    return c != 0 ? c : a.CompareTo(b);
                });
                var rows = new List<Row>();
                for (int i = 0; i < count; i++)
                {
                    var id = orderY[i];
                    var b = boxes[id];
                    var row = rows.Count > 0 ? rows[rows.Count - 1] : null;
                    if (row == null || Math.Abs(b.Y - row.Top) > Math.Min(RowSnap, .25 * Math.Min(b.Height, row.FirstHeight)) + Epsilon)
                    {
                        row = new Row { Top = b.Y, FirstHeight = b.Height };
                        rows.Add(row);
                    }
                    row.Members.Add(id);
                }

                var lefts = new Dictionary<Guid, double>(count);
                if (!constrained)
                {
                    Array.Copy(keys, orderX, count);
                    Array.Sort(orderX, (a, b) =>
                    {
                        int c = boxes[a].X.CompareTo(boxes[b].X);
                        return c != 0 ? c : a.CompareTo(b);
                    });
                    var columns = new List<List<Guid>>();
                    for (int i = 0; i < count; i++)
                    {
                        var id = orderX[i];
                        var column = columns.Count > 0 ? columns[columns.Count - 1] : null;
                        if (column == null || boxes[id].X - boxes[column[0]].X > ColumnSnap + Epsilon)
                        {
                            column = new List<Guid>(); columns.Add(column);
                        }
                        column.Add(id);
                    }
                    for (int ci = 0; ci < columns.Count; ci++)
                    {
                        var column = columns[ci];
                        double left = boxes[column[0]].X;
                        // The smallest-Guid representative prevents snap/even/push
                        // interactions from changing the snap reference between passes.
                        Guid minId = column[0];
                        double maxX = left;
                        for (int i = 1; i < column.Count; i++)
                        {
                            var id = column[i];
                            if (id.CompareTo(minId) < 0) minId = id;
                            double x = boxes[id].X;
                            if (x > maxX) maxX = x;
                        }
                        double anchor = boxes[minId].X;
                        bool aligned = maxX - left < 1 - Epsilon;
                        for (int i = 0; i < column.Count; i++)
                        {
                            var id = column[i];
                            lefts[id] = aligned ? boxes[id].X : SnapX(id, anchor);
                        }
                    }
                }
                else
                {
                    // Wire positions are relational, including between rows. Solve
                    // them together with same-row clearance in the horizontal step.
                    // Current positions enter only through the movement objective;
                    // snapping/evening must not continually pull against a bound.
                    var currentFootprints = new Dictionary<Guid, Box>(count);
                    foreach (var p in boxes) currentFootprints.Add(p.Key, Footprint(p.Key, p.Value));
                    Dictionary<Guid, double> Horizontal(bool clearance)
                    {
                        var wireBounds = wires.Bounds(currentFootprints, clearance);
                        var preferred = HorizontalConstraints.Solve(keys, wireBounds);
                        if (preferred == null) return null;
                        var bounds = new List<HorizontalConstraints.Bound>(wireBounds.Length + count);
                        bounds.AddRange(wireBounds);
                        for (int ri = 0; ri < rows.Count; ri++)
                        {
                            var rMembers = rows[ri].Members;
                            if (rMembers.Count <= 1) continue;
                            var members = rMembers.ToArray();
                            Array.Sort(members, (a, b) =>
                            {
                                int c = (boxes[a].X + preferred[a]).CompareTo(boxes[b].X + preferred[b]);
                                return c != 0 ? c : a.CompareTo(b);
                            });
                            for (int i = 1; i < members.Length; i++)
                                bounds.Add(new HorizontalConstraints.Bound(members[i - 1], members[i],
                                    currentFootprints[members[i - 1]].Right + gx - currentFootprints[members[i]].X));
                        }
                        return HorizontalConstraints.Solve(keys, bounds);
                    }
                    var shifts = Horizontal(true);
                    bool keepClearance = shifts != null;
                    if (shifts == null)
                    {
                        relaxedClearance = true;
                        shifts = Horizontal(false);
                    }
                    if (shifts == null) return new Result { Diagnostic = "Wire-aware tidy has no rigid horizontal placement." };
                    CloseUp(shifts);
                    for (int i = 0; i < count; i++)
                    {
                        var id = keys[i];
                        lefts[id] = boxes[id].X + shifts[id];
                    }

                    // Close small gaps by moving groups left only, as far as their
                    // incoming wires allow. The first group of a row stays put, so
                    // repeated runs cannot drift.
                    void CloseUp(Dictionary<Guid, double> moved)
                    {
                        var incoming = wires.Bounds(currentFootprints, keepClearance).ToLookup(b => b.To);
                        var pairs = new List<(Guid Previous, Guid Id)>();
                        foreach (var row in rows)
                        {
                            var members = row.Members.OrderBy(id => boxes[id].X + moved[id]).ThenBy(id => id).ToArray();
                            for (int i = 1; i < members.Length; i++)
                            {
                                // The solve may already have widened a small gap.
                                double old = currentFootprints[members[i]].X - currentFootprints[members[i - 1]].Right;
                                double gap = old + moved[members[i]] - moved[members[i - 1]];
                                if (gap < reachX - Epsilon || (old >= 0 && old < reachX - Epsilon)) pairs.Add((members[i - 1], members[i]));
                            }
                        }
                        bool closing = true;
                        while (closing)
                        {
                            closing = false;
                            foreach (var (previous, id) in pairs)
                            {
                                double shift = Math.Ceiling(currentFootprints[previous].Right + moved[previous] + gx
                                    - currentFootprints[id].X - Epsilon);
                                // Round wire bounds exactly as the solve does, without tolerance.
                                foreach (var b in incoming[id])
                                    shift = Math.Max(shift, Math.Ceiling(b.Gap) + (b.From == Guid.Empty ? 0 : moved[b.From]));
                                if (shift >= moved[id]) continue;
                                moved[id] = shift;
                                closing = true;
                            }
                        }
                    }
                }

                var placed = new List<Box>(obstacles.Count + count);
                placed.AddRange(obstacles);
                // Bottoms before this pass. Closing one gap must not make the
                // next one look too large to close.
                var oldBottoms = new List<double>(obstacles.Count + count);
                foreach (var obstacle in obstacles) oldBottoms.Add(obstacle.Bottom);
                var next = new Dictionary<Guid, Box>(count);
                for (int ri = 0; ri < rows.Count; ri++)
                {
                    var row = rows[ri];
                    var rMembers = row.Members;
                    double maxY = double.NegativeInfinity;
                    Guid minId = rMembers[0];
                    double top = double.NegativeInfinity;
                    for (int i = 0; i < rMembers.Count; i++)
                    {
                        var id = rMembers[i];
                        var bx = boxes[id];
                        if (bx.Y > maxY) maxY = bx.Y;
                        if (id.CompareTo(minId) < 0) minId = id;
                        var res = reserve[id];
                        var fp = Footprint(id, bx);
                        double x = lefts[id] - res.Left;
                        double xRight = x + fp.Width;
                        double rowTopBound = row.Top - res.Top - Epsilon;
                        double maxAboveBottom = double.NegativeInfinity, maxOldBottom = double.NegativeInfinity;
                        for (int pi = 0; pi < placed.Count; pi++)
                        {
                            var p = placed[pi];
                            if (!(p.Y < rowTopBound) || !Overlap(p.X, p.Right, x, xRight)) continue;
                            maxAboveBottom = Math.Max(maxAboveBottom, p.Bottom);
                            maxOldBottom = Math.Max(maxOldBottom, oldBottoms[pi]);
                        }
                        double candTop = maxAboveBottom == double.NegativeInfinity ? row.Top
                            : (row.Top - res.Top - Math.Max(maxOldBottom, maxAboveBottom) < reachY - Epsilon ? maxAboveBottom + gy + res.Top : row.Top);
                        if (candTop > top) top = candTop;
                    }
                    bool aligned = maxY - row.Top < 1 - Epsilon;
                    double rowAnchor = boxes[minId].Y;

                    var sortedMembers = rMembers.Count == 1 ? new[] { rMembers[0] } : rMembers.ToArray();
                    if (sortedMembers.Length > 1)
                        Array.Sort(sortedMembers, (a, b) =>
                        {
                            int c = lefts[a].CompareTo(lefts[b]);
                            return c != 0 ? c : a.CompareTo(b);
                        });
                    var rowBoxes = new Box[sortedMembers.Length];
                    var rowFootprints = new Box[sortedMembers.Length];
                    double maxSameRowRight = double.NegativeInfinity, maxOldRight = double.NegativeInfinity;
                    for (int i = 0; i < sortedMembers.Length; i++)
                    {
                        var id = sortedMembers[i];
                        var b = boxes[id]; double x = lefts[id];
                        double y = Math.Abs(top - row.Top) > Epsilon ? GapY(id, top)
                            : aligned ? b.Y : SnapY(id, rowAnchor);
                        // Only earlier neighbours in this snapped row may push right.
                        if (!constrained && i > 0)
                        {
                            double leftRes = reserve[id].Left;
                            if (x - leftRes - Math.Max(maxOldRight, maxSameRowRight) < reachX - Epsilon) x = GapX(id, maxSameRowRight + gx + leftRes);
                        }
                        maxOldRight = Math.Max(maxOldRight, lefts[id] + b.Width + reserve[id].Right);
                        var resultBox = new Box(x, y, b.Width, b.Height);
                        var fp = Footprint(id, resultBox);
                        rowBoxes[i] = resultBox;
                        rowFootprints[i] = fp;
                        if (fp.Right > maxSameRowRight) maxSameRowRight = fp.Right;
                    }
                    // Fixed objects and already placed rows can only move this
                    // entire row downward, including obstacles below its old top.
                    while (true)
                    {
                        double push = 0;
                        for (int i = 0; i < sortedMembers.Length; i++)
                        {
                            var b = rowFootprints[i];
                            double byMin = b.Y - gy, byMax = b.Bottom + gy;
                            double bxMin = b.X - gx, bxMax = b.Right + gx;
                            for (int pi = 0; pi < placed.Count; pi++)
                            {
                                var p = placed[pi];
                                if (Overlap(p.Y, p.Bottom, byMin, byMax) && Overlap(p.X, p.Right, bxMin, bxMax))
                                {
                                    double cand = Math.Ceiling(p.Bottom + gy - b.Y - Epsilon);
                                    if (cand > push) push = cand;
                                }
                            }
                        }
                        if (push <= 0) break;
                        for (int i = 0; i < sortedMembers.Length; i++)
                        {
                            rowBoxes[i] = FormatAllSolver.Translate(rowBoxes[i], 0, push);
                            rowFootprints[i] = FormatAllSolver.Translate(rowFootprints[i], 0, push);
                        }
                    }
                    for (int i = 0; i < sortedMembers.Length; i++)
                    {
                        next.Add(sortedMembers[i], rowBoxes[i]);
                        placed.Add(rowFootprints[i]);
                        oldBottoms.Add(Footprint(sortedMembers[i], boxes[sortedMembers[i]]).Bottom);
                    }
                }
                changed = false;
                for (int i = 0; i < count; i++)
                {
                    var id = keys[i];
                    var nBox = next[id];
                    var orig = originals[id];
                    var nt = new Vec2(LayoutSolver.Round(nBox.X - orig.X), LayoutSolver.Round(nBox.Y - orig.Y));
                    var oldT = translations[id];
                    if (nt.X != oldT.X || nt.Y != oldT.Y) changed = true;
                    translations[id] = nt;
                }
                boxes = next;
                if (!changed) break;
            }
            var notices = changed ? new[] { "Unstable: format-all tidy did not settle; kept the last result." } : Array.Empty<string>();
            var finalBoxes = new SortedDictionary<Guid, Box>();
            foreach (var p in boxes) finalBoxes.Add(p.Key, Footprint(p.Key, p.Value));
            return new Result { Success = true, GroupBoxes = finalBoxes, Rounds = rounds,
                Unstable = changed, WireFallback = relaxedClearance, Log = notices, Notices = notices };
        }

        private static bool Overlap(double a, double ar, double b, double br) => ar > b + Epsilon && br > a + Epsilon;
    }
}
