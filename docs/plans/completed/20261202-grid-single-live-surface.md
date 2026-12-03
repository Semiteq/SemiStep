# One live grid surface

## Behavior

Today both grid surfaces live for the whole session. `CanonicalRecipeGridSurface` and
`TransposedRecipeGridSurface` are singletons (`SemiStep.UI/UiDi.cs`); both process every recipe
mutation and every PLC execution update, and both build a row view model per step. State is kept
equal by code: a change-mark clear broadcaster with four publishers, a combined
`HasChangedMarks`, fan-outs for initialization and clearing, and one change-mark history per
surface. Run state (running step, stop marker, finished state, past-step tints, loop pass counts)
is derived per surface from execution edges, and the execution stream does not replay, so a
surface rebuild loses the stop marker and tints.

After this work:
- Run state is derived once, by one holder outside the surfaces. Surfaces paint rows from the
  holder's state and never from execution edges.
- Change marks have one history shared by both orientations; clearing marks touches rows only.
- Only the visible orientation's surface holds rows. Flipping commits any open editor first,
  rebuilds the incoming surface from the session, and carries the selection, the change marks and
  the run state across. A flip at 1,000 steps takes at most 500 ms.

Two smaller items ride along:
- One shared contract fixture runs both views through the same view-level behaviors, including
  the edit lock during a run, the bug class of #221.
- Docs and the repository instructions stop naming the Avalonia version; a test pins the package
  version the transposed view's overrides were verified against.

Scope guard:
- `TransposedColumnsPanel`, `TransposedStepListBox`, the navigator and both selection algorithms
  stay as they are.
- The canonical view stays on the stock DataGrid.
- No orientation-agnostic cell model, no library split, no change to the CSV or the PLC path.
- What the operator sees does not change, except that the stop marker and tints now survive a
  rebuild.

## Flow branches

| Situation | The app does | Decided by | Checked by |
|---|---|---|---|
| Startup | Only the configured orientation's surface builds rows; the other holds none | agent | startup test |
| Edit, PLC poll or run state change | Only the active surface updates rows; the holder derives run state once | agent | inactive-surface-empty test |
| Run starts | The holder signals a run start once; every live surface clears change marks on its rows, as today | agent | run-start test |
| Rows inserted or rebuilt during a run | The surface repaints them from the holder's state | agent | insert-during-run test |
| Run idle again | The holder clears tint state once; the surface repaints | agent | idle test |
| Surface rebuilt after a run stopped (today: lost) | Stop marker and past-step tints painted from the holder | agent | rebuild-after-stop test |
| Flip with no run | Incoming surface rebuilt; selection and change marks carried; view scrolls to the selection | operator | flip test |
| Flip during a run | Running-step highlight, loop pass pill and read-only gating correct on the first frame; view scrolls to the running step when following is on | agent | flip-during-run test |
| Flip after a run stopped | Stop marker and past-step tints stay | agent | flip-after-stop test |
| Flip with a cell editor open or a combo list dropped down, value valid | The edit commits into the session first, then the flip runs; the edited cell is not marked, cells it changed as a side effect are | agent | flip-with-open-editor tests, both orientations |
| Same, value rejected by validation | Same as clicking away today: the rejection is reported, the cell keeps its previous value, and the flip runs | agent | rejected-edit flip test |
| Toggle while the take read or the exit send runs | Not possible: the toggle is disabled while the window is busy | agent | toggle-disabled test |
| Toggle hotkey while a modal dialog is open | Does not reach the main window | agent | modal-hotkey test |
| Flip with an empty recipe | Incoming surface shows the empty-recipe hint | agent | empty flip test |
| Flip, then undo to a pre-flip state | Marks restored from the shared history | agent | undo-across-flip test |
| Click-away clear, edit clear, selector clear | Every live surface clears that cell's mark; the history keeps its past states | agent | existing clear tests, plus edit-then-flip shows no mark |
| Edit, undo, redo, with a flip in between | Marks match the history; only the active surface captures into it | agent | undo-redo-across-flip test |
| Clear all change marks, then undo | Rows cleared, undo shows the earlier state with its marks, as today | agent | existing clear-then-undo test |
| Delete or copy after a flip | Acts on the carried selection | agent | delete and copy after flip tests |
| Shift-click right after a flip | The range anchors on the carried selection | agent | shift-click test |
| A mutation that throws in the active surface | Logged and reported as today; other `Mutated` handlers still run | agent | existing fail-loud tests |
| Flip at 1,000 steps, view attached | At most 500 ms | operator | flip probe |
| Avalonia package version differs from the verified one | The version guard test fails and names the transposed overrides to re-verify | operator | version guard test |

## Decisions

- One live surface, rebuilt on flip. rejected: one surface with two views, which needs a mirror
  list for the transposed columns, a second projection kept equal by code; one 2D grid control for
  both orientations, 2,000-4,000 lines with no current trigger.
- The run-state holder stores derived state: running line, stop line, finished flag, past-tint
  range, loop pass counts. It derives them from execution updates and the step count, and listens
  to `Mutated` for idle clearing and step count changes, ignoring `StateRefreshed` (a save) so a
  save keeps the stop marker. It is the only writer of run state; surfaces only paint. A late
  subscriber reads current state, never a replayed edge, so a replay cannot look like a run start.
- One change-mark history for both orientations. Only the active surface captures into it, on
  every mutation and before it releases its rows. Clearing marks touches rows only and never wipes
  the history. While both surfaces are live (until Task 6) the router clears marks on both.
- A flip commits the open editor the way a click-away does today: the router raises the existing
  `EditorMustClose` signal on the active surface, the view commits synchronously, and a rejected
  value is reported and discarded as on any focus loss. Then the router runs: capture marks,
  transfer selection, deactivate the outgoing surface (unsubscribe from mutations and execution,
  release rows), build the incoming surface, restore marks, paint run state, apply selection,
  publish the new orientation. rejected: cancelling the flip on a rejected value, which needs a
  commit-with-result path through every editor that does not exist today.
- The toggle is disabled while the window is busy.
- The mutation catch in the surface base stays; it keeps other `Mutated` handlers running.
- Flip budget: 500 ms at 1,000 steps with the view attached (operator decision 2026-12-03, after the
  Task 6 probe measured the flip into the canonical view; see Caveats).
- No library: no second consumer, and a package would pass the Avalonia pin to its consumers.
- Docs carry no Avalonia version number; a test holds the verified version, because prose drifts.
- Task 6 goes ahead whatever Task 3 measures for the inactive surface's cost: the goal is one
  writer per state and no hidden second projection. The numbers are recorded, not a gate.
- Hard to reverse: none.

## Caveats

- Each surface creates its own `ChangeMarkHistory` today, keyed by past `Recipe` instances.
- The stop marker comes from the active-to-inactive edge and the last active line in
  `ExecutionHighlightTracker`; idle tint clearing runs in the surface's mutation handler; the run
  start clears change marks.
- The execution stream from `PlcUiAdapter` is published without replay.
- The editor commits on view detach after the orientation is raised, and a disposed row drops its
  write events; a failed update only reports and returns.
- `IsBusy` covers the take read and the exit send; `OnBusyKeyDown` blocks keys while busy.
- Three call sites publish to `ChangeMarkClearBroadcaster`; its only cref is in
  `RecipeRowUpdateSynchronizer.cs`.
- ASSUMPTION: views commit the open editor synchronously when `EditorMustClose` fires; fallback:
  the flip waits one dispatcher turn after raising it; checked by: the flip-with-open-editor tests.
- ASSUMPTION: a modal dialog keeps the toggle hotkey from reaching the main window; fallback: the
  toggle is also disabled while an app flow runs; checked by: the modal-hotkey test.
- The host reaches the views through four type switches (data context, editing check, focus,
  selection sync).
- About 39 test reads of `CanonicalSurface` and `TransposedSurface` in 6 test files, `UIFixture`
  and about 10 direct surface constructions assume both surfaces are live; standalone test
  surfaces need `Initialize` to imply activation.
- ASSUMPTION: Avalonia's assembly version follows the package patch version; fallback: the guard
  reads the informational version; checked by: Task 1's local bump.
- ASSUMPTION: a rebuild plus mark restore plus view realization of 1,000 steps fits in 500 ms;
  fallback: stop at the gate and keep both surfaces live after Tasks 4 and 5; checked by: Task 3.
- Flip probe, 2026-12-02, 1,000 steps, every fifth step marked, median of 15 flips through the real
  `RecipeGridHost`: to canonical 420-480 ms over six runs (about 405 ms steady with tiered compilation
  off); to transposed 164-173 ms. In the canonical flip the outgoing release takes 4-14 ms, the
  incoming rebuild plus view swap 120-430 ms, the layout pass 30-200 ms.

## Constraints and non-goals

- One writer each for rows (the active surface), change marks (the active surface plus the shared
  history) and run state (the holder).
- Transposed performance probes stay inside their gates.
- Tests check states and types, not wording.
- Out of scope: #172 config switching, #171, #174, #155, #242, the DataGrid replacement, and the
  Avalonia upgrade. The upgrade is slice `avalonia-12-2` of the agentic testing roadmap
  (`docs/plans/roadmaps/20261201-agentic-testing-roadmap.md`, not yet on master): 12.0.5 to 12.2.x,
  gated on matching package versions. It lands after Task 1, so the guard makes it re-verify the
  transposed overrides.

## Gates

- Task 3: a rebuild plus restore plus realization of 1,000 steps above 500 ms stops the run before
  Task 6.
- Task 6: a flip above 500 ms, or any transposed probe outside its gate, stops the run.

## Acceptance

- `dotnet build SemiStep.slnx` → 0 warnings
- `dotnet test SemiStep/SemiStep.Tests/SemiStep.Tests.csproj` → 0 failed, two runs
- `dotnet format SemiStep.slnx --verify-no-changes` → exit 0
- `grep -rn "ChangeMarkClearBroadcaster" SemiStep` → no match
- `grep -rnE "(Avalonia|DataGrid)[A-Za-z.]* 12\.[0-9]" CLAUDE.md docs/architecture .github/instructions` → no match
- `grep -rn "ExitConfirmationResult" docs/architecture` → no match
- the host has no type switch over the two views (review check; the view abstraction serves all four uses)
- `dotnet run --project SemiStep/SemiStep.Tests/SemiStep.Tests.csproj -c Release -- -explicit only -method "*GridFlip*"` → at most 500 ms at 1,000 steps
- `dotnet run --project SemiStep/SemiStep.Tests/SemiStep.Tests.csproj -c Release -- -explicit only -method "*Transposed*"` → inside the gates in `docs/perf/README.md`
- manual smoke: 1. open the RIE preset sample, type a new value into a cell, flip with the hotkey while the editor is open, flip back → the value is in the recipe, selection unchanged; 2. type a value out of range, press the hotkey → the error is reported, the cell keeps its old value, the flip runs; 3. start a run in the emulator, flip → the running step is highlighted and cells are read-only in both orientations; 4. stop the run, flip → the stop marker and past-step tints stay

---

## Context

- Surfaces: `RecipeGrid/RecipeGridSurfaceBase.cs`, `CanonicalRecipeGridSurface`,
  `Transposed/TransposedRecipeGridSurface`; router `RecipeGrid/ActiveRecipeGridSurface.cs`.
- Run highlight: `ExecutionHighlightTracker`, the surface base's execution subscriptions,
  `RunningStepFollower`, `PlcUiAdapter.ExecutionState`.
- Marks: `ChangeMarkHistory`, `ChangeMarkClearBroadcaster` and its four publishers,
  `RecipeRowUpdateSynchronizer`, the views' click-away.
- Host: `RecipeGrid/RecipeGridHost.axaml.cs`. Toggle: `MainWindowViewModel.ToggleOrientationCommand`.
- DI: `UiDi.cs`. Tests: `UIFixture`. Probes: `SemiStep.Tests/Performance/`, `docs/perf/README.md`.
- Docs: `CLAUDE.md`, `.github/instructions/csharp.instructions.md`,
  `docs/architecture/recipe-grid-surface.md`, `cell-change-highlight.md`,
  `dialogs-and-interactions.md`, `docs/readme.md`.

## Boundaries

- Task 2 adds the view-side abstraction for the host: data context, editing check, focus,
  selection sync.
- Task 4 adds the run-state holder; Task 5 the shared history; Task 6 activate and deactivate.

## Tasks

Delivery: each task ships as its own PR, in order.

### Task 1: Docs without version numbers, and the version guard

**Goal:** the version and doc-name items of the Acceptance
**Entry:** `CLAUDE.md`, `.github/instructions/csharp.instructions.md`, the architecture docs

- [ ] remove Avalonia and DataGrid version numbers from `CLAUDE.md`, the instructions file and architecture prose; dated probe records keep their date, not a version; fix the `UnsavedChangesChoice` name in `dialogs-and-interactions.md`
- [ ] a test reads the Avalonia package version and fails, naming the transposed overrides to re-verify, when it differs from one constant; check once that a local bump fails it
- [ ] run tests

### Task 2: Shared view contract tests and the view abstraction

**Goal:** one contract fixture for both views; the host uses one view abstraction
**Entry:** `RecipeGrid/RecipeGridHost.axaml.cs`, the view tests

- [ ] one fixture runs both views through the shared view behaviors, including the edit lock during a run
- [ ] the view abstraction replaces the host's four type switches
- [ ] run tests

### Task 3: Flip budget and inactive cost, measured

**Goal:** know before Task 6 that a flip fits the budget
**Entry:** `SemiStep.Tests/Performance/`

- [ ] an explicit probe measures, for each orientation at 1,000 steps, in the order a flip will run: full rebuild plus change-mark restore, then attaching the view and one layout pass; and the inactive surface's cost per mutation and per execution update
- [ ] record the numbers with their date in the plan's Caveats; stop at the gate if over 500 ms
- [ ] run tests

### Task 4: Run-state holder

**Goal:** run-state rows of the Flow branches, with both surfaces still live
**Entry:** `ExecutionHighlightTracker`, the surface base's execution subscriptions

- [ ] one holder derives running line, stop line, finished flag, tint range and loop counts, and signals a run start once
- [ ] both surfaces paint from it after every rebuild and mutation, and both clear marks on its run-start signal; `RunningStepFollower` reads it
- [ ] tests: run start, insert during a run, idle, rebuild after stop, a save keeps the stop marker
- [ ] run tests

### Task 5: Shared change-mark history, no broadcaster

**Goal:** mark rows of the Flow branches
**Entry:** `ChangeMarkHistory`, `ChangeMarkClearBroadcaster`

- [ ] one history for both orientations; only the active surface captures; clears touch rows only
- [ ] each surface carries a capture-owner flag the router sets for the active orientation (standalone test surfaces default to owning); only the owner captures into the shared history
- [ ] the three broadcaster publishers clear their own row and raise a cell-mark-cleared event; the router forwards it to the other live surface (needed only until Task 6, then deleted)
- [ ] remove `ChangeMarkClearBroadcaster` and its cref in `RecipeRowUpdateSynchronizer.cs`; update `cell-change-highlight.md` and the comments that mention the broadcaster
- [ ] tests: edit then flip shows no mark; edit, undo, redo across a flip; clear-all then undo
- [ ] run tests

### Task 6: One live surface

**Goal:** the remaining Flow branches
**Entry:** `RecipeGrid/ActiveRecipeGridSurface.cs`, `RecipeGrid/RecipeGridSurfaceBase.cs`, the host

- [ ] surfaces gain activate and deactivate; deactivate unsubscribes from mutations and execution and releases rows; `Initialize` implies activation for standalone surfaces
- [ ] the surface gains a method that raises the editor-close signal (today it is derived only from read-only state); update its interface doc
- [ ] the router runs the flip sequence from the Decisions, initializes only the active surface and follows only its `HasChangedMarks`; the toggle is disabled while busy and while a flip is in progress, so a mutation or a second toggle cannot interleave if the commit fallback defers the flip by a dispatcher turn
- [ ] delete the Task 5 cell-mark-cleared forwarding, since only one surface holds rows
- [ ] update `UIFixture`, the tests that read both surfaces, `recipe-grid-surface.md`, `docs/readme.md` and stale "sibling" comments
- [ ] tests: every remaining Flow branch, the flip probe and the transposed probes inside their gates
- [ ] run tests

## Post-Completion

- the operator's manual smoke steps
- the Avalonia 12.2 upgrade (roadmap slice `avalonia-12-2`) updates the guard's constant after re-verifying the transposed overrides
