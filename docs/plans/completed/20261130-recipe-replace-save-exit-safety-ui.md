# Save safety: UI spec

This spec covers the plan `docs/plans/completed/20261130-recipe-replace-save-exit-safety.md`, section "UI design". The implementer builds it as written. Existing values are cited as file:line.

## 1. Link slot states

### Fit rule

- The slot is 270 px wide (`AppStatusBar.axaml:52`, `:56`). It holds a 12 px dot column and a text column (`:61`), so the text gets 258 px.
- `LinkText` has no trimming (`AppStatusBar.axaml:71-74`). Every string must fit at its worst case.
- The worst case includes the override suffix ", <host>", which `PlcLinkView.cs:43-46` appends to every kind except NoLink.
- Text is Segoe UI 12 px (`grid_style.yaml:51`). Today's widest string is "ПЛК: ошибка синхронизации, a 15-character host such as 203.0.113.200" at 249 px.

### New kinds

The kinds are added to `PlcLinkKind` (`PlcLinkView.cs:7-15`). The texts follow the "ПЛК: " prefix pattern of `LinkConnecting`, `LinkConnected` and `LinkSyncError` (`Resources.ru.resx:526-539`).

| Kind | ru text | en text | Dot | Width ru / with suffix |
|---|---|---|---|---|
| `Comparing` | `ПЛК: сравнение рецептов…` | `PLC: comparing recipes…` | hollow, `SecondaryForegroundBrush` stroke, as Connecting (`AppStatusBar.axaml:67-69`, `PlcLinkView.cs:24`) | 151 / 238 |
| `Conflict` | `ПЛК: конфликт рецептов` | `PLC: recipe conflict` | filled, `DisconnectedBrush` (`AppStatusBar.axaml:65`, `#DB3B4B` at `grid_style.yaml:65`) | 136 / 223 |
| `NotWritten` | `ПЛК: рецепт не записан` | `PLC: recipe not written` | filled, `SecondaryForegroundBrush` (`#6C707E`, `grid_style.yaml:70`) | 131 / 218 |
| `ExitSending` | `ПЛК: запись рецепта…` | `PLC: writing recipe…` | hollow, as Comparing | 123 / 210 |
| `TakeReading` | `ПЛК: чтение рецепта…` | `PLC: reading recipe…` | hollow, as Comparing | about 125 / 212 |

New resx keys go in both `Resources.resx` and `Resources.ru.resx`: `LinkComparing`, `LinkConflict`, `LinkNotWritten`, `LinkExitSending` and `LinkTakeReading`.

### Dot colours

- **Comparing** is a short step in progress. It reuses the hollow grey dot of "подключение…" and "отключение…", the established look for "the app is working, wait". It is never green: D2 says the slot never shows connected during a pause.
- **Conflict** is red. Writes stop, and the PLC holds another recipe until the operator chooses. That is the class of `SyncError`, which is red (`PlcLinkView.cs:22`) under D1b, "red: no link or error" (`decisions.md:21`). Orange is not allowed: D1 keeps orange for reset cells only, "Not 'not synced'" (`decisions.md:6`).
- **NotWritten** gets a filled grey dot.
  - It is a stable state, so the hollow "wait" dot does not fit.
  - It is not a fault in two of its causes: a write parked until run end is expected, and a recipe with warnings is the operator's to fix. Red would overstate it.
  - It is not green, because green would claim the PLC follows the screen.
  - Filled grey differs from hollow grey (transient) and from no dot (sync off) by shape, so the state is not carried by colour alone.
- **ExitSending** lasts at most 5 s, and the window waits for it. It gets the hollow dot.

### Causes of NotWritten

NotWritten means sync is on, the link is up, no pause holds, and the PLC does not hold the current screen recipe. Today these cases show green "ПЛК: подключено" (`PlcLinkViewModel.cs:82-85`). `PlcLinkViewModelTests.cs:185-187` pins Connected for `OutOfSync`, and that test changes.

| Cause | Source today | Slot |
|---|---|---|
| The recipe has warnings, so it is not written | `PlcSyncStatus.OutOfSync` (`PlcSyncCoordinator.cs:99-105`) | NotWritten |
| A write is parked until the run ends | parked write (`PlcSyncCoordinator.cs:479-509`) | NotWritten |
| The last write failed | `PlcSyncStatus.Failed`, latched (`PlcLinkViewModel.cs:63-71`) | stays `SyncError`, red, as decided in D6a (`decisions.md:73`) |

A failed write keeps `SyncError` because D6a already decided its text, colour and clear rule. A second kind for the same fault would break one term per concept. NotWritten reads a Core predicate that is true only for the two causes above. A normal write in its 1 s debounce or in flight is not a cause: the slot stays green, so it does not flash grey after every edit (plan, row D2). The broader "in sync" query, which a debounce does clear, is for exit only.

### Tooltips

Each kind keeps the two existing lines: the address (`LinkAddressFormat`) and `Последний обмен: {0}` (`PlcLinkView.cs:48-50`). Three kinds add a third line:

| Kind | Third line ru | en |
|---|---|---|
| Comparing | `Запись в ПЛК ждёт конца сравнения.` | `Writing to the PLC waits for the comparison to end.` |
| Conflict | `Запись в ПЛК ждёт выбора в окне конфликта рецептов.` | `Writing to the PLC waits for a choice in the recipe conflict window.` |
| NotWritten | `Причина: {0}.`, where {0} is a reason from the closed set in section 2 | `Reason: {0}.` |

NotWritten names its cause in the tooltip, not in the bar. One fixed text in the bar keeps the slot from changing width. NotWritten uses two reasons from section 2: "в рецепте есть предупреждения" and "идёт выполнение рецепта".

### Click

The click does not change. The slot opens the notification log (`MessagePanel.ShowCommand`, `AppStatusBar.axaml:59`).

A click cannot bring a waiting conflict dialog forward. The conflict waits only during an app flow (plan, Terms), and every dialog in a flow is modal to the main window: `ShowDialog(this)` at `MainWindow.axaml.cs:179`, `:225`, `:232`, and owner-bound file pickers at `:189` and `:206`. While one is open, the status bar takes no pointer input. Plan row G1 brings the flow's window forward instead.

### Resolve order

This order replaces `PlcLinkViewModel.cs:77-86`. The first matching row wins.

1. `ExitSending`: the exit send runs. `TakeReading`: the take of the PLC recipe runs (section 3). Both are UI flags in `MainWindowViewModel`, and they cannot hold together, because each runs inside an app flow.
2. `Disconnecting`: the toggle is disabling and the link is not down. Same as today.
3. `SyncOff`: sync is off. A comparison or conflict result after sync off is ignored (D10), so nothing below can hold.
4. `Connecting`: the toggle is enabling **and the link is not up yet**.
5. `NoLink`: the link is down. A link drop ends a conflict (plan row A10), so NoLink outranks it.
6. `Conflict`: a conflict dialog is open or waiting.
7. `Comparing`: a write pause holds and the link is up. This row also covers the gap between connect and the comparison start, and any pause without a conflict flag.
8. `SyncError`: the error latch is set, as today.
9. `NotWritten`: the recipe has warnings, or a write is parked until run end.
10. `Connected`.

Two rows differ from today and from the coordinator's draft:

- Row 4 adds "link not up yet". Today `Enabling` alone gives Connecting (`:81`). If `EnableSync` awaits the comparison, the toggle stays in `Enabling` through it, and "сравнение" would never show. A headless test checks it, because on localhost it is too short to see.
- Conflict is above Comparing. A conflict starts only after its comparison ends, and both carry one comparison ID (plan row A13), so the two cannot hold together. The order only guards against a stale flag. If both flags are ever set, the conflict is the newer fact.

### Flashing

A comparison takes under a second, so the slot reads "подключение…" or "нет связи", then "сравнение рецептов…", then the result. The fixed width keeps the bar still. There is no minimum display time: the slot shows the truth, and hiding a state would show "connected" during a pause. On a flaky link the slot repeats "нет связи" and "сравнение рецептов…", which is accurate.

## 2. Exit dialog when the PLC did not get the current recipe

### Window

The new window is `PlcExitDialog` in `SemiStep.UI/ShutdownService/`, beside `ExitConfirmationDialog`. It has its own result enum, `PlcExitChoice { Cancel, CloseWithoutWrite }`. `Cancel` is value 0, so X, Alt+F4 and a dismissed dialog yield Cancel, as `UnsavedChangesChoice` does (`UnsavedChangesChoice.cs:7`, Cancel first). G6 relies on this.

| Property | Value | Source |
|---|---|---|
| Width | 400 | reused, `ExitConfirmationDialog.axaml:9` |
| Height | `SizeToContent="Height"`, not the fixed 150 | see below |
| `WindowStartupLocation` | `CenterOwner` | reused, `:11` |
| `CanResize` | False | reused, `:12` |
| `ShowInTaskbar` | False | reused, `:13` |
| Outer margin | 16 | desktop-ui scale; replaces 20 at `:15` |
| Message lines | `StackPanel Spacing="8"` | desktop-ui scale |
| Button row | 16 above, `Spacing="8"`, right-aligned | replaces `Margin="0,20,0,0"` and `Spacing="10"` at `:29-30` |
| Message text | `TextWrapping="Wrap"` | reused, `:23` |

The height comes from the content. A fixed 150 px with a 20 px margin leaves about 58 px for text, and the longest reason wraps to two lines (estimate below). Two lines plus the question line need about 65 px. The reason is set before the dialog opens, so the height never changes while the dialog is open.

The 16 and 8 replace 20 and 10. The desktop-ui rule says: do not copy off-scale values into a new window. The cost is a 4 px difference in margin when the unsaved-changes prompt (G2) is followed by this dialog. Bringing `ExitConfirmationDialog` to 16 and 8 is a separate decision for the operator, because the plan does not touch that window.

### Text

| Part | ru | en |
|---|---|---|
| Title | `Рецепт не записан в ПЛК` | `Recipe not written to PLC` |
| Line 1 | `ПЛК не получил текущий рецепт: {0}.` | `The PLC did not receive the current recipe: {0}.` |
| Line 2 | `Закрыть программу без записи в ПЛК?` | `Close the program without writing to the PLC?` |
| Button 1 | `Закрыть без записи` | `Close without writing` |
| Button 2 | `Отмена`, reusing `DialogCancel` (`Resources.ru.resx:184-185`) | `Cancel` |

The wording follows the existing prompt: a statement, then a question (`Имеются несохранённые изменения. Сохранить их?`, `Resources.ru.resx:175-176`). The title names the state, like `Несохранённые изменения` (`:172-173`). Line 2 names what the first button does, so the button text needs no explanation. Line 1 keeps the plan's wording. "Запись" is the one term for sending to the PLC in the title, line 2, the button and the slot text "запись рецепта…".

New keys: `PlcExitTitle`, `PlcExitMessageFormat`, `PlcExitQuestion`, `PlcExitCloseWithoutWrite`, plus one `PlcNotWrittenReason*` key per reason below. Line 1 gets one reason from the closed set, by reason kind. It never carries Core's error text. Write details go to the log.

### Reasons, in precedence order

When several reasons hold, the first one in this table wins. A reason the operator can act on comes before a reason that is only a consequence.

| # | Reason kind | ru {0} | en {0} | Line 1 width at 14 px |
|---|---|---|---|---|
| 1 | No link | `нет связи с ПЛК` | `no link to the PLC` | 320, one line |
| 2 | Conflict open or waiting | `не решён конфликт рецептов` | `the recipe conflict is not resolved` | 408, two lines |
| 3 | Comparison running | `идёт сравнение рецептов` | `the recipes are being compared` | 382, two lines |
| 4 | Recipe has warnings | `в рецепте есть предупреждения` | `the recipe has warnings` | 425, two lines |
| 5 | Run active, write parked | `идёт выполнение рецепта` | `a recipe is running` | 386, two lines |
| 6 | Send timed out | `ПЛК не ответил за 5 с` | `the PLC did not answer within 5 s` | 358, one line |
| 7 | Send failed, any other error | `ошибка записи` | `write error` | 316, one line |

When the exit send started and did not finish, the dialog adds one line above the question: `Рецепт в ПЛК может быть неполным.` / `The recipe in the PLC may be incomplete.` A write marks the PLC recipe uncommitted before it writes the steps, so an interrupted send can leave it incomplete (plan, row G5). The line follows the send's outcome, not the reason shown. It shows after reasons 6 and 7, and also after reason 1 when the link dropped during the send, because reason 1 then wins the precedence. It never shows when no send started. Key: `PlcExitIncompleteWarning`, about 240 px at 14 px, one line. The height still comes from the content.

- Reason 1 matches acceptance smoke step 5 ("нет связи с ПЛК").
- Reason 5 matches the H3 notification "Идёт выполнение рецепта". `ErrorRecipeActive` (`Resources.ru.resx:238-239`, "Рецепт выполняется на ПЛК") is a full sentence and does not fit after a colon.
- Reason 2 uses the dialog's own term, `Конфликт рецептов` (`PlcConflictTitle`, `:187-188`).
- Reason 3 uses the slot's term "сравнение рецептов".
- Reasons 4 and 5 double as the NotWritten tooltip causes in section 1.

### Buttons and keys

- Order, left to right: `Закрыть без записи`, `Отмена`. Windows puts the commit action first and Cancel last. The existing dialog follows the same order (`ExitConfirmationDialog.axaml:31-40`).
- `Отмена` has `IsDefault="True"` and `IsCancel="True"`, so Enter and Esc both cancel. It gets the dialog's one `Classes="primary"`. D1 gives the accent to the one primary button only (`decisions.md:4`), and here the primary button is the safe default.
- `Закрыть без записи` gets `Classes="secondary"`. It is not styled as destructive: the local recipe is already saved or discarded at G2, and nothing local is lost.
- `Отмена` takes focus at open.
- The `primary` and `secondary` classes are copied from `ExitConfirmationDialog.axaml:32,35`. No app style defines them, so Semi owns their look. Their effect was not checked in a running app.
- Button widths at 14 px: "Закрыть без записи" 125, "Отмена" 49. With Semi button padding, both fit the 368 px content width on one line.

## 3. Busy look during the exit send (G4, up to 5 s)

The app has no window-level busy pattern: no overlay, no wait cursor, no progress control (grep of `SemiStep.UI`). The busy pattern that exists is the sync toggle's wait of up to 5 s:

- The switch is disabled with a grey track (`RecipeToolBar.axaml:16`) and a grey caption (`:77-79`).
- The link slot shows "ПЛК: отключение…" with a hollow dot (`PlcLinkView.cs:24`, `:35`).

The take of the PLC recipe (plan row A2) reuses the overlay and key blocking below. During the take the link slot shows `TakeReading`, "ПЛК: чтение рецепта…" / "PLC: reading recipe…", with a hollow dot, as `ExitSending`. The read can last up to 10 s (plan row A5). A red "конфликт рецептов" with a wait cursor for that long would say the conflict is still open, while the operator has already chosen. Key: `LinkTakeReading`, about 125 px, 212 px with the override suffix. When the take ends, the slot follows the resolve order again.

The exit send reuses the link slot part of that pattern and adds input blocking:

- The link slot shows `ExitSending`, "ПЛК: запись рецепта…" with a hollow dot (section 1).
- A transparent overlay `Panel` spans all rows of the `MainWindow.axaml:19` grid, with `Background="Transparent"` and `Cursor="Wait"`. It is visible only while the send runs. It takes pointer input, and the wait cursor shows over the whole window.
- A tunnel `KeyDown` handler on the window marks every key handled while the send runs, so no grid key or menu gesture runs.
- A close request during the send is refused, because the send runs inside the exit flow's app flow scope (plan, Terms and row G1). That scope replaces `_exitChoiceInProgress` (`MainWindow.axaml.cs:121-126`), which today covers only the unsaved path.
- Controls are not greyed. Setting `IsEnabled=false` would switch every control and grid cell to its disabled look (`DataGridStyles.axaml:88`) for a send that usually takes well under a second, and the whole window would flash.
- On success the window closes. On failure the overlay and the slot state clear before the exit dialog opens.
- Test: a headless test sends a click and a key during a held send and asserts that neither changes the recipe or opens a menu.

## 4. Window title

The title "SemiStep - Рецепт из ПЛК *" is confirmed.

- New key `WindowTitlePlcRecipe`: ru `Рецепт из ПЛК`, en `Recipe from PLC`. It sits next to `WindowTitleNewRecipe` (`Resources.ru.resx:214-215`).
- `BuildWindowTitle` (`MainWindowViewModel.cs:302-311`) takes a third name source. A file path gives the file name. Untitled from the PLC gives `WindowTitlePlcRecipe`. Untitled otherwise gives `WindowTitleNewRecipe` (`:304-306`). The separator stays " - " (`:310`).
- With a run: "SemiStep - Рецепт из ПЛК * [выполняется]", using `WindowTitleRunningSuffix` (`Resources.ru.resx:583-584`).
- The name "Рецепт из ПЛК" ends when "Сохранить как" succeeds (file name), when New runs ("Новый рецепт") or when Open succeeds (file name). A cancelled or failed save keeps it (A4, E1).
- The unsaved mark is always present right after a take, because the take marks the recipe unsaved (A2).

## Esc on the conflict dialog

`PlcConflictDialog` has no `IsCancel` button and no key handler (`PlcConflictDialog.axaml:41-46`, `PlcConflictDialog.axaml.cs`). Avalonia does not close a window on Esc by itself, so plan row A8 needs an Esc handler that closes the dialog without a choice. This is not verified in a running app.

## Method

- Widths are Pillow 12.2 measurements of `segoeui.ttf` and `SegUIVar.ttf`. Status bar text is measured at 12 px. Dialog text is measured at 14 px, which is assumed to be Semi's default body size; the app's dialog font size was not read from Semi. The app renders through HarfBuzz, so expect differences of about 1 to 3 px. Every width is an estimate.
- The worst-case suffix host is `a 15-character host such as 203.0.113.200`.
- Palette values come from `ConfigFiles/MBE/ui/grid_style.yaml:45-73`, installed by `CellPaletteInstaller.cs:56-73`.
- Nothing was run in the app. Every behaviour claim about Avalonia (Esc, modal owners, the tunnel key handler) comes from reading code and needs the plan's tests.
