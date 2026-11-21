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
  `after`). Input facts (clicks, keys, pastes) are never merged: every click counts.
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
| WinEvents, shell hook, session, clipboard, low-level input hook | one dedicated thread with a message loop | all arrive as window messages |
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
    elements.json                   element table (planned: written by the UIA source)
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
| WinEvent / UIA / MSAA / clipboard / file / session / input sources | placeholders (`PendingSource`); port pending |
| Element table writer, SQLite store, retention, encryption, tray UI, browser extension | planned |
