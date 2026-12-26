# Privacy

truestep-record records **your own** work, on **your own** PC, during a period **you** start, for **your own** use. The design
goal is that a recording is useful for understanding work patterns while containing as little personal content as
possible, and that you stay in control of it.

## What is never recorded

* **Screenshots or screen images.** There is no capture code. When *you* take a screen capture, truestep-record records that
  you did, the region and the windows under it — never the image (see [Lineage](#lineage)).
* **Keystroke contents.** Input is recorded as the *fact* of a click, key press, paste or shortcut. For shortcuts the key
  combination is kept (`Ctrl+S`); typed characters are not (see [Keyboard](#keyboard)).
* **Mouse movement.** Only button presses (the release too, only while a screen-capture tool's overlay is in front).
* **E-mail bodies and clipboard contents.** The clipboard is recorded as its formats; only with `--clipboard-text`
  also the text's length and a keyed hash (see [Clipboard](#clipboard)).
* **Typed values and document contents — unless you ask for them.** Only during
  [value recording for a limited time](#value-recording-for-a-limited-time), which you turn on yourself each time,
  or in applications you allowlisted for values (`--allow-values`; tray: value reading in *Settings*) are values
  recorded as text, and then a document's contents too (the text of Notepad, of a document or multi-line edit
  control: it is that control's value). With `--read-values` alone they are masked (type, length, keyed hash). In a
  value window they go through the same rules as any value — written only once settled, card / My Number-like
  numbers and e-mail addresses masked — and are kept for 7 days by default (`--value-retain-days`).
* **Anything from applications you did not allow.**

## Defaults

| Setting | Default | Change with |
|---|---|---|
| Applications recorded | **none** (command line); the tray app proposes Excel, Word, PowerPoint, Outlook, Edge, Chrome, Explorer and Notepad in its consent dialog and records nothing until you agree | `truestep-record record --allow EXCEL.EXE,notepad.exe` (`*` = all); tray: *Settings…* |
| Applications never recorded | password managers (KeePass, KeePassXC, 1Password, Bitwarden) | — (always excluded) |
| Folders for file events | **none** | `--folder <dir>` (repeatable) |
| Reading field / cell values | **off** (`NotRead`) | `--read-values` |
| Values never read, even with `--read-values` | password fields, combo boxes, fields whose dropdown (auto-complete list) is open, and applications on the deny list (default `OUTLOOK.EXE`) | `--value-deny <exe,...>` adds applications |
| Clipboard text length and keyed hash | **off** (formats only) | `--clipboard-text` |
| Values as text | **never** (masked) | `--allow-values <exe,...>`; or for a limited time, see [Value recording for a limited time](#value-recording-for-a-limited-time) |
| Password fields | always masked, never hashed | — |
| How long events are kept | **30 days**, and at most **1 GB** (oldest events first) | `--retain-days <n>`, `--max-size-mb <n>` (0 = no limit) |
| How long values recorded during a value-recording period are kept | **7 days** | `--value-retain-days <n>` (0 = like other events); tray: `valueRetainDays` |
| Web sites recorded by the browser extension | **none**; no content script runs on any site until it is allowed **and** you granted the extension access to it | `--allow-domain orders.example.com,*.intra.example`; tray: *Settings…* |
| Page text and field values in the browser | **never**, except during the time-boxed value window (then by the value rule), and never for password / card / OTP-like fields | tray: *Record typed values*; `truestep-record values --for <min>` |
| Encryption at rest | **on** (event and element JSON; see [Encryption at rest](#encryption-at-rest)) | — |

## Keyboard

The keyboard hook sees every key code. The callback only queues it (in memory); the collector's input thread classifies
it and the code goes no further than that classification:

* **Typing** (characters, Shift+letter, AltGr combinations, Space, Backspace, arrows, Home / End / PageUp / PageDown)
  becomes an anonymous `key` event per burst with a `count` — never which keys.
* **Command keys** Enter, Escape, Delete and Tab are recorded by name (`key` with `keys: "Enter"`), one event each, so
  a reader can see e.g. the Enter that submitted a form. They carry no text.
* **Shortcuts** — a key together with Ctrl, Alt or Win, and the function keys F1–F24 (with or without modifiers, as
  legacy business applications use them as commands) — are recorded with the combination (`"Ctrl+S"`, `"F5"`);
  Ctrl+C / X / V become `copy` / `cut` / `paste`.

Modifiers (Ctrl, Alt, Shift, Win) are taken from the system's key state at the moment of each key press, so a key-up
that happened on the secure desktop (Win+L, Ctrl+Alt+Del, UAC) cannot make later typing look like shortcuts.
Alt + numeric keypad (Alt codes) is typing, and so is Ctrl+Alt + a key that the current keyboard layout turns into a
character (AltGr, e.g. Ctrl+Alt+Q = @ on German layouts).

## Clipboard

Every clipboard update is recorded with its formats and owning application. Text is read only with `--clipboard-text`
(then its length and keyed hash are kept, never the text — this is what lets a reader match "copied in the browser" with
"pasted into the order form"), and even then not:

* when the owner marks the content private: `ExcludeClipboardContentFromMonitorProcessing` or
  `Clipboard Viewer Ignore` (no event at all — password managers set these), `CanIncludeInClipboardHistory = 0` or
  `CanUploadToCloudClipboard = 0` (formats only);
* when the owner is an Office application (Excel, Word, … render clipboard text on demand; reading it would make them
  render it), or the text is larger than 1 MB.

While the recording is paused, the clipboard is not read at all.

## How values are masked

A value that was read is recorded as `{"kind":"Masked","valueType":"string","len":12,"hash":"hmac:…"}`:

* `len` (and `valueType`) is the primary privacy-preserving check: "something of 12 characters was entered".
* `hash` ("hashed" values) is HMAC-SHA256 with a **per-installation random key** (`key.bin`, 32 bytes), truncated to
  64 bits. It lets a reader see that "the text copied in Excel equals the text pasted into the order form" without
  knowing the text — but only **within the same installation**: another PC (or the same PC after `purge`) has another
  key, so its hashes never match.
* Without the key, hashes cannot be brute-forced the way plain SHA-256 of short values could. Whoever holds both a
  recording *and* `key.bin` can test guesses — keep both on your machine.
* `truestep-record purge` (everything) deletes `key.bin` too: hashes in old exports can no longer be linked to new
  recordings.

Text that *is* kept (UI labels, window titles, dialog titles / buttons / texts, item status such as validation messages,
file and folder names, the names in element paths, workbook and sheet names, every other string of an event's payload,
and values of value-allowlisted applications)
goes through the same filter: the profile directory becomes `~`, URLs inside the text are reduced like page URLs
(query string and fragment dropped, identifier-like path segments templated: `http://host/orders/48213?token=…` →
`http://host/orders/:id`; see [browser.md](browser.md#urls-and-titles)), e-mail addresses become `[email]`, runs of 7 or more
digits (phone, account and card numbers) become `[number]`, and every string is capped at 200 characters. A query
(`?k=v`, `#k=v`, `&k=v`, also percent-encoded) in URL-like text is dropped with the rest of the text up to a delimiter
(" - ", a line break, a quote), whether or not the host is recognised; credentials in URLs are dropped. The rows of
a Chromium browser's address-bar dropdown (history, open tabs, search suggestions) and everything inside them are
recorded without names, and element paths carry no names from the dropdown down. The only
payload strings left as they are are identifiers truestep-record produces itself (window handles, refs, keyed hashes,
keyboard layout ids, cell addresses). The recorder's own diagnostics (`source_health` details, error messages) also
lose anything that looks like a path (`C:\…`, `\\server\…`, `~\…`, `file:`), which becomes `[path]`.

## Value recording for a limited time

You can let truestep-record keep typed values **as text** for a period you choose (tray: *Record typed values* → 5 / 15 /
30 minutes; `truestep-record values --for <min>`; `truestep-record record --values-for <min>`; at most 60 minutes). It exists for
asking an AI about what you are doing ([context.md](context.md#value-recording)).

* **Off unless you turn it on, every time.** It ends by itself at the chosen time, and early on *Stop*, pause, screen
  lock, sign-out, sleep, a remote or console disconnect, and when the recording stops or restarts. It is never
  resumed by itself. The state lives in `values.json` in the data directory: each grant has its own id, and ending it
  overwrites the file with a tombstone (never a delete), so an ended window cannot come back — a window this process
  ended, or one that started before the last pause or lock it saw, is never adopted again. A missing, damaged, ended
  or expired file means off; a window is trusted for at most 60 minutes from its start, and one left by a recorder
  that crashed is not honoured by captures (only while a recorder runs, or in the process that granted it). Every
  grant, including a renewal, gets its own `values_on`. Granting and ending are serialized (an end after a grant
  wins). If the tombstone cannot be written, the window is still ended in that process, captures do not honour the
  file, `truestep-record values --stop` exits non-zero, and the recorder rewrites the tombstone on every poll until it
  succeeds. `values_off` carries the window's start, so its span is known even after its `values_on` was pruned.
* **Visible.** The tray icon turns into a red dot with a white ring; menu and tooltip show *Recording typed values (n
  min left)*. The recording carries `values_on` / `values_off` events at the edges, so every reader knows which span
  holds values.
* **Same limits as `--read-values`.** Only applications allowed for recording; never password fields (masked, never
  hashed), applications on the value deny list (Outlook by default), combo boxes or fields with an open dropdown;
  never-recorded applications stay unrecorded.
* **Document contents too.** A document's text is the value of its control (Notepad's edit, a document or
  multi-line edit control, a document whose name is its text): inside the window it is recorded as text like any
  value — whole, line breaks included, once settled, by the value rule, kept 7 days by default — and context packs made later
  can quote it. Outside the window it is not recorded as text (unless the application is allowlisted for values). The clipboard is not affected: it is never recorded as text (and
  never read from Office).
* **Values keep their numbers.** Order, invoice and customer numbers are why you record values, so the 7-digit rule
  for labels does not apply to them. A value recorded in the window (and a value in a capture of the window in front)
  is redacted by the **value rule** instead: the profile directory becomes `~`, e-mail addresses `[email]`,
  payment-card-like numbers `[card]` and My Number-like numbers `[my-number]`, and the text is capped at 200
  characters (a value is cut to 4,096 characters before it is scanned). Within a run of digit groups (groups
  separated by single spaces or hyphens), each part made of whole groups that has 13–19 digits and a valid Luhn
  checksum is a card, and each part of whole groups with 12 digits and a valid My Number check digit is a My Number —
  so "4111 1111 1111 1111 12/28" or "… 1111 123" masks the card and keeps the expiry or CVC. Digits glued together
  ("20261201004212345") are one group and checked as a whole: a long order number is masked only if, as a whole, it
  has a valid check digit (about one in ten 13–19-digit numbers does). Numbers of up to 11 digits are never masked. Everything else — titles, labels, dialog texts, paths, and values of `--allow-values` applications —
  keeps the label rule (`[number]` for 7+ digit runs), in and out of the window.
* **Only settled values.** While a field is typed in, its value passes through prefixes of the final value
  ("MyNumber 1234567890" is 10 of a My Number's 12 digits, "sato@e" is the start of an address), which the value rule
  cannot recognise as what they will become. So inside the window a typed value is written as text only once it is
  **settled**: no further change of the same field (same application process, element and kind of change — a value
  change, or a name change of an edit / document element whose name is its content) came within **1.5 s** of event
  time. Moving the focus away does not settle a value (focus moves briefly while typing); the time does. The 1.5 s
  are counted from the time an event is dated at, its first report: changes within 300 ms are one event, so the gap
  after the last keystroke it stands for can be about 1.2 s. The events themselves are not changed — every
  `value_change` is written, with its time, its cause and its lineage — only a value that is not settled is written
  as *not read*:
  * the value after is text only when settled; the value before is text only when it is the field's last settled
    value (or the field had no change at all before, inside or outside the window: its value from before — unless the
    recorder has had to forget fields, after 10,000 of them: then a field it does not know is unknown, *not read*);
  * a change of the field at the same time or within 1.5 s after (typing, Enter or an IME commit followed by more
    typing, Delete, Ctrl+Z, a paste followed by typing) makes the value before it *not read*; a change reported out of
    order (not later than one already seen for the field), or older than the time the recorder had already passed,
    is never settled. A later change decides nothing by itself: only the time does;
  * a **cut** settles nothing: when the window ends (expiry, `truestep-record values --stop`, a renewal), at a lock, sign-out
    or sleep, at a pause, at the recording's stop, when the clock steps (it moved more than 0.2 s differently from the
    time that passed, either way), and when a source has been stuck for **15 s** (it is then reported *Degraded* in
    `source_health` and no longer waited for), a value whose 1.5 s had not passed is written as *not read*. At the
    window's end (also `truestep-record values --stop`), a lock, sign-out, sleep and a pause, what the watermark settles up to
    that moment (the moment minus how late the sources were, never later than it) is decided first, then the rest is
    cut. So **the last value typed within 1.5 s (plus how late the sources were) before a cut may be unrecorded**.
  * The time that decides is a **watermark**: the time before which no event can still come — the clock minus the
    reorder hold (1.5 s) and the largest delay of a source in the last minute, and no later than the oldest event the
    fusion stage still holds or a source has stamped but not written yet (UI Automation calls can take seconds; only
    a source that stamps an event before it queues or processes it reports this — the WinEvent source; UI Automation
    events are stamped right before they are written, and the browser extension sends committed values). On the tick a
    source turns out to be later than estimated nothing is settled. Never an event's own time, the recorder's own events
    (health reports, marks) or a clock that steps. A value change that would be written as text is held for this
    decision (about 3 s, longer while a source is late, at most about 15 s), and the events after it with it, so the
    file stays in order; nothing outside the window is held. A source that reports nothing and falls more than about 3
    s behind all at once can still have a value settled before its late change arrives.
  * What is **not** covered: a pause of more than 1.5 s in the middle of a value writes the value at the pause. The
    value rule then still masks an e-mail address begun (`sato@`, `sato@e`, `sato@example.` → `[email]`; at least two
    characters before the `@` and only letters after it, so `react@18.3.1` and `3@100円` stay), but **not** a part of
    a card or My Number: up to 11 digits, and digit groups without a valid check digit (`4111 1111`,
    `2026 1122 0000`), cannot be told from order numbers, dates or amounts and are kept as typed. `--allow-values`
    applications keep their values as before (the label rule, not held).
* **Stored like everything else** — encrypted in `record.db` — but kept for **7 days** only
  (`--value-retain-days`). Every event that holds something kept only because of the window — a value as text, page
  text from the browser (alerts, validation and dialog messages), names the browser probe takes from page content —
  is flagged in a clear-text column (`has_values`, a yes / no, no content), and so is every element-table entry seen
  in such an event. After the value retention, flagged value changes (`value_change`, `text_change`, `name_change`,
  `sheet_change`) are deleted, and every other flagged event is re-encrypted without its window-only data (values
  become *not read*, dialog texts are dropped, browser subject names and paths are dropped), so the fact stays; flagged
  element entries lose their names once none of their events is still flagged. A flagged event that can no longer be
  decrypted cannot be redacted and is deleted. The work is done in transactions of 500 rows. Browser events the probe
  mapped with content names while the window was on, but that happened after it ended, lose those names in the
  privacy filter and are flagged anyway (their element entry may hold the names).
* **Rows written before the flag existed.** The store notes when it got the flag (`meta.values_flag_since`). Older value
  changes inside a window (found by the `values_on` / `values_off` markers) are deleted by the recorder's retention
  only when they hold a value as text — never a masked or unread value — and never for `--allow-values`
  applications. `truestep-record prune` (which does not know the `--allow-values` list) leaves them to the recorder.
* **The value deny list applies to browsers too.** A browser on it (`--value-deny msedge.exe`) gets no page text and no
  content names, even in the window.
* **In a web browser, values come from the browser extension only.** The desktop sources (UI Automation, MSAA) never
  read a value in a browser's window (Chrome, Edge, Firefox, Brave, Opera, Vivaldi, Chromium, Internet Explorer, Arc)
  — not the address bar, which holds full URLs with query strings, and not web content seen through UI Automation,
  where a card number, CVV or one-time code is just an edit box — not even in the value window. The extension knows
  password, card and one-time-code fields and reduces URLs; outside allowed web sites nothing of a page is kept. A
  capture of a browser's window shows its structure only.

## Context packs

A context pack ([context.md](context.md)) is a Markdown text built from the recording for you to paste into an AI
chat. It contains what the recording contains (titles, labels, dialog texts, file names — quoted) and nothing else,
except:

* **The window in front, read on demand** when you ask for it (tray checkbox, `truestep-record context --capture-foreground`):
  its UI structure, read once with the recorder's read-only rules, only for allowed applications. Outside value
  recording only labels are shown (buttons, menus, tabs, titles, column headers, the labels of inputs); list rows,
  cells, text and anything inside a document are left out. Those names and typed values are included **only while
  value recording is on**, under the same never-read rules and the recorder's value deny list (a value-denied
  application is read as structure only). Nothing of it is stored; it exists only in the pack.
* **The MCP server can never read the screen.** Its `context` tool builds the pack from the recording only and cannot
  start value recording or a capture; values appear only if they were recorded during a value-recording period.

What you do with the pack — paste it into a cloud service — is your decision; review it first (the tray shows it in an
editable box, with a checkbox per section and item to leave things out). *Copy* (tray) and `--copy` (CLI) mark the
clipboard content as not to be kept in Windows clipboard history and not to be synced to the cloud clipboard
(`CanIncludeInClipboardHistory` / `CanUploadToCloudClipboard` = 0); clipboard tools you run yourself still see it,
and truestep-record's own recorder records that copy as formats only.

**Feedback.** When you edit a pack before copying, or leave items out, truestep-record stores a note locally: template,
language, minutes, the ids of the items left out (ids never contain screen text), character counts and the ids of the
sections you edited, whether a capture was included, and your goal. Never the pack's text or your edits. It is kept in
the store's `feedback` table, encrypted like events (the goal is your own text), pruned with the events' retention and
deleted by `truestep-record purge`; `truestep-record feedback` shows it.

## Encryption at rest

Values are already masked or hashed before they are stored, but window titles, dialog texts, element names and file
paths are kept (redacted) and are sensitive. The store (`record.db`) therefore encrypts every event and element-table
entry with AES-256-GCM under a per-installation **data key**. On Windows the data key is kept in `data.key`, encrypted
with DPAPI for the current Windows user (`CryptProtectData`, CurrentUser scope).

What this protects against:

* **Other users of the PC** who can read your profile's files (an administrator browsing it, a backup, a shared
  disk): they get ciphertext; DPAPI will not unprotect your data key for another account.
* **Copied files** — `record.db` with or without `data.key` taken to another machine (a lost backup, a synced
  folder, an image of the disk read elsewhere) cannot be decrypted without your Windows credentials.
* **Tampering with event content** — the encrypted JSON of an event is bound to its recording id and `seq` (the
  AES-GCM associated data), so a modified row, or one copied or moved to another recording or position, fails
  authentication and is left out (and counted) instead of being shown as if it had been recorded. This is narrower
  than it sounds: the clear-text columns (see *Metadata* below: time, verb, executable, …) are not authenticated and
  can be edited without detection, and **deleting rows is not detected** (nor is truncating a recording). Whoever can
  write `record.db` can remove events, but cannot forge or alter their content without the data key.

What it does **not** protect against:

* **Anything running as you, while you are logged in.** DPAPI unprotects the key for any process of the same user —
  that is how `truestep-record view` and `truestep-record-mcp` read the store. Malware in your session, or a person using your
  unlocked session, can read the recording. Lock your screen; this is the same boundary as your other files. An
  administrator who can act as you (run code in your session, or use domain DPAPI backup keys) is not stopped either.
* **Metadata.** For queries and retention, these columns are stored in clear text: time, `seq`, verb, actor,
  executable file name (`EXCEL.EXE`), the short refs (`e12`, `w3`) and `causedBy`. They show *when* and *in which
  applications* you worked, not what was on the screen.
* **Exports.** `truestep-record export` (and the tray's *Export*) decrypts the store with the data key and writes plain
  (unencrypted) JSONL, OCEL or XES; protect exported files yourself.
* **The hash key** (`key.bin`, used for value hashes) is not encrypted: whoever can read your files can use it to test
  guesses against hashed values, as before.

On Linux and macOS (development and tests) there is no DPAPI: the store uses a **test key provider** that keeps the
data key unprotected in `data.key.insecure-test`, and the recorder warns about it. It exercises the same code; it
protects nothing.

## Browser extension

The browser probe ([browser.md](browser.md)) is an extension for Chrome and Edge that reports facts from web pages
to the running recorder. Filtering happens in the extension **and again** in the recorder:

* **Only allowed web sites.** Nothing is observed until a site is allowed in truestep-record and you granted the extension
  access to it in the browser. Other sites never get the content script; tabs of other sites are not even read. No
  private (incognito) windows.
* **Facts, not content.** Navigation (page title and reduced URL), clicks, submits, focus, field changes (the fact),
  validation errors (`aria-invalid`), alerts and live regions (the fact and the role), optionally JS dialogs. Elements
  are described by role, label, a stable id and a short structural path — never by their content: outside the value
  window, links, cells, rows, list items, options, headings and checkboxes in table rows stay unnamed (unless they have
  an `aria-label`), and `aria-labelledby` is followed only to labels, legends, captions and column headers.
* **URLs** keep origin and path (and a single-page application's `#/` route); query strings and other fragments
  are dropped (a `#/` route ends at its first `?`, `&` or `;`), identifier-like path segments become `:id`
  (`/orders/48213` → `/orders/:id`, and a key after a plural collection: `/orders/sato` → `/orders/:id`), e-mail
  addresses `:email`, free text and names `:name` (`/users/yamada-taro` → `/users/:name`), search terms and
  parameters in the path `:q` (`#/reset/pw=…` → `#/reset/:q`). Titles are redacted like window titles.
* **Values and page text** (field values, alert text, validation messages, dialog messages) only during the
  time-boxed value window, on allowed sites, and never for password, `autocomplete=cc-*` / one-time-code, or
  card / PIN / OTP-like fields. Outside the window the recorder writes `NotRead` even if text arrived (checked by
  event time).
* **No recorder, no recording.** When the recorder is not running, the native host drops events (and counts them);
  nothing is buffered. *Pause* pauses the extension too; the extension has its own pause switch as well.
* **It never acts.** The extension does not click, type, focus, navigate, submit or modify pages; nothing the recorder
  sends can make it. The only change to a page's environment is the opt-in JS-dialog wrapper (see browser.md).

### AI chats

On an allowed AI chat site (ChatGPT, Claude, Gemini, Copilot — allowed like any other site, no exception) the probe
records where content came from and went to, not the content ([browser.md](browser.md#ai-chats)):

* **Kept:** that a prompt was sent, its **kind** (a keyword classification: `ocr`, `translate`, `summarize`, …), a
  **keyed hash** of the prompt text, the **turn index**, a **keyed hash of the conversation id**, and per attachment
  its kind (`image`, `file`, `clipboard_image`), a **keyed hash of the file name**, its **size** and **modification
  time**; that the answer of a turn appeared; that something was copied out of the answer of a turn.
* **Prompt text** only inside the value window (by event time, value rule, 200 characters), never for a browser on
  the value deny list. Outside the window the prompt is read in the page only to classify and hash it and never leaves
  the page.
* **Never:** the answer's text, attachment file names, **file contents** (the probe reads a file's name, size and
  modification time only, never its bytes), clipboard contents, conversation ids or titles in clear.
* **The conversation's title on the desktop side.** While the extension is connected, unreported browser titles
  become the browser's name in desktop events and in the element table. This includes tab-strip items and
  browser root names in paths filled from the element catalog. Events use a 7.5 s grace period measured at
  capture time. The element table uses a 3-minute grace period at save time and checks nested browser window
  captions as well. Dialog and Picture-in-picture captions without browser suffixes are preserved. The recorder
  keeps up to 2,000 reported titles and 200 AI chat titles per browser in memory across disconnects, evicting
  the least recently seen. An evicted AI title is treated as unreported until the next report. A reported AI title becomes the site's name outside the value window
  and in the element table, even when another tab is in front. On-demand capture uses known AI titles from the
  recording in the same process. The desktop rules and matching details are in [lineage.md](lineage.md).
* **Known limits.** Desktop titles are looked up in the browser client's title store. Process IDs link windows to
  clients when available. Chromium browsers that identify as Chrome fall back to Chrome's store. If a regular tab and an AI tab
  share a reported title, events written before the AI tab is reported may retain that title. Later matches can
  be scrubbed for both tabs. Shell names matching known AI titles are scrubbed across browsers. Windows 11
  Alt-Tab (`XamlExplorerHostIslandWindow`) still needs a check on a Windows 11 machine to confirm what UI
  Automation exposes.
* **Keyed hashes only.** The hash key is a purpose-bound sub-key of the installation key, handed to the extension by
  the recorder; it cannot reproduce the installation's value hashes. Hashes match only within the same installation.
  Without the key the extension sends no hash at all — never an unkeyed hash, which would allow guessing short
  prompts and common file names. The key lives in the browser's renderer process of the allowed chat page while it is
  observed: a compromised renderer could read it and compute hashes of guesses, so treat these hashes like the
  clipboard hashes (they match equal content; they do not hide content that is easy to guess).
* **When the site's page is not understood** (a redesign), nothing AI-specific is recorded; the health shows it.

## Lineage

To answer "where did this value come from?" ([lineage.md](lineage.md)) the recorder keeps a few facts at operation
time. **Newly recorded:**

* **Clipboard sequence numbers** (`clipSeq`) on clipboard changes and on copies, cuts and pastes: a counter of the
  window station, read without opening the clipboard. It says *which* content, never what.
* **Excel ranges** of copies and pastes (book, sheet, address of the selection). Excel's selection is kept in memory
  for this; it is written as events only with `--selection`. No cell value is read for it.
* **Paste / copy / cut commands** clicked in menus or on buttons (by the command's name).
* **Popup menu items: commands only.** The labels and positions of an open popup menu (Office's context menus) are read
  into memory when it comes to the front, so that a click in it can be told even after the menu closed; nothing of
  it is stored. A clicked item is recorded with its name only when it is a command (paste / copy / cut, an item of
  "Paste Options", or a common command such as Delete or 削除); other items — spelling suggestions (your typed
  words), recent files, people — are recorded by control type and automation id only.
* **Whether a clipboard change came from the clipboard history** (Win+V).
* **Screen captures**: the tool (or PrintScreen), the mode, the **region** (screen coordinates rounded to 8 pixels —
  the only time the mouse hook keeps positions, and only while a capture tool's region overlay is the window in front
  (an overlay that appears under a held button takes over that press, kept in memory for at most 1 second); `--no-capture-lineage` turns captures off), the **top-level
  windows under it** (application, window ref, title — redacted like every title; applications that are not recorded,
  and password managers, only as "(not recorded app)"), the UI Automation element at its centre (recorded
  applications only), the clipboard number and the **image size** (from the bitmap header). The capture tools' and the
  clipboard history's own clipboard changes are recorded as formats and number only, even if those tools are not in
  your allow list.
* **Desktop AI apps** (ChatGPT, Claude, Copilot, when allowed): as for AI chat sites — the prompt's kind, a keyed hash
  of the prompt, a keyed hash of the window title as the conversation, the turn number, pasted images by clipboard
  number. The composer's text is read once when you send, to classify and hash it, and then dropped; it is kept as
  text only inside the value window.

**Not recorded:** pixels or image contents; the prompt or answer text outside the value window; file contents or
file names (only keyed name hashes, from the browser probe); clipboard contents beyond what [Clipboard](#clipboard)
says; mouse positions outside a capture overlay.

## Replay facts

Facts a tool that replays a recording needs ([event-schema.md](event-schema.md#replay-facts)). **None of them is
content:**

* **Uniqueness** of a clicked element: *counts* (1, or 2 = "two or more") of elements with the same control type and
  the same automation id / name / path as the element the event already describes. The names compared are the names
  the recording keeps anyway (labels; on web pages outside the value window, page text never names an element, so it
  never decides a count either). The other elements are not recorded, only how many there are.
* **Target state** of a clicked element: enabled, off screen, read-only, and which kinds of control actions it offers
  (Invoke, Value, …) — read from properties, never by acquiring or using the control's patterns, and never its value.
  `enabledAt` is the time of an `enabled_change` the recording already holds.
* **Dialogs**: the standard icon's kind and the default button's name (a UI label, redacted like the other buttons).
  Both are read with queries that change nothing (`STM_GETICON`, `DM_GETDEFID`).
* **Environment** on recording start: the OS version string, the DPI, screen sizes (rounded to 8 pixels), the UI
  language. **Applications** on first appearance: executable name, file / product version, 32 / 64 bit, UI
  technology. No user, machine, domain or path names; a version string that looks like a path is dropped.
* **Busy periods**: that the wait cursor was shown over the foreground application, and for how long. The cursor's
  *shape* is read; its position only to tell which application's window it is over (not recorded).
* **One element identity** for web pages: a web element seen by UI Automation and by the browser probe is written
  under one ref. Matching compares the descriptions both sides already keep; it adds nothing to the recording except
  the other ref in the element table's `aliases`.

## Paths, URLs, executables


* Executables are recorded by file name only (`EXCEL.EXE`), never with their installation path.
* The user profile directory is written as `~` (`~\Documents\invoice.xlsx`) — in paths and wherever it appears in
  kept text (window titles, dialog texts, Explorer's address bar) — so your user name is not recorded through it. The
  match ends at a separator: with the profile `C:\Users\bob`, `C:\Users\bobby` is left as it is.
* Every file and folder name in a path is redacted like a label (`~\Documents\[number]\invoice.xlsx`), and so is the
  name in every step of an element path (`/Pane[@AutomationId='list']/ListItem[@Name='[email]']`) — the same rule as in
  the element table.
* `--folder` is a folder, not a prefix: `--folder D:\Work` records `D:\Work\a.xlsx` but not `D:\Workshop\a.xlsx`.
* URLs keep scheme, host and path; query strings and fragments (which often carry ids and tokens) are removed — also
  URLs inside any recorded text (element names, window titles, path steps, the element table), with the page URL's
  rule ([browser.md](browser.md#urls-and-titles)). A host stays in a retained label. The browser title rules above
  govern which window and tab titles are retained.

## Exports

`truestep-record export --format ocel|xes` ([export.md](export.md)) re-arranges a recording for process-mining tools. It
**never adds anything that is not already in the recording**:

* It reads only that recording's events and element table — from the encrypted store (`record.db`, decrypted with
  the data key, as `truestep-record view` does) or from a legacy `events.jsonl` / `elements.json` — and nothing else: no live
  UI, no other files, no `key.bin`. Nothing is re-read, un-masked or looked up.
* Values keep their form: `Masked` stays masked (type, `len` and — only when recorded — the keyed `hash`); a password
  field's value stays length-only. Only values the recording holds as `Text` (labels, item status, values of
  value-allowlisted applications) appear as text. XES carries no values at all.
* What the export does add is structure computed from recorded fields: ids (`<recording id>#<seq>`,
  `application:<exe>`, `file:<path>`, `clipboard:<hash>`), joins of recorded lists, the rendered element path from
  `elements.json`, the activity name (verb + recorded name), and relationships — including "this value has the same
  hash as that clipboard item", which the recorded hashes already reveal.
* The recorder's bookkeeping (`recording_state` with its reason text, `source_health`) is left out unless
  `--include-recorder`.

The tests check this: every string value in an OCEL or XES export of the sample is a recorded string, a join of
recorded strings, a derived id, a verb + recorded name, a time or a structural word.

An export is a copy: it does not follow `truestep-record purge`, and hashes in it can be linked by whoever holds `key.bin` of
the same installation. Treat it like the recording.

## You stay in control

| Action | Command |
|---|---|
| See exactly what was recorded | `truestep-record view` (the same text Claude sees), or `truestep-record export --out events.jsonl` |
| Pause immediately | `truestep-record pause` — events are discarded, not buffered; `truestep-record resume` to continue. Tray: *Pause*, *Pause for 15 min* (resumes by itself), *Resume* |
| See it from the tray | *Open today's timeline* (a plain-text copy in `%TEMP%\truestep-record`, deleted when the tray app exits or purges), *Export* |
| Delete one recording | `truestep-record purge <recording> --yes` |
| Delete everything | `truestep-record purge --yes` (all recordings, the data key, the hash key, the pause flag and the tray app's diagnostic log `tray.log` / `tray.log.1`; stop the recorder first). A pause in effect is **kept** (with its end, for a timed pause): deleting data never resumes recording. Tray: *Delete all data…* (stops, purges, starts a fresh recording — still paused if it was) |
| Delete old events now | `truestep-record prune [--retain-days <n>] [--max-size-mb <n>] [--value-retain-days <n>]` (the recorder also does this at start and daily) |
| Stop value recording | `truestep-record values --stop`; tray: *Record typed values* → *Stop recording values* (pausing or locking the screen also ends it) |
| See context-pack feedback | `truestep-record feedback` |

## Local only

* Recordings live in `%LOCALAPPDATA%\truestep-record` (or `TRUESTEP_RECORD_HOME`). truestep-record has no network code and sends nothing.
* `truestep-record-mcp` answers only what the MCP client asks for, over stdio, from the local store. What you share with an AI
  model is decided by you and by the client you run. Optional channel push sends one-line notices (dialog opened,
  application not responding, recording state) only when you start the server with `--channels`.
* Strings from the screen are quoted and sanitized before they are shown to a model, and the server instructs the model
  to treat them as data (see [text-format.md](text-format.md#quoting-rules-prompt-injection-hygiene)).

## Not yet implemented (pre-alpha)

Planned, not in this repository yet — do not rely on them:

* automatic stop at the end of the recording period;
* per-control rules that forbid reading specific controls known to react to reads (today: per application, plus the
  built-in control rules above);
* a log of what was handed to MCP clients.

## Tray app consent

The tray app (`truestep-record-tray`) shows, before anything is recorded, what is and is not recorded and which applications;
recording starts only after you agree, and the answer is kept in `tray-settings.json` (a declined or unreadable answer
means the dialog is shown again at the next start, and declining also removes "Start at sign-in"). Its icon is always
visible while it runs, and shows whether it is recording, paused or partly blind.

## Recording other people

truestep-record is meant for recording your own work. If you consider using it on computers used by others (employees,
colleagues), you need their informed consent and must follow the law and rules that apply to you; this document is not
legal advice.
