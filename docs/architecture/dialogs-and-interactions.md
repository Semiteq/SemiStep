# Dialogs and Interactions

How a view-model-driven dialog reaches the screen without the view model depending on
`Avalonia.Controls.Window`. Read this before adding a new dialog that a view model opens.

## The convention

A view model that needs to show a dialog declares a ReactiveUI `Interaction<TInput, TOutput>` as a
property, constructed in its constructor, and calls `await interaction.Handle(input)` where it once
newed a window. It never references `Window`, never news a concrete dialog type, and never holds a
back-reference to the view.

The view supplies the window. `MainWindow.WhenActivated` registers one handler per interaction with
`.RegisterHandler(HandleX).DisposeWith(disposables)`; the handler news the concrete dialog, `await`s
`ShowDialog(this)`, and calls `context.SetOutput(...)` with the result. This is the same idiom the
file pickers already use (`RecipeFileViewModel.OpenFileInteraction` / `SaveFileInteraction`), so a new
VM-driven dialog follows an established pattern rather than inventing one.

`MainWindowViewModel` routes three dialogs this way, the conflict dialog through its `ConflictFlow`
(`PlcConflictFlow`):

- `ShowStyleEditorInteraction` (`Interaction<GridStyleEditorViewModel, Unit>`) — the grid style editor.
  The VM builds and `LoadAsync`es the editor view model, then hands it to the interaction; the handler
  news `GridStyleEditorWindow { DataContext = context.Input }`.
- `ResolveConflictInteraction` (`Interaction<PlcConflictDialogViewModel, PlcConflictChoice>`) — the PLC
  recipe conflict dialog. `PlcConflictChoice` has four values: `Closed` (the default: title bar X, Esc,
  Alt+F4), `KeepLocal`, `LoadFromPlc` and `LinkLost`. The handler news `PlcConflictDialog(context.Input)`
  and reports `dialog.Choice`; `PlcConflictDialog.OnKeyDown` closes the dialog on Esc.
  `PlcConflictFlow.HandleConflictAsync` maps `KeepLocal` to `KeepLocal` and `Closed` to `Dismissed`,
  and passes the answer to `PlcLifecycleManager.ResolveConflict` with the conflict's comparison ID. A
  handler that throws or is missing, and a throw during the take, is `DialogShowFailed`. `Dismissed` and
  `DialogShowFailed` turn sync off. An answer whose comparison a link drop, a newer comparison or sync off
  made stale changes nothing.
- `LinkLost`: when `PlcUiAdapter.PlcConflictOpenChanges` reports the conflict closed while its dialog
  is open, the view model calls `PlcConflictDialogViewModel.Withdraw`, and the dialog closes itself with
  `LinkLost`. The view model sends no answer, so sync stays on, the write pause holds, and the next
  connect compares again. A conflict that went stale before its dialog opened shows no dialog.
- `LoadFromPlc` runs `PlcRecipeTake.RunAsync`, the conflict take. On a dirty recipe it first asks through
  `RecipeFileViewModel.ConfirmDiscardAsync` (see "Unsaved changes"); a `false` answer there shows the
  conflict dialog again. Then `IsReading` turns on the busy look (`MainWindow`'s transparent `BusyOverlay`
  with a wait cursor, and a tunnel `KeyDown` handler that marks every key handled) and the link slot's
  `TakeReading` kind. The take reads the PLC recipe again through `PlcLifecycleManager.ReadRecipeForTakeAsync`,
  and stops waiting after `PlcRecipeTake.ReadBound` (10 s) on the injected scheduler, whether or not the
  read honours its cancellation. `PlcLifecycleManager.TakeConflictRecipe` then decides on the UI thread:
  a failed read ends the conflict with `PlcTakeReadFailedError` and declares link loss; an empty or
  uncommitted PLC recipe ends it with a write of the screen recipe and `PlcRecipeAbsentWarning`; an
  identical one ends it in sync; a screen recipe that changed since the answer returns
  `ScreenChanged`, and the take asks again; otherwise the PLC recipe is loaded. Both takes, this one and
  the reconnect take, load through `PlcComparisonAnswers.TakeLocked`, which ends the write pause without a
  write and sets the sync status to `Synced`. `PlcUiAdapter` then calls `RecipeCoordinator.CompletePlcTake`,
  which raises `RecipeReplaced` on `Mutated` and `PlcRecipeTaken`, and
  `RecipeFileViewModel` drops the file name and sets `IsTakenFromPlc`, so the title shows the
  `WindowTitlePlcRecipe` name (Recipe from PLC) and Save opens save-as until a save-as, New or Open succeeds.
  A conflict or a reconnect take that arrives during a save waits for the save to end (see "App flows"), so
  a saved file name never lands on a taken recipe. Before the read the take checks that its conflict is still
  current;
  a conflict a link drop made stale during the prompt or its save ends the take without a read and without
  showing the dialog again; a save the operator chose still runs. A close request while `IsBusy` is ignored
  (see "App flows").
- `RequestCloseInteraction` (`Interaction<Unit, Unit>`) — `File > Exit`. The handler calls `Close()`,
  which runs `OnWindowClosing`'s dirty-close guard (see `exit-flow.md`).
- `PlcExit.ConfirmCloseInteraction` (`Interaction<PlcExitDialogViewModel, PlcExitChoice>`) — the exit dialog when
  the PLC lacks the screen recipe. `PlcExitCheck` wraps it in `AppFlows.ShowDialog()`; the handler news
  `PlcExitDialog`. `PlcExitCheck.IsSending` is the second source of `IsBusy`, beside the take's `IsReading`. See
  "PLC check at exit" in `exit-flow.md`.

`RecipeFileViewModel.UnsavedChangesInteraction` (`Interaction<Unit, UnsavedChangesChoice>`) asks
before "Создать рецепт" or "Открыть рецепт" drops a dirty recipe; see "Unsaved changes" below.

Because the dialog now goes through an interaction, the flow is unit-testable headless: a test
registers a fake handler and asserts the VM behavior with no `Window` in play. A missing handler
raises `UnhandledInteractionException` instead of silently dropping the dialog, so the conflict flow's
try/catch turns that into the `DialogShowFailed` answer rather than a no-op.

## App flows

An app flow is an operator command that can open a dialog, from its start to its end: New, Open, Save,
Save As, the style settings window, the conflict dialog with its take, and the exit flow. The gaps between
chained dialogs and the native file pickers belong to the flow. A native picker is not an app window, so
counting open windows would read the gap between a prompt and its picker, and the picker itself, as idle.

`AppFlows` (`SemiStep.UI/Coordinator`, one DI singleton, UI thread only) is the one counter.

- `Begin()` opens a flow scope. Each command takes it at its first line with `using`, so the scope ends in
  a `finally` even when the command throws. Scopes nest: exit, then prompt, then Save, then Save As.
- `ShowDialog()` wraps each `Interaction.Handle` that shows a dialog or a picker, and the unsaved-changes prompt
  of the exit in `ExitFlow.CloseOrKeepAsync`. It also counts as a flow. `IsDialogShown` is true inside it. The scope
  sits at the call site in the view model, not in the window handler, so a test handler that replaces the
  window handler still counts.
- When the count reaches zero, `AppFlows` raises `KeptCloseDue` first (only for a kept close request) and
  then `Idle`, if the count is still zero.
- `ShowDialog()` drops a kept close request: the flow now has a window in front for the operator to answer.
- `MainWindow.OnClosed` calls `ShutDown()`. From then on `IsIdle` stays false and no event is raised, so
  a scope that ends after the exit closed the window starts no comparison and no close.

Who reads it:

- A conflict that arrives while a flow runs waits: `PlcConflictFlow` keeps it and shows no dialog. The
  unanswered offer keeps `IsConflictOpen` true, so the link slot shows the conflict and the write pause
  holds. On `Idle`, `PlcUiAdapter.CompareAgain` asks Core for a new comparison against the current
  screen recipe. It may end the conflict, take the PLC recipe, or raise a conflict that shows the dialog
  with current step counts. Core starts nothing when a link drop or sync off made the waiting conflict
  stale, skips the version read, because the link has not dropped since, and runs the comparison on the
  thread pool.
- The conflict dialog itself runs inside a flow, so a second conflict waits too. At most one conflict
  dialog exists.
- A reconnect take while a flow runs becomes a waiting conflict: `PlcUiAdapter` passes
  `isAppFlowRunning` to `PlcLifecycleManager.ApplyRecipeFromPlc`.
- `MainWindow.OnWindowClosing`, after the `_forceClose` and shutdown checks, asks
  `ExitFlow.HandleCloseRequest` what to do and only carries out the answer: while `IsDialogShown` or
  `IsBusy`, the close request is ignored and the topmost owned window is activated, which also brings a
  native picker forward with its owner. In a flow phase with neither, for example a save's file write, the
  request is kept with `KeepCloseRequest`. `KeptCloseDue` then calls `Close()`, which runs the normal exit
  checks. The exit flow uses the same scopes; there is no second guard flag.

Covered by `AppFlowConflictTests` and `AppFlowCloseTests`.

## The view-side boundary

One dialog deliberately stays in view code-behind and is **not** routed through a VM interaction,
because it is a window-lifecycle concern the view model cannot own:

- **Exit confirmation** — `ExitConfirmationDialog`, shown from `MainWindow.OnWindowClosing` through
  `ExitFlow.CloseOrKeepAsync`, which gets the window's `ShowUnsavedChangesDialogAsync` as its prompt. It hangs off `WindowClosingEventArgs` / `e.Cancel` / `Close()`, state that
  belongs to the window's own `Closing` event. The dialog and the meaning of each answer are shared
  with New and Open; see "Unsaved changes" below.

A view showing a dialog in response to its own lifecycle event is correct MVVM, not a violation. The
path runs as an `async void` event handler, so it carries its own try/catch guard; the global backstop
installs no Avalonia dispatcher hook and cannot catch an `async void` throw. That guard remains in
place and is not superseded by the interaction convention above. See `error-reporting.md` for the
guard rationale and `exit-flow.md` for the exit path.

## Unsaved changes

Three actions drop the current recipe: closing the window, "Создать рецепт" (menu item and
Ctrl+Shift+N) and "Открыть рецепт" (menu item, toolbar button "Открыть" and Ctrl+O). On a dirty recipe each one shows
`ExitConfirmationDialog` with Save / Don't save / Cancel. The dialog text does not name the action.
On a clean recipe nothing is asked.

- `RecipeFileViewModel.ResolveUnsavedChangesAsync` is the one home of the answers. Save runs
  `SaveRecipeCommand`, which goes through save-as when the recipe has no file, and returns `true` only
  after a successful save that leaves the recipe clean. An edit or a PLC apply during the write makes
  it return `false`, so the window stays and New or Open does not replace the recipe. A cancelled
  save-as, a failed save, an exception and a save already in flight return `false`. Don't save returns `true`. Cancel and a dismissed dialog return `false`.
- New and Open call it through `UnsavedChangesInteraction` before they act, so Open asks before the
  file picker. `false` leaves the recipe untouched.
- A run that starts while the prompt or the Open picker is open blocks the action:
  `RecipeFileViewModel` checks `IsRecipeActive` after each dialog and reports one warning
  (`RunBlocksOpenOrNew`). A cancelled dialog reports nothing.
- New and Open are disabled while `SaveRecipeCommand` or `SaveAsRecipeCommand` runs, so a save that
  ends late cannot point `CurrentFilePath` at a different recipe.
- The close path calls it from `ExitFlow.CloseOrKeepAfterAsync`, then runs the PLC check, and closes on `true`.
  It keeps its own dirty check, because `OnWindowClosing` must set `e.Cancel` before the first `await`.
- `MainWindow.ShowUnsavedChangesDialogAsync` is the one place that news the dialog. Both the close
  path and the interaction handler call it.

Covered by `RecipeFileUnsavedChangesTests` (stub handler, each answer for New and Open, save-as, a
cancelled save-as, a failed save, no prompt when clean), `MainWindowUnsavedChangesTests` (the real
dialog from Ctrl+Shift+N and Ctrl+O) and `MainWindowExitFlowTests` (the close path).

## Window shortcuts

`MainWindow/WindowGestures.cs` is the one gesture table. Each menu item in `RecipeMenuBar.axaml`
shows its gesture from the table, each toolbar tooltip prints the same text (`TipOf`), and
`MainWindow.OnKeyDown` runs the item whose gesture matches the key (`RecipeMenuBar.ItemFor`). The pattern follows SemiPlot
(`MainWindow.OnKeyDown` plus `AppMenuBar.GoItemFor`).

- No `Window.KeyBindings` and no `HotKey`: both take the key from a focused `TextBox` (probed
  2026-11-25; re-probe after an Avalonia upgrade, which `AvaloniaVersionGuardTests` flags). A
  `MenuItem.InputGesture` alone only prints the gesture.
- The handler skips a handled event and an event whose source is a `TextBox`. A `TextBox` lets
  Ctrl+N, Ctrl+S and F2 through unhandled, so testing `Handled` alone is not enough.
- Delete, Ctrl+C, Ctrl+X and Ctrl+V also skip while a cell is being edited: `RecipeGridHost.IsEditing`
  or a key source inside a `ComboBox` whose list is open. A canonical combo cell lives in
  `CellTemplate`, so its open list is not a `DataGrid` edit.
- After Delete and Ctrl+X the next step stays selected and focus returns to the grid, so the key
  repeats; see "Selection after a delete" in `recipe-grid-surface.md`.
- Ctrl+Shift+T runs from an open cell editor too: it commits the value and only changes the view.
- Ctrl+Shift+Z is a second redo gesture; the menu prints Ctrl+Y. Alt+F4 is display-only on
  "Выход" and the handler never runs it.
- The handler searches the items of every top-level menu and asks `ICommand.CanExecute` itself.
- F2 stays a grid key (`DataGrid` and `TransposedGridNavigator`).
