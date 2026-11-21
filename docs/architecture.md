# Architecture

wintrail has two halves that never run in the same process:

```text
                 ┌──────────────────────────── Windows session of the user ─────────────────────────────┐
 WinEvents ─────┐│                                                                                        │
 UI Automation ─┤│  ┌──────────────────────────────┐   append   ┌──────────────┐                          │
 MSAA ──────────┤│  │ Collector (C#, `wintrail      │──────────▶│ events.jsonl │◀── read ──┐              │
 Excel COM ─────┼┼─▶│   record`)                    │            └──────────────┘           │              │
 Clipboard ─────┤│  │  sources → Channel<RawEvent>  │                                 ┌──────┴───────────┐  │
 Files ─────────┤│  │  → fusion → privacy filter    │                                 │ wintrail-mcp (F#)│  │
 Session/lock ──┘│  │  → encoder (seq, causedBy)    │                                 │ tools / channels │  │
                 │  └──────────────────────────────┘                                  └──────┬───────────┘  │
                 └────────────────────────────────────────────────────────────────────────────┼──────────────┘
                                                                                     stdio (MCP)
                                                                                     Claude Code / other clients
```

* The **collector** runs in the user's interactive session (UI information is not reachable from a service in
  session 0). It keeps recording whether or not an AI client is connected.
* **wintrail-mcp** is started by the MCP client over stdio, reads the recording and answers. It is read-only and
  cross-platform (it only reads files), so analysis-side work can be developed and tested without Windows.

## Projects

| Project | Language | Role |
|---|---|---|
| `Wintrail.Schema` | F# | The contract: event record, payload union, element table, snapshot; JSON encoding. No Windows dependency. |
| `Wintrail.Render` | F# | Text views for language models: timeline, snapshot, digest. Fixed by golden tests. |
| `Wintrail.Export` | F# | Process-mining export: OCEL 2.0 JSON and IEEE 1849 XES ([export.md](export.md)). Fixed by golden tests. |
| `Wintrail.Mcp` | F# | MCP server (official C# SDK) with observation tools and optional channel push. |
| `Wintrail.Collector` | C# | Sources, channel pipeline, fusion, privacy filter, encoder, JSONL writer, recording store. |
| `Wintrail.Com` | C# | COM reference ownership for the Windows sources (see below). |
| `Wintrail.Cli` | C# | The `wintrail` command. |

C# is used where Windows APIs, COM and hooks are involved; F# where the work is transforming event sequences.

## The collection pipeline

```text
ISource ─┐
ISource ─┼─▶ Channel<RawEvent> (bounded, drops counted) ─▶ FusionStage ─▶ PrivacyFilter ─▶ EventEncoder ─▶ JsonlWriter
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
* **PrivacyFilter** applies the user's choices before anything touches the disk (see [privacy.md](privacy.md)).
* **EventEncoder** assigns `seq` and links effects to causes: an event within 2 s after an input-family event
  (`click`, `key`, `paste`, …) in the same process (or where either process is unknown) gets
  `causedBy = <seq of the input>` and a `causeConfidence` (`sameElement` / `sameProcess` / `timeWindowOnly`). Only
  inputs are causes, so the shape is a star: the invoke, the dialog and the file write of one click all point at that
  click. It also derives `actor` (`user` / `app` / `system`) with `Wintrail.Schema.Actor.derive`. This is a heuristic:
  an unrelated event that happens to fall in the window is attributed too.
* The writer appends one JSON object per line and flushes each line, so readers can tail the file.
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

wintrail must not slow down or change the behaviour of the applications it observes:

* **No full UI tree walks on the event path.** Only the element that changed is fetched (UIA cache requests, shallow).
  Walking large trees can block the target's UI thread.
* **Reads can have side effects.** Reading a value can, in some applications, commit an auto-complete suggestion.
  Values are therefore off by default, and known-dangerous controls are never read.
* **Hook callbacks return immediately.** The low-level mouse hook records button presses only (no movement) and
  hands work to another thread; a slow hook makes the whole desktop's mouse sluggish.
* **Back off from slow applications.** A responsiveness ping measures the target's UI thread; while it is slow, UIA
  queries to it are skipped (and the events are marked `partial`).
* **COM event handlers only enqueue.** Excel calls back into wintrail synchronously; all queries to Excel happen after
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
| `Input` | `WH_MOUSE_LL`, `WH_KEYBOARD_LL` (button presses; key facts only) | hooks: own thread; consumer: own thread + UIA worker (element under the pointer) | `click` `double_click` `right_click` `key` `shortcut` `copy` `cut` `paste` |
| `Clipboard` | `AddClipboardFormatListener` | message loop; content read on a throw-away thread (500 ms) | `clipboard_update` |
| `Session` | `WTSRegisterSessionNotification`, `WM_POWERBROADCAST` | message loop (hidden top-level window) | `session_lock` `session_unlock` `remote_connect` `remote_disconnect` `console_connect` `console_disconnect` `logoff` `power_suspend` `power_resume` |
| `Win32` | `SendMessageTimeout(WM_NULL, SMTO_ABORTIFHUNG, 200 ms)` to the foreground window every second | own task | `app_responsiveness` (state changes only) |
| `FileSystem` | `FileSystemWatcher` on the `--folder`s | thread pool | `file_created` `file_changed` `file_deleted` `file_renamed` |

* **Refs and `topLevelRef`.** Every source takes refs from one registry, so the click (Input), the invoke (Uia) and the
  focus (WinEvent) of one button share `subject.ref` — which is what `causeConfidence: sameElement` compares. Elements
  are identified by process + UIA RuntimeId (else by their descriptive fields); `topLevelRef` is the `w…` / `d…` of the
  root window (a `#32770` window or one reported by `EVENT_SYSTEM_DIALOGSTART` is a dialog).
* **Element paths** are computed once per element by navigating parents with element-scope cache requests (O(depth)
  calls, no subtree or sibling enumeration), so steps carry `[@AutomationId]` / `[@Name]` but never a sibling index.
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
* **Office command bars:** value and name changes inside the Ribbon, the status bar and the quick-access toolbar
  (windows below an `MsoCommandBar`; checked before any UIA call, with the `Ribbon` / `Status Bar` path as a second
  check) are not recorded by default: they follow the selection, the document and the zoom (Ctrl+N in Excel raised ten
  of them), not the user's input. `--office-command-bars` records them.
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
click, MSAA `accName` / `accRole` / `accState` / `accValue` (values under the value policy), `WM_NULL` (ping),
`WM_IME_CONTROL` get-queries to the IME window, Excel COM property reads.

## COM foundation (`Wintrail.Com`)

Late-bound COM through runtime callable wrappers (RCWs) is easy to get subtly wrong: RCWs are shared per COM identity,
so releasing one "finally" breaks every other holder, and a forgotten reference keeps `EXCEL.EXE` alive after the user
closes it. `Wintrail.Com` makes ownership explicit and checks it at build time:

* `IComOwner<T>` / `ComRef<T>` own exactly one reference and release it exactly once (modelled on `IMemoryOwner<T>`).
* `ComBorrowed<T>` is a `readonly ref struct`: the compiler rejects storing it in a field, capturing it in a lambda or
  using it across `await`; it has no release method. `AddRefToOwner()` is the single escape hatch.
* `ComScope` owns everything obtained in a block and releases it in reverse order; `Detach` moves ownership out.
* `ComLeakTracker` counts live owners (with creation stacks in debug builds) and reports leaks at shutdown.
* Outside `Wintrail.Com`, raw lifetime APIs (`Marshal.ReleaseComObject`, `FinalReleaseComObject`,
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
* Before subscribing, the AppEvents DISPIDs are verified against Excel's own type library; on a mismatch wintrail does
  not subscribe (wrong DISPIDs would silently mislabel events).
* Excel raises events with named arguments in declaration order; the sink handles both named and positional layouts.
* While a modal dialog is open (e.g. Save As), Excel rejects calls; by-value event arguments are captured first and a
  retrying message filter is registered on each STA thread.

## Storage

```text
%LOCALAPPDATA%\wintrail\            (or $WINTRAIL_HOME)
  key.bin                           per-installation hash key (32 random bytes)
  control.json                      {"paused": true|false}
  recordings\<recordingId>\
    events.jsonl                    events (docs/event-schema.md)
    elements.json                   element table: descriptors of the element refs in events.jsonl (rewritten every minute and at stop)
```

JSONL keeps the pre-alpha simple and inspectable. Planned: an append-only SQLite store (WAL) with retention limits
and optional per-user encryption (DPAPI).

## Prototype measurements

Measured with the prototype collector (WinEvents + UIA + window classes + MSAA + clipboard + files) on a Windows Server
2022 desktop session, scripted Notepad / Excel / Edge scenario of about 3.5 minutes:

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
| Pipeline: fusion, privacy filter, encoder, JSONL | implemented, tested |
| Excel COM source | ported from the prototype |
| WinEvent / UIA / MSAA / input / clipboard / file / session / responsiveness sources | ported from the prototype (see *Desktop sources*); platform-independent logic unit-tested, Windows runtime to be verified on Windows 11 |
| Element table writer | implemented (elements.json) |
| SQLite store, retention, encryption, tray UI, browser extension | planned |
