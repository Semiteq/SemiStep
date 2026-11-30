# Exit / Shutdown Flow

How the application terminates and where the unsaved-changes guard sits. Read this before adding a
new app-exit trigger.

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

## PLC check at exit

The window closes silently only when sync is off or the PLC is in sync. `PlcExitCheck.IsDue` is true while sync
is on and `PlcSyncCoordinator.IsInSync` is false. `OnWindowClosing` reads `ExitFlow.IsDue` before its first
`await` and sets `e.Cancel`, because a clean recipe used to close at once. `ExitFlow` (`SemiStep.UI/ShutdownService`)
holds the exit sequence in one `AppFlows` scope: the unsaved-changes prompt on a dirty recipe, its answer, then the
PLC check. It closes the window through a callback inside that scope, so a conflict that waited for the exit ends
with the window. The window keeps the closing guard, the app flow hold and the dialog handlers.

"In sync" has one owner, `PlcSyncCoordinator`. It is true when the PLC confirmed the current screen recipe, or when
the screen recipe was just taken from the PLC (`ConfirmInSync`). Every `NotifyRecipeChanged` and every write pause
(sync on, link loss, so every comparison and conflict too) bumps a recipe version and ends it. A write that ends
well sets it only if no edit or pause came after the attempt took its recipe. `PlcSyncStatus.Synced` cannot carry
this: an older write still ends `Synced`, and `Synced` survives a link drop.

`PlcExitCheck.MayCloseAsync` runs inside that scope:

1. If a write is not allowed, it asks at once. The reason is the first that holds, in `PlcExitReason` order: no
   link, conflict open or waiting, comparison (write pause), warnings, run active.
2. Otherwise it sends. `IsSending` drives the busy look and the `ExitSending` link slot kind.
   `RecipeCoordinator.SendRecipeToPlcNowAsync` calls `PlcSyncCoordinator.SendNowAsync` with the screen recipe. The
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

1. `PlcSyncCoordinator.Dispose` cancels the debounce and waits up to 5 s for a started write. Past
   that bound it cancels the write and logs a warning. An edit still in the 1 s debounce is dropped
   on purpose, because only a started write completes. An ordinary close never reaches teardown with
   one: the PLC check at exit sends it first, or the operator chose to close without it.
2. `IS7Connection.DisposeAsync` disconnects from the PLC.
3. The container disposes the rest. `PlcLifecycleManager.Dispose` releases the lease.

The order is explicit because the container disposes singletons in reverse capture order, and
`PlcLifecycleManager` is captured after the coordinator and the S7 forwards it depends on. Left to the
container, the lease release and the disconnect would both run before the write wait (probed on
Microsoft.Extensions.DependencyInjection 11.0.0). The container calls `DisposeAsync` once per
registration that resolved an instance, so `S7Service` guards its teardown and leaves the `S7Driver`
it did not create to the container. Sync `Dispose` throws, because `S7Service` and `S7Driver`
implement only `IAsyncDisposable`.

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
