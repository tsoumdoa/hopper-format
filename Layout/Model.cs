using System;
using System.Collections.Generic;

namespace HopperFormat.Layout
{
    public readonly struct Padding
    {
        public readonly double Left, Top, Right, Bottom;
        public Padding(double left, double top, double right, double bottom)
        { Left = left; Top = top; Right = right; Bottom = bottom; }
    }

    public readonly struct Box
    {
        public readonly double X, Y, Width, Height;
        public double Right => X + Width;
        public double Bottom => Y + Height;
        public Box(double x, double y, double width, double height)
        { X = x; Y = y; Width = width; Height = height; }
    }

    public readonly struct Vec2
    {
        public readonly double X, Y;
        public Vec2(double x, double y) { X = x; Y = y; }
    }

    public enum NodeKind { Component, Param, Panel, Group }

    public sealed class Node
    {
        public Guid Id { get; set; }
        public string Label { get; set; } = string.Empty;
        public NodeKind Kind { get; set; } = NodeKind.Component;
        public Vec2 CurrentTop { get; set; }
        public Vec2 PivotOffset { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        // Size on the canvas before formatting, when a panel is about to be resized.
        public Vec2? CurrentSize { get; set; }
        // Clearance beyond the alignment box; never changes its alignment edges.
        public Padding Reserve { get; set; }
        // Tag-only labels reserve their whole group box, with ordinary node gaps.
        // This changes clearance spacing, not group alignment or wire semantics.
        public bool NodeGaps { get; set; }
        public bool Widget { get; set; }
        // A group unit standing in for one labelled param: it ranks like that param
        // (output params go to the last column) while reserving its whole box.
        public bool ParamRole { get; set; }
        // Distance from the box's left edge to the right edge columns align on.
        // Zero means the box's own right edge. A labelled node aligns on its own
        // footprint, so a wide note does not push its column-mates sideways.
        public double AlignRight { get; set; }
        public Vec2[] Inputs { get; set; } = Array.Empty<Vec2>();
        public Vec2[] Outputs { get; set; } = Array.Empty<Vec2>();
    }

    public sealed class Edge
    {
        public Guid From { get; set; }
        public int FromPort { get; set; }
        public Guid To { get; set; }
        public int ToPort { get; set; }
    }

    public sealed class ExternalInbound
    {
        public Guid Node { get; set; }
        public int Port { get; set; }
        public double SourceGripY { get; set; }
        public double? SourceGripX { get; set; }
        public Guid SourceObjectId { get; set; }
    }

    public sealed class ExternalOutbound
    {
        public Guid Node { get; set; }
        public int Port { get; set; }
        public double TargetGripY { get; set; }
        public double? TargetGripX { get; set; }
        public Guid TargetObjectId { get; set; }
    }

    public sealed class Options
    {
        public double GapX { get; set; } = 24;
        public double GapY { get; set; } = 16;
        public double StackGap { get; set; } = 6;
        public double GroupGapX { get; set; } = 36;
        public double GroupGapY { get; set; } = 28;
        public bool ReturnConstraint { get; set; } = true;

        internal Options InsideGroup()
        {
            var inner = (Options)MemberwiseClone();
            inner.GroupGapX = GapX;
            inner.GroupGapY = GapY;
            return inner;
        }
    }

    public sealed class Snapshot
    {
        public IReadOnlyList<Node> Nodes { get; set; } = Array.Empty<Node>();
        public IReadOnlyList<Edge> Edges { get; set; } = Array.Empty<Edge>();
        public IReadOnlyList<ExternalInbound> Inbound { get; set; } = Array.Empty<ExternalInbound>();
        public IReadOnlyList<ExternalOutbound> Outbound { get; set; } = Array.Empty<ExternalOutbound>();
        public Options Options { get; set; } = new Options();
    }

    public sealed class Move
    {
        public Guid Id { get; set; }
        public Vec2 Pivot { get; set; }
    }

    public enum FailureKind
    {
        None, Overlap, Locked, Other, MembershipCycle, WireCycle, WireLimit,
        InvalidGaps, InvalidInput, NoTargets, PivotMismatch, UndoRejected, SizeMismatch
    }

    public sealed class Result
    {
        public bool Success { get; set; }
        public FailureKind FailureKind { get; set; }
        public string Diagnostic { get; set; } = string.Empty;
        public Vec2 Anchor { get; set; }
        public IReadOnlyDictionary<Guid, Vec2> Tops { get; set; } = new Dictionary<Guid, Vec2>();
        public IReadOnlyDictionary<Guid, Box> GroupBoxes { get; set; } = new Dictionary<Guid, Box>();
        // Hierarchy layout envelopes, separate from the predicted raw GH boxes.
        internal IReadOnlyDictionary<Guid, Box> GroupFootprints { get; set; } = new Dictionary<Guid, Box>();
        internal int IslandCount { get; set; }
        public int Rounds { get; set; }
        public IReadOnlyList<Move> Moves { get; set; } = Array.Empty<Move>();
        public IReadOnlyList<string> Log { get; set; } = Array.Empty<string>();
        // User-facing entries, carried alongside the complete debug log.
        public IReadOnlyList<string> Notices { get; set; } = Array.Empty<string>();
        public int DissolvedCount { get; set; }
        internal int NoteOverlaps { get; set; }
        internal bool WireFallback { get; set; }
        public IReadOnlyDictionary<Guid, int> Ranks { get; set; } = new Dictionary<Guid, int>();
        public int CrossingsBefore { get; set; }
        public int CrossingsAfter { get; set; }
        public bool Unstable { get; set; }
    }
}

