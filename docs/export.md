# Export for process mining

`truestep-record export` turns a recording into an event log that process-mining tools read:

```text
truestep-record export [<id>] --out events.jsonl                       # default: the recording's events, unchanged (JSONL)
                       [--elements elements.json]                # jsonl only: also the element table
truestep-record export [<id>] --format ocel --out log.json             # OCEL 2.0 JSON (object-centric)
truestep-record export [<id>] --format xes  --out log.xes [--case window|day]   # IEEE 1849 XES (one case notion)
                       [--include-recorder]                      # keep recording_state / source_health / app_seen
```

The code is `src/Truestep.Record.Export` (F#, depends on `Truestep.Record.Schema` only; `Export.ocel` / `Export.xes` for F#,
`Exporter.Export` for C#). The CLI reads the events and the element table through the store's reader
(`IRecordingReader`, also legacy `events.jsonl` recordings), so all three formats see the same, decrypted events. The output is fixed by golden files in `tests/Truestep.Record.Export.Tests/golden`.
What an export may contain is in [privacy.md](privacy.md#exports).

## Which events

One exported event per truestep-record event, in recording order, **except** the recorder's own bookkeeping
(`recording_state`, `source_health`, `app_seen`), which is left out unless `--include-recorder` is given. Everything else is kept,
including session events (`session_lock`, `power_suspend`, ...: they explain gaps) and `partial` events.

## OCEL 2.0 (`--format ocel`)

The [OCEL 2.0](https://www.ocel-standard.org/) JSON format: `objectTypes`, `eventTypes`, `objects`, `events`.

### Events

| OCEL | From |
|---|---|
| `id` | `<recording id>#<seq>` (`rec-20261201-090000-7f3a#15`) |
| `type` | `verb` (verbs are an open set; each verb that occurs is declared as an event type) |
| `time` | `t`, ISO 8601 with the recorded offset |
| attributes | `seq`, `actor`, `source` (comma-joined), `subjectKind`, `causedBy`, `causeConfidence`, `count`, `partial`, `partialReason`; `before` / `after` as `<b/a>Kind` (`Text` \| `Masked` \| `Empty` \| `NotRead`), `<b/a>Text` (Text only), `<b/a>ValueType`, `<b/a>Len`, `<b/a>Hash` (Masked only); payload fields that are about the event (`keys`, `property`, `address`, `cells`, `areas`, `hasFormula`, `saveAsUI`, `success`, `size`, `sessionId`, `state`, `pingMs`, `label`, `reason`, IME and source-health fields; replay facts — the same names and types in OCEL and XES: `uniqueAutomationId`, `uniqueName`, `uniquePath`, `uniqueScope`, `targetEnabled`, `targetOffscreen`, `targetReadOnly`, `targetPatterns` (comma-joined), `targetEnabledAt` (time), `icon`, `defaultButton`, `cursor`, `durationMs`, and with `--include-recorder` `os`, `dpi`, `screens`, `screenSizes`, `uiLanguage` and `app_seen`'s `exe`, `fileVersion`, `productVersion`, `bitness`, `tech`) |

Each event type declares exactly the attributes its events use, with their OCEL types (`string`, `integer`, `boolean`).

### Objects and qualifiers

| Object type | Id | Attributes | Related from an event as |
|---|---|---|---|
| `recording` | `recording:<recording id>` | — | `recording` (every event, so events with no other object — `mark`, `session_lock`, `power_suspend`, ... — are kept by tools that drop object-less events, e.g. pm4py) |
| `application` | `application:<exe>` | `exe`, `tech` | `app` (the event's process) |
| `window` | `<recording id>:w…` | `className`, `title` (timed: a new value at each title seen) | `subject`; `in` (the top level of an element) |
| `dialog` | `<recording id>:d…` | `title`, `className`, `buttons`, `text` (newline-joined), `modal` | `subject`; `in` |
| `element` | `<recording id>:e…` = its `durableRef` | `durableRef`, `automationId`, `name`, `controlType`, `className`, `frameworkId`, `path`, `topLevelExe`, `topLevelClassName`, `topLevelTitle` — from the element table, completed from the events | `subject` |
| `file` | `file:<path>` (`~` for the profile) | `path`, `name` | `subject`; `renamed from` (`oldPath`) |
| `workbook` | `workbook:<book name>` | `name`, `path` | `subject`; `workbook` (Excel events in it) |
| `sheet` | `sheet:<book>!<sheet>` | `name`, `workbook` | `subject`; `sheet` |
| `clipboard_item` | `clipboard:<recording id>#clip<clipSeq>` when the clipboard number was recorded, else `clipboard:<textHash>`, else `clipboard:<event id>` | `textHash`, `textLen`, `formats`, `ownerExe`, `clipSeq`, `history` | `subject`; `value before` / `value after` (see below); `clipboard` (copy, paste, capture), `attachment` (AI prompt) |
| `ai_turn` | `<recording id>:a…` | `site`, `app`, `promptKind`, `conversationHash`, `turnIndex` | `subject` (ai_prompt, ai_answer) |
| `interaction` | `interaction:<event id of the input>` | `verb` | `input` / `effect` (see below) |

Object-to-object relationships: window / dialog → application (`app`), element → its window or dialog (`in`; without
a top level → application `app`), window → owner window (`owner`), sheet → workbook (`workbook`), workbook → file
with the same path (`file`), clipboard item → owning application (`owner`).

Static attributes are written at the Unix epoch (`1970-01-01T00:00:00+00:00`), as in the OCEL 2.0 examples.
Recording-local refs are prefixed with the recording id, so logs of several recordings can be merged without clashes;
`application`, `file`, `workbook` and `clipboard_item` ids are not recording-specific on purpose (the same file or
the same copied text across recordings is the same object — hashes match only within one installation).

Range subjects (`sheet_change` on `$B$3`) are not objects: the address is the event attribute `address`, the sheet and
workbook are related. IME, session, process, recording and source subjects are not objects either (`subjectKind`).

### `causedBy`

OCEL 2.0 has no event-to-event relationships. truestep-record's `causedBy` is mapped twice:

1. **Attribute.** Every event with a cause carries `causedBy` = the OCEL id of the input event
   (`rec-…#46`) and `causeConfidence`. Nothing is lost, and a tool can join on it.
2. **`interaction` object** (default on; `Options.interactionObjects`). Each input-family event (`click`, `key`,
   `shortcut`, `paste`, ...) creates one `interaction` object, related to that input with qualifier `input` and to every
   event whose `causedBy` points at it with qualifier `effect`:

   ```text
   click #46 ──input──▶ interaction:rec-…#46 ◀──effect── invoke #47
                                              ◀──effect── dialog_open #48
   ```

   Since `causedBy` is a star (every effect points at the input, never at another effect), one object per input
   represents it exactly. In an object-centric tool, an interaction's lifecycle is "the input and what it caused", so
   questions such as "which clicks led to a dialog", "inputs without any effect (a click on a disabled button)" or "how
   long from a shortcut to the save" become object-centric queries rather than joins.

The confidence stays an event attribute (it belongs to the effect, not to the interaction). The heuristic nature of
`causedBy` (see [event-schema.md](event-schema.md#causality-and-actor)) carries over: `timeWindowOnly` effects are
related like the others, filter on `causeConfidence` if needed.

### Clipboard items and values

A clipboard update with a keyed text hash is the object `clipboard:<hash>`; equal text copied twice is one object. An
event whose `before` / `after` is `Masked` with the **same hash** is related to that item (`value before` /
`value after`): the copied Excel cell, the order field the text was pasted into. This is the "copied here == pasted
there" link of the recording made explicit; it uses only the hashes already recorded, never the text.

### Lineage

The lineage facts of a recording ([lineage.md](lineage.md)) become object-centric relationships:

| From | Qualifier | To |
|---|---|---|
| `copy` / `cut` event | `clipboard` | the clipboard item it produced (the first update after it, same process) |
| `paste` event | `clipboard` | the item with the paste's `clipSeq` |
| `ai_prompt` event | `attachment` | a pasted image's clipboard item, or `file:hash:<nameHash>` (a `file` object with `nameHash`, `size`; pseudonymous) |
| `screen_capture` event | `captured_from` / `clipboard` | the captured windows / the bitmap's item |
| clipboard item | `copied_from` | the AI turn (`aiTurn`), the sheet of the copied range, or the copied element |
| clipboard item | `pasted_to` | the sheet of the pasted range, or the pasted-into element |
| clipboard item, file | `attached_to` | the AI turn |
| clipboard item | `captured_from` | the windows a capture captured |
| `ai_turn` | `answered_by` | the application (browser or AI app) |

Payload fields of these events are event attributes: `clipSeq`, `via`, `aiTurn`, `book` / `sheet` / `address` (range),
`history`, `site`, `promptKind`, `promptHash`, `attachments` (count), `turnIndex`, `tool`, `mode`, `rectX` / `rectY` /
`rectWidth` / `rectHeight`, `imageWidth` / `imageHeight`. Golden: `golden/lineage.ocel.json`.

### Validation

The tests validate the export with a structural validator (`tests/Truestep.Record.Export.Tests/OcelValidator.fs` plus
`ocel/ocel20-structure.schema.json`), written for truestep-record from the text of the OCEL 2.0 specification (section 8):
the four arrays and their shapes, unique type names and ids, declared event / object types, relationships to existing
objects, and attributes declared for their type with a value of the declared type. The "official" JSON schema is not
vendored: ocel-standard.org publishes none, and the copy in common use ships with pm4py (AGPL-3.0).

## XES (`--format xes`)

[IEEE 1849-2016](https://xes-standard.org/) XES with the Concept, Time, Organizational and Lifecycle extensions. XES has
one case notion, chosen with `--case`:

| `--case` | One trace is | Trace id (`concept:name`) |
|---|---|---|
| `window` (default) | a stint in one top-level window: from its `foreground` until the `foreground` of another window. Events before the first foreground form a `…:start` trace. Everything during the stint belongs to it, whatever its process (a dialog opened from the window, a file written by it, but also a session lock while it was in front). Trace attributes `windowRef`, `window` (title), `app`. | `<recording id>:<ref>@<seq of the foreground>` |
| `day` | a local calendar day | `<recording id>:yyyy-MM-dd` |

Which trace an event belongs to follows recording order (`seq`). Within a trace the events are written in **time
order** (`t`; equal times keep recording order), as XES expects: recording order can differ from time order where a
source reports late (Excel's COM events can arrive after events with a later time). The JSONL export and OCEL keep
recording order; OCEL events carry their own `time`, and the format puts no order on them.

Event attributes:

| Key | Value |
|---|---|
| `concept:name` | the activity: verb + subject name (or automation id), `click Save`, `value_change txtCustomer`; the verb alone when the subject has neither |
| `time:timestamp` | `t` |
| `org:resource` | `actor` (`user` / `app` / `system`; absent when unknown) |
| `lifecycle:transition` | `complete` |
| `verb`, `seq`, `subjectKind`, `subjectRef`, `topLevelRef`, `app`, `keys`, `causedBy` (the input's `seq`), `causeConfidence`, `count`, `partial` | as recorded |
| replay facts | the same attributes as in OCEL (above), as recorded ([event-schema.md](event-schema.md#replay-facts)) |

Two classifiers are declared: `Activity` (`concept:name`) and `Verb` (`verb`, coarser). Values (`before` / `after`) are
not part of the XES view; use OCEL for them.

The tests check that the document is well-formed XML (no DTD) with the structure above: the `log` root in the XES
namespace, typed attributes with valid values, declared extension prefixes, `concept:name` and `time:timestamp` on every
event and time order within each trace. No XSD is vendored.

Element refs are written as the element table names them: a web element seen both by UI Automation and by the browser
probe is one object, under its canonical ref, also for events written before the two were matched
([browser.md](browser.md#one-element-identity); with `elements.json`, OCEL and XES alike).
