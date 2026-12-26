/// The event timeline as text: one fact per line, short refs, +/-/~ markers, time relative to the first event.
///
///   events #1..#33  (33 events, 1 coalesced)
///   +0.000 #1  rec       Started  "user started a 5-day diagnosis period"
///   +15.620 #16 dialog+  d1 "Confirm" [Yes, No] "Save this order?" [modal] (SampleOrderApp.exe)  causedBy=#15
///
/// See docs/text-format.md. The output is fixed by golden tests.
module Truestep.Record.Render.TextFormat

open System
open System.Text
open Truestep.Record.Schema

type Options =
    {
        /// Approximate token budget for the whole output (None = unlimited). Omitted events are always counted.
        budget: int option
        /// Optional label of the starting point, e.g. a mark: since m1 "invoice 1 done".
        since: string option
    }

let defaults = { budget = None; since = None }

let private value (v: ValueRepr) =
    match v with
    | ValueRepr.Text t -> Text.quote t
    | ValueRepr.Masked(ty, len, hash) ->
        let h =
            match hash with
            | Some h when h.StartsWith "hmac:" -> " h:" + h.Substring(5, min 4 (h.Length - 5))
            | _ -> ""
        $"<{ty} len={len}{h}>"
    | ValueRepr.Empty -> "<empty>"
    | ValueRepr.NotRead -> "<not read>"

/// Session verbs and the word shown for them.
let private sessionVerbs =
    dict
        [ "session_lock", "Lock"
          "session_unlock", "Unlock"
          "remote_connect", "RemoteConnect"
          "remote_disconnect", "RemoteDisconnect"
          "console_connect", "ConsoleConnect"
          "console_disconnect", "ConsoleDisconnect"
          "logoff", "Logoff"
          "power_suspend", "Suspend"
          "power_resume", "Resume" ]

/// Short marker for a verb (and its payload): "+"/"-" = appeared/disappeared, "~" = changed.
let marker (e: Event) =
    match e.verb, e.payload with
    | "foreground", _ -> "fg"
    | "window_show", _ -> "win+"
    | ("window_hide" | "window_destroy"), _ -> "win-"
    | "title_change", _ -> "title~"
    | "dialog_open", _ -> "dialog+"
    | "dialog_close", _ -> "dialog-"
    | "focus", _ -> "focus"
    | ("value_change" | "name_change" | "toggle_change" | "expand_change" | "enabled_change" | "text_change"), _ -> "~"
    | "itemstatus_change", _ -> "status~"
    | "invoke", _ -> "invoke"
    | "click", _ -> "click"
    | "double_click", _ -> "dblclick"
    | "right_click", _ -> "rclick"
    | "key", _ -> "key"
    | "shortcut", _ -> "keys"
    | ("paste" | "copy" | "cut") as v, _ -> v
    | "clipboard_update", _ -> "clip"
    | "file_created", _ -> "file+"
    | "file_changed", _ -> "file~"
    | "file_deleted", _ -> "file-"
    | "file_renamed", _ -> "file>"
    | "sheet_change", _ -> "cell~"
    | "sheet_activate", _ -> "sheet"
    | "workbook_open", _ -> "book+"
    | "new_workbook", _ -> "book+"
    | "workbook_before_close", _ -> "book-"
    | "workbook_activate", _ -> "book"
    | "workbook_before_save", _ -> "save"
    | "workbook_after_save", _ -> "saved"
    | v, _ when sessionVerbs.ContainsKey v -> "session"
    | ("ime_show" | "ime_hide" | "ime_change"), _ -> "ime"
    | "app_responsiveness", _ -> "ping"
    | "mark", _ -> "mark"
    | "navigate", _ -> "nav"
    | "tab_activate", _ -> "tab"
    | "submit", _ -> "submit"
    | "alert_show", _ -> "alert"
    | "ai_prompt", _ -> "ai>"
    | "ai_answer", _ -> "ai<"
    | "recording_state", _ -> "rec"
    | "app_seen", _ -> "app"
    | "busy_start", _ -> "busy+"
    | "busy_end", _ -> "busy-"
    | "source_health", _ -> "health"
    | v, _ -> v

let private subject (e: Event) =
    let s = e.subject
    match e.payload with
    | Some(Payload.Excel _ | Payload.SourceHealth _) -> "" // the payload names the book/sheet/range or the source
    | _ ->
    [ s.ref
      (match s.kind with
       | SubjectKind.Element -> s.controlType |> Option.map Text.token
       | SubjectKind.AiTurn -> s.turnIndex |> Option.map (fun i -> $"turn {i}")
       | _ -> None)
      Text.quoteOpt s.name
      s.automationId |> Option.map (fun a -> "#" + Text.token a) ]
    |> List.choose id
    |> String.concat " "

/// Dialog buttons: `["Yes", "No"]` (screen text, quoted like every label).
let private buttonList (buttons: string list) =
    "[" + String.Join(", ", buttons |> List.map Text.quote) + "]"

/// A clipboard sequence number (links a paste to the clipboard content it pasted).
let private clip (n: int64) = $"clip#{n}"

/// `'Sheet'!$B$3` (or the book when there is no sheet).
let private rangeText (r: RangeRef) =
    match r.sheet, r.address with
    | Some sh, Some a -> Some(Text.quote sh + "!" + Text.token a)
    | None, Some a -> Some(Text.token a)
    | Some sh, None -> Some(Text.quote sh)
    | None, None -> r.book |> Option.map Text.quote

/// The replay facts of an input, compactly: `uniq(id=1 name=2+ path=1)` (2+ = two or more elements share the value),
/// then the target's state when it is not the plain case: `[disabled]` `[offscreen]` `[readonly]`, its patterns
/// (`{Invoke,Value}`) and `enabled 1.2s before` (when it became enabled before the input).
let replayFacts (t: DateTimeOffset) (uniqueness: Uniqueness option) (target: TargetState option) =
    [ match uniqueness with
      | Some u ->
          let n (label: string) (c: int option) =
              c |> Option.map (fun c -> if c >= 2 then $"{label}=2+" else $"{label}={c}")
          let parts = [ n "id" u.automationId; n "name" u.name; n "path" u.path ] |> List.choose id
          // counted in a container only (the window was too large to walk): duplicates elsewhere are not seen
          let scope =
              match u.scope with
              | Some "container" -> [ "in-container" ]
              | Some "skipped-large" -> [ "not-counted:in-list" ]
              | _ -> []
          let parts = parts @ scope
          if not parts.IsEmpty then yield "uniq(" + String.Join(" ", parts) + ")"
      | None -> ()
      match target with
      | Some s ->
          if not s.enabled then yield "[disabled]"
          if s.offscreen = Some true then yield "[offscreen]"
          if s.readOnly = Some true then yield "[readonly]"
          if not s.patterns.IsEmpty then yield "{" + String.Join(",", s.patterns |> List.map Text.token) + "}"
          match s.enabledAt with
          | Some at when at <= t -> yield sprintf "enabled %.1fs before" (t - at).TotalSeconds
          | _ -> ()
      | None -> () ]

/// `os "…" dpi=144 screens=1920x1080,2560x1440 ja-JP`
let envText (env: RecordingEnv) =
    [ yield "os " + Text.quote env.os
      match env.dpi with
      | Some d -> yield $"dpi={d}"
      | None -> ()
      if not env.screens.IsEmpty then
          yield "screens=" + String.Join(",", env.screens |> List.map (fun s -> $"{s.width}x{s.height}"))
      yield! env.uiLanguage |> Option.map Text.token |> Option.toList ]

let private details (e: Event) =
    match e.payload with
    | Some(Payload.Dialog(_, _, buttons, text, owner, modal, icon, defaultButton)) ->
        [ match icon with
          | Some i -> yield "(" + Text.token i + ")"
          | None -> ()
          yield buttonList buttons
          match defaultButton with
          | Some d -> yield "default " + Text.quote d
          | None -> ()
          for t in List.truncate 2 text do
              yield Text.quote t
          if modal = Some true then yield "[modal]"
          match owner, e.app with
          | Some o, Some a when o.exe = a.exe -> ()
          | Some o, _ -> yield "owner " + o.exe
          | None, _ -> () ]
    | Some(Payload.Input(keys, aiTurn, clipSeq, via, range, uniqueness, target)) ->
        [ yield! Option.toList keys
          if via = Some "command" then yield "(command)"
          yield! range |> Option.bind rangeText |> Option.toList
          match aiTurn with
          | Some a -> yield "from " + Text.token a
          | None -> ()
          yield! clipSeq |> Option.map clip |> Option.toList
          yield! replayFacts e.t uniqueness target ]
    | Some(Payload.AiPrompt(_, kind, _, text, attachments)) -> // the site is the URL shown before
        [ yield Text.token kind
          match text with
          | ValueRepr.Text _ -> yield value text
          | _ -> ()
          for a in List.truncate 3 attachments do
              yield
                "+" + Text.token a.kind
                + (match a.size with
                   | Some b -> "(" + Text.size b + ")"
                   | None -> "")
                + (match a.clipSeq with
                   | Some c -> $" clip#{c}"
                   | None -> "") ]
    | Some(Payload.AiAnswer _) -> []
    | Some(Payload.Clipboard(formats, len, hash, owner, clipSeq, history, range)) ->
        [ yield String.Join("+", formats |> List.truncate 2 |> List.map Text.token)
          match len with
          | Some l -> yield value (ValueRepr.Masked("text", l, hash))
          | None -> ()
          match owner with
          | Some o -> yield "from " + o
          | None -> ()
          yield! range |> Option.bind rangeText |> Option.toList
          if history = Some true then yield "[history]"
          yield! clipSeq |> Option.map clip |> Option.toList ]
    | Some(Payload.ScreenCapture(tool, mode, _, captured, clipSeq, _, _)) ->
        [ yield Text.token tool
          yield Text.token mode
          for w in captured do
              yield "of " + w.exe + (w.title |> Option.map (fun t -> " " + Text.quote t) |> Option.defaultValue "")
          yield! clipSeq |> Option.map clip |> Option.toList ]
    | Some(Payload.File(oldPath, size)) ->
        [ match oldPath with
          | Some o -> yield "from " + Text.quotePath o
          | None -> ()
          match size with
          | Some b -> yield "(" + Text.size b + ")"
          | None -> () ]
    | Some(Payload.Excel(book, sheet, address, cells, _, _, hasFormula, saveAsUI, success)) ->
        [ match sheet, address with
          | Some sh, Some a -> yield Text.quote sh + "!" + Text.token a
          | Some sh, None -> yield Text.quote sh
          | None, Some a -> yield Text.token a
          | None, None -> ()
          match book with
          | Some b when address.IsNone && sheet.IsNone && e.subject.path.IsNone -> yield Text.quote b
          | _ -> ()
          match cells with
          | Some c when c > 1L -> yield $"{c} cells"
          | _ -> ()
          if hasFormula = Some true then yield "=formula"
          if saveAsUI = Some true then yield "[save as]"
          match success with
          | Some false -> yield "FAILED"
          | _ -> () ]
    | Some(Payload.Session _) ->
        match sessionVerbs.TryGetValue e.verb with
        | true, word -> [ word ]
        | _ -> []
    | Some(Payload.Ime(layout, isOpen, _)) -> [ Text.token layout; (if isOpen then "on" else "off") ]
    | Some(Payload.Responsiveness(state, ms)) -> [ sprintf "%A" state; $"{ms}ms" ]
    | Some(Payload.Process(Some code)) -> [ $"exit={code}" ]
    | Some(Payload.Mark label) -> [ Text.quote label ]
    | Some(Payload.Recording(state = state; reason = reason; env = env)) ->
        [ yield sprintf "%A" state
          yield! Option.toList (Text.quoteOpt reason)
          match env with
          | Some env -> yield! envText env
          | None -> () ]
    | Some(Payload.AppSeen(_, fileVersion, productVersion, bitness, tech)) -> // the exe is the subject
        [ match productVersion, fileVersion with
          | Some p, _ -> yield "v" + Text.token p
          | None, Some f -> yield "v" + Text.token f
          | None, None -> ()
          match fileVersion, productVersion with
          | Some f, Some p when f <> p -> yield "file " + Text.token f
          | _ -> ()
          match bitness with
          | Some b -> yield $"{b}-bit"
          | None -> ()
          match tech with
          | Some t -> yield sprintf "%A" t
          | None -> () ]
    | Some(Payload.Busy(cursor, duration)) ->
        [ yield Text.token cursor
          match duration with
          | Some ms -> yield sprintf "%.1fs" (float ms / 1000.0)
          | None -> () ]
    | Some(Payload.SourceHealth(src, state, dropped, errors, detail)) ->
        [ yield sprintf "%A %A" src state
          if dropped > 0L then yield $"dropped={dropped}"
          if errors > 0L then yield $"errors={errors}"
          yield! Option.toList (Text.quoteOpt detail) ]
    // the browser probe's alerts name their live role (alert, status, …)
    | Some(Payload.Element(Some role, _)) when e.verb = "alert_show" -> [ Text.token role ]
    | Some(Payload.Window _)
    | Some(Payload.Element _)
    | Some(Payload.Process None)
    | None -> []

let private change (e: Event) =
    match e.before, e.after with
    | Some b, Some a -> [ value b + " → " + value a ]
    | None, Some a -> [ "→ " + value a ]
    | Some b, None -> [ value b + " →" ]
    | None, None -> []

/// File / workbook path or URL, quoted (`Text.quotePath`). An element's path is shown only when it has neither a name nor an automation id
/// (otherwise ref, control type, name and #automationId identify it more cheaply).
let private path (e: Event) =
    match e.subject.kind, e.subject.path, e.subject.url with
    | SubjectKind.Element, Some _, _ when e.subject.name.IsSome || e.subject.automationId.IsSome -> []
    | (SubjectKind.Element | SubjectKind.Dialog), None, Some _ -> [] // the page's URL: shown on its nav / tab lines
    | _, Some p, _ -> [ Text.quotePath p ]
    | _, None, Some u -> [ Text.quotePath u ]
    | _, None, None -> []

/// One line (without the time column).
let body (e: Event) =
    let parts =
        [ yield subject e
          yield! path e
          yield! details e
          yield! change e
          match e.app with
          | Some a when e.subject.kind <> SubjectKind.Recording && e.verb <> "app_seen" -> yield "(" + a.exe + ")"
          | _ -> ()
          match e.count with
          | Some n -> yield $"x{n}"
          | None -> ()
          match e.partialReason, e.partial with
          | Some r, _ -> yield $"[partial: {Text.token r}]"
          | None, Some true -> yield "[partial]"
          | _ -> ()
          match e.causedBy with
          | Some c -> yield $" causedBy=#{c}"
          | None -> () ]
        |> List.filter (fun s -> s <> "")
    String.Join(" ", parts)

/// One line. `width` pads "+time #seq" so that markers line up within one rendering.
let lineWith (width: int) (t0: DateTimeOffset) (e: Event) =
    let m = marker e
    let head = $"{Text.offset t0 e.t} #{e.seq}"
    $"{head.PadRight width} {m.PadRight 7} {body e}".TrimEnd()

let line t0 e = lineWith 0 t0 e

/// Renders a slice of the timeline. Empty input renders as "NOTHING OBSERVED".
let render (opts: Options) (events: Event list) =
    let since =
        match opts.since with
        | Some s -> " since " + s
        | None -> ""
    match events with
    | [] -> $"events{since}: NOTHING OBSERVED"
    | first :: _ ->
        let last = List.last events
        let coalesced = events |> List.sumBy (fun e -> (defaultArg e.count 1) - 1)
        let header =
            $"events{since}  (#{first.seq}..#{last.seq}, {events.Length} events, {coalesced} coalesced)  t0={first.t:``yyyy-MM-ddTHH:mm:ss.fffzzz``}"
        let budget = defaultArg opts.budget Int32.MaxValue
        let width = events |> List.map (fun e -> (Text.offset first.t e.t).Length + 2 + string(e.seq).Length) |> List.max
        let lines = events |> List.map (lineWith width first.t) |> List.toArray
        let footer shown =
            let omitted = lines.Length - shown
            if omitted = 0 then ""
            else $"\n… {omitted} more events omitted (from #{events.[shown].seq}; raise budget or narrow kinds)"
        // greedy: keep adding lines while the text, including the "omitted" footer, fits the budget
        let sb = StringBuilder(header)
        let mutable shown = 0
        let mutable stop = false
        while not stop && shown < lines.Length do
            let candidate = sb.ToString() + "\n" + lines.[shown] + footer (shown + 1)
            if Text.tokens candidate <= budget then
                sb.Append('\n').Append(lines.[shown]) |> ignore
                shown <- shown + 1
            else
                stop <- true
        sb.Append(footer shown).ToString()

/// Renders an observation snapshot.
let renderSnapshot (s: Snapshot) =
    let sb = StringBuilder()
    let add (x: string) = sb.Append(x).Append('\n') |> ignore
    add $"snapshot {s.session} at #{s.seq}"
    match s.recording with
    | Some r -> add $"recording: %A{r}"
    | None -> ()
    let focus label (f: FocusInfo option) =
        match f with
        | Some f ->
            let app = f.app |> Option.map (fun a -> " (" + a.exe + ")") |> Option.defaultValue ""
            let name = f.subject.name |> Option.map (fun n -> " " + Text.quote n) |> Option.defaultValue ""
            let r = f.subject.ref |> Option.defaultValue (sprintf "%A" f.subject.kind)
            add $"{label}: {r}{name}{app}  @#{f.seq}"
        | None -> add $"{label}: (none)"
    focus "foreground" s.foreground
    focus "focus" s.focus
    if s.dialogs.IsEmpty then
        add "dialogs: none open"
    else
        for d in s.dialogs do
            let caused = d.causedBy |> Option.map (fun c -> $"  causedBy=#{c}") |> Option.defaultValue ""
            let owner = d.owner |> Option.map (fun o -> " (" + o.exe + ")") |> Option.defaultValue ""
            let title = Text.quoteOpt d.title |> Option.defaultValue String.Empty
            add $"dialog+ {d.ref} {title} {buttonList d.buttons}{owner}  opened #{d.openedSeq}{caused}"
    for v in s.values do
        add $"value {v.ref} {value v.value}  @#{v.seq}"
    for p in s.processes |> List.sortBy (fun p -> p.exe) do
        let ping = p.lastPingMs |> Option.map (fun ms -> $" {ms}ms") |> Option.defaultValue ""
        add $"process {p.exe} pid={p.pid} %A{p.responsiveness}{ping}"
    sb.ToString().TrimEnd()

/// Convenience for non-F# callers: renders JSONL lines.
type TextFormatter =
    static member RenderJsonl(lines: string seq, budget: int) =
        render { defaults with budget = (if budget > 0 then Some budget else None) } (Json.parseJsonl lines)
