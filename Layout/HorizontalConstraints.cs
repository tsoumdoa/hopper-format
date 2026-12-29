using System;
using System.Collections.Generic;
using System.Linq;

namespace HopperFormat.Layout
{
    // Integral difference constraints, with an L1 movement objective. The dual is
    // a min-cost circulation: hard edges have unbounded capacity; the two edges
    // through zero price movement on either side of each preferred position.
    internal static class HorizontalConstraints
    {
        internal readonly struct Bound
        {
            internal readonly Guid From, To;
            internal readonly double Gap;
            internal Bound(Guid from, Guid to, double gap) { From = from; To = to; Gap = gap; }
        }

        private struct Arc
        {
            internal int From, To, Reverse;
            internal long Capacity;
            // Never decrement a hard edge. A large numeric capacity alone would
            // become finite after augmentation and eventually admit infeasibility.
            internal bool Unbounded;
            internal double Cost;
        }

        internal static Dictionary<Guid, double> Solve(IEnumerable<Guid> ids, IEnumerable<Bound> bounds)
        {
            var idList = new List<Guid>();
            foreach (var id in ids)
                if (id != Guid.Empty) idList.Add(id);
            idList.Sort();
            int unique = 0;
            for (int i = 0; i < idList.Count; i++)
                if (i == 0 || idList[i] != idList[i - 1]) idList[unique++] = idList[i];
            int n = unique + 1;
            var keys = new Guid[n];
            keys[0] = Guid.Empty;
            for (int i = 0; i < unique; i++) keys[i + 1] = idList[i];
            var index = new Dictionary<Guid, int>(n);
            for (int i = 0; i < n; i++) index.Add(keys[i], i);

            // Parallel unbounded (from, to) bounds are dominated by their tightest
            // ceiling gap; keeping that unique arc produces identical relaxations.
            const long infinite = long.MaxValue / 4;
            // Use a dense table for small inputs and sorted keys for larger
            // ones. Both enumerate constraints in (from, to) order.
            int cells = n <= 64 ? n * n : 0;
            Span<double> dense = cells <= 1024 ? stackalloc double[cells] : new double[cells];
            dense.Fill(double.NegativeInfinity);
            var sparse = cells == 0 ? new Dictionary<(int From, int To), double>() : null;
            int count = 0;
            foreach (var b in bounds)
            {
                int from = index[b.From], to = index[b.To];
                double gap = Math.Ceiling(b.Gap);
                if (from == to)
                {
                    if (gap > 0) return null;
                    continue;
                }
                if (sparse == null)
                {
                    ref double current = ref dense[from * n + to];
                    if (current == double.NegativeInfinity) count++;
                    if (gap > current) current = gap;
                }
                else if (!sparse.TryGetValue((from, to), out double previousGap) || gap > previousGap)
                    sparse[(from, to)] = gap;
            }

            var arcs = new Arc[((sparse?.Count ?? count) + 2 * (n - 1)) * 2];
            int arcCount = 0;
            void Add(int from, int to, double cost, long capacity)
            {
                int a = arcCount;
                arcs[arcCount++] = new Arc { From = from, To = to, Cost = cost, Capacity = capacity,
                    Unbounded = capacity == infinite, Reverse = a + 1 };
                arcs[arcCount++] = new Arc { From = to, To = from, Cost = -cost, Reverse = a };
            }
            if (sparse == null)
            {
                for (int from = 0; from < n; from++)
                    for (int to = 0; to < n; to++)
                    {
                        double gap = dense[from * n + to];
                        if (gap != double.NegativeInfinity) Add(from, to, -gap, infinite);
                    }
            }
            else
            {
                var pairs = sparse.Keys.ToArray();
                Array.Sort(pairs);
                foreach (var pair in pairs) Add(pair.From, pair.To, -sparse[pair], infinite);
            }
            // Check feasibility before adding the finite movement costs. Otherwise
            // a cycle through an objective edge can keep masking an infeasible
            // hard cycle, and cancellation never reaches the fallback in GroupTidy.
            var distance = new double[n];
            for (int pass = 0; pass < n; pass++)
            {
                bool changed = false;
                for (int a = 0; a < arcCount; a += 2) // forward bounds only
                {
                    ref readonly var edge = ref arcs[a];
                    double candidate = distance[edge.From] + edge.Cost;
                    if (distance[edge.To] <= candidate) continue;
                    distance[edge.To] = candidate;
                    changed = true;
                }
                if (!changed) break;
                if (pass == n - 1) return null;
            }
            for (int i = 1; i < n; i++)
            {
                Add(0, i, 0, 1);
                Add(i, 0, 0, 1);
            }

            var previous = new int[n];
            var active = new bool[n];
            var nextActive = new bool[n];
            while (true)
            {
                Array.Clear(distance, 0, n);
                Array.Fill(previous, -1);
                Array.Fill(active, true);
                Array.Clear(nextActive, 0, n);
                int changed = -1;
                for (int pass = 0; pass < n; pass++)
                {
                    changed = -1;
                    for (int a = 0; a < arcCount; a++)
                    {
                        ref readonly var edge = ref arcs[a];
                        if (edge.Capacity == 0 || (!active[edge.From] && !nextActive[edge.From])) continue;
                        double cand = distance[edge.From] + edge.Cost;
                        if (distance[edge.To] <= cand) continue;
                        distance[edge.To] = cand;
                        previous[edge.To] = a;
                        changed = edge.To;
                        nextActive[edge.To] = true;
                    }
                    if (changed < 0) break;
                    var tmp = active; active = nextActive; nextActive = tmp;
                    Array.Clear(nextActive, 0, n);
                }
                if (changed < 0)
                {
                    var result = new Dictionary<Guid, double>(n - 1);
                    double d0 = distance[0];
                    for (int i = 1; i < n; i++) result.Add(keys[i], d0 - distance[i]);
                    return result;
                }
                for (int i = 0; i < n; i++) changed = arcs[previous[changed]].From;
                int at = changed;
                long amount = infinite;
                do
                {
                    ref readonly var edge = ref arcs[previous[at]];
                    if (!edge.Unbounded && edge.Capacity < amount) amount = edge.Capacity;
                    at = edge.From;
                } while (at != changed);
                if (amount == infinite) return null;
                do
                {
                    int arcIdx = previous[at];
                    ref var edge = ref arcs[arcIdx];
                    if (!edge.Unbounded) edge.Capacity -= amount;
                    if (!arcs[edge.Reverse].Unbounded) arcs[edge.Reverse].Capacity += amount;
                    at = edge.From;
                } while (at != changed);
            }
        }
    }
}
