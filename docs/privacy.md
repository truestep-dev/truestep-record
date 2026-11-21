# Privacy

wintrail records **your own** work, on **your own** PC, during a period **you** start, for **your own** use. The design
goal is that a recording is useful for understanding work patterns while containing as little personal content as
possible, and that you stay in control of it.

## What is never recorded

* **Screenshots or screen images.** There is no capture code.
* **Keystroke contents.** Input is recorded as the *fact* of a click, key press, paste or shortcut. For shortcuts the key
  combination is kept (`Ctrl+S`); typed characters are not.
* **Mouse movement.** Only button presses.
* **E-mail bodies, document contents, clipboard contents.** The clipboard is recorded as formats, length and a keyed
  hash.
* **Anything from applications you did not allow.**

## Defaults

| Setting | Default | Change with |
|---|---|---|
| Applications recorded | **none** | `wintrail record --allow EXCEL.EXE,notepad.exe` (`*` = all) |
| Applications never recorded | password managers (KeePass, KeePassXC, 1Password, Bitwarden) | — (always excluded) |
| Folders for file events | **none** | `--folder <dir>` (repeatable) |
| Reading field / cell values | **off** (`NotRead`) | `--read-values` |
| Values as text | **never** (masked) | `--allow-values <exe,...>` |
| Password fields | always masked, never hashed | — |

## How values are masked

A value that was read is recorded as `{"kind":"Masked","valueType":"string","len":12,"hash":"hmac:…"}`:

* `len` (and `valueType`) is the primary privacy-preserving check: "something of 12 characters was entered".
* `hash` ("hashed" values) is HMAC-SHA256 with a **per-installation random key** (`key.bin`, 32 bytes), truncated to
  64 bits. It lets a reader see that "the text copied in Excel equals the text pasted into the order form" without
  knowing the text — but only **within the same installation**: another PC (or the same PC after `purge`) has another
  key, so its hashes never match.
* Without the key, hashes cannot be brute-forced the way plain SHA-256 of short values could. Whoever holds both a
  recording *and* `key.bin` can test guesses — keep both on your machine.
* `wintrail purge` (everything) deletes `key.bin` too: hashes in old exports can no longer be linked to new
  recordings.

Text that *is* kept (UI labels, window titles, dialog titles / buttons / texts, item status such as validation messages,
file names, and values of value-allowlisted applications)
goes through the same filter: e-mail addresses become `[email]`, runs of 7 or more digits (phone, account and card
numbers) become `[number]`, and every string is capped at 200 characters.

## Paths, URLs, executables

* Executables are recorded by file name only (`EXCEL.EXE`), never with their installation path.
* The user profile directory is written as `~` (`~\Documents\invoice.xlsx`), so user names in paths are not recorded.
* URLs keep scheme, host and path; query strings and fragments (which often carry ids and tokens) are removed.

## You stay in control

| Action | Command |
|---|---|
| See exactly what was recorded | `wintrail view` (the same text Claude sees), or open `events.jsonl` |
| Pause immediately | `wintrail pause` — events are discarded, not buffered; `wintrail resume` to continue |
| Delete one recording | `wintrail purge <recording> --yes` |
| Delete everything | `wintrail purge --yes` (all recordings, the hash key and the pause flag) |

## Local only

* Recordings live in `%LOCALAPPDATA%\wintrail` (or `WINTRAIL_HOME`). wintrail has no network code and sends nothing.
* `wintrail-mcp` answers only what the MCP client asks for, over stdio, from the local files. What you share with an AI
  model is decided by you and by the client you run. Optional channel push sends one-line notices (dialog opened,
  application not responding, recording state) only when you start the server with `--channels`.
* Strings from the screen are quoted and sanitized before they are shown to a model, and the server instructs the model
  to treat them as data (see [text-format.md](text-format.md#quoting-rules-prompt-injection-hygiene)).

## Not yet implemented (pre-alpha)

Planned, not in this repository yet — do not rely on them:

* automatic stop at the end of the recording period and automatic deletion after a grace period;
* encryption at rest (per-user DPAPI) and the SQLite store;
* a tray icon that is always visible while recording;
* per-application rules that forbid reading specific controls known to react to reads;
* a log of what was handed to MCP clients.

## Recording other people

wintrail is meant for recording your own work. If you consider using it on computers used by others (employees,
colleagues), you need their informed consent and must follow the law and rules that apply to you; this document is not
legal advice.
