# Event schema

A recording is exchanged as `events.jsonl` (one event per line, UTF-8; `truestep-record export`) and `elements.json` (the
element table; `truestep-record export --elements`). The local store keeps each event's JSON line unchanged (see
[architecture.md](architecture.md#storage)), so an export is byte for byte what the collector encoded. The F# types in `src/Truestep.Record.Schema` are the reference definition; `schema/truestep-record-event.schema.json`
(JSON Schema draft 2020-12) describes the same shapes and is kept in sync by tests (enum and payload-case sets are
compared by reflection; every sample and every payload case is validated and round-tripped byte for byte).

Current version: **`schemaVersion` = "0.2"** (draft, under discussion with downstream consumers; see
[Open questions](#open-questions)). Changes from 0.1 are listed under [Versioning](#versioning).

## JSON conventions

* Field names are camelCase. Fields whose value is absent (`None`) are **omitted**, never `null`.
* Unions are objects with an internal tag **`"kind": "<CaseName>"`** and named fields: `{"kind":"Masked","valueType":"number","len":5}`.
* Cases without fields are written as the bare case name: `"NotRead"`, `"Uia"`, `"Office"`. Exceptions with explicit
  JSON names: `actor` (`"user"`, `"app"`, `"system"`) and `causeConfidence` (`"sameElement"`, `"sameProcess"`,
  `"timeWindowOnly"`).
* Single-case unions are unwrapped: a `DurableRef` is the string `"rec-…:e12"`.
* Times are ISO 8601 local times with offset (`2026-12-01T09:00:04.21+09:00`); fractional seconds have no trailing zeros.
* Text is written as-is (no `\uXXXX` escaping of non-ASCII).

`Truestep.Record.Schema.Json.options` is the `JsonSerializerOptions` that implements these rules (FSharp.SystemTextJson).

## The event

| Field | Type | |
|---|---|---|
| `schemaVersion` | string | `"MAJOR.MINOR"`; see *Versioning* |
| `seq` | integer ≥ 1 | monotonic within a recording: the order events were written. Observed events are held (1.5 s; up to 6 s while a browser window's title waits for the extension, [lineage.md](lineage.md#desktop-ai-apps)) and written in time order as far as they arrived within the hold; the recorder's own events (`values_on` / `values_off`, `recording_state`, `mark`, `source_health`, `app_seen`) are written when they happen, so a later `seq` can have an earlier `t` than the event before it — sort by `t` for time order |
| `t` | timestamp | when the fact happened (first report, for fused events) |
| `session` | string | recording id, `rec-YYYYMMDD-HHMMSS-xxxx` |
| `source` | `Source[]` | contributing sources, richest first |
| `app` | `{pid, exe, title?, tech?}` | `exe` is a file name, never a path; `tech` is `AppTech` |
| `subject` | `{kind, ref?, topLevelRef?, name?, controlType?, automationId?, className?, path?, url?, conversationHash?, turnIndex?}` | what the event is about (`conversationHash` / `turnIndex`: `AiTurn` subjects only) |
| `verb` | string | snake_case action (open set, see below) |
| `actor` | `"user"` \| `"app"` \| `"system"` | who acted, derived by truestep-record (absent = unknown); see *Causality and actor* |
| `before`, `after` | `ValueRepr` | for changes |
| `causedBy` | integer | `seq` of the **input-family** event that most likely caused this one |
| `causeConfidence` | `"sameElement"` \| `"sameProcess"` \| `"timeWindowOnly"` | how `causedBy` was attributed; only present with `causedBy` |
| `count` | integer ≥ 2 | raw events coalesced into this one (absent = 1) |
| `partial` | `true` | some content could not be read (absent = complete) |
| `partialReason` | string | e.g. `uia_timeout`, `com_0x80010001` |
| `payload` | `Payload` | verb-family data |

Enumerations (fieldless unions):

* `Source`: `WinEvent` `Uia` `Msaa` `Win32` `Com` `Clipboard` `FileSystem` `Session` `Shell` `Wmi` `Input` `Browser` `Ime` `Recorder`
* `AppTech`: `Win32` `Wpf` `WinForms` `Vb6` `Delphi` `Java` `Chromium` `Office` `Uwp` `Unknown`
* `SubjectKind`: `Window` `Dialog` `Element` `Clipboard` `File` `Workbook` `Sheet` `Range` `Session` `Process` `Ime` `Recording` `Source` `AiTurn`

`subject.ref` is a short, recording-local reference: `w…` window, `e…` element, `d…` dialog, `t…` browser tab
(browser probe), `a…` one turn (prompt + answer) of an AI chat. `subject.url` never contains a query string or fragment; browser-probe URLs are also reduced to
origin + path with identifier- and name-like segments written as `:id` / `:email` / `:name` / `:q`; the one exception
to "no fragment" is a single-page application's hash route (`#/orders/:id`), reduced the same way
([browser.md](browser.md#urls-and-titles)).

`subject.topLevelRef` is the ref of the top-level window (`w…`) or dialog (`d…`) the subject lives in. For a dialog it
is the same ref as the subject of that dialog's `dialog_open` / `dialog_close`, so a click inside a dialog can be tied
to the dialog without `elements.json`: click "Save" (#15, `topLevelRef` `w7`) → `dialog_open` (#16, `subject.ref`
`d1`, `causedBy` 15) → click "Yes" (#17, `topLevelRef` `d1`) → `dialog_close` (#18, `subject.ref` `d1`, `causedBy` 17).
It is absent when the source does not know the top level (and on windows and dialogs themselves). Web content of a
browser seen through UI Automation has the browser tab's `t…` as `topLevelRef` once the tab the window shows is known
(like the browser probe's elements; see [Element paths](#element-paths)); before that, the window's `w…`.

`subject.path` depends on the subject kind:

* **Element** subjects: an element path, see [Element paths](#element-paths).
* **File** / **Workbook** subjects: the file path, with `~` for the user profile directory
  (`~\Documents\invoices\invoice-2026-12.xlsx`).

**AiTurn** subjects ([browser.md](browser.md#ai-chats)) are one turn of an AI chat: `ref` `a…` (one per conversation
and turn: the prompt, its answer and copies out of it share it), `topLevelRef` the browser tab, `url` the reduced chat
URL, `conversationHash` a keyed hash (HMAC-SHA256, first 16 bytes as 32 lower-case hex characters) of the conversation
id — absent when the id is not known or no hash key was available —, `turnIndex` the 1-based turn (the n-th prompt).

### `ValueRepr`

| JSON | Meaning |
|---|---|
| `"NotRead"` | the value was not read (the default) |
| `"Empty"` | empty field / cell |
| `{"kind":"Masked","valueType":"string","len":12}` | read but hidden: type and length only ("masked"; password fields, or hashing off) |
| `{"kind":"Masked","valueType":"string","len":12,"hash":"hmac:…"}` | "hashed": Masked with a keyed hash |
| `{"kind":"Text","text":"…"}` | text, only for applications the user allowlisted for values, or non-sensitive UI text (labels, item status) |

* `len` is the **primary privacy-preserving check** ("12 characters were entered", "the field became empty").
* `hash` is a per-installation HMAC (key in `key.bin`): equal values give equal hashes **only within the same
  installation**; hashes from different PCs (or from before a `purge`) never match. Password fields are never hashed.
* Excel `values` (multi-cell changes) is a `ValueRepr` list with the same rules.

### Verbs and payloads

Verbs are snake_case and an **open set**: readers must tolerate verbs they do not know (treat them as opaque). The
verbs written or reserved today, by family:

| Family | Verbs | Payload `kind` and fields |
|---|---|---|
| **Input facts** (the user did something) | `click` `double_click` `right_click` `key` `shortcut` `paste` `copy` `cut` | `Input`: `keys?` — never typed text, see *Keyboard facts* below. The verb carries the kind. `copy` / `cut` / `paste` also: `clipSeq?`, `via?`, `aiTurn?`, `range?` (see [Lineage fields](#lineage-fields)). Clicks also: `uniqueness?`, `target?` (see [Replay facts](#replay-facts)) |
| **Element** (UI Automation / WinEvent) | `focus` `value_change` `name_change` `toggle_change` `selection_change` `expand_change` `invoke` `itemstatus_change` `enabled_change` `structure_change` `text_change` | `Element`: `property?`, `frameworkId?` |
| **Window** | `window_show` `window_hide` `window_destroy` `foreground` `title_change` `window_flash` | `Window`: `hwnd?`, `ownerRef?`, `modal?` |
| **Dialog** | `dialog_open` `dialog_close` | `Dialog`: `title?`, `className?`, `buttons[]`, `text[]`, `owner?` (`{pid, exe, title?}`), `modal?`, `icon?`, `defaultButton?` |
| **Session** | `session_lock` `session_unlock` `remote_connect` `remote_disconnect` `console_connect` `console_disconnect` `logoff` `power_suspend` `power_resume` | `Session`: `sessionId?` |
| **Clipboard** | `clipboard_update` | `Clipboard`: `formats[]`, `textLen?`, `textHash?`, `ownerExe?`, `clipSeq?`, `history?`, `range?` |
| **Screen capture** (subject `Process` named after the tool) | `screen_capture` | `ScreenCapture`: `tool` `mode` `rect?` `captured[]` `clipSeq?` `imageWidth?` `imageHeight?` |
| **File** (allowlisted folders only) | `file_created` `file_changed` `file_deleted` `file_renamed` | `File`: `oldPath?`, `size?` |
| **Excel** (COM AppEvents, snake_case) | `sheet_change` `sheet_activate` `workbook_open` `new_workbook` `workbook_activate` `workbook_before_save` `workbook_after_save` `workbook_before_close` … | `Excel`: `book?` `sheet?` `address?` `cells?` `areas?` `values?` `hasFormula?` `saveAsUI?` `success?` |
| **IME** | `ime_show` `ime_hide` `ime_change` | `Ime`: `keyboardLayout`, `imeOpen`, `conversionMode?` |
| **Process** | `app_responsiveness` | `Responsiveness`: `state` (`Responsive` `Slow` `NotResponding`), `pingMs` |
| | `busy_start` `busy_end` (subject: the foreground `Window` / `Dialog`) | `Busy`: `cursor` (`wait` `appstarting`), `durationMs?` (on `busy_end`); see [Replay facts](#replay-facts) |
| | `app_seen` (subject: `Process` named after the exe) | `AppSeen`: `exe`, `fileVersion?`, `productVersion?`, `bitness?` (32 / 64), `tech?` (`AppTech`); see [Replay facts](#replay-facts) |
| | `process_start` `process_exit` | `Process`: `exitCode?` |
| **Browser page** (browser probe, [browser.md](browser.md)) | `navigate` `tab_activate` (subject: the tab, `Window` `t…`), `submit` `alert_show` (subject: a DOM element); also `click` `invoke` `focus` `value_change` `toggle_change` `itemstatus_change` `title_change` `dialog_open` `dialog_close` | none (`navigate`, `tab_activate`); `Element` with `frameworkId` `DOM` (`property`: `value`, `checked`, `aria-invalid`, or the live role for `alert_show`); `Input`; `Dialog` |
| **AI chat** (browser probe, [browser.md](browser.md#ai-chats)) | `ai_prompt` `ai_answer` (subject: `AiTurn` `a…`); `copy` out of an answer (subject: the copy button or the answer element) | `AiPrompt`: `site` (origin), `promptKind` (`ocr` `transcribe` `translate` `summarize` `table` `extract` `code` `other`), `promptHash?` (32 hex, keyed), `promptText` (`ValueRepr`: `Text` only inside the value window, else `NotRead`), `attachments[]` of `{kind` (`image` `file` `clipboard_image`)`, nameHash?, size?, mtime?, clipSeq?}`; `AiAnswer`: `turnIndex`; `Input` with `aiTurn` (the turn's `a…` ref) on the copy |
| **Recorder** | `mark` | `Mark`: `label` |
| | `recording_state` | `Recording`: `state` (`Started` `Paused` `Resumed` `Stopped`), `reason?`, `env?` (on `Started`: [Replay facts](#replay-facts)) |
| | `values_on` `values_off` | `Recording`: `state` (`Started` for on, `Stopped` for off), `reason?` (on: `"15 min, until 10:20:00"`; off: `expired` `stopped` `restarted` `paused` `session` `recording stopped`), `since?` (off: the window's start). Edges of the user's time-boxed value recording ([context.md](context.md#value-recording)). `subject.ref` = `"v-<id>"` pairs the on and off of one window (a renewal writes the old window's off after the new window's on); `t` = the window's own start and end. Values of events between them (by time) may be `Text`. `actor`: `system` |
| | `source_health` | `SourceHealth`: `source`, `state` (`Healthy` `Degraded` `Stopped` `Unavailable` `Disabled`), `dropped`, `errors`, `detail?` |

Notes:

* **`click` vs `invoke`.** `click` is the input *fact* (a mouse button went down on that element). `invoke` is the UIA
  Invoke pattern event: the control *acted* (a button's command ran). A click on a disabled button gives `click`
  without `invoke`; a keyboard-activated button gives `invoke` caused by a `key`. An `invoke` with `causedBy` = a
  click's `seq` and `causeConfidence` = `sameElement` is the same press.
* **`itemstatus_change`** reports the UIA ItemStatus property, which WPF uses for validation errors
  (`after` = the message as `Text`, `Empty` when cleared).
* **Dialog text.** `title`, `buttons` and `text` are UI labels: they are kept as text, but go through the same
  redaction (e-mail addresses, long digit runs) and length cap as every other label (see [privacy.md](privacy.md)).
  The dialog's cause is the event-level `causedBy` (the click / key that opened it), not a payload field. `owner` is
  the application that owns the dialog; when absent, readers fall back to the event's `app`.
* **A click that closes a message box.** A message box closes on the button's release, usually before the clicked
  element can be looked up with UI Automation (the window under the point is then the owner). For a press in a
  standard dialog (`#32770`) of another process that was in front under the point, the input hook notes the dialog
  and the child window under the point with window queries that send no message (its control id, button style and,
  for a button only, the text Windows keeps for it, up to 63 characters). When, by the time the click is attributed,
  the dialog is gone or hidden, or a dialog it owns (opened by the press) covers the point — or the dialog is still
  the window under the point but UI Automation finds something other than the button the hook saw (another control
  type, neither its name nor its id, or nothing: a closing box that plays a sound, Information / Warning / Error, stays
  a window there for a moment after its elements are gone) — the click's subject is
  that button (`Button` / `CheckBox` / `RadioButton`, `automationId` = the control
  id, the ref UI Automation gave it when it was seen, `topLevelRef` = the dialog) — or the dialog itself when the press
  was not on a button — and it carries no `uniqueness` / `target` (there is no live element to read them from). Not
  covered: dialogs of other classes (WPF, Office, TaskDialog), a dialog that was not the foreground window at the
  press, and dialogs of applications that are not recorded.
* `Truestep.Record.Schema.Verbs.input` and `Verbs.session` hold the input-family and session verb sets.

#### Keyboard facts

What the collector writes for key presses (`Input` payload `keys`):

| Key press | Verb | `keys` | `count` |
|---|---|---|---|
| characters (incl. Shift+letter, AltGr), Space, Backspace, arrows, Home / End / PageUp / PageDown | `key` | absent | keys in the burst (coalesced; a burst ends after 0.5 s without typing, after 1 s, or on another input) |
| Enter, Escape, Delete, Tab, PrintScreen (optionally with Shift: `"Shift+Tab"`) | `key` | `"Enter"` `"Escape"` `"Delete"` `"Tab"` `"PrintScreen"` | absent (one event each) |
| F1–F24, with or without modifiers | `shortcut` | `"F5"`, `"Shift+F12"` | absent |
| Ctrl / Alt / Win + key | `shortcut` | `"Ctrl+S"`, `"Alt+F4"`, `"Ctrl+Shift+Z"` | absent |
| Ctrl+C, Ctrl+Insert / Ctrl+X, Shift+Delete / Ctrl+V, Shift+Insert | `copy` / `cut` / `paste` | the combination | absent |

* `keys` is `Ctrl`, `Alt`, `Shift`, `Win` in this order, then the key's `System.Windows.Forms.Keys` member name
  (`S`, `D1`, `F5`, `NumPad3`, `OemPeriod`, `Enter`, `PageUp`, …). Where `Keys` has aliases for one code, the descriptive
  one is used (`Enter` not `Return`, `PageUp` not `Prior`, `OemSemicolon` not `Oem1`, …).
* A character key is named only inside a combination with Ctrl, Alt or Win (AltGr, which types characters, is
  typing). Plain typing never reveals which keys were pressed — only how many.
* Mouse: `click` / `double_click` (a second left press within the system double-click time and rectangle) /
  `right_click`; the middle button is not recorded.

#### Lineage fields

Fields that let a reader answer "where did this value come from?" ([lineage.md](lineage.md)). All optional; older
recordings have none of them.

| Field | On | Meaning |
|---|---|---|
| `clipSeq` | `Input` (copy / cut / paste), `Clipboard`, `ScreenCapture`, an `AiPrompt` attachment | The window station's clipboard sequence number (`GetClipboardSequenceNumber`, read without opening the clipboard). On a `clipboard_update`: the number of that content. On a `paste`: the number current when the paste key / command happened — **equal to a `clipboard_update`'s `clipSeq` = that content was pasted** (certain). On `copy` / `cut`: the number *before* the copy; the content it produced is the first `clipboard_update` with a larger `clipSeq` owned by the same process. On a capture or a pasted image: the bitmap's update. |
| `via` | `Input` | `"command"`: the paste / copy / cut was a command invoked through UI Automation (Paste / 貼り付け in a menu, the ribbon, a context menu or a button), not keys. |
| `aiTurn` | `Input` (copy / cut) | The `a…` ref of the AI chat turn whose answer the copy was made in. |
| `range` | `Input` (copy / cut / paste), `Clipboard` | `{book?, sheet?, address?}`: the Excel range copied (Excel's selection when the copy happened) or pasted into. |
| `history` | `Clipboard` | `true`: the content was put back from the clipboard history (Win+V), not copied; what it came from is not known unless an earlier update has the same `textHash`. |

A paste from the Office Clipboard pane or the Win+V history pastes content whose `clipboard_update` may be older or
missing; a paste whose `clipSeq` matches no update is "unknown" for lineage.

**AI chat turns** (`ai_prompt` / `ai_answer`, subject `AiTurn`, see *AiTurn subjects* above) come from the browser
probe and from the recorder's desktop AI-app observer (ChatGPT, Claude and Microsoft Copilot apps; `site` is then the
app's executable). The recorder sets `clipSeq` on a `clipboard_image` attachment: the clipboard number of the image
pasted into the prompt, which links it to its `clipboard_update` (and, through that, to a `screen_capture`).

**Screen captures** (`screen_capture`): `tool` is the capture tool's executable (`ScreenClippingHost.exe`,
`SnippingTool.exe`, `ShareX.exe`, `Greenshot.exe`, `Lightshot.exe`, `PowerToys.TextExtractor.exe`) or `"PrintScreen"`;
`mode` `region` / `window` / `fullscreen` / `unknown`; `rect` the region in screen pixels (rounded to 8); `captured`
the top-level windows under it at capture time (`{exe, windowRef?, title?, elementRef?}`, largest overlap first, at
most 3; an application that is not recorded is `{"exe": "(not recorded app)"}`); `clipSeq` the bitmap's clipboard
update; `imageWidth` / `imageHeight` from the bitmap header (never pixels).

Keyed hashes (`promptHash`, `conversationHash`, `nameHash`) are 32 lowercase hex characters without a prefix
(`AiHash` in `Truestep.Record.Browser`; docs/browser.md#ai-chats); they are not the `hmac:` value hashes.

### Element paths

`subject.path` of an **Element** subject locates the element inside its top-level window, FlaUI-XPath style:

```text
/Pane[@AutomationId='orderForm']/Group[@Name='Notes']/Edit[@Name='Customer''s note']
/Pane[2]/Button[@Name='Delete']
```

* The path is relative to the **top-level window** (or top-level dialog), which is **not** a step. An empty path is
  the window itself.
* **Web content paths are Document-relative.** In a web browser (`chrome.exe`, `msedge.exe`, …), an element of a page
  seen through UI Automation has a path relative to its page: the steps start below the page's `Document` — the
  outermost `Document` below the window that is under or is Chromium's render widget host window
  (`Chrome_RenderWidgetHostHWND`), or has Chromium's root web area id (`RootWebArea`) — not at the window, and do not
  include the browser's `Pane` / `Document` wrappers: the same form as the browser probe's paths
  (`/Group[@AutomationId='invoiceForm']/Button[@AutomationId='issue']`). The `Document` itself has the empty path. An
  iframe's `Document` (or an embedded viewer's) below it stays a step of the path. Browser UI (address bar, tab strip,
  menus), and anything whose page root is not recognised this way, stays window-relative. Such elements' `topLevelRef`
  is the tab (`t…`) when there is direct evidence of the tab the window shows (a click both sides reported, or the
  tab coming to the front while the window was in front; [browser.md](browser.md#one-element-identity)), else the
  window.
* Each step is the UIA ControlType name with at most one predicate, by preference: `[@AutomationId='…']`, else
  `[@Name='…']`, else the **1-based** index among siblings of the same ControlType (`[2]` = the second), else none.
  Empty AutomationId / Name count as absent.
* Inside a value, `'` is doubled (`''`).
* The string is the rendering of the element descriptor's `PathStep` list ([Element table](#element-table-durable-element-references)):
  `ElementPath.render : PathStep list -> string` and `ElementPath.tryParse : string -> PathStep list option`
  (`render (tryParse s) = s` for every well-formed `s`; a parsed step carries only the one predicate the string had).
  `ElementPath.renderStep` and `ElementPath.escape` are available for single steps.

### Replay facts

Facts that are only observable while the user is at the screen and that a tool replaying the recording needs
(requested by a downstream consumer). truestep-record records the facts; judging whether an action is
safe to replay is the consumer's job. All are optional and additive within 0.2.

| Field | On | Meaning |
|---|---|---|
| `uniqueness` | `Input` of `click` / `double_click` / `right_click` | `{automationId?, name?, path?, scope?}`: how many elements in the input's scope have the same control type and the same value of that locator (the subject's `automationId`, `name`, `path`). `1` = unique, `2` = **two or more** (counting stops at 2); never 0 (a locator whose own element was not found is left out). `scope`: `window` (the whole top-level window or dialog), `container` (the largest ancestor whose subtree was small enough to read; duplicates outside it are not seen), `page` (the browser probe, in the page), `skipped-large` (the element is inside a list, tree, grid or table: deliberately not counted, no counts). A locator the element does not have, or that was not counted, is absent; `uniqueness` is absent when nothing was counted. `path` counts the elements the path's steps match by their predicates (AutomationId, else Name) **ignoring sibling indexes** (only with scope `window` or `page`): it says whether the path is ambiguous without positions. Counts only: no name or value beyond what the subject already carries. |
| `target` | `Input` of clicks | `{enabled, offscreen?, readOnly?, patterns, enabledAt?}`: the target's state when it was clicked. Desktop: cached UI Automation properties `IsEnabled`, `IsOffscreen` (absent when the provider did not report it), `Value.IsReadOnly` (value elements), and the `Is…PatternAvailable` properties as names: `Invoke` `Value` `Toggle` `SelectionItem` `ExpandCollapse` `ScrollItem` (patterns are never acquired). Web pages: `disabled` / `aria-disabled` (also a disabled fieldset), hidden or outside the viewport, `readonly` / `aria-readonly`, and the patterns Chromium exposes for the role. `enabledAt` = the time of the latest `enabled_change` from disabled to enabled of the same element (under any of its refs) earlier in the recording (desktop windows with UI Automation subscriptions: WPF, XAML; not Chromium, not Win32 / WinForms). Whether the application reacted through Invoke is already in the recording: a `click` followed by an `invoke` with `causeConfidence` `sameElement`. |
| `icon` | `Dialog` | `Error` \| `Warning` \| `Question` \| `Information`: a standard dialog's (`#32770`, MessageBox) icon, from its icon static control (`STM_GETICON`, else `STM_GETIMAGE`; queries) compared with the system's shared icons — by handle, else by picture: a message box can show its own copy of a system icon, so the icon is drawn at its own size (from its bitmaps) into a bitmap of the recorder and compared pixel by pixel with the system icons loaded at that size from every place Windows keeps them — the shell's stock icons (`SHGetStockIconInfo`, what message boxes show on current Windows), `LoadIconWithScaleDown`, the user32 OEM and shared icons — and drawn the same way (per icon the nearest of its pictures; the nearest icon, when it is close and clearly nearer than the next — between Information and Question, which differ only in the glyph, by a wider margin); absent when it cannot be told (TaskDialog, WPF / Office dialogs, custom icons, too close to call). JS dialogs have none. With the environment variable `TRUESTEP_RECORD_DIAG_ICONS=1` the recorder writes each icon's size and distances (per icon, and per picture source in brackets) to its diagnostics log (never into events), to check the thresholds on a machine. |
| `defaultButton` | `Dialog` | The name of the button Enter presses: `#32770` dialogs through `DM_GETDEFID` (a query that changes nothing) → the control's text, mnemonic `&` removed; a message box (it has the icon static — a `Static` control with `SS_ICON` — or an OK / Cancel control and no input control: edit, rich edit, list, combo, tree, date / time picker, up-down, IP address; never with a child dialog, a property sheet's page) whose `DM_GETDEFID` answered without naming a control (an OK-only box: its OK button is IDCANCEL) and that has a single button → that button; not when the query timed out, the dialog's items were cut at 30, or a button has no name. A UI label (redacted like `buttons`). Absent when unknown. |
| `env` | `Recording` of `recording_state` `Started` | `{os, dpi?, screens[], uiLanguage?}`: the OS version string (`Microsoft Windows 10.0.26100`), the system DPI, each screen's size in pixels (`{width, height}`, rounded to 8), the UI language (`ja-JP`). No user, machine, domain or path names. |
| `app_seen` | event, before an application's first event | Payload `AppSeen`: `exe`, `fileVersion?`, `productVersion?` (from the executable's version resource, read off the pipeline's thread when the application's first event arrives; written without them when they are not there in time), `bitness?` (32 / 64), `tech?`. Once per executable name per recording; only for applications whose events are recorded; never a path (a version string that looks like a path is dropped). `actor` `system`; never a `causedBy`. Exports leave it out with the other recorder bookkeeping unless asked. |
| `busy_start` / `busy_end` | event (subject: the foreground window) | The foreground application showed the wait cursor (`cursor: "wait"`) or the app-starting cursor (`"appstarting"`) for at least 300 ms. `busy_start` is dated at the first busy observation, `busy_end` at the first observation that is not busy (or when another window comes to the front), with `durationMs`. The cursor is polled every 100 ms (`GetCursorInfo`; no message to any application) and must be over a window of the foreground application. Not recorded for browsers (pages set the wait cursor themselves), nor Explorer's app-starting cursor (it shows it while starting other programs); off when the responsiveness ping is off. `actor` `app`; `busy_start` keeps the `causedBy` of the input that made the application busy, `busy_end` never has one. `app_responsiveness` is unchanged. |

Desktop counting never searches a whole window. After the click's element is identified, a worker of its own walks
around it: it climbs the element's ancestors and reads each ancestor's children (children-only queries, control view,
one per element read) until 120 elements were read (40 in applications with heavy providers: Word, PowerPoint,
Outlook, Visual Studio). The children of lists, trees, grids and tables are never queried (one such query can return
thousands of items): an element inside one gets `uniqueness: {"scope": "skipped-large"}`, and a walk that meets one
beside the element stops below it. The **scope** is the highest ancestor whose subtree was read completely — `window` when that is
the top-level window or dialog, else `container` (a duplicate outside the container is not seen); the counts are made
in memory over it, and `path` only with scope `window`. No scope at all (the parent's subtree is already too big): no
`uniqueness`. The walk has 150 ms; on a timeout the click carries no `uniqueness`, its `partialReason` is
`uniqueness_timeout`, and that application is not counted again for a minute; while an abandoned walk is still stuck in
a provider, clicks are not counted (threads never pile up). Slow applications (responsiveness ping) are not counted.
The name is counted only when it is the name the record keeps (one the label redaction would change is not counted).
**Browsers are never counted on the desktop** (neither web content nor browser UI): the browser probe counts web
content in the page (scope `page`, with the same rules as its element descriptions; at most 2000 elements of the
clicked role and 20 ms for the whole scan, else left out; the name count only for a label name the record keeps); a
click fused from both keeps the page's facts. Keys and shortcuts carry no `uniqueness` / `target` yet (their element
comes from the focus history, without a live element to count from).

### Causality and actor

* **`causedBy`** always points at an **input-family** event (`click` `double_click` `right_click` `key` `shortcut`
  `paste` `copy` `cut`), never at an effect. All effects of one input point at that input — a **star**, not a chain:
  click #41 → `invoke` #42 (`causedBy` 41), validation error #43 (`causedBy` 41); click #46 → `invoke` #47, dialog #48
  (both `causedBy` 46).
* It is a **heuristic**: the latest input within 2 s, in the same process or where either process is unknown (see
  [architecture.md](architecture.md)). Unrelated events that happen to fall in the window are attributed too.
  The recorder's own facts and bookkeeping (`app_seen`, `recording_state`, `source_health`, `values_on`, `values_off`,
  `mark`) and `busy_end` never get a `causedBy` (`Truestep.Record.Schema.Verbs.uncaused`).
* **`causeConfidence`**, strongest first: `sameElement` (the effect is about the element the input was on, e.g. the
  `invoke` of the clicked button — also when the effect is on an ancestor of the clicked element that the collector
  looked at, e.g. the Button around a clicked Text), `sameProcess` (same process), `timeWindowOnly` (only the time matched; the process
  of the input or of the effect is unknown).
* **`actor`** is derived by `Truestep.Record.Schema.Actor.derive` (one pure function, used by the collector), in this order:
  1. input-family events, `mark` (a bookmark the user placed), `ai_prompt` and `screen_capture` → `user`;
     `busy_start` / `busy_end` of an application → `app`;
  2. effects with `causeConfidence` `sameElement` / `sameProcess` → `user`;
  3. session verbs, `recording_state`, `source_health`, `app_seen`, and Session / Recording / Source / File subjects → `system`;
  4. any other event of an application process → `app`;
  5. otherwise absent (unknown).

  A value change without a recorded input (input capture off, or the input was outside the window) is therefore `app`.

### Examples

An Excel cell change, value hashed (Masked with hash):

```json
{
  "schemaVersion": "0.2",
  "seq": 5,
  "t": "2026-12-01T09:00:04.21+09:00",
  "session": "rec-20261201-090000-7f3a",
  "source": [
    "Com"
  ],
  "app": {
    "pid": 4120,
    "exe": "EXCEL.EXE",
    "title": "invoice-2026-12.xlsx - Excel",
    "tech": "Office"
  },
  "subject": {
    "kind": "Range",
    "name": "$B$3"
  },
  "verb": "sheet_change",
  "actor": "app",
  "after": {
    "kind": "Masked",
    "valueType": "string",
    "len": 12,
    "hash": "hmac:5f1c09a2b7e4d3c1"
  },
  "payload": {
    "kind": "Excel",
    "book": "invoice-2026-12.xlsx",
    "sheet": "Invoice",
    "address": "$B$3",
    "cells": 1,
    "areas": 1,
    "hasFormula": false
  }
}
```

A dialog caused by a click (`causedBy` = the click's `seq`), reported by WinEvents and filled in by UI Automation:

```json
{
  "schemaVersion": "0.2",
  "seq": 16,
  "t": "2026-12-01T09:00:15.62+09:00",
  "session": "rec-20261201-090000-7f3a",
  "source": [
    "WinEvent",
    "Uia"
  ],
  "app": {
    "pid": 3172,
    "exe": "SampleOrderApp.exe",
    "title": "Order entry - SampleOrderApp",
    "tech": "Wpf"
  },
  "subject": {
    "kind": "Dialog",
    "ref": "d1",
    "name": "Confirm",
    "className": "#32770"
  },
  "verb": "dialog_open",
  "actor": "user",
  "causedBy": 15,
  "causeConfidence": "sameProcess",
  "payload": {
    "kind": "Dialog",
    "title": "Confirm",
    "className": "#32770",
    "buttons": [
      "Yes",
      "No"
    ],
    "text": [
      "Save this order?"
    ],
    "owner": {
      "pid": 3172,
      "exe": "SampleOrderApp.exe",
      "title": "Order entry - SampleOrderApp"
    },
    "modal": true
  }
}
```

A WPF validation error after a click on Submit, on an element with a path:

```json
{
  "schemaVersion": "0.2",
  "seq": 43,
  "t": "2026-12-01T09:20:15.1+09:00",
  "session": "rec-20261201-090000-7f3a",
  "source": [
    "Uia"
  ],
  "app": {
    "pid": 3172,
    "exe": "SampleOrderApp.exe",
    "title": "Order entry - SampleOrderApp",
    "tech": "Wpf"
  },
  "subject": {
    "kind": "Element",
    "ref": "e13",
    "topLevelRef": "w7",
    "controlType": "Edit",
    "automationId": "txtAmount",
    "className": "TextBox",
    "path": "/Pane[@AutomationId='orderForm']/Edit[@AutomationId='txtAmount']"
  },
  "verb": "itemstatus_change",
  "actor": "user",
  "before": "Empty",
  "after": {
    "kind": "Text",
    "text": "Amount must be greater than 0"
  },
  "causedBy": 41,
  "causeConfidence": "sameProcess",
  "payload": {
    "kind": "Element",
    "property": "ItemStatus",
    "frameworkId": "WPF"
  }
}
```

More: [samples/events-sample.jsonl](../samples/events-sample.jsonl).

## Element table (durable element references)

`subject.ref` (`e12`) is only meaningful inside one recording. To refer to an element *across* recordings — to find it
again later, or to generate something that acts on it — use the element table, `elements.json`:

```json
{
  "schemaVersion": "0.2",
  "recordingId": "rec-20261201-090000-7f3a",
  "elements": [
    {
      "ref": "e31",
      "durableRef": "rec-20261201-090000-7f3a:e31",
      "descriptor": {
        "name": "Delete",
        "controlType": "Button",
        "className": "WindowsForms10.BUTTON.app.0.1a2b3c_r6_ad1",
        "frameworkId": "WinForm",
        "path": [
          { "controlType": "Pane", "className": "WindowsForms10.Window.8.app.0.1a2b3c_r6_ad1", "index": 2 },
          { "controlType": "Button", "name": "Delete" }
        ],
        "topLevel": { "exe": "StockLookup.exe", "className": "WindowsForms10.Window.8.app.0.1a2b3c_r6_ad1", "title": "Stock lookup" }
      },
      "firstSeq": 46,
      "lastSeq": 47
    }
  ]
}
```

An entry may also have **`aliases`** (`["e12"]`): other refs of the same element. A web element is seen by UI
Automation (Chromium's accessibility tree) and by the browser probe (the DOM); once the collector knows they are the
same element ([browser.md](browser.md#one-element-identity)), the DOM ref is canonical: events of either side carry it
from then on, and its entry lists the UI Automation ref as an alias. Events written before the match was known may
still carry the alias; `ElementTable.tryFindCanonical` finds the canonical entry by either ref.

* **`durableRef`** = `"<recordingId>:<ref>"` is the provenance: which observation this element came from. It is globally
  unique (recording ids contain no `:`; split at the last `:`).
* **`descriptor`** is how to find the element again. Match in this order of strength: `automationId` (+ `controlType`),
  then `name` + `controlType`, then `className`, then `path`. Every field except `topLevel.exe` may be missing —
  legacy applications often have neither an automation id nor a name.
* **`path`** is the list of steps **below** the top-level window (control view; the window itself is `topLevel`, not a
  step). `index` is **1-based** among siblings of the same `controlType`, the same base as `[n]` in the string form,
  and appears only when needed to disambiguate. `ElementPath.render descriptor.path` gives the event's
  `subject.path` (above: `/Pane[2]/Button[@Name='Delete']`); `className` of a step is kept in the table but is not
  part of the string form.
* `topLevel` identifies the application window (`exe` file name, window class, title at first sight).
* Within one recording, the collector keeps a ref stable per element (UIA runtime id first, then
  `(controlType, automationId, name, parent, sibling index)`).

The collector saves the element table every minute and at the end of a recording. It lists only refs that appear in
the recording's events (events of applications you did not allow never reach it); names and titles are redacted and capped
like event labels. The collector computes paths without sibling enumeration; only when it counts a clicked element's
`uniqueness` ([Replay facts](#replay-facts)) does it enumerate the same-type siblings of the path's predicate-less
steps, and then fills their `index` (1-based, only where there are two or more), in the table and in later events'
`subject.path`.

## Observation snapshot

`Snapshot.ofEvents` folds events into the current state (`$defs/snapshot` in the JSON Schema): `recording` state,
`foreground` and `focus` (`{app?, subject, seq}`), open `dialogs` (`{ref, title?, className?, buttons, text, owner?,
modal?, openedSeq, causedBy?}`; removed on `dialog_close` / `window_destroy`; `owner` falls back to the event's app),
`values` (`{ref, value, seq}`: the last value change per element, `value` a `ValueRepr`) and `processes` with their
last responsiveness. The fold is pure and deterministic: the same events always give the same snapshot.

## Versioning

`schemaVersion` is `"MAJOR.MINOR"`, written into every event and into `elements.json`.

* **MINOR** changes are additive: new optional fields, new verbs, new enum values, new payload cases.
* **MAJOR** changes may rename, remove or re-type anything.
* `SchemaVersion.isReadable v` is true when `v` has the same major as the reader. Readers skip (and report) lines of
  another major version; the MCP server does this.
* The JSON Schema's `$id` carries the version (`urn:truestep:record:schema:event:0.2`) and describes exactly that version
  (`additionalProperties: false`), so it is suitable for validating what *this* version writes.

### Changes in 0.2 (breaking, allowed before 1.0)

* Input facts: the `input` verb with `payload.input` (`InputKind`) is replaced by one verb per kind (`click`,
  `double_click`, `right_click`, `key`, `shortcut`, `paste`, `copy`, `cut`); `Input` payload keeps only `keys`.
* Session: `session_change` with `payload.change` (`SessionChange`) is replaced by one verb per change
  (`session_lock` … `power_resume`); `Session` payload keeps only `sessionId`.
* Element verbs: `state_change` is replaced by the specific `toggle_change`, `expand_change`, `enabled_change`; new
  `invoke`, `itemstatus_change`, `text_change`.
* Dialog payload: `{title?, className?, buttons, text, owner?, modal?}` (was `buttons, texts, modal?, ownerExe?`).
* New subject field `topLevelRef` (the `w…` / `d…` the subject lives in).
* New event fields `actor` and `causeConfidence`; `causedBy` now always points at an input-family event (star shape:
  an effect of an `invoke` points at the click that caused the invoke).
* `subject.path` of Element subjects is an element path; the element table's `PathStep.index` is now 1-based and
  `path` no longer includes the top-level window.
* Snapshot: open dialogs carry `text`, `owner` (was `ownerExe`) and `modal`; new `values`.
* Unchanged: `ValueRepr` and every other shape.

* Additive within the 0.2 draft: verbs `values_on` / `values_off` (with the `Recording` payload; verbs are an open
  set) mark the user's time-boxed value recording; the `Recording` payload has a new optional field `since` (the
  window's start, on `values_off`).
* Additive within the 0.2 draft (no shape change): the browser probe's verbs `navigate`, `tab_activate`, `submit`,
  `alert_show` and the `t…` ref prefix for browser tabs; the `Browser` source was already in the enumeration.

* Additive within the 0.2 draft: AI chats — `SubjectKind` `AiTurn` with the `a…` ref prefix and the optional subject
  fields `conversationHash` / `turnIndex`; verbs `ai_prompt` / `ai_answer` with the payloads `AiPrompt` / `AiAnswer`;
  the optional `Input` field `aiTurn`.

* Additive within the 0.2 draft: `HealthState` `Disabled` — a source turned off by the user's settings (no folder for
  file events, Excel not allowed, the responsiveness ping disabled). Unlike `Unavailable` (the source cannot see), it
  is not a problem.

* Additive within the 0.2 draft (lineage, [lineage.md](lineage.md)): the verb `screen_capture` with the payload
  `ScreenCapture`; optional fields `clipSeq`, `via`, `range` on `Input` and `clipSeq`, `history`, `range` on
  `Clipboard` ([Lineage fields](#lineage-fields)). `ai_prompt` and `screen_capture` are `Verbs.userActs`: their `actor` is always
  `user` (rule 1 of `Actor.derive`), while they can still carry a `causedBy` (the Enter / click that sent the prompt).
  For F# consumers the `Input` and `Clipboard` cases gained fields (match them by name: `Payload.Input(keys = k)`; field order of `Input`: `keys`, `aiTurn`, `clipSeq`, `via`, `range`).

* Additive within the 0.2 draft (replay facts, [Replay facts](#replay-facts)): optional `uniqueness` and `target` on
  the `Input` payload, `icon` and `defaultButton` on `Dialog`, `env` on `Recording`; new verbs `app_seen` (payload
  `AppSeen`) and `busy_start` / `busy_end` (payload `Busy`); the element table's optional `aliases` and the convention
  that web content paths are Document-relative ([Element paths](#element-paths)) with the tab as `topLevelRef`.
  `Verbs.appStates` (busy) are `app`, `Verbs.recorderFacts` (`app_seen`) are `system`, and `Verbs.uncaused` (`app_seen`,
  `busy_end`) never get a `causedBy`. Exports and context packs name an aliased element by its canonical ref
  (`ElementTable.canonicalize`); the timeline shows refs as written. For F#
  consumers the `Input`, `Dialog` and `Recording` cases gained fields at the end (match them by name) and
  `ElementEntry` gained `aliases`.

### Stability promises

* **Before 1.0 (now):** the 0.x line is pre-alpha. A 0.MINOR bump *may* still change shapes; every such change is
  listed in the release notes and the JSON Schema is updated in the same commit. The JSON conventions above,
  `durableRef` syntax and the descriptor matching order are intended to stay.
* **From 1.0:** within a major version, a reader built for `1.n` reads every `1.m` file. Readers must ignore fields they
  do not know and treat unknown verbs as opaque; unknown payload `kind`s and enum values must be tolerated by readers
  that do not deserialize them into closed types.
* The text format ([text-format.md](text-format.md)) is a separate, looser contract: it is meant for language models and
  may change between minor versions (changes are visible in the golden files).

## Depending on `Truestep.Record.Schema`

Other tools (for example a program that turns recordings into automation definitions) can reference the
`Truestep.Record.Schema` assembly instead of re-declaring the shapes:

```fsharp
open Truestep.Record.Schema
let events = System.IO.File.ReadLines path |> Json.parseJsonl          // Event list
let table  = Json.deserialize<ElementTable> (System.IO.File.ReadAllText elementsPath)
for e in events do
    match e.verb, e.subject.ref |> Option.bind (fun r -> ElementTable.tryFind r table) with
    | "click", Some el -> printfn "click %s at %s" (DurableRef.value el.durableRef) (ElementPath.render (defaultArg el.descriptor.path []))
    | _ -> ()
```

* All unions carry `[<RequireQualifiedAccess>]` (`Payload.Dialog`, `SubjectKind.Dialog`, `Source.Uia`), so adding a case
  in a minor version does not change name resolution in consumer code — but F# `match` warnings will point at new
  cases, which is intended.
* Check `SchemaVersion.isReadable e.schemaVersion` (or the recording's first line) before relying on a file.
* The assembly is pure F# on `net10.0` with one dependency (FSharp.SystemTextJson); it does not reference any Windows
  or collector code. Non-F# callers: `ActorModule.Derive(verb, subjectKind, hasApp, causeConfidence)` takes and
  returns JSON names.

## Open questions

0.2 is a draft. Points that were interpreted, or deliberately left out, for discussion with downstream consumers:

1. **`effectKind`** (`error` | `success` | `neutral`, or a verb convention) to mark validation / error effects such as
   `itemstatus_change` from a WPF validation error as negative signals. Not implemented; target 0.3.
2. **Fusion rule for consumers:** an `invoke` with `causedBy` = a click's `seq` and `causeConfidence` = `sameElement`
   is the same press, not a second action (documented above; consumers should not count it twice).
3. **Element paths vs. the element table:** `subject.path` is defined as the rendering of the descriptor's
   `PathStep` list. To make both agree, `PathStep.index` was switched from 0-based to 1-based, and the descriptor
   `path` no longer starts with the top-level window step. `className` of a step has no place in the string form, and
   a step keeps only one predicate in the string (AutomationId > Name > index), so `tryParse (render steps)` can be
   less specific than `steps`.
4. **`actor` edge cases:** `mark` is `user` (the user placed it) although its subject is the recording; a value change
   without a recorded input is `app` (we cannot tell typing from programmatic changes without the input); an effect
   with only `timeWindowOnly` confidence is not attributed to the user (it is `app` with an application process, else
   `system` / unknown). Whether `recording_state` changes the user triggered (`truestep-record pause`) should be `user` is open.
5. **Causality window:** app-less events (e.g. `clipboard_update`, `recording_state`) within 2 s of an input get
   `causedBy` with `timeWindowOnly`; the collector does not exclude system verbs from attribution yet.
6. **Explicit "not read" vs. absent:** `before`/`after` = `"NotRead"` says "a value exists but was not read"; absent
   `before`/`after` says "this event carries no value". Consumers should treat both as "no value information".
7. **Snapshot `values`:** the snapshot had no value fields in 0.1; `values` (last `ValueRepr` per element, from
   `value_change`) was added so that the snapshot speaks the same value vocabulary as events.
8. **Browser pages:** a tab is written as a `Window` subject with a `t…` ref, the page title as `subject.name` /
   `app.title` and the reduced URL as `subject.url`; DOM elements have `topLevelRef` = the tab. A dedicated
   `SubjectKind` `Page` (or a `subject.page` object `{origin, pathTemplate, title}`) would make this explicit; not
   added, pending agreement with downstream consumers.
