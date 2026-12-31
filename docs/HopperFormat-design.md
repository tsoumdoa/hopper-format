# HopperFormat: format a group on demand, read it as a function

Design proposal, revised 2026-11-08. Author: tomoS (aectooling). Status: phase 1 (selection-only FF) and phase 2 (groups, format all) are shipped as 0.1.0-beta.1.

## 1. Thesis

A Grasshopper group should read like one small function: all the logic for one job, packed tight, inputs on the left, result on the right. Today that layout is hand-made and decays with every edit.

HopperFormat is a formatter you run, not a rule that runs itself. Tap **F twice** and the selection, including any selected groups, is re-laid out as a dataflow; with nothing selected, FF formats every group in the document: columns by rank, rows chosen to untangle wires, widgets pressed against their consumers, one undo record. Nothing moves unless you ask.

An explicit trigger is the whole point. A formatter that fires on its own after every drop has to reason about which drag is in progress, which plugin saw the drop first, and whether HopperGroup will read its move as the user leaving a group. A formatter that fires on FF never conflicts with a drag, with HopperGroup, or with HopperDraw, because it runs when nothing else is happening and leaves one clean record behind. Continuous enforcement is kept as a later, opt-in extension, and only after the HopperGroup handshake in section 6 exists.

## 2. Why a new plugin

| Plugin | Derives | From |
|---|---|---|
| HopperGroup | membership | position |
| HopperFormat | position and selected panel size | membership + wires |

These are inverse functions. One plugin owning both would couple a drag handler to a layout solver. Keeping them apart, with no code shared between them, matches how the existing plugins already compose, one concern each.

What it borrows, and from where:

- **HopperGroup**: the canvas shortcut hook (generalised from its G-only message handling), the document session registry, the `[tag]` convention in group nicknames, and the headless regression test style.
- **HopperDraw**: pivot undo actions snapshotted before any move, the component chunk for persistence, and overlay painting and hit-test interception for the collapse horizon.
- **HopperWire**: segment and rectangle intersection helpers, usable in the crossing metric.
- **hoppercode**: the agent's layout rules use 40 px vertically and 50 px between zones. HopperFormat defaults to tighter gaps inside a function. The gap inputs let the two be aligned if that turns out to matter.

## 3. What the user sees

### The FF gesture

Tap F twice with the canvas focused. Same hook, timing window, and feedback pill as GG and DD. With a selection, **the target is exactly the selection.** FF never resolves to an enclosing group or uses the group under the cursor. With nothing selected, it formats all top-level groups and leaves ungrouped objects fixed.

- Selected components and floating params are laid out as one function (phase one).
- Each selected group has its contents formatted bottom-up; two or more selected units (groups or loose nodes) are then arranged by dataflow (5.9).
- With **nothing selected**, FF formats every group in the document ("format all", below).

The pill names the target after the first tap, for example `Format selection (14 objects) · tap F again`. The result is one undo record: `Format selection`, or `Format groups` when the selection contains groups. Groups tagged `[lock]` are never formatted or moved.

### Format all: FF with nothing selected (phase 2)

With **nothing selected**, FF formats every group in the document (5.9.4): each group's contents are formatted, then the groups are tidied in place. Ungrouped objects never move.

- **Gesture** uses the same F double-tap and pill as FF. The first tap names the target before anything moves, e.g. `Format all groups (12) · tap F again`. The count excludes locked groups and groups rejected by the read-only ownership check. The second-tap window begins after counting. Other inner failures remain eligible for rigid tidy. F passes through when the document has no unlocked top-level group. If all unlocked groups are blocked, the first tap is consumed. The pill flags overlapping membership when present and otherwise says `No groups to format`. The hint preserves Status, Moves and Log and schedules no output refresh.
- **Undo:** one record named `Format all groups`, reverted by a single Undo.
- **Menu:** the component menu offers the same action as `Format all groups`, whatever is selected.
- **Hook change:** the F registration now also captures F when the selection is empty. This replaces the earlier F-then-G idea. That idea needed two-key sequences in the shared hook, and clashed with HopperGroup's G whenever something was selected.

### Option tags (in the group nickname, case-insensitive, like `[lock]`)

| Tag | Effect on FF |
|---|---|
| `[keep-order]` | Keep the user's current vertical order inside each column. Crossing reduction is skipped. |
| `[loose]` | Do not pull nodes whose outputs leave the group into the last column. |

Tags only change how FF formats. They never cause formatting on their own.

### Component

`Params > Util > Hopper Format`. Inputs: `Enabled`, `Gap X` (default 24), `Gap Y` (default 16), `Stack Gap` (default 6, between stacked widgets), `Debug`. Outputs: `Status`, `Moves` (last run), `Log`. One active component per document, like HopperGroup. The component also exposes `Format selection` in its menu for people who prefer a click to a gesture.

## 4. Architecture

```text
FF gesture ──► Target + validation ──► Snapshot (plain data) ──► Solver (pure) ──► Apply
                                                                                   │
                                            one undo record, built before any move ◄┘
```

- **Snapshot** turns live document objects into plain records (section 5.1). Nothing after this touches Grasshopper until Apply.
- **Solver** is a pure, deterministic function from snapshot to moves, tested headless like HopperGroup's regression runner.
- **Apply** builds the undo actions, writes pivots and panel sizes, expires layouts and group caches, remeasures, and records.

## 5. The formatting algorithm

A Sugiyama-style layered layout specialised for Grasshopper: columns are dataflow ranks, rows are ordered to reduce crossings, coordinates are chosen to make the main wires as horizontal as the separation constraints allow, and widgets stack against their consumer.

### 5.1 Input model

```text
Node
  id            Guid                         instance guid, or a rigid child group's id
  kind          Component | Param | Relay | Widget | Cluster | RigidGroup
  size          (w, h)                       Attributes.Bounds after a forced layout
  pivotOffset   (dx, dy)                     Pivot - Bounds.TopLeft, measured in this snapshot
  inGrips[]     (x, y) per input port         parameter attributes' InputGrip, relative to Bounds.TopLeft
  outGrips[]    (x, y) per output port        parameter attributes' OutputGrip, relative to Bounds.TopLeft
  currentTop    (x, y)                       Bounds.TopLeft now, for tie-breaks and keep-order

Edge
  from, fromPort, to, toPort                 one edge per wire, never merged

External
  inbound[]   (node, port, sourceGripY, sourceGripX?, sourceObjectId)
  outbound[]  (node, port, targetGripY, targetGripX?, targetObjectId)

Anchor   old content top in Y; each disconnected island retains its own old left edge in X
Gaps     gapX, gapY, stackGap
Options  keepOrder, loose
```

Widget means a parameter with no sources, no owner, and compact attributes: slider, toggle, button, value list, colour swatch, panel used as an input. A panel that has sources is a sink, not a widget. Relays stay as nodes. Clusters are opaque nodes with their outer grips. Grip coordinates are measured, not derived from bounds, because custom attributes do not put grips where right-aligned bounds would.

External grip X is absolute canvas X, measured from the same attributes as Y. It is optional (null means unknown; NaN is also accepted as unknown); infinities are invalid. The object id identifies the outside source or recipient's owning top-level document object, rather than its component port. Omitting X preserves packed geometry; disconnected islands retain their own left edges rather than aligning to one shared left edge. Synthetic boundary records for moving siblings retain only Y; real outside X is usable only in a fixed frame (5.4).

### 5.2 Step 0: collect and validate

1. Members are the target's direct objects. A nested group inside the target is one `RigidGroup` node sized by its current bounds. Its members are not nodes. It is moved as one body.
2. **Ownership check.** If any object in the target also belongs to a group outside the target's tree, formatting stops with a diagnostic naming the object. Overlapping membership has no single correct layout.
3. On the UI thread, create missing attributes and force a layout pass on every member so bounds and grips are valid. Objects whose bounds are still empty are reported and excluded. Nothing else is skipped silently.
4. For every input parameter of every member, walk `Sources`. Source owned by another member: internal edge. Otherwise an external inbound record with the source grip's X, Y and owning object id.
5. For every output parameter, walk `Recipients`. Recipient outside: external outbound record with the target grip's X, Y and owning object id.
6. Hidden wires are still edges. Wire display state never changes topology.

**Selected panels.** FF and Format selection fit only panels selected directly. A selected group alone does not resize its panels. Format all never resizes panels. Empty panels and wired panels waiting for data keep their sizes.

Capture leaves the panel at its original pivot. Measure the widest visible line before wrapping, then measure height at the chosen width. Include the title, margins, scrollbar space, index column and path rows. Use the panel font and Grasshopper's 16-unit minimum row height. Multiline user text fills one item. Other text uses one item per line. Stop at 400 × 300, with a minimum of 50 × 20 plus title height. The solver gets the new whole-unit size and grips. Group padding still comes from the original boxes.

### 5.3 Step 1: cycle check

Depth-first search over all nodes, not only sources. Any back edge stops formatting with a diagnostic naming the two components. Grasshopper refuses direct cycles, so this fires only on unusual documents, and refusing is better than guessing.

### 5.4 Step 2: ranking (which column)

Three passes, in this order.

**ASAP (longest path from sources).**

```text
rank(v) = 0                       if v has no internal predecessors
rank(v) = 1 + max rank(u)         over internal predecessors u
```

**Return constraint, before any pull.** Unless `loose`: every node with no internal successors and at least one outbound wire is fixed at its island's `maxRank`. Output params also pin there: `NodeKind.Param` with at least one internal predecessor and no internal successors, even without an external outbound wire. Panels are excluded from this param rule and stay next to what they display. Fixing returns first lets the next pass pull feeders toward them.

**ALAP pull.** Visit every node with internal successors in reverse topological order. An outside source or consumer does not exempt a node.

```text
rank(v) = min rank(s) - 1         over internal successors s
```

Sliders and input params sit one column before their earliest internal consumer. `Options.ReturnConstraint = false` (`loose`) disables the two terminal pins. The pull stays the same.

**Orphans.** A node with no edges keeps its relative position: it takes the rank of the ranked node whose current x is nearest to its own. Connected islands are ranked independently. Choose the largest connected island as main before adding orphans; ties and the remaining island order use old top Y, then the smallest Guid among nodes at that top, never X. Stack islands with the existing gaps and Y anchor. Orphans still attach to the main island and use its nearest-X column; shifting a different island cannot change their owner or column.

#### 5.4.1 Boundary-aware return pin: still deferred; column windows instead

Outside X now guides column windows (5.5), but does not change ranking. The proposed guard would release a terminal's return pin when the pinned solve creates a backward outbound wire, a trial without that pin fixes it, and the trial keeps other currently-forward outbound wires forward. Its released set would start empty on every format, grow deterministically, and be threaded through ranking and fixed-point recognition. Its intended scope is flat selections, the outer Selection level and a sole selected root's own level. Child-group and format-all solves have moving outside frames and must not use outside X for this purpose; their synthetic sibling hints omit X, and format-all inner snapshots strip X without mutating the capture.

That exact guard conflicts with idempotence under the current orphan rule. A reproducible fixture (formerly in `tests/HopperFormat.SolverTests/BackwardWireTests.cs`; removed when the tests were trimmed, see git history) has the chain `A -> B -> C -> D -> Z`, plus `A -> Early`, `Feeder -> Early` and an unconnected Orphan. All nodes are components, height 44, with output grip X equal to width, pivot offset (12, 7), and the original 30-unit horizontal gap. Their initial `(left, top, width)` values are A=(100,0,250), B=(200,60,80), C=(300,120,80), D=(400,180,80), Z=(500,240,80), Feeder=(0,300,40), Early=(100,360,80), Orphan=(0,420,200). Early's only outside consumer has input X=750; there are no other outbound wires.

| Layout | Early rank | Orphan rank | Early output grip X |
| --- | --- | --- | --- |
| Input | — | — | 180 |
| Normal pinned solve | 4 | 3 | 810 |
| Trial releasing Early's pin | 1 | 0 | 360 |
| Normal pinned solve from that trial's applied output | 4 | 0 | 690 |

Both release conditions hold on the first run: 180 <= 750, 810 > 750 and 360 <= 750, with no other outbound wire to harm. After applying the release, the next run's empty released set produces 690 <= 750. Condition 1 is now false, so the guard cannot release Early again; repinning it moves the layout. Threading the released set through fixed-point matching cannot resolve this, because that second run never adds Early to the set. The fixture uses loose mode to express the trial: Early is the only effective terminal pin, Z is already at maximum, and no output params are present.

The guard is therefore deferred, preserving existing ranking and zero-move second formats. Completing it requires revising either the eligibility condition (to recognize and retain prior released fixed points) or the orphan-ranking policy so the counterfactual pinned layout is stable across the first format. Neither change is implemented here. The tests retain the exact counterexample with outside X stripped to isolate the old guard, and separately verify that the normal pinned layout with windows is idempotent. No sink pin is released. Windows can slide this fixture left to keep Early forward without changing its rank.

### 5.5 Step 3: column geometry and boundary windows

First build today's packed column positions and per-node alignment indents. Ordinary columns right-align on the maximum `AlignEdge` (width unless a labelled param supplies its own alignment); pure group columns and all-unconnected selections left-align. A packed step is the column's full indented width plus `GapX`, or `GroupGapX` when either adjacent column contains a group.

**Independent island placement.** Every disconnected island keeps its own old left position, with or without outside X. This rule lives in `LayoutSolver`, including sibling-relative hierarchy levels and format-all inner solves. An island here is the existing ranking unit: a connected component, with unconnected orphans attached to the main component as before. A selection with no internal wires remains the existing single left-aligned column. Y still stacks islands in the same order with the same gaps and global Y anchor. A hierarchy level with multiple islands must not apply a shared X correction after `LayoutSolver`; single-island and all-unconnected hierarchy anchoring retain their existing correction. Outside-X scoping is unchanged: nested/moving sibling hints supply Y only, and format-all inner snapshots strip outside X. Format-all handles crossing X relationships in its later rigid tidy (5.9.4).

The island's **own old left edge** is `min(node.CurrentTop.X)` over its real nodes (or the measured synthetic group units at that hierarchy level). Its candidate emitted left edge is the minimum of `Round(columnLeft + indent + pivotOffset.x) - pivotOffset.x` over exactly those same nodes. Widths, `AlignRight`, group padding and unrounded packed bounds are not additional envelope terms. Widths and alignment edges only build the packed steps and indents; a synthetic group unit's already-measured top already includes its padding. Reading the emitted output therefore recovers exactly the candidate edge, including right-aligned columns, indents, pure-group columns and independent pivot rounding. Packed placement keeps the existing rounding family and subunit anchor tolerance; multi-island feedback retains each unconstrained island's original packed phase so another island's Y feedback cannot rephase its X. The legacy single-island feedback convention is unchanged.

With known outside X on an island, choose each column left independently, subject to **packed step <= adjacent step <= packed step + 150 px**. That island may slide sideways. Every crossing wire's own node indent, pivot offset and measured port X give a lower bound (outside source) or upper bound (outside consumer). Retain every physical wire's bound, including duplicates and conflicts; unknown X contributes no constraint.

Minimize these objectives lexicographically **within each island**, without approximate weights or any cost shared with another island:

1. Number of currently forward crossing wires made backward (slack falls from >= 0 to < 0).
2. Number of crossing wires that lose their existing 20 px clearance (slack falls from >= 20 to < 20).
3. Total gap stretch above packed steps, capped at 150 px per gap.
4. Absolute displacement of that island's emitted left edge from its own old left edge.
5. Number of pre-existing backward crossing wires left backward, as a tie-break only.

Pre-existing return wires justify no extra stretch or movement: a lone source 3,000 px to the right leaves its island alone. They can become forward for free during a required slide. Remaining ties use stable column coordinates. Prefer the usual packed rounding phase when all five objectives and the emitted edge agree. An island with no outside X packs at its own old left edge; a packed plan that creates no backward wire and loses no protected clearance takes the legacy shortcut even if return wires remain backward. These shortcuts and plans are independent for each island, including mixed selections where only some islands have outside X. Single-island results without outside X are unchanged.

If all crossing wires start forward and a single shift can satisfy every bound, that shift preserves clearance with zero stretch. When the feasible emitted edges all lie on one side of the old left edge, the solver chooses the nearest edge directly. It prefers the packed rounding phase and otherwise takes the smallest feasible shift that emits that edge.

For more complex cases, the solver budgets 256 MiB per island for the pooled event and dynamic programming buffers, including pool bucket rounding. If the estimated buffers exceed this limit, the solve returns no moves and asks for a smaller selection.

`Layout/ColumnWindows.cs` supplies the same independent plans to `Placement.Compact` and `FixedPoint.Matches`, using only solve-local graph state. Subtract packed positions to obtain shifts `s[c]`, with `0 <= s[c+1] - s[c] <= 150`. Each island runs its own reverse dynamic program, candidate events and tie-breaks. Monotone queues select suffixes within a 150 px window; boundary events, tight gap events and emitted pivot events supply candidate shifts. After minimizing created wires, lost clearance and stretch, find the nearest achievable emitted edge below/above this island's old left edge; equal movement compares remaining return wires, then stable coordinates. There is no union-envelope search, common lower bound, shared candidate set or aggregate remaining-wire cost. Raw shifts use exact binary subunits of 1/1048576 px to represent outbound half-open bounds consistently; emitted pivots stay whole canvas units. Gap limits apply before independent pivot rounding, with the existing subunit clearance tolerance.

**Resolved blocker.** A/B and C/D initially at X=0, with 90 px widths and an explicit 30 px gap, and an outside B consumer at X=200, now produce A/B=(-30,90) and C/D=(0,120). Re-reading their own left edges gives -30 and 0, so a second solve moves neither island. The former blocker reproducer now checks the production solver, zero second moves and geometric recognition. The 3,000 px return stays alone; previously zero-slack stops at 300 and 100 now stop at 320 and 120 when their input wires qualify for clearance protection.

The original 700 seeded scenes create 147 backward wires versus 517 for packed placement (unchanged by the clearance tier); lost clearance falls from 468 on HEAD deebe27 to 155, versus 519 packed. Coverage includes 232 multi-island scenes, 198 with outside X in multiple islands. The 700-scene distinct-left suite creates 44 versus 272 packed (also unchanged); lost clearance falls from 281 to 54, versus 287 packed. It has 234 scenes without outside X, 233 with X on one island only and 233 with X on every island, including 419 pure-group islands and 1,684 islands with indents/label alignment, fractional geometry and pivots. Both suites require zero second moves, fixed-point recognition, gap caps, whole emitted pivots, deterministic shuffled input and no per-scene increase in created wires over packed placement. When created-wire counts tie, lost clearance must also not increase. The stronger unconditional clearance assertion conflicts with tier 1: seed 3862807 has created counts 3 -> 1 and lost clearance 3 -> 4; seed 243824 has created counts 1 -> 0 and lost clearance 0 -> 1. The agreed conditional assertion preserves the stated objective order. Hashes of all 1,400 packed no-outside-X baseline results (moves/order, tops, ranks, lanes and metrics) match deebe27; existing goldens are unchanged.

Bounds use the emitted grip `Round(columnLeft + indent + pivotOffset.x) - pivotOffset.x + grip.x`. Inbound equality is allowed; outbound equality is allowed and the next rounding half-interval is open. The integer-pivot threshold is checked with the actual grip arithmetic so cancellation cannot change equality's class. Backward classification and its counter still use strictly outputX > inputX. ColumnWindows.MinClearance = 20, next to MaxStretch, supplies a separate second-tier bound only when the original measured slack is at least 20 px. Wires starting with 0 <= slack < 20 receive only tier-1 protection; making them reach 20 never justifies stretch or movement. Both thresholds recheck the actual emitted grip arithmetic, including values immediately around equality, rather than trusting algebraic cancellation. There is no extra tie-break for remaining forward wires under 20 px.

**Why the two-tier optimum remains a fixed point.** Apply the argument separately to each island. Let F and H be its initially forward and initially >= 20 px wires, and F' and H' those sets on the first output. Keeping that output creates zero new backward wires and loses zero new clearances on the next solve, so every next optimum must preserve F' and H'. A candidate in this smaller feasible set cannot repair any originally forward wire left backward: that would already improve the first primary objective without breaking another originally forward wire. With the first created-wire count fixed, it cannot repair any originally protected clearance lost on the first output: that would improve the first clearance objective while preserving all clearances the first output retained. Thus every candidate has at least the first optimum's stretch; retaining the output achieves that stretch and now has zero movement from its own emitted edge. Repairing more original return wires at that edge would already have won the first final wire tie-break, and newly created backward wires cannot be repaired by the primary argument. Stable coordinate ties preserve the result. Newly gained forward/clearance protections only restrict the candidate set further. Wires that could not retain 20 px fall into tier 1 only (or remain backward); no lost-clearance penalty persists for them on the second solve.

Packed shortcuts retain their rounding family only when neither protection tier is violated. Recognition reconstructs the same two-tier plan from each island's measured edge, admits a separate common X rounding translation for each packed island and requires exact emitted X for optimized islands; Y still admits one common translation across the selection. Whole-pivot tests exercise inbound and outbound rounding events immediately around both thresholds. Island order and connected membership do not use X, and orphans keep the same main-island owner, so an island moving left or right cannot reset another island's target, ordering or constraints.

No bounding footprint, trial ranking or counterfactual solve enters the penalties. Orphan columns still use the existing geometric recovery, and placement and recognition evaluate the same horizontal plan. X recognition requires exact rounded horizontal pivots when an optimized window plan is active; an inferred common rounding translation could cross an absolute outside-wire threshold. When the packed shortcut applies, the legacy common-translation rounding family remains recognizable even if deliberate return wires remain backward. Y retains common-translation recognition. Only solves with known outside X recover a free source's observed Y alignment when it differs from the ideal grip offset by less than one pixel; this includes the packed shortcut. A focused obstructed-long-wire fixture demonstrates why: its free source's observed offset is -51 px versus an ideal -51.5 px, and recomputing that contact prevents recognition of the rounded layout. Solves without outside X retain the earlier free-source rule.

Scope stays at `Hierarchy.SolveLevel`'s existing `fixedFrame` levels: flat selections, the top Selection solve, and a sole selected root's own level. Nested child and moving-root inner solves retain Y-only hints; the fixed outer level may translate a completed child rigidly. Format-all inner solves continue to strip outside X. Column ranking, including all sink pins, is unchanged; island ordering drops X from its top-Y ties as described above.

### 5.6 Step 4: vertical order (crossing reduction)

Skipped when `keepOrder`: the order is `currentTop.y` ascending.

**Edges stay port-level.** Two wires between the same pair of components can cross each other if their ports are in opposite order. Merging them would hide exactly the crossings the user sees.

**Long edges** that span more than one column get a virtual node in each intermediate column for ordering and lane clearance. Without them the crossing count ignores most fan-out wiring.

**Initial order.** Column 0 is sorted by the y of its external inbound wires where present, then by `currentTop.y`. Other columns start from `currentTop.y`. The last column is sorted by the y of its external outbound wires where present. These hints keep the group's boundary wiring from getting worse while its inside gets better.

**Sweeps.** The measure for a node is the mean of its neighbours' grip positions, not their row indices.

```text
left-to-right, for node v in column c:
    bary(v) = mean over edges (u → v) of  outGrip(u, fromPort).y - inGrips[v][toPort].y
right-to-left uses successors and  inGrip(s, toPort).y - outGrips[v][fromPort].y
```

Nodes with no neighbours in the sweep direction keep their slot. Sort each column by `bary`, ties by `currentTop.y`, then by instance guid. After every sweep count crossings between each adjacent column pair over port endpoints: sort edges by source grip order, count inversions of target grip order. Up to 8 sweeps, stop when the count stops improving, keep the best order seen.

### 5.7 Step 5: vertical coordinates (rigid alignment and wire lanes)

Keep step 4's column order. Real items retain their measured heights and grips; a virtual item has height 0 and grips at y = 0, representing a long wire's lane through that column. Only complete, straight chains reserve space, even when this makes the selection taller.

**Alignment.** Visit adjacent column pairs once, left to right. Each item takes at most one predecessor, and each predecessor at most one successor. Accepted alignments form rigid blocks with:

```text
offset(v) = offset(u) + outGrip(u, p).y - inGrip(v, q).y
```

Process long-edge segments first: virtual items take their unique predecessors, and real targets take incoming virtual items before short wires. If a source starts several long edges, prefer the lowest output port, then the longest span, then the higher target in column order. Next, visit remaining real targets top to bottom and try their median in-edge by input port order (upper median: ports 0, 1, 3 for 2, 3, 8 inputs); if unavailable, try candidates nearest that median, preferring the upper one on ties. Reject an alignment that crosses an accepted alignment in the same pair. Endpoint conflicts or crossing conflicts can leave a wire bent; a fully aligned long edge stays horizontal along its whole lane, and its receiver follows that lane even when a shorter wire bends.

When the chosen predecessor feeds a target through several wires, align on those wires' upper-median input port, with output port as the tie-break. The lane-first pass uses the same representative for parallel long wires sharing a source and target, so the middle wire reserves the lane.

After alignment, remove every incomplete long-edge chain's virtual items from placement and repeat alignment. Keep those items in step 4 for crossing counts. Each unsuccessful pass removes at least one chain, so this terminates deterministically. Grasshopper draws a bent long edge as one bezier; intermediate virtual positions leave no visible trace and must not reserve empty space.

**Separation.** Between adjacent items in a column: real/real uses `gapY`, or `stackGap` when both are widgets whose only internal successor is the same node; real/virtual uses `gapY` for lane clearance; virtual/virtual uses `stackGap`. Independently rounded pivots can shrink clearance by up to one unit; integer geometry keeps the exact gap. A bent edge can happen to have level endpoints without being a reserved lane.

**Top-down compaction.** Each block moves as one body. For every member `w` with an item `a` directly above it, impose:

```text
blockTop(w) >= blockTop(a) + offset(a) + height(a) + sep(a, w) - offset(w)
```

The non-crossing chains make these block dependencies acyclic. Place upper neighbours first, memoising their positions in deterministic order; a block without upper neighbours starts at 0, and every other block takes the maximum of its lower bounds. This longest-path compaction places blocks as high as separation allows without breaking their horizontal alignments.

**Free-source balance.** After compaction, visit blocks bottom-up in reverse deterministic topological order of the above constraints. A free source is a single real node with no internal predecessors and no outgoing alignment link. Its desired top is the upper median of `targetTop + targetInputGrip.y - ownOutputGrip.y` over all outgoing wires, using final target positions. Move it down only, never above its compacted top, and cap its top at the minimum `belowTop - separation - height` over items directly below it, including virtual lanes; no item below means no cap. Lower blocks settle first, so each cap uses their final tops. This centres an unaligned panel on the inputs it feeds while retaining column order and lane clearance. Emit only real nodes. Column widths, island stacking, anchoring and pivot rounding remain unchanged.

### 5.8 Step 6: fixed point, anchor, convert

1. **Geometric fixed point.** Recognize visible structure before optimizing: link adjacent-column wires whose grips are level within one unit; for a long wire, also require `gapY - 1` clearance from every intermediate real node before reconstructing its virtual lane items. Union all links into rigid groups, allowing several links per node to absorb accidental level wires. Order real nodes by top and lanes by wire y, retain measured offsets within groups, and use step 5's top-down compaction, separations and bottom-up free-source balance. Balance only single-node source groups with no visible level outgoing link; a source that reached such a wire is already rigidly linked to its target. Recover near-tight rounded contacts between groups and islands, and free-source balance contacts, without accumulating rounding error. Accept only integral pivots whose reconstructed positions admit one common translation under the half-open ±0.5 rounding intervals. Alignment priorities are never replayed for recognition. Feed back an unrecognized result for up to 3 rounds; report `unstable` if it still has not settled.
2. Translate each round's placed bounds to that round's union anchor in Y (also X when outside X is absent) and convert with `pivot = top + pivotOffset`, rounding to whole canvas units.
3. After the last round, correct the union top to within 0.5 of the **original Y anchor** using a whole-unit translation. Correct X likewise only when outside X is absent. This removes accumulated anchor drift while preserving integral pivots and the fixed point. Emit a move for every node whose rounded pivot differs from its current one.

### 5.9 Groups (phase 2)

Phase one formats one flat selection. Phase two adds groups at two levels. **Inside** each group, the members are laid out with steps 1–6, as in phase one. **Between** groups, the groups themselves are arranged. A selection and format all (FF with nothing selected) differ only in what they target and in how the groups are arranged (section 3).

#### 5.9.1 Group tree and ownership

- Membership comes from `GH_Group.ObjectIDs`. A group's **direct members** are its nodes, plus its child groups as single units; a child group's own members are not direct members.
- A **label group** contains exactly one node, transitively. Example: `TitleBlockRange` wrapping one param. Label groups are **see-through**: their node counts as a direct member of the parent, and the label box follows it because Grasshopper derives group bounds from members. This keeps every phase-one golden layout unchanged when its params are labelled. A label that also contains a non-node member (a scribble or markup, transitively) is not see-through: those notes give it a visible footprint the node alone does not have, so it lays out as a real child whose box, scribble text included, keeps clear of its siblings. That box keeps its node's role: a labelled param ranks like a param (output params still go to the last column), and columns right-align on the node's own right edge rather than the box's, so a wide note never pushes its column-mates sideways. The exception is a label with a member also owned by an unrelated group; that space is not the label's alone, so it stays see-through and follows its node. A **name tag** counts as visible content too: a named label (non-blank NickName) is not see-through and reserves its box and tag like a label with notes, under the same shared-member exception. A tag-only label (no notes) sets `Node.NodeGaps`, so it spaces like a node (`GapY`/`GapX`, node unconnected and island gaps) rather than with the group gaps; next to a real group the group gaps still apply.
- **Name tags.** Rhino 8 draws a named group's NickName as a balloon centred on the top edge of its box: `MeasureString(NickName, GH_FontServer.StandardAdjusted)` plus 6 wide and plus 2 tall, with a 6-unit pointer, drawn whenever the NickName is not blank. The host measures it as `HierarchyGroup.TagSize = (ceil(w + 6), ceil(h + 2) + 6)`; format all also receives `FormatAllSnapshot.GroupTags` for every group. Alignment (rows, columns, snapping, `AlignRight`, anchors) uses the pre-tag box: the raw group box, unioned with satellites in format-all tidy as before. Clearance (gaps, compaction, column widths, obstacle pushes and overlap checks) uses the footprint: that box plus its own tag and any nested group's protruding tag, passed to the solver as `Node.Reserve`. `Result.GroupBoxes` stays the raw predicted Grasshopper box. Untagged layouts are unchanged.
- **Ownership must be exclusive between multi-node groups.** A node in two unrelated multi-node groups has no single correct layout. FF on a selection refuses with a diagnostic naming the node. Format all skips both roots and keeps them fixed. A label follows its node even if a larger group also owns that node. Labels attached to different nodes cannot share a note or a note-only subgroup. A shared label can appear under multiple parents in the captured hierarchy. A repeated reference to a completed child still requires compatible ownership paths.
- Nested layout problems do not refuse their root. Empty nested groups (including groups containing only empty groups) are ignored; a child whose contraction introduces a cycle is dissolved for layout as described below. Nodes with empty bounds are excluded and reported without skipping the group. Locks, real overlapping membership and malformed geometry still refuse inner formatting.
- `[lock]` groups are never formatted and never moved. In format all they stay put as obstacles.

#### 5.9.2 Inside groups (bottom-up)

Process children before parents. Inside a group, use the component’s node gaps for child groups too (24 horizontally and 16 vertically by default).

1. Lay out the group's units with steps 1–6, retaining the current envelope's top in Y and each island's own left in X: direct nodes, see-through label nodes and real child-group boxes. Non-node rectangles do not contribute to this anchor. Non-node members are never formatted: they keep their absolute positions during inner formatting, except that a member entirely below the old units envelope (top ≥ old bottom) follows positive bottom-edge growth, and a member entirely right of it (left ≥ old right) follows positive right-edge growth (both apply at the bottom-right). Note follow-growth is rounded up to whole canvas units. Above, left and overlapping members otherwise stay put; any overlap with formatted nodes is logged as `Note '<label>' overlaps formatted nodes in '<group>'` without failing. All non-node members translate with their containing group when it moves at an outer level. On a second run there is no growth, so they stay put.
2. A child group takes part in its parent's layout as one **RigidGroup** node:
   - Its **size** is the child's formatted member envelope plus the child's padding. The padding is measured per side from its current bounds minus its current member envelope, so it is never assumed. This visible envelope includes child-group boxes, including label boxes, and non-node rectangles; labels still never become layout units. Keeping the visible envelope separate from the see-through layout envelope preserves both measured Grasshopper bounds and phase-one coordinates.
   - It has one **input port** per member receiving a wire from outside the child, at that member's input-grip y relative to the child box top.
   - It has one **output port** per member sending a wire out of the child, at that member's output-grip y.
   - Wires stay port-level, as in phase one.
3. Contract each child to one node and check the contracted graph for cycles. `a1 → b → a2`, with `a1` and `a2` in child A and `b` outside it, contracts to a cycle. Dissolve the child for layout: its members join the parent level directly, while its visible box continues to follow its original members. Log `Group '<child>' was laid out with '<parent>': its wires leave and re-enter it`. Choose participating children deterministically by depth, then id; re-check after each dissolution and dissolve further children if necessary. This applies both to a selected group and to format all. Empty descendants do not become layout units or require a measurable envelope.
4. Group attributes have no writable pivot. A group moves by moving each of its descendants. All inner moves and outer translations are composed into **one final pivot per descendant** before anything is written, and recorded in one undo record (section 6).

#### 5.9.3 Arranging groups with FF: dataflow re-plan

Used when FF's selection holds two or more top-level units, where a unit is a group or a loose node. This is a deliberate "make these read as a pipeline" action.

- **Graph:** run the same solver one level up. Each selected top-level group is a RigidGroup node (5.9.2); loose selected nodes stay ordinary nodes. Edges are the wires between units, port-level.
- **Gaps:** groups are separated by `GroupGapX = 36` and `GroupGapY = 28`. Loose nodes keep `GapX` and `GapY`.
- **Box-edge alignment:**
  - Between two groups, an alignment link makes their **tops** equal instead of their grips.
  - A column that holds only groups is **left-aligned**.
  - Any link or column involving a loose node keeps the phase-one rules: grip alignment and right-aligned columns.
- **No lanes at group boundaries:** long wires with a RigidGroup at either end get no reserved lanes. Grasshopper draws wires above group boxes, so they read as crossing over a group, not plugged into it. Virtual nodes are still used for crossing reduction.
- **Anchor:** retain the selection's top in Y; each island keeps its own old left edge in X, or uses that edge as its movement target after minimizing created backward wires, lost clearance and stretch when outside X supplies windows. Nothing outside the selection moves.
- A selection that is exactly one group formats that group's contents only.

#### 5.9.4 Arranging groups with format all: tidy in place

Format all (FF with nothing selected, or the `Format all groups` menu item with any selection) targets every top-level group, including labels. A label on a node already owned by another target follows that node. Its box, tag and notes contribute to the owner's clearance after the inner solve, while snapping uses the owner's box. Notes that also belong to the owner use their solved positions when measuring the label. Set `GX = GroupGapX = 36` and `GY = GroupGapY = 28`.

First format each target independently as a single-group selection (5.9.2), anchored on its own units envelope, with the same note rules. Do not run the dataflow arrangement between roots. Each formatted visible group box, including measured padding, becomes its tidy box. A group whose inner formatting fails is skipped and logged with its reason, but still participates in tidy as a rigid box: its contents translate together without rearrangement. The precise fixed obstacles are ungrouped objects other than the satellites described below (components, params, scribbles, markup and HopperFormat itself), `[lock]` groups, and groups sharing members through real non-nested multi-node ownership conflicts. Moving a conflicting group would drag another group's members, so both stay fixed. Nested contraction cycles dissolve and empty nested groups or empty-bounds nodes do not skip a root. Continue with all movable boxes, including rigid skipped roots; report no groups to format only when none has a movable measurable outline.

Run these deterministic tidy steps:

These are also the exact legacy path for documents without crossing wires. The wire-aware variant below replaces the horizontal step when it has forward crossing bounds; it retains the row and downward-clearance rules.

1. **Rows.** Sort target boxes by `(top, left, id)`. Greedily open a row with the first box. A box joins the current row when `|top − rowTop| <= min(40, 0.25 × min(box height, height of the row's first box))`; otherwise open another row. A row whose tops span less than `1 - 1e-7` canvas units already counts as aligned, so snapping leaves every member put. Otherwise, use the member with the smallest Guid as a stable representative: it stays put during snapping, and each other member takes the whole-unit `Round` translation toward its top. The resulting tops span less than one unit.
2. **Columns.** Sort all target lefts ascending. Greedily cluster lefts within `25` of the current cluster's smallest left. A cluster whose lefts span less than `1 - 1e-7` canvas units already counts as aligned, so snapping leaves every member put. Otherwise, use the member with the smallest Guid as a stable representative and apply whole-unit `Round` translations toward its left. Snapped edges count as aligned within one unit; a snap only moves groups in a row or cluster whose edges differ by one unit or more (with the same `1e-7` comparison epsilon). The representative rule keeps the snap reference stable when gap evening and collision pushes interact over several passes.
3. **Placement in reading order.** Whether a gap is small enough to close is judged from the positions at the start of the pass, so closing one gap never leaves the next one open. Process rows top to bottom and members left to right (id breaks ties). The placed set `P` starts with all obstacles.
   - **Vertical, per row.** Start at the current smallest row top `t`. For each member `m`, find maximum bottom `a` among items in `P` that overlap its snapped horizontal extent and have `top < t`. With none, `t_m = t`. Otherwise, `t_m = a + GY` when `t − a < max(80, GY)`, or `t_m = t` for larger gaps. The requested row top is `max(t_m)`. When this changes the row top, convert it for each member to a whole-unit translation from that member's starting box using `Ceiling(requestedTop - startingTop - 1e-7)`; otherwise retain its snapped top. Small evened vertical gaps land in `[GY, GY + 1)` where the other members allow it, and larger gaps stay.
   - **Horizontal, per member of the same row only.** Start at snapped left `x`. Only earlier members of this snapped row may even a horizontal gap or push this member right. Find their maximum right `b`; when `x − b < max(100, GX)`, request `x = b + GX` and apply `Ceiling(x - startingLeft - 1e-7)`. This includes both gap evening and collision pushes, with resulting gaps in `[GX, GX + 1)`. Fixed obstacles and groups in other rows never push a member right.
   - **Downward clearance, per whole row.** After horizontal placement, compare every member with all fixed obstacles and already placed rows. Whenever both horizontal clearance is below GX and vertical clearance is below GY, push the entire row down until its colliding members are below those boxes with GY clearance. Use the largest required whole-unit `Ceiling(... - 1e-7)` translation, recompute every member and repeat until clear. This includes obstacles below a member that it grew into. Growth into a later row pushes that later row down when it is placed. Keep each row together and retain column snapping, so a vertical stack stays left-aligned. Exact GX or GY clearance is permitted with the `1e-7` comparison epsilon. Add the completed row to `P`.
4. **Loop.** Repeat steps 1–3 from the resulting boxes until no whole-unit translation changes, at most 20 passes. If the last pass still moves anything, keep that result and log `Unstable: format-all tidy did not settle; kept the last result.`
5. **Move direction.** Except for snapping (at most 25 horizontally or the row snap vertically) and gap evening (a gap within reach becomes a gap in `[G, G + 1)`), only same-row neighbours can move right; collisions with everything else move the row down.

**Wire-aware rigid placement (implemented subset, 2026-11-12).** Capture every physical wire once, with both owning object ids and absolute grip X (unknown geometry remains in connectivity, but contributes no X bound). Use the strict `BackwardWires` predicate to omit every wire that was already backward. An outside object without a moving owner is a fixed bound. A wire between moving roots becomes a difference constraint on the two roots' final horizontal translations, including roots in different rows. These constraints account for each endpoint's composed inner displacement. Initially require 20 px for wires that already had at least 20 px; other forward wires require zero clearance. If the complete 20 px system is infeasible, retry with just the forward tier. This is an all-or-nothing clearance retry, not an optimisation over individual clearance violations.

Solve integer difference constraints inside tidy's horizontal step using the min-cost-circulation dual of minimum total absolute rigid translation (one unit of objective weight per root/compound). Stable Guid and edge ordering break ties. First solve the wire bounds alone, then order each row by the resulting preferred lefts and solve again with GX clearance between consecutive footprints. This allows a wire-driven reordering rather than preserving an impossible old row order. The horizontal objective uses the current positions only as the least-movement reference. With active crossing bounds, disable column snapping throughout that tidy solve: repeatedly projecting it onto a wire bound can drift. Small gaps in a row still close: after the solve, each group whose gap to its left neighbour is under the reach moves left toward GX, as far as its incoming wire bounds allow, and the sweep repeats until nothing moves. Groups only move left and the first in each row stays, so this ends and a second run moves nothing. Without active bounds, retain the existing horizontal algorithm exactly. Downward clearance and the 20-pass convergence check remain in the tidy loop. No separate horizontal post-pass runs.

**Satellites.** A measurable loose object can accompany one movable root when it has at least one wire and all its wire neighbours belong to exactly that root. Resolve overlapping label aliases to their real owner. Count all wires for eligibility, even with unknown grips; a wire to another loose object, to multiple roots, or to an unowned object disqualifies it. Satellites of fixed roots stay fixed. For known forward wires, prefer the median nearest zero of the connected members' inner X/Y displacements, rounded to whole units. Clamp X to the joint forward/20 px window, retrying the forward-only window if necessary. Backward wires contribute neither a window nor a preferred displacement. A satellite with no feasible forward window stays fixed in this subset.

Before rigid tidy, resolve satellite overlap with its owner's visible box and previously placed satellites in Guid order: choose the nearest whole vertical translation that clears them, breaking equal distances upward. Use the bounding envelope of the group and its satellites as a compound tidy footprint, and remove the satellites' old rectangles from the fixed obstacles. Tidy therefore clears fixed objects and other groups against the satellites at their final positions, and an entire row push carries its satellites with it. This envelope is deliberately conservative: empty space between a group and a distant satellite is reserved too. Descendant/group boxes returned to the host remain the actual group boxes, not compound envelopes. Emit satellites' pivots in the same sorted move list as group members and log `Satellites: N loose objects moved` whenever a satellite plan participates.

**Scope and fallback.** This implementation only slides rigid groups and satellites; it adds no inner-gap stretch (therefore never exceeds the 150 px stretch cap). It does not search alternative inner layouts, all row permutations, all satellite positions, or subsets of clearance bounds. If the rigid wire/row system conflicts even at the forward tier, discard the entire satellite/wire plan and use exactly the ordinary inner-plus-tidy result with loose objects fixed. Log `Wire-aware tidy: conflicting rigid bounds; kept ordinary tidy (satellites fixed).` Such cases can retain ordinary tidy's created backward wires. Already formatted ordinary geometry is recognised before planning: if inner tops and ordinary tidy boxes would not move, retain that no-op. This also makes the fallback stable on a fresh capture, without stored state. This is a conservative subset, not a guarantee of zero created wires whenever stretching/reordering could find a better layout.

**Fixed-point argument.** After a successful wire plan, the inner hierarchy is formatted, satellites have no remaining inner displacement to follow, and all footprints are clear. The next horizontal solve admits all-zero translation with objective zero, its unique minimum; the resulting row order and gaps already satisfy the same constraints. Wire clearance thresholds introduced by a newly forward wire are already satisfied by its current geometry. The existing tidy row/vertical fixed-point rules retain Y. In the fallback case, ordinary tidy's existing fixed-point recognition retains its output on the next run, before a previously infeasible plan can be retried under changed wire classifications. The ordinary no-op fast path can also retain an existing satisfactory layout without enrolling new satellites. Every outer translation and satellite displacement is integral, so composition preserves each member's pivot lattice.

**Regression evidence.** The frozen baseline is `e9185f1155257b02fec63bafe93fc4e9abc2f715` (test-only copy). In 1,500 integer crossing-wire scenes, created backward wires are **234 → 3**, lost 20 px clearances **232 → 3**, with four ordinary-fallback scenes (seeds 24, 177, 468, 648) and 2,329 satellite moves. In another 1,500 mixed fractional scenes, created backward wires are **217 → 0**, lost clearances **216 → 0**, no fallback scenes, and 2,371 satellite moves. Every scene checks a fresh-capture zero-move second run, whole moves, shuffle invariance, obstacle/group clearance, satellite non-overlap, and no increase in created backward wires over the baseline for that scene. The live S1→C1→C2→C3/loose-source case is explicit. Existing solver coordinate goldens remain unchanged. The only changed metric golden is the shortcut cross-root fixture: `3 → 1 (1 new)` becomes `3 → 0`, and its no-op `1 → 1` becomes `0 → 0`.

Existing tests deliberately changed: `Format-all apply creates one named record before writes, refreshes nested labels and rolls back mismatches` now includes moved satellites in the apply/undo target map and explicitly keeps the unrelated non-satellite out; `Format-all host fractional bounds preserve whole pivot deltas with snapping attributes and reapply` and `Format-all capture recovers label overlap, empty nested groups and empty-bounds nodes` include satellites in direct host application and diagnostics. `Format-all backward metric counts cross-group wires once using both final displacements` changes the metric golden above. No existing assertion that non-satellites stay fixed was removed or weakened. The solver test entry point registers the new suite and supports `--format-all-wires` for focused reproduction.

Compose each root's final translation with its inner formatting into one pivot per descendant. Non-node members follow as in stage 1, and every nested group box receives the same outer translation. Every tidy translation is a whole number of canvas units measured from the group's starting box, preserving every descendant's pivot lattice. Each independent inner solve is simply the hierarchy solve in 5.9.2; no fractional pivot frame is introduced. Ignore pivot differences within two host `PointF` ULPs, allowing for the float arithmetic used to remeasure group bounds. Apply once with the verified undo/rollback protocol in section 6. Status and pill read `Formatted all groups · N moves`, with `(K skipped)` when applicable; Log always includes skipped and dissolved counts and each dissolution line, without requiring Debug. A no-op creates no undo record.

#### 5.9.5 Guarantees for groups

- **Idempotent:** FF on a selection or format all on a freshly formatted result moves nothing, at both levels. The geometric fixed-point recognition of 5.8 extends to RigidGroup nodes and to the tidy pass. Edges spanning less than one unit count as aligned; evened gaps in `[GroupGapX, GroupGapX + 1)` and `[GroupGapY, GroupGapY + 1)` are stable (using the `1e-7` comparison epsilon).
- **Deterministic and non-overlapping:** among independent layout boxes, and between movable boxes and fixed obstacles. Labels and dissolved group boxes may overlap other boxes because they follow their members.
- **Non-targets untouched:** FF on a selection moves only selected units and their descendants; format all moves members of target groups and eligible loose satellites. Other ungrouped objects remain fixed.
- **Phase-one layouts unchanged:** a flat selection, or a group whose only nested groups are label groups, lays out exactly as in phase one.

### 5.10 Guarantees the tests enforce

All measured on the applied, remeasured layout, not on the solver's internal numbers.

- **Idempotent**: FF on a freshly formatted target emits zero moves and zero resizes.
- **Deterministic**: the same snapshot gives the same moves in the same order.
- **No overlaps** among the target's own nodes.
- **Left-to-right dataflow**: for every internal edge, `left(from) < left(to)`.
- **Anchored**: the content envelope keeps its top in Y. Each island keeps its own old left edge in X; outside X may require that island alone to slide to satisfy column windows.
- **Non-members untouched**: the move list contains only members.

Crossings are a reported metric, logged before and after, not a guarantee. The before and after layouts have different columns and the counts are not strictly comparable.

**Backward wires** are also a reported metric, not an unconditional guarantee: output grip X strictly greater than input grip X. The host counts every physical wire touching the formatted target (selected objects for a flat selection, or objects inside the formatted groups plus satellites enrolled by format all), whether or not that object moves, including internal wires and wires between different format-all roots, once per wire. Before measurement and application, add satellite objects from the solver's complete `Tops` map to the host target map; this includes enrolled satellites with no emitted move. `FormatApplier` already accepts physical loose objects in its one undo event and verified rollback, so it requires no separate satellite apply pass. The count includes a resized panel’s change in output grip X and both endpoints' final horizontal displacements; objects absent from the map stay fixed. Unknown grip X is ignored. Successful applied formats, including successful no-ops, log `Backward wires: <before> -> <after>`, followed by ` (<created> new)` when a forward wire became backward. Status and the feedback pill append ` · <created> new backward wire(s)` only when created is positive. With zero created their existing text is unchanged. A no-op reports `Backward wires: n -> n` for the unchanged target and creates no undo record. Wires between two objects outside the target are excluded. Refused, failed and rolled-back formats emit no backward-wire line because no final layout was measured. First-tap hints that preserve previous outputs still preserve them.

### 5.11 Worked example

A group with: slider A, slider B, `Construct Point` P consuming A and B, `Circle` C consuming P and a slider R, `Boundary Surfaces` S consuming C, and S's output wired to a Custom Preview outside the group.

- Ranking: ASAP gives A, B, R rank 0, P rank 1, C rank 2, S rank 3. The return constraint fixes S at 3. The ALAP pull moves R to rank 1 beside C.
- Columns: `[A, B]`, `[P, R]`, `[C]`, `[S]`, each right-aligned.
- Order: A above B because A feeds P's first input. R below P because C's radius input is below its plane input.
- Coordinates: P's output grip meets C's plane input and C's output meets S exactly, because each is a single node with room to move. A and B stack with `stackGap`; P aligns its first input to A (the upper median of two), while B's wire may bend. For eight stacked inputs the component instead aligns to input port 3.
- Result: a four-column function with the main chain horizontal, sliders pressed against their consumers, box shrunk around it.

## 6. Running FF

The active session keeps one diagnostic summary for **Export diagnostics…**. A blocked shortcut replaces that summary even when the last run's outputs stay intact. Export uses a fixed set of codes, counts, flags and the numeric plugin version. Build the summary from typed outcomes at the point of failure. Keep free-form text out of it, including Status, Log, solver notices, host messages and exception details. The user chooses a local text file. Cancelling or failing to save leaves the attempt available for another export.

Sequence on the second tap:

1. Resolve the target (section 3). Refuse `[lock]`.
2. Validate: ownership, cycles, valid bounds. On failure, show the diagnostic in the pill and log, move nothing, record nothing.
3. Snapshot on the UI thread, then solve.
4. Build one undo record before writing anything. Use a `GH_LayoutAction` for each resized panel. It captures both pivot and bounds. Use a pivot action for each other moved object.
5. Apply pivots and panel sizes together, refresh layouts and expire affected group caches.
6. Verify pivots and sizes. On failure, restore the original layout and record nothing.
7. Record the event as `Format selection`, `Format groups` or `Format all groups`. Refresh the canvas and pill. Status can read `Formatted selection · 0 moves · 1 panel resized`. A second run with no changes creates no record. `Moves` counts only moves. Diagnostics include the count `ResizedPanels` and omit panel content.

**HopperGroup.** HopperFormat never changes group membership. HopperGroup works out membership from position: it keeps settled positions and exit outlines from the last drop, and may treat other movement as an external move to reconcile on the next drag.

A handshake in HopperGroup was considered and is **not planned** (owner decision, 2026-11-08: formatting should not affect grouping). If it is ever needed, the right model is HopperGroup's Undo/Redo path, which accepts the current layout. Its Refresh is not, because Refresh recalculates membership from position.

No background triggers exist in phase one. There is nothing to debounce, no re-entrancy to guard, and no drag to stay out of.

## 7. Coexistence

- **HopperGroup**: see section 6. F is free in its hook, but the hook's message handler is G-specific and must be generalised to a registered key rather than copied.
- **HopperWire**: tighter groups make its length and boundary rules more meaningful. No change.
- **HopperDraw**: annotations are document objects with their own pivot. Grouped ones move with their group like other non-node members. Loose ones never move and are fixed obstacles in format all, like other markup. Known limitation: a loose frame drawn around a group therefore pushes the group below it; add the frame to the group so they move together (the frame is not resized). Before F eligibility (which can show a hint) the hook sends the canvas `Hopper.Grasshopper.CanvasShortcut.DrawingActive.v1` and stands down on 1. HopperDraw's claimed keys arrive as `KeyObserved.v1` with `0x10000` set in lParam and reset a pending tap.
- **hoppercode**: the agent can call the same solver in-process through a `gh_format` tool once phase one exists, replacing its size-table placement for groups it creates.

## 8. Testing

Headless console runner, same shape as HopperGroup's:

- Property tests over random DAGs for every guarantee in 5.10, including the snapshot, apply, remeasure, solve-again loop.
- Golden tests: the worked example, a diamond, a fan-in of eight sliders, a long chain, a tall multi-input component, an orphan panel, an island.
- Validation tests: overlapping membership refused, cycle refused, empty bounds reported.
- Undo tests on a simulated document: one record, Undo restores every pivot and panel size, Redo reapplies, nothing recorded on failure.
- Windows input tests for the FF gesture, adapted from HopperGroup's.

Live Rhino checklist before release: FF with HopperGroup installed, then a drag of a formatted member, then Undo. Auto-pan, clusters, scribbles, custom attributes, high-DPI bounds.

## 9. Phases

1. **FF on a flat target.** Pure solver, headless tests, one-shot format with its own undo record, external hints. Shipped as the selection-only MVP (PR #1); option tags deferred.
2. **Groups** (5.9), in two stages:
   1. **FF with groups.** Groups in the selection: exclusive-ownership check, see-through label groups, bottom-up inner formatting with RigidGroup children and composed pivots, and the dataflow re-plan with box-edge alignment for several units (5.9.3).
   2. **Format all.** FF with nothing selected and the `Format all groups` menu item, plus tidy-in-place arrangement with fixed obstacles (5.9.4).
   
   Later: the `gh_format` tool for hoppercode.
3. **Optional continuous mode**, only if phase one proves the solver calm. An explicit `[flow]` tag re-runs FF after a drop inside that group, built on the handshake. `[pin]` is deferred: Grasshopper moves only the dragged object during a drag, so a rigid group needs interaction-level interception like HopperDraw's, not a re-translate on drop.
4. **Horizon.** Collapse to a function box.

## 10. Risks

- **Formatting a target the user did not mean.** Selection-first resolution and naming the target in the pill before the second tap address this. Undo covers the rest.
- **Solver output that looks worse than the hand layout.** Port-level edges, external hints, and the crossing log make this measurable. `[keep-order]` is the escape hatch.
- **Odd attributes.** Clusters, scribbles, and custom attributes with grips away from their bounds are handled by measuring grips rather than deriving them. Empty bounds are reported, never guessed.
- **Shared code**: copy the shortcut hook and session registry from HopperGroup rather than extracting a library yet.

## 11. Horizon: collapse to a function box

Once a group is formatted, it can be drawn as a single box with its external inputs on the left edge and outputs on the right, without making it a cluster. Clusters are a separate document and painful to edit live; this is a view. HopperDraw proves overlay painting above members and hit-test interception through the HWND hook. What it does not prove is native wire rendering, selection, and editing against hidden members, so collapse is its own design, not a phase of this one.

## 12. Open questions

Resolved:
- **Gaps:** 24/16/6 inside groups; `GroupGapX = 36` and `GroupGapY = 28` between groups.
- **Return constraint:** on by default.
- **Selection spanning groups:** FF formats each group's contents, then re-plans the groups by dataflow (5.9.3).
- **Global gesture:** FF with nothing selected formats all groups (F then G was dropped: it clashed with HopperGroup's G).
- **Format-all arrangement:** tidy in place with box-edge alignment; ungrouped objects never move (5.9.4).
- **Label groups:** see-through, unless they also hold notes (then a real block).

Open:
- Should `GroupGapX`/`GroupGapY` become component inputs, or stay constants until someone asks?
- Should format all eventually offer the dataflow re-plan too, for example through a `[flow]` tag on a parent group?
