using System;
using System.Drawing;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using HopperFormat;
using HopperFormat.Layout;

internal static class GroupHostTests
{
    private static int failures;
    private static void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }
    private static void Check(string name, Action test)
    { try { test(); Console.WriteLine("PASS " + name); } catch (Exception e) { failures++; Console.WriteLine("FAIL " + name + ": " + e.Message); } }
    internal static int Run()
    {
        Check("Group apply composes pivots once, records Format groups and refreshes every ancestor including labels", () => {
            var f = new Fixture(); var capture = SelectionSnapshot.Capture(f.Document, new Options()); var r = HierarchySolver.Solve(capture.Hierarchy);
            Assert(r.Success && !r.Unstable && r.Moves.Count > 0, r.Diagnostic);
            var before = capture.Objects.ToDictionary(p => p.Key, p => p.Value.Attributes.Pivot);
            f.Document.UndoUtil.OnRecord = () => Assert(new[] { f.Outer, f.Inner, f.Label }.All(g => g.CacheExpirations == 1), "record preceded cache refresh");
            Assert(FormatApplier.Apply(f.Document, r.Moves, capture.Objects, out var status, capture.ContainsGroups), status);
            var record = f.Document.UndoUtil.Records.Single();
            Assert(record.Name == "Format groups" && f.Document.UndoUtil.Creates == 1 && record.Before.Count == r.Moves.Count
                && record.Before.All(p => p.Value == before[p.Key.InstanceGuid]), "undo snapshot incomplete or written too late");
            Assert(r.Moves.All(m => capture.Objects[m.Id].Attributes.Pivot == new PointF((float)m.Pivot.X, (float)m.Pivot.Y)), "pivot not composed");
            var next = SelectionSnapshot.Capture(f.Document, new Options()); var again = HierarchySolver.Solve(next.Hierarchy);
            Assert(again.Success && !again.Unstable && again.Moves.Count == 0, "remeasured hierarchy is not fixed: " + again.Diagnostic);
            foreach (var g in new[] { f.Outer, f.Inner, f.Label }) {
                var predicted = r.GroupBoxes[g.InstanceGuid]; var measured = g.Attributes.Bounds;
                Assert(Math.Abs(predicted.X - measured.X) < .01 && Math.Abs(predicted.Y - measured.Y) < .01
                    && Math.Abs(predicted.Width - measured.Width) < .01 && Math.Abs(predicted.Height - measured.Height) < .01, "predicted group bounds differ from host");
            }
            Assert(f.Unrelated.Attributes == null, "unselected object was measured or moved");
        });
        Check("Format-all apply creates one named record before writes, refreshes nested labels and rolls back mismatches", () => {
            var f = new Fixture(); f.Document.SelectedObjects();
            var c = FormatAllCapture.Capture(f.Document, new Options()); var r = FormatAllSolver.Solve(c.Snapshot);
            Assert(r.Layout.Success && r.Layout.Moves.Count > 0, r.Layout.Diagnostic);
            c.IncludeSatellites(r.Layout);
            var originals = c.Objects.ToDictionary(p => p.Key,p => p.Value.Attributes.Pivot);
            Assert(FormatApplier.Apply(f.Document,r.Layout.Moves,c.Objects,out var status,true,true),status);
            var record = f.Document.UndoUtil.Records.Single();
            Assert(record.Name == "Format all groups" && f.Document.UndoUtil.Creates == 1
                && record.Before.All(p => p.Value == originals[p.Key.InstanceGuid])
                && record.Before.ContainsKey(f.Loose) && !record.Before.ContainsKey(f.Unrelated)
                && new[] { f.Outer,f.Inner,f.Label }.All(g => g.CacheExpirations == 1), "record/cache contract");
            var next = FormatAllCapture.Capture(f.Document,new Options()); var again = FormatAllSolver.Solve(next.Snapshot);
            Assert(again.Layout.Success && again.Layout.Moves.Count == 0 && !again.Layout.Unstable, "format all not fixed after host remeasurement");
            var fail = new Fixture(); fail.Document.SelectedObjects();
            c = FormatAllCapture.Capture(fail.Document,new Options()); r = FormatAllSolver.Solve(c.Snapshot);
            c.IncludeSatellites(r.Layout);
            originals = c.Objects.ToDictionary(p => p.Key,p => p.Value.Attributes.Pivot);
            var last = r.Layout.Moves.Last(); var old = originals[last.Id];
            c.Objects[last.Id].Attributes.TransformPivot = p => p == old ? p : new PointF(p.X + 2,p.Y);
            Assert(!FormatApplier.Apply(fail.Document,r.Layout.Moves,c.Objects,out status,true,true)
                && status.Contains("pivot mismatch") && fail.Document.UndoUtil.Records.Count == 0
                && c.Objects.All(p => p.Value.Attributes.Pivot == originals[p.Key]), "format-all rollback failed");
        });
        Check("Blob child bulging past its parent box measures like Grasshopper and predicts host bounds", () => {
            var d = new GH_Document();
            var a = new TestComponent(0, 1) { NickName = "A", InitialPivot = new PointF(80, 200) };
            var b = new TestComponent(1, 1) { NickName = "B", InitialPivot = new PointF(260, 230) };
            var c = new TestComponent(1, 0) { NickName = "C", InitialPivot = new PointF(500, 120) };
            var blob = new GH_Group { NickName = "Blob", Border = GH_GroupBorder.Blob, PadLeft = 14, PadTop = 60, PadRight = 14, PadBottom = 45 };
            var parent = new GH_Group { NickName = "Parent", PadLeft = 10, PadTop = 10, PadRight = 10, PadBottom = 10 };
            blob.ObjectIDs.AddRange(new[] { a.InstanceGuid, b.InstanceGuid });
            parent.ObjectIDs.AddRange(new[] { blob.InstanceGuid, c.InstanceGuid });
            TestParam.Connect(a.Params.Output[0], b.Params.Input[0]); TestParam.Connect(b.Params.Output[0], c.Params.Input[0]);
            d.Objects.AddRange(new IGH_DocumentObject[] { a, b, c, blob, parent });
            d.Selection.Add(parent);
            var capture = SelectionSnapshot.Capture(d, new Options());
            Assert(capture.Diagnostic == null, "capture refused: " + capture.Diagnostic);
            var p = capture.Hierarchy.Groups.Single().Padding;
            Assert(new[] { p.Left, p.Top, p.Right, p.Bottom }.All(v => Math.Abs(v - 10) < .01), "parent padding not measured against blob content");
            var r = HierarchySolver.Solve(capture.Hierarchy);
            Assert(r.Success && !r.Unstable, r.Diagnostic);
            Assert(FormatApplier.Apply(d, r.Moves, capture.Objects, out var status, capture.ContainsGroups), status);
            // Recapturing lays the groups out again, as Grasshopper does on redraw.
            var again = HierarchySolver.Solve(SelectionSnapshot.Capture(d, new Options()).Hierarchy);
            Assert(again.Success && !again.Unstable && again.Moves.Count == 0, "remeasured blob hierarchy is not fixed: " + again.Diagnostic);
            foreach (var g in new[] { parent, blob }) {
                var predicted = r.GroupBoxes[g.InstanceGuid]; var measured = g.Attributes.Bounds;
                Assert(Math.Abs(predicted.X - measured.X) < .01 && Math.Abs(predicted.Y - measured.Y) < .01
                    && Math.Abs(predicted.Width - measured.Width) < .01 && Math.Abs(predicted.Height - measured.Height) < .01,
                    $"{g.NickName} predicted bounds {predicted.X},{predicted.Y} {predicted.Width}x{predicted.Height} differ from host {measured}");
            }
        });
        return failures;
    }
    private sealed class Fixture
    {
        internal readonly GH_Document Document = new GH_Document();
        internal readonly TestComponent A = new TestComponent(0, 1) { NickName = "A", InitialPivot = new PointF(80, 250) };
        internal readonly TestComponent B = new TestComponent(1, 1) { NickName = "B", InitialPivot = new PointF(300, 50) };
        internal readonly TestComponent C = new TestComponent(1, 1) { NickName = "C", InitialPivot = new PointF(200, 200) };
        internal readonly TestComponent Loose = new TestComponent(1, 0) { NickName = "Loose", InitialPivot = new PointF(20, 500) };
        internal readonly TestObject Notes = new TestObject { NickName = "Notes", InitialPivot = new PointF(0, 0) };
        internal readonly TestObject Unrelated = new TestObject { NickName = "Untouched" };
        internal readonly GH_Group Label = new GH_Group { NickName = "B label" };
        internal readonly GH_Group Inner = new GH_Group { NickName = "Inner" };
        internal readonly GH_Group Outer = new GH_Group { NickName = "Outer", PadLeft = 13, PadTop = 27, PadRight = 19, PadBottom = 11 };
        internal Fixture()
        {
            Label.ObjectIDs.Add(B.InstanceGuid); Inner.ObjectIDs.AddRange(new[] { Label.InstanceGuid, B.InstanceGuid, C.InstanceGuid });
            Outer.ObjectIDs.AddRange(new[] { A.InstanceGuid, Inner.InstanceGuid, B.InstanceGuid, Notes.InstanceGuid });
            TestParam.Connect(A.Params.Output[0], B.Params.Input[0]); TestParam.Connect(B.Params.Output[0], C.Params.Input[0]); TestParam.Connect(C.Params.Output[0], Loose.Params.Input[0]);
            Document.Objects.AddRange(new IGH_DocumentObject[] { A, B, C, Loose, Notes, Label, Inner, Outer, Unrelated });
            // Explicit descendants are covered by the selected ancestor.
            Document.Selection.AddRange(new IGH_DocumentObject[] { Outer, Inner, B, Loose });
        }
    }
}
