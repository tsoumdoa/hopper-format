using System;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Grasshopper;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using HopperFormat;
using HopperFormat.Layout;

internal static partial class SessionTests
{
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint key, uint mode);
    private static int _failures;

    internal static int Run(Form form)
    {
        Check(form, "Session FF previews selection then runs once and refreshes outputs", f =>
        {
            Tap(f.Canvas);
            Assert(f.Session.Status == "Format selection (2 objects) · tap F again"
                && f.Document.UndoUtil.Records.Count == 0, "first tap moved objects or lost prompt");
            Tap(f.Canvas);
            Assert(f.Session.LastMoves > 0 && f.Session.Status.StartsWith("Formatted selection · ")
                && f.Document.UndoUtil.Records.Count == 1 && f.Owner.OutputRefreshes >= 2, "FF failed to apply or refresh outputs");
            var record = f.Document.UndoUtil.Records.Single();
            f.Session.Run();
            Assert(f.Session.Status == "Already formatted" && f.Session.LastMoves == 0
                && f.Document.UndoUtil.Records.Count == 1 && record.Before.Count <= 2, "menu path disagrees with FF/no-op");
        });
        Check(form, "Session navigation and active interactions preserve host F", f =>
        {
            GH_Canvas.NavigationPanLeft = Keys.F;
            try { Tap(f.Canvas); }
            finally { GH_Canvas.NavigationPanLeft = Keys.None; }
            f.Canvas.IsActiveInteraction = true; Tap(f.Canvas); f.Canvas.IsActiveInteraction = false;
            f.Canvas.IsActiveWidget = true; Tap(f.Canvas); f.Canvas.IsActiveWidget = false;
            f.Canvas.IsActiveObject = true; Tap(f.Canvas); f.Canvas.IsActiveObject = false;
            f.Canvas.ModifiersEnabled = false; Tap(f.Canvas); f.Canvas.ModifiersEnabled = true;
            Assert(f.ForwardedDown == 5 && f.Document.UndoUtil.Creates == 0, "reserved/interaction key was captured");
        });
        Check(form, "Unexpected preflight errors stay distinct from a disabled formatter", f =>
        {
            f.Owner.SessionEligible = false;
            f.Session.Run();
            Assert(f.Session.Diagnostics.Outcome == FormatOutcome.NotReady, "disabled formatter reported an error");
            f.Owner.SessionEligible = true;
            f.Document.FailSolutionState = true;
            f.Session.Run();
            var report = f.Session.Diagnostics.Report();
            Assert(report.Contains("Stage=Preflight") && report.Contains("Outcome=Error") && !report.Contains("injected"),
                "preflight error lost or included private text");
        });
        Check(form, "Session guard contains native eligibility errors and can recover", f =>
        {
            f.Document.FailSelection = true; Tap(f.Canvas);
            Assert(f.Session.Status == "Error - see Log" && f.Session.Log(false).Any(line => line.Contains("injected selection failure")),
                "native error escaped or was not reported");
            string report = f.Session.Diagnostics.Report();
            Assert(report.Contains("Command=Shortcut") && report.Contains("Outcome=Error") && !report.Contains("injected"),
                "shortcut error missing or disclosed host text");
            f.Document.FailSelection = false; Tap(f.Canvas); Tap(f.Canvas);
            Assert(f.Document.UndoUtil.Records.Count == 1, "session failed to recover after guarded error");
        });
        Check(form, "Overlapping membership is diagnosed before layout, including a blocked FF after success", f =>
        {
            Assert(f.Session.Diagnostics == null, "report before first attempt");
            f.Session.Run();
            var prior = f.Session.Log(true).ToArray();
            var moves = f.Session.LastMoves;
            var refreshes = f.Owner.OutputRefreshes;
            var third = new TestComponent();
            var left = new GH_Group { NickName = "PRIVATE left" };
            var right = new GH_Group { NickName = "PRIVATE right" };
            f.Second.NickName = "PRIVATE member";
            left.ObjectIDs.AddRange(new[] { f.First.InstanceGuid, f.Second.InstanceGuid });
            right.ObjectIDs.AddRange(new[] { f.Second.InstanceGuid, third.InstanceGuid });
            f.Document.Objects.AddRange(new IGH_DocumentObject[] { third, left, right });
            f.Document.Selection.Clear();
            Tap(f.Canvas); Tap(f.Canvas);
            var report = f.Session.Diagnostics.Report();
            Assert(report.Contains("Stage=Preflight") && report.Contains("OverlappingGroups=2")
                && report.Contains("Failure=Overlap") && report.Contains("AppliedMoves=0") && !report.Contains("PRIVATE"),
                "missing or stale preview report");
            Assert(moves > 0 && f.Session.LastMoves == moves && prior.SequenceEqual(f.Session.Log(true))
                && refreshes == f.Owner.OutputRefreshes && third.Attributes == null, "preview altered last run or performed layout");
            f.Document.Selection.Add(left);
            f.Session.Run();
            Assert(f.Session.Status.Contains("Overlapping membership for 'PRIVATE member'") && f.Session.LastMoves == 0
                && third.Attributes == null, "one selected owner must still catch an unrelated owner");
            var lines = f.Session.Diagnostics.Report().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert(lines.SequenceEqual(new[] { "HopperFormat diagnostics v1", $"Version={typeof(FormatDiagnostics).Assembly.GetName().Version}",
                "Command=Selection", "Stage=Capture", "Outcome=Refused", "Failure=Overlap",
                "FirstOverlap=Node", "SelectionCandidates=3", "CaptureWarnings=0", "AppliedMoves=0", "ResizedPanels=0" }), "unexpected detail in exported selection report");
            f.Session.RunAll();
            report = f.Session.Diagnostics.Report();
            Assert(report.Contains("SkippedGroups=2") && report.Contains("Failure=Overlap") && !report.Contains("PRIVATE")
                && f.Document.UndoUtil.Records.Count == 1, "format all moved conflicting groups or leaked a label");
            var independent = new GH_Group();
            var pair = new[] { new TestComponent(), new TestComponent() };
            f.Document.Objects.AddRange(pair);
            independent.ObjectIDs.AddRange(pair.Select(c => c.InstanceGuid));
            f.Document.Objects.Add(independent);
            f.Document.SelectedObjects(); // Attach the new group to the host double.
            f.Session.RunAll();
            report = f.Session.Diagnostics.Report();
            Assert(report.Contains("GroupsChecked=3") && report.Contains("OverlappingGroups=2")
                && report.Contains("Outcome=Applied") && !report.Contains("PRIVATE")
                && f.Document.UndoUtil.Records.Count == 2, "eligible group did not format independently");
        });
        foreach (bool noteConflict in new[] { true, false })
            Check(form, "FF blocks the whole shared-node family when " + (noteConflict ? "a label" : "its owner") + " conflicts", f =>
            {
                var third = new TestComponent();
                var note = new TestObject { NickName = "PRIVATE note" };
                var owner = new GH_Group();
                var label = new GH_Group();
                var conflict = new GH_Group();
                owner.ObjectIDs.AddRange(new[] { f.First.InstanceGuid, f.Second.InstanceGuid });
                label.ObjectIDs.Add(f.First.InstanceGuid);
                if (noteConflict) label.ObjectIDs.Add(note.InstanceGuid);
                conflict.ObjectIDs.AddRange(new[] { third.InstanceGuid, noteConflict ? note.InstanceGuid : f.Second.InstanceGuid });
                f.Document.Objects.AddRange(new IGH_DocumentObject[] { third, note, owner, label, conflict });
                f.Document.Selection.Clear();
                Tap(f.Canvas);
                var preview = f.Session.Diagnostics;
                Assert(preview != null && preview.Stage == FormatStage.Preflight && preview.Failure == FailureKind.Overlap
                    && preview.OverlappingGroups == 3 && f.First.Attributes == null, "preview included a blocked group or invoked layout");
                f.Session.RunAll();
                var report = f.Session.Diagnostics;
                Assert(report.OverlappingGroups == 3 && report.SkippedGroups == 3 && report.Failure == FailureKind.Overlap
                    && !report.Report().Contains("PRIVATE") && f.Document.UndoUtil.Creates == 0, "capture disagreed with preview");
                var secondLabel = new GH_Group(); secondLabel.ObjectIDs.Add(f.Second.InstanceGuid);
                var independent = new GH_Group(); var free = new TestComponent();
                independent.ObjectIDs.Add(free.InstanceGuid);
                f.Document.Objects.AddRange(new IGH_DocumentObject[] { secondLabel, independent, free });
                Assert(FormatAllCapture.EligibleCount(f.Document) == 1, "blocked sibling label or independent root counted incorrectly");
                f.Document.SelectedObjects();
                var all = FormatAllCapture.Capture(f.Document, new Options());
                Assert(all.Snapshot.Targets.Count(t => t.Fixed) == 4 && !all.Snapshot.Targets.Single(t => t.Id == independent.InstanceGuid).Fixed,
                    "fixed roots disagree with preview");
            });
        Check(form, "Diagnostics exclude arbitrary names, paths, IDs, debug lines and exception text", f =>
        {
            var secret = @"PRIVATE C:\Users\Client\Project.gh " + f.First.InstanceGuid;
            var group = new GH_Group { NickName = secret };
            group.ObjectIDs.AddRange(new[] { f.First.InstanceGuid, f.Second.InstanceGuid });
            f.Document.Objects.Add(group);
            f.Document.Selection.Add(group);
            f.Session.Run();
            Assert(f.Session.Log(true).Any(line => line.Contains(secret)), "missing debug canary");
            var report = f.Session.Diagnostics.Report();
            Assert(report.Contains("Outcome=Applied") && report.Contains("Wires=1"), "missing success data");
            CheckPrivate(report);
            f.First.Attributes.OnLayout = () => throw new InvalidOperationException(secret);
            f.Session.Run();
            Assert(f.Session.Log(false).Any(line => line.Contains(secret)), "missing exception canary");
            report = f.Session.Diagnostics.Report();
            Assert(report.Contains("Stage=Capture") && report.Contains("Outcome=Error") && !report.Contains("PlannedMoves"),
                "previous attempt survived a capture exception");
            CheckPrivate(report);
            void CheckPrivate(string text) => Assert(!text.Contains("PRIVATE") && !text.Contains("Client") && !text.Contains(".gh")
                && !text.Contains(f.First.InstanceGuid.ToString()) && !text.Contains(group.InstanceGuid.ToString())
                && !text.Contains("Exception") && !text.Contains(".cs"), "sensitive data in report");
        });
        Check(form, "Format all reports a rejected inner layout even if the group can move rigidly", f =>
        {
            var group = new GH_Group { NickName = "PRIVATE", Document = f.Document };
            group.ObjectIDs.AddRange(new[] { f.First.InstanceGuid, f.Second.InstanceGuid });
            f.Document.Objects.Add(group);
            f.Session.Configure(f.Owner, f.Document, new Options { GapY = -1 });
            f.Session.RunAll();
            var text = f.Session.Diagnostics.Report();
            Assert(text.Contains("FirstInnerFailure=InvalidGaps") && text.Contains("SkippedGroups=1")
                && !text.Contains("PRIVATE"), "rigid fallback lost the inner failure: " + text);
        });
        Check(form, "Diagnostics distinguish lock, solver refusal, rollback and successful retry", f =>
        {
            var group = new GH_Group { NickName = "[lock] PRIVATE" };
            group.ObjectIDs.Add(f.First.InstanceGuid);
            f.Document.Objects.Add(group);
            f.Session.Run();
            Assert(f.Session.Diagnostics.Report().Contains("Failure=Locked") && !f.Session.Diagnostics.Report().Contains("PRIVATE"),
                "lock reason missing");
            f.Document.Objects.Remove(group);
            f.Session.Configure(f.Owner, f.Document, new Options { GapY = -1 });
            f.Session.Run();
            Assert(f.Session.Diagnostics.Report().Contains("Failure=InvalidGaps"), "solver rejection lost");
            f.Session.Configure(f.Owner, f.Document, new Options());
            f.Document.UndoUtil.Reject = true;
            f.Session.Run();
            var rollback = f.Session.Diagnostics.Report();
            Assert(rollback.Contains("Stage=Apply") && rollback.Contains("Outcome=RolledBack")
                && rollback.Contains("Failure=UndoRejected") && rollback.Contains("AppliedMoves=0"),
                "rollback reported as success");
            f.Document.UndoUtil.Reject = false; f.Session.Run(); f.Session.Run();
            Assert(f.Session.Diagnostics.Report().Contains("Outcome=NoChanges"), "successful retry left stale failure");
        });
        foreach (bool all in new[] { false, true })
            Check(form, "Only a format that changes something marks the document modified (all groups: " + all + ")", f =>
            {
                if (all) { AddGroup(f); f.Document.SelectedObjects(); }
                void Format() { if (all) f.Session.RunAll(); else f.Session.Run(); }
                f.Document.UndoUtil.Reject = true;
                Format();
                Assert(f.Session.Diagnostics.Outcome == FormatOutcome.RolledBack && !f.Document.IsModified, "a rolled back format marked the document");
                f.Document.UndoUtil.Reject = false;
                f.Document.UndoUtil.OnRecord = () => Assert(!f.Document.IsModified, "marked before the format was recorded");
                Format();
                Assert(f.Session.LastMoves > 0 && f.Document.IsModified, "a format left the document unmodified");
                f.Document.IsModified = false; // Saved.
                Format();
                Assert(f.Session.Diagnostics.Outcome == FormatOutcome.NoChanges && !f.Document.IsModified, "a no-op marked the document");
                var record = f.Document.UndoUtil.Records.Single();
                record.Undo(f.Document);
                Assert(f.Document.IsModified, "undo of a saved format stayed clean");
                f.Document.IsModified = false;
                record.Redo(f.Document);
                Assert(f.Document.IsModified, "redo of a saved undo stayed clean");
                record.Undo(f.Document);
                f.Document.IsModified = false;
                Format();
                Assert(f.Session.LastMoves > 0 && f.Document.IsModified, "formatting again after undo left the document unmodified");
            });
        PanelTests(form);
        DrawingPeerTests(form);
        return _failures;
    }

    private static void Tap(Control canvas)
    {
        long data = 1L | ((long)MapVirtualKey((uint)Keys.F, 0) << 16);
        Assert(PostMessage(canvas.Handle, 0x100, new IntPtr((int)Keys.F), new IntPtr(data)), "post keydown failed");
        Assert(PostMessage(canvas.Handle, 0x101, new IntPtr((int)Keys.F), new IntPtr(data | (1L << 30) | (1L << 31))), "post keyup failed");
        Application.DoEvents();
    }
    private static void Check(Form form, string name, Action<Fixture> test)
    {
        try { using var fixture = new Fixture(form); test(fixture); Console.WriteLine("PASS " + name); }
        catch (Exception error) { _failures++; Console.WriteLine("FAIL " + name + ": " + error.Message); }
    }
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly GH_Document Document = new GH_Document();
        internal readonly GH_Canvas Canvas;
        internal readonly HopperFormatComponent Owner = new HopperFormatComponent();
        internal readonly FormatSession Session;
        internal readonly TestComponent First = new TestComponent(0, 1) { InitialPivot = new PointF(80, 80) };
        internal readonly TestComponent Second = new TestComponent(1, 0) { InitialPivot = new PointF(30, 250) };
        internal int ForwardedDown;
        private readonly Form _form;
        private readonly KeyEventHandler _down;

        internal Fixture(Form form)
        {
            _form = form;
            Session = new FormatSession();
            TestParam.Connect(First.Params.Output[0], Second.Params.Input[0]);
            Document.Objects.AddRange(new[] { First, Second }); Document.Selection.AddRange(new[] { First, Second });
            Canvas = new GH_Canvas { Document = Document, Location = new Point(5, 30), Size = new Size(300, 200) };
            form.Controls.Add(Canvas); Instances.ChangeCanvas(Canvas); form.Activate(); Assert(Canvas.Focus(), "canvas focus failed");
            _down = (_, e) => { if (Canvas.Focused && e.KeyCode == Keys.F) { ForwardedDown++; e.Handled = true; } };
            form.KeyDown += _down;
            Session.Configure(Owner, Document, new Options());
        }
        public void Dispose()
        {
            Session.Dispose(); Instances.ChangeCanvas(null); Canvas.Dispose(); _form.KeyDown -= _down;
        }
    }
}
