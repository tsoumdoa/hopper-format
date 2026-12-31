<img src="assets/icon.svg" width="64" height="64" alt="HopperFormat">

# HopperFormat

Format the current Grasshopper selection into a left-to-right dataflow. Add a
**Hopper Format** component from **Params > Util**, select components or floating
parameters, focus the canvas, and tap **F twice**. The first tap previews the
selection count; the second formats it. The component's **Format selection**
context-menu item runs the same command.

FF formats selected components and floating parameters, including sliders, panels,
toggles, relays, and opaque clusters. Selected groups include their descendants.
It never selects a containing group or uses a group under the cursor. With nothing
selected, FF formats all top-level groups (see **Format all** below).
Loose scribbles, markup, and the HopperFormat component in a selection are reported in
Log as skipped. Nodes with empty bounds after layout are reported and excluded.
With no formattable selection, Status says `Select components to format`.

Wires determine columns and ordering, including hidden wires. Incoming and outgoing
wires to objects outside the selection provide alignment hints. Widget parameters
without sources stack near their consumers. Option tags other than `[lock]` and
continuous formatting remain deferred.

Inputs sit one column before their first consumer in the selection. This includes
parameters wired from outside and sliders that also feed objects outside.
Floating output parameters with internal sources and no internal consumers share
the island's last column. The solver's loose mode (`Options.ReturnConstraint = false`)
disables this rule and the last-column rule for terminals wired outside.

Select a panel directly to fit it to its text or data. FF and **Format selection**
can grow or shrink it up to 400 × 300 canvas units. Longer lists scroll.
Empty panels and panels still waiting for data keep their size. Selecting only
the containing group leaves panel sizes alone. **Format all** never resizes panels.

Any selected node belonging to a group whose nickname contains **[lock]**,
case-insensitively, blocks the entire run. Membership through nested groups counts.
The diagnostic names the locked group, and nothing moves.

Each run that moves or resizes objects creates **one undo record**, named `Format selection`,
`Format groups` when the selection contains a group, or `Format all groups`.
The formatter checks positions and panel sizes after applying them. If that
fails, it restores the original layout and records no undo event.
A run that changes something also marks the document as modified, so Grasshopper asks to
save it on close. Undo and Redo of a format do the same when they change the layout.
HopperGroup can read the moved and resized object IDs from the undo record, so
formatting a different selection does not accept an unrelated pending move.
An already formatted selection reports `Already formatted` and creates no record.
Status counts resized panels separately from moves. Output updates are scheduled.

## Wires to unselected objects

Formatting keeps wires that leave the selection running left to right. The
formatted result may slide sideways, and one column gap may open by up to 150
units, so that it does not end up behind something that feeds it or ahead of
something it feeds. A wire that already ran right to left is left alone: the
selection never jumps to straighten it. Disconnected pieces of a selection each
keep their own left position. Log reports `Backward wires: before -> after`, and
the pill mentions them only when a run created new ones.

## Formatting groups

Select one or more groups and tap **FF**. One selected group formats its contents
bottom-up. Several groups and loose selected nodes are also arranged by dataflow,
with top-level group boxes separated by 36 units horizontally and 28 vertically.
Inside a group, nested groups use Gap X and Gap Y (24 and 16 by default).
Nested groups move as rigid blocks. Scribbles and markup inside keep their offsets
and translate with their group.

A label group containing exactly one node, transitively, is see-through: its node
uses the ordinary layout rules and its label follows. A single-node group that also
holds a scribble or markup is not see-through: it moves as one block, and its full
visible box, scribble text included, keeps clear of its neighbours. Its node keeps
its usual column and lines up with the other nodes there, so a labelled output
param still sits in the last column alongside unlabelled ones. Unrelated multi-node
groups that share an object block the run. A label can share its node with another
group. Labels attached to different nodes cannot share a note or a note-only
subgroup, since each would move it to a different place. Nested children whose
wires leave and re-enter them are laid out with their parent and logged.
Empty nested groups are ignored, and nodes
with empty bounds are excluded and reported. A selected **[lock]** group,
a node inside one, or a locked descendant blocks formatting without moving anything.

### Group names

Rhino 8 draws a named group's name as a tag above its box. Formatting keeps that tag
clear: gaps above a named group are measured from the top of its tag, and a tag wider
than its group gets the same sideways clearance as the box. Groups still line up by
their box edges, so a named group next to an unnamed one keeps its box top level with
the other. A named single-node group reserves its box and tag, even inside an
unnamed wrapper. It keeps its node's role and the ordinary node gaps. A stack of
named labels sits one node gap (16 units) apart, measured from each tag.
Next to a top-level group the group gaps apply.

## Format all

Clear the selection and tap **FF** to format every top-level group, including label
groups. The first tap previews the eligible group count. Each group formats its
contents independently, then the visible boxes tidy in place: nearby tops and left
edges snap together. Horizontal gaps under 100 units close to 36, and vertical
gaps under 80 close to 28. A gap stays wider where a wire would otherwise run
backward. Larger gaps stay. Only neighbours in the same snapped
row can push right.
All other collisions push the whole row down with clearance, including growth
into objects below it. Column snapping keeps vertical stacks left-aligned.
Name tags count as part of a group's box for clearance, but not for snapping.
When a separate label follows a group's node, its tag and notes also count toward
that group's clearance.
Groups also shift sideways so wires to other groups and to loose objects keep
running left to right. A loose object wired to exactly one group moves along with
that group; every other ungrouped object stays where it is.

Groups whose inner formatting fails are reported in Log and still move as rigid
boxes, with their contents untouched. Only locked groups, groups with conflicting
ownership, and other ungrouped objects (including nodes, notes, markup and
HopperFormat itself) are fixed obstacles. Nested contraction cycles dissolve
instead of skipping their roots. Log includes skipped and dissolved counts.
The component's **Format all groups** menu item runs the same action whatever
is selected. F passes through when the document has no unlocked top-level group.
If every unlocked group fails the membership check, the first tap is consumed
and the pill flags overlapping membership when present. One Undo restores the
entire format-all run.

HopperFormat never changes group membership. If you also use
**HopperGroup**, which works out membership from position, it may re-evaluate moved
objects the next time you drag something. Pressing HopperGroup's **Refresh** is not
needed after formatting: Refresh recalculates membership from position.

## Component

Only one enabled, unlocked HopperFormat component controls each document. Additional
components report that they are inactive; control transfers if the owner is disabled
or removed.

| Input | Default | Meaning |
| --- | --- | --- |
| Enabled | true | Enable the formatter and FF shortcut |
| Gap X | 24 | Horizontal gap between columns, in canvas units |
| Gap Y | 16 | Vertical gap between nodes |
| Stack Gap | 6 | Gap between widgets feeding the same consumer |
| Debug | false | Include solver log lines in Log |

A component already placed in a document keeps its saved Gap X value.
Gaps must be finite and non-negative. Invalid values stop the run with a diagnostic.

| Output | Meaning |
| --- | --- |
| Status | Current prompt or last result |
| Moves | Number of objects moved by the last run |
| Log | Text list of diagnostics and skipped objects, plus solver details with Debug on |

FF is captured only while the canvas is focused and idle, without modifiers or
mouse buttons. Typing, canvas navigation bindings, and menu shortcuts retain their
normal behavior. While a **HopperDraw** tool, draft or text edit is active, F does
nothing in HopperFormat and a pending first tap is dropped. This needs a HopperDraw
version that reports its drawing state; without HopperDraw nothing changes.
Both F taps are consumed; a held key does not count as two taps.

## Troubleshooting and sharing diagnostics

`Overlapping membership` means the same object belongs to groups that would move
it independently. Two group outlines can intersect without causing this error.
For example, put A and B in one group and B and C in another. Selecting even the
first group alone will flag B. To format the nodes without changing membership,
select just the components. To format the groups, remove the conflicting
membership or nest the groups if that matches the intended structure.

With nothing selected, an FF attempt blocked before formatting leaves the previous
Status, Moves and Log in place. Use **Format all groups** to see the affected
groups in the local Log. That command can move any eligible groups.

To report a problem without sending the Grasshopper file, reproduce it, then
right-click the active **Hopper Format** component and choose **Export diagnostics…**.
Save and review the text file before sharing it. Debug can stay off. The report
covers the most recent format attempt, including a blocked shortcut, and is kept
in memory until another attempt or the end of the session. Nothing is uploaded.

The file contains the plugin version, command, stage, outcome and reason codes,
flags and aggregate counts such as affected groups, wires and moves. It omits
names, IDs, script contents, parameter values, coordinates, connections, paths,
exception messages and stack traces. **Keep the ordinary Status and Log private**
when the definition is confidential. Both can include text from the document.

## Requirements

- Rhino **8.20+**, running **.NET 8**, with Grasshopper.
- On Windows, if Rhino runs on .NET Framework, run **SetDotNetRuntime**, choose
  **.NET Core**, and restart Rhino.
- The **FF shortcut is Windows-only**. The **Format selection and Format all groups menu items work
  everywhere** Grasshopper runs on .NET 8.

## Build and test

Use the .NET 8 SDK or newer. The `.slnx` solution requires an SDK with `.slnx`
support (for example .NET 10). Building the project directly does not require it.

```powershell
dotnet build HopperFormat.csproj -c Release
dotnet run --project tests/HopperFormat.SolverTests -c Release
dotnet run --project tests/HopperFormat.ShortcutTests -c Release
```

The plugin builds `bin/Release/net8.0-windows/HopperFormat.gha` and
`bin/Release/net8.0/HopperFormat.gha`. Use the Windows build on Windows and the
plain .NET 8 build on macOS. The shortcut tests require Windows; they use an
off-screen real WinForms control and native window messages without launching Rhino.

`CanvasShortcutHook.cs` is the canonical Windows message handler shared with
HopperGroup. Keep plugin-specific key policy in `CanvasShortcutHook.Policy.cs`.
When updating the handler, copy the canonical file to HopperGroup and run both
Windows shortcut suites.

The solver tests run without Grasshopper or Rhino. They are seeded random
property checks (no overlap, left-to-right wires, idempotent, deterministic, whole
moves) rather than coordinate goldens. The shortcut project also checks apply
rollback and the FF session using small Grasshopper stand-ins; these checks
complement the build against the real Grasshopper SDK.

Run the eight seeded solver benchmarks separately with
`dotnet run -c Release --project tests/HopperFormat.SolverTests -- --benchmark`.
Each CSV row reports the median elapsed time and process-wide allocated bytes
over five runs after warm-up, plus a SHA-256 hash of the warm-up results.
Input generation and hashing are outside the timer. For comparisons, use the
same test sources, runtime and tiered compilation settings for both builds.

To build every project through the solution:

```powershell
dotnet build HopperFormat.slnx -c Release
```

Regenerate the plugin and Yak icons, favicon and GitHub images from
`assets/icon.svg` on Windows with `./tools/GenerateIcon.ps1`.

## Install from Yak

In Rhino 8, run `PackageManager`, search for `hopperformat` and install it.
You can also close Rhino and run the following command.

```text
yak install hopperformat 0.1.5
```

## Install locally

Close Rhino first. From the repository root in **Git Bash on Windows**, build,
test, package, and install locally with:

```bash
./scripts/release-yak.sh 0.1.5 --allow-dirty --install
```

The script replaces an already installed copy of the same version so a rebuilt
package takes effect. `--install` refuses to replace an installed copy while
Rhino is running. Omit `--install` to build the package only, in
`artifacts/yak/`. The script never publishes unless `--push-test` or
`--push-public` is passed; neither push flag can be combined with `--install`.

To install the built package manually from PowerShell, run this command from
the repository root, using the artifact folder as the source:

```powershell
& "C:\Program Files\Rhino 8\System\Yak.exe" install --source "$PWD\artifacts\yak" hopperformat 0.1.5
```

Restart Rhino and open Grasshopper after installation to load the new build.
On Windows, Rhino stores the package under
`%APPDATA%\McNeel\Rhinoceros\packages\8.0\hopperformat`.
To remove it, close Rhino and run `yak uninstall hopperformat`, or use the full
executable path in PowerShell:

```powershell
& "C:\Program Files\Rhino 8\System\Yak.exe" uninstall hopperformat
```

For a manual reinstall of the same version, uninstall it first, then run the
install command again. Restart Rhino afterward.

MIT license, Copyright (c) 2026 AEC Tooling.
