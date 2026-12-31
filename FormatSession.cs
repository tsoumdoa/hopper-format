using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows.Forms;
using Grasshopper;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Hopper.CanvasInput;
using HopperFormat.Layout;

namespace HopperFormat
{
    internal sealed class FormatSession : IDisposable
    {
        private const int MinimumTapWindowMilliseconds = 650;
        private HopperFormatComponent _owner;
        private GH_Document _document;
        private GH_Canvas _canvas;
        private IDisposable _shortcut;
        private FeedbackPill _pill;
        private bool _pillDisabled;
        private readonly Func<GH_Canvas, Action<string, Action>, FeedbackPill> _pillFactory;
        private readonly Func<Snapshot, Result> _solve;
        private readonly Func<HierarchySnapshot, Result> _solveHierarchy;
        private bool _trackingCanvas, _running, _keyDown;
        private long? _firstTap;
        private Options _options = new Options();
        private readonly List<string> _log = new List<string>();
        private readonly List<string> _detail = new List<string>();

        internal string Status { get; private set; } = "Select components to format";
        internal int LastMoves { get; private set; }
        internal FormatDiagnostics Diagnostics { get; private set; }
        internal IEnumerable<string> Log(bool debug) => debug ? _log.Concat(_detail) : _log;

        internal FormatSession(Func<GH_Canvas, Action<string, Action>, FeedbackPill> pillFactory = null,
            Func<Snapshot, Result> solve = null, Func<HierarchySnapshot, Result> solveHierarchy = null)
        {
            _pillFactory = pillFactory ?? ((canvas, guard) => new FeedbackPill(canvas, guard));
            _solve = solve ?? LayoutSolver.Solve;
            _solveHierarchy = solveHierarchy ?? HierarchySolver.Solve;
        }

        internal void Configure(HopperFormatComponent owner, GH_Document document, Options options) => Guard("Configure", () =>
        {
            _owner = owner;
            _document = document;
            _options = options;
            if (!_trackingCanvas)
            {
                Instances.CanvasCreated += OnCanvasCreated;
                Instances.CanvasDestroyed += OnCanvasDestroyed;
                _trackingCanvas = true;
            }
            WireCanvas(Instances.ActiveCanvas);
        });

        private void OnCanvasCreated(GH_Canvas canvas) => Guard("Canvas created", () => WireCanvas(canvas));
        private void OnCanvasDestroyed(GH_Canvas canvas) => Guard("Canvas destroyed", () =>
        {
            if (ReferenceEquals(canvas, _canvas)) UnwireCanvas();
        });

        private void WireCanvas(GH_Canvas canvas)
        {
            if (ReferenceEquals(canvas, _canvas)) return;
            UnwireCanvas();
            if (canvas == null || canvas.IsDisposed) return;
            _canvas = canvas;
            _canvas.DocumentChanged += OnDocumentChanged;
            _canvas.LostFocus += OnReset;
            _canvas.MouseDown += OnMouseReset;
            _canvas.MouseWheel += OnMouseReset;
            _canvas.Disposed += OnCanvasDisposed;
            _shortcut = CanvasShortcutHook.Attach(canvas, Keys.F, CanCaptureShortcut, Dispatch,
                () => Guard("Shortcut reset", ResetTaps));
            try { if (!_pillDisabled) _pill = _pillFactory(canvas, GuardPill); }
            catch (Exception error) { _log.Add($"Feedback pill: {error}"); }
        }

        private void UnwireCanvas()
        {
            ResetTaps();
            try { _shortcut?.Dispose(); }
            finally
            {
                _shortcut = null;
                Guard("Feedback dispose", () => _pill?.Dispose(), true);
                _pill = null;
                if (_canvas != null)
                {
                    _canvas.DocumentChanged -= OnDocumentChanged;
                    _canvas.LostFocus -= OnReset;
                    _canvas.MouseDown -= OnMouseReset;
                    _canvas.MouseWheel -= OnMouseReset;
                    _canvas.Disposed -= OnCanvasDisposed;
                    _canvas = null;
                }
            }
        }

        private void OnCanvasDisposed(object sender, EventArgs e) => Guard("Canvas disposed", UnwireCanvas);
        private void OnDocumentChanged(object sender, GH_CanvasDocumentChangedEventArgs e) => Guard("Canvas document changed", () =>
        {
            ResetTaps();
            GuardPill("Feedback hide", () => _pill?.Hide());
        });
        private void OnReset(object sender, EventArgs e) => Guard("Canvas focus", ResetTaps);
        private void OnMouseReset(object sender, MouseEventArgs e) => Guard("Canvas mouse", ResetTaps);
        private void ResetTaps() { _firstTap = null; _keyDown = false; }

        private bool CurrentCanvasDocument => _canvas != null && !_canvas.IsDisposed
            && ReferenceEquals(_canvas, Instances.ActiveCanvas) && ReferenceEquals(_canvas.Document, _document);

        private bool CanCaptureShortcut(Keys key)
        {
            bool eligible = false;
            Guard("Shortcut eligibility", () =>
            {
                var scope = key == Keys.F && _owner != null && _owner.SessionEligible
                && CurrentCanvasDocument && !_running && _canvas.Enabled && _canvas.Visible && _canvas.Focused
                && _canvas.ModifiersEnabled && Control.ModifierKeys == Keys.None && Control.MouseButtons == MouseButtons.None
                && !_canvas.IsActiveInteraction && !_canvas.IsActiveWidget && !_canvas.IsActiveObject
                && GH_Canvas.NavigationPanLeft != key && GH_Canvas.NavigationPanRight != key
                && GH_Canvas.NavigationPanUp != key && GH_Canvas.NavigationPanDown != key
                && GH_Canvas.NavigationZoomIn != key && GH_Canvas.NavigationZoomOut != key
                && !CanvasShortcutHook.HasReservedShortcut(_canvas, key);
                if (!scope) return;
                var selected = _document.SelectedObjects().ToArray();
                var roots = selected.Length == 0 ? GroupMembership.TopLevelGroups(_document) : null;
                eligible = roots != null ? roots.Any(g => !GroupMembership.IsLocked(g))
                    : selected.Any(o => SelectionSnapshot.IsNode(o) || o is Grasshopper.Kernel.Special.GH_Group);
                if (!eligible)
                {
                    // Hint only: eligibility checks must preserve the last run's outputs.
                    Diagnostics = new FormatDiagnostics(roots == null ? FormatCommand.Selection : FormatCommand.AllGroups);
                    if (roots != null)
                    {
                        foreach (var root in roots) Diagnostics.CheckGroup(FailureKind.Locked);
                        if (roots.Length == 0 && _document.Objects.OfType<Grasshopper.Kernel.Special.GH_Group>().Any())
                            Diagnostics.Failure = FailureKind.MembershipCycle;
                    }
                    Diagnostics.NoTargets();
                    ShowPill(selected.Length == 0 ? "No groups to format" : "Select components to format");
                }
            }, false, shortcut: true);
            return eligible;
        }

        private void Dispatch(Keys key, bool down) => Guard("Shortcut dispatch", () =>
        {
            if (!down) { _keyDown = false; return; }
            if (_keyDown) return;
            _keyDown = true;
            var timestamp = Stopwatch.GetTimestamp();
            if (!_firstTap.HasValue || (timestamp - _firstTap.Value) * 1000.0 / Stopwatch.Frequency
                > Math.Max(MinimumTapWindowMilliseconds, SystemInformation.DoubleClickTime))
            {
                var selected = _document.SelectedObjects();
                if (selected.Count == 0)
                {
                    var preview = new FormatDiagnostics(FormatCommand.AllGroups);
                    int count = FormatAllCapture.EligibleCount(_document, preview);
                    if (count == 0)
                    {
                        _firstTap = null;
                        Diagnostics = preview;
                        preview.NoTargets();
                        ShowPill(preview.OverlappingGroups > 0
                            ? "Overlapping membership · use Format all groups for details" : "No groups to format");
                        return;
                    }
                    _firstTap = Stopwatch.GetTimestamp();
                    ShowPill($"Format all groups ({count}) · tap F again");
                }
                else
                {
                    _firstTap = timestamp;
                    Show($"Format selection ({selected.Count(o => SelectionSnapshot.IsNode(o) || o is Grasshopper.Kernel.Special.GH_Group)} objects) · tap F again");
                }
                return;
            }
            _firstTap = null;
            if (_document.SelectedObjects().Count == 0) RunAll(); else Run();
        }, false, shortcut: true);

        internal void Run() => Run(false);
        internal void RunAll() => Run(true);

        private void Run(bool formatAll) => Guard(formatAll ? "Format all groups" : "Format selection", () =>
        {
            ResetTaps();
            if (_running) return;
            var report = Diagnostics = new FormatDiagnostics(formatAll ? FormatCommand.AllGroups : FormatCommand.Selection);
            void NotReady(string message) { report.Outcome = FormatOutcome.NotReady; Show(message); }
            if (_owner == null) { NotReady("Formatter is not attached to a document"); return; }
            if (!_owner.SessionEligible) { NotReady("Formatter is disabled"); return; }
            if (!CurrentCanvasDocument) { NotReady("Open this document's canvas to format"); return; }
            if (_document.SolutionState == GH_ProcessStep.Process)
            {
                report.Outcome = FormatOutcome.Busy;
                Show("Wait for the current solution to finish");
                return;
            }
            _running = true;
            LastMoves = 0;
            _log.Clear();
            _detail.Clear();
            try
            {
                report.Stage = FormatStage.Capture;
                FormatAllCapture all = null;
                SelectionSnapshot capture = null;
                Result result;
                if (formatAll)
                {
                    all = FormatAllCapture.Capture(_document, _options, report);
                    _log.AddRange(all.Log);
                    report.Objects = all.Objects.Count;
                    report.Wires = all.Snapshot.Wires.Count;
                    report.CaptureWarnings = all.Log.Count;
                    report.Stage = FormatStage.Solve;
                    var outcome = FormatAllSolver.Solve(all.Snapshot);
                    result = outcome.Layout;
                    report.SkippedGroups = outcome.Skipped;
                    report.FirstInnerFailure = outcome.FirstInnerFailure;
                }
                else
                {
                    capture = SelectionSnapshot.Capture(_document, _options);
                    _log.AddRange(capture.Skipped);
                    report.Candidates = capture.CandidateIds.Count;
                    report.CaptureWarnings = capture.Skipped.Count;
                    if (capture.Diagnostic != null)
                    {
                        report.Outcome = FormatOutcome.Refused;
                        report.Failure = capture.Failure;
                        report.FirstOverlap = capture.Shared;
                        Finish(capture.Diagnostic);
                        return;
                    }
                    report.Objects = capture.Objects.Count;
                    report.Wires = capture.Snapshot.Edges.Count + capture.Snapshot.Inbound.Count + capture.Snapshot.Outbound.Count;
                    var locked = capture.Membership.LockedDiagnostic(capture.CandidateIds);
                    if (locked != null)
                    {
                        report.Outcome = FormatOutcome.Refused;
                        report.Failure = FailureKind.Locked;
                        Finish(locked);
                        return;
                    }
                    if (capture.Objects.Count == 0) { report.NoTargets(); Finish("Select components to format"); return; }
                    report.Stage = FormatStage.Solve;
                    result = capture.Hierarchy == null ? _solve(capture.Snapshot) : _solveHierarchy(capture.Hierarchy);
                }
                report.RecordLayout(result);
                AppendLog(result);
                if (!result.Success) { Finish(result.Diagnostic); return; }
                report.Stage = FormatStage.CheckWires;
                all?.IncludeSatellites(result);
                var objects = all?.Objects ?? capture.Objects;
                var panelSizes = capture?.PanelSizes;
                var backward = BackwardWireCapture.Count(all?.Snapshot.Wires ?? BackwardWireCapture.Capture(_document),
                    result.Moves, objects, panelSizes);
                report.Stage = FormatStage.Apply;
                if (FormatApplier.Apply(_document, result.Moves, objects, out var status, formatAll || capture.ContainsGroups,
                    formatAll, all?.Membership ?? capture.Membership, report, panelSizes))
                {
                    report.AppliedMoves = LastMoves = result.Moves.Count;
                    report.ResizedPanels = panelSizes?.Count ?? 0;
                    report.Outcome = LastMoves > 0 || report.ResizedPanels > 0 ? FormatOutcome.Applied : FormatOutcome.NoChanges;
                    report.Backward = backward;
                    if (report.SkippedGroups > 0) status += $" ({report.SkippedGroups} skipped)";
                    if (result.Unstable) status += " (not fully settled, FF again may adjust)";
                    status = ReportBackward(status, backward);
                }
                Finish(status);
            }
            finally { _running = false; }
        });

        private void AppendLog(Result result)
        {
            var notices = result.Notices.Count > 0 ? new HashSet<string>(result.Notices) : null;
            foreach (var line in result.Log)
            {
                if (notices?.Contains(line) == true) _log.Add(line);
                else _detail.Add(line);
            }
        }

        private void Finish(string status)
        {
            _log.Insert(0, status);
            if (Diagnostics.Failure == FailureKind.Overlap || Diagnostics.OverlappingGroups > 0)
                _log.Add("Overlapping membership means unrelated groups share an object. Check group membership or select just the nodes to format.");
            Show(status);
        }

        private string ReportBackward(string status, BackwardWireCounts counts)
        {
            _log.Add($"Backward wires: {counts.Before} -> {counts.After}" +
                (counts.Created > 0 ? $" ({counts.Created} new)" : string.Empty));
            return status + (counts.Created > 0 ? $" · {counts.Created} new backward wire(s)" : string.Empty);
        }

        private void Show(string status)
        {
            Status = status;
            ShowPill(status);
            _owner?.ScheduleOutputRefresh();
        }

        private void ShowPill(string status)
        {
            if (!_pillDisabled && CurrentCanvasDocument)
                GuardPill("Feedback show", () => _pill?.Show(status));
        }

        private void GuardPill(string where, Action action)
        {
            if (!_pillDisabled) Guard(where, action, true);
        }

        internal void Guard(string where, Action action) => Guard(where, action, false);

        private void Guard(string where, Action action, bool fromPill, bool shortcut = false)
        {
            try { action(); }
            catch (Exception error)
            {
                if (shortcut) Diagnostics = new FormatDiagnostics(FormatCommand.Shortcut);
                if (fromPill)
                {
                    _pillDisabled = true;
                    try { _pill?.Disable(); }
                    catch (Exception) { /* Keep the original pill error if disabling also fails. */ }
                }
                ResetTaps();
                _running = false;
                LastMoves = 0;
                Status = "Error - see Log";
                _log.Add($"{where}: {error}");
                try { if (!fromPill) ShowPill(Status); }
                catch (Exception) { /* Reporting must not escape a host callback. */ }
                try { _owner?.ScheduleOutputRefresh(); }
                catch (Exception) { /* The Log output retains the original exception. */ }
            }
        }

        public void Dispose() => Guard("Dispose", () =>
        {
            try { UnwireCanvas(); }
            finally
            {
                if (_trackingCanvas)
                {
                    Instances.CanvasCreated -= OnCanvasCreated;
                    Instances.CanvasDestroyed -= OnCanvasDestroyed;
                    _trackingCanvas = false;
                }
                _owner = null;
                _document = null;
                Diagnostics = null;
            }
        });
    }
}
