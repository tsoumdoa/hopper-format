using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;
using HopperFormat;
using HopperFormat.Layout;

internal static partial class SessionTests
{
    private static void PanelTests(Form form)
    {
        static GH_Panel SelectPanel(Fixture f, string text)
        {
            var panel = new GH_Panel { UserText = text };
            panel.CreateAttributes();
            panel.Layout();
            f.Document.Objects.Add(panel);
            f.Document.Selection.Clear();
            f.Document.Selection.Add(panel);
            return panel;
        }

        Check(form, "FF shrinks a panel without moving it and a second format creates no record", f =>
        {
            var panel = SelectPanel(f, "x");
            var original = panel.Attributes.Bounds;
            Tap(f.Canvas); Tap(f.Canvas);
            Assert(panel.Attributes.Pivot == original.Location && panel.Attributes.Bounds.Size == new Size(50, 22),
                "small panel did not shrink at its pivot");
            Assert(f.Session.LastMoves == 0 && f.Session.Status == "Formatted selection · 0 moves · 1 panel resized"
                && f.Session.Diagnostics.Outcome == FormatOutcome.Applied && f.Session.Diagnostics.Report().Contains("ResizedPanels=1"),
                "resize-only run counted as a move or no-op");
            Assert(f.Document.IsModified, "resizing a panel left the document unmodified");
            var record = f.Document.UndoUtil.Records.Single();
            Assert(record.Layouts.Count == 1 && record.Before.Count == 0, "wrong resize action");
            f.Session.Run();
            Assert(f.Session.Status == "Already formatted" && f.Session.Diagnostics.Report().Contains("ResizedPanels=0")
                && f.Document.UndoUtil.Records.Count == 1, "repeat changed the panel");
            f.Document.IsModified = false;
            record.Undo(f.Document);
            Assert(f.Document.IsModified && panel.Attributes.Bounds == original, "undo of saved resize stayed clean");
            f.Document.IsModified = false;
            record.Redo(f.Document);
            Assert(f.Document.IsModified && panel.Attributes.Bounds.Size == new Size(50, 22), "redo of saved resize stayed clean");
        });
        Check(form, "Capture predicts final grips and group padding, one undo swaps moves and resizes exactly", f =>
        {
            var panel = SelectPanel(f, "PRIVATE wide panel line\nsecond\nthird\nfourth");
            panel.Attributes.Pivot = new PointF(240, 160);
            panel.Layout();
            var next = new TestComponent { InitialPivot = new PointF(60, 30) };
            TestParam.Connect(panel, next.Params.Input[0]);
            var group = new GH_Group();
            group.ObjectIDs.AddRange(new[] { panel.InstanceGuid, next.InstanceGuid });
            f.Document.Objects.AddRange(new IGH_DocumentObject[] { next, group });
            f.Document.Selection.Add(group);
            var original = panel.Attributes.Bounds;
            var capture = SelectionSnapshot.Capture(f.Document, new Options());
            var node = capture.Snapshot.Nodes.Single(n => n.Id == panel.InstanceGuid);
            Assert(panel.Attributes.Bounds == original && node.Width > original.Width && node.Height > original.Height
                && capture.Hierarchy.Groups.Single().Padding.Right == group.PadRight, "capture mutated the panel or padding");
            f.Session.Run();
            var final = panel.Attributes.Bounds;
            var neighbour = next.Attributes.Bounds;
            Assert(final.Location != original.Location && final.Size == capture.PanelSizes[panel.InstanceGuid]
                && panel.Attributes.OutputGrip.X == final.Left + node.Outputs[0].X
                && panel.Attributes.InputGrip.Y == final.Top + node.Inputs[0].Y
                && neighbour.Left == final.Right + new Options().GapX, "layout missed the new panel geometry");
            Assert(!f.Session.Diagnostics.Report().Contains("PRIVATE"), "diagnostics leaked content");
            var record = f.Document.UndoUtil.Records.Single();
            Assert(record.Name == "Format groups" && record.Layouts.Count == 1 && record.Before.Keys.Single() == next,
                "resized panel also received a pivot action");
            var ids = ((FormatUndoRecord)record).HopperLayoutObjectIds;
            Assert(ids.Length == 2 && ids.Contains(panel.InstanceGuid) && ids.Contains(next.InstanceGuid),
                "layout IDs should include the resized panel and the moved component exactly once");
            for (int i = 0; i < 3; i++)
            {
                record.Undo(f.Document);
                Assert(panel.Attributes.Bounds == original && next.Attributes.Pivot == next.InitialPivot, "undo drift");
                record.Redo(f.Document);
                Assert(panel.Attributes.Bounds == final && next.Attributes.Bounds == neighbour, "redo drift");
            }
            f.Session.Run();
            Assert(f.Session.Status == "Already formatted" && f.Document.UndoUtil.Records.Count == 1, "group changed twice");
        });
        Check(form, "Panel measurement includes title, margins, paths, indices, font, wrapping and item minimum", f =>
        {
            var panel = SelectPanel(f, "abcdefghij\nx");
            panel.NickName = "Title";
            panel.Properties.Font = 9;
            panel.Properties.DrawIndices = panel.Properties.DrawPaths = true;
            var a = (GH_PanelAttributes)panel.Attributes;
            a.MarginLeft = 3; a.MarginRight = 5; a.MarginTop = 4;
            f.Session.Run();
            Assert(a.Bounds.Size == new Size(126, 56), "multiline fill margins or title " + a.Bounds.Size);
            panel.Properties.Multiline = false;
            f.Session.Run();
            Assert(a.Bounds.Size == new Size(140, 79), "indexed entries and path " + a.Bounds.Size);
            panel.NickName = new string('T', 30);
            f.Session.Run();
            Assert(a.Bounds.Width >= 210, "title clipped");
            panel.UserText = new string('W', 120);
            panel.Properties.Wrap = false;
            f.Session.Run();
            var unwrapped = a.Bounds;
            panel.Properties.Wrap = true;
            f.Session.Run();
            Assert(unwrapped.Width == 400 && a.Bounds.Width == 400 && a.Bounds.Height > unwrapped.Height, "wrap ignored");
        });
        Check(form, "Empty and waiting panels keep their size, a 100000-item tree stops at the cap", f =>
        {
            var panel = SelectPanel(f, "");
            var original = panel.Attributes.Bounds;
            f.Session.Run();
            Assert(panel.Attributes.Bounds == original && f.Document.UndoUtil.Creates == 0, "empty panel resized");
            panel.UserText = "hidden";
            var source = new TestParam { InitialPivot = new PointF(-200, 30) };
            f.Document.Objects.Add(source);
            TestParam.Connect(source, panel);
            f.Session.Run();
            Assert(panel.Attributes.Bounds == original && f.Document.UndoUtil.Creates == 0, "waiting panel resized");
            panel.Properties.DrawIndices = panel.Properties.DrawPaths = true;
            panel.VolatileData.Paths.Add("{0;1}");
            panel.VolatileData.Branches.Add(Enumerable.Repeat(new GH_String(new string('x', 60)), 100000).ToList());
            GH_FontServer.Measurements = 0;
            f.Session.Run();
            Assert(panel.Attributes.Bounds.Size == new Size(400, 300) && GH_FontServer.Measurements < 60,
                "cap or measurement cutoff missed");
        });
        Check(form, "Group membership, format all and locked groups never resize panels implicitly", f =>
        {
            var panel = SelectPanel(f, "x");
            var original = panel.Attributes.Bounds;
            var group = new GH_Group { Document = f.Document };
            group.ObjectIDs.Add(panel.InstanceGuid);
            f.Document.Objects.Add(group);
            f.Document.Selection.Clear(); f.Document.Selection.Add(group);
            f.Session.Run();
            Assert(panel.Attributes.Bounds == original && f.Session.Status == "Already formatted", "member resized");
            f.Document.Selection.Add(panel);
            f.Session.RunAll();
            Assert(panel.Attributes.Bounds.Size == original.Size && f.Session.Diagnostics.ResizedPanels == 0, "format all resized");
            group.NickName = "[lock]";
            var before = panel.Attributes.Bounds;
            f.Session.Run();
            Assert(panel.Attributes.Bounds == before && f.Session.Diagnostics.Failure == FailureKind.Locked, "lock mutated panel");
        });
        Check(form, "Panel size mismatch and rejected undo restore bounds and pivots", f =>
        {
            var panel = SelectPanel(f, "x");
            var original = panel.Attributes.Bounds;
            f.Document.Selection.Add(f.Second);
            panel.Attributes.OnLayout = () =>
            {
                panel.Layout();
                if (panel.Attributes.Bounds.Width == 50) panel.Attributes.Bounds = new RectangleF(panel.Attributes.Pivot, new Size(51, 22));
            };
            f.Session.Run();
            Assert(f.Session.Diagnostics.Failure == FailureKind.SizeMismatch && f.Session.Diagnostics.Outcome == FormatOutcome.RolledBack
                && panel.Attributes.Bounds == original && f.Second.Attributes.Pivot == f.Second.InitialPivot, "size mismatch survived");
            panel.Attributes.OnLayout = panel.Layout;
            f.Document.UndoUtil.Reject = true;
            f.Session.Run();
            Assert(f.Session.Diagnostics.Failure == FailureKind.UndoRejected && panel.Attributes.Bounds == original
                && f.Second.Attributes.Pivot == f.Second.InitialPivot && f.Document.UndoUtil.Records.Count == 0, "unrecorded resize survived");
        });
        Check(form, "Fractional panel positions settle in one run", f =>
        {
            var first = SelectPanel(f, "x");
            var second = SelectPanel(f, "y");
            first.Attributes.Pivot = new PointF(0, 0); first.Layout();
            second.Attributes.Pivot = new PointF(200.5f, 80.5f); second.Layout();
            TestParam.Connect(first, second);
            f.Document.Selection.Add(first);
            f.Session.Run();
            f.Session.Run();
            Assert(f.Session.Status == "Already formatted", "second run changed a fractional panel: " + f.Session.Status);
        });
        Check(form, "A growing panel pushes the group's note aside", f =>
        {
            var panel = SelectPanel(f, new string('w', 50));
            panel.Attributes.Pivot = new PointF(0, 0);
            panel.Attributes.Bounds = new RectangleF(0, 0, 80, 40); panel.Layout();
            var note = new TestObject { InitialPivot = new PointF(107, 9) };
            note.CreateAttributes(); note.Layout();
            var group = new GH_Group();
            group.ObjectIDs.AddRange(new[] { panel.InstanceGuid, note.InstanceGuid });
            f.Document.Objects.AddRange(new IGH_DocumentObject[] { note, group });
            f.Document.Selection.Add(group);
            f.Session.Run();
            Assert(note.Attributes.Bounds.Left >= panel.Attributes.Bounds.Right, "panel covers the note");
        });
        Check(form, "A title taller than the maximum leaves the panel size alone", f =>
        {
            var panel = SelectPanel(f, "x");
            panel.NickName = string.Join("\n", Enumerable.Repeat("title", 30));
            var original = panel.Attributes.Bounds.Size;
            f.Session.Run();
            Assert(panel.Attributes.Bounds.Size == original && f.Session.Status == "Already formatted", "oversized title was fitted");
        });
        Check(form, "Backward wire counts use both the old and resized panel output", f =>
        {
            var panel = SelectPanel(f, new string('w', 30));
            var target = new TestParam { InitialPivot = new PointF(160, 30) };
            f.Document.Objects.Add(target);
            TestParam.Connect(panel, target);
            f.Session.Run();
            Assert(f.Session.Log(false).Contains("Backward wires: 0 -> 1 (1 new)") && f.Session.LastMoves == 0, "widening missed");
            panel.UserText = "short";
            f.Session.Run();
            Assert(f.Session.Log(false).Contains("Backward wires: 1 -> 0"), "shrinking missed");
        });
    }
}
