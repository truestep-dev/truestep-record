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
