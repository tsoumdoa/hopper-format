using System;
using System.Collections.Generic;
using System.Linq;

namespace HopperFormat.Layout
{
    internal sealed class WireTidyPlan
    {
        internal sealed class Satellite
        {
            internal Guid Owner;
            internal NonNodeMember Member;
            internal Box Bounds;
        }

        private readonly struct ForwardWire
        {
            internal readonly Guid From, To;
            internal readonly double OutputGripX, InputGripX, FromInnerDx, ToInnerDx;
            internal readonly bool HasClearance;
            internal ForwardWire(Guid from, Guid to, double outputGripX, double inputGripX, double fromInnerDx, double toInnerDx, bool hasClearance)
            {
                From = from; To = to; OutputGripX = outputGripX; InputGripX = inputGripX;
                FromInnerDx = fromInnerDx; ToInnerDx = toInnerDx; HasClearance = hasClearance;
            }
        }

        // Layout footprints (including group tags), never the raw output group boxes.
        // Wire bounds use changes in these origins, so rigid translations stay valid.
        internal Dictionary<Guid, Box> Boxes;
        // The pre-tag layout box, including satellites as on main.
        internal Dictionary<Guid, Box> AlignmentBoxes;
        internal List<Box> Obstacles;
        internal readonly List<Satellite> Satellites = new List<Satellite>();
        private ForwardWire[] forward = Array.Empty<ForwardWire>();
        private Dictionary<Guid, Box> initial;
        internal bool HasBounds => forward.Length > 0;

        internal static WireTidyPlan Create(FormatAllSnapshot snapshot, (Guid Id, Result Result)[] solved,
            Dictionary<Guid, Dictionary<Guid, NonNodeMember>> members, Dictionary<Guid, Box> boxes, List<Box> obstacles,
            IReadOnlyDictionary<Guid, Guid> aliases, IReadOnlyDictionary<Guid, Guid[]> nodeIds,
            IReadOnlyDictionary<Guid, Box> alignmentBoxes)
        {
            var plan = new WireTidyPlan { Boxes = new Dictionary<Guid, Box>(boxes),
                AlignmentBoxes = new Dictionary<Guid, Box>(alignmentBoxes), Obstacles = new List<Box>(obstacles) };
            if (snapshot.LooseObjects.Count == 0 && snapshot.Wires.Count == 0)
            {
                plan.initial = new Dictionary<Guid, Box>(plan.Boxes);
                return plan;
            }

            var owners = new Dictionary<Guid, Guid>();
            var innerDx = new Dictionary<Guid, double>();
            var innerDy = new Dictionary<Guid, double>();
            var sortedSolved = new (Guid Id, Result Result)[solved.Length];
            Array.Copy(solved, sortedSolved, solved.Length);
            Array.Sort(sortedSolved, (a, b) => a.Id.CompareTo(b.Id));
            for (int i = 0; i < sortedSolved.Length; i++)
            {
                var root = sortedSolved[i];
                var rootMembers = members[root.Id];
                foreach (var p in root.Result.Tops)
                    if (owners.TryAdd(p.Key, root.Id))
                    {
                        var bounds = rootMembers[p.Key].Bounds;
                        innerDx.Add(p.Key, p.Value.X - bounds.X);
                        innerDy.Add(p.Key, p.Value.Y - bounds.Y);
                    }
            }
            // A label-only alias's additional physical members follow its node
            // during composition even though its root has no independent solve.
            if (aliases.Count > 0)
            {
                foreach (var alias in aliases.OrderBy(p => p.Key))
                {
                    var anchor = nodeIds[alias.Key][0];
                    if (!owners.TryGetValue(anchor, out var owner)) continue;
                    double rdx = LayoutSolver.Round(innerDx[anchor]);
                    double rdy = LayoutSolver.Round(innerDy[anchor]);
                    foreach (var member in members[alias.Key].Values)
                    {
                        if (!owners.TryAdd(member.Id, owner)) continue;
                        innerDx.Add(member.Id, rdx);
                        innerDy.Add(member.Id, rdy);
                    }
                }
            }

            if (snapshot.LooseObjects.Count > 0 && snapshot.Wires.Count > 0)
            {
                // Membership for satellite classification includes fixed roots. A
                // neighbour outside this map (including another loose object) disqualifies.
                var membership = new Dictionary<Guid, List<Guid>>();
                foreach (var p in members)
                {
                    var owner = aliases.TryGetValue(p.Key, out var resolved) ? resolved : p.Key;
                    foreach (var id in p.Value.Keys)
                    {
                        if (!membership.TryGetValue(id, out var list)) membership.Add(id, list = new List<Guid>(1));
                        if (!list.Contains(owner)) list.Add(owner);
                    }
                }
                var looseById = new HashSet<Guid>(snapshot.LooseObjects.Count);
                var sortedLoose = new NonNodeMember[snapshot.LooseObjects.Count];
                for (int i = 0; i < snapshot.LooseObjects.Count; i++)
                {
                    sortedLoose[i] = snapshot.LooseObjects[i];
                    looseById.Add(sortedLoose[i].Id);
                }
                Array.Sort(sortedLoose, (a, b) => a.Id.CompareTo(b.Id));

                var wiresByLoose = new Dictionary<Guid, List<WireX>>();
                for (int i = 0; i < snapshot.Wires.Count; i++)
                {
                    var w = snapshot.Wires[i];
                    if (looseById.Contains(w.From))
                    {
                        if (!wiresByLoose.TryGetValue(w.From, out var list)) wiresByLoose.Add(w.From, list = new List<WireX>());
                        list.Add(w);
                    }
                    if (w.To != w.From && looseById.Contains(w.To))
                    {
                        if (!wiresByLoose.TryGetValue(w.To, out var list)) wiresByLoose.Add(w.To, list = new List<WireX>());
                        list.Add(w);
                    }
                }

                Dictionary<Box, int> removedObstacles = null;
                for (int li = 0; li < sortedLoose.Length; li++)
                {
                    var loose = sortedLoose[li];
                    if (!wiresByLoose.TryGetValue(loose.Id, out var touching) || touching.Count == 0) continue;
                    Guid singleRoot = Guid.Empty;
                    bool validRoot = true;
                    for (int i = 0; i < touching.Count; i++)
                    {
                        var w = touching[i];
                        var neighbour = w.From == loose.Id ? w.To : w.From;
                        if (!membership.TryGetValue(neighbour, out var nRoots)) { validRoot = false; break; }
                        for (int r = 0; r < nRoots.Count; r++)
                        {
                            var nr = nRoots[r];
                            if (singleRoot == Guid.Empty) singleRoot = nr;
                            else if (singleRoot != nr) { validRoot = false; break; }
                        }
                        if (!validRoot) break;
                    }
                    if (!validRoot || singleRoot == Guid.Empty || !boxes.ContainsKey(singleRoot)) continue;

                    var protect = new List<WireX>(touching.Count);
                    for (int i = 0; i < touching.Count; i++)
                    {
                        var w = touching[i];
                        if (Graph.Finite(w.OutputGripX) && Graph.Finite(w.InputGripX) && w.OutputGripX <= w.InputGripX)
                            protect.Add(w);
                    }
                    var desired = new double[protect.Count];
                    for (int i = 0; i < protect.Count; i++)
                    {
                        var w = protect[i];
                        desired[i] = innerDx.GetValueOrDefault(w.From == loose.Id ? w.To : w.From);
                    }
                    Array.Sort(desired);
                    double dx = Median(desired);
                    (double Lower, double Upper) Window(bool clearance)
                    {
                        double lower = double.NegativeInfinity, upper = double.PositiveInfinity;
                        for (int i = 0; i < protect.Count; i++)
                        {
                            var w = protect[i];
                            double margin = clearance && w.InputGripX - w.OutputGripX >= 20 ? 20 : 0;
                            if (w.From == loose.Id) upper = Math.Min(upper, Math.Floor(w.InputGripX + innerDx.GetValueOrDefault(w.To) - margin - w.OutputGripX));
                            else lower = Math.Max(lower, Math.Ceiling(w.OutputGripX + innerDx.GetValueOrDefault(w.From) + margin - w.InputGripX));
                        }
                        return (lower, upper);
                    }
                    var window = Window(true);
                    if (window.Lower > window.Upper) window = Window(false);
                    double lower = window.Lower, upper = window.Upper;
                    if (lower > upper) continue; // not representable by a rigid satellite
                    dx = Math.Max(lower, Math.Min(upper, LayoutSolver.Round(dx)));
                    var desiredY = new double[protect.Count];
                    for (int i = 0; i < protect.Count; i++)
                    {
                        var w = protect[i];
                        desiredY[i] = innerDy.GetValueOrDefault(w.From == loose.Id ? w.To : w.From);
                    }
                    Array.Sort(desiredY);
                    double preferredY = LayoutSolver.Round(Median(desiredY));
                    var b = FormatAllSolver.Translate(loose.Bounds, dx, preferredY);
                    // Place the satellite once relative to its owner before rigid tidy.
                    // It then participates in the owner's footprint and follows every
                    // row push, so downstream groups see its final position.
                    int avoidCount = 1 + plan.Satellites.Count;
                    var avoid = new Box[avoidCount];
                    avoid[0] = boxes[singleRoot];
                    for (int i = 0; i < plan.Satellites.Count; i++) avoid[i + 1] = plan.Satellites[i].Bounds;
                    var candidates = new double[1 + 2 * avoidCount];
                    candidates[0] = 0.0;
                    for (int i = 0; i < avoidCount; i++)
                    {
                        candidates[1 + 2 * i] = Math.Floor(avoid[i].Y - b.Bottom);
                        candidates[2 + 2 * i] = Math.Ceiling(avoid[i].Bottom - b.Y);
                    }
                    Array.Sort(candidates, (x, y) =>
                    {
                        int c = Math.Abs(x).CompareTo(Math.Abs(y));
                        return c != 0 ? c : x.CompareTo(y);
                    });
                    double dy = 0;
                    for (int ci = 0; ci < candidates.Length; ci++)
                    {
                        var shifted = FormatAllSolver.Translate(b, 0, candidates[ci]);
                        bool ok = true;
                        for (int ai = 0; ai < avoidCount; ai++)
                            if (Overlaps(shifted, avoid[ai])) { ok = false; break; }
                        if (ok) { dy = candidates[ci]; break; }
                    }
                    b = FormatAllSolver.Translate(b, 0, dy);
                    plan.Satellites.Add(new Satellite { Owner = singleRoot, Member = loose, Bounds = b });
                    removedObstacles ??= new Dictionary<Box, int>();
                    removedObstacles[loose.Bounds] = removedObstacles.GetValueOrDefault(loose.Bounds) + 1;
                    owners.Add(loose.Id, singleRoot); innerDx.Add(loose.Id, dx);
                    var group = plan.Boxes[singleRoot];
                    double x = Math.Min(group.X, b.X), y0 = Math.Min(group.Y, b.Y);
                    plan.Boxes[singleRoot] = new Box(x, y0, Math.Max(group.Right, b.Right) - x, Math.Max(group.Bottom, b.Bottom) - y0);
                    plan.AlignmentBoxes[singleRoot] = GroupFootprint.Union(plan.AlignmentBoxes[singleRoot], b);
                }

                if (removedObstacles != null)
                {
                    var filtered = new List<Box>(plan.Obstacles.Count);
                    for (int i = 0; i < plan.Obstacles.Count; i++)
                    {
                        var ob = plan.Obstacles[i];
                        if (removedObstacles.TryGetValue(ob, out int cnt) && cnt > 0)
                        {
                            removedObstacles[ob] = cnt - 1;
                            continue;
                        }
                        filtered.Add(ob);
                    }
                    plan.Obstacles = filtered;
                }
            }

            plan.initial = new Dictionary<Guid, Box>(plan.Boxes);
            if (snapshot.Wires.Count > 0)
            {
                var fwd = new List<ForwardWire>();
                for (int i = 0; i < snapshot.Wires.Count; i++)
                {
                    var w = snapshot.Wires[i];
                    owners.TryGetValue(w.From, out var from); owners.TryGetValue(w.To, out var to);
                    if (from == to || !Graph.Finite(w.OutputGripX) || !Graph.Finite(w.InputGripX) || w.OutputGripX > w.InputGripX) continue;
                    innerDx.TryGetValue(w.From, out double fromDx);
                    innerDx.TryGetValue(w.To, out double toDx);
                    fwd.Add(new ForwardWire(from, to, w.OutputGripX, w.InputGripX, fromDx, toDx, w.InputGripX - w.OutputGripX >= 20));
                }
                plan.forward = fwd.ToArray();
            }
            return plan;
        }

        internal HorizontalConstraints.Bound[] Bounds(Dictionary<Guid, Box> current, bool clearance)
        {
            var result = new HorizontalConstraints.Bound[forward.Length];
            for (int i = 0; i < forward.Length; i++)
            {
                ref readonly var w = ref forward[i];
                double fromDx = w.FromInnerDx;
                double toDx = w.ToInnerDx;
                if (w.From != Guid.Empty) fromDx += current[w.From].X - initial[w.From].X;
                if (w.To != Guid.Empty) toDx += current[w.To].X - initial[w.To].X;
                double margin = clearance && w.HasClearance ? 20 : 0;
                result[i] = new HorizontalConstraints.Bound(w.From, w.To,
                    w.OutputGripX + fromDx + margin - w.InputGripX - toDx);
            }
            return result;
        }

        private static bool Overlaps(Box a, Box b) => a.Right > b.X && b.Right > a.X && a.Bottom > b.Y && b.Bottom > a.Y;
        private static double Median(double[] sorted) => sorted.Length == 0 ? 0
            : Math.Max(sorted[(sorted.Length - 1) / 2], Math.Min(0, sorted[sorted.Length / 2]));
    }
}
