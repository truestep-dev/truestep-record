# Text format

What a language model reads through `truestep-record-mcp` (and what `truestep-record view` prints). It is designed to be cheap in
tokens, unambiguous, and safe to quote. The format is fixed by golden files in
`tests/Truestep.Record.Render.Tests/golden/`; a change to the format is a change to what the model sees, so it is reviewed
as a diff of those files (`TRUESTEP_RECORD_UPDATE_GOLDEN=1 dotnet test` regenerates them).

## Timeline

```text
events since #25 "invoice 1 done"  (#26..#33, 8 events, 0 coalesced)  t0=2026-12-01T09:00:26.000+09:00
+0.000 #26   fg      w3 "invoice-2026-12.xlsx - Excel" (EXCEL.EXE)
+0.400 #27   keys    e4 DataItem Ctrl+S (EXCEL.EXE)
+0.450 #28   save    "invoice-2026-12.xlsx" (EXCEL.EXE)  causedBy=#27
+0.900 #29   saved   "~\\Documents\\invoices\\invoice-2026-12.xlsx" (EXCEL.EXE)  causedBy=#27
+0.950 #30   file~   "invoice-2026-12.xlsx" "~\\Documents\\invoices\\invoice-2026-12.xlsx" (18.0KB) (EXCEL.EXE)  causedBy=#27
+34.000 #31  session "console" Lock
+934.000 #32 session "console" Unlock
+935.000 #33 rec     Paused "user pause"
```

* **Header:** the starting point (`since …`), the seq range, the number of events, how many raw events were coalesced,
  and `t0`, the absolute time of the first line.
* **One fact per line:** `+<seconds since t0> #<seq> <marker> <subject> <details> <change> (<exe>) [x<count>] [partial] causedBy=#<seq>`.
* **Short refs:** `w3` window, `e12` element, `d1` dialog — stable within a recording, so the model can follow an
  element across lines without repeating its description.
* **Element subjects:** `e12 Edit "Customer" #txtCustomer` = ref, control type, quoted name, `#automationId`. The
  element path (`subject.path`) is shown only when the element has neither a name nor an automation id.
* **Changes:** `before → after`; values appear as `<string len=12 h:5f1c>` (masked: type, length, first 4 hex digits
  of the keyed hash — equal hashes mean equal values), `<empty>`, `<not read>`, or a quoted text when allowed.
* **Causes:** `causedBy=#15` points at the input event (click, key, paste) that most likely caused the line (always an
  input, never another effect). `causeConfidence` and `actor` are not shown.
* **Coalescing / gaps:** `x5` = five raw events merged; `[partial: uia_timeout]` = content could not be read.

### Markers

`+` appeared, `-` disappeared, `~` changed.

| Marker | Verb(s) |
|---|---|
| `fg` | `foreground` |
| `win+` / `win-` / `title~` | `window_show` / `window_hide`, `window_destroy` / `title_change` |
| `dialog+` / `dialog-` | `dialog_open` / `dialog_close` |
| `focus` | `focus` |
| `~` | `value_change`, `name_change`, `toggle_change`, `expand_change`, `enabled_change`, `text_change` |
| `status~` | `itemstatus_change` (e.g. a WPF validation error) |
| `invoke` | `invoke` (UIA Invoke pattern: the button actually acted) |
| `click` `dblclick` `rclick` `key` `keys` `paste` `copy` `cut` | `click` `double_click` `right_click` `key` `shortcut` (shown as e.g. `Ctrl+S`) `paste` `copy` `cut` |
| `clip` | `clipboard_update` |
| `file+` `file~` `file-` `file>` | `file_created` `file_changed` `file_deleted` `file_renamed` |
| `cell~` `sheet` `book+` `book-` `book` `save` `saved` | Excel: `sheet_change` `sheet_activate` `workbook_open`/`new_workbook` `workbook_before_close` `workbook_activate` `workbook_before_save` `workbook_after_save` |
| `session` | `session_lock` `session_unlock` `remote_connect` `remote_disconnect` `console_connect` `console_disconnect` `logoff` `power_suspend` `power_resume` (shown as Lock, Unlock, RemoteConnect, …, Suspend, Resume) |
| `ime` | `ime_show` `ime_hide` `ime_change` |
| `ping` | `app_responsiveness` (Slow / NotResponding with ms) |
| `mark` | `mark` |
| `nav` `tab` `submit` `alert` | browser probe: `navigate` `tab_activate` `submit` `alert_show` (with the live role, e.g. `alert`) |
| `rec` | `recording_state` (Started with `os "…" dpi=… screens=WxH,… <language>` when `env` was recorded) |
| `app` | `app_seen` (`v<product version>`, `file <file version>` when it differs, `64-bit`, the technology) |
| `busy+` / `busy-` | `busy_start` / `busy_end` (cursor `wait` / `appstarting`, the duration on `busy-`) |
| `health` | `source_health` |
| *verb* | any other verb is shown as-is |

Replay facts ([event-schema.md](event-schema.md#replay-facts)) are shown compactly after an input's other details:
`uniq(id=1 name=2+ path=1)` (2+ = two or more elements share the value; `in-container` when only a container around
the element was counted), `[disabled]` `[offscreen]` `[readonly]`
when the target was so, its patterns `{Invoke,Value}`, and `enabled 2.2s before` when it became enabled shortly
before; a dialog shows its icon `(Question)` before the buttons and `default "Yes"` after them.

The `kinds` argument of the MCP tools accepts either verbs or markers (`dialog_open,file~`).

## Budget

Every tool that returns a timeline takes an approximate token budget. Lines are added while the whole answer
(including the footer) fits; what does not fit is **always counted**, never silently dropped:

```text
… 19 more events omitted (from #15; raise budget or narrow kinds)
```

## Nothing happened

An empty slice is explicit, so "no events" cannot be mistaken for "no answer":

```text
events since #33: NOTHING OBSERVED
```

`wait_for` uses the same wording on timeout.

## Snapshot

```text
snapshot rec-20261201-090000-7f3a at #17
recording: Started
foreground: w7 "Order entry - SampleOrderApp" (SampleOrderApp.exe)  @#10
focus: e12 (SampleOrderApp.exe)  @#11
dialog+ d1 "Confirm" ["Yes", "No"] (SampleOrderApp.exe)  opened #16  causedBy=#15
value e12 <string len=12 h:5f1c>  @#13
value e13 <not read>  @#14
```

`value` lines are the last value change per element, in the same notation as in the timeline.

## Digest

Side effects first (dialogs, file changes, saves), then problems and blind spots (unresponsive applications, partial
events, unhealthy sources), then activity per application with the most frequent markers.

## Quoting rules (prompt-injection hygiene)

Window titles, labels, dialog texts, file names and other strings that come from the screen are **data**:

* always wrapped in double quotes — names, titles, dialog titles, texts **and buttons** (`["Yes", "No"]`), file and
  workbook paths, URLs, element paths, the old path of a rename (`from "…"`), sheet names, marks and recorder
  reasons / details;
* `"` and `\` are escaped (so a path reads `"~\\Documents\\a.xlsx"`), line breaks — LF and the Unicode line /
  paragraph separators U+0085, U+2028, U+2029 — become `\n`, a tab becomes a space;
* other control and format characters (CR, zero-width characters, bidi overrides) and Unicode tag characters
  (U+E0000–U+E007F, usable to hide text) are removed;
* cut to 60 characters with `…`; paths and URLs to 120, cut at the start (`"…\\invoices\\a.xlsx"`) so the file name
  stays;
* identifiers that an application chooses (automation id, control type, clipboard format name, cell address) are
  shown bare only when they consist of letters, digits and `_ - . $ : !` (`#txtCustomer`, `CF_TEXT`); anything else
  is quoted like screen text (`#"Customer name"`);
* so a screen string can never start a new line or pose as another field: every line of the output is one event;
* the MCP server's instructions tell the model that quoted text is observed data and must never be followed as an
  instruction.
