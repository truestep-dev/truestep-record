# truestep-record

**truestep-record records your own Windows work as a trail of semantic events — and lets Claude read it through MCP.**

You start a recording period (for example one working week), work as usual, and stop it. truestep-record writes down
*what happened* — "the Save button was clicked", "a *Confirm* dialog with Yes/No opened", "cell B3 of sheet
*Invoice* changed", "the clipboard got text from Excel", "the screen was locked" — not what the
screen looked like and not what you typed. An MCP server then gives Claude a compact, quotable timeline of those
events so it can help you understand where your time goes.

*[日本語の README はこちら](README.ja.md)*

truestep-record is part of the Truestep brand.

> **Status: pre-alpha.** The schema, the text format and the MCP server work. All collector sources (Excel COM,
> WinEvents, UI Automation, MSAA, input facts, clipboard, files, session, responsiveness ping) are implemented; the
> desktop sources have been exercised on Windows Server 2022 and still need verification on Windows 11
> desktops. The event schema is **0.2 (draft)**. Expect breaking changes; see [CHANGELOG.md](CHANGELOG.md).

## Privacy promises

| Promise | How |
|---|---|
| **No screenshots** | truestep-record has no screen-capture code. It records events from accessibility and application APIs. |
| **No keystroke contents** | Input is recorded as a *fact* ("key", "click", "paste", or a shortcut such as Ctrl+S), never as typed text. |
| **Values are not read by default** | Field and cell values are `NotRead` unless you enable value reading; read values are masked (type, length, keyed hash) unless you allowlist the application. Password fields are always masked. |
| **Values and documents as text only when you ask** | Typed values and document contents are recorded as text only during a value-recording period you start yourself (`truestep-record values --for 15`, tray: *Record typed values*; kept 7 days by default) or in applications you allowlisted for values (`--allow-values`, tray settings). Then only settled values, with card / My Number-like numbers and e-mail addresses masked. |
| **Allowlist** | Nothing is recorded from an application until you allow it (`--allow EXCEL.EXE,...`). File events only for folders you list. Password managers are always excluded. |
| **Pause** | `truestep-record pause` (or the tray menu) stops recording until `truestep-record resume`: nothing from the moment of the pause on is written (the recorder notices the flag within a second and discards what it still holds from that moment; sources stop reading the clipboard, values and UI details). |
| **Purge** | `truestep-record purge --yes` deletes every recording *and* the hash key, so old hashes cannot be linked to new data. |
| **Local only** | Recordings stay in `%LOCALAPPDATA%\truestep-record`. truestep-record never sends data anywhere. Claude sees only what you ask for through MCP. |

Details: [docs/privacy.md](docs/privacy.md).

## What a recording looks like

```text
+11.300 #11  focus   e12 Edit #txtCustomer (SampleOrderApp.exe)
+12.010 #12  paste   e12 Edit #txtCustomer Ctrl+V (SampleOrderApp.exe)
+12.090 #13  ~       e12 Edit #txtCustomer <empty> → <string len=12 h:5f1c> (SampleOrderApp.exe)  causedBy=#12
+15.480 #15  click   e6 Button "Save" #btnSave (SampleOrderApp.exe)
+15.620 #16  dialog+ d1 "Confirm" ["Yes", "No"] "Save this order?" [modal] (SampleOrderApp.exe)  causedBy=#15
+17.010 #19  file~   "orders.db" "~\\AppData\\Local\\SampleOrderApp\\orders.db" (1.2MB) (SampleOrderApp.exe)  causedBy=#17
```

The same events are stored in a local, encrypted SQLite store and exported as JSON Lines (or OCEL 2.0 / XES) ([docs/event-schema.md](docs/event-schema.md),
[schema/truestep-record-event.schema.json](schema/truestep-record-event.schema.json)); the text view is described in
[docs/text-format.md](docs/text-format.md). A synthetic sample recording is in [samples/](samples/).

Each recording also keeps an **element table** — durable references to the elements that were used (paths, automation
ids, aliases; one identity for a web element seen both by UI Automation and by the browser extension) — and **replay
facts** that are only observable at the screen: whether a clicked locator was unique, the target's state (enabled,
off-screen, read-only, patterns), a dialog's icon and default button, the environment (OS, DPI, screens, UI language),
application versions and busy cursors ([docs/event-schema.md](docs/event-schema.md#replay-facts)). truestep-record records
these facts; tools that replay or automate decide what to do with them.

## Build

Requires the .NET SDK 10.0.115 or later (`global.json` rolls forward to later feature bands). Everything builds and
tests on Linux, macOS and Windows; recording itself runs on Windows only.

```sh
dotnet build
dotnet test          # Windows-only tests are skipped elsewhere
```

The browser extension needs Node.js 23.6 or later: `cd browser-extension && npm ci && npm run typecheck && npm test &&
npm run build`. CI ([.github/workflows/ci.yml](.github/workflows/ci.yml)) runs both on Linux and Windows.

### Publish (Windows, one folder)

```sh
# single-file executables; the SQLite native library is bundled inside (IncludeNativeLibrariesForSelfExtract is set
# in the projects). Add --self-contained true to run without an installed .NET runtime.
dotnet publish src/Truestep.Record.Cli         -c Release -r win-x64 -p:PublishSingleFile=true -o C:\tools\truestep-record
dotnet publish src/Truestep.Record.Mcp         -c Release -r win-x64 -p:PublishSingleFile=true -o C:\tools\truestep-record
dotnet publish src/Truestep.Record.Tray        -c Release -r win-x64 -p:PublishSingleFile=true -o C:\tools\truestep-record
dotnet publish src/Truestep.Record.BrowserHost -c Release -r win-x64 -p:PublishSingleFile=true -o C:\tools\truestep-record
```

## Command line (sketch)

```text
truestep-record record --allow EXCEL.EXE,SampleOrderApp.exe [--folder %USERPROFILE%\Documents] [--read-values]
truestep-record status                       # recordings, size, paused or not
truestep-record pause | resume
truestep-record view [<recording>] [--since <seq>] [--budget <tokens>] [--ascii]
truestep-record export [<recording>] --out events.jsonl [--elements elements.json]
truestep-record export [<recording>] --format ocel --out log.json   # OCEL 2.0 / --format xes: process mining (docs/export.md)
truestep-record purge [<recording>] --yes
truestep-record prune [--retain-days 30] [--max-size-mb 1024]   # record applies these at start and daily
truestep-record migrate                      # import recordings of older versions (events.jsonl) into the store
truestep-record mcp [--channels]             # MCP server on stdio
truestep-record context --goal "fix this error" --template error [--minutes 15] [--copy] [--capture-foreground]
truestep-record report quality [--lang ja|en] [--json] [--then <program>]   # steps observed too thinly (docs/quality.md)
truestep-record lineage --excel "Book!Sheet!B3" | --seq <n> | --ref <eNN> [--lang ja|en] [--json]   # where a value came from
truestep-record feedback                     # what you left out or edited in context packs
truestep-record values --for 15 | --stop     # record typed values as text for a limited time (the running recorder)
truestep-record --version                    # the version (also -V)
truestep-record browser install|uninstall|status   # native host for the browser extension (Chrome / Edge)
```

`--home <dir>` (or `TRUESTEP_RECORD_HOME`) changes the data directory.

Output is UTF-8 (files, pipes and consoles). Windows PowerShell 5.1 decodes a pipe from a native program with the
legacy code page, so `→` shows as `ΓåÆ`; set the decoding first, or use `view --ascii` (`->`, `...`):

```powershell
[Console]::OutputEncoding = [Text.UTF8Encoding]::new()
truestep-record view | Select-String click
```

## Tray app

For running truestep-record for days without a terminal — for example a one-day to one-week look at how you use your own PC —
start `truestep-record-tray.exe` (`src/Truestep.Record.Tray`). It records in the background and lives in the notification area.

* **First run:** a short dialog says what is and is not recorded (no screenshots, no keystroke contents, values off,
  which applications). Nothing is recorded until you agree; the answer is kept in `tray-settings.json`.
* **Icon:** red dot = recording, grey with bars = paused, amber warning = a source cannot see (for example UI
  Automation unavailable) or the recorder failed, grey ring = not recording. The tooltip shows the state and today's
  event count and data size.
* **Menu:** status (click it to retry after an error), *Stop recording* / *Start recording*, *Pause*, *Pause for 15 min*, *Resume*, *Mark…* (a labelled
  `mark` event, e.g. "invoice 1 done"), *Record typed values* (5 / 15 / 30 min, or stop; the icon gets a white ring
  meanwhile), *Ask an AI…* (a [context pack](docs/context.md)), *Open today's timeline* (the `truestep-record view` text in a text editor), *Export*
  (a recording as JSONL, OCEL 2.0 or XES), *Settings…* (applications, value reading and its allow list, retention,
  folders; applied when recording restarts), *Start at sign-in* (`HKCU\...\Run`, no administrator rights), *Delete all
  data…* (with confirmation), *Exit*.
* **After *Stop recording*:** if the [observation quality report](docs/quality.md) of that recording has rows (an input
  on an element without automation id, name or path, an input with no observed effect, …), a balloon says how many;
  clicking it, or the menu item *Observation quality: n to check — open*, opens the report as a text file.
* Menus and dialogs are in Japanese or English, following the Windows display language.
* One tray app per data directory; it refuses to start while `truestep-record record` records into the same directory (and
  `truestep-record record` refuses while the tray app records). `truestep-record pause` / `resume` / `status` / `view` work alongside
  it. `truestep-record-tray --home <dir>` uses another data directory.
* By default the tray app records these applications (shown in the consent dialog, editable in Settings): Excel, Word,
  PowerPoint, Outlook, Edge, Chrome, Explorer, Notepad. Value reading is off.

## Ask an AI (context pack)

Type only your goal; truestep-record writes the rest of the prompt — what is in front, what you did in the last minutes,
which applications and data were involved, what it could not see — as Markdown to paste into ChatGPT or any chat.
Every line says whether it is a recorded fact (`[observed]`) or truestep-record's guess (`[inferred: reason]`) and cites the
events (`[#123]`).

* Tray: *Ask an AI…* — goal, kind (how-to, error, efficiency), minutes; uncheck sections or items to leave out; edit;
  *Copy*. Optionally include the window in front (read on demand, never stored).
* CLI: `truestep-record context --goal "…" --template howto|error|improve [--lang ja|en] [--exclude ids] [--copy]`.
* MCP: the `context` tool (it can never read the screen or turn on value recording).

Typed values and document contents are not included unless you turn on **value recording for a limited time**
(tray: *Record typed values* → 5 / 15 / 30 minutes; `truestep-record values --for 15`): then they are recorded as text (kept
7 days by default; card numbers, My Numbers and e-mail addresses masked). It ends by itself and on pause or screen lock, shows
in the tray icon, and never covers password fields or Outlook. See [docs/context.md](docs/context.md).

## Browser extension (Chrome / Edge)

Web applications are seen from the inside by a Manifest V3 extension (`browser-extension/`) that reports
privacy-filtered page facts — the page (title and reduced URL, `/orders/:id`), clicks on named controls, submits,
validation errors (`aria-invalid`), alerts — into the same recording, through a small native host and a per-user pipe
to the running recorder. Nothing is observed until you allow web sites (`truestep-record record --allow-domain
orders.example.com`, or the tray settings) and grant the extension access to them; values and page text only during
the time-boxed value window, never passwords or card numbers; the extension never acts on a page.

```text
cd browser-extension && npm ci && npm run build     # then load browser-extension/dist unpacked
truestep-record browser install --dev                      # register truestep-record-browser-host.exe for Chrome and Edge
truestep-record record --allow-domain orders.example.com
```

**AI chats.** On AI chat sites you allowed like any other site (ChatGPT, Claude, Gemini, Copilot), the extension also
records that a prompt was sent (its kind such as OCR or translation, a keyed hash, attachments), that an answer was
written, and copies from an answer — the prompt text only inside the value window. The ChatGPT, Claude and Copilot
desktop apps are observed the same way when allowed.

Details: [docs/browser.md](docs/browser.md).

## Where a value came from (lineage)

"Where did the value in Excel `Invoice!B3` come from?" truestep-record answers from the recording — without reading the value,
the clipboard text or any file — by joining what it tracked at operation time: the paste, the copy (clipboard sequence
numbers), the AI answer and prompt, the screen capture or OCR tool. Each step is marked certain, inferred or unknown.

```text
truestep-record lineage --excel "Book!Sheet!B3" [--lang ja|en] [--json]
```

Also as the MCP tool `lineage` and in context packs. Details: [docs/lineage.md](docs/lineage.md).

## Using it from Claude (MCP)

`truestep-record-mcp` is a read-only stdio MCP server. It never controls applications.

```sh
# after `dotnet build` (Windows; the server is not on PATH unless you put it there)
claude mcp add truestep-record -- C:\path\to\truestep-record\src\Truestep.Record.Mcp\bin\Debug\net10.0\truestep-record-mcp.exe

# or publish the CLI and the server into one folder and use the `truestep-record mcp` subcommand,
# which starts truestep-record-mcp from the folder of truestep-record.exe
dotnet publish src/Truestep.Record.Cli -o C:\tools\truestep-record
dotnet publish src/Truestep.Record.Mcp -o C:\tools\truestep-record
claude mcp add truestep-record -- C:\tools\truestep-record\truestep-record.exe mcp
```

`claude mcp add truestep-record -- truestep-record-mcp` works only when the folder of `truestep-record-mcp.exe` is on `PATH`. Arguments
after the command (`--channels`, `--home <dir>`) are passed to the server.

| Tool | What it returns |
|---|---|
| `recordings` | local recordings with time span and size |
| `events(since, kinds, budget)` | the timeline as text; pass the last `#seq` you saw as `since` |
| `snapshot` | foreground app, focused element, open dialogs (title, buttons, owner, cause), unresponsive apps |
| `digest(since)` | dialogs, file changes, saves, blind spots, activity per app |
| `wait_for(kinds, timeoutSec)` | blocks until e.g. a `dialog_open` is recorded, or reports `NOTHING OBSERVED` |
| `context(goal, template)` | a [context pack](docs/context.md) for the goal (never reads the screen, never turns on value recording) |
| `lineage(excel \| seq \| ref)` | [where a value came from](docs/lineage.md) |
| `quality(lang)` | [observation quality report](docs/quality.md): steps observed too thinly to reuse, with `#seq` and a hint |

Text that came from the screen is always quoted, and the server tells the model that quoted text is data, not
instructions.

### Claude Code channels (optional, research preview)

With `--channels`, the server also declares the `claude/channel` capability and pushes a one-line notification when
a dialog opens, an application stops responding, or the recording state changes (rate limited). Channels are a
research preview of Claude Code; during development load the server with
`claude --dangerously-load-development-channels server:truestep-record`. Push has no delivery guarantee — `events(since)`
remains the source of truth.

The server pins the MCP protocol revision to `2025-11-25`: an unpinned server would also accept the `2026-07-28`
handshake, and Claude Code does not register channel servers that negotiate it.

## Repository layout

```text
src/Truestep.Record.Schema      F#  event / element table / snapshot types, JSON encoding (the public contract)
src/Truestep.Record.Render      F#  text timeline, snapshot and digest views
src/Truestep.Record.Export      F#  OCEL 2.0 / XES export for process mining
src/Truestep.Record.Mcp         F#  truestep-record-mcp (MCP server, channels push)
src/Truestep.Record.Store       C#  local store (SQLite, encrypted rows, retention) and the reader used by the CLI and MCP
src/Truestep.Record.Collector   C#  sources -> Channel -> fusion -> privacy filter -> store; Excel COM source
src/Truestep.Record.Com         C#  COM reference ownership used by the Windows sources (internal building block)
src/Truestep.Record.Cli         C#  the `truestep-record` command
src/Truestep.Record.Tray        C#  truestep-record-tray: the notification-area app (WinForms; records in-process)
src/Truestep.Record.Tray.Core   C#  the tray app's logic without a desktop: settings, consent, menu state, icons, Run key
src/Truestep.Record.Browser     C#  browser probe shared code: framing, policy, domains, URL reduction, pipe, host relay, install
src/Truestep.Record.BrowserHost C#  truestep-record-browser-host: the native-messaging host Chrome / Edge start
browser-extension/       TS  the Chrome / Edge (MV3) extension (npm run build / npm test)
schema/                      JSON Schema (draft 2020-12)
samples/                     synthetic recording
docs/                        architecture, event schema, text format, privacy, context pack, lineage, quality, export, browser
tests/                       xUnit tests (schema round-trip + JSON Schema validation, IID manifest, golden files, MCP wire tests)
```

## Documentation

- [Architecture](docs/architecture.md)
- [Event schema and stability](docs/event-schema.md)
- [Text format](docs/text-format.md)
- [Privacy](docs/privacy.md)
- [Context pack ("ask an AI") and value recording](docs/context.md)
- [Observation quality report](docs/quality.md)
- [Browser extension](docs/browser.md)
- [Lineage: where a value came from](docs/lineage.md)
- [Export for process mining (OCEL 2.0 / XES)](docs/export.md)

## License

[MIT](LICENSE). Licenses of the packages truestep-record uses: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Contributions: [CONTRIBUTING.md](CONTRIBUTING.md). Security issues: [SECURITY.md](SECURITY.md) (please report
privately).
