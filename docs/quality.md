# Observation quality report

Some steps of a recording are observed too thinly to be understood or reused later: the clicked element has no
automation id, no name and no path; nothing observable followed a click; an effect was tied to an input only because
it happened shortly after it. These are best fixed while the person who recorded is still at the screen — by doing the
step again, or by placing a `mark` that says what the step was. The quality report lists them.

It is built from a recording's events and its element table only (no schema change, nothing is read from the screen),
and it judges the **observation**, not what any downstream tool would make of it. Tools that turn recordings into
something else make their own judgement (and can be called afterwards, see [`--then`](#cli)).

```text
truestep-record report quality [--recording <id>] [--lang ja|en] [--json] [--then <program>] [--then-arg <arg>]...
```

Also: the MCP tool `quality(lang, recording)` (read-only), and the tray app after *Stop recording*.

## What is listed

The input verbs looked at are `click` `double_click` `right_click` `key` `shortcut` `paste` (`copy` and `cut` act on a
selection, not on a target, and are left out).

| Kind (JSON `kind`) | Rule | Hint |
|---|---|---|
| `noHandle` — inputs on an element without an identifying handle | the input's subject is an **Element**; none of `automationId`, `name`, `path` is present (non-blank) on the event, nor `automationId`, `name` or a non-empty `path` on the element's entry in the element table; and none of the exceptions below applies | add a mark here naming what you operated |
| `noEffect` — inputs with no observed effect | no event has `causedBy` = the input's `seq`, except where no effect is expected (below) | repeat this step and wait for the application to react |
| `timeWindowOnly` — effects attributed by time only | an event with `causedBy` whose `causeConfidence` is `timeWindowOnly` | add a mark here saying what this step should do |
| `partialSpan` — spans with many partial events | partial events (`partial: true`) are grouped while consecutive ones are at most 60 s apart; a group is listed when some 60 s window inside it holds 3 or more | repeat the steps of this span more slowly |
| `sourceHealth` — spans in which a source had new errors or drops, or could not see | per source, a `source_health` tick whose `errors` or `dropped` counter went up since the previous tick of that source, or whose state is `Unavailable` or `Stopped`, opens (or extends) a span; the next tick without either closes it (or the end of the recording). A `Degraded` state alone does not count: a source stays Degraded after its first error. `Disabled` (turned off by the settings) never counts | repeat the steps of this span (a source could not see everything) |

The recorder's bookkeeping (`source_health`, `recording_state`, `values_on` / `values_off`, `mark`, `app_seen`) is never
an effect: a `causedBy` that an older recorder gave it is ignored by every rule (it is not a time-only effect, and it
does not give its input an effect).

**Identified anyway** (not listed as `noHandle`):

* a typing burst (`key` without `keys`): it goes wherever the focus is;
* an input that an effect with `causeConfidence` `sameElement` or `sameProcess` points at: the effect tells what was
  operated;
* an input on Excel's cell grid (window class `EXCEL7`, on the event or in the element table) or one whose `Input`
  payload carries the Excel `range`: the cell is identified by its range, not by a UI Automation handle.

**No effect expected** (not listed as `noEffect`):

* `key` without `keys`: a typing or navigation burst (characters, Space, Backspace, arrows, Home / End / PageUp /
  PageDown; see [event-schema.md](event-schema.md#keyboard-facts)). Typing changes a value that is often not read, and
  moving the caret changes nothing observable.
* `key` `Tab` / `Shift+Tab` (moving the focus) and `Escape`.
* `shortcut` `Alt+Tab`, `Alt+Shift+Tab`, `Ctrl+Tab`, `Ctrl+Shift+Tab`, `Win+Tab`: switching windows or tabs.
* Caret and selection shortcuts: `Ctrl+`, `Ctrl+Shift+` or `Shift+` with `Left` `Right` `Up` `Down` `Home` `End`
  `PageUp` `PageDown`; `Ctrl+A`; `F2` (edit in place).
* `key` `Enter` / `Delete` on an `Edit` whose values were never read in the recording (no event of that element has a
  `Text`, `Masked` or `Empty` value): what they change cannot be seen. On other elements, or on an Edit whose values
  are read, they are listed.
* An input followed within 2 s by another input on the same element or in the same process that has effects:
  `causedBy` goes to the latest input within 2 s, so the effects may well be this input's. This also covers the first
  press of a double click.

An input can appear in both `noHandle` and `noEffect`. Effects whose application is unknown (a `clipboard_update`) are
listed but counted for no application.

**Per application** a summary line gives the events, inputs, and the number of `noHandle`, `noEffect`,
`timeWindowOnly` rows (by the effect's application) and partial events.

The window (60 s) and threshold (3) are `Quality.defaults`; F# callers can pass other `Options`.

## Text

Rows are grouped by kind; empty kinds are left out. Each row is `#seq time description  >> hint` (spans:
`#first..#last start-end`). The description of a single event is its [timeline line](text-format.md) without the time
column — the same marker, refs, quoting and redaction — so screen text is always quoted data.

```text
observation quality: rec-20261201-130000-q4w1  (#1..#31, 31 events, 12 inputs)  8 to check
inputs on an element without an identifying handle (no automation id, name or path): 1
  #10 13:00:07 click e4 Custom (LEDGER.EXE)  >> add a mark here naming what you operated
inputs with no observed effect: 2
  #8 13:00:05 click e3 Button "Post \"now\"" #btnPost (LEDGER.EXE)  >> repeat this step and wait for the application to react
  #10 13:00:07 click e4 Custom (LEDGER.EXE)  >> repeat this step and wait for the application to react
effects attributed by time only (timeWindowOnly): 2
  #14 13:00:10 clip CF_TEXT <text len=7>  causedBy=#12  >> add a mark here saying what this step should do
  #16 13:00:11 title~ w3 "Saved - Viewer" (explorer.exe)  causedBy=#15  >> add a mark here saying what this step should do
spans with many partial events: 1
  #17..#20 13:00:12-13:00:41 4 partial events in 29s (uia_timeout×4) (LEDGER.EXE)  >> repeat the steps of this span more slowly
spans in which a source had new errors or drops, or was Unavailable / Stopped: 2
  #21..#24 13:00:45-13:00:50 Uia Degraded errors +3 "slow provider" until #24  >> repeat the steps of this span (a source could not see everything)
  #25..#31 13:00:51-13:00:55 Com Unavailable errors +1 "Excel not reachable" until the end of the recording  >> repeat the steps of this span (a source could not see everything)
by app:
  LEDGER.EXE: 22 events, 12 inputs; no handle 1, no effect 2, time-only cause 0, partial 4
  explorer.exe: 1 event, 0 inputs; no handle 0, no effect 0, time-only cause 1, partial 0
```

`--lang ja` gives the same rows with Japanese headings and hints (`観測品質: … 要確認 8 件`). The format is fixed by
golden files (`tests/Truestep.Record.Render.Tests/golden/quality-*`), over the samples and the fixture
`tests/Truestep.Record.Render.Tests/fixtures/quality.jsonl`, which has one case of every kind.

## JSON

`--json` prints the report itself (camelCase, absent fields omitted):

```json
{
  "recording": "rec-…", "lang": "en", "firstSeq": 1, "lastSeq": 31, "events": 31, "inputs": 12,
  "toCheck": 8, "unreadable": 0,
  "rows": [
    { "kind": "noHandle", "seq": 10, "t": "2026-12-01T13:00:07+09:00", "app": "LEDGER.EXE",
      "description": "click e4 Custom (LEDGER.EXE)", "hint": "markTarget", "hintText": "add a mark here naming what you operated" },
    { "kind": "partialSpan", "seq": 17, "endSeq": 20, "t": "…", "endT": "…", "app": "LEDGER.EXE", "count": 4, … }
  ],
  "apps": [ { "exe": "LEDGER.EXE", "events": 22, "inputs": 12, "noHandle": 1, "noEffect": 2, "timeWindowOnly": 0, "partial": 4 } ]
}
```

`kind` and `hint` (`markTarget` `repeat` `markEffect` `repeatSlowly` `repeatSpan`) are stable identifiers; `hintText`
and the descriptions of spans follow `--lang`.

## CLI

`truestep-record report quality` reports the latest recording unless `--recording <id>` is given; `--lang` defaults to the
UI language. The exit code is 0 whether or not there are rows.

**`--then <program>`** runs an external program after the report is printed, for a tool that wants to look at the
recording next (for example to import it).

* `<program>` is an absolute path, or a bare name that truestep-record looks up in `PATH` itself (absolute `PATH` entries
  only, never the current directory; on Windows `.exe` is added to a name without an extension). Relative paths are
  refused.
* Only programs are run: on Windows the file must be an `.exe`; `.bat`, `.cmd`, `.ps1`, `.vbs`, `.js`, `.wsf` and
  similar scripts are refused everywhere, because Windows runs them through an interpreter (cmd.exe, PowerShell,
  Windows Script Host) that would parse the arguments again. A refused program is a usage error (exit code 2) before
  anything is printed.
* The program gets the `--then-arg` values (repeatable, in order) and then the recording id, each as its own argument
  (`ProcessStartInfo.ArgumentList`, no shell), so the recording id is passed as data. The environment adds
  `TRUESTEP_RECORD_HOME` (the data directory) and `TRUESTEP_RECORD_RECORDING`. Standard input and output are inherited; `truestep-record`
  returns the program's exit code (1 if it cannot be started).

```text
truestep-record report quality --then mytool --then-arg import --then-arg --from-truestep-record
# runs: mytool import --from-truestep-record rec-20261201-130000-q4w1
```

The program is whatever the user named on the command line; truestep-record does not ship or configure one.

## Tray app

*Stop recording* stops the recording and builds its report in the tray's language, over the events since the
recording's last start (`recording_state` Started), with at most 20 rows per kind (the rest is counted). If it has
rows, a balloon says "観測品質: n 件の要確認" / "Observation quality: n to check"; clicking it, or the menu item
*Observation quality: n to check — open*, writes the report to `%TEMP%\truestep-record\truestep-record-quality-<id>.txt` and opens
it. Only one such file is kept (older ones are deleted on each write); like the timeline file it holds element names
and is deleted on exit, sign-out and *Delete all data*. *Start recording* starts a new recording and hides the item;
*Delete all data* starts recording again only if it was recording before. The logic (`TrayQuality`, `TrayMenuState`)
is in `Truestep.Record.Tray.Core` and tested on every platform.

## Newer recordings

Events are read with the 0.2 types, which ignore fields they do not know, so recordings with fields added by a later
minor version (for example the uniqueness of an input target, or its state when it was clicked) are reported as before.
Lines of another major version, or lines that cannot be read, are left out and counted (`unreadable`).
