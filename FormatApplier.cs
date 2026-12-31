using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Undo;
using Grasshopper.Kernel.Undo.Actions;
using HopperFormat.Layout;

namespace HopperFormat
{
    // HopperGroup can read these IDs without a reference to this assembly.
    // Keep the payload on the record so pending moves outside the layout stay independent.
    internal sealed class FormatUndoRecord(string name, Guid[] ids) : GH_UndoRecord(name)
    {
        public Guid[] HopperLayoutObjectIds => (Guid[])ids.Clone();

        // Native pivot and layout swaps leave saved documents clean. Only mark
        // our own changes, including redo (the inverse is the same swap).
        internal sealed class Pivot(IGH_DocumentObject target) : GH_PivotAction(target)
        {
            protected override void Object_Undo(GH_Document doc, IGH_DocumentObject obj)
            {
                var before = obj.Attributes.Pivot;
                base.Object_Undo(doc, obj);
                if (before != obj.Attributes.Pivot) doc.Modified();
            }

            protected override void Object_Redo(GH_Document doc, IGH_DocumentObject obj) => Object_Undo(doc, obj);
        }

        internal sealed class Resize(IGH_DocumentObject target) : GH_LayoutAction(target)
        {
            protected override void Object_Undo(GH_Document doc, IGH_DocumentObject obj)
            {
                var before = (obj.Attributes.Pivot, obj.Attributes.Bounds);
                base.Object_Undo(doc, obj);
                if (before != (obj.Attributes.Pivot, obj.Attributes.Bounds)) doc.Modified();
            }

            protected override void Object_Redo(GH_Document doc, IGH_DocumentObject obj) => Object_Undo(doc, obj);
        }
    }

    internal static class FormatApplier
    {
        internal static bool Apply(GH_Document document, IReadOnlyList<Move> moves,
            IReadOnlyDictionary<Guid, IGH_DocumentObject> objects, out string status, bool containsGroups = false, bool formatAll = false,
            GroupMembership.Index membership = null, FormatDiagnostics diagnostics = null,
            IReadOnlyDictionary<Guid, Size> panelSizes = null)
        {
            status = formatAll ? "Formatted all groups · 0 moves" : "Already formatted";
            int resized = panelSizes?.Count ?? 0;
            if (moves.Count == 0 && resized == 0) return true;

            var targets = moves.ToDictionary(move => move.Id, move => move.Pivot);
            if (resized > 0)
                foreach (var id in panelSizes.Keys)
                {
                    var pivot = objects[id].Attributes.Pivot;
                    targets.TryAdd(id, new Vec2(pivot.X, pivot.Y));
                }
            var originals = targets.Keys.ToDictionary(id => id, id =>
                (objects[id].Attributes.Pivot, objects[id].Attributes.Bounds));
            var groups = (membership ?? new GroupMembership.Index(document)).Ancestors(targets.Keys);
            // A layout action swaps both pivot and bounds on each undo/redo.
            var pivotOnly = targets.Keys.Where(id => panelSizes?.ContainsKey(id) != true).Select(id => objects[id]);
            var record = new FormatUndoRecord(
                formatAll ? "Format all groups" : containsGroups ? "Format groups" : "Format selection", targets.Keys.ToArray());
            foreach (var obj in pivotOnly) record.AddAction(new FormatUndoRecord.Pivot(obj));
            if (resized > 0)
                foreach (var id in panelSizes.Keys) record.AddAction(new FormatUndoRecord.Resize(objects[id]));

            var failure = FailureKind.Other;
            try
            {
                foreach (var (id, target) in targets)
                {
                    var pivot = new PointF((float)target.X, (float)target.Y);
                    SetLayout(objects[id], pivot, panelSizes != null && panelSizes.TryGetValue(id, out var size)
                        ? new RectangleF(pivot, size) : null);
                }
                foreach (var group in groups) group.ExpireCaches();
                foreach (var (id, target) in targets)
                {
                    var attributes = objects[id].Attributes;
                    var pivot = attributes.Pivot;
                    if (Math.Abs(pivot.X - target.X) > 0.01 || Math.Abs(pivot.Y - target.Y) > 0.01
                        || !float.IsFinite(pivot.X) || !float.IsFinite(pivot.Y))
                    {
                        failure = FailureKind.PivotMismatch;
                        throw new InvalidOperationException($"Applied pivot mismatch for '{SelectionSnapshot.Label(objects[id])}'");
                    }
                    if (panelSizes != null && panelSizes.TryGetValue(id, out var size) && attributes.Bounds.Size != size)
                    {
                        failure = FailureKind.SizeMismatch;
                        throw new InvalidOperationException($"Applied size mismatch for '{SelectionSnapshot.Label(objects[id])}'");
                    }
                }
                if (document.UndoUtil.RecordEvent(record) == Guid.Empty)
                {
                    failure = FailureKind.UndoRejected;
                    throw new InvalidOperationException("Grasshopper did not record the format undo event");
                }
            }
            catch (Exception error)
            {
                var failures = new List<string>();
                foreach (var (id, original) in originals)
                    try
                    {
                        bool resize = panelSizes?.ContainsKey(id) == true;
                        SetLayout(objects[id], original.Pivot, resize ? original.Bounds : null);
                        var attributes = objects[id].Attributes;
                        if (attributes.Pivot != original.Pivot || (resize && attributes.Bounds != original.Bounds))
                            throw new InvalidOperationException("Original layout was not restored");
                    }
                    catch (Exception restoreError) { failures.Add($"'{SelectionSnapshot.Label(objects[id])}': {restoreError.Message}"); }
                foreach (var group in groups)
                    try { group.ExpireCaches(); }
                    catch (Exception cacheError) { failures.Add(cacheError.Message); }
                status = "Format failed: " + error.Message;
                if (diagnostics != null)
                {
                    diagnostics.Failure = failure;
                    diagnostics.Outcome = failures.Count == 0 ? FormatOutcome.RolledBack : FormatOutcome.RestoreFailed;
                }
                if (failures.Count > 0) status += "; restore failed: " + string.Join("; ", failures);
                Grasshopper.Instances.RedrawCanvas();
                return false;
            }
            // Recording an undo event does not mark the document modified; without
            // this, closing a saved definition would drop the new layout silently.
            document.Modified();
            status = $"Formatted {(formatAll ? "all groups" : containsGroups ? "groups" : "selection")} · {moves.Count} moves";
            if (resized > 0) status += $" · {resized} panel{(resized == 1 ? "" : "s")} resized";
            Grasshopper.Instances.RedrawCanvas();
            return true;
        }

        private static void SetLayout(IGH_DocumentObject obj, PointF pivot, RectangleF? bounds)
        {
            obj.Attributes.Pivot = pivot;
            if (bounds.HasValue) obj.Attributes.Bounds = bounds.Value;
            obj.Attributes.ExpireLayout();
            obj.Attributes.PerformLayout();
        }
    }
}
