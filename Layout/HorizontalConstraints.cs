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
            Arc[] arcs;
            int arcCount;
            if (n <= 64)
            {
                int matLen = n * n;
                Span<double> mat = matLen <= 1024 ? stackalloc double[matLen] : new double[matLen];
                mat.Fill(double.NegativeInfinity);
                int dCount = 0;
                foreach (var b in bounds)
                {
                    int from = index[b.From], to = index[b.To];
                    double ceilGap = Math.Ceiling(b.Gap);
                    if (from == to)
                    {
                        if (ceilGap > 0) return null;
                        continue;
                    }
                    int cell = from * n + to;
                    if (mat[cell] == double.NegativeInfinity) { mat[cell] = ceilGap; dCount++; }
                    else if (ceilGap > mat[cell]) mat[cell] = ceilGap;
                }
                arcCount = (dCount + 2 * (n - 1)) * 2;
                arcs = new Arc[arcCount];
                int arcPos = 0;
                for (int from = 0; from < n; from++)
                {
                    int rowBase = from * n;
                    for (int to = 0; to < n; to++)
                    {
                        double ceilGap = mat[rowBase + to];
                        if (ceilGap == double.NegativeInfinity) continue;
                        int a = arcPos;
                        arcs[arcPos++] = new Arc { From = from, To = to, Cost = -ceilGap, Capacity = infinite, Unbounded = true, Reverse = a + 1 };
                        arcs[arcPos++] = new Arc { From = to, To = from, Cost = ceilGap, Capacity = 0, Unbounded = false, Reverse = a };
                    }
                }
                for (int i = 1; i < n; i++)
                {
                    int a0 = arcPos;
                    arcs[arcPos++] = new Arc { From = 0, To = i, Cost = 0, Capacity = 1, Unbounded = false, Reverse = a0 + 1 };
                    arcs[arcPos++] = new Arc { From = i, To = 0, Cost = 0, Capacity = 0, Unbounded = false, Reverse = a0 };
                    int a1 = arcPos;
                    arcs[arcPos++] = new Arc { From = i, To = 0, Cost = 0, Capacity = 1, Unbounded = false, Reverse = a1 + 1 };
                    arcs[arcPos++] = new Arc { From = 0, To = i, Cost = 0, Capacity = 0, Unbounded = false, Reverse = a1 };
                }
            }
            else
            {
                var bestBound = new Dictionary<long, double>();
                foreach (var b in bounds)
                {
                    int from = index[b.From], to = index[b.To];
                    double ceilGap = Math.Ceiling(b.Gap);
                    if (from == to)
                    {
                        if (ceilGap > 0) return null;
                        continue;
                    }
                    long key = ((long)from << 32) | (uint)to;
                    if (!bestBound.TryGetValue(key, out double cur) || ceilGap > cur)
                        bestBound[key] = ceilGap;
                }
                var dedup = new (int From, int To, double CeilGap)[bestBound.Count];
                int dCount = 0;
                foreach (var p in bestBound)
                    dedup[dCount++] = ((int)(p.Key >> 32), (int)(uint)p.Key, p.Value);
                Array.Sort(dedup, (a, b) =>
                {
                    int c = a.From.CompareTo(b.From);
                    return c != 0 ? c : a.To.CompareTo(b.To);
                });

                arcCount = (dCount + 2 * (n - 1)) * 2;
                arcs = new Arc[arcCount];
                int arcPos = 0;
                for (int i = 0; i < dCount; i++)
                {
                    int a = arcPos;
                    arcs[arcPos++] = new Arc { From = dedup[i].From, To = dedup[i].To, Cost = -dedup[i].CeilGap, Capacity = infinite, Unbounded = true, Reverse = a + 1 };
                    arcs[arcPos++] = new Arc { From = dedup[i].To, To = dedup[i].From, Cost = dedup[i].CeilGap, Capacity = 0, Unbounded = false, Reverse = a };
                }
                for (int i = 1; i < n; i++)
                {
                    int a0 = arcPos;
                    arcs[arcPos++] = new Arc { From = 0, To = i, Cost = 0, Capacity = 1, Unbounded = false, Reverse = a0 + 1 };
                    arcs[arcPos++] = new Arc { From = i, To = 0, Cost = 0, Capacity = 0, Unbounded = false, Reverse = a0 };
                    int a1 = arcPos;
                    arcs[arcPos++] = new Arc { From = i, To = 0, Cost = 0, Capacity = 1, Unbounded = false, Reverse = a1 + 1 };
                    arcs[arcPos++] = new Arc { From = 0, To = i, Cost = 0, Capacity = 0, Unbounded = false, Reverse = a1 };
                }
            }

            var distance = new double[n];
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
