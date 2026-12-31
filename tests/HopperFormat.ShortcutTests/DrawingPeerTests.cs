using System;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Grasshopper;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using HopperFormat.Layout;

internal static partial class SessionTests
{
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int RegisterWindowMessage(string name);

    private static void DrawingPeerTests(Form form)
    {
        // HopperDraw and HopperFormat attach to the same canvas in either order.
        foreach (bool peerLast in new[] { false, true })
        {
            string order = " (HopperDraw attached last: " + peerLast + ")";
            Check(form, "An active drawing tool keeps FF away from groups" + order, f =>
            {
                using var peer = AttachPeer(f, peerLast);
                AddGroup(f); f.Document.Selection.Clear();
                peer.Drawing = true;
                Tap(f.Canvas); Tap(f.Canvas);
                Assert(f.Session.Diagnostics == null && f.Session.LastMoves == 0 && f.Document.UndoUtil.Creates == 0
                    && f.ForwardedDown == 2, "FF ran or consumed F while drawing");
                peer.Drawing = false;
                Tap(f.Canvas);
                Assert(f.Document.UndoUtil.Creates == 0, "a tap made while drawing completed a later FF");
                Tap(f.Canvas);
                Assert(f.Document.UndoUtil.Records.Count == 1 && f.ForwardedDown == 2, "FF did not recover after drawing");
            });
            Check(form, "An active drawing tool suppresses both no-target hints" + order, f =>
            {
                using var peer = AttachPeer(f, peerLast);
                f.Document.Selection.Clear();
                peer.Drawing = true;
                Tap(f.Canvas);
                f.Document.Selection.Add(new TestObject()); // For example, a selected annotation.
                Tap(f.Canvas);
                Assert(f.Session.Diagnostics == null, "hint shown while drawing");
                peer.Drawing = false;
                Tap(f.Canvas);
                Assert(f.Session.Diagnostics != null, "hint missing after drawing");
            });
            Check(form, "Starting to draw drops a pending F, including a held one" + order, f =>
            {
                using var peer = AttachPeer(f, peerLast);
                Tap(f.Canvas);
                peer.Drawing = true; Tap(f.Canvas); peer.Drawing = false;
                Tap(f.Canvas);
                Assert(f.Document.UndoUtil.Creates == 0, "a tap from before drawing survived it");
                Tap(f.Canvas);
                Assert(f.Document.UndoUtil.Records.Count == 1, "FF did not recover");

                var pivot = f.Second.Attributes.Pivot;
                f.Second.Attributes.Pivot = new PointF(pivot.X, pivot.Y + 200); f.Second.Attributes.PerformLayout();
                Key(f.Canvas, up: false);
                peer.Drawing = true; Key(f.Canvas, up: false, repeat: true); peer.Drawing = false;
                Key(f.Canvas, up: false, repeat: true); Key(f.Canvas, up: true);
                Tap(f.Canvas);
                Assert(f.Document.UndoUtil.Records.Count == 1, "a held F counted as a fresh tap");
                Tap(f.Canvas);
                Assert(f.Document.UndoUtil.Records.Count == 2, "FF did not recover after a held F");
            });
            Check(form, "A HopperDraw claim drops a pending F without a drawing query" + order, f =>
            {
                // Toolbar claims pass no key; command claims pass the consumed key.
                foreach (var key in new[] { Keys.None, Keys.Escape, Keys.F })
                {
                    using var peer = AttachPeer(f, peerLast);
                    int records = f.Document.UndoUtil.Records.Count;
                    var pivot = f.Second.Attributes?.Pivot ?? f.Second.InitialPivot;
                    if (f.Second.Attributes != null)
                    { f.Second.Attributes.Pivot = new PointF(pivot.X, pivot.Y + 200); f.Second.Attributes.PerformLayout(); }
                    Tap(f.Canvas); peer.Claim(key); Tap(f.Canvas);
                    Assert(f.Document.UndoUtil.Records.Count == records, key + " claim kept the pending tap");
                    Tap(f.Canvas);
                    Assert(f.Document.UndoUtil.Records.Count == records + 1, "FF did not recover after " + key + " claim");
                }
            });
            Check(form, "A HopperDraw version without the drawing query leaves FF working" + order, f =>
            {
                using var peer = AttachPeer(f, peerLast);
                peer.AnswersQuery = false; peer.Drawing = true;
                Tap(f.Canvas); Tap(f.Canvas);
                Assert(f.Document.UndoUtil.Records.Count == 1 && f.ForwardedDown == 0, "older peer disabled FF");
            });
        }
        Check(form, "Removing HopperDraw while its tool is active restores FF", f =>
        {
            using (var peer = AttachPeer(f, true)) { peer.Drawing = true; Tap(f.Canvas); }
            Tap(f.Canvas); Tap(f.Canvas);
            Assert(f.Document.UndoUtil.Records.Count == 1, "FF stayed blocked without a peer");
        });
        Check(form, "Format all clears separate annotations, carries grouped ones and leaves membership alone", f =>
        {
            var panel = new WidePanel { InitialPivot = new PointF(400, 80), Offset = new PointF(22, 0), Size = new SizeF(644, 300) };
            TestParam.Connect(f.First.Params.Output[0], panel.Params.Input[0]);
            var inside = new TestObject { InitialPivot = new PointF(90, 90), Offset = PointF.Empty };
            var separate = new TestObject { InitialPivot = new PointF(100, 700), Offset = PointF.Empty };
            f.Document.Objects.AddRange(new IGH_DocumentObject[] { panel, inside, separate });
            var group = AddGroup(f, panel, inside);
            var below = new TestComponent { InitialPivot = new PointF(100, 660) };
            var neighbour = new GH_Group(); neighbour.ObjectIDs.Add(below.InstanceGuid);
            f.Document.Objects.AddRange(new IGH_DocumentObject[] { below, neighbour });
            // Place the note just under the neighbour, clear of its box but within the group gap.
            separate.InitialPivot = new PointF(100, 660 - 9 + 40 + neighbour.PadBottom + 5);
            f.Document.Selection.Clear(); f.Document.SelectedObjects();
            var members = group.ObjectIDs.ToArray();
            RunAll(f);
            Assert(f.Document.UndoUtil.Records.Count == 1 && group.ObjectIDs.SequenceEqual(members), "format failed or changed membership");
            Assert(separate.Attributes.Pivot == separate.InitialPivot
                && neighbour.Attributes.Bounds.Top >= separate.Attributes.Bounds.Bottom + new Options().GroupGapY,
                "a separate annotation no longer keeps its clearance");
            Assert(f.First.Params.Output[0].Attributes.OutputGrip.Y == panel.Params.Input[0].Attributes.InputGrip.Y
                && f.First.Attributes.Bounds.Right < panel.Attributes.Bounds.Left, "the wire into the wide panel is not straight");
            Assert(group.Attributes.Bounds.Contains(inside.Attributes.Bounds) && group.Attributes.Bounds.Contains(panel.Attributes.Bounds)
                && !group.Attributes.Bounds.IntersectsWith(neighbour.Attributes.Bounds), "grouped objects were clipped");
            f.Session.RunAll();
            Assert(f.Document.UndoUtil.Records.Count == 1, "second run drifted");
        });
    }

    private static void RunAll(Fixture f)
    {
        f.Session.RunAll();
        // Grasshopper outlines groups again on the next paint.
        foreach (var group in f.Document.Objects.OfType<GH_Group>()) group.Attributes.PerformLayout();
    }

    private static GH_Group AddGroup(Fixture f, params IGH_DocumentObject[] extra)
    {
        var group = new GH_Group();
        group.ObjectIDs.AddRange(new IGH_DocumentObject[] { f.First, f.Second }.Concat(extra).Select(o => o.InstanceGuid));
        f.Document.Objects.Add(group);
        return group;
    }

    private static DrawingPeer AttachPeer(Fixture f, bool last)
    {
        if (last) return new DrawingPeer(f.Canvas);
        // Recreating the canvas session puts the formatter's subclass outermost.
        Instances.ChangeCanvas(null);
        var peer = new DrawingPeer(f.Canvas);
        Instances.ChangeCanvas(f.Canvas);
        return peer;
    }

    private static void Key(Control canvas, bool up, bool repeat = false)
    {
        long data = 1L | ((long)MapVirtualKey((uint)Keys.F, 0) << 16);
        if (up || repeat) data |= 1L << 30;
        if (up) data |= 1L << 31;
        SendMessage(canvas.Handle, up ? 0x101 : 0x100, new IntPtr((int)Keys.F), new IntPtr(data));
    }

    // Panel+ bounds reach 22 units past its table on each side; its grips stay on the table's edges.
    private sealed class WidePanel : TestComponent
    {
        internal override void Layout()
        {
            base.Layout();
            var b = Attributes.Bounds;
            Params.Input[0].Attributes.InputGrip = new PointF(b.Left + 22, b.Top + b.Height / 2);
            Params.Output[0].Attributes.OutputGrip = new PointF(b.Right - 22, b.Top + b.Height / 2);
        }
    }

    // Stands in for HopperDraw's own subclass, using only the v1 window messages.
    private sealed class DrawingPeer : NativeWindow, IDisposable
    {
        private static readonly int Query = RegisterWindowMessage("Hopper.Grasshopper.CanvasShortcut.DrawingActive.v1");
        private static readonly int Observed = RegisterWindowMessage("Hopper.Grasshopper.CanvasShortcut.KeyObserved.v1");
        internal bool Drawing, AnswersQuery = true;
        internal DrawingPeer(Control canvas) => AssignHandle(canvas.Handle);
        internal void Claim(Keys key) => SendMessage(Handle, Observed, new IntPtr((int)key), new IntPtr(0x10000 | 0x100));
        protected override void WndProc(ref Message message)
        {
            if (message.Msg == Query && AnswersQuery && Drawing) message.Result = new IntPtr(1);
            else base.WndProc(ref message);
        }
        public void Dispose() { if (Handle != IntPtr.Zero) ReleaseHandle(); }
    }
}
