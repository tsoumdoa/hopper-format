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

internal static class SessionTests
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
        Check(form, "Session guard contains native eligibility errors and can recover", f =>
        {
            f.Document.FailSelection = true; Tap(f.Canvas);
            Assert(f.Session.Status == "Error - see Log" && f.Session.Log(false).Any(line => line.Contains("injected selection failure")),
                "native error escaped or was not reported");
            f.Document.FailSelection = false; Tap(f.Canvas); Tap(f.Canvas);
            Assert(f.Document.UndoUtil.Records.Count == 1, "session failed to recover after guarded error");
        });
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
