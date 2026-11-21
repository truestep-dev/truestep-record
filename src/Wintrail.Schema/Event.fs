/// The wintrail event: one semantic fact observed on the user's own Windows session.
/// JSON shape: see docs/event-schema.md and schema/wintrail-event.schema.json (kept in sync by tests).
namespace Wintrail.Schema

open System

/// Version of the recording format. Written into every event (`schemaVersion`).
/// MAJOR changes may break consumers; MINOR changes only add optional fields, verbs, enum cases or payload cases.
[<RequireQualifiedAccess>]
module SchemaVersion =
    [<Literal>]
    let Current = "0.1"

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

/// What the event is about. `ref` is a short, recording-local reference (`w12` window, `e12` element, `d3` dialog);
/// the element table maps it to a durable descriptor. Paths use `~` for the user profile directory.
type Subject =
    { kind: SubjectKind
      ref: string option
      name: string option
      controlType: string option
      automationId: string option
      className: string option
      path: string option
      url: string option }

/// A value as recorded. Values are NOT read by default; when a value is read it is masked unless the user allowlisted it.
[<RequireQualifiedAccess>]
type ValueRepr =
    /// Shown only for allowlisted apps/controls or non-sensitive UI text (labels, window titles).
    | Text of text: string
    /// The value exists but is hidden. `hash` is a keyed per-installation HMAC (prefix "hmac:"), usable to match
    /// "copied here == pasted there" without content. Absent when hashing is disabled.
    | Masked of valueType: string * len: int * hash: string option
    /// No value (empty cell, empty field).
    | Empty
    /// Value reading is off for this target (the default); only the fact of change is recorded.
    | NotRead

[<RequireQualifiedAccess>]
type InputKind =
    | Click
    | DoubleClick
    | RightClick
    | Key
    | Shortcut
    | Paste
    | Copy
    | Cut

[<RequireQualifiedAccess>]
type SessionChange =
    | Lock
    | Unlock
    | RemoteConnect
    | RemoteDisconnect
    | ConsoleConnect
    | ConsoleDisconnect
    | Logoff
    | Suspend
    | Resume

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
    | Unavailable

/// Verb-family specific data. `kind` names the family; `verb` (on the event) names the action.
/// See docs/event-schema.md for which verbs use which payload.
[<RequireQualifiedAccess>]
type Payload =
    /// window_show, window_hide, window_destroy, foreground, title_change, window_flash
    | Window of hwnd: string option * ownerRef: string option * modal: bool option
    /// dialog_open, dialog_close. `buttons`/`texts` are UI labels of the dialog (masked by the same rules as values).
    | Dialog of buttons: string list * texts: string list * modal: bool option * ownerExe: string option
    /// focus, value_change, name_change, state_change, selection_change, structure_change
    | Element of property: string option * frameworkId: string option
    /// input: the FACT of a click/key/paste, never key contents. `keys` is only set for shortcuts (e.g. "Ctrl+S").
    | Input of input: InputKind * keys: string option
    /// clipboard_update: formats, size and keyed hash only.
    | Clipboard of formats: string list * textLen: int option * textHash: string option * ownerExe: string option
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
    /// session_change (lock / RDP / sleep)
    | Session of change: SessionChange * sessionId: int option
    /// ime_show, ime_hide, ime_change
    | Ime of keyboardLayout: string * imeOpen: bool * conversionMode: string option
    /// app_responsiveness (ping of the target's UI thread)
    | Responsiveness of state: Responsiveness * pingMs: int
    /// process_start, process_exit
    | Process of exitCode: int option
    /// mark: a user-placed bookmark in the recording
    | Mark of label: string
    /// recording_state: start / pause / resume / stop of the recording itself
    | Recording of state: RecordingState * reason: string option
    /// source_health: subscription state and drop counters of one source ("not seen" vs "nothing happened")
    | SourceHealth of
        source: Source *
        state: HealthState *
        dropped: int64 *
        errors: int64 *
        detail: string option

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
      before: ValueRepr option
      after: ValueRepr option
      /// `seq` of the input event (click / key / paste) that most likely caused this one.
      causedBy: int64 option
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
          name = None
          controlType = None
          automationId = None
          className = None
          path = None
          url = None }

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
          before = None
          after = None
          causedBy = None
          count = None
          partial = None
          partialReason = None
          payload = None }
