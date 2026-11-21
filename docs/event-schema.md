# Event schema

A recording is a directory with `events.jsonl` (one event per line, UTF-8) and, later, `elements.json` (the element
table). The F# types in `src/Wintrail.Schema` are the reference definition; `schema/wintrail-event.schema.json`
(JSON Schema draft 2020-12) describes the same shapes and is kept in sync by tests (enum and payload-case sets are
compared by reflection; every sample and every payload case is validated and round-tripped byte for byte).

Current version: **`schemaVersion` = "0.1"**.

## JSON conventions

* Field names are camelCase. Fields whose value is absent (`None`) are **omitted**, never `null`.
* Unions are objects with an internal tag **`"kind": "<CaseName>"`** and named fields: `{"kind":"Masked","valueType":"number","len":5}`.
* Cases without fields are written as the bare case name: `"NotRead"`, `"Uia"`, `"Office"`.
* Single-case unions are unwrapped: a `DurableRef` is the string `"rec-…:e12"`.
* Times are ISO 8601 local times with offset (`2026-12-01T09:00:04.21+09:00`); fractional seconds have no trailing zeros.
* Text is written as-is (no `\uXXXX` escaping of non-ASCII).

`Wintrail.Schema.Json.options` is the `JsonSerializerOptions` that implements these rules (FSharp.SystemTextJson).

## The event

| Field | Type | |
|---|---|---|
| `schemaVersion` | string | `"MAJOR.MINOR"`; see *Versioning* |
| `seq` | integer ≥ 1 | monotonic within a recording |
| `t` | timestamp | when the fact happened (first report, for fused events) |
| `session` | string | recording id, `rec-YYYYMMDD-HHMMSS-xxxx` |
| `source` | `Source[]` | contributing sources, richest first |
| `app` | `{pid, exe, title?, tech?}` | `exe` is a file name, never a path; `tech` is `AppTech` |
| `subject` | `{kind, ref?, name?, controlType?, automationId?, className?, path?, url?}` | what the event is about |
| `verb` | string | snake_case action (open set, see below) |
| `before`, `after` | `ValueRepr` | for changes |
| `causedBy` | integer | `seq` of the input event that most likely caused this one |
| `count` | integer ≥ 2 | raw events coalesced into this one (absent = 1) |
| `partial` | `true` | some content could not be read (absent = complete) |
| `partialReason` | string | e.g. `uia_timeout`, `com_0x80010001` |
| `payload` | `Payload` | verb-family data |

Enumerations (fieldless unions):

* `Source`: `WinEvent` `Uia` `Msaa` `Win32` `Com` `Clipboard` `FileSystem` `Session` `Shell` `Wmi` `Input` `Browser` `Ime` `Recorder`
* `AppTech`: `Win32` `Wpf` `WinForms` `Vb6` `Delphi` `Java` `Chromium` `Office` `Uwp` `Unknown`
* `SubjectKind`: `Window` `Dialog` `Element` `Clipboard` `File` `Workbook` `Sheet` `Range` `Session` `Process` `Ime` `Recording` `Source`

`subject.ref` is a short, recording-local reference: `w…` window, `e…` element, `d…` dialog. `subject.path` uses `~`
for the user profile directory. `subject.url` never contains a query string or fragment.

### `ValueRepr`

| JSON | Meaning |
|---|---|
| `"NotRead"` | the value was not read (the default) |
| `"Empty"` | empty field / cell |
| `{"kind":"Masked","valueType":"string","len":12,"hash":"hmac:…"}` | read but hidden; `hash` (optional) is a keyed HMAC, equal values give equal hashes within one installation |
| `{"kind":"Text","text":"…"}` | text, only for applications the user allowlisted for values, or non-sensitive UI labels |

### Verbs and payloads

`payload.kind` names the verb family. Verbs are an open set; the ones written today:

| Payload `kind` | Fields | Verbs |
|---|---|---|
| `Window` | `hwnd?`, `ownerRef?`, `modal?` | `window_show` `window_hide` `window_destroy` `foreground` `title_change` `window_flash` |
| `Dialog` | `buttons[]`, `texts[]`, `modal?`, `ownerExe?` | `dialog_open` `dialog_close` |
| `Element` | `property?`, `frameworkId?` | `focus` `value_change` `name_change` `state_change` `selection_change` `structure_change` |
| `Input` | `input` (`Click` `DoubleClick` `RightClick` `Key` `Shortcut` `Paste` `Copy` `Cut`), `keys?` (shortcuts only) | `input` |
| `Clipboard` | `formats[]`, `textLen?`, `textHash?`, `ownerExe?` | `clipboard_update` |
| `File` | `oldPath?`, `size?` | `file_created` `file_changed` `file_deleted` `file_renamed` |
| `Excel` | `book?` `sheet?` `address?` `cells?` `areas?` `values?` `hasFormula?` `saveAsUI?` `success?` | `sheet_change` `sheet_activate` `workbook_open` `new_workbook` `workbook_activate` `workbook_before_save` `workbook_after_save` `workbook_before_close` … (Excel AppEvents in snake_case) |
| `Session` | `change` (`Lock` `Unlock` `RemoteConnect` `RemoteDisconnect` `ConsoleConnect` `ConsoleDisconnect` `Logoff` `Suspend` `Resume`), `sessionId?` | `session_change` |
| `Ime` | `keyboardLayout`, `imeOpen`, `conversionMode?` | `ime_show` `ime_hide` `ime_change` |
| `Responsiveness` | `state` (`Responsive` `Slow` `NotResponding`), `pingMs` | `app_responsiveness` |
| `Process` | `exitCode?` | `process_start` `process_exit` |
| `Mark` | `label` | `mark` |
| `Recording` | `state` (`Started` `Paused` `Resumed` `Stopped`), `reason?` | `recording_state` |
| `SourceHealth` | `source`, `state` (`Healthy` `Degraded` `Stopped` `Unavailable`), `dropped`, `errors`, `detail?` | `source_health` |

### Example

An Excel cell change, value masked:

```json
{
  "schemaVersion": "0.1",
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
  "schemaVersion": "0.1",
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
  "causedBy": 15,
  "payload": {
    "kind": "Dialog",
    "buttons": [
      "Yes",
      "No"
    ],
    "texts": [
      "Save this order?"
    ],
    "modal": true,
    "ownerExe": "SampleOrderApp.exe"
  }
}
```

More: [samples/events-sample.jsonl](../samples/events-sample.jsonl).

## Element table (durable element references)

`subject.ref` (`e12`) is only meaningful inside one recording. To refer to an element *across* recordings — to find it
again later, or to generate something that acts on it — use the element table, `elements.json`:

```json
{
  "schemaVersion": "0.1",
  "recordingId": "rec-20261201-090000-7f3a",
  "elements": [
    {
      "ref": "e12",
      "durableRef": "rec-20261201-090000-7f3a:e12",
      "descriptor": {
        "automationId": "txtCustomer",
        "controlType": "Edit",
        "className": "TextBox",
        "frameworkId": "WPF",
        "path": [
          { "controlType": "Window", "name": "Order entry - SampleOrderApp" },
          { "controlType": "Edit", "automationId": "txtCustomer" }
        ],
        "topLevel": { "exe": "SampleOrderApp.exe", "className": "HwndWrapper[SampleOrderApp]", "title": "Order entry - SampleOrderApp" }
      },
      "firstSeq": 11,
      "lastSeq": 13
    }
  ]
}
```

* **`durableRef`** = `"<recordingId>:<ref>"` is the provenance: which observation this element came from. It is globally
  unique (recording ids contain no `:`; split at the last `:`).
* **`descriptor`** is how to find the element again. Match in this order of strength: `automationId` (+ `controlType`),
  then `name` + `controlType`, then `className`, then `path` (control view, from the top-level window down; `index`
  appears only when needed to disambiguate same-type siblings). Every field except `topLevel.exe` may be missing —
  legacy applications often have neither an automation id nor a name.
* `topLevel` identifies the application window (`exe` file name, window class, title at first sight).
* Within one recording, the collector keeps a ref stable per element (UIA runtime id first, then
  `(controlType, automationId, name, parent, sibling index)`).

The element table is defined and tested; the collector will start writing it when the UIA source is ported.

## Observation snapshot

`Snapshot.ofEvents` folds events into the current state (`$defs/snapshot` in the JSON Schema): `recording` state,
`foreground` and `focus` (`{app?, subject, seq}`), open `dialogs` (`{ref, title?, className?, buttons, ownerExe?,
openedSeq, causedBy?}`; removed on `dialog_close` / `window_destroy`), and `processes` with their last
responsiveness. The fold is pure and deterministic: the same events always give the same snapshot.

## Versioning

`schemaVersion` is `"MAJOR.MINOR"`, written into every event and into `elements.json`.

* **MINOR** changes are additive: new optional fields, new verbs, new enum values, new payload cases.
* **MAJOR** changes may rename, remove or re-type anything.
* `SchemaVersion.isReadable v` is true when `v` has the same major as the reader. Readers skip (and report) lines of
  another major version; the MCP server does this.
* The JSON Schema's `$id` carries the version (`urn:wintrail:schema:event:0.1`) and describes exactly that version
  (`additionalProperties: false`), so it is suitable for validating what *this* version writes.

### Stability promises

* **Before 1.0 (now):** the 0.x line is pre-alpha. A 0.MINOR bump *may* still change shapes; every such change is
  listed in the release notes and the JSON Schema is updated in the same commit. Field names, the JSON conventions
  above, `durableRef` syntax and the descriptor matching order are intended to stay.
* **From 1.0:** within a major version, a reader built for `1.n` reads every `1.m` file. Readers must ignore fields they
  do not know and treat unknown verbs as opaque; unknown payload `kind`s and enum values must be tolerated by readers
  that do not deserialize them into closed types.
* The text format ([text-format.md](text-format.md)) is a separate, looser contract: it is meant for language models and
  may change between minor versions (changes are visible in the golden files).

## Depending on `Wintrail.Schema`

Other tools (for example a program that turns recordings into automation definitions) can reference the
`Wintrail.Schema` assembly instead of re-declaring the shapes:

```fsharp
open Wintrail.Schema
let events = System.IO.File.ReadLines path |> Json.parseJsonl          // Event list
let table  = Json.deserialize<ElementTable> (System.IO.File.ReadAllText elementsPath)
for e in events do
    match e.payload, e.subject.ref |> Option.bind (fun r -> ElementTable.tryFind r table) with
    | Some (Payload.Input (InputKind.Click, _)), Some el -> printfn "click %s" (DurableRef.value el.durableRef)
    | _ -> ()
```

* All unions carry `[<RequireQualifiedAccess>]` (`Payload.Dialog`, `SubjectKind.Dialog`, `Source.Uia`), so adding a case
  in a minor version does not change name resolution in consumer code — but F# `match` warnings will point at new
  cases, which is intended.
* Check `SchemaVersion.isReadable e.schemaVersion` (or the recording's first line) before relying on a file.
* The assembly is pure F# on `net10.0` with one dependency (FSharp.SystemTextJson); it does not reference any Windows
  or collector code.
