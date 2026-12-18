using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace HopperFormat.Layout
{
    // Independent horizontal plans shared by compaction and reconstruction.
    // Every island measures movement from its own current emitted left edge.
    internal static class ColumnWindows
    {
        // Limit temporary solver storage independently of the host's heap.
        private const long MaxWorkspaceBytes = 256L * 1024 * 1024;
        internal const double MaxStretch = 150;
        internal const double MinClearance = 20;
        private const double Scale = 1048576; // exact binary subunits, never emitted as pivots
        private const double InvScale = 1.0 / Scale; // exact IEEE-754 power of two
        private const long Cap = (long)(MaxStretch * Scale);

        internal static bool HasOutsideX(Graph graph, List<Node> island)
        {
            var outside = graph.OutsideXNodes;
            if (outside == null) return false;
            for (int i = 0; i < island.Count; i++)
                if (outside.Contains(island[i].Id)) return true;
            return false;
        }

        // Only emitted node tops define the old edge. Do not add widths,
        // alignment edges, group padding or raw (unrounded) column positions.
        internal static double OldLeft(List<Node> island)
        {
            double min = island[0].CurrentTop.X;
            for (int i = 1; i < island.Count; i++)
            {
                double x = island[i].CurrentTop.X;
                if (x < min) min = x;
            }
            return min;
        }

        internal sealed class Geometry
        {
            internal Node[][] Columns;
            internal double[] Packed, Left;
            internal Dictionary<Guid, double> Indent;
            internal List<Bound>[] Bounds;
        }

        internal static Geometry Place(Graph graph, Node[][] columns, double anchorX, bool unconnected = false)
        {
            var g = Build(graph, columns, anchorX, unconnected, includeBounds: false);
            if (graph.WindowTops != null)
                for (int c = 0; c < columns.Length; c++)
                    if (columns[c].Length > 0 && graph.WindowTops.TryGetValue(columns[c][0].Id, out double top))
                        g.Left[c] = top - g.Indent[columns[c][0].Id];
            return g;
        }

        internal static void Prepare(Graph graph, List<List<Node>> islands, Dictionary<Guid, int> ranks, double anchorX)
        {
            graph.WindowTops = null;
            if (!graph.HasOutsideX || graph.Nodes.Length == 0) return;
            if (graph.Edges.Length == 0)
                PrepareIsland(graph, Build(graph, new[] { graph.Nodes }, anchorX, true, includeBounds: true), anchorX);
            else
                for (int idx = 0; idx < islands.Count; idx++)
                {
                    var island = islands[idx];
                    if (!HasOutsideX(graph, island)) continue;
                    double left = OldLeft(island);
                    int maxRank = 0;
                    for (int i = 0; i < island.Count; i++)
                    {
                        int r = ranks[island[i].Id];
                        if (r > maxRank) maxRank = r;
                    }
                    int colCount = maxRank + 1;
                    var counts = new int[colCount];
                    for (int i = 0; i < island.Count; i++) counts[ranks[island[i].Id]]++;
                    var columns = new Node[colCount][];
                    for (int c = 0; c < colCount; c++) columns[c] = new Node[counts[c]];
                    Array.Clear(counts, 0, colCount);
                    for (int i = 0; i < island.Count; i++)
                    {
                        var n = island[i];
                        int r = ranks[n.Id];
                        columns[r][counts[r]++] = n;
                    }
                    PrepareIsland(graph, Build(graph, columns, left, false, includeBounds: true), left);
                }
        }

        internal sealed class WindowLimitException : Exception { }

        // Bound the large pooled buffers for one island. Charge power-of-two
        // buckets and check before narrowing a length or multiplying by its cost.
        private static int Reserve(long length, long bytesPerEntry, ref long available)
        {
            if (length > available / bytesPerEntry) throw new WindowLimitException();
            long bucket = BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, length));
            available -= bucket * bytesPerEntry;
            if (available < 0) throw new WindowLimitException();
            return (int)length;
        }

        // With no return-wire tie-breaker, a common feasible shift achieves
        // zero violations and zero stretch. The emitted edge is monotone, so if
        // the feasible edges lie to one side of the anchor, the nearest wins.
        private static bool TryRigidShift(Geometry g, double anchorX, out long shift)
        {
            shift = 0;
            long lower = long.MinValue, upper = long.MaxValue;
            foreach (var bounds in g.Bounds)
                foreach (var b in bounds)
                {
                    if (!b.Forward) return false;
                    if (b.Lower) lower = Math.Max(lower, b.Tick);
                    else upper = Math.Min(upper, b.Tick);
                    if (lower > upper) return false;
                }

            if (lower != long.MinValue && Envelope(g, lower) >= anchorX) shift = lower;
            else if (upper != long.MaxValue && Envelope(g, upper) <= anchorX) shift = upper;
            else return false;

            double edge = Envelope(g, shift);
            long packed = (long)Math.Round(edge * Scale);
            if (packed >= lower && packed <= upper && Envelope(g, packed) == edge)
                shift = packed;
            else if (shift > lower)
            {
                // Prefer the smallest shift emitting this edge. Translating by
                // one pixel moves every rounded pivot by exactly one pixel.
                long lo = Math.Max(lower, Math.Max(shift, long.MinValue + (long)Scale) - (long)Scale);
                while (lo < shift)
                {
                    long mid = lo + (shift - lo) / 2;
                    if (Envelope(g, mid) < edge) lo = mid + 1;
                    else shift = mid;
                }
            }
            return true;
        }

        private static void SetTops(Graph graph, Geometry g, long[] path)
        {
            graph.WindowTops ??= new Dictionary<Guid, double>();
            for (int c = 0; c < g.Columns.Length; c++)
            {
                double baseX = g.Packed[c] + path[c] * InvScale;
                foreach (var node in g.Columns[c])
                    graph.WindowTops.Add(node.Id, baseX + g.Indent[node.Id]);
            }
        }

        private static void PrepareIsland(Graph graph, Geometry g, double anchorX)
        {
            int count = g.Columns.Length;
            // Return wires cannot justify movement or stretch. Preserve the usual
            // packed rounding family whenever it violates neither protection tier.
            bool allOk = true;
            for (int c = 0; c < count && allOk; c++)
            {
                var bs = g.Bounds[c];
                double leftC = g.Left[c];
                for (int i = 0; i < bs.Count; i++)
                {
                    var b = bs[i];
                    if (!b.Forward) continue;
                    double grip = LayoutSolver.Round(leftC + g.Indent[b.Node.Id] + b.Node.PivotOffset.X) - b.Node.PivotOffset.X + b.Grip;
                    bool ok = b.Clearance ? (b.Lower ? grip - b.Outside : b.Outside - grip) >= MinClearance
                        : b.Lower ? grip >= b.Outside : grip <= b.Outside;
                    if (!ok) { allOk = false; break; }
                }
            }
            if (allOk) return;

            if (TryRigidShift(g, anchorX, out long shift))
            {
                var path = new long[count];
                Array.Fill(path, shift);
                SetTops(graph, g, path);
                return;
            }

            long available = MaxWorkspaceBytes;
            long seedCount = 2;
            int boundedColumns = 0;
            foreach (var bounds in g.Bounds)
            {
                if (bounds.Count == 0) continue;
                boundedColumns++;
                seedCount += bounds.Count * (2L * count + 3);
                if (seedCount > available / sizeof(long)) throw new WindowLimitException();
            }
            // Include temporary scaled copies of the seed and candidate ticks.
            int seedCap = Reserve(seedCount, sizeof(long) + sizeof(double), ref available);
            var seedArr = ArrayPool<long>.Shared.Rent(seedCap);
            long[] candArr = null;
            long[] values = null;
            DpState[] bufA = null, bufB = null;
            int[] q0 = null, q1 = null;
            double[][] envelopes = null;
            int[][] createdPen = null, lostPen = null, remPen = null, nextIdx = null;
            try
            {
                int seedLen = 0;
                seedArr[seedLen++] = (long)Math.Floor(anchorX * Scale);
                seedArr[seedLen++] = (long)Math.Ceiling(anchorX * Scale);
                for (int c = 0; c < count; c++)
                {
                    var bs = g.Bounds[c];
                    for (int i = 0; i < bs.Count; i++)
                    {
                        long tick = bs[i].Tick;
                        for (int k = -count - 1; k <= count + 1; k++)
                            seedArr[seedLen++] = tick + k * Cap;
                    }
                }
                Array.Sort(seedArr, 0, seedLen);
                int uniqueSeeds = 0;
                for (int i = 0; i < seedLen; i++)
                    if (i == 0 || seedArr[i] != seedArr[i - 1])
                        seedArr[uniqueSeeds++] = seedArr[i];

                // Include emitted pivot events as well as tight bound/gap events.
                // Exact binary-subunit offsets depend only on their fractional part.
                var uniqueOffsets = new HashSet<double>();
                for (int c = 0; c < count; c++)
                {
                    var col = g.Columns[c];
                    double packedC = g.Packed[c];
                    for (int i = 0; i < col.Length; i++)
                    {
                        var n = col[i];
                        double offset = packedC + g.Indent[n.Id] + n.PivotOffset.X;
                        if (Math.Abs(offset) < 1e9 && Math.Floor(offset * Scale) == offset * Scale)
                            offset -= Math.Floor(offset);
                        uniqueOffsets.Add(offset);
                    }
                }
                int candCap = Reserve(uniqueSeeds * (1L + 3L * uniqueOffsets.Count),
                    sizeof(long) + sizeof(double), ref available);
                candArr = ArrayPool<long>.Shared.Rent(candCap);
                Array.Copy(seedArr, 0, candArr, 0, uniqueSeeds);
                int candLen = uniqueSeeds;
                var seedScaled = ArrayPool<double>.Shared.Rent(uniqueSeeds);
                try
                {
                    for (int s = 0; s < uniqueSeeds; s++) seedScaled[s] = seedArr[s] * InvScale;
                    foreach (double offset in uniqueOffsets)
                    {
                        double prevPivot = double.NaN;
                        for (int s = 0; s < uniqueSeeds; s++)
                        {
                            double pivot = Math.Floor(seedScaled[s] + offset);
                            if (pivot == prevPivot) continue;
                            prevPivot = pivot;
                            candArr[candLen++] = (long)Math.Ceiling((pivot - 1 - .5 - offset) * Scale);
                            candArr[candLen++] = (long)Math.Ceiling((pivot - .5 - offset) * Scale);
                            candArr[candLen++] = (long)Math.Ceiling((pivot + 1 - .5 - offset) * Scale);
                        }
                    }
                }
                finally { ArrayPool<double>.Shared.Return(seedScaled); }
                Array.Sort(candArr, 0, candLen);
                int nVals = 0;
                for (int i = 0; i < candLen; i++)
                    if (i == 0 || candArr[i] != candArr[i - 1])
                        candArr[nVals++] = candArr[i];
                values = candArr;

                // Two double-width state buffers and two queues, plus an envelope
                // and two backpointers per column and penalties on bounded columns.
                long bytesPerValue = 4 * Unsafe.SizeOf<DpState>() + 2 * sizeof(int)
                    + (long)count * (sizeof(double) + 2 * sizeof(int)) + 3L * boundedColumns * sizeof(int);
                Reserve(nVals, bytesPerValue, ref available);

                // Precompute per-(column, candidate) envelopes and bound violation counts once.
                envelopes = new double[count][];
                createdPen = new int[count][];
                lostPen = new int[count][];
                remPen = new int[count][];
                var valsScaled = ArrayPool<double>.Shared.Rent(nVals);
                try
                {
                    for (int k = 0; k < nVals; k++) valsScaled[k] = values[k] * InvScale;
                    for (int c = 0; c < count; c++)
                    {
                        var env = ArrayPool<double>.Shared.Rent(nVals);
                        envelopes[c] = env;
                        var col = g.Columns[c];
                        if (col.Length == 0)
                        {
                            Array.Fill(env, double.PositiveInfinity, 0, nVals);
                        }
                        else
                        {
                            double packedC = g.Packed[c];
                            var indents = new double[col.Length];
                            var pivots = new double[col.Length];
                            for (int i = 0; i < col.Length; i++)
                            {
                                indents[i] = g.Indent[col[i].Id];
                                pivots[i] = col[i].PivotOffset.X;
                            }
                            for (int k = 0; k < nVals; k++)
                            {
                                double baseX = packedC + valsScaled[k];
                                double min = double.PositiveInfinity;
                                for (int i = 0; i < col.Length; i++)
                                {
                                    double e = LayoutSolver.Round(baseX + indents[i] + pivots[i]) - pivots[i];
                                    if (e < min) min = e;
                                }
                                env[k] = min;
                            }
                        }

                        var bs = g.Bounds[c];
                        if (bs.Count > 0)
                        {
                            var cr = ArrayPool<int>.Shared.Rent(nVals);
                            var lo = ArrayPool<int>.Shared.Rent(nVals);
                            var rm = ArrayPool<int>.Shared.Rent(nVals);
                            Array.Clear(cr, 0, nVals);
                            Array.Clear(lo, 0, nVals);
                            Array.Clear(rm, 0, nVals);
                            createdPen[c] = cr;
                            lostPen[c] = lo;
                            remPen[c] = rm;
                            for (int i = 0; i < bs.Count; i++)
                            {
                                var b = bs[i];
                                var targetArr = b.Clearance ? lo : b.Forward ? cr : rm;
                                if (b.Lower)
                                {
                                    int idx = LowerBound(values, nVals, b.Tick);
                                    if (idx > 0)
                                    {
                                        targetArr[0]++;
                                        if (idx < nVals) targetArr[idx]--;
                                    }
                                }
                                else
                                {
                                    int idx = UpperBound(values, nVals, b.Tick);
                                    if (idx < nVals) targetArr[idx]++;
                                }
                            }
                            for (int k = 1; k < nVals; k++)
                            {
                                cr[k] += cr[k - 1];
                                lo[k] += lo[k - 1];
                                rm[k] += rm[k - 1];
                            }
                        }
                    }
                }
                finally { ArrayPool<double>.Shared.Return(valsScaled); }

                int twoN = 2 * nVals;
                bufA = ArrayPool<DpState>.Shared.Rent(twoN);
                bufB = ArrayPool<DpState>.Shared.Rent(twoN);
                Array.Clear(bufA, 0, twoN);
                Array.Clear(bufB, 0, twoN);
                q0 = ArrayPool<int>.Shared.Rent(nVals);
                q1 = ArrayPool<int>.Shared.Rent(nVals);
                nextIdx = new int[count][];
                for (int c = 0; c < count; c++) nextIdx[c] = ArrayPool<int>.Shared.Rent(twoN);
                int stampGen = 0;

                var col0 = SolveDp<MaxEnvPref>(bufA, bufB, nextIdx, q0, q1, count, values, nVals, envelopes, createdPen, lostPen, remPen,
                    anchorX, double.NegativeInfinity, ref stampGen, out int col0Stamp);
                int optIdx = BestDpIndex<MaxEnvPref>(col0, col0Stamp, nextIdx, values, nVals, count);
                var optimum = optIdx >= 0 ? col0[optIdx] : default;
                double below = double.NegativeInfinity;
                if (optIdx >= 0)
                {
                    // Flag 1 (Low == true) occupies [nVals .. 2*nVals - 1].
                    for (int i = nVals; i < twoN; i++)
                    {
                        ref readonly var s = ref col0[i];
                        if (s.Stamp == col0Stamp && PrimaryDp(in s, in optimum, false) == 0 && s.Envelope > below)
                            below = s.Envelope;
                    }
                }

                double above = double.PositiveInfinity;
                // Skip the upper-side solve when below already hits anchorX or no
                // primary-optimal envelope can reach anchorX.
                if (optIdx >= 0 && below != anchorX && optimum.Envelope >= anchorX)
                {
                    col0 = SolveDp<MinEnvPref>(bufA, bufB, nextIdx, q0, q1, count, values, nVals, envelopes, createdPen, lostPen, remPen,
                        anchorX, anchorX, ref stampGen, out col0Stamp);
                    int upperIdx = BestDpIndex<MinEnvPref>(col0, col0Stamp, nextIdx, values, nVals, count);
                    if (upperIdx >= 0 && PrimaryDp(in col0[upperIdx], in optimum, false) == 0)
                        above = col0[upperIdx].Envelope;
                }
                double target = anchorX - below <= above - anchorX ? below : above;
                if (!Graph.Finite(target)) throw new InvalidOperationException("No column-window envelope candidate.");

                (long[] Path, int Remaining) At(double edge)
                {
                    var res = SolveDp<RemPref>(bufA, bufB, nextIdx, q0, q1, count, values, nVals, envelopes, createdPen, lostPen, remPen,
                        edge, edge, ref stampGen, out int resStamp);
                    int best = -1;
                    // With floor == anchor == edge, states achieving Envelope == edge
                    // always have Low == true and reside in [nVals .. 2*nVals - 1].
                    for (int i = nVals; i < twoN; i++)
                    {
                        ref readonly var s = ref res[i];
                        if (s.Stamp != resStamp || s.Envelope != edge || PrimaryDp(in s, in optimum, false) != 0) continue;
                        if (best < 0 || CompareDp<RemPref>(nextIdx, values, nVals, 0, count, in s, in res[best], false) < 0)
                            best = i;
                    }
                    if (best < 0) throw new InvalidOperationException("No path for the chosen column-window edge.");
                    return (Materialize(nextIdx, values, nVals, count, best), res[best].Remaining);
                }

                bool tiedSides = below != above && anchorX - below == above - anchorX;
                // Keep the legacy packed phase when all five objectives agree.
                // When sides are not tied and packed is in values with 0 remaining
                // violations, it already matches the optimum without a third DP pass.
                var packed = PackedCost(g, target);
                bool MatchesPacked(int remaining) => PrimaryDp(in packed, in optimum, false) == 0 &&
                    packed.Envelope == target && packed.Remaining == remaining;
                long[] path;
                if (!tiedSides && MatchesPacked(0) && Array.BinarySearch(values, 0, nVals, packed.Value) >= 0)
                {
                    path = new long[count];
                    Array.Fill(path, packed.Value);
                }
                else
                {
                    var chosen = At(target);
                    if (tiedSides)
                    {
                        var other = At(above);
                        if (other.Remaining < chosen.Remaining || (other.Remaining == chosen.Remaining &&
                            other.Path.AsSpan().SequenceCompareTo(chosen.Path) < 0))
                        {
                            target = above;
                            chosen = other;
                            packed = PackedCost(g, target);
                        }
                    }
                    path = chosen.Path;
                    if (MatchesPacked(chosen.Remaining)) Array.Fill(path, packed.Value);
                }
                SetTops(graph, g, path);
            }
            finally
            {
                ArrayPool<long>.Shared.Return(seedArr);
                if (candArr != null) ArrayPool<long>.Shared.Return(candArr);
                if (bufA != null) ArrayPool<DpState>.Shared.Return(bufA);
                if (bufB != null) ArrayPool<DpState>.Shared.Return(bufB);
                if (q0 != null) ArrayPool<int>.Shared.Return(q0);
                if (q1 != null) ArrayPool<int>.Shared.Return(q1);
                if (envelopes != null)
                    for (int c = 0; c < count; c++)
                        if (envelopes[c] != null) ArrayPool<double>.Shared.Return(envelopes[c]);
                if (createdPen != null)
                    for (int c = 0; c < count; c++)
                        if (createdPen[c] != null) ArrayPool<int>.Shared.Return(createdPen[c]);
                if (lostPen != null)
                    for (int c = 0; c < count; c++)
                        if (lostPen[c] != null) ArrayPool<int>.Shared.Return(lostPen[c]);
                if (remPen != null)
                    for (int c = 0; c < count; c++)
                        if (remPen[c] != null) ArrayPool<int>.Shared.Return(remPen[c]);
                if (nextIdx != null)
                    for (int c = 0; c < count; c++)
                        if (nextIdx[c] != null) ArrayPool<int>.Shared.Return(nextIdx[c]);
            }
        }

        private static int LowerBound(long[] values, int len, long tick)
        {
            int lo = 0, hi = len;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (values[mid] < tick) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        private static int UpperBound(long[] values, int len, long tick)
        {
            int lo = 0, hi = len;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (values[mid] <= tick) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        private static Geometry Build(Graph graph, Node[][] columns, double anchorX, bool unconnected, bool includeBounds)
        {
            int colCount = columns.Length;
            int totalNodes = 0;
            for (int c = 0; c < colCount; c++) totalNodes += columns[c].Length;
            var indent = new Dictionary<Guid, double>(totalNodes);
            var g = new Geometry
            {
                Columns = columns,
                Packed = new double[colCount],
                Left = new double[colCount],
                Indent = indent,
                Bounds = includeBounds ? new List<Bound>[colCount] : null
            };
            Dictionary<Guid, int> columnOf = includeBounds ? new Dictionary<Guid, int>(totalNodes) : null;
            if (includeBounds)
                for (int c = 0; c < colCount; c++) g.Bounds[c] = new List<Bound>();

            for (int c = 0; c < colCount; c++)
            {
                var col = columns[c];
                bool leftAligned = unconnected;
                if (!leftAligned)
                {
                    leftAligned = true;
                    for (int i = 0; i < col.Length; i++)
                        if (!Placement.PureGroup(col[i])) { leftAligned = false; break; }
                }
                double edge = 0;
                for (int i = 0; i < col.Length; i++)
                {
                    double e = Placement.AlignEdge(col[i]);
                    if (e > edge) edge = e;
                }
                for (int i = 0; i < col.Length; i++)
                {
                    var n = col[i];
                    indent.Add(n.Id, leftAligned ? 0 : edge - Placement.AlignEdge(n));
                    columnOf?.Add(n.Id, c);
                }
            }
            for (int c = 0; c + 1 < colCount; c++)
            {
                // Align on raw edges above, then separate the full clearance
                // envelopes on both sides of the inter-column gap.
                var colA = columns[c];
                var colB = columns[c + 1];
                double width = colA.Length == 0 ? 0 : double.NegativeInfinity;
                bool groupGap = false;
                for (int i = 0; i < colA.Length; i++)
                {
                    var n = colA[i];
                    double w = indent[n.Id] + n.Width + n.Reserve.Right;
                    if (w > width) width = w;
                    if (!groupGap && Placement.GroupGaps(n)) groupGap = true;
                }
                double nextLeft = colB.Length == 0 ? 0 : double.PositiveInfinity;
                for (int i = 0; i < colB.Length; i++)
                {
                    var n = colB[i];
                    double l = indent[n.Id] - n.Reserve.Left;
                    if (l < nextLeft) nextLeft = l;
                    if (!groupGap && Placement.GroupGaps(n)) groupGap = true;
                }
                g.Packed[c + 1] = g.Packed[c] + width - nextLeft +
                    (groupGap ? graph.Options.GroupGapX : graph.Options.GapX);
            }
            for (int c = 0; c < colCount; c++) g.Left[c] = anchorX + g.Packed[c];
            if (!includeBounds) return g;

            void Add(Guid id, double grip, double outside, bool lower)
            {
                if (!columnOf.TryGetValue(id, out int c)) return;
                var n = graph.ById[id];
                double offset = g.Packed[c] + indent[id] + n.PivotOffset.X;
                // The actual grip is Round(shift + offset) - pivotOffset + grip.
                // Use the same strict backward predicate on input and output.
                void AddBound(bool clearance)
                {
                    double margin = clearance ? MinClearance : 0;
                    double target = outside + (lower ? margin : -margin) + n.PivotOffset.X - grip;
                    double pivot = lower ? Math.Ceiling(target) : Math.Floor(target);
                    bool Forward(double p)
                    {
                        double actual = p - n.PivotOffset.X + grip;
                        return clearance ? (lower ? actual - outside : outside - actual) >= MinClearance
                            : lower ? actual >= outside : actual <= outside;
                    }
                    // Recheck the actual arithmetic: algebraic cancellation near an
                    // integral pivot must not classify an equal grip differently.
                    if (lower)
                    {
                        while (!Forward(pivot) && pivot + 1 > pivot) pivot++;
                        while (pivot - 1 < pivot && Forward(pivot - 1)) pivot--;
                    }
                    else
                    {
                        while (!Forward(pivot) && pivot - 1 < pivot) pivot--;
                        while (pivot + 1 > pivot && Forward(pivot + 1)) pivot++;
                    }
                    double threshold = pivot + (lower ? -.5 : .5) - offset;
                    long tick = lower ? (long)Math.Ceiling(threshold * Scale) : (long)Math.Ceiling(threshold * Scale) - 1;
                    g.Bounds[c].Add(new Bound { Tick = tick, Lower = lower, Node = n, Grip = grip, Outside = outside,
                        Clearance = clearance,
                        Forward = clearance || (lower ? n.CurrentTop.X + grip >= outside : n.CurrentTop.X + grip <= outside) });
                }
                AddBound(false);
                double oldGrip = n.CurrentTop.X + grip;
                if ((lower ? oldGrip - outside : outside - oldGrip) >= MinClearance) AddBound(true);
            }
            var inbound = graph.Snapshot.Inbound;
            for (int i = 0; i < inbound.Count; i++)
            {
                var e = inbound[i];
                if (Graph.Finite(e.SourceGripX))
                    Add(e.Node, graph.ById[e.Node].Inputs[e.Port].X, e.SourceGripX.Value, true);
            }
            var outbound = graph.Snapshot.Outbound;
            for (int i = 0; i < outbound.Count; i++)
            {
                var e = outbound[i];
                if (Graph.Finite(e.TargetGripX))
                    Add(e.Node, graph.ById[e.Node].Outputs[e.Port].X, e.TargetGripX.Value, false);
            }
            return g;
        }

        private interface IDpPref { int CompareEnvelope(double a, double b); }
        private readonly struct MaxEnvPref : IDpPref
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int CompareEnvelope(double a, double b) => b.CompareTo(a);
        }
        private readonly struct MinEnvPref : IDpPref
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int CompareEnvelope(double a, double b) => a.CompareTo(b);
        }
        private readonly struct RemPref : IDpPref
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int CompareEnvelope(double a, double b) => 0;
        }

        // Reverse dynamic programming. Each window is [x, x+150], so two monotone
        // queues find its best suffix in linear time. Low records whether any
        // emitted bound is at/below the old envelope, to find both movement sides.
        private static DpState[] SolveDp<TPref>(DpState[] bufA, DpState[] bufB, int[][] nextIdx, int[] q0, int[] q1,
            int count, long[] values, int nVals, double[][] envelopes, int[][] createdPen, int[][] lostPen, int[][] remPen,
            double anchor, double floor, ref int stampGen, out int col0Stamp)
            where TPref : struct, IDpPref
        {
            DpState[] prev = bufA;
            DpState[] cur = bufB;
            int prevStamp = 0;
            int curStamp = 0;
            for (int c = count - 1; c >= 0; c--)
            {
                curStamp = ++stampGen;
                var envC = envelopes[c];
                var crC = createdPen[c];
                var loC = lostPen[c];
                var rmC = remPen[c];
                var nextC = nextIdx[c];
                if (c + 1 == count)
                {
                    for (int k = nVals - 1; k >= 0; k--)
                    {
                        double envelope = envC[k];
                        // envC is monotonically non-decreasing in k.
                        if (envelope < floor) break;
                        bool low = envelope <= anchor;
                        int destIdx = (low ? nVals : 0) + k;
                        cur[destIdx] = new DpState
                        {
                            Created = crC != null ? crC[k] : 0,
                            LostClearance = loC != null ? loC[k] : 0,
                            Remaining = rmC != null ? rmC[k] : 0,
                            Stretch = 0,
                            Envelope = envelope,
                            Value = values[k],
                            NextIdx = -1,
                            Stamp = curStamp
                        };
                        nextC[destIdx] = -1;
                    }
                    var tmp = prev; prev = cur; cur = tmp;
                    prevStamp = curStamp;
                    continue;
                }

                int h0 = 0, t0 = 0, h1 = 0, t1 = 0;
                for (int k = nVals - 1; k >= 0; k--)
                {
                    double envelope = envC[k];
                    // envC is monotonically non-decreasing in k; no smaller k can satisfy floor.
                    if (envelope < floor) break;
                    long valK = values[k];
                    long limit = valK + Cap;
                    bool low = envelope <= anchor;
                    int crAdd = crC != null ? crC[k] : 0;
                    int loAdd = loC != null ? loC[k] : 0;
                    int rmAdd = rmC != null ? rmC[k] : 0;

                    // flag == 0
                    if (prev[k].Stamp == prevStamp)
                    {
                        while (t0 > h0 && CompareDp<TPref>(nextIdx, values, nVals, c + 1, count, in prev[k], in prev[q0[t0 - 1]], true) < 0) t0--;
                        q0[t0++] = k;
                    }
                    while (h0 < t0 && values[q0[h0]] > limit) h0++;

                    // flag == 1
                    int k1 = nVals + k;
                    if (prev[k1].Stamp == prevStamp)
                    {
                        while (t1 > h1 && CompareDp<TPref>(nextIdx, values, nVals, c + 1, count, in prev[k1], in prev[nVals + q1[t1 - 1]], true) < 0) t1--;
                        q1[t1++] = k;
                    }
                    while (h1 < t1 && values[q1[h1]] > limit) h1++;

                    if (h0 < t0)
                    {
                        int prevIdx = q0[h0];
                        ref readonly var suffix = ref prev[prevIdx];
                        var state = new DpState
                        {
                            Created = suffix.Created + crAdd,
                            LostClearance = suffix.LostClearance + loAdd,
                            Remaining = suffix.Remaining + rmAdd,
                            Stretch = suffix.Stretch + (suffix.Value - valK),
                            Envelope = envelope < suffix.Envelope ? envelope : suffix.Envelope,
                            Value = valK,
                            NextIdx = prevIdx,
                            Stamp = curStamp
                        };
                        int destIdx = (low ? nVals : 0) + k;
                        if (cur[destIdx].Stamp != curStamp || CompareDp<TPref>(nextIdx, values, nVals, c, count, in state, in cur[destIdx], false) < 0)
                        {
                            cur[destIdx] = state;
                            nextC[destIdx] = prevIdx;
                        }
                    }

                    if (h1 < t1)
                    {
                        int prevIdx = nVals + q1[h1];
                        ref readonly var suffix = ref prev[prevIdx];
                        var state = new DpState
                        {
                            Created = suffix.Created + crAdd,
                            LostClearance = suffix.LostClearance + loAdd,
                            Remaining = suffix.Remaining + rmAdd,
                            Stretch = suffix.Stretch + (suffix.Value - valK),
                            Envelope = envelope < suffix.Envelope ? envelope : suffix.Envelope,
                            Value = valK,
                            NextIdx = prevIdx,
                            Stamp = curStamp
                        };
                        int destIdx = nVals + k;
                        if (cur[destIdx].Stamp != curStamp || CompareDp<TPref>(nextIdx, values, nVals, c, count, in state, in cur[destIdx], false) < 0)
                        {
                            cur[destIdx] = state;
                            nextC[destIdx] = prevIdx;
                        }
                    }
                }
                var swap = prev; prev = cur; cur = swap;
                prevStamp = curStamp;
            }
            col0Stamp = prevStamp;
            return prev;
        }

        private static int BestDpIndex<TPref>(DpState[] col0, int col0Stamp, int[][] nextIdx, long[] values, int nVals, int count)
            where TPref : struct, IDpPref
        {
            int best = -1;
            int twoN = 2 * nVals;
            for (int i = 0; i < twoN; i++)
            {
                if (col0[i].Stamp != col0Stamp) continue;
                if (best < 0 || CompareDp<TPref>(nextIdx, values, nVals, 0, count, in col0[i], in col0[best], false) < 0)
                    best = i;
            }
            return best;
        }

        private static long[] Materialize(int[][] nextIdx, long[] values, int nVals, int count, int idx)
        {
            var path = new long[count];
            for (int c = 0; c < count; c++)
            {
                path[c] = values[idx >= nVals ? idx - nVals : idx];
                idx = nextIdx[c][idx];
            }
            return path;
        }

        private static double ColumnEnvelope(Geometry g, int c, long shift)
        {
            var col = g.Columns[c];
            double baseX = g.Packed[c] + shift / Scale;
            double min = double.PositiveInfinity;
            for (int i = 0; i < col.Length; i++)
            {
                var n = col[i];
                double e = LayoutSolver.Round(baseX + g.Indent[n.Id] + n.PivotOffset.X) - n.PivotOffset.X;
                if (e < min) min = e;
            }
            return min;
        }
        private static double Envelope(Geometry g, long shift)
        {
            double min = double.PositiveInfinity;
            for (int c = 0; c < g.Columns.Length; c++)
            {
                double e = ColumnEnvelope(g, c, shift);
                if (e < min) min = e;
            }
            return min;
        }
        private static DpState PackedCost(Geometry g, double target)
        {
            long tick = (long)Math.Round(target * Scale);
            var state = new DpState { Value = tick, Envelope = Envelope(g, tick) };
            foreach (var bounds in g.Bounds)
                foreach (var b in bounds)
                {
                    if (b.Lower ? tick >= b.Tick : tick <= b.Tick) continue;
                    if (b.Clearance) state.LostClearance++;
                    else if (b.Forward) state.Created++;
                    else state.Remaining++;
                }
            return state;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int PrimaryDp(in DpState a, in DpState b, bool transition)
        {
            int c = a.Created.CompareTo(b.Created);
            if (c == 0) c = a.LostClearance.CompareTo(b.LostClearance);
            if (c == 0) c = (a.Stretch + (transition ? a.Value : 0)).CompareTo(b.Stretch + (transition ? b.Value : 0));
            return c;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int CompareDp<TPref>(int[][] nextIdx, long[] values, int nVals, int col, int count, in DpState a, in DpState b, bool transition)
            where TPref : struct, IDpPref
        {
            int c = PrimaryDp(in a, in b, transition);
            if (c == 0) c = default(TPref).CompareEnvelope(a.Envelope, b.Envelope);
            if (c == 0) c = a.Remaining.CompareTo(b.Remaining);
            if (c == 0)
            {
                c = a.Value.CompareTo(b.Value);
                int na = a.NextIdx, nb = b.NextIdx;
                for (int step = col + 1; c == 0 && step < count && na != nb; step++)
                {
                    long va = values[na >= nVals ? na - nVals : na];
                    long vb = values[nb >= nVals ? nb - nVals : nb];
                    c = va.CompareTo(vb);
                    na = nextIdx[step][na];
                    nb = nextIdx[step][nb];
                }
            }
            return c;
        }
        internal sealed class Bound
        {
            internal long Tick;
            internal bool Lower, Forward, Clearance;
            internal Node Node;
            internal double Grip, Outside;
        }
        private struct DpState
        {
            internal int Created, LostClearance, Remaining, NextIdx, Stamp;
            internal long Stretch, Value;
            internal double Envelope;
        }
    }
}
