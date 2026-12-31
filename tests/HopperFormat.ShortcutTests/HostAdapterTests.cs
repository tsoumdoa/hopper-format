using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using HopperFormat;
using HopperFormat.Layout;

internal static class HostAdapterTests
{
    private static int _failures;
    internal static int Run()
    {
        Check("Apply snapshots all pivots before writes and records once after group refresh", () =>
        {
            var (document, objects, moves) = ApplyFixture();
            var before = objects.ToDictionary(pair => pair.Key, pair => pair.Value.Attributes.Pivot);
            var child = new GH_Group(); child.ObjectIDs.Add(moves[0].Id);
            var parent = new GH_Group(); parent.ObjectIDs.Add(child.InstanceGuid);
            var unrelated = new GH_Group(); document.Objects.AddRange(new[] { child, parent, unrelated });
            document.UndoUtil.OnRecord = () => Assert(child.CacheExpirations == 1 && parent.CacheExpirations == 1
                && unrelated.CacheExpirations == 0, "undo recorded before affected group caches expired");
            Assert(FormatApplier.Apply(document, moves, objects, out var status) && status == "Formatted selection · 2 moves", "successful apply failed");
            var record = document.UndoUtil.Records.Single();
            Assert(document.UndoUtil.Creates == 1 && record.Name == "Format selection" && record.Before.Count == 2
                && record.Before.All(pair => pair.Value == before[pair.Key.InstanceGuid]), "undo did not snapshot original pivots once");
            Assert(moves.All(move => objects[move.Id].Attributes.Pivot == new PointF((float)move.Pivot.X, (float)move.Pivot.Y)), "emitted pivots were not applied");
        });
        Check("Format undo IDs describe only the moved objects and a redundant swap stays clean", () =>
        {
            var (document, objects, moves) = ApplyFixture();
            var moved = moves[0];
            var target = objects[moved.Id];
            var original = target.Attributes.Pivot;
            Assert(FormatApplier.Apply(document, new[] { moved }, objects, out var status), status);
            var record = document.UndoUtil.Records.Single();
            Assert(record.GetType().FullName == "HopperFormat.FormatUndoRecord"
                && record.GetType().GetProperty("HopperLayoutObjectIds")?.GetValue(record) is Guid[] ids
                && ids.SequenceEqual(new[] { moved.Id }), "HopperGroup cannot identify the affected object");
            target.Attributes.Pivot = original;
            document.IsModified = false;
            record.Undo(document);
            record.Redo(document);
            Assert(!document.IsModified, "an unchanged pivot marked the document modified");
        });
        Check("Pivot mismatch restores every original and records no undo event", () =>
        {
            var (document, objects, moves) = ApplyFixture();
            var before = objects.ToDictionary(pair => pair.Key, pair => pair.Value.Attributes.Pivot);
            objects[moves[1].Id].Attributes.TransformPivot = point => point.X > 100 ? new PointF(point.X + 1, point.Y) : point;
            Assert(!FormatApplier.Apply(document, moves, objects, out var status) && status.Contains("pivot mismatch"), "mismatch was accepted");
            Assert(document.UndoUtil.Records.Count == 0 && objects.All(pair => pair.Value.Attributes.Pivot == before[pair.Key])
                && objects.All(pair => pair.Value.Attributes.Layouts >= 2), "rollback was partial or recorded undo");
        });
        Check("Layout exception restores earlier moves and attempts every remaining restore", () =>
        {
            var (document, objects, moves) = ApplyFixture();
            var before = objects.ToDictionary(pair => pair.Key, pair => pair.Value.Attributes.Pivot);
            var second = objects[moves[1].Id];
            second.Attributes.OnLayout = () => { if (second.Attributes.Pivot.X > 100) throw new InvalidOperationException("injected layout failure"); };
            Assert(!FormatApplier.Apply(document, moves, objects, out var status) && status.Contains("injected layout failure"), "layout exception escaped apply");
            Assert(document.UndoUtil.Records.Count == 0 && objects.All(pair => pair.Value.Attributes.Pivot == before[pair.Key]), "exception left objects moved");
        });
        Check("Restore failure diagnostics omit unknown move count and host errors", () =>
        {
            var (document, objects, moves) = ApplyFixture();
            var report = new FormatDiagnostics(FormatCommand.Selection) { Stage = FormatStage.Apply };
            objects[moves[1].Id].Attributes.OnLayout = () => throw new InvalidOperationException("PRIVATE");
            Assert(!FormatApplier.Apply(document, moves, objects, out var status, diagnostics: report)
                && status.Contains("restore failed"), "restore failure missed");
            var text = report.Report();
            Assert(text.Contains("Outcome=RestoreFailed") && !text.Contains("AppliedMoves") && !text.Contains("PRIVATE"),
                "incorrect move count or leaked error");
        });
        Check("Rejected undo recording rolls pivots back", () =>
        {
            var (document, objects, moves) = ApplyFixture();
            var before = objects.ToDictionary(pair => pair.Key, pair => pair.Value.Attributes.Pivot);
            document.UndoUtil.Reject = true;
            Assert(!FormatApplier.Apply(document, moves, objects, out _) && document.UndoUtil.Records.Count == 0
                && objects.All(pair => pair.Value.Attributes.Pivot == before[pair.Key]), "unrecorded moves survived");
        });
        return _failures + GroupHostTests.Run();
    }

    private static (GH_Document, Dictionary<Guid, IGH_DocumentObject>, List<Move>) ApplyFixture()
    {
        var document = new GH_Document();
        var nodes = new[] { new TestComponent(), new TestComponent() };
        foreach (var node in nodes) { node.CreateAttributes(); document.Objects.Add(node); }
        var objects = nodes.ToDictionary(node => node.InstanceGuid, node => (IGH_DocumentObject)node);
        var moves = nodes.Select((node, i) => new Move { Id = node.InstanceGuid, Pivot = new Vec2(200 + i * 100, 400) }).ToList();
        return (document, objects, moves);
    }
    private static void Check(string name, Action test)
    {
        try { test(); Console.WriteLine("PASS " + name); }
        catch (Exception error) { _failures++; Console.WriteLine("FAIL " + name + ": " + error.Message); }
    }
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
