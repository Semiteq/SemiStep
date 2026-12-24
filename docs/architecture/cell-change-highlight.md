# Changed-Cell Highlight (issue #63)

## Overview

When a row's action changes, the step is reinitialized with default values, comment included;
the operator may not notice. Issue #63 adds a visual signal: a cell whose value the change
altered gets an orange background (`#FFCC80`). The highlight survives PLC sync and clears on the
explicit events below.

The highlight is a pure UI annotation. It does not call into the seed/recompute machinery itself;
it compares the step before and after a change (the machinery lives in `SemiStep.Core` / the
coordinator) and keeps the result as a parallel per-row set and a parallel attached property, reusing the
inapplicable-cell mechanism (the per-row set + per-column attached-property + style cascade). See
`nested-actions.md` for that base machinery.

## Where the state lives: UI only

The highlight is an editing-session annotation, not recipe data. `Step` and the rest of
`SemiStep.Core` stay ignorant of it. The state is a per-row set of changed column keys on the
view-model:

- `RecipeRowViewModel.ChangedColumns : IReadOnlySet<string>` (OrdinalIgnoreCase, init empty,
  `RaiseAndSetIfChanged`). Mutators each assign a **new** set instance so the one-way cell
  binding re-fires; mutating in place would not notify (same contract as `InapplicableColumns`):
  `MarkChanged`, `ApplyChangedDelta`, `ClearChanged`, `ClearAllChanged`, plus an `IsChanged`
  query used by the click-away tracker.
- The marking rule (operator decision D7, option c): a cell is marked when its new value differs
  from the value the row held for the same key before the change. A key the row did not hold
  counts as empty. One rule, no per-column cases. `RecipeRowViewModel.ChangedValueKeys(previousStep,
  newStep)` is the only place that compares; it walks the new step's keys, so a key the new step
  drops is never marked. `MarkChanged` and `ApplyChangedDelta` store the keys they get and do not
  filter.
- Consequences: an action change wipes a typed comment to empty and marks it; a comment empty
  before and after is not marked, also on a CSV-loaded step that has no comment key; a numeric
  cell is marked when its value changes and not when the new default equals the old value.

## Mechanism

- Per-row `ChangedColumns` set (above).
- Per-column `RecipeCellTheme` (`SemiStep.UI/RecipeGrid/RecipeCellTheme.cs`). A `DataGridColumn`
  carries a single `CellTheme`; its background MultiBinding takes the changed leg from
  `CellApplicabilityBinding.CreateChangedBinding(columnKey)`, which evaluates
  `set is not null && set.Contains(columnKey)`, and the inapplicable leg from the sibling binding.
- `CellBackgroundConverter` makes a changed cell's base orange (`colors.cells.changed`) and looks the
  brush up in `CellPalette`; one style in `DataGridStyles.axaml` paints it. Text stays black.

## When cells are marked

Marking happens in `SemiStep.UI/RecipeGrid/RecipeGridSurfaceBase.cs`, the base class both
orientation surfaces derive from (see `recipe-grid-surface.md`):

- **Action change** — `RebuildItem` reads the step of the row it replaces, builds the new row, and
  marks `ChangedValueKeys(previousStep, newStep)`. Each surface compares against its own old
  row, and both rows hold the same step, so both orientations mark the same cells. Only the
  action-change path marks this way; append / insert / full-rebuild do not. An undo or redo
  rebuild restores stored marks without the rule, see "Undo and redo" below.
- **Selector change** (#71 nested actions) — the coordinator raises `PropertyUpdated`, and
  `RecipeRowUpdateSynchronizer` updates the active surface's row:
  every key `ChangedValueKeys` reports is marked, held before or not, and a dropped key is
  unmarked. Key presence does not decide: a PLC-loaded step holds every action property and a
  CSV-loaded step every non-blank cell, so a selector change can overwrite a held hidden value
  with its default, and that cell is marked. The selector column itself is the operator's edit
  and is not marked: after a successful change `OnSelectorValueChanged` clears the selector key on
  the edited row. A selector switch that reseeds an active->active shared variant slot to its new
  branch default follows the same rule: `50 -> 1000` is marked, while a value-equal `50 -> 50`
  variant switch updates the unit/format text without an orange mark on that cell under D7.

## The clear triggers

- **Edit** — a new value entered into the cell. After a successful update `OnCellValueChanged`
  clears the cell on the edited row. The row would otherwise keep a mark:
  `RecipeRowUpdateSynchronizer` marks every key whose value changed, the edited one included. The cell the operator edited is
  never marked; only cells the edit changed as a consequence (a formula recalculation) keep a
  mark.
- **Click-away** — the cell is clicked, then any other cell is clicked.
  `SemiStep.UI/RecipeGrid/CanonicalRecipeGridView.axaml.cs` tracks a pending
  `(RecipeRowViewModel, columnKey)`; the pending-vs-pressed decision itself lives in
  `ChangedCellClickResolver`. On `CellPointerPressed`, if a pending cell is set and the pressed
  cell differs, it clears the pending cell's orange, then re-arms pending to the pressed cell iff
  that cell `IsChanged`. There is no `IsReadOnly` guard, so click-away still clears while PLC
  sync is active. The view does not clear the row directly: it calls the surface's
  `ClearChangedByClickAway`, which maps the row to its step index (rows that left the projection
  are skipped) and clears that row, the same path as the edit clear.
- **Clear all** — Правка > "Снять отметки изменений" and the same grid context-menu item run
  `RecipeCommandsViewModel.ClearChangeMarksCommand`. It calls
  `IRecipeGridSurface.ClearAllChangedMarks`, which `ActiveRecipeGridSurface` passes to the active
  surface. It does not dirty the recipe and adds no undo entry. Its `canExecute` is
  `IRecipeGridSurface.HasChangedMarks`: each surface keeps the set of rows that carry a mark. A
  row's `ChangedColumns` notification and an `Items` add, remove or replace adjust the set for
  those rows only; an `Items` reset rebuilds it. The router follows the active surface's value. A clear touches
  rows only and never the history, so after a clear Ctrl+Z shows the earlier state with the marks
  it had: the clear changes only the state it ran on. Click-away and the execution-start clear
  follow the same rule.
- **Execution start** — the active surface clears every row's set (`ClearAllChanged`) on
  `RecipeRunStateHolder.RunStarts` (`SemiStep.UI/RecipeGrid/RecipeRunStateHolder.cs`), once per run
  on the inactive→active edge; an already-active line change, a rebuild during a run and a surface
  built mid-run do not re-clear.

## Undo and redo

Undo and redo show each recipe state with the marks it had when the operator left it. Core never
sees most mark changes (click-away, the edit clear, clear all and execution start fire no
mutation), so the marks stay in the UI:

- One `ChangeMarkHistory` (`SemiStep.UI/RecipeGrid/ChangeMarkHistory.cs`, a `UiDi` singleton)
  serves both orientations. It maps a `Recipe` instance to one mark set per row in a
  `ConditionalWeakTable`. The table matches keys by reference, so two equal recipes, for example
  an edit to X and back to X, keep separate marks, and a recipe that drops out of history takes
  its marks along.
- The instance is the identity of a history point. `RecipeHistory` stores references, an undo
  analyzes the stored instance, and every `Recipe` mutation returns a new instance. After Ctrl+Z
  `RecipeCoordinator.CurrentRecipe` is the instance the operator left.
- One writer: only the active surface holds rows and follows `Mutated`, so only it captures.
- Capture: `RecipeGridSurfaceBase.OnMutation` stores the rows' marks under the recipe the rows
  showed, on every signal and before the rows change; `Deactivate` stores them once more before a
  flip releases the rows. At that point Core already holds the new
  recipe and the rows still show the old state. When no row is marked, the entry is removed.
- Restore: after every `RecipeReplaced` rebuild, and after the rebuild in `Activate` on a flip, the
  surface looks up the current recipe and sets each row's stored set with `MarkChanged`, bypassing
  the marking rule. A stored row count
  that differs from the shown row count restores nothing and logs a warning.
- Loads find no entry: CSV load, PLC load, reconnect apply and conflict resolve each yield a fresh
  `Recipe` instance, and New recipe yields `Recipe.Empty`, which has no rows. A fresh recipe
  therefore starts unmarked and `RecipeReplaced` carries no reason.

## Layer order

Orange is a base, not an overlay: the cell colour is base, then loop tint, then execution green, then
selection (`grid-style-configuration.md`, "Cell palette"). Orange wins the base over the read-only and
inapplicable greys, so a marked cell in a read-only column is orange. The loop tint blends over it,
and a selected orange cell shows the selection blended over orange (`#CDB69C` on the approved palette),
so both signals read at once. Orange and green never meet in the app: run start clears the marks, and
the first edit after a run clears the run's tints in the same mutation, so after an action change the
reset cells are orange and no row is past. The palette still holds the orange-plus-green colours, so
no state falls through.

The highlight persists across PLC sync because `RecipeRowViewModel.UpdateStep` only swaps the
backing `_step` and raises the indexer; it never touches `ChangedColumns`, and the same row VM
instance is reused.

## Transposed parity

Both orientation surfaces derive from `RecipeGridSurfaceBase<TItem>`, so every mark and clear
path above is implemented once in the base and applies to the transposed surface identically —
including the execution-start clear (the active surface subscribes to the shared holder's
`RunStarts`). The state lives in `RecipeRowViewModel.ChangedColumns`, and each surface owns its
**own** row instances while it is active. The transposed-specific pieces are on the view side only:

- Click-away: `TransposedRecipeGridView` resolves cell presses through the shared
  `ChangedCellClickResolver` (same no-`IsReadOnly`-guard rule) and routes the clear through
  the surface's `ClearChangedByClickAway`.
- Painting: the cell border's background MultiBinding takes `IsChanged` as its changed leg and
  resolves through the same `CellBackgroundConverter`.

Only the active surface holds rows; a flip carries its marks to the incoming surface through
`ChangeMarkHistory`. On every `PropertyUpdated` the active surface runs
`RecipeRowUpdateSynchronizer` on its row. It marks every key
`ChangedValueKeys(oldStep, newStep)` reports and unmarks every removed key. An added key with an
empty value is empty to empty and stays unmarked. An applicability recompute runs alongside. The
edited cell, a typed cell or the selector cell, is then cleared on the edited row, so only the
consequences of the edit stay marked: seeded or reseeded columns and formula-coupled cells, which receive new values inside the
same mutation.

The click-away clear fires no mutation, so the synchronizer never sees it: the acknowledging view
calls its surface's `ClearChangedByClickAway(row, columnKey)`, and the surface maps the row to a
step index and clears that row. A flip after the clear carries it, because `Deactivate` captures
the cleared rows.
