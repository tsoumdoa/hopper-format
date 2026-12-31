// Minimal host contracts for testing the adapters without loading Rhino.
// The plugin itself compiles separately against the real Grasshopper package.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Grasshopper.Kernel.Undo;
using Grasshopper.Kernel.Undo.Actions;

namespace Grasshopper.Kernel
{
    internal static class GH_FontServer
    {
        internal static object StandardAdjusted { get; } = new object();
        internal static int Measurements;
        internal static Size MeasureString(string text, object font, float width = int.MaxValue)
        {
            Measurements++;
            var lines = text.ReplaceLineEndings("\n").Split('\n');
            int cell = font is int pixels ? pixels : 7;
            int rows = lines.Sum(line => Math.Max(1, (int)Math.Ceiling(line.Length * cell / (double)width)));
            return new Size(lines.Max(line => line.Length) * cell, rows * (cell + 6));
        }
    }
    internal enum GH_ProcessStep { PreProcess, Process, PostProcess }
    internal enum GH_ParamKind { input, output, floating }
    internal interface IGH_DocumentObject
    {
        Guid InstanceGuid { get; }
        string Name { get; }
        string NickName { get; }
        TestAttributes Attributes { get; }
        void CreateAttributes();
    }
    internal interface IGH_Param : IGH_DocumentObject
    {
        GH_ParamKind Kind { get; }
        int SourceCount { get; }
        List<IGH_Param> Sources { get; }
        List<IGH_Param> Recipients { get; }
    }
    internal interface IGH_Component : IGH_DocumentObject { TestParams Params { get; } }

    internal class TestAttributes
    {
        internal IGH_DocumentObject DocObject;
        internal TestAttributes Top;
        internal TestAttributes GetTopLevel => Top ?? this;
        internal PointF InputGrip, OutputGrip;
        internal RectangleF Bounds;
        internal int Expirations, Layouts;
        internal Func<PointF, PointF> TransformPivot;
        internal Action OnLayout;
        private PointF _pivot;
        internal PointF Pivot { get => _pivot; set => _pivot = TransformPivot == null ? value : TransformPivot(value); }
        internal void ExpireLayout() => Expirations++;
        internal void PerformLayout() { Layouts++; OnLayout?.Invoke(); }
    }

    internal class TestObject : IGH_DocumentObject
    {
        public Guid InstanceGuid { get; } = Guid.NewGuid();
        public string Name { get; set; } = "Object";
        public string NickName { get; set; } = "Object";
        public TestAttributes Attributes { get; protected set; }
        internal void ClearAttributes() => Attributes = null;
        internal SizeF Size = new SizeF(80, 40);
        internal PointF InitialPivot = new PointF(20, 30);
        internal PointF Offset = new PointF(7, 9);
        internal virtual void Layout()
        {
            var pivot = Attributes.Pivot;
            Attributes.Bounds = new RectangleF(pivot.X - Offset.X, pivot.Y - Offset.Y, Size.Width, Size.Height);
            Attributes.InputGrip = new PointF(Attributes.Bounds.Left - 2, Attributes.Bounds.Top + 11);
            Attributes.OutputGrip = new PointF(Attributes.Bounds.Right + 3, Attributes.Bounds.Top + 13);
        }
        public virtual void CreateAttributes()
        {
            Attributes = new TestAttributes { DocObject = this, Pivot = InitialPivot, OnLayout = Layout };
        }
    }

    internal sealed class TestParams
    {
        internal readonly List<IGH_Param> Input = new List<IGH_Param>();
        internal readonly List<IGH_Param> Output = new List<IGH_Param>();
    }

    internal class TestComponent : TestObject, IGH_Component
    {
        public TestParams Params { get; } = new TestParams();
        internal TestComponent(int inputs = 1, int outputs = 1)
        {
            for (int i = 0; i < inputs; i++) Params.Input.Add(new TestParam { Owner = this, Kind = GH_ParamKind.input });
            for (int i = 0; i < outputs; i++) Params.Output.Add(new TestParam { Owner = this, Kind = GH_ParamKind.output });
        }
        public override void CreateAttributes()
        {
            base.CreateAttributes();
            foreach (var param in Params.Input.Concat(Params.Output).Cast<TestParam>())
            {
                param.CreateAttributes();
                param.Attributes.Top = Attributes;
            }
        }
        internal override void Layout()
        {
            base.Layout();
            for (int i = 0; i < Params.Input.Count; i++)
                Params.Input[i].Attributes.InputGrip = new PointF(Attributes.Bounds.Left - 5, Attributes.Bounds.Top + 10 + 15 * i);
            for (int i = 0; i < Params.Output.Count; i++)
                Params.Output[i].Attributes.OutputGrip = new PointF(Attributes.Bounds.Right + 6, Attributes.Bounds.Top + 12 + 15 * i);
        }
    }

    internal class TestParam : TestObject, IGH_Param
    {
        internal TestComponent Owner;
        public GH_ParamKind Kind { get; set; } = GH_ParamKind.floating;
        public int SourceCount => Sources.Count;
        public List<IGH_Param> Sources { get; } = new List<IGH_Param>();
        public List<IGH_Param> Recipients { get; } = new List<IGH_Param>();
        public override void CreateAttributes()
        {
            // A direct call creates floating attributes, even for component ports.
            base.CreateAttributes();
        }
        internal static void Connect(IGH_Param source, IGH_Param target)
        {
            source.Recipients.Add(target);
            target.Sources.Add(source);
        }
    }

    internal sealed class GH_Document
    {
        internal bool IsModified;
        internal void Modified() => IsModified = true;
        internal bool FailSolutionState;
        internal GH_ProcessStep SolutionState => FailSolutionState
            ? throw new InvalidOperationException("injected solution state failure") : GH_ProcessStep.PostProcess;
        internal bool FailSelection;
        internal readonly List<IGH_DocumentObject> Objects = new List<IGH_DocumentObject>();
        internal readonly List<IGH_DocumentObject> Selection = new List<IGH_DocumentObject>();
        internal readonly TestUndo UndoUtil = new TestUndo();
        internal List<IGH_DocumentObject> SelectedObjects()
        {
            if (FailSelection) throw new InvalidOperationException("injected selection failure");
            foreach (var group in Objects.OfType<Grasshopper.Kernel.Special.GH_Group>()) group.Document = this;
            return Selection.ToList();
        }
    }
    internal sealed class TestUndo
    {
        internal int Creates;
        internal bool Reject;
        internal Action OnRecord;
        internal readonly List<GH_UndoRecord> Records = new List<GH_UndoRecord>();
        internal Guid RecordEvent(GH_UndoRecord record)
        {
            Creates++;
            OnRecord?.Invoke();
            if (Reject) return Guid.Empty;
            Records.Add(record);
            return Guid.NewGuid();
        }
    }
}

namespace Grasshopper.Kernel.Undo
{
    internal class GH_UndoRecord(string name)
    {
        internal string Name => name;
        internal readonly Dictionary<IGH_DocumentObject, PointF> Before = new();
        internal readonly List<GH_LayoutAction> Layouts = new();
        private readonly List<GH_ObjectUndoAction> actions = new();
        internal void AddAction(GH_ObjectUndoAction action)
        {
            actions.Add(action);
            if (action is GH_LayoutAction layout) Layouts.Add(layout);
            else Before.Add(action.Target, action.Target.Attributes.Pivot);
        }
        internal void Undo(GH_Document doc) { foreach (var action in actions.AsEnumerable().Reverse()) action.Undo(doc); }
        internal void Redo(GH_Document doc) { foreach (var action in actions) action.Redo(doc); }
    }
}

namespace Grasshopper.Kernel.Undo.Actions
{
    internal abstract class GH_ObjectUndoAction(IGH_DocumentObject obj)
    {
        internal IGH_DocumentObject Target => obj;
        internal void Undo(GH_Document doc) => Object_Undo(doc, obj);
        internal void Redo(GH_Document doc) => Object_Redo(doc, obj);
        protected abstract void Object_Undo(GH_Document doc, IGH_DocumentObject target);
        protected virtual void Object_Redo(GH_Document doc, IGH_DocumentObject target) => Object_Undo(doc, target);
    }

    internal class GH_PivotAction(IGH_DocumentObject obj) : GH_ObjectUndoAction(obj)
    {
        private PointF pivot = obj.Attributes.Pivot;
        protected override void Object_Undo(GH_Document doc, IGH_DocumentObject target)
        {
            var a = target.Attributes;
            (a.Pivot, pivot) = (pivot, a.Pivot);
            a.PerformLayout();
        }
    }

    internal class GH_LayoutAction(IGH_DocumentObject obj) : GH_ObjectUndoAction(obj)
    {
        private PointF pivot = obj.Attributes.Pivot;
        private RectangleF bounds = obj.Attributes.Bounds;
        protected override void Object_Undo(GH_Document doc, IGH_DocumentObject target)
        {
            var a = target.Attributes;
            (a.Pivot, pivot) = (pivot, a.Pivot);
            (a.Bounds, bounds) = (bounds, a.Bounds);
            a.PerformLayout();
        }
    }
}

namespace Grasshopper.Kernel.Types
{
    internal sealed class GH_String(string value) { internal string Value => value; }
}

namespace Grasshopper.Kernel.Data
{
    internal sealed class GH_Structure<T>
    {
        internal readonly List<string> Paths = new List<string>();
        internal readonly List<List<T>> Branches = new List<List<T>>();
        internal int PathCount => Paths.Count;
        internal bool IsEmpty => PathCount == 0;
    }
}

namespace Grasshopper.Kernel.Special
{
    internal sealed class GH_PanelAttributes : TestAttributes
    {
        internal int MarginLeft, MarginRight, MarginTop;
        internal Rectangle IndexBounds;
    }

    internal sealed class GH_Panel : TestParam
    {
        internal string UserText = "";
        internal readonly Data.GH_Structure<Types.GH_String> VolatileData = new();
        internal readonly GH_PanelProperties Properties = new();
        internal GH_Panel() { NickName = ""; }
        public override void CreateAttributes()
        {
            Attributes = new GH_PanelAttributes { DocObject = this, Pivot = InitialPivot,
                Bounds = new RectangleF(InitialPivot, Size), OnLayout = Layout };
        }
        internal override void Layout()
        {
            var a = (GH_PanelAttributes)Attributes;
            var b = new RectangleF(a.Pivot, a.Bounds.Size);
            a.Bounds = RectangleF.FromLTRB((float)Math.Floor(b.Left), (float)Math.Floor(b.Top), (float)Math.Floor(b.Right), (float)Math.Floor(b.Bottom));
            a.InputGrip = new PointF(a.Bounds.Left, (float)Math.Floor(a.Bounds.Top + a.Bounds.Height / 2));
            a.OutputGrip = new PointF(a.Bounds.Right, a.InputGrip.Y);
            int count = VolatileData.Branches.Select(branch => branch.Count).DefaultIfEmpty(1).Max();
            int index = Properties.DrawIndices && !(SourceCount == 0 && Properties.Multiline)
                ? GH_FontServer.MeasureString(new string('8', count.ToString().Length), Properties.Font).Width + 5 : 0;
            a.IndexBounds = new Rectangle(0, 0, index, 0);
        }
    }

    internal sealed class GH_PanelProperties
    {
        internal object Font = 7;
        internal bool Multiline = true, Wrap = true, DrawIndices, DrawPaths;
    }

    internal enum GH_GroupBorder { None, Box, Blob, Rectangles }

    internal sealed class GH_Group : Grasshopper.Kernel.TestObject
    {
        private readonly List<Guid> _objectIDs = new List<Guid>();
        internal int ObjectIDReads;
        internal List<Guid> ObjectIDs { get { ObjectIDReads++; return _objectIDs; } }
        internal int CacheExpirations;
        internal Grasshopper.Kernel.GH_Document Document;
        internal float PadLeft = 10, PadTop = 20, PadRight = 12, PadBottom = 14;
        // Blob pads stand in for an outline that bulges past what a parent measures.
        internal GH_GroupBorder Border = GH_GroupBorder.Box;
        internal override void Layout()
        {
            if (Document == null) { base.Layout(); return; }
            var boxes = ContentBoxes(0).ToArray();
            if (boxes.Length == 0) { Attributes.Bounds = RectangleF.Empty; return; }
            var bounds = boxes.Aggregate(RectangleF.Union);
            Attributes.Bounds = RectangleF.FromLTRB(bounds.Left - PadLeft, bounds.Top - PadTop,
                bounds.Right + PadRight, bounds.Bottom + PadBottom);
        }
        // Mirrors Grasshopper: blob children contribute their content, grown 10 per level.
        private IEnumerable<RectangleF> ContentBoxes(float inflate) =>
            Document.Objects.Where(o => ObjectIDs.Contains(o.InstanceGuid) && o.Attributes != null).SelectMany(o =>
                o is GH_Group { Border: GH_GroupBorder.Blob } blob ? blob.ContentBoxes(inflate + 10) :
                o.Attributes.Bounds.IsEmpty ? Enumerable.Empty<RectangleF>() :
                new[] { RectangleF.Inflate(o.Attributes.Bounds, inflate, inflate) });
        internal void ExpireCaches() => CacheExpirations++;
    }
}

namespace Grasshopper
{
    internal static class Instances
    {
        internal static int Redraws;
        internal static Grasshopper.GUI.Canvas.GH_Canvas ActiveCanvas;
        internal static event Action<Grasshopper.GUI.Canvas.GH_Canvas> CanvasCreated;
        internal static event Action<Grasshopper.GUI.Canvas.GH_Canvas> CanvasDestroyed;
        internal static void ChangeCanvas(Grasshopper.GUI.Canvas.GH_Canvas canvas)
        {
            var previous = ActiveCanvas;
            ActiveCanvas = canvas;
            if (previous != null) CanvasDestroyed?.Invoke(previous);
            if (canvas != null) CanvasCreated?.Invoke(canvas);
        }
        internal static void RedrawCanvas() => Redraws++;
    }
}

namespace HopperFormat
{
    internal sealed class HopperFormatComponent : Grasshopper.Kernel.TestComponent
    {
        internal bool SessionEligible = true;
        internal int OutputRefreshes;
        internal void ScheduleOutputRefresh() => OutputRefreshes++;
    }
}

namespace Grasshopper.GUI.Canvas
{
    internal sealed class GH_CanvasDocumentChangedEventArgs : EventArgs { }
    internal sealed class GH_Canvas : System.Windows.Forms.Control
    {
        internal static System.Windows.Forms.Keys NavigationPanLeft = System.Windows.Forms.Keys.None;
        internal static System.Windows.Forms.Keys NavigationPanRight = System.Windows.Forms.Keys.None;
        internal static System.Windows.Forms.Keys NavigationPanUp = System.Windows.Forms.Keys.None;
        internal static System.Windows.Forms.Keys NavigationPanDown = System.Windows.Forms.Keys.None;
        internal static System.Windows.Forms.Keys NavigationZoomIn = System.Windows.Forms.Keys.None;
        internal static System.Windows.Forms.Keys NavigationZoomOut = System.Windows.Forms.Keys.None;
        internal bool ModifiersEnabled = true, IsActiveInteraction, IsActiveWidget, IsActiveObject;
        internal Graphics Graphics;
        internal int Invalidations;
        protected override void OnInvalidated(System.Windows.Forms.InvalidateEventArgs e)
        {
            Invalidations++;
            base.OnInvalidated(e);
        }
        internal event Action<GH_Canvas> CanvasPostPaintOverlay;
        internal event EventHandler<GH_CanvasDocumentChangedEventArgs> DocumentChanged;
        private Grasshopper.Kernel.GH_Document _document;
        internal Grasshopper.Kernel.GH_Document Document
        {
            get => _document;
            set { _document = value; DocumentChanged?.Invoke(this, new GH_CanvasDocumentChangedEventArgs()); }
        }
        internal void PaintOverlay(Graphics graphics)
        {
            Graphics = graphics;
            try { CanvasPostPaintOverlay?.Invoke(this); }
            finally { Graphics = null; }
        }
    }
}
