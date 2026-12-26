# Architecture

truestep-record has two halves that never run in the same process:

```text
                 ┌──────────────────────────── Windows session of the user ─────────────────────────────┐
 WinEvents ─────┐│                                                                                        │
 UI Automation ─┤│  ┌──────────────────────────────┐   append   ┌──────────────┐                          │
 MSAA ──────────┤│  │ Collector (C#, `truestep-record      │──────────▶│ record.db  │◀── read ──┐              │
 Excel COM ─────┼┼─▶│   record`)                    │            └──────────────┘           │              │
 Clipboard ─────┤│  │  sources → Channel<RawEvent>  │                                 ┌──────┴───────────┐  │
 Files ─────────┤│  │  → fusion → privacy filter    │                                 │ truestep-record-mcp (F#)│  │
 Session/lock ──┘│  │  → encoder (seq, causedBy)    │                                 │ tools / channels │  │
                 │  └──────────────────────────────┘                                  └──────┬───────────┘  │
                 └────────────────────────────────────────────────────────────────────────────┼──────────────┘
                                                                                     stdio (MCP)
                                                                                     Claude Code / other clients
```

* The **collector** runs in the user's interactive session (UI information is not reachable from a service in
  session 0). It keeps recording whether or not an AI client is connected.
* **truestep-record-mcp** is started by the MCP client over stdio, reads the recording and answers. It is read-only and
  cross-platform (it only reads the store), so analysis-side work can be developed and tested without Windows.

## Projects

| Project | Language | Role |
|---|---|---|
| `Truestep.Record.Schema` | F# | The contract: event record, payload union, element table, snapshot; JSON encoding. No Windows dependency. |
| `Truestep.Record.Render` | F# | Text views for language models: timeline, snapshot, digest, context pack ([context.md](context.md)), observation quality report ([quality.md](quality.md)). Fixed by golden tests. |
| `Truestep.Record.Export` | F# | Process-mining export: OCEL 2.0 JSON and IEEE 1849 XES ([export.md](export.md)). Fixed by golden tests. |
| `Truestep.Record.Mcp` | F# | MCP server (official C# SDK) with observation tools and optional channel push. |
| `Truestep.Record.Store` | C# | The local store (SQLite, encrypted rows, retention) and the one reader of recordings (CLI and MCP). Cross-platform. |
| `Truestep.Record.Collector` | C# | Sources, channel pipeline, fusion, privacy filter, encoder, store sink and JSONL writer. |
| `Truestep.Record.Com` | C# | COM reference ownership for the Windows sources (see below). |
| `Truestep.Record.Cli` | C# | The `truestep-record` command. |
| `Truestep.Record.Tray.Core` | C# | The tray app without a desktop: settings, consent, menu/icon state, texts, icon pixels, recorder lifecycle, Run key. Tested on any OS. |
| `Truestep.Record.Tray` | C# | `truestep-record-tray`, the notification-area app (WinForms). Records in-process. |
| `Truestep.Record.Browser` | C# | Browser probe shared code: native-messaging framing, policy, domain list, URL reduction, the per-user pipe, the host relay, host install ([browser.md](browser.md)). Cross-platform. |
| `Truestep.Record.BrowserHost` | C# | `truestep-record-browser-host`, the native-messaging host the browser starts; relays to the recorder's `BrowserSource`. |
| `browser-extension/` | TypeScript | The Chrome / Edge (MV3) extension. |

C# is used where Windows APIs, COM and hooks are involved; F# where the work is transforming event sequences.

## The collection pipeline

```text
ISource ─┐
ISource ─┼─▶ Channel<RawEvent> (bounded, drops counted) ─▶ FusionStage ─▶ PrivacyFilter ─▶ EventEncoder ─▶ StoreWriter
ISource ─┘        many writers                              one consumer task, deterministic, driven by event time
```

* Every source implements `ISource` (`Name`, `Health`, `RunAsync(ChannelWriter<RawEvent>, ct)`). Sources only
  enqueue; normalization happens in one place downstream.
* **FusionStage** merges reports of the same fact: same verb about the same subject (process + subject key) within
  a 300 ms window becomes one event whose `source` lists every contributor. The richest source supplies the payload
  (COM > UIA > MSAA > … > WinEvent); missing subject fields are filled from the others; the event is `partial` only
  if no contributor could read the content. Repeats from one source are coalesced (`count`, first `before`, last
  `after`). Input facts (clicks, keys, pastes) are never merged: every click counts. A source can also report a fact
  it already enriched itself (`RawEvent.AlsoFrom`, e.g. a WinEvent filled in by UIA and MSAA) or coalesced itself
  (`RawEvent.Count`, e.g. a burst of typing). Fused events are held for 1.5 s (`ReorderHold`) and written in event-time
  order, so a report that arrives late — a click whose element UI Automation needed 200 ms to identify — is still
  written before the effects it caused.
* **ValueSettle** (after fusion, before the privacy filter; `Pipeline/ValueSettle.cs`) decides whether a value typed
  in the value window may be written as text ([privacy.md](privacy.md#value-recording-for-a-limited-time)): a `value_change` whose value
  the privacy filter would keep as text (`PrivacyFilter.KeepsValueText`; `value_change`, and `name_change` /
  `text_change` with a value read as text) is held until it is *settled* (no change of the same field — process,
  canonical element ref, verb — within 1.5 s of event time) or not (a change at the same time or within 1.5 s after,
  it came out of order or older than the watermark, or a cut: the window's end, a lock, a pause, the stop, a step of
  the clock). Only the **watermark** settles: computed each tick once the channel is drained
  (`RecordingPipeline.Watermark`): the clock minus the reorder hold and the largest recent lag of a source
  (`LagTracker`), no later than fusion's oldest held event (`FusionStage.OldestPending`) and each source's oldest
  stamped-but-unwritten event (`SourceHealth.OldestPending`: the WinEvent source's fact being enriched or queued).
  The clock, the Stopwatch and the sources' pending times are read together at the tick's start, before the
  channel is drained; nothing is settled on a tick where the lag estimate rose. A source stuck for `StallLimit`
  (15 s) is reported degraded and no longer awaited (held values are cut); a watermark that far behind the clock cuts
  too. A wall clock that moves more than 200 ms differently from the recorder's Stopwatch (either way) is a cut;
  a watermark that moves back (a source turned out to be late) is followed, and a value older than the watermark
  when it arrives is not settled.
  At a cut the watermark is applied first (capped at the lock's or the pause's time). A value that is not settled becomes
  `NotRead`; a value before is kept only when it is the field's last settled value. It never merges, splits, drops or
  reorders events: a held value holds the events after it too, so the file stays in fusion's order. The recorder's
  own events (`source_health`, `mark`, `values_on` / `values_off`, `recording_state`) go through it as well (keeping
  their place), but not through fusion: events held by fusion at that moment (the reorder hold, a browser click
  waiting for its page) can follow them in the file with an earlier time. Readers that need time order sort by `t`
  (the XES export does).
* **ElementAliases** (between fusion and the privacy filter) gives a web element seen by UI Automation and by the
  browser probe one ref ([browser.md](browser.md#one-element-identity)): it learns the probe's tabs and DOM elements as
  raw events enter the pipeline, maps each browser window to the tab it shows, matches UI Automation elements of web
  content (page-relative paths) with the tab's DOM elements, rewrites them to the DOM ref (the canonical one; the other
  is kept as an ancestor ref for `causeConfidence`) and lists aliases in the element table. Then **EnabledTracker** adds
  `target.enabledAt` to clicks from earlier `enabled_change` events, and the lineage linker runs.
* **PrivacyFilter** applies the user's choices before anything touches the disk (see [privacy.md](privacy.md)). An
  application's first event that passes it is preceded by an `app_seen` (its version facts); `recording_state`
  Started carries `env` ([event-schema.md](event-schema.md#replay-facts)).
* **EventEncoder** assigns `seq` and links effects to causes: an event within 2 s after an input-family event
  (`click`, `key`, `paste`, …) in the same process (or where either process is unknown) gets
  `causedBy = <seq of the input>` and a `causeConfidence` (`sameElement` / `sameProcess` / `timeWindowOnly`). Only
  inputs are causes, so the shape is a star: the invoke, the dialog and the file write of one click all point at that
  click. It also derives `actor` (`user` / `app` / `system`) with `Truestep.Record.Schema.Actor.derive`. This is a heuristic:
  an unrelated event that happens to fall in the window is attributed too.
* The **sink** (`IEventSink`) is written from the consumer task only: `StoreWriter` buffers the encoded events and
  commits them in one transaction per pipeline tick (≤ 250 ms) or per 512 events, so readers see new events within a
  fraction of a second and no hook or UIA thread ever touches the database. `JsonlWriter` (the export format) is the
  other sink.
* `source_health` events are written at start, every minute and at stop, so a reader can tell "nothing happened"
  from "this source could not see".

### Which source for which fact

Each normalized fact has a **primary** source (fast, cheap: detects), a **confirming** source (fills in content) and
a **fallback** (when the primary is unavailable).

| Fact | Primary | Confirming | Fallback |
|---|---|---|---|
| window / dialog opened | WinEvent `OBJECT_SHOW` / `SYSTEM_DIALOGSTART` | UIA (title, buttons, text), window class | MSAA, shell hook |
| foreground changed | WinEvent `SYSTEM_FOREGROUND` | Win32 window info | shell hook |
| click / key | low-level input hook (fact only) | UIA element at point / focused element | MSAA |
| value changed | UIA property-changed event / WinEvent `OBJECT_VALUECHANGE` | UIA value read (masked) | MSAA value |
| Excel cell change / save | COM `SheetChange` / `WorkbookBeforeSave` / `WorkbookAfterSave` | COM: book, sheet, range | UIA (formula bar, title) |
| file saved | file-system notification | file dialog contents, Office save events | process I/O deltas |
| copy / paste | clipboard listener | foreground app, focused element | — |
| app hung | responsiveness ping (`SendMessageTimeout`) | wait chain traversal | shell hook |
| lock / remote disconnect | session notifications | power notifications | — |

Application technology (Win32, WPF, WinForms, VB6, Delphi, Java, Chromium, Office) is guessed from window classes and
modules and decides which sources lead: COM for Office, MSAA for legacy Win32/VB6, UIA events for WPF/UWP/WinUI.

### Threads

| Kind | Thread | Why |
|---|---|---|
| WinEvents, session, clipboard | one message-loop thread per source (hidden window where needed) | all arrive as window messages; one busy source cannot delay another |
| low-level mouse / keyboard hooks | their own message-loop thread (above-normal priority), nothing else on it | a slow hook makes the whole desktop's input sluggish |
| UI Automation | separate MTA worker (planned: separate process) with per-call timeouts | a stuck provider must not stall the collector |
| Office COM | one STA thread with a message loop per Excel instance | COM event etiquette; one busy Excel cannot affect another |
| file system, WMI, event log | thread pool | asynchronous notifications |
| polling (connections, process I/O, ROT) | one timer thread | throttled together to stay within resource targets |

## Not disturbing the observed applications

truestep-record must not slow down or change the behaviour of the applications it observes:

* **No full UI tree walks on the event path.** Only the element that changed is fetched (UIA cache requests, shallow).
  Walking large trees can block the target's UI thread.
* **Reads can have side effects.** Reading a value can, in some applications, commit an auto-complete suggestion.
  Values are therefore off by default, and known-dangerous controls are never read.
* **Hook callbacks return immediately.** The low-level mouse hook records button presses only (no movement) and
  hands work to another thread; a slow hook makes the whole desktop's mouse sluggish.
* **Back off from slow applications.** A responsiveness ping measures the target's UI thread; while it is slow, UIA
  queries to it are skipped (and the events are marked `partial`).
* **COM event handlers only enqueue.** Excel calls back into truestep-record synchronously; all queries to Excel happen after
  the event call has returned.

## Desktop sources

`Sources/Desktop` holds the sources that watch the desktop; they share one `DesktopContext` (refs `w…` / `d…` / `e…`
and element descriptors, the value policy, application responsiveness, UIA subscriptions). The mapping from what the
OS reports to schema events (`WinEventMap`, `SessionMap`, `UiaEventMap`, `KeyClassifier`, `DesktopEvents`,
`PathBuilder`, `ValuePolicy`, …) is platform-independent and unit-tested; `Sources/Desktop/Os` holds the Windows calls
(CsWin32 declarations from `NativeMethods.txt`; UI Automation through `Interop.UIAutomationClient`, the UIA3 COM
interop FlaUI also builds on).

| Source (`source`) | API | Thread | Verbs |
|---|---|---|---|
| `WinEvent` | `SetWinEventHook` (out of context, own process skipped) | hook: message loop (enqueue only); enrichment: own thread + UIA worker | `foreground` `window_show` `window_hide` `window_destroy` `title_change` `dialog_open` `dialog_close` `focus` `value_change` `name_change` `ime_show` `ime_hide` `ime_change` |
| `Uia` | UIA3 focus-changed handler; per top-level window of WPF / XAML / Chromium apps: property-changed (Value, Name, ToggleState, IsSelected, ExpandCollapseState, IsEnabled, ItemStatus), Invoke, WindowOpened (handler group, one round trip); StructureChanged opt-in (`--uia-structure`) | registration: own MTA thread; callbacks: UIA's threads (cached properties only, enqueue) | `focus` `value_change` `name_change` `toggle_change` `selection_change` `expand_change` `enabled_change` `itemstatus_change` `invoke` `window_show` `structure_change` |
| `Msaa` | `AccessibleObjectFromEvent` → `accName` / `accRole` / `accState` (`accValue` under the value policy) | inside the WinEvent enrichment | contributes to WinEvent events |
| `Input` | `WH_MOUSE_LL`, `WH_KEYBOARD_LL` (button presses; key facts only; the clipboard sequence number on copy / paste keys and left presses; the left release only while a capture overlay is in front) | hooks: own thread; consumer: own thread + UIA worker (element under the pointer) | `click` `double_click` `right_click` `key` `shortcut` `copy` `cut` `paste` (also `via: command` from Paste / Copy / Cut menu items and buttons), `ai_prompt` (desktop AI apps; [lineage.md](lineage.md)) |
| `Clipboard` | `AddClipboardFormatListener` (+ `GetClipboardSequenceNumber`) | message loop; content read on a throw-away thread (500 ms) | `clipboard_update`, `screen_capture` (with the input source's capture region; [lineage.md](lineage.md)) |
| `Session` | `WTSRegisterSessionNotification`, `WM_POWERBROADCAST` | message loop (hidden top-level window) | `session_lock` `session_unlock` `remote_connect` `remote_disconnect` `console_connect` `console_disconnect` `logoff` `power_suspend` `power_resume` |
| `Win32` | `SendMessageTimeout(WM_NULL, SMTO_ABORTIFHUNG, 200 ms)` to the foreground window every second; `GetCursorInfo` every 100 ms (cursor shape only; not for browsers; off with the ping) | own tasks | `app_responsiveness` (state changes only), `busy_start` `busy_end` (wait / app-starting cursor over the foreground application for ≥ 300 ms) |
| `FileSystem` | `FileSystemWatcher` on the `--folder`s | thread pool | `file_created` `file_changed` `file_deleted` `file_renamed` |
| `Browser` | the browser extension through the native host and the pipe `truestep-record-browser-<SID>` ([browser.md](browser.md)) | one task per connection | `navigate` `tab_activate` `title_change` `click` `invoke` `submit` `focus` `value_change` `toggle_change` `itemstatus_change` `alert_show` `dialog_open` `dialog_close` |

* **Refs and `topLevelRef`.** Every source takes refs from one registry, so the click (Input), the invoke (Uia) and the
  focus (WinEvent) of one button share `subject.ref` — which is what `causeConfidence: sameElement` compares. Elements
  are identified by process + UIA RuntimeId (else by their descriptive fields); `topLevelRef` is the `w…` / `d…` of the
  root window (a `#32770` window or one reported by `EVENT_SYSTEM_DIALOGSTART` is a dialog).
* **Element paths** are computed once per element by navigating parents with element-scope cache requests (O(depth)
  calls, no subtree or sibling enumeration), so steps carry `[@AutomationId]` / `[@Name]`; a sibling index only after a
  click's uniqueness walk enumerated the siblings (below). In a browser, web content paths start below the page's
  `Document` (the one directly under `Chrome_RenderWidgetHostHWND`; page-relative, like the browser probe's), browser
  UI stays window-relative.
* **DPI.** Both recorder processes are per-monitor DPI aware (v2): the tray app through WinForms, `truestep-record.exe` through
  its application manifest (new: before, `truestep-record record` ran DPI-unaware and Windows scaled what it saw on scaled
  monitors). In such a process the low-level mouse hook's points, `WindowFromPoint`, `ElementFromPoint`,
  `GetWindowRect` / monitor rectangles and UI Automation bounding rectangles all use physical pixels, so capture regions
  (`rect`), the windows under them and `env.screens` agree between the CLI and the tray. Recordings made by the CLI
  before this change on a scaled monitor have logical (scaled) capture coordinates.
  Elements first seen through UIA focus events get their path from a separate worker (the callback never calls UIA;
  the focus handler keeps a live reference to the element for it), and the pipeline fills the path into events still
  held for reordering, so the first events of an element carry it too.
  `--no-paths` turns this off.
* **WPF / XAML windows with UIA subscriptions:** their focus / value / name WinEvents (which come through the UIA→MSAA
  bridge and cannot be resolved to an element) are left to the UIA events. Chromium name-change WinEvents are not
  recorded (noise).
* **Dialogs:** a top-level window is a dialog (`d…`, `dialog_open` / `dialog_close`) when its class is `#32770` or
  Office's `NUIDialog`, or when it has an owner and is modal (the owner is disabled, or it has WS_EX_DLGMODALFRAME):
  MessageBoxes, Office's "Save your changes?" and formula error boxes, WPF `ShowDialog` windows. Dialogs without
  `EVENT_SYSTEM_DIALOGSTART` are opened on their first window event. Buttons and texts are read once per dialog from its
  direct children, stepping into a lone container pane at most 3 times (Office dialogs wrap their content in one) —
  children-only queries, never a subtree search; a container's name is the title when the window has no text.
  If those hold no button (TaskDialog, Explorer's Save As), a bounded breadth-first search looks for Buttons below
  container panes only (at most 4 levels and 50 containers, never into lists, trees, grids or documents), on the
  dialog enrichment worker with its own 1.5 s timeout. Name changes inside a dialog during its first 1.5 s (until the
  user's first input) are the dialog building itself and are not recorded.
  `owner` is the owning application and `modal` whether the owner window is disabled. `dialog_open` is written once
  per dialog: a later report (show after DIALOGSTART) whose UIA read succeeded where the first one failed is fused into
  the first while it is still held; other repeats are dropped.
* **Clipboard repeats:** an update with the same owner, formats, length and hash as the previous one and no copy / cut
  key in between (a delayed render when another application pastes) is not reported.
* **Temporary files:** Office lock files (`~$…`), `.tmp`, partial downloads and Office's 8-hex-digit extensionless save
  files (`8FA87100`) are not reported, except a rename to a real name. Office's shadow windows
  (`MSO_BORDEREFFECT_WINDOW_CLASS`) and Excel's cell tooltips are not reported.
* **Application chrome:** value and name changes inside Office command bars (Ribbon, status bar, quick-access
  toolbar: windows below an `MsoCommandBar`) and status bars (`msctls_statusbar32` windows, or a UIA `StatusBar` on the
  element or in its path) are not recorded by default: they follow the selection, the caret, the document and the zoom
  (Ctrl+N in Excel raised ten of them; Notepad's "Ln 1, Col 3" changes on every keystroke), not the user's input. The
  shell's taskbar and notification area (`Shell_TrayWnd`, `Shell_SecondaryTrayWnd`, `TrayNotifyWnd`,
  `NotifyIconOverflowWindow`: "Action Center, 2 new notifications") are chrome too; File Explorer windows are not. The
  window check runs before any UIA call; the `Ribbon` / `Status Bar` / `StatusBar` path is a second check.
  `--keep-chrome-changes` records them (`--office-command-bars` is an alias).
* **Keyboard:** see [privacy.md](privacy.md#keyboard). The hook callbacks only copy the message, key code / position
  and time into a lock-free queue; classification happens on the input thread and the key code goes no further. A key
  is attributed to the element that had the focus *when it was pressed* (a time-ordered focus history), not to the
  focus when the event is written (the key may have opened a dialog that took the focus).
* **Times:** an input's `t` is a Stopwatch timestamp taken in the hook callback (which runs before the application
  receives the key or click); WinEvent times are the callback time. Both have sub-millisecond resolution, unlike the
  GetTickCount times in the OS structures (15.6 ms steps), so an input is never written after the effect it caused.
* **Clicks** are reported on the nearest ancestor (at most 5 parents) that supports Invoke / Toggle / SelectionItem /
  ExpandCollapse — the Button, not the Text inside it — so the click and the button's `invoke` share a ref. The other
  elements fetched on the way count as the same element for `causeConfidence`.
* **Replay facts of clicks** ([event-schema.md](event-schema.md#replay-facts)): `target` comes from the same element
  cache request (IsEnabled, IsOffscreen, Value.IsReadOnly, the `Is…PatternAvailable` properties). `uniqueness` is a
  bounded walk on a worker of its own (`ScopeCounter`): the element's ancestors, then children-only queries until 120
  elements were read (40 for heavy providers), within 150 ms — never a descendants search. Not for browsers (the probe
  counts in the page), slow applications, a minute after a timeout in that application, or while an abandoned walk is
  still stuck. Only for clicks, never for WinEvent or value events.
* **Standard dialogs** (`#32770`): the icon (`STM_GETICON` on the icon static, compared with the shared system icons)
  and the default button (`DM_GETDEFID`, then the control's text) are read with `SendMessageTimeout` (100 ms,
  `SMTO_ABORTIFHUNG`) — queries that change nothing.
* **Top levels:** a `#32770` window is a dialog (`d…`) from its first event on, including its foreground event and
  `topLevelRef` of the elements in it. UIA focus events carry no window; their element's window is the one it was last
  reliably seen in (its own handle, a per-window subscription, the WinEvent's or the click's window), before falling
  back to the foreground window. Destroyed windows are forgotten (handles are reused).
* Each source reports counters in `source_health.detail` (UIA calls / timeouts / worker restarts, callbacks and their
  duration, hook duration, pings, skips because the target was slow).

### Never acting on the observed application

The collector only reads. It declares no Win32 function that moves focus, activates a window, sends input or posts
messages (a test checks every `NativeMethods.txt`), and the UIA / MSAA methods that act — `SetFocus`, acquiring control
patterns, `Invoke`, `Expand`, `Select`, `Toggle`, `SetValue`, `DoDefaultAction`, `accSelect`, `accDoDefaultAction` — are
banned at build time (`BannedSymbols.txt`, RS0030). The calls that do reach into an observed process are reads:
element-scope UIA cache requests and parent navigation, children-only `FindAll` on dialogs, `ElementFromPoint` after a
click and the bounded children-only uniqueness walk that follows it, MSAA `accName` / `accRole` / `accState` / `accValue` (values
under the value policy), `WM_NULL` (ping), `WM_IME_CONTROL` get-queries to the IME window, `STM_GETICON` /
`DM_GETDEFID` to standard dialogs, Excel COM property reads. `GetCursorInfo`, `LoadIcon` / `LoadCursor` (shared system
resources, no module) and the version resources of executables touch no observed process.

## COM foundation (`Truestep.Record.Com`)

Late-bound COM through runtime callable wrappers (RCWs) is easy to get subtly wrong: RCWs are shared per COM identity,
so releasing one "finally" breaks every other holder, and a forgotten reference keeps `EXCEL.EXE` alive after the user
closes it. `Truestep.Record.Com` makes ownership explicit and checks it at build time:

* `IComOwner<T>` / `ComRef<T>` own exactly one reference and release it exactly once (modelled on `IMemoryOwner<T>`).
* `ComBorrowed<T>` is a `readonly ref struct`: the compiler rejects storing it in a field, capturing it in a lambda or
  using it across `await`; it has no release method. `AddRefToOwner()` is the single escape hatch.
* `ComScope` owns everything obtained in a block and releases it in reverse order; `Detach` moves ownership out.
* `ComLeakTracker` counts live owners (with creation stacks in debug builds) and reports leaks at shutdown.
* Outside `Truestep.Record.Com`, raw lifetime APIs (`Marshal.ReleaseComObject`, `FinalReleaseComObject`,
  `GetObjectForIUnknown`, …) are banned (`BannedSymbols.txt`, RS0030 as error), and an owner that goes out of scope
  undisposed fails the build (CA2000 as error; owner-returning APIs are named `Create*`/`Open*` so CA2000 tracks them).
* Every hand-written COM interface declaration is checked against a manifest of known IIDs, which is itself checked
  against two independent oracles (`System.Runtime.InteropServices.ComTypes` and CsWin32 / Windows metadata).

### Excel source

* No Office primary interop assemblies: the AppEvents sink is a hand-made `IDispatch` produced by `ComWrappers`.
* Discovery looks for Excel main windows every 500 ms. An attach that fails on the start screen (no workbook window
  yet) is retried as soon as a workbook window (`EXCEL7`) appears, so edits right after Ctrl+N are not missed; events
  before the attach are still lost. If a COM call fails while Excel is busy (`RPC_E_CALL_REJECTED`, e.g. during "Save
  your changes?"), the event is kept as partial and named after the last workbook seen in that instance.
* Attach order per Excel main window: ROT (workbook monikers / `!{CLSID}`) → `GetActiveObject` → `OBJID_NATIVEOM` on the
  `EXCEL7` child window. Excel started by automation registers in the ROT immediately; **Excel started normally by the
  user registers late, and `OBJID_NATIVEOM` is the path that works** (it needs an open workbook window).
* Before subscribing, the AppEvents DISPIDs are verified against Excel's own type library; on a mismatch truestep-record does
  not subscribe (wrong DISPIDs would silently mislabel events).
* Excel raises events with named arguments in declaration order; the sink handles both named and positional layouts.
* While a modal dialog is open (e.g. Save As), Excel rejects calls; by-value event arguments are captured first and a
  retrying message filter is registered on each STA thread.

## Storage

```text
%LOCALAPPDATA%\truestep-record\            (or $TRUESTEP_RECORD_HOME)
  record.db (-wal, -shm)          the store (SQLite, WAL)
  data.key                          data key of the store, protected with DPAPI (CurrentUser)
  key.bin                           per-installation hash key for value hashes (32 random bytes)
  control.json                      {"paused": true|false, "until": "<ISO time>"}  (until: a timed pause)
  values.json                       {"id", "state": open|ended, "startedAt", "until", "endedAt"?}: time-boxed value recording
  recorder.lock                     held open (no sharing) by the running recorder: one recorder per directory
  recorder.lock.held                also held open (no sharing) by the running recorder; what `IsHeld` probes
  recorder-policy.json              allowed / value-denied executables of the running recorder (for captures; deleted at stop)
  tray-settings.json                the tray app's settings and the consent answer
  tray.log, tray.log.1              the tray app's diagnostic log (recorder messages, no event data; 1 MB each)
  recordings\<recordingId>\         recordings of older versions (still read; `truestep-record migrate` imports them)
    events.jsonl, elements.json
```

Tables of `record.db` (`PRAGMA user_version` = 1):

| Table | Columns | |
|---|---|---|
| `meta` | `key` PK, `value` | `key_provider` (`dpapi-currentuser` / `insecure-test`), `key_check` (verifies the data key) |
| `recordings` | `id` PK, `started_at`, `stopped_at`, `origin` (`recorder` / `import`) | times in Unix ms UTC |
| `events` | `recording_id`, `seq` (PK together), `t` (Unix ms UTC, indexed), `t_offset` (minutes), `verb`, `actor`, `app_exe`, `subject_ref`, `caused_by`, `body`, `has_values` | `body` = the event's JSON line, encrypted; `has_values` = holds data kept only because of the value window (0 / 1; added in place to older stores) |
| `elements` | `recording_id`, `ref` (PK together), `first_seq`, `last_seq`, `body`, `has_values` | `body` = the `ElementEntry` JSON, encrypted; `has_values` = seen in a flagged event |
| `feedback` | `id` PK, `at`, `body` | created on first use: context-pack feedback ([context.md](context.md#feedback)), `body` encrypted |

* **Exact JSON.** `body` holds the JSON line exactly as the encoder produced it, so `truestep-record export` writes the same
  bytes a JSONL writer would have (tested), and the event schema stays the contract — the columns are an index.
* **Encryption.** AES-256-GCM per row with a random nonce; the associated data is `event/<recording>/<seq>` (or
  `element/<recording>/<ref>`), so a modified row, a row copied to another place and a row from another key all fail
  authentication. Readers skip and count such rows ("N stored events could not be read"). The data key is created on
  the first write; see [privacy.md](privacy.md#encryption-at-rest) for what it protects against.
* **Readers.** `truestep-record status / view / export` and `truestep-record-mcp` all go through `IRecordingReader`
  (`RecordingReader`: the store plus legacy JSONL directories; a recording in both is read from the store). A reader
  opens the database per call and holds nothing between calls; `wait_for` and channel push read only events after
  the last seq they saw.
* **Retention.** `truestep-record record --retain-days N` (default 30) and `--max-size-mb N` (default 1024; 0 = no limit)
  are applied when the recorder starts and then daily, on the writer task: events older than N days, then the oldest
  events until the pages in use are under 90 % of the cap; element entries and recordings whose events are all gone
  (except the one being recorded) go with them, and freed pages are returned (incremental vacuum). Legacy JSONL
  directories are deleted by file age. `truestep-record prune` applies the same policy on demand.
* **Value recording.** `IValuePermission` (`IsActive(at)`, `ExpiresAt`, `Changed`; `Pipeline/ValuePermission.cs`) is
  the user's time-boxed permission to keep values as text; `RecorderConfig.ValuePermission`, by default the data
  directory's `ValuePermission` (`RecordingStore.Values`), which is also kept in `values.json` so `truestep-record values`
  in another process reaches the recorder. The desktop, Excel and browser sources read values while it is active, and
  the privacy filter keeps them as text by event time. The pipeline follows `values.json` once a second
  (`ValuePermission.Sync`) and writes `values_on` / `values_off` with the window's own start and end times. The owner
  (tray, CLI) and the pipeline end it (`End`) on pause, session lock / sign-out / sleep / disconnect, and at the start
  and stop of a recording.
  Value-bearing events inside such a period are pruned after `ValueRetainDays` (default 7), using the clear-text
  `verb` / `seq` / `t` columns only.
* **Failures.** While the database cannot be written (disk full, locked), events stay in memory (up to 100,000, then
  the oldest are dropped and counted) and the write is retried on the next tick.

## Tray app

`truestep-record-tray` (`src/Truestep.Record.Tray`) runs the recorder in its own process for days, for users who do not use a
terminal. It is split so that everything testable lives in `Truestep.Record.Tray.Core` (no WinForms; tested on Linux):

```text
Program (mutex, consent, lock check)
  └─ TrayApp (NotifyIcon + ContextMenuStrip, 2 s UI timer)          Truestep.Record.Tray      — Windows UI only
       ├─ TrayMenuState.From(TrayInputs, TrayText)                   Truestep.Record.Tray.Core — pure: icon, tooltip, items
       ├─ RecorderController ── IRecordingSession ── Recorder.TryOpen(store, settings.ToRecorderConfig())
       ├─ TraySettingsStore (tray-settings.json: load / save / migrate)
       ├─ StartupRegistration ── IRunKey (RegistryRunKey: HKCU\Software\Microsoft\Windows\CurrentVersion\Run)
       ├─ TrayData (today's timeline via Truestep.Record.Render, export via Truestep.Record.Export), StoreStats (count / size)
       └─ IconPixels (ARGB pixels → .ico bytes; no binary assets, no native handles)
```

* **Same recorder as the CLI.** `Recorder.TryOpen` (`Truestep.Record.Collector.Recording`) composes the sources, the pipeline
  and the store sink for both `truestep-record record` and the tray app from a `RecorderConfig`. It takes
  `recorder.lock` (opened with `FileShare.None`; released by the OS if the process dies), so only one recorder writes a
  data directory: the CLI prints an error, the tray app refuses to start. Having taken it, the recorder also holds
  `recorder.lock.held` the same way; `RecorderLock.IsHeld` (the tray's check at start) opens only that file, shared,
  and reads a sharing violation as "held" — it never touches `recorder.lock`, so a probe cannot make a recorder that
  is starting at the same moment fail as busy. The tray app passes
  `ResumeOnStart = false`, so a pause survives a sign-out; the CLI clears it as before.
* **Consent first.** Until `tray-settings.json` says `"consent": "Accepted"` the recorder is not even composed. A
  corrupt settings file is moved to `tray-settings.json.bad` and the consent dialog is shown again; a file written by a
  newer version is read but never overwritten. A version-less (hand-written) file is migrated (comma-separated lists,
  `"consent": true`).
* **Control.** Pause / resume write `control.json`, which the pipeline polls every second (so `truestep-record pause` from a
  terminal works too). *Pause for 15 min* writes `"until"`; the pipeline resumes by itself once it has passed, even if
  the tray app was restarted meanwhile. *Mark* calls `RecordingPipeline.Mark`, which writes a `mark` event (`actor`
  user, payload `Mark` with the label) on the next tick — dropped while paused, like every event.
* **State.** The UI polls the controller (phase, error) and source health every 2 s; an `Unavailable` or `Stopped`
  source turns the icon amber and is named in the menu and tooltip (recording continues with the other sources).
  Event count since local midnight and the store's size are read every 10 s off the UI thread (`StoreStats`: the
  indexed `t` column and file sizes; nothing is decrypted).
* **Settings apply on restart.** Every (re)start reads `tray-settings.json`; after saving settings the app offers to
  restart the recording (a new recording id). *Delete all data* stops the recorder, runs the same purge as
  `truestep-record purge --yes`, deletes the temporary timeline files and starts a fresh recording.
* **Timeline.** *Open today's timeline* renders every recording with events since midnight (from its first event of
  today) with the `truestep-record view` renderer into `%TEMP%\truestep-record\truestep-record-<date>.txt` and opens it with the default
  editor. The file is a plain-text copy; it is deleted on exit and on purge.
* **Own windows only.** The app shows and activates only its own dialogs; the banned-API list applies to it as well,
  and it never focuses, activates or acts on another process.
* **The recorder and the tray's own windows.** The recorder runs in the tray's process, so truestep-record never looks into
  that process's windows: the WinEvent hooks skip it (`WINEVENT_SKIPOWNPROCESS`), the UIA source never subscribes to
  it and drops its focus events, and clicks, keys, menus, the clipboard source and the foreground capture leave it out
  (`DesktopContext.Observes`), even with every application allowed. A UI Automation call from the recorder into the
  tray's menus or dialogs would be a client calling providers of its own process, which UI Automation can only serve
  through the tray's UI thread. All UI Automation client work runs on dedicated MTA threads (`UiaWorker`, the UIA
  source's registration thread), never on the UI thread.
* **Menu commands after the click.** Every menu command is posted to the UI thread and runs after the click handler
  returned (`MenuCommands.Deferred`). A command that opens a modal dialog would otherwise run it inside the click; when
  the click is a UI Automation Invoke (screen readers, automation tools), the Invoke then did not return until the
  dialog closed, and while the UI thread was nested in it every further UI Automation call into the tray took seconds.
  A posted command runs only if its item is still enabled and the app is not exiting when its turn comes (two clicks
  posted in one turn must not run Exit inside Delete all data's confirmation). *Pause*, *Pause for 15 min*, *Resume*
  and *Stop recording values* are not posted: commands that reduce what is recorded take effect inside the click.
  Buttons that open a modal window inside a dialog (Settings: add a folder) are posted the same way.
* **Dialog size.** After scaling, each dialog is fitted into the working area of its screen (`TrayLayout.Fit`): at
  most that size, its minimum size lowered to fit, re-centred when it does not fit where it is. Buttons are docked at
  the bottom and stay visible; the content areas scroll or shrink.
* **Sign-out.** `SystemEvents.SessionEnded` stops the recorder (final events, element table) within 5 s.
* **Ask an AI / value recording.** *Ask an AI…* (`ContextForm`, logic in `ContextAssistant`) builds a context pack
  ([context.md](context.md)); the window it may read is found when the menu opens (`ForegroundCapture.FindTarget`:
  first titled window in z-order that is not the tray app's or the shell's). *Record typed values* writes
  `values.json`; the icon (`RecordingValues`) and the menu show the time left.

## Measurements

Measured with an earlier version of the collector (WinEvents + UIA + window classes + MSAA + clipboard + files) in a
desktop session on a 2-vCPU Windows Server 2022 VM, scripted Notepad / Excel / Edge scenario of about 3.5 minutes:

| | Result |
|---|---|
| events | 1,738 raw → 469 written (202 merged by fusion, 1,075 filtered as noise), 0 dropped |
| CPU | 1.45 % average (≈5 % peak while operating) — target: ≤ 1–2 % average |
| memory | 40–50 MB — target: ≤ 200 MB |
| latency to file | 2.8 s average, 7.3 s max (UIA query queue) — fine for recording; push needs a WinEvent-only fast path |
| UIA calls | 456, average 30 ms, 3 timeouts; 131 skipped because the target was slow |

Lessons that shaped the design:

* **WPF text boxes raise no WinEvents** for focus or value changes, only UIA events. Sources must subscribe to UIA
  events (focus changed, property changed for Value/Name, structure changed) instead of reacting to WinEvents only.
* Browser accessibility trees produce many name changes (more than half of all raw events in the test): they need
  per-application noise rules.
* Interrupting dialogs (licence prompts, feature announcements) were captured reliably — they are worth recording.
* The Excel source survived a 301-cell-change stress run and COM/user-started scenarios with zero RCW release errors,
  zero leaked references, and no `EXCEL.EXE` left behind.

## Status

| Component | State |
|---|---|
| Schema, JSON Schema, samples | implemented, tested |
| Text views (timeline, snapshot, digest) | implemented, golden-tested |
| MCP server, channel push | implemented, wire-tested (channel delivery into a live Claude Code session not yet verified) |
| Pipeline: fusion, privacy filter, encoder, store sink, JSONL export | implemented, tested |
| Excel COM source | implemented; exercised on Windows Server 2022 |
| WinEvent / UIA / MSAA / input / clipboard / file / session / responsiveness sources | implemented (see *Desktop sources*), exercised on Windows Server 2022; platform-independent logic unit-tested, Windows runtime to be verified on Windows 11 |
| Element table writer | implemented (`elements` table; `elements.json` on export) |
| SQLite store, retention, encryption at rest (DPAPI data key, AES-GCM rows) | implemented, tested on Linux with the test key provider; DPAPI to be verified on Windows |
| Context pack (`Truestep.Record.Render.Context`), MCP `context`, `truestep-record context`, time-boxed value recording | implemented, golden / unit tested; foreground capture and tray dialog to be verified on Windows |
| Observation quality report (`Truestep.Record.Render.Quality`), `truestep-record report quality [--then]`, MCP `quality`, tray notice after *Stop recording* | implemented, golden / unit tested; tray balloon and menu to be verified on Windows |
| Tray UI | implemented ([Tray app](#tray-app)) |
| Browser extension (Chrome / Edge), native host, `BrowserSource` | implemented, tested on Linux (pipe, framing, mapping, filtering; extension logic with jsdom); to be verified in Edge / Chrome on Windows |
