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
        Check("Two labels sharing a note or note-only subgroup cannot move it with different nodes", () => {
            foreach (bool nested in new[] { false, true })
            {
                var d = new GH_Document();
                var a = new TestComponent(); var b = new TestComponent { InitialPivot = new PointF(247,9) };
                var note = new TestObject { InitialPivot = new PointF(127,9), Size = new SizeF(50,20) };
                var left = new GH_Group(); var right = new GH_Group();
                d.Objects.AddRange(new IGH_DocumentObject[] { a, b, note, left, right });
                var shared = note.InstanceGuid;
                if (nested)
                {
                    var child = new GH_Group();
                    child.ObjectIDs.Add(shared);
                    d.Objects.Add(child);
                    shared = child.InstanceGuid;
                }
                left.ObjectIDs.AddRange(new[] { a.InstanceGuid, shared });
                right.ObjectIDs.AddRange(new[] { b.InstanceGuid, shared });
                d.Selection.AddRange(new[] { left, right });
                Assert(SelectionSnapshot.Capture(d, new Options()).Failure == FailureKind.Overlap
                    && FormatAllCapture.EligibleCount(d) == 0 && a.Attributes == null, "conflict missed by preflight");
                var all = FormatAllSolver.Solve(FormatAllCapture.Capture(d, new Options()).Snapshot);
                Assert(all.Skipped == 2 && all.Layout.Moves.Count == 0 && !all.Layout.Success, "shared note moved");
                right.ObjectIDs[0] = a.InstanceGuid;
                Assert(FormatAllCapture.EligibleCount(d) == 2, "same-node labels rejected");
                var selection = HierarchySolver.Solve(SelectionSnapshot.Capture(d, new Options()).Hierarchy);
                Assert(selection.Success && selection.Moves.Count == 0, "shared note rejected by selection: " + selection.Diagnostic);
                all = FormatAllSolver.Solve(FormatAllCapture.Capture(d, new Options()).Snapshot);
                Assert(all.Layout.Success && all.Skipped == 0, "same-node labels did not format");
                left.ObjectIDs.Add(b.InstanceGuid);
                selection = HierarchySolver.Solve(SelectionSnapshot.Capture(d, new Options()).Hierarchy);
                Assert(selection.Success && !selection.Unstable, "label and owner sharing a note: " + selection.Diagnostic);
            }
        });
        Check("A child label can be referenced by both a wrapper and the node's real owner", () => {
            var d = new GH_Document();
            var a = new TestComponent(); var b = new TestComponent { InitialPivot = new PointF(500,500) };
            var child = new GH_Group(); child.ObjectIDs.Add(b.InstanceGuid);
            var owner = new GH_Group(); owner.ObjectIDs.AddRange(new[] { a.InstanceGuid, child.InstanceGuid });
            var wrapper = new GH_Group(); wrapper.ObjectIDs.Add(child.InstanceGuid);
            TestParam.Connect(a.Params.Output[0], b.Params.Input[0]);
            d.Objects.AddRange(new IGH_DocumentObject[] { a, b, child, owner, wrapper });
            d.Selection.AddRange(new[] { owner, wrapper });
            var capture = SelectionSnapshot.Capture(d, new Options());
            Assert(capture.Diagnostic == null, capture.Diagnostic);
            var r = HierarchySolver.Solve(capture.Hierarchy);
            Assert(r.Success && r.Moves.Count > 0, r.Diagnostic);
            Assert(FormatApplier.Apply(d, r.Moves, capture.Objects, out var status, true), status);
            var again = HierarchySolver.Solve(SelectionSnapshot.Capture(d, new Options()).Hierarchy);
            Assert(again.Success && !again.Unstable && again.Moves.Count == 0, "shared child did not settle");
            var parent = new GH_Group();
            parent.ObjectIDs.AddRange(new[] { owner.InstanceGuid, wrapper.InstanceGuid });
            d.Objects.Add(parent);
            d.SelectedObjects();
            var all = FormatAllSolver.Solve(FormatAllCapture.Capture(d, new Options()).Snapshot);
            Assert(all.Formatted == 1 && all.Skipped == 0 && all.Layout.Success, "shared child mistaken for cycle");
        });
        Check("Format all clears the new position of a shared label and its note", () => {
            var d = new GH_Document();
            var a = new TestComponent { InitialPivot = new PointF(100,100) };
            var b = new TestComponent { InitialPivot = new PointF(125,225) };
            var c = new TestComponent { InitialPivot = new PointF(475,100) };
            var note = new TestObject { InitialPivot = new PointF(365,225) };
            var owner = new GH_Group(); owner.ObjectIDs.AddRange(new[] { a.InstanceGuid, b.InstanceGuid });
            var label = new GH_Group(); label.ObjectIDs.AddRange(new[] { b.InstanceGuid, note.InstanceGuid });
            var other = new GH_Group(); other.ObjectIDs.Add(c.InstanceGuid);
            TestParam.Connect(a.Params.Output[0], b.Params.Input[0]);
            d.Objects.AddRange(new IGH_DocumentObject[] { a, b, c, note, owner, label, other });
            d.SelectedObjects();
            var capture = FormatAllCapture.Capture(d, new Options());
            var result = FormatAllSolver.Solve(capture.Snapshot);
            Assert(result.Formatted == 3 && result.Layout.Success, result.Layout.Diagnostic);
            Assert(FormatApplier.Apply(d, result.Layout.Moves, capture.Objects, out var status, true, true), status);
            var again = FormatAllSolver.Solve(FormatAllCapture.Capture(d, new Options()).Snapshot);
            Assert(other.Attributes.Bounds.Left >= label.Attributes.Bounds.Right + capture.Snapshot.Options.GroupGapX
                && note.Attributes.Pivot.X - b.Attributes.Pivot.X == 240, "label hit unrelated group or lost its note");
            Assert(again.Layout.Success && again.Layout.Moves.Count == 0, "label moved again");
        });
        Check("A label sharing a note with its owner reserves its remeasured tag in one pass", () => {
            var d = new GH_Document();
            var a = new TestComponent { InitialPivot = new PointF(7,9) };
            var b = new TestComponent { InitialPivot = new PointF(407,9) };
            var c = new TestComponent { InitialPivot = new PointF(647,9) };
            var note = new TestObject { InitialPivot = new PointF(507,9) };
            var owner = new GH_Group(); owner.ObjectIDs.AddRange(new[] { a.InstanceGuid, b.InstanceGuid, note.InstanceGuid });
            var label = new GH_Group { NickName = new string('W',104) };
            label.ObjectIDs.AddRange(new[] { b.InstanceGuid, note.InstanceGuid });
            var other = new GH_Group(); other.ObjectIDs.Add(c.InstanceGuid);
            TestParam.Connect(a.Params.Output[0], b.Params.Input[0]);
            d.Objects.AddRange(new IGH_DocumentObject[] { a, b, c, note, owner, label, other });
            d.SelectedObjects();
            var capture = FormatAllCapture.Capture(d, new Options());
            var result = FormatAllSolver.Solve(capture.Snapshot);
            Assert(result.Formatted == 3 && result.Layout.Success, result.Layout.Diagnostic);
            var predicted = result.Layout.GroupBoxes[label.InstanceGuid];
            Assert(FormatApplier.Apply(d, result.Layout.Moves, capture.Objects, out var status, true, true), status);
            var next = FormatAllCapture.Capture(d, new Options());
            var actual = label.Attributes.Bounds;
            Assert(actual.X == predicted.X && actual.Width == predicted.Width, "shared note changed the predicted label width");
            Assert(other.Attributes.Bounds.Left >= GroupFootprint.IncludeTag(predicted, GroupTag.Measure(label)).Right + capture.Snapshot.Options.GroupGapX,
                "shared note left tag in the next group");
            var again = FormatAllSolver.Solve(next.Snapshot);
            Assert(again.Layout.Success && again.Layout.Moves.Count == 0, "shared note needed a second format");
        });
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
