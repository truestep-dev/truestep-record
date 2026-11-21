# Observation quality report

Some steps of a recording are observed too thinly to be understood or reused later: the clicked element has no
automation id, no name and no path; nothing observable followed a click; an effect was tied to an input only because
it happened shortly after it. These are best fixed while the person who recorded is still at the screen — by doing the
step again, or by placing a `mark` that says what the step was. The quality report lists them.

It is built from a recording's events and its element table only (no schema change, nothing is read from the screen),
and it judges the **observation**, not what any downstream tool would make of it. Tools that turn recordings into
something else make their own judgement (and can be called afterwards, see [`--then`](#cli)).

```text
wintrail report quality [--recording <id>] [--lang ja|en] [--json] [--then <program>] [--then-arg <arg>]...
```

Also: the MCP tool `quality(lang, recording)` (read-only), and the tray app after *Stop recording*.

## What is listed

The input verbs looked at are `click` `double_click` `right_click` `key` `shortcut` `paste` (`copy` and `cut` act on a
selection, not on a target, and are left out).

| Kind (JSON `kind`) | Rule | Hint |
|---|---|---|
| `noHandle` — inputs on an element without an identifying handle | the input's subject is an **Element** and none of `automationId`, `name`, `path` is present (non-blank) on the event, nor `automationId`, `name` or a non-empty `path` on the element's entry in the element table | add a mark here naming what you operated |
| `noEffect` — inputs with no observed effect | no event has `causedBy` = the input's `seq`, except where no effect is expected (below) | repeat this step and wait for the application to react |
| `timeWindowOnly` — effects attributed by time only | an event with `causedBy` whose `causeConfidence` is `timeWindowOnly` | add a mark here saying what this step should do |
| `partialSpan` — spans with many partial events | partial events (`partial: true`) are grouped while consecutive ones are at most 60 s apart; a group is listed when some 60 s window inside it holds 3 or more | repeat the steps of this span more slowly |
| `sourceHealth` — spans with an unhealthy source | from a `source_health` with `Degraded`, `Unavailable` or `Stopped` to the next `source_health` of the same source with `Healthy` or `Disabled` (or the end of the recording). `Disabled` (turned off by the settings) is never a problem | repeat the steps of this span (a source could not see everything) |

**No effect expected** (not listed as `noEffect`):

* `key` without `keys`: a typing or navigation burst (characters, Space, Backspace, arrows, Home / End / PageUp /
  PageDown; see [event-schema.md](event-schema.md#keyboard-facts)). Typing changes a value that is often not read, and
  moving the caret changes nothing observable.
* `key` `Tab` / `Shift+Tab`: moving the focus.
* `shortcut` `Alt+Tab`, `Alt+Shift+Tab`, `Ctrl+Tab`, `Ctrl+Shift+Tab`, `Win+Tab`: switching windows or tabs.
* A `click` followed, as the next input, by a `double_click` on the same element (`subject.ref`) within 1 s: the first
  press of a double click; its effects are attributed to the `double_click`.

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
observation quality: rec-20261201-130000-q4w1  (#1..#30, 30 events, 12 inputs)  9 to check
inputs on an element without an identifying handle (no automation id, name or path): 2
  #4 13:00:02 click e1 Pane (LEDGER.EXE)  >> add a mark here naming what you operated
  #10 13:00:07 click e4 Custom (LEDGER.EXE)  >> add a mark here naming what you operated
inputs with no observed effect: 2
  #8 13:00:05 click e3 Button "Post \"now\"" #btnPost (LEDGER.EXE)  >> repeat this step and wait for the application to react
  #10 13:00:07 click e4 Custom (LEDGER.EXE)  >> repeat this step and wait for the application to react
effects attributed by time only (timeWindowOnly): 2
  #14 13:00:09 clip CF_TEXT <text len=7>  causedBy=#12  >> add a mark here saying what this step should do
  #16 13:00:10 title~ w3 "Saved - Viewer" (explorer.exe)  causedBy=#15  >> add a mark here saying what this step should do
spans with many partial events: 1
  #17..#20 13:00:12-13:00:41 4 partial events in 29s (uia_timeout×4) (LEDGER.EXE)  >> repeat the steps of this span more slowly
spans with a Degraded / Unavailable / Stopped source: 2
  #21..#24 13:00:45-13:00:50 Uia Degraded errors=3 "slow provider" until #24  >> repeat the steps of this span (a source could not see everything)
  #25..#30 13:00:51-13:00:55 Com Unavailable errors=1 "Excel not reachable" until the end of the recording  >> repeat the steps of this span (a source could not see everything)
by app:
  LEDGER.EXE: 22 events, 12 inputs; no handle 2, no effect 2, time-only cause 0, partial 4
  explorer.exe: 1 event, 0 inputs; no handle 0, no effect 0, time-only cause 1, partial 0
```

`--lang ja` gives the same rows with Japanese headings and hints (`観測品質: … 要確認 9 件`). The format is fixed by
golden files (`tests/Wintrail.Render.Tests/golden/quality-*`), over the samples and the fixture
`tests/Wintrail.Render.Tests/fixtures/quality.jsonl`, which has one case of every kind.

## JSON

`--json` prints the report itself (camelCase, absent fields omitted):

```json
{
  "recording": "rec-…", "lang": "en", "firstSeq": 1, "lastSeq": 30, "events": 30, "inputs": 12,
  "toCheck": 9, "unreadable": 0,
  "rows": [
    { "kind": "noHandle", "seq": 4, "t": "2026-12-01T13:00:02+09:00", "app": "LEDGER.EXE",
      "description": "click e1 Pane (LEDGER.EXE)", "hint": "markTarget", "hintText": "add a mark here naming what you operated" },
    { "kind": "partialSpan", "seq": 17, "endSeq": 20, "t": "…", "endT": "…", "app": "LEDGER.EXE", "count": 4, … }
  ],
  "apps": [ { "exe": "LEDGER.EXE", "events": 22, "inputs": 12, "noHandle": 2, "noEffect": 2, "timeWindowOnly": 0, "partial": 4 } ]
}
```

`kind` and `hint` (`markTarget` `repeat` `markEffect` `repeatSlowly` `repeatSpan`) are stable identifiers; `hintText`
and the descriptions of spans follow `--lang`.

## CLI

`wintrail report quality` reports the latest recording unless `--recording <id>` is given; `--lang` defaults to the
UI language. The exit code is 0 whether or not there are rows.

**`--then <program>`** runs an external program after the report is printed, for a tool that wants to look at the
recording next (for example to import it). The program gets the `--then-arg` values (repeatable, in order) and then the
recording id, **each as its own argument**: no shell is involved and nothing is interpolated into a command line, so a
recording id or argument can never become a command. The environment adds `WINTRAIL_HOME` (the data directory) and
`WINTRAIL_RECORDING`. Standard input and output are inherited; `wintrail` returns the program's exit code (1 if it
cannot be started).

```text
wintrail report quality --then mytool --then-arg import --then-arg --from-wintrail
# runs: mytool import --from-wintrail rec-20261201-130000-q4w1
```

The program is whatever the user named on the command line; wintrail does not ship or configure one.

## Tray app

*Stop recording* stops the recording and builds its report (in the tray's language). If it has rows, a balloon says
"観測品質: n 件の要確認" / "Observation quality: n to check"; clicking it, or the menu item *Observation quality: n to
check — open*, writes the report to `%TEMP%\wintrail\wintrail-quality-<id>.txt` and opens it. Like the timeline file,
it holds element names and is deleted on exit, sign-out and *Delete all data*. *Start recording* starts a new recording
and hides the item. The logic (`TrayQuality`, `TrayMenuState`) is in `Wintrail.Tray.Core` and tested on every platform.

## Newer recordings

Events are read with the 0.2 types, which ignore fields they do not know, so recordings with fields added by a later
minor version (for example the uniqueness of an input target, or its state when it was clicked) are reported as before.
Lines of another major version, or lines that cannot be read, are left out and counted (`unreadable`).
