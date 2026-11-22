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

### Context pack and value window

- "Ask an AI" context pack (`wintrail context`, tray, MCP `context`): goal, what is in front, recent steps, related
  data, blind spots, each line marked observed / inferred and citing event numbers.
- Time-boxed value recording (`wintrail values --for <min>`, tray): typed values as text for a limited time only.

### Browser extension (Chrome / Edge)

- Manifest V3 extension, native-messaging host (`wintrail-browser-host`) and `wintrail browser install`: page facts
  of allowed web sites (reduced URLs, clicks on named controls, submits, validation errors, alerts, JS dialogs).
- AI chats (ChatGPT, Claude, Gemini, Copilot web): prompt sent (kind, keyed hash, attachments), answer written, copy
  from an answer — the prompt text only inside the value window.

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
