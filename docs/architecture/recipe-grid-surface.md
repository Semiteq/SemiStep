# Recipe Grid Surface

## Overview

The recipe grid is consumed through the abstraction `IRecipeGridSurface`
(`SemiStep.UI/RecipeGrid/IRecipeGridSurface.cs`). Two concrete surface + view pairs exist —
canonical (rows = steps, columns = parameters) and transposed (rows = parameters,
columns = steps) — plus a delegating router, `ActiveRecipeGridSurface`, that owns the
orientation choice. Consumers hold one `IRecipeGridSurface` (the router) and survive
orientation flips without re-wiring; the interface itself is orientation-free, and the
concrete surfaces know nothing about switching.

The pieces:

- `IRecipeGridSurface` — the view-facing API. Selection is expressed in step indices only.
- `CanonicalRecipeGridSurface` — the canonical-orientation surface, a thin derivation of
  `RecipeGridSurfaceBase<RecipeRowViewModel>` (see "Shared surface base class" below). It keeps
  the projection alias (`RecipeRows`), the two item hooks, and the canonical-only member
  (`ColumnBuilder`). `ColumnBuilder` is
  constructor-injected into the surface solely so the view can reach it through `DataContext` —
  a trade-off originally recorded as "revisit when the transposed view lands"; the transposed
  view landed and adopted the same idiom (`TransposedRecipeGridSurface` carries
  `GridStyleOptions` as its public `GridStyle` property, the transposed view's style carrier),
  so surface-carried view dependencies reached through `DataContext` are the settled pattern
  for both orientations, not a service locator workaround.
- `CanonicalRecipeGridView` (`ReactiveUserControl<CanonicalRecipeGridSurface>`) — wraps the
  `DataGrid`, owns its event handlers (`BeginningEdit`, `CellEditEnded`, `SelectionChanged`,
  `CellPointerPressed`, `LoadingRow`), column building, and the changed-cell click-away state.
- `TransposedRecipeGridSurface` (`RecipeGrid/Transposed/`) — the transposed peer, an equally
  thin derivation of `RecipeGridSurfaceBase<StepColumnViewModel>`. It keeps the projection
  alias (`StepColumns`, one item per step), `ParameterDescriptors` (the frozen name-column
  rows, built in canonical registry order), and `GridStyle`. Each step-column wraps a reused,
  orientation-agnostic `RecipeRowViewModel`; cells are thin `ParameterCellViewModel` adapters
  over it, so changed-cell state, applicability, and the three write events have exactly one
  home.
- `TransposedRecipeGridView` (`ReactiveUserControl<TransposedRecipeGridSurface>`) — a `ListBox`
  of step-columns over the recycle-in-place `TransposedColumnsPanel` (a custom
  `VirtualizingPanel`, no DataGrid): realized element
  count is viewport-bound regardless of recipe length, and whole-column selection comes from
  `SelectionMode="Multiple"` natively. Realized columns do not render cells through a
  `FuncDataTemplate`; a view-owned pool hands each realized container a
  `TransposedColumnCellsPresenter` whose fixed per-descriptor slots rebind when the container
  re-points to a different column, and
  `TransposedCellTemplateFactory.CreateEditor` builds each slot's lazy display/editor cell (see
  "Allocation characteristics" for the recycle-in-place panel, the pooled presenter, and the lazy editor swap).
  A tunnel pointer-pressed hook implements the
  select-then-edit press model (editors would otherwise swallow the bubbling press): a plain
  left click on a not-yet-selected column selects it and focuses the item container — keeping
  Delete/Ctrl+C live — while a second click on the selected column enters edit, building the
  lazy editor for that cell; Ctrl/Shift clicks toggle/extend the multi-selection; right/middle clicks
  never change selection. A tunnel key-down handler implements the transposed arrow-key
  semantic (Right = next step, Down = next parameter), Enter commits by defocusing, and Escape
  reverts the pending text before defocusing.
- `ActiveRecipeGridSurface` — the delegating router and the single owner of orientation; see
  "Orientation switching" below.
- `RecipeGridHost` — the swap point hosted by `MainWindow.axaml`. Constructs both child views
  eagerly, keeps the view objects across flips, and swaps its `Content` on orientation changes. It
  reaches both views through `IRecipeGridView` (data context, `IsEditing`, `FocusGrid`,
  `SyncSelectionFromSurface`); `RecipeGridViewContractTests` runs both views through the shared
  view behaviors. Its template lays the empty-recipe hint over the content presenter (see "Empty-recipe hint").
  Its `Surface` property (`DataContext as IRecipeGridSurface`) has no production consumer —
  `MainWindow` reads only `IsEditing`; `Surface` is pinned by tests.

## Shared surface base class

`RecipeGridSurfaceBase<TItem>` (`SemiStep.UI/RecipeGrid/RecipeGridSurfaceBase.cs`,
`TItem : class, IDisposable`) owns everything the two orientations have in common — which is
everything except item construction:

- the `Items` projection (`ObservableCollection<TItem>`) that each derived class re-exposes
  under its XAML-bound alias (`RecipeRows` / `StepColumns`);
- `MutationSignal` dispatch (`OnMutation`): the structural handlers (append, insert, remove,
  bulk remove, action-change rebuild, full rebuild — the inserting and removing ones renumber
  the items they shift), the one non-structural in-place property update, the stale-signal
  guards (log-and-return — they protect against signal-vs-projection races, not against bad
  data), the change-mark capture before the item mutation and the restore after a
  `RecipeReplaced` rebuild (see "Undo and redo" in `cell-change-highlight.md`), and the
  post-mutation tail (selection reconcile, step start times, loop depths);
- the reactive contract members (`CanDeleteStep`, `IsReadOnly`, `EditorMustClose`,
  `SelectedStepIndex`/`SelectedStepIndices`, `SelectionRequests`) and the selection plumbing
  (`UpdateSelection`, `RequestSelection`, `CollectSelectedSteps`);
- the three write paths raised by `RecipeRowViewModel` (`OnCellValueChanged`,
  `OnSelectorValueChanged`, `OnActionChanged`) and their event wiring around item creation;
- the changed-highlight paths: `ClearChangedByClickAway` as a single linear scan over
  `RowOf(Items[i])`, the edit and selector clears on the edited row, and the capture into and
  restore from the shared `ChangeMarkHistory`;
- `Activate`/`Deactivate`, the `RecipeCoordinator.Mutated` and run-state subscriptions they own,
  and `Dispose` (items dispose themselves — hence the `IDisposable` constraint);
- the `RecipeMetadataRegistry` reference, exposed to the derived item factories as a
  `protected` property. The registry does not build combo-box items, see the paragraph after
  this list;
- one `RunStatePainter` per surface, constructed over `Items.Count` / `RowOf(Items[i])`, and the
  subscriptions to the shared `RecipeRunStateHolder` (see "Run states" below).

**Combo-box items.** The action list and one list per group come from `ComboBoxItemsProvider`
(`SemiStep.UI/RecipeGrid/ComboBoxItemsProvider.cs`), a `UiDi` singleton built from the same
registry. Each derived surface takes the provider in its constructor and passes it to the rows or
step columns it creates. `ColumnBuilder` takes it for the canonical action cell template, and the
transposed `ParameterCellViewModelFactory` reads `ActionItems` for the action cell view models. The
provider builds every list once at construction, so rows of the same group share one list instance.

**Post-mutation tail refresh.** The tail treats its two projections differently:

- **Start-times refresh incrementally**, from a `refreshFrom` index derived from the
  `MutationSignal` down to `Items.Count`. `start-time[i]` is forward-prefix-determined — it depends
  only on steps `0..i-1` — so a mutation at index `k` cannot change any start-time before `k`.
  Refreshing only from `refreshFrom` is behavior-preserving and makes an append `O(1)` instead of
  `O(rows)`, which removes the per-append string-formatting churn that previously scaled with recipe
  length.
- **Loop-depths refresh with a full `0..Count` scan** on every mutation. Loop-depth is a
  matched-bracket property, so a committed marker mutation (e.g. deleting an `EndForLoop`) can change
  the depth of rows **above** the mutation index; an incremental depth refresh would leave those rows
  stale. The scan allocates nothing (a `Math.Min` and a guarded `int` setter), so the full pass is
  free.
- **`Initialize()` seeds the baseline** by running the tail from index 0 after `FullRebuild`, so the
  first post-init mutation's incremental start-time refresh has a correct starting point (rows before
  `refreshFrom` are already populated rather than left `null`).

Two abstract hooks carry all the orientation-specific knowledge:

- `RowOf(TItem)` — maps an item to its `RecipeRowViewModel` (identity for canonical, `.Row`
  for transposed);
- `CreateItem(stepNumber, step, action)` — builds the item (canonical computes
  `BuildInapplicableColumns` and news up a `RecipeRowViewModel`; transposed news up a
  `StepColumnViewModel` with `ParameterDescriptors` and its cell factory delegate).

The derived classes are ~50 lines each: the constructor, the two
hooks, and the view-facing extras listed in their bullets above.

**Unified run-state painter.** `RunStatePainter` consumes a
`(Func<int> rowCount, Func<int, RecipeRowViewModel> rowAt)` pair instead of a concrete
collection, so one type serves both orientations.

**Fail-loud item creation.** `CreateItemChecked` resolves the step's action key against
`RecipeMetadataRegistry` and throws `UnknownActionKeyException` (an
`InvalidOperationException`, `"Step {n}: unknown action key '{key}'"`) on lookup failure,
instead of the former log-report-and-skip. A skipped item would leave
`Items.Count < recipe.StepCount` and silently desync every index-based dispatch and
`CollectSelectedSteps`. Honest scoping of "loud": the throw crashes the app only on the
`Initialize()` and `Activate()` paths (startup projection and the flip's rebuild). On the
`Mutated` dispatch path, `OnMutation` catches this specific exception, error-logs it, reports
it to the message panel, and leaves the projection as-is — matching the old skip's
user-visible outcome without the silent desync. Catching inside the handler (rather than
letting the throw escape to `RecipeCoordinator.RaiseMutatedSafely`, which wraps the whole
multicast `Mutated?.Invoke`) keeps signal delivery intact for the run-state holder and every
later-subscribed handler. The branch is defensive-only: config loading validates action keys,
and CSV import / clipboard paste run `ImportedRecipeValidator`.

## Interface member inventory

Members exist only because an existing consumer needs them (the plan's minimality rule):

| Member | Consumers |
| --- | --- |
| `Initialize()` | `MainWindowViewModel.Initialize()` |
| `StepCount` | `ClipboardViewModel` (paste insert index) |
| `IsReadOnly` | view one-shot reads (edit gating) |
| `SelectedStepIndices` / `SelectedStepIndex` | command + clipboard view-models |
| `UpdateSelection(indices)` | the view (native selection mapped to step indices) |
| `RequestSelection(int?)` | command + clipboard view-models, surface-internal action change |
| `SelectionRequests` | the view (positions native selection) |
| `CanDeleteStep` (`IObservable<bool>`, emits current value on subscription) | canExecute gates in command + clipboard view-models |
| `EditorMustClose` (no replay) | `DataGridEditorCloseBehavior.Trigger` binding in the view |
| `CollectSelectedSteps()` | `ClipboardViewModel` |

`HasSelection` and `SelectedStepIndicesChanged` were removed: no production consumer existed,
and every dead member would have to be implemented and contract-tested by each future surface.

## Two selection directions

- **View to surface:** the view translates its native selection into step indices and calls
  `UpdateSelection`. Canonical walks `DataGrid.SelectedItems`, maps rows through
  `RecipeRows.IndexOf`, and sorts ascending. Transposed reads
  `StepListBox.Selection.SelectedIndexes` — the index set the `SelectionModel` already
  maintains, pre-sorted and O(S) — rather than scanning each selected item back to its position
  through `StepColumns.IndexOf`. The step-column list is the model's `ItemsSource` with no
  collection-view wrapping, so those indices map 1:1 onto `StepColumns` and need no re-sort. The
  earlier item→index scan was O(S·N): on a 2100-step recipe with a large live selection it
  measured 2808 ms / 18.7 % of UI-thread CPU in a weighted `dotnet-trace` sample, the single
  biggest active cost, since it re-scanned the full step-column list per selected item on every
  membership change.
- **Consumer to surface to view:** consumers push a post-mutation reposition through
  `RequestSelection(int?)`; the surface writes the step into `SelectedStepIndices` itself
  (`null` clears, an index outside the items is left to the view, which ignores it too), then
  forwards it into `SelectionRequests`; the view subscribes and sets its native selection.
  The surface cannot wait for the view's echo: when the canonical `DataGrid` removes the
  selected row it selects the row that took its index, `ShiftSelection` then drops that index
  from the cache, and the request sets `SelectedIndex` to the value it already holds, so no
  `SelectionChanged` follows. `RequestSelection` is a safe no-op after `Dispose()`.

**Selection after a delete.** Delete, Ctrl+X and the toolbar buttons that run them request the
step Core suggests (`RecipeSession.RemoveStep` / `RemoveSteps`): the step that now holds the
first removed position, the new last step when the delete removed the end of the recipe, and
`null` for an empty recipe. A multi-step delete selects one step. Keyboard focus returns to the
grid (see "Default grid focus"), so Delete pressed again removes the next step. Undo and redo
arrive as `RecipeReplaced`, which clears the selection; focus stays on the grid.

**Index-shift reconciliation.** An index-shifting mutation (an insert or remove at/before a
selected step) moves the steps the cached `SelectedStepIndices` point at. The cache is
reconciled arithmetically inside `RecipeGridSurfaceBase.OnMutation` via `ShiftSelection`,
driven by the `MutationSignal`, not by any control-level selection event: `StepsInserted` shifts
each index at/after the insert up by the count, `StepRemoved`/`StepsRemoved` drop the removed
indices and shift survivors down, and `RecipeReplaced` clears the cache. This keeps the
invariant on both surfaces without an `ISelectionModel`, which matters because the canonical
`DataGrid` fires no selection push on an insert-before or a remove-of-selected. `ShiftSelection`
is a pure function of `(previous indices, signal)`; the snapshot is taken at the top of
`OnMutation` and assigned after the item mutation, guarded by sequence-equality so a mid-mutation
control push (the transposed `ListBox` on remove-selected) is not double-applied.

## Combo cells: display cell, lock and press-to-open

**Display cell.** In both grids a combo cell (the action, a group selector) is a
`LazyComboCellPresenter`: plain text, a 32 px chevron slot and, in the action cell, the loop pass pill
(see "Loop pass pill" below). The `ComboBox` exists only while the cell is edited; a realized row or
column holds no live `ComboBox` otherwise. `LazyCellPresenter` owns the swap between display and editor,
the blur exit, the commit when the presenter is detached and the end of an edit when its `DataContext`
changes. That last rule covers the canonical `DataGrid`, which recycles a row by swapping its
`DataContext` and keeps the cells attached. `CellEditCoordinator` tracks the one live editor, one
instance per grid. A canonical `ComboBox` writes back through `SelectionChanged` with a OneWay
`SelectedItem` binding, so a detached or re-entered editor never writes. Because no closed live combo
exists, a wheel notch, an arrow key or a typed letter on a combo cell can never change its value.

**Chevron.** The chevron shows only where a list can open: on the hovered cell and, in the canonical
grid, on the current cell (`DataGridCell:current`); in the transposed grid on the focused cell. A
disabled presenter (locked, inapplicable or read-only) shows none. The rules are styles on
`Path.cell-chevron` in `DataGridStyles.axaml` and `TransposedGridStyles.axaml`.

**Lock.** While the PLC runs the recipe no combo list may open. Each presenter binds `IsEnabled`: the
canonical one to `CellApplicabilityBinding.CreateApplicableAndUnlockedBinding`, which reads
`CellApplicabilityBinding.IsGridUnlocked` from the presenter itself; the transposed one to
`TransposedCellTemplateFactory.CreateEditableBinding`. `IsGridUnlocked` is an inherited attached property:
`ColumnBuilder` binds it on the `DataGrid` to `!IsReadOnly`, and a presenter outside a grid keeps the default
`false` and fails closed. The presenter reads its own value, so a detached cell logs no "Ancestor not found",
as a `FindAncestor DataGrid` leg did on every orientation flip. It reads the grid, not the surface:
`ComboBoxCellFactory` is built through `ColumnBuilder`, and a surface dependency would make a DI cycle.
A disabled presenter is not hit-testable, so a press on it still selects the row. On the lock transition
`DataGridEditorCloseBehavior` closes an open list, which ends the edit and returns focus to the grid.
The list opens from a deferred job (below), and that job re-reads the rule: a lock that arrives between
the press and the open ends the edit instead.

**Press-to-open.** Both grids open the list on a plain left press:

- Canonical: `ComboBoxPressOpener` attaches to the `DataGrid`. A tunnel handler records the presenter
  only for a plain left press while no editor is live, and it does not run for a press that arrives
  handled. So a second press on an open list, or a press that light-dismisses another list, closes that
  list and opens nothing. A bubble handler with `handledEventsToo` starts the edit after the `DataGrid`
  has taken the press for the row selection.
- Transposed: `TransposedGridSelectionController` selects the column, and the view starts the edit on
  the same press.

`LazyComboCellPresenter` opens the list from a `Background` dispatcher job after the editor is built: on
the fresh, not yet laid out editor the popup cannot focus the selected item, and the `ComboBox` ignores
Down and Enter while open. When the list closes (Esc, Enter, an item press) the presenter ends the edit
and focuses the target its grid passed in, resolved on edit entry: the `DataGrid`, or the transposed
column container. Delete and Ctrl+C then act on the step again.

## Cell keyboard contract

| Key | Combo cell | Text cell |
|---|---|---|
| Plain left press | Opens the list | Canonical: `DataGrid` default; transposed: a second press on the selected column starts the edit |
| F2 | Opens the list | Starts the edit, keeps the value |
| F4, Alt+Down | Opens the list | Nothing |
| Printable key | Nothing | Starts the edit with that character as the value |
| Enter | Picks in an open list | Commits (canonical: and moves to the next row) |
| Esc | Closes the list, keeps the value | Cancels the edit |

A canonical display cell takes no focus; the `DataGrid` keeps it. `CanonicalRecipeGridView` routes F2,
F4 and Alt+Down to the cell that carries `:current` (`DataGrid.CurrentItem` is internal in the
DataGrid package), so an arrow move followed by F4 opens the new current cell. A printable key on a current text
cell calls `DataGrid.BeginEdit`, empties and focuses the editor, and leaves the `KeyDown` unhandled.
Avalonia.Win32 drops the `WM_CHAR` of a handled `KeyDown`, so the character reaches the editor only as the
key's paired `TextInput`, in the layout and case Windows produced. Esc is handled in the tunnel before the
`DataGrid`: `DataGrid.ProcessEscapeKey` moves focus to the grid before it cancels, and the editor's
`LostFocus` binding would write the editor text, so the view first detaches that binding. The editor
text is invariant, as the model parser is, and a time editor keeps the fraction the display drops
(`00:01:30.5`), so an unchanged commit stores the value it showed. On commit a number or time editor
turns a decimal comma into a point when the text holds no point (`75,5` stores 75.5); text with both
separators goes to the model unchanged and fails there. `PropertyTimeEditingConverter.ParseForCommit`
owns this rule, not `PropertyParser`, because CSV import and paste share the model parser and keep
their "."-decimal format. In the transposed grid `TransposedGridNavigator` handles F2 on any focused display and F4 and Alt+Down
on a focused combo display; `TransposedTextCellPresenter` starts the edit on a printable key and leaves
that `KeyDown` unhandled for the same reason. Esc in a transposed text editor clears its edit target, so
the blur writes nothing, and focuses the column container, as the combo Esc does.

## Value cells: alignment and unit slot

A number cell (a property of `system_type` `int` or `float`, and the step start time) shows its value
right-aligned before a unit slot; `TextCellLayout` builds it for both grids. The slot is as wide as the
widest unit of the column (in the transposed grid, of the whole grid, because all step columns share one
width), so the numbers of one column share one right edge. `time_hms` values leave the slot empty, and
their unit does not count toward its width. Text cells and the comment are left-aligned, and editors
align as their display does. An inapplicable cell keeps its grey fill and shows no text.

## Loop pass pill

While a loop runs, the action cell of its start row shows a pill "(pass/count)" before the chevron slot,
in both grids. `RecipeGridSurfaceBase` sets `RecipeRowViewModel.LoopPassText` from
`ActiveLoops.Resolve` over the run-state holder's running line and loop counters, the same derivation
the status bar reads, so the pill and the bar cannot disagree. It recomputes only when the run state's
running line or a loop counter changes, and after every mutation, and writes only rows whose text changes. The pill is a `Border.loop-badge`
(`LoopBadge`). `LoopBadge` sets its size and font, the values the column widths reserve for it (see
`recipe-grid-column-sizing.md`); `DataGridStyles.axaml` colours it from the `LoopBadge*Brush` palette keys.
The action name trims before it.

## Run states: running, past, stop

`RecipeRunStateHolder` (`SemiStep.UI/RecipeGrid/RecipeRunStateHolder.cs`, a `UiDi` singleton) is the
only writer of run state. It derives one `RecipeRunState` from `PlcUiAdapter.ExecutionState`, the step
count and `RecipeCoordinator.Mutated`: the running line, the stop line, the finished flag, the past-row
count and the three loop counters. It publishes the state as `State` (an OAPH), `States` (the current
state on subscription, then each change; a poll that advances only the step time changes nothing) and
`RunStarts` (one signal on the first active emission of a run, never replayed). A surface subscribed
mid-run, or built after a stop, reads the current state and no run start.

Each surface's `RunStatePainter` writes three row flags from that state: `IsCurrentStep` (the running
row), `IsPastStep` (every row above the running line, also inside loops) and `IsStopStep`. On a state
change it repaints only the rows whose flags differ from the last state it painted. After `Initialize`
and after every applied mutation except `StateRefreshed` it repaints every row, so rows built, inserted
or rebuilt during a run or after a stop show the run state at once. The cell palette reads the first two; `RecipeRowViewModel.StepNumberText` reads the
first and the last and shows "► 3" on the running row and "■ 3" on the stop row. The canonical `№`
column and the transposed step header both bind `StepNumberText`, so no extra visual carries the glyph.

The PLC reports no end reason. The holder keeps the last line seen while the run was active and
decides when the run goes inactive. The inactive emission's own line counts only when it is at or past
the step count, because `PlcExecutionMonitor` publishes `PlcExecutionInfo.Empty` (line 0) on link loss, on
sync off and at every monitor start:

| Last active line | Result |
|---|---|
| at or past the step count, or the inactive emission's line is | every row past, no glyph (the run finished) |
| on a step | rows up to it past, "■" on it (the run stopped there) |
| -1 | no tint, no glyph |

`Empty` during a run carries no reading when it arrives while the link is down (`PlcUiAdapter.IsConnected`
false or sync off; both paths mark the link down before the monitor publishes `Empty`) or while an earlier
`Empty` is still unanswered. The run then stays painted as last seen, and the next real reading decides: an
active one continues the same run, so a reconnect is no run start and keeps the change marks; an inactive
one ends the run by the table above. `Empty` read on a live link, outside such a wait, is a stop. A run that
stops on line 0 during a link loss stays painted as running until the next reading other than `Empty`.

The tints and the "■" outlive the run, and a surface rebuild keeps them. The holder clears them on
every `Mutated` signal except `StateRefreshed` (save), and only while no run is active; undo, redo,
loads and the reconnect take arrive as `RecipeReplaced` and clear them the same way. On `RunStarts`
every surface clears the change marks on its rows. A rebuild during a run is not a run start, so marks
restored by it stay.

## Auto-scroll to the running step

`RunningStepFollower` (owned by the surface, timer on the DI `IScheduler`) reads the running line from
`RecipeRunStateHolder.States` and emits the running step on each line change; the view answers with `ScrollIntoView` only, never selection, current cell or focus.
The canonical view passes the first column fully in view, so the grid scrolls vertically only and keeps
the horizontal offset; with no column passed, `ScrollIntoView` aligns a partly shown first column.
A view that subscribes while a run is active, as after an orientation flip, first gets the running
step, unless a pause is on; the canonical view posts its scroll at `Background` priority, after layout.
`OperatorScrollInput` reports operator scrolling from input, never from offset changes: a tunnel
`KeyDown` with handled events included (Up, Down, PageUp, PageDown, Home, End with any modifier; in
the transposed grid also Left and Right, which move between steps there; a key whose source sits in
an open `TextBox` or `ComboBox` editor does not count), a tunnel `PointerWheelChanged` with handled
events included, and the routed `Thumb.DragDelta` and `Button.Click` from inside any `ScrollBar` of
the grid, also one created later (`ScrollBar.Scroll` is a CLR event; code-driven scrolling raises
none of these). Each input pauses following for
10 s and restarts the pause; when the pause ends during a run the grid scrolls to the running step at
once. A run that ends during the pause ends it, and nothing scrolls.

## Focus frame

The current cell shows a 2 px frame in the selection accent in both grids. This is a stated exception
to the desktop-ui rule "In a DataGrid hide the cell focus visual": the recipe grid is an editor, and
the operator must see which cell F2, typing and the arrow keys act on. The canonical frame is Semi's
`Rectangle#CurrencyVisual` and `Panel#FocusVisual > Rectangle`; the template sets their thickness, so
`DataGridStyles.axaml` raises it to 2 with `:current` / `:focus` selectors (style-trigger priority
outranks template values). The focus rectangle has a 1 px template inset, which stacked a third pixel
inside the current rectangle, so the same style sets its `Margin` to 0 and both rectangles cover the same
2 px. These parts are theme-private, so `FocusFrameTests` reads the rendered rectangles back, measures
the frame thickness on each side, and fails on a Semi update that renames, restyles or offsets them. The transposed frame is an inset
`BoxShadow` (spread 2) on the focused presenter: it draws inside the cell and moves no layout.
Read-only transposed cells hold no focusable presenter and show no frame. In the transposed grid a click
selects the step column and keyboard focus goes to the column container, so no cell frame shows until a
key moves the current cell; this is the transposed selection model, not a defect.

## Empty-recipe hint

`RecipeGridSurfaceBase.IsRecipeEmpty` is set once at the end of `Initialize` and of each applied
mutation, never per `Items` change, so a CSV load of N steps never reports empty for a frame.
`ActiveRecipeGridSurface.IsRecipeEmpty` forwards the active surface. `RecipeGridHost`'s template lays
a centred `TextBlock` (`Resources.EmptyRecipeHint`, `SecondaryForegroundBrush`) over the content
presenter. The hint is neither hit-testable nor focusable, so Ctrl+N and Ctrl+O reach the grid, and
the host's `Content` stays the active view for the orientation swap and `IsEditing`.

## Default grid focus

`RecipeGridHost.FocusActiveGrid` focuses the shown grid after layout: the `DataGrid`, or the selected
(else the first visible) transposed column. The host calls it on every orientation apply, which covers
the window opening and each flip; `MainWindow` calls it after "Новый рецепт", "Открыть", "Удалить" and
"Вырезать", whatever ran them: the key, the menu, the context menu or the toolbar button, which took
focus on its click. After a transposed delete the focus stays on a container that no longer shows the
selected step, so the call is needed in both grids.

## Orientation switching

`ActiveRecipeGridSurface` is the single owner of orientation. Everything else observes or
delegates:

- It owns reactive `Orientation` (the Core `GridOrientation` enum: `RowsAsSteps` canonical,
  `ColumnsAsSteps` transposed — the UI reuses the config enum instead of mapping it into a
  parallel one), initialized from `GridStyleOptions.Orientation` (see
  `grid-style-configuration.md`). `ToggleOrientation()` runs the flip sequence in one synchronous
  call (see "One live surface" below) and raises the change last, so subscribers that re-attach
  on the flip observe an incoming surface that already holds its rows and the carried-over
  selection, and `CanDeleteStep` shows no transient false.
- Every interface member delegates to the active surface. `Initialize()` activates only the
  surface of the configured orientation; the other one holds no rows until a flip activates it.
- The observables (`SelectionRequests`, `CanDeleteStep`, `EditorMustClose`, `HasChangedMarks`)
  are switch-subscriptions over `Orientation`: consumers keep one subscription and transparently
  follow the active surface across swaps.
- Change marks: only the active surface holds rows, so only it captures into the shared
  `ChangeMarkHistory` and `ClearAllChangedMarks` clears its rows only. See
  `cell-change-highlight.md`.
- The router does not dispose the concrete surfaces — they are container-owned singletons; DI
  disposes them.

**Host wiring and the DataContext pitfall.** `MainWindow.axaml` still binds the host's
DataContext to `{Binding RecipeGrid}`, which now resolves to the router. `RecipeGridHost`
casts it to `ActiveRecipeGridSurface` in `OnDataContextChanged`, sets each child view's
DataContext **explicitly** to the matching concrete surface (`CanonicalSurface` /
`TransposedSurface`), and subscribes `Orientation` to swap `Content` between the two views.
Explicit wiring is mandatory: letting the views inherit the router would silently null out
`ReactiveUserControl<T>.ViewModel`, because the router is not assignable to either concrete
surface type — the grid would never build. After each swap the host calls the incoming view's
`SyncSelectionFromSurface()`: the incoming surface rebuilt its rows, so the view's native
selection control holds none of them while the surface holds the carried-over selection.
Without the sync the visible highlight would diverge from what Delete/Ctrl+C act on. The
canonical view then scrolls the selected row into view at `DispatcherPriority.Background`,
after the rebuilt rows' layout; the transposed view scrolls its selected column into view.
The canonical view builds its columns on its first load, after the host applied the selection, and
building them clears the DataGrid's selection; the view ignores that clear and applies the
surface's selection again.

**One live surface.** Only the active surface follows `Mutated` and the run-state holder and
holds rows. `ToggleOrientation()` runs these steps:

1. `RequestEditorClose()` on the active surface raises `EditorMustClose`. The canonical view's
   `DataGridEditorCloseBehavior` commits the cell edit and closes an open list; the transposed
   view defocuses its editor, which commits on `LostFocus`. Both commit synchronously, so the
   edit and its `PropertyUpdated` land on the outgoing rows before they are released. A value the
   session rejects is reported as on any click-away, and the rebuilt rows show the stored value.
2. The router reads the outgoing selection.
3. `Deactivate()` on the outgoing surface captures its marks into `ChangeMarkHistory`, disposes
   its `Mutated` and run-state subscriptions, and disposes its rows (for the transposed surface
   the `StepColumnViewModel` wrappers with them).
4. `Activate()` on the incoming surface rebuilds the rows from `RecipeCoordinator.CurrentRecipe`,
   restores the marks the history holds for that recipe instance, paints the holder's
   `RecipeRunState`, refreshes the row annotations, and then subscribes to `Mutated` and the
   holder. The holder replays its current state on subscription, so the running-step follower
   resumes without a run-start signal.
5. The incoming surface takes the selection, and the router publishes the new `Orientation`.

If `Activate()` on the incoming surface throws `UnknownActionKeyException`, the incoming surface
releases the rows it built, the router activates the outgoing surface again with its selection,
keeps the orientation, and rethrows; `ToggleOrientationCommand` reports the error.

A surface built without the router is shown on its own, so its `Initialize()` activates it.
`RecipeRowUpdateSynchronizer` applies the old-vs-new step delta of every `PropertyUpdated` to the
active surface's row (recompute applicability; mark every key whose value changed; unmark a
dropped key; the surface that took the edit clears the edited cell afterwards). See
`cell-change-highlight.md` for the marking rule.

**Entry points.** The View menu carries a `ToggleType="CheckBox"` item
(`MenuViewTransposedGrid` resource) bound to `MainWindowViewModel.IsTransposedOrientation`
with `ToggleOrientationCommand`; `MainWindow.OnKeyDown` maps `Ctrl+Shift+T` to the same
command. `MainWindowViewModel` holds no orientation state of its own — both members are
pass-throughs to the router. Orientation is per-session; the config default applies on the
next launch.

## Dependency injection

`UiDi` registers `CanonicalRecipeGridSurface`, `TransposedRecipeGridSurface`, and
`ActiveRecipeGridSurface` as singletons and forwards `IRecipeGridSurface` to the router.
Interface consumers (`RecipeCommandsViewModel`, `ClipboardViewModel`) take the interface only;
`MainWindowViewModel` additionally receives the concrete router (the same singleton the alias
points to) for the orientation pass-throughs. The forwarding factory registration means the
container tracks the router twice for disposal; `Dispose` is idempotent, so the double call at
teardown is harmless.

## Mutation subscription ownership

Each surface subscribes itself to `RecipeCoordinator.Mutated` in `Activate()` and unsubscribes
in `Deactivate()` and `Dispose` — there is no external wiring and no "refresh me" method on the
interface. The inactive surface is not subscribed; the flip rebuilds it from the session.
Subscription order relative to the other
`Mutated` handlers (`PlcMonitorViewModel`, `MainWindowViewModel`, `RecipeCommandsViewModel`)
is immaterial because each handler reads only coordinator state committed before the event
fires plus its own private state — no handler consumes another handler's output within a
dispatch.

## IsEditing forwarding chain

Editing state is a view concern and is not on the interface. The chain:

1. `CanonicalRecipeGridView.IsEditing` — true during a `DataGrid` text edit (set in `BeginningEdit`
   unless cancelled for an inapplicable column, cleared in `CellEditEnded` and on view deactivation)
   and while its `CellEditCoordinator` holds a live combo editor.
   `TransposedRecipeGridView.IsEditing` — true while its `CellEditCoordinator` holds an
   active edit (its lazily-built editor focused). The transposed view has no DataGrid edit lifecycle;
   the coordinator's single active edit is the editing signal.
2. `RecipeGridHost.IsEditing` — forwards to whichever view is currently hosted as `Content`.
3. `MainWindow.OnKeyDown` — suppresses the Delete/Ctrl+C/X/V global shortcuts while
   `RecipeGridHost.IsEditing` is true, so typing inside a cell editor never deletes or
   cut/pastes steps.

## Allocation characteristics

The transposed surface previously retained ~3x the managed heap of the canonical surface for the
same recipe and churned gen0 on every mutation. The reductions land in three places:

- **Core analysis cost per mutation.** Every mutation re-analyzes the whole recipe
  (`RecipeSession.Apply → RecipeAnalyzer.Analyze`), so the analyze path is O(N) per mutation and is
  kept allocation-lean. `TimingCalculator` resolves each step's action through
  `RecipeMetadataRegistry.TryGetAction` (a non-allocating `out`-parameter lookup) instead of the
  `Result<>`-returning `GetAction`, and the snapshot's `StepStartTimes` is a dense `TimeSpan[]`
  indexed by step position rather than a `Dictionary<int,TimeSpan>`. Readers bounds-check the index
  and fall back to the old empty/missing behavior. The per-PLC-tick timing path shares
  `ExtractStepDuration`, so it inherits the same win.
- **Cell background via a converter, not a style matrix.** The transposed cell background is
  resolved by the shared `CellBackgroundConverter` over six reactive state legs
  `(ForDepth, IsPastStep, IsCurrentStep, !IsApplicable, IsChanged, IsSelected)` plus the Self host,
  applied as a local `Border.Background` MultiBinding that looks the brush up in `CellPalette` (see
  `grid-style-configuration.md`, "Cell palette").
  `IsReadOnly` is column-invariant, so it is not a reactive leg: it arrives through the per-slot
  `ConverterParameter` as a build-time constant, and the `read-only-cell` class is added statically in
  `BuildCellSlot` rather than via a `BindClass`.
  This replaces the descendant-selector background rules in `TransposedGridStyles.axaml`, avoiding
  the per-cell style-activator / dynamic-resource machinery those rules multiplied. Cell text is black
  in every state through a `TextElement.Foreground` setter on `Border.transposed-cell` and the
  `Border.transposed-cell TextBlock:disabled` rule in `DataGridStyles.axaml`, so foreground
  precedence is unchanged. The `IsSelected` leg is sourced from the presenter's own
  `TransposedColumnCellsPresenter.IsColumnSelected` (a `DirectProperty`, bound `Source = this`),
  which `TransposedColumnCellsHost` keeps in sync with the container `ListBoxItem.IsSelected`
  imperatively (one held subscription, resolved on attach, re-subscribed only when the container
  identity actually changes — stable across an in-place scroll recycle, so a scroll leaves it
  untouched; it re-resolves on surface swap / re-acquire — reset to `false` on release). It is deliberately NOT a `RelativeSource FindAncestor ListBoxItem`
  lookup: a pooled presenter is transiently off-tree (detached from any `ListBoxItem`), so that
  ancestor leg logged ~1155 "Ancestor not found" binding errors on a short scroll. The presenter
  re-announces the leg in `OnAttachedToVisualTree` so the background converter re-evaluates once the
  slot `Border` can reach the palette resources.
- **Lighter cell VMs.** Transposed cell view models are plain `INotifyPropertyChanged`, not
  `ReactiveObject` (nothing observes a cell VM reactively); `StepColumnViewModel.Cells` materialize
  lazily, so a column never scrolled to or keyboard-traversed never builds its cell VMs; and the
  per-action metadata dictionaries (Units / FormatKinds / GroupItems) are cached per
  `ActionDefinition` instead of rebuilt per row.

- **Recycle-in-place virtualizing panel (`TransposedColumnsPanel`).** Step-columns virtualize
  through a purpose-built `VirtualizingPanel` (`RecipeGrid/Transposed/TransposedColumnsPanel.cs`),
  not the horizontal `VirtualizingStackPanel` it replaced. VSP recycles a container by
  `RemoveInternalChild` (full visual + logical detach) followed by `AddInternalChild` (re-attach) on
  every viewport crossing, and a ~115-element column subtree then re-runs style-attach
  (`StyleBase.Attach` / `Setter.Instance`), property-store growth (`Dictionary.Resize`), and
  composition-visual creation (`CreateCompositionVisual`) on each recycle — a gc-verbose trace put the
  realization subtree at ~41–56% of scroll-time UI-thread allocation. `TransposedColumnsPanel`
  recycles IN PLACE, the mechanism Avalonia's own `DataGridRowsPresenter` uses: an idle container is
  hidden (`IsVisible=false`) and pushed to an idle `Stack`, never removed from the panel; on reuse it
  is shown and its `DataContext` re-points through the generator
  (`PrepareItemContainer` / `ItemContainerPrepared`). `AddInternalChild` runs once per physical slot,
  ever, so the style-attach, property-store, and composition-visual allocators are paid once per
  container and never again on scroll. Peak `Children.Count` is viewport columns plus a small buffer
  (~20-25), never the full step count.

  Uniform column width is load-bearing: every column is `ColumnWidth` wide (bound in the
  `ItemsPanelTemplate` to the `TransposedStepColumnWidth` resource), so viewport math is exact —
  `firstIndex = floor(viewportX / ColumnWidth)`, extent = `Items.Count * ColumnWidth`, arrange rect
  `(index*W, 0, W, height)` — with none of VSP's size-estimation or scroll-anchoring. The panel
  assumes a single fixed width; a width change arrives only with a new surface (= Reset), so there is
  no live re-flow path.

  Focus/edit deferral mirrors VSP exactly: the container equal to
  `KeyboardNavigation.GetTabOnceActiveElement(ItemsControl)` (the selection anchor) is NOT unrealized
  when scrolled out of the window — it stays measured and arranged, and a
  `TabOnceActiveElementProperty` listener releases it once the anchor moves. This lets a
  container-focused selected column survive scroll-out. An open editor holds keyboard focus itself, so
  the editor (not its container) becomes the `TabOnceActiveElement`; that container is unrealized
  normally and commits through the `ContainerClearing` hook (see the commit-before-rebind hook below).

  **Allocation gate.** The keep-attached panel is only half the recycle fix; the child-recycle half
  below ("Child recycled in place") lands the other half and carries the chain's first attached
  after-trace. The realization-subtree allocation is now an automated black-box gate: the perf
  harness (`SemiStep.Tests/Performance/`, see `docs/perf/README.md`) asserts `FreshVisualInstances == 0`
  across a scrolled round-trip and gates bytes per realized column against a committed baseline, so
  the scroll-rebuild regression this fix removed is caught by an explicit test rather than by hand.
  Only the composition/Skia share stays a manual step on the Release build against a ~2100-step recipe
  (`CreateCompositionVisual` / `CreateSKFont` are costs headless cannot see, so felt smoothness on
  real hardware stays the manual oracle). Headless tests pin the keep-attached contract
  (container reuse across scroll, no `DetachedFromVisualTree` on scroll, bounded `Children.Count`,
  focus-anchor deferral, selection round-trip).

- **Child recycled in place (`TransposedStepListBox`).** The panel keeping the container attached was
  only half the recycle fix. On every recycle the generator's
  `ItemContainerGenerator.ClearItemContainer` clears the container's `Content` AND `ContentTemplate`;
  the item `DataTemplate` is typed (`x:DataType="StepColumnViewModel"`) and cannot match the
  intermediate `null`, so `FindDataTemplate` falls to `FuncDataTemplate.Default`, which flips
  `ContentPresenter._recyclingDataTemplate` and DISCARDS the recyclable child. `PrepareItemContainer`
  then restored `Content` and rebuilt the whole ~115-element column subtree from scratch (plus two
  throwaway default-template `TextBlock`s per cycle), re-attaching it to the visual tree and re-running
  `ApplyStyling` / `StyleBase.Attach` / `CreateCompositionVisual` and re-acquiring the pooled presenter
  — the exact cascade `VirtualizingStackPanel.RecycleElement` pays, reproduced inside the keep-attached
  panel. `TransposedStepListBox : ListBox` closes the gap with three overrides:
  `ClearContainerForItemOverride` skips base (clears only `IsSelected`, so the child survives),
  `PrepareContainerForItemOverride` re-points `Content` explicitly on a recycled container (base
  `SetIfUnset` skips an already-set `Content` and would leave the stale column), and
  `StyleKeyOverride => typeof(ListBox)` keeps the Semi.Avalonia control template and the type-scoped
  selectors resolving. Both prepares now resolve the SAME `IRecyclingDataTemplate`, so
  `ContentPresenter` recycles the existing child in place: a scroll reuse touches nothing but a
  `DataContext` re-point — the panel kept the container attached, this keeps the child attached, and
  together the two land the full recycle-in-place win. The overrides depend on Avalonia's
  `SetIfUnset` / `IsSet` / ClearContainer semantics. `AvaloniaVersionGuardTests` holds the Avalonia
  version they were verified against and fails when the referenced package differs; re-verify both
  `TransposedStepListBox` and `TransposedColumnsPanel` before updating its constant.

  **Acceptance — first round shipped WITH its after-measurement.** Every prior perf round in this
  chain deferred the after-trace and reopened as "no perceptible change". This one carries an
  agent-run headless trace gate: a fixed scripted workload (300 viewport round-trips, add/remove 50
  steps, a 200-step execution-tick sweep) captured before and after under `dotnet-trace`, compared
  against pre-committed numbers. Results — attach/styling frame sum
  (`OnAttachedToVisualTreeCore` + `StyleBase.Attach` + `ApplyStyling`) collapsed **131 587 → 1 181 ms**
  (0.9% of baseline; `OnAttachedToVisualTreeCore` ABSENT under scroll-phase `Realize`);
  `MeasureOverride` inclusive **129 354 → 24 529 ms** (−81%); host re-attaches **36 → 0** per
  round-trip; viewport-jump allocation **1 008 701 → 235 399 B/realized column** (4.3× lower,
  WideParams). One honest caveat: the `MeasureOverride` absolute bar (Gate #2) missed its target by
  445 ms / 1.8%. The bar was derived as `baseline − 0.8 × attach_sum`, but the baseline attach sum
  (131 587) exceeds baseline `MeasureOverride` (129 354) because `StyleBase.Attach` nests inside the
  `OnAttachedToVisualTreeCore` cascade and part of the attach work runs outside `MeasureOverride`
  (initial window attach, add-step `AddInternalChild`), so the bar mis-assumed the whole attach cost
  lived inside `MeasureOverride`. The fix's success rests on Gate #1 (attach provably gone) and Gate #3
  (host re-attach 0) plus the 81% `MeasureOverride` drop; the 1.8% miss is the documented frame-overlap
  artifact, accepted, not a root-cause failure.

- **Pooled cell presenter, now a per-surface factory (the source of canonical parity).** The dominant
  transient cost is per-realized-column, not retained heap (six gcdumps confirmed the heap plateaus).
  The canonical `DataGrid` is cheap on scroll because it RECYCLES realized rows — a recycled row
  rebinds its subtree to the new data instead of rebuilding it. The transposed grid mirrors that.
  Realized columns do not render cells through a `FuncDataTemplate`: `TransposedColumnCellsHost` (a
  `Decorator` in the `ItemTemplate`) hands each container a `TransposedColumnCellsPresenter` (a
  `StackPanel` subclass building one cell `Border` slot per `ParameterDescriptor`, no per-cell
  `ContentControl`), and each slot binds its `DataContext` to `Cells[i]` via `CellSlotConverter`
  (index passed as `ConverterParameter`), so a container re-pointing from `columnA` to `columnB`
  rebinds every slot from `columnA.Cells[i]` to `columnB.Cells[i]` and the subtree persists rather
  than rebuilds. Under recycle-in-place the host never detaches on scroll, so it holds one presenter
  for life and rebinds it (never re-acquires) when its column changes. `TransposedColumnCellsPool` is
  therefore demoted from a scroll-time cycle to a **per-surface presenter factory**: it serves only
  the surface-swap teardown — a `RecipeReplaced` / Reset detaches every container
  (`RemoveInternalChild` on all children, realized and idle), each host releases its presenter into
  the dying pool, and the next surface's pool starts fresh. Cell height and the frozen left
  name-column alignment are unchanged. Slots are only built for actually-realized columns, so the
  never-realized-column `Lazy<>` optimization stays intact.

- **Lazy display/editor swap for both cell kinds.** With reuse in place, live editors also leave the
  jump hot path, and the remaining fresh-container weight is cut by rendering a display `TextBlock` by
  default and building the `TextBox`/`ComboBox` editor only on edit entry. `LazyCellPresenter`
  is the shared base; `TransposedTextCellPresenter` (display via `PropertyTextEditingMultiConverter`)
  and `LazyComboCellPresenter` (display via `ComboBoxDisplayTextConverter`, showing the selected
  item's text) each build their editor lazily and swap back to the display on commit/blur. A single
  view-level `CellEditCoordinator` owns the one active edit across both kinds — the
  display→editor swap, focus, commit, and revert — so `IsEditing`/`GetActiveEditor`/`CloseActiveEditor`
  and exit gating have one definition and one reset point on recycle. Read-only and inapplicable cells
  stay display-only. The select-then-edit gesture is preserved: the first press selects the column
  without editing, and a second press on the sole selected column (or F2 / a printable keystroke on a
  focused display visual) enters edit; `FindFocusableEditor` targets the display presenters so arrow
  navigation traverses cells and enters edit on demand. When no cell is in edit a realized column holds
  only display `TextBlock`s — zero live `TextBox`/`ComboBox`.

- **Commit-before-rebind hook.** Once editors persist across a rebind, the old commit path (editor
  destroyed → `LostFocus` → commit) no longer fires reliably: a focused persistent editor whose
  container rebinds in place raises no `LostFocus`, and the OneWay display binding would overwrite the
  pending text — silent edit loss. An explicit commit runs before the slots rebind:
  `TransposedColumnCellsPresenter.CommitActiveEditor` (invoked from its `OnDataContextBeginUpdate`,
  which Avalonia calls top-down and stops at children whose `DataContext` is locally set, so it fires
  while the editor still holds its pending text and captured cell). On a scroll recycle-out the host no
  longer detaches (it only hides — see "host never detaches on scroll" above), so the commit runs from
  the view's `TransposedRecipeGridView.OnContainerClearing` hook: it finds the still-attached presenter
  and commits it before the container rebinds. That view hook is the primary scroll-recycle-out commit
  path; the host's own release path now commits only on surface-swap teardown, when a container is
  genuinely detached. The `_editingCellProperty`/captured-cell stale-guard remains the backstop so a
  still-focused editor cannot write into the cell it was rebound onto.

- **Measured result.** These figures were captured under the earlier `VirtualizingStackPanel` +
  pooled-rebind path; they measure the pooled-presenter reuse, not the recycle-in-place panel that
  later replaced VSP (whose byte/gen0 allocation is now gated by the black-box perf harness — see the
  recycle-in-place panel note above and `docs/perf/README.md`). On the viewport-jump metric (one `ScrollIntoView(last)` frame
  after a round-trip, so it exercises container recycling), transposed bytes per realized column dropped
  from ~14.5x the canonical recycled-row cost to ~1.03x (WideParams, 36 cells/column) and from ~2.3x to
  ~0.69x (WithGroups, 5 cells/column); gen0/add fell from ~2.58 to ~0.17-0.25 (WideParams) and from
  ~0.42 to ~0.00-0.08 (WithGroups). With no cell in edit the live-editor census is 0.

- **Known follow-ups (separate PRs, not this change).** Two items are recorded, not done. First, the
  `TransposedColumnCellsHost` + `TransposedColumnCellsPool` indirection is now dead weight: post-fix the
  host never detaches on scroll, so its acquire/release cycling is gone and one presenter can be inlined
  per physical container — a deliberate follow-up touching surface-swap teardown, `CommitActiveEditor`
  ordering, and `_editCoordinator.Reset`. Second, the residual render-thread `CreateSKFont` text-shaping
  cost is headless-invisible (no Skia in the trace); if the live re-trace still shows it hot, add a
  display-text `TextLayout` cache keyed by (string, typeface, size), since grid values repeat heavily.

## Transposed container overrides

`TransposedStepListBox` and `TransposedColumnsPanel` replace parts of the framework container
lifecycle (see "Child recycled in place" above). The rules below keep those overrides correct. Each
code site has a short comment that points here.

- **Style key.** `TransposedStepListBox.StyleKeyOverride` returns `typeof(ListBox)`. The style key
  selects the implicit `ControlTheme` and matches bare-type selectors, and it defaults to the runtime
  type. With the subtype as key, the box gets no Semi.Avalonia `ListBox` template (no `ScrollViewer`,
  no realized containers), and the type-scoped selectors in `TransposedGridStyles.axaml`
  (`ListBox.transposed-grid` and its descendants) stop matching.
- **Clear resets only `IsSelected`.** `ClearContainerForItemOverride` does not call base, because the
  base clear sets `Content` and `ContentTemplate` to null and destroys the recyclable
  `ContentPresenter` child. It must still clear `IsSelected`: `ContainerForItemPreparedOverride` writes
  a set `IsSelected` back into the selection model, so a container reused from a selected column onto
  an unselected column would carry the selection over.
- **Unmap before clear.** The `IsSelected` clear has no guard. It is safe because the panel removes a
  container from its realized set before it clears the container: `IndexFromContainer` then returns
  -1, and `SelectingItemsControl.ContainerSelectionChanged` does nothing. `TransposedColumnsPanel`
  keeps this order on Reset: `OnItemsReset` first unmaps the realized and deferred containers
  (`_realized`, `_deferredElement`), then calls `ClearItemContainer` on them. A clear while the
  container is still mapped fires a false `Selection.Deselect` on an index of the old collection. Reset
  does not clear idle containers again: they were cleared when they were unrealized, and a second clear
  fires `ContainerClearing` twice.
- **Dormant `RefreshContainers` constraint.** `ItemsControl.RefreshContainers` runs on an
  `ItemTemplate` or `DisplayMemberBinding` change and relies on the clear to reset `ContentTemplate`.
  The `ItemTemplate` of this `ListBox` never changes, so the skipped base clear has no effect today. A
  future `ItemTemplate` swap would keep the old template without an error, so that change must revisit
  `ClearContainerForItemOverride`.
- **Prepare sets `Content` before base.** Base `PrepareContainerForItemOverride` sets `Content` through
  `SetIfUnset`, and `ValueStore.IsSet` is true for a recycled container that still holds its prior
  column (set by `SetCurrentValue` on the previous prepare). Base would skip the set and leave the old
  column, so the override sets `Content` first. The guard tests `ContentProperty`, the property it
  sets, not `ContentTemplateProperty`: `IsSet` is also true for style and theme values, so a
  template-keyed guard could fire on a fresh container that a style gave a `ContentTemplate`. The guard
  only avoids a redundant set. A false hit sets `Content` to the item base is about to set, so the guard
  does not gate correctness.
- **Selection leg announced again on attach.** The cell background MultiBinding resolves its brushes
  through the attached slot `Border`. A pooled presenter's legs settle while it is detached, so the
  converter first runs with no reachable resource host and yields no brush.
  `TransposedColumnCellsPresenter.OnAttachedToVisualTree` raises `IsColumnSelectedProperty` again so
  the converter runs once the `Border` can reach the palette resources. (The old `RelativeSource`
  ancestor leg did this implicitly when it found its `ListBoxItem`.) The notification passes the
  negated value as the old value, because an old value equal to the new one is coalesced away. This is
  safe because the only consumer, the background MultiBinding, reads only the new value.

## Performance measurement discipline

Each transposed-grid performance round is gated on measurement, not on felt lag or code review.
The lessons from these rounds are now pinned by the black-box perf harness
(`SemiStep/SemiStep.Tests/Performance/`); its commands, gate hierarchy, re-baseline flow, and
headless blind spots are documented in `docs/perf/README.md`.

The rules:

- **Open with a weighted trace.** Before touching code, capture a weighted CPU trace
  (`dotnet-trace`, viewed in Speedscope) plus GC counters (`dotnet-counters` on
  `System.Runtime[time-in-gc,gen-0-gc-count]`) on the scripted 2100-step scroll+add scenario. The
  round targets whatever the trace names as the dominant active cost, not a suspected hotspot. The
  `IndexOf`-in-N selection scan was found this way; three prior rounds that measured allocation and
  binding errors never surfaced it because it was CPU self-time, not heap.
- **Pre-commit the exit number.** Write the exit criterion as a concrete number before the code
  (for the selection fix: per-selection-event cost must not scale with N). Ship the after-trace
  with the change so the collapse is documented, not asserted.
- **Keep a checked-in regression instrument.** `TransposedSelectionCostProbe`
  (`SemiStep.Tests/Performance/`, an xunit v3 explicit test (`Explicit = true`), `Category=Performance`,
  not run by default and skipped in CI) holds the selection size constant while the step count
  grows and asserts that the per-event cost stays flat. Its sizes, threshold and the ratio a
  restored `IndexOf` scan produces are in `docs/perf/README.md`, "TransposedSelectionCostProbe".
  This is the guard that catches the class of regression by instrument rather than by manual
  complaint.

## Context menu placement

The grid's context menu lives on the `Panel` wrapping `RecipeGridHost` in `MainWindow.axaml`
because its commands bind to `MainWindowViewModel`. Right-clicks over grid rows bubble
`ContextRequested` out of the DataGrid unhandled; a headless test in `RecipeGridHostTests`
pins this.

## Framework diagnostics logging

Avalonia framework diagnostics (binding errors, layout warnings, and the rest) are forwarded into
the app's Serilog pipeline by a custom `Avalonia.Logging.ILogSink`, `AvaloniaSerilogSink`, installed
via `LogToSerilog()` in `BuildAvaloniaApp` (`App.axaml.cs`) in place of `LogToTrace`. `LogToTrace`
routed diagnostics to `System.Diagnostics.Trace`, where under a debugger each write is a synchronous
`OutputDebugString`; a binding-error storm on the UI thread then froze the grid under F5 while
Release stayed smooth. The Serilog sink neutralizes that freeze mechanism and unifies the two log
channels.

The sink runs at minimum `Warning`, across all `LogArea`s, with a per-`(area + template)` throttle
(first 20 in full, then every 500th carrying the running count) so a repeating template cannot flood
the file. It forwards the template and args structured (not pre-formatted) under a
`SourceContext` of `"Avalonia.<area>"`, mapping the Avalonia log level to the Serilog level by an
explicit switch.

A healthy build logs zero binding errors. That invariant is enforced in headless tests by
`BindingErrorGuard` (`SemiStep.Tests/UI/Helpers/BindingErrorGuard.cs`), an `IDisposable` that
installs a collecting `ILogSink` for the duration of a test, records `LogArea.Binding` events, and
restores the previous sink on dispose. `TransposedSelectionBindingTests.ScrollSweepAndSelect_LogsZeroBindingErrors`
wraps a transposed scroll start→end→start plus a column select in the guard and asserts zero binding
errors (down from ~1155 before the presenter-sourced selection fix above).
