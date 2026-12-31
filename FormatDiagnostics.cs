using System;
using System.Text;
using HopperFormat.Layout;

namespace HopperFormat
{
    internal enum FormatCommand { Selection, AllGroups, Shortcut }
    internal enum FormatStage { Preflight, Capture, Solve, CheckWires, Apply }
    internal enum FormatOutcome { Error, NotReady, Busy, NoTargets, Refused, RolledBack, RestoreFailed, NoChanges, Applied }

    // One attempt, held in memory. Keep this allowlist separate from the local
    // log: even seemingly harmless host messages can contain arbitrary user text.
    internal sealed class FormatDiagnostics
    {
        internal readonly FormatCommand Command;
        internal FormatStage Stage;
        internal FormatOutcome Outcome = FormatOutcome.Error;
        internal FailureKind Failure, FirstInnerFailure;
        internal GroupMembership.SharedObject FirstOverlap;
        internal int Groups, OverlappingGroups, LockedGroups, CyclicGroups;
        internal int? Candidates, Objects, Wires, SkippedGroups, CaptureWarnings;
        internal int AppliedMoves, ResizedPanels;
        internal BackwardWireCounts? Backward;
        private int planned, rounds, dissolved, noteOverlaps;
        private bool unstable, wireFallback, solved;

        internal FormatDiagnostics(FormatCommand command) => Command = command;

        internal void CheckGroup(FailureKind issue, GroupMembership.SharedObject shared = GroupMembership.SharedObject.None)
        {
            Groups++;
            if (FirstOverlap == GroupMembership.SharedObject.None) FirstOverlap = shared;
            if (issue == FailureKind.Overlap) OverlappingGroups++;
            if (issue == FailureKind.Locked) LockedGroups++;
            if (issue == FailureKind.MembershipCycle) CyclicGroups++;
        }

        internal void NoTargets()
        {
            Outcome = FormatOutcome.NoTargets;
            if (OverlappingGroups > 0) Failure = FailureKind.Overlap;
            else if (CyclicGroups > 0) Failure = FailureKind.MembershipCycle;
            else if (LockedGroups > 0) Failure = FailureKind.Locked;
            else if (FirstInnerFailure != FailureKind.None) Failure = FirstInnerFailure;
        }

        internal void RecordLayout(Result result)
        {
            if (!result.Success)
            {
                if (result.FailureKind == FailureKind.NoTargets) NoTargets();
                else
                {
                    Outcome = FormatOutcome.Refused;
                    Failure = result.FailureKind == FailureKind.None ? FailureKind.Other : result.FailureKind;
                }
                return;
            }
            solved = true;
            planned = result.Moves.Count;
            rounds = result.Rounds;
            dissolved = result.DissolvedCount;
            unstable = result.Unstable;
            noteOverlaps = result.NoteOverlaps;
            wireFallback = result.WireFallback;
        }

        internal string Report()
        {
            var text = new StringBuilder("HopperFormat diagnostics v1").AppendLine();
            void Line(FormattableString line) => text.AppendLine(FormattableString.Invariant(line));
            Line($"Version={typeof(FormatDiagnostics).Assembly.GetName().Version}");
            Line($"Command={Command}");
            Line($"Stage={Stage}");
            Line($"Outcome={Outcome}");
            Line($"Failure={(Outcome == FormatOutcome.Error ? FailureKind.Other : Failure)}");
            if (FirstOverlap != GroupMembership.SharedObject.None) Line($"FirstOverlap={FirstOverlap}");
            if (Command == FormatCommand.AllGroups)
            {
                Line($"GroupsChecked={Groups}");
                Line($"OverlappingGroups={OverlappingGroups}");
                Line($"LockedGroups={LockedGroups}");
                Line($"CyclicGroups={CyclicGroups}");
                if (SkippedGroups.HasValue) Line($"SkippedGroups={SkippedGroups}");
                if (FirstInnerFailure != FailureKind.None) Line($"FirstInnerFailure={FirstInnerFailure}");
            }
            if (Candidates.HasValue) Line($"SelectionCandidates={Candidates}");
            if (Objects.HasValue) Line($"CapturedObjects={Objects}");
            if (Wires.HasValue) Line($"Wires={Wires}");
            if (CaptureWarnings.HasValue) Line($"CaptureWarnings={CaptureWarnings}");
            if (solved)
            {
                Line($"Rounds={rounds}");
                Line($"Unstable={unstable}");
                Line($"DissolvedGroups={dissolved}");
                Line($"NoteOverlaps={noteOverlaps}");
                Line($"WireFallback={wireFallback}");
                Line($"PlannedMoves={planned}");
            }
            if (Backward is BackwardWireCounts counts)
            {
                Line($"BackwardBefore={counts.Before}");
                Line($"BackwardAfter={counts.After}");
                Line($"BackwardCreated={counts.Created}");
            }
            if (Outcome != FormatOutcome.RestoreFailed && !(Outcome == FormatOutcome.Error && Stage == FormatStage.Apply))
            {
                Line($"AppliedMoves={AppliedMoves}");
                Line($"ResizedPanels={ResizedPanels}");
            }
            return text.ToString();
        }
    }
}
