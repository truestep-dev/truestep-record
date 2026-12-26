/// The truestep-record event: one semantic fact observed on the user's own Windows session.
/// JSON shape: see docs/event-schema.md and schema/truestep-record-event.schema.json (kept in sync by tests).
namespace Truestep.Record.Schema

open System
open System.Text.Json.Serialization

/// Version of the recording format. Written into every event (`schemaVersion`).
/// MAJOR changes may break consumers; MINOR changes only add optional fields, verbs, enum cases or payload cases.
[<RequireQualifiedAccess>]
module SchemaVersion =
    [<Literal>]
    let Current = "0.2"

    /// Major part of a "MAJOR.MINOR" version string (None if malformed).
    let major (v: string) =
        match v.Split '.' with
        | [| m; _ |] ->
            match Int32.TryParse m with
            | true, n -> Some n
            | _ -> None
        | _ -> None

    /// True when a reader built for `Current` can read data written as `v` (same major).
    let isReadable (v: string) = major v = major Current

/// Where a fact came from. Several sources can be fused into one event (e.g. WinEvent detects, UIA fills in).
[<RequireQualifiedAccess>]
type Source =
    | WinEvent
    | Uia
    | Msaa
    | Win32
    | Com
    | Clipboard
    | FileSystem
    | Session
    | Shell
    | Wmi
    | Input
    | Browser
    | Ime
    | Recorder

/// UI technology of an application, guessed from window classes and loaded modules.
[<RequireQualifiedAccess>]
type AppTech =
    | Win32
    | Wpf
    | WinForms
    | Vb6
    | Delphi
    | Java
    | Chromium
    | Office
    | Uwp
    | Unknown

/// The process an event belongs to. `exe` is the file name only (never a full path).
type AppInfo =
    { pid: int
      exe: string
      title: string option
      tech: AppTech option }

[<RequireQualifiedAccess>]
type SubjectKind =
    | Window
    | Dialog
    | Element
    | Clipboard
    | File
    | Workbook
    | Sheet
    | Range
    | Session
    | Process
    | Ime
    | Recording
    | Source
    /// One turn of an AI chat (a prompt and its answer), in a browser or a desktop AI app; ref prefix `a` (`a12`).
    | AiTurn

/// What the event is about. `ref` is a short, recording-local reference (`w12` window, `e12` element, `d3` dialog,
/// `t4` browser tab, `a2` AI chat turn);
/// the element table maps it to a durable descriptor.
/// `path`: for Element subjects a FlaUI-XPath-style path relative to the top-level window (see `ElementPath`), e.g.
/// "/Pane[@AutomationId='form']/Edit[@Name='Customer']"; for File / Workbook subjects the file path, with `~` for the
/// user profile directory.
type Subject =
    { kind: SubjectKind
      ref: string option
      /// Recording-local ref of the top-level window (`w…`) or dialog (`d…`) the subject lives in. For a dialog it is the
      /// same ref as the subject of its dialog_open / dialog_close, so a click inside a dialog can be tied to it.
      topLevelRef: string option
      name: string option
      controlType: string option
      automationId: string option
      className: string option
      path: string option
      url: string option
      /// AiTurn subjects: keyed hash (HMAC-SHA256, 32 hex) of the conversation id; absent without a hash key.
      conversationHash: string option
      /// AiTurn subjects: 1-based index of the turn (the n-th prompt) in its conversation.
      turnIndex: int option }

/// One file or image attached to an AI prompt: never its name or contents, only a keyed hash of the name, the size
/// and the modification time; `clipSeq` links a pasted image to the clipboard it came from (set by the recorder).
type AiAttachment =
    { kind: string
      nameHash: string option
      size: int64 option
      mtime: DateTimeOffset option
      clipSeq: int64 option }

/// A value as recorded. Values are NOT read by default; when a value is read it is masked unless the user allowlisted it.
[<RequireQualifiedAccess>]
type ValueRepr =
    /// Shown only for allowlisted apps/controls or non-sensitive UI text (labels, window titles, item status).
    | Text of text: string
    /// The value exists but is hidden. `hash` is a keyed per-installation HMAC (prefix "hmac:"), usable to match
    /// "copied here == pasted there" without content, but only within the same installation. Absent when hashing is
    /// disabled or for password fields. `len` is the primary privacy-preserving check.
    | Masked of valueType: string * len: int * hash: string option
    /// No value (empty cell, empty field).
    | Empty
    /// Value reading is off for this target (the default); only the fact of change is recorded.
    | NotRead

/// How `causedBy` was attributed (strongest first). JSON: "sameElement" | "sameProcess" | "timeWindowOnly".
/// The attribution is heuristic: the latest input in a 2 s window (see docs/architecture.md).
[<RequireQualifiedAccess>]
type CauseConfidence =
    /// The effect is about the element the input was on (e.g. invoke after a click on the same button).
    | [<JsonName "sameElement">] SameElement
    /// Same process as the input.
    | [<JsonName "sameProcess">] SameProcess
    /// Only the time window matched (the process of the input or of the effect is unknown).
    | [<JsonName "timeWindowOnly">] TimeWindowOnly

/// Who acted, as derived by truestep-record (`Actor.derive`). JSON: "user" | "app" | "system"; absent = unknown.
[<RequireQualifiedAccess>]
type Actor =
    | [<JsonName "user">] User
    | [<JsonName "app">] App
    | [<JsonName "system">] System

[<RequireQualifiedAccess>]
type Responsiveness =
    | Responsive
    | Slow
    | NotResponding

[<RequireQualifiedAccess>]
type RecordingState =
    | Started
    | Paused
    | Resumed
    | Stopped

[<RequireQualifiedAccess>]
type HealthState =
    | Healthy
    | Degraded
    | Stopped
    /// The source cannot see anything (not supported here, an API failed).
    | Unavailable
    /// Turned off by the user's settings (no folder for file events, Excel not allowed): not a problem.
    | Disabled

/// The application that owns a dialog (its top-level owner window).
type DialogOwner =
    { pid: int
      exe: string
      title: string option }

/// An Excel range by workbook, sheet and address (`$B$3`), as in the `Excel` payload. On `copy` / `cut`: the range
/// that was copied (the selection at that moment); on `paste`: the selection pasted into; on `clipboard_update`: the
/// range on the clipboard (owner Excel).
type RangeRef =
    { book: string option
      sheet: string option
      address: string option }

/// A screen rectangle in physical screen coordinates, rounded to multiples of 8 pixels.
type ScreenRect =
    { x: int
      y: int
      width: int
      height: int }

/// A top-level window under a screen capture's region at capture time (largest overlap first, at most 3).
/// `exe` is "(not recorded app)" for an application that is not recorded (then nothing else is set).
type CapturedWindow =
    { exe: string
      windowRef: string option
      /// The window title, redacted like every title.
      title: string option
      /// The UI Automation element at the region's centre, when the application is recorded and responsive.
      elementRef: string option }

/// How many elements in the input's scope have the same control type and the same value of one locator, counted when
/// the input happened. `1` = unique, `2` = two or more (counting stops at 2); never 0 (an element that was not found
/// in its own scope is not counted). A locator that was not counted is absent. `scope`: where it was counted —
/// `window` (the whole top-level window or dialog), `container` (the largest ancestor whose subtree was small enough
/// to walk; duplicates outside it are not seen), `page` (the browser probe, in the page), `skipped-large` (inside a
/// list, tree, grid or table: deliberately not counted, no counts). Counts only.
type Uniqueness =
    { automationId: int option
      name: int option
      /// Elements matched by `subject.path` (every step's predicate, sibling indexes ignored); only with scope
      /// `window` or `page`.
      path: int option
      scope: string option }

/// The state of an input's target when the input happened, from cached UI Automation properties (or the DOM): whether
/// it was enabled and on screen, read-only (value elements), the control patterns it offers (names of the
/// `Is…PatternAvailable` properties that were true: `Invoke`, `Value`, `Toggle`, `SelectionItem`, `ExpandCollapse`,
/// `ScrollItem`; patterns are never acquired), and `enabledAt`: when it last became enabled (an `enabled_change` from
/// disabled to enabled of the same element earlier in the recording).
type TargetState =
    { enabled: bool
      /// Absent when it could not be read.
      offscreen: bool option
      readOnly: bool option
      patterns: string list
      enabledAt: DateTimeOffset option }

/// A screen's size in physical pixels, rounded to multiples of 8.
type ScreenSize = { width: int; height: int }

/// Where the recording was made (on `recording_state` Started): the OS version string, the primary screen's DPI, the
/// screens, the UI language (`ja-JP`). No user, machine or path names.
type RecordingEnv =
    { os: string
      dpi: int option
      screens: ScreenSize list
      uiLanguage: string option }

/// Verb-family specific data. `kind` names the family; `verb` (on the event) names the action.
/// See docs/event-schema.md for which verbs use which payload.
[<RequireQualifiedAccess>]
type Payload =
    /// window_show, window_hide, window_destroy, foreground, title_change, window_flash
    | Window of hwnd: string option * ownerRef: string option * modal: bool option
    /// dialog_open, dialog_close. `title`, `buttons` and `text` are UI labels of the dialog (redacted and capped by the
    /// same rules as labels). The cause (click / invoke) is the event's `causedBy`.
    | Dialog of
        title: string option *
        className: string option *
        buttons: string list *
        text: string list *
        owner: DialogOwner option *
        modal: bool option *
        /// `Error` | `Warning` | `Question` | `Information`: the dialog's standard icon, when it could be told
        icon: string option *
        /// The name of the default button (the one Enter presses)
        defaultButton: string option
    /// focus, value_change, name_change, toggle_change, selection_change, expand_change, invoke, itemstatus_change,
    /// enabled_change, structure_change, text_change (UI Automation / WinEvent element events)
    | Element of property: string option * frameworkId: string option
    /// click, double_click, right_click, key, shortcut, paste, copy, cut: the FACT of an input, never key contents.
    /// The verb carries the kind; `keys` is only set for shortcuts (e.g. "Ctrl+S").
    /// `aiTurn`: on a `copy` from an AI chat answer, the `a…` ref of that turn.
    /// Lineage fields (copy / cut / paste only): `clipSeq` = the clipboard sequence number (GetClipboardSequenceNumber)
    /// when the input happened; `via` = "command" when a Paste / Copy / Cut command was invoked from a menu, the
    /// ribbon or a button instead of keys; `range` = the Excel range copied from / pasted into.
    /// Replay facts (clicks, and keys / shortcuts with an element target): `uniqueness` = how many elements share the
    /// target's locators; `target` = the target's state (enabled, offscreen, patterns, …) at that moment.
    | Input of
        keys: string option *
        aiTurn: string option *
        clipSeq: int64 option *
        via: string option *
        range: RangeRef option *
        uniqueness: Uniqueness option *
        target: TargetState option
    /// clipboard_update: formats, size and keyed hash only. `clipSeq` = the clipboard sequence number of this content
    /// (a paste with the same `clipSeq` pasted exactly this); `history` = put back from the clipboard history (Win+V)
    /// rather than copied; `range` = the Excel range on the clipboard (owner Excel).
    | Clipboard of
        formats: string list *
        textLen: int option *
        textHash: string option *
        ownerExe: string option *
        clipSeq: int64 option *
        history: bool option *
        range: RangeRef option
    /// file_created, file_changed, file_deleted, file_renamed (only inside allowlisted folders)
    | File of oldPath: string option * size: int64 option
    /// sheet_change, sheet_activate, workbook_open, workbook_new, workbook_activate, workbook_before_save,
    /// workbook_after_save, workbook_before_close (Excel COM events)
    | Excel of
        book: string option *
        sheet: string option *
        address: string option *
        cells: int64 option *
        areas: int option *
        values: ValueRepr list option *
        hasFormula: bool option *
        saveAsUI: bool option *
        success: bool option
    /// session_lock, session_unlock, remote_connect, remote_disconnect, console_connect, console_disconnect, logoff,
    /// power_suspend, power_resume
    | Session of sessionId: int option
    /// ime_show, ime_hide, ime_change
    | Ime of keyboardLayout: string * imeOpen: bool * conversionMode: string option
    /// app_responsiveness (ping of the target's UI thread)
    | Responsiveness of state: Responsiveness * pingMs: int
    /// process_start, process_exit
    | Process of exitCode: int option
    /// ai_prompt: a prompt sent in an AI chat. `promptKind` is a keyword classification ("ocr", "transcribe",
    /// "translate", "summarize", "table", "extract", "code", "other"); `promptHash` a keyed hash of the prompt text;
    /// `promptText` the text only inside the value window (else NotRead). `site`: the web host, or for a desktop AI app
    /// its executable (e.g. "ChatGPT.exe").
    | AiPrompt of site: string * promptKind: string * promptHash: string option * promptText: ValueRepr * attachments: AiAttachment list
    /// ai_answer: the answer of a turn appeared (finished streaming).
    | AiAnswer of turnIndex: int
    /// mark: a user-placed bookmark in the recording
    | Mark of label: string
    /// recording_state: start / pause / resume / stop of the recording itself; values_on / values_off: the edges of the
    /// user's time-boxed value recording (`since` on values_off: the window's start); `env` on recording_state Started:
    /// where the recording was made
    | Recording of state: RecordingState * reason: string option * since: DateTimeOffset option * env: RecordingEnv option
    /// source_health: subscription state and drop counters of one source ("not seen" vs "nothing happened")
    | SourceHealth of
        source: Source *
        state: HealthState *
        dropped: int64 *
        errors: int64 *
        detail: string option
    /// app_seen: the first event of an application in this recording (subject: Process named after the exe): its
    /// executable's file and product version, bitness (32 / 64) and UI technology. Never a path.
    | AppSeen of exe: string * fileVersion: string option * productVersion: string option * bitness: int option * tech: AppTech option
    /// busy_start / busy_end: the foreground application showed the wait cursor (`wait`) or the "working in background"
    /// cursor (`appstarting`) for at least 300 ms; `durationMs` on busy_end.
    | Busy of cursor: string * durationMs: int option
    /// screen_capture (subject: Process named after the tool). `tool` = the capture tool's exe or "PrintScreen";
    /// `mode`: "region" | "window" | "fullscreen" | "unknown"; `rect` = the captured region; `captured` = the windows
    /// under it; `clipSeq` = the clipboard sequence number of the bitmap it produced; `imageWidth` / `imageHeight` = the
    /// bitmap's size (from its header only, never pixels).
    | ScreenCapture of
        tool: string *
        mode: string *
        rect: ScreenRect option *
        captured: CapturedWindow list *
        clipSeq: int64 option *
        imageWidth: int option *
        imageHeight: int option

/// One normalized event. One JSON object per line in `events.jsonl`.
type Event =
    { schemaVersion: string
      /// Monotonic per recording, starting at 1.
      seq: int64
      /// Local time with offset (ISO 8601).
      t: DateTimeOffset
      /// Recording id ("rec-YYYYMMDD-HHMMSS-xxxx").
      session: string
      /// Sources fused into this event, primary first.
      source: Source list
      app: AppInfo option
      subject: Subject
      /// snake_case action name, e.g. "dialog_open", "sheet_change". Open set: readers must tolerate unknown verbs.
      verb: string
      /// Who acted (derived, see `Actor.derive`); absent = unknown.
      actor: Actor option
      before: ValueRepr option
      after: ValueRepr option
      /// `seq` of the input-family event (click, key, paste, ...) that most likely caused this one. Always an input,
      /// never another effect (star shape: every effect of one click points at that click).
      causedBy: int64 option
      /// How `causedBy` was attributed; present only together with `causedBy`.
      causeConfidence: CauseConfidence option
      /// Number of raw events coalesced into this one (absent = 1).
      count: int option
      /// True when some content could not be read (e.g. UIA timed out); absent = complete.
      partial: bool option
      partialReason: string option
      payload: Payload option }

module Subject =
    let empty kind =
        { kind = kind
          ref = None
          topLevelRef = None
          name = None
          controlType = None
          automationId = None
          className = None
          path = None
          url = None
          conversationHash = None
          turnIndex = None }

module Event =
    /// A minimal event with the current schema version; set the other fields with `{ ev with ... }`.
    let create session seq (t: DateTimeOffset) (source: Source list) (subject: Subject) verb =
        { schemaVersion = SchemaVersion.Current
          seq = seq
          t = t
          session = session
          source = source
          app = None
          subject = subject
          verb = verb
          actor = None
          before = None
          after = None
          causedBy = None
          causeConfidence = None
          count = None
          partial = None
          partialReason = None
          payload = None }

/// Verb names with a fixed meaning. Verbs are an open set; see docs/event-schema.md for the full table.
[<RequireQualifiedAccess>]
module Verbs =
    /// Input facts: the verb carries the kind. Only these can be the target of `causedBy`.
    let input =
        set [ "click"; "double_click"; "right_click"; "key"; "shortcut"; "paste"; "copy"; "cut" ]

    let isInput (verb: string) = input.Contains verb

    /// Acts of the user that are not input facts: they are effects of an input (they can have a `causedBy`), but their
    /// actor is always the user. Sending an AI prompt, taking a screen capture.
    let userActs = set [ "ai_prompt"; "screen_capture" ]

    /// Facts about an application's own state: their actor is the application even when an input caused them (the
    /// wait cursor after a click).
    let appStates = set [ "busy_start"; "busy_end" ]

    /// Facts the recorder states about the recording or an application (not effects of an input: never a `causedBy`).
    let recorderFacts = set [ "app_seen" ]

    /// The recorder's bookkeeping about the recording itself (its state, its sources' health, the value window's edges,
    /// a mark placed through the recorder): written on the recorder's own clock, never an effect of an input.
    let recorderBookkeeping =
        set [ "recording_state"; "source_health"; "values_on"; "values_off"; "mark" ]

    /// Verbs that never get a `causedBy`: the recorder's facts and bookkeeping, and the end of a busy period (the
    /// application finished on its own; its start carries the cause).
    let uncaused = recorderFacts + recorderBookkeeping |> Set.add "busy_end"

    /// Session family (payload Session).
    let session =
        set
            [ "session_lock"
              "session_unlock"
              "remote_connect"
              "remote_disconnect"
              "console_connect"
              "console_disconnect"
              "logoff"
              "power_suspend"
              "power_resume" ]

[<RequireQualifiedAccess>]
module Actor =
    /// Derives who acted, in this order:
    /// 1. input-family verbs, `mark` (a bookmark the user placed) and `Verbs.userActs` (ai_prompt, screen_capture) -> User;
    ///    `Verbs.appStates` (busy_start, busy_end) of an application -> App;
    /// 2. an effect whose cause is in the same process (causeConfidence sameElement / sameProcess) -> User;
    /// 3. session verbs, recording_state, source_health, `Verbs.recorderFacts` (app_seen), and Session / Recording / Source / File subjects -> System;
    /// 4. any other event of an application process -> App;
    /// 5. otherwise unknown (None).
    let derive (verb: string) (subjectKind: SubjectKind) (hasApp: bool) (cause: CauseConfidence option) : Actor option =
        match cause with
        | _ when Verbs.isInput verb || verb = "mark" || Verbs.userActs.Contains verb -> Some Actor.User
        | _ when Verbs.appStates.Contains verb && hasApp -> Some Actor.App
        | Some(CauseConfidence.SameElement | CauseConfidence.SameProcess) -> Some Actor.User
        | _ when
            Verbs.session.Contains verb
            || verb = "recording_state"
            || verb = "source_health"
            || Verbs.recorderFacts.Contains verb
            || (match subjectKind with
                | SubjectKind.Session
                | SubjectKind.Recording
                | SubjectKind.Source
                | SubjectKind.File -> true
                | _ -> false)
            ->
            Some Actor.System
        | _ when hasApp -> Some Actor.App
        | _ -> None

    /// `derive` applied to an event's own fields.
    let ofEvent (e: Event) = derive e.verb e.subject.kind e.app.IsSome e.causeConfidence

    let private names = dict [ Actor.User, "user"; Actor.App, "app"; Actor.System, "system" ]

    /// For non-F# callers (the collector): JSON names in and out; null = unknown.
    let Derive(verb: string, subjectKind: string, hasApp: bool, causeConfidence: string) : string =
        let kind =
            Reflection.FSharpType.GetUnionCases typeof<SubjectKind>
            |> Array.tryFind (fun c -> c.Name = subjectKind)
            |> Option.map (fun c -> Reflection.FSharpValue.MakeUnion(c, [||]) :?> SubjectKind)
        let cause =
            match causeConfidence with
            | "sameElement" -> Some CauseConfidence.SameElement
            | "sameProcess" -> Some CauseConfidence.SameProcess
            | "timeWindowOnly" -> Some CauseConfidence.TimeWindowOnly
            | _ -> None
        match kind with
        | Some k ->
            match derive verb k hasApp cause with
            | Some a -> names.[a]
            | None -> null
        | None -> if Verbs.isInput verb || Verbs.userActs.Contains verb then "user" elif hasApp then "app" else null
