# Changelog

All notable changes to wintrail are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/),
and versions will follow [Semantic Versioning](https://semver.org/) once a first release is tagged. Before 1.0 any
release may contain breaking changes (see [docs/event-schema.md](docs/event-schema.md#versioning) for the schema).

## [Unreleased]

First public version (pre-alpha). Event schema **0.2 (draft)**.

### Recorder

- `wintrail record`: records allowed applications as semantic events — WinEvents, UI Automation, MSAA, input facts
  (clicks, keys and shortcuts as facts, never typed text), clipboard, files in listed folders, session lock / unlock,
  application responsiveness, Excel COM (cell and sheet changes, saves).
- Fusion of duplicate observations, causality (`causedBy` with a confidence), privacy filter (allowlist, masked values
  with keyed hashes, redaction of numbers / e-mail addresses / paths), pause / resume, purge.
- Local store: SQLite with encrypted rows (DPAPI-protected data key, AES-GCM), retention by age and size, migration of
  older JSONL recordings.
- Element table: durable element references (paths, aliases) across a recording; one element identity for web content
  seen by both UI Automation and the browser extension.
- Replay facts on inputs and dialogs: locator uniqueness, target state (enabled, off-screen, read-only, patterns),
  dialog icon and default button, environment (OS, DPI, screens, UI language), `app_seen` (application version),
  `busy_start` / `busy_end`.

### Tray app

- `wintrail-tray`: notification-area app that records in the background, with a first-run consent dialog, pause,
  marks, settings, start at sign-in, export, delete all data; Japanese and English UI.
- Menu commands run after the click has returned, so a UI Automation Invoke of a menu item (screen readers,
  automation tools) returns at once instead of waiting for the dialog it opens (a posted command runs only if its item
  is still enabled; pause and stopping the value window still act inside the click); the recorder never looks into
  the tray's own windows or records its clipboard copies, even with every application allowed. The tray's dialogs fit the
  screen's working area (their buttons stay above the taskbar at 640×480).

### Context pack and value window

- "Ask an AI" context pack (`wintrail context`, tray, MCP `context`): goal, what is in front, recent steps, related
  data, blind spots, each line marked observed / inferred and citing event numbers.
- A requested foreground capture is never dropped by the size budget: it is shortened (the outer levels first, at
  least 15 elements, with a note saying how many were left out) before items of its own or heavier sections go; a
  window of wintrail itself is never read (`own-window`).
- Time-boxed value recording (`wintrail values --for <min>`, tray): typed values as text for a limited time only.

### Browser extension (Chrome / Edge)

- Manifest V3 extension, native-messaging host (`wintrail-browser-host`) and `wintrail browser install`: page facts
  of allowed web sites (reduced URLs, clicks on named controls, submits, validation errors, alerts, JS dialogs).
- AI chats (ChatGPT, Claude, Gemini, Copilot web): prompt sent (kind, keyed hash, attachments), answer written, copy
  from an answer — the prompt text only inside the value window.

### Fixed (Edge 158 on a Windows test machine)

- Privacy: URLs inside recorded labels (UI Automation names, window titles, element-path steps, the element table,
  page titles and element names from the extension) are reduced conservatively: queries (`?k=v`, `#k=v`, `&k=v`,
  percent-encoded too) in URL-like text are dropped up to a delimiter whatever the host, recognised URLs (`scheme://`,
  `//host`, localhost, IPs, ASCII hosts with a common top-level domain) get their path templated, credentials are
  dropped (also `user:pass@` before unrecognised and non-ASCII hosts, wherever it starts, never across a path
  separator, not times or versions such as `Meeting:10:30@RoomA`), a `:` counts as URL-like only for schemes and ports, query
  keys must be ASCII, and a dropped query makes later parameters in the label go too. A label is cut to 512
  characters and scanned until it no longer changes (idempotent); it never throws (a page URL whose host .NET cannot
  convert no longer throws either). Shared vectors and a generated 2,000-label corpus keep the extension and the
  recorder identical. Edge's address-bar dropdown had recorded history entries with full query strings
  (`…/orders?token=…`); its rows and everything inside them are now recorded without names.
- Web element paths seen through UI Automation are rebased onto the page in Edge 158 as well: the page's `Document`
  is also recognised by Chromium's root web area id below the browser's view panes, or as the render widget host
  window itself, so clicks and value changes of one field get one page-relative path.
- Browser windows of a browser with several profiles (`"… - Profile 1 - Microsoft Edge"`) are mapped to their tab;
  a profile is learned from a fused click, an exact title match wins over a profile reading, and a window keeps the
  profile segment it was linked with.
- The title of an AI chat tab is replaced by the site's name in the browser's desktop names outside the value window
  (tab strip, the browser's root pane in element paths, other windows' titles, the element table), not only in its
  window title — as a whole name, before the browser's suffix or before tab-strip states (" - Audio playing") only;
  any one segment before " - Microsoft Edge" is read as a profile when replacing (custom profiles included), while
  recognising the AI tab's window needs a profile Chromium names itself or one learned from a fused click; long
  titles compare by their first 200 characters. A window title that merely starts with an
  AI tab's title is no longer taken for that tab.

### Lineage

- `wintrail lineage` and MCP `lineage`: where a value came from — paste, copy, clipboard sequence numbers, AI answer
  and prompt (browser and desktop AI apps), screen captures and OCR tools — each step certain / inferred / unknown.

### Reports and exports

- Observation quality report (`wintrail report quality`, MCP `quality`, tray notice): steps observed too thinly to
  reuse.
- Exports: JSONL (as stored, plus `elements.json`), OCEL 2.0 and IEEE 1849 XES for process mining.

### MCP server

- `wintrail-mcp` (stdio, read-only): `recordings`, `events`, `snapshot`, `digest`, `wait_for`, `context`, `lineage`,
  `quality`; optional Claude Code channel notifications (`--channels`).

### Packaging

- `dotnet publish` no longer leaves the libraries' XML documentation (`Wintrail.*.xml`) next to the executables; the
  release workflow fails if any is there.

### Fixed (pre-release check on a real machine)

- Message boxes: the icon is recognised also when the box shows its own copy of a system icon (compared by picture
  at its own size; no icon when Information and Question are too close to call); an OK-only message box reports its
  single button as `defaultButton`.
- A click on a standard (`#32770`) dialog's button — a message box's OK / Yes — is attributed to that button also
  when the dialog has closed (or a dialog it opened covers the point) by the time the click is looked up; it was
  recorded on the control underneath. Other dialog kinds (WPF, Office, TaskDialog) are not covered.
- Value window: a typed value is written as text only once it is settled (no further change of the field within
  1.5 s; also a name that is an edit's content); the states in between — prefixes the value rule cannot recognise, e.g. the first
  digits of a My Number — are written as not read. Events, causes and lineage are unchanged. The last value typed
  within 1.5 s before the window's end, a lock, a pause or the stop may be unrecorded. An e-mail address begun is
  masked too. A part of a number at a pause of more than 1.5 s is still kept (see docs/privacy.md).
- XES: events within a trace are in time order (late Excel COM events broke the order).
- `source_health` and the other recorder bookkeeping never get a `causedBy`; the quality report ignores such causes.
- Context pack: the keyboard focus under *Current situation* is shown only when it is in the foreground window.
- `wintrail --version` / `-V` (also after a command).
