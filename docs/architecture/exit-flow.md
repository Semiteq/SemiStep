# Exit / Shutdown Flow

How the application terminates, where the unsaved-changes guard sits, and the PLC sync rules the exit
check builds on. Read this before adding a new app-exit trigger or a new PLC write path.

## The single sanctioned exit path

Every ordinary app exit must route through `MainWindow.Close()`. Closing the window raises
`Closing`, which `MainWindow.OnWindowClosing` handles: on a dirty session it sets `e.Cancel = true`
and shows the `ExitConfirmationDialog` (Save / Don't Save / Cancel); on a clean session it lets the
close proceed unless the PLC check below is due. New and Open ask through the same dialog and the
same answer handling; see "Unsaved changes" in `dialogs-and-interactions.md`.

The app runs under the default `ShutdownMode.OnLastWindowClose` (never set explicitly), so closing
the single main window cascades to process exit. This is why routing exit through `Close()` both
runs the guard and terminates the app. The process-exit cascade itself is not observable in the
headless test harness (it installs no classic-desktop lifetime); it is covered by manual
verification. The routing up to `MainWindow.Close()` is what the automated tests assert.

- A close request during an app flow is ignored while a dialog, a picker or the busy look is in front, and
  is kept until the flow ends otherwise. See "App flows" in `dialogs-and-interactions.md`.
- `File > Exit` (`MainWindowViewModel.ExitCommand`) fires `RequestCloseInteraction`, whose handler in
  `MainWindow.WhenActivated` calls `Close()` — same guard as the window's close button. The view model
  no longer holds a `Window` reference (see `dialogs-and-interactions.md`). Covered by
  `MainWindowExitFlowTests`.

## PLC sync rules

The exit check builds on these rules, and every PLC write path follows them.

### The mirror rule

While sync is on, the PLC gets only the screen recipe, and only after the operator could see any difference. The
link slot never shows "ПЛК: подключено" while the PLC may hold another recipe (`PlcLinkViewModel.Resolve`). When the
app cannot keep this true, it turns sync off and reports the reason on `PlcLifecycleManager.SyncTurnOffs` (see
"Routing rules" in `error-reporting.md`). A dialog appears only for a choice; a waiting state shows in the link slot.
A local file changes only when the operator saves.

### The write pause

`PlcSyncCoordinator` owns the write pause. `SetSyncEnabled(true)` and `HandleConnectionLost` start it: a debounced
write is dropped, and a write in flight ends or fails as before. During the pause `NotifyRecipeChanged` keeps the
newest recipe and sends nothing. Only a comparison outcome ends the pause:

- `EndWritePause` writes the newest recipe notified during the pause, or the screen recipe if none was. Callers: an
  identical, empty or uncommitted PLC recipe, "Оставить локальный", and a take read that finds the PLC recipe empty
  or uncommitted. A recipe with warnings is not written.
- `EndWritePauseInSync`: the PLC already holds the screen recipe. It drops the recipe notified during the pause and
  sets the status to `Synced`. Callers: a take, and a take read that finds the same recipe.

A conflict keeps the pause until the conflict ends, also while it waits for an app flow. `PlcSessionSnapshot` carries
`IsWritePaused`, and the link slot shows it as `Comparing`, or as `Conflict` while a conflict is open.

### How a screen recipe reaches sync

The dependency runs one way: Plc depends on Recipes, and no source file under `SemiStep.Core/Recipes` names a Plc
namespace (`RecipesDependencyTests`). `ActiveLoops` and `ExecutionTimeEstimator`, which read `PlcExecutionInfo`, live in
`SemiStep.Core.Plc.Execution`. `RecipeSession` raises `RecipeChanged` with each new `RecipeRevision`.
`PlcLifecycleManager` subscribes in its constructor and calls `NotifyRecipeChanged` while sync is on. The event runs on
the thread that changed the session, before the changing call returns. A take depends on this order: `TakeLocked` loads
the PLC recipe, sync gets it while the pause holds, and `EndWritePauseInSync` then drops it. An event that hopped
threads would deliver the taken recipe after the pause and end "in sync"
(`PlcExitSendTests.InSync_HoldsAfterAConflictTake_WithNoWriteOfTheTakenRecipe`).

`AddRecipe()` registers only Recipes types. `AddPlc()` registers `PlcLifecycleManager`, and `AddS7()` registers the
sync coordinator and the S7 services behind it.

### The comparison ID

`PlcComparisonState` holds the comparison bookkeeping under one lock: the sync-on period, the current comparison ID,
its offer and the failures in a row. `PlcReconnectComparison.Start` and `StartAgain` give each comparison a new ID.
A link drop (`LoseLink`), a new comparison and sync off (`TurnOff`) make every older ID stale. A result
(`TryDecideLocked`), a failed read (`TryFail`), an offer and a conflict answer carry the ID, and a stale ID changes
nothing. A stale failed read neither declares link loss nor counts toward the cap; a stale "Оставить локальный"
writes nothing. One comparison runs at a time, so at most one conflict exists.

A current failed read declares link loss (`IS7Connection.DeclareLinkLost`), and the reconnect loop starts the next
comparison. The third failure in a row (`FailedComparisonLimit`) turns sync off instead. The first comparison of a
sync-on period skips its version read, because `PlcSyncSwitch` read the version before it may start. A turn-off the
app decides (the cap, a version mismatch, an unresolved conflict, a taken recipe that fails the check) carries its
sync period and is posted through `PlcSyncSwitch.PostTurnOff`; see "PLC recipe write at sync disable".

### The take-PLC path

Nothing else replaces the session recipe from the PLC. Both takes end in `PlcComparisonAnswers.TakeLocked`, which
loads through `RecipeSession.LoadAsCurrentValidated`, ends the pause without a write and confirms "in sync". A load
that fails the check turns sync off with `PlcRecipeNotLoadedError`.

- The conflict take is `PlcRecipeTake.RunAsync` (UI): the prompt on a dirty recipe, the busy look, the read again
  with the 10 s bound, then `PlcLifecycleManager.TakeConflictRecipe`. See the `LoadFromPlc` item in
  `dialogs-and-interactions.md`.
- The reconnect take: `PlcReconnectTake` raises `PlcLifecycleManager.ReconnectRecipeAvailable` on the comparison
  thread, and `PlcUiAdapter` posts the take to the UI thread. There
  `PlcComparisonAnswers.ApplyRecipeFromPlc` checks again that the screen recipe is empty, clean and outside an app
  flow; otherwise the same comparison raises a conflict. The answer writes the reconciliation outcome line. With no
  subscriber, or one that throws, sync turns off with `PlcRecipeNotLoadedError`. The pause holds until the answer,
  as for a conflict. A UI take that throws before it reaches the offer calls `AbandonReconnectRecipe`, which ends the
  offer and turns sync off the same way. A take posted before `PlcUiAdapter.Dispose` does nothing when it runs.

`RecipeCoordinator.CompletePlcTake` raises `PlcRecipeTaken`, and `RecipeFileViewModel` makes the recipe untitled ("Рецепт из ПЛК").

### The app flow rule

A conflict and a reconnect take never act behind an open dialog: they wait for `AppFlows` to reach zero, and then a
new comparison runs. A close request is ignored while a dialog, a picker or the busy look is in front, and is kept
until the flow ends otherwise. See "App flows" in `dialogs-and-interactions.md`.

## PLC check at exit

The window closes silently only when sync is off or the PLC is in sync. `PlcExitCheck.IsDue` is true while sync
is on and `PlcSyncCoordinator.IsInSync` is false. `OnWindowClosing` calls `ExitFlow.HandleCloseRequest` before
its first `await` and sets `e.Cancel` unless the answer is `CloseRequestAction.Close`, because a clean recipe used
to close at once. `ExitFlow` (`SemiStep.UI/ShutdownService`)
holds the exit sequence in one `AppFlows` scope: the unsaved-changes prompt on a dirty recipe, its answer, then the
PLC check. It closes the window through a callback inside that scope, so a conflict that waited for the exit ends
with the window. `ExitFlow.HandleCloseRequest` also owns the app flow hold. The window keeps `e.Cancel`, `Close()`,
the window activation and the dialog handlers.

"In sync" has one owner, `PlcSyncCoordinator`. It is true when the PLC confirmed the current screen recipe, or when
the screen recipe was just taken from the PLC (`EndWritePauseInSync`). Every `NotifyRecipeChanged` and every write pause
(sync on, link loss, so every comparison and conflict too) bumps a recipe version and ends it. A write that ends
well sets it only if no edit or pause came after the attempt took its recipe. `PlcSyncStatus.Synced` cannot carry
this: an older write still ends `Synced`, and `Synced` survives a link drop.

`PlcExitCheck.MayCloseAsync` runs inside that scope:

1. If a write is not allowed, it asks at once. The reason is the first that holds, in `PlcExitReason` order: no
   link, conflict open or waiting, comparison (write pause), warnings, run active.
2. Otherwise it sends. `IsSending` drives the busy look and the `ExitSending` link slot kind.
   `PlcUiAdapter.SendRecipeToPlcNowAsync` calls `PlcSyncCoordinator.SendNowAsync` with the screen recipe. The
   send runs through the one write path. An attempt still in its 1 s debounce restarts with no delay. A write in
   flight of the current attempt ends first; if an edit came after it took its recipe, the newer recipe follows
   with no delay. A write a pause made stale is not waited for, because its outcome never counts. If nothing is
   pending, for example after a failed write, the screen recipe is written. The call succeeds only when the write
   leaves the PLC in sync. It fails with the first write error even when an edit is queued, with
   `WriteNotAllowedError` when a write ends whole with nothing newer queued and the PLC still not in sync, and with
   `RecipeActiveError`, `NotConnectedError` or `ConnectionLostError`.
3. The UI stops waiting after `PlcExitCheck.SendBound` (5 s) on the injected scheduler, whether or not the send
   honours its cancellation. The busy look ends in `finally`, before any dialog opens. Success closes the window.
4. On a failure or a timeout the reason is checked again, so a link drop during the send shows "no link". Then
   come a run reported by the send, the timeout, and any other error. The dialog adds the incomplete line only when
   a write reached the PLC and did not finish, because a write marks the PLC recipe uncommitted first
   (`PlcTransactionExecutor`). Core records that when an attempt of the send reaches `Syncing`, or when a write was
   in flight as the send arrived, and tags the failure with `PlcRecipeMayBeIncomplete`; a write that ends whole
   clears it. A timeout also shows the line, because the UI cannot know how far the write got. A refusal before any
   write (`WriteNotAllowedError`, a park for a run, a failed pre-check, no link) does not.

`PlcExitDialog` returns `PlcExitChoice`. `Cancel` is 0, so the title bar X and Alt+F4 mean cancel, and Enter and Esc
press "Отмена". Cancel keeps the window and sync; a later close runs every check again from the prompt. "Закрыть без
записи" closes the window at once, and teardown runs after it, as below. A conflict that starts during the exit
flow waits for the flow (see "App flows" in `dialogs-and-interactions.md`). If the window closes, `AppFlows.ShutDown`
drops it; if the exit is cancelled, `Idle` compares again. Windows shutdown and logoff skip the check.

Covered by `PlcExitFlowTests`, `PlcExitConflictTests`, `PlcExitSendTests` and `MainWindowExitFlowTests`.

## No forced-shutdown path remains

There is no code path that calls `IClassicDesktopStyleApplicationLifetime.Shutdown()` and bypasses
`OnWindowClosing`. The former `DesktopShutdownService.Shutdown()` helper (a forced shutdown that
raised `Closing` but ignored `e.Cancel`) was its only such call site; it has been removed. Every
app exit now routes through `MainWindow.Close()` and runs the dirty guard.

## PLC recipe write at sync disable

A recipe write runs on its own cancellation token, separate from the sync debounce. A sync disable
does not cancel it: `PlcLifecycleManager.DisableSync` waits for it up to 5 s, then disconnects, then
releases the sync ownership lease. The write therefore ends whole unless the connection drops, the
PLC stalls past the bound, or the process dies. Sync on and sync off run one at a time behind one gate
in `PlcSyncSwitch`. A turn-off the app makes by itself takes the same path; it is posted to the thread
pool, so neither the reconnect comparison nor the reconnect loop waits for it. When it runs,
`PlcComparisonState.IsDue` checks it again: it does nothing when sync is already off, when sync was
turned off and on since it was posted, or, for the three-failure cap, when a later comparison decided. The exit keeps the same order, see
[Service teardown at exit](#service-teardown-at-exit).

## Service teardown at exit

`Program.Main` disposes the service container once, after `App.Run` returns (or throws) and before
the log flush. `Program.DisposeServices` runs `S7Di.DisposeInShutdownOrderAsync` on a pool thread and
waits for it at most 10 s. A timeout logs one warning, a failure logs one error, and the exit code
does not change. Past the bound the OS closes the socket and the sync ownership lock file, as it
does on Windows session end.

The teardown follows the order of `PlcLifecycleManager.DisableSync`:

1. `PlcSyncCoordinator.DisposeAsync` cancels the debounce and waits up to 5 s for a started write. Past
   that bound it cancels the write and logs a warning. An edit still in the 1 s debounce is dropped
   on purpose, because only a started write completes. An ordinary close never reaches teardown with
   one: the PLC check at exit sends it first, or the operator chose to close without it.
2. `IS7Connection.DisposeAsync` disconnects from the PLC.
3. The container disposes the rest. `PlcLifecycleManager.Dispose` releases the lease.

The order is explicit because the container disposes singletons in reverse capture order, and
`PlcLifecycleManager` is captured after `PlcSyncCoordinator` and the S7 forwards it depends on. Left to the
container, the lease release and the disconnect would both run before the write wait (probed on
Microsoft.Extensions.DependencyInjection 11.0.0). The container calls `DisposeAsync` once per
registration that resolved an instance, so `S7Service` and `PlcSyncCoordinator` guard their teardown, and
`S7Service` leaves the `S7Driver` and the `PlcExecutionMonitor` it did not create to the container. Sync
`Dispose` throws, because `S7Service`, `S7Driver`, `PlcExecutionMonitor` and `PlcSyncCoordinator` implement only
`IAsyncDisposable`.

A throw is handled differently per step. In step 3 the container's `DisposeAsync` continues past a
service that throws and rethrows at the end. A throw in step 1 or 2 skips the rest of those steps,
but the routine runs step 3 in a `finally`, so the container still disposes and the lease is
released. The exception then reaches `Program.DisposeServices`, which logs one error.

Automated tests cover:

- `ShutdownOrderTests`: the order with a held write, the dropped debounced edit, and the container
  step after a connection that throws.
- `S7ServiceDisposeTests`: the `S7Service` dispose guard and the transport it leaves undisposed.
- `ServiceTeardownTests`: the real container after the main window closes, the real container that
  never connected, the bound and the failure path.

Checked by hand only: `StartWithClassicDesktopLifetime` returning and the process exit, the teardown
after `App.Run` throws, and Windows session end.
