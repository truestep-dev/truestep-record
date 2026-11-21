/// Observation quality report: which steps of a recording were observed too thinly to be reused later (inputs on
/// elements without an identifying handle, inputs without an observed effect, effects attributed by time only, spans
/// of partial events or of an unhealthy source). Built from a recording's events and element table only; it judges
/// the OBSERVATION, never what a downstream tool would make of it. See docs/quality.md.
///
/// Descriptions of single events are the text-format line (`TextFormat.marker` + `TextFormat.body`), so screen strings
/// are quoted, escaped and cut exactly as in the timeline. The output is fixed by golden tests.
module Wintrail.Render.Quality

open System
open System.Collections.Generic
open System.Globalization
open System.Text
open System.Text.Json.Serialization
open Wintrail.Schema

type Lang = Context.Lang

/// What a row reports. JSON: "noHandle" | "noEffect" | "timeWindowOnly" | "partialSpan" | "sourceHealth".
[<RequireQualifiedAccess>]
type Kind =
    /// An input on an element that has no automation id, no name and no path (event subject and element table).
    | [<JsonName "noHandle">] NoHandle
    /// An input that no event points at through `causedBy` (and that is expected to have an effect).
    | [<JsonName "noEffect">] NoEffect
    /// An effect whose `causeConfidence` is only `timeWindowOnly`.
    | [<JsonName "timeWindowOnly">] TimeWindowOnly
    /// A span with many `partial` events.
    | [<JsonName "partialSpan">] PartialSpan
    /// A span in which a source reported Degraded, Unavailable or Stopped.
    | [<JsonName "sourceHealth">] SourceHealth

/// What the recording user can do about a row. JSON: "markTarget" | "repeat" | "markEffect" | "repeatSlowly" |
/// "repeatSpan".
[<RequireQualifiedAccess>]
type Hint =
    | [<JsonName "markTarget">] MarkTarget
    | [<JsonName "repeat">] Repeat
    | [<JsonName "markEffect">] MarkEffect
    | [<JsonName "repeatSlowly">] RepeatSlowly
    | [<JsonName "repeatSpan">] RepeatSpan

type Row =
    { kind: Kind
      /// The event (or the first event of a span).
      seq: int64
      /// Spans: the last event of the span.
      endSeq: int64 option
      t: DateTimeOffset
      endT: DateTimeOffset option
      app: string option
      /// Spans: number of partial events in the span.
      count: int option
      /// Single events: the text-format line (marker and body, without the time column); spans: a short summary.
      description: string
      hint: Hint
      hintText: string }

type AppSummary =
    { exe: string
      events: int
      inputs: int
      noHandle: int
      noEffect: int
      timeWindowOnly: int
      partial: int }

type Report =
    { recording: string
      lang: string
      firstSeq: int64 option
      lastSeq: int64 option
      events: int
      inputs: int
      /// Number of rows (things to check).
      toCheck: int
      /// Lines that could not be read (left out of the report).
      unreadable: int
      rows: Row list
      apps: AppSummary list }

type Options =
    {
        /// Sliding window for partial events.
        partialWindow: TimeSpan
        /// A span is reported when this many partial events fall into one window.
        partialThreshold: int
        /// Text rendering: at most this many rows per kind (None = all); the rest is counted.
        maxRowsPerKind: int option
    }

let defaults =
    { partialWindow = TimeSpan.FromSeconds 60.
      partialThreshold = 3
      maxRowsPerKind = None }

/// Input verbs the report looks at (`copy` / `cut` are left out: they act on a selection, not on a target).
let inputVerbs = set [ "click"; "double_click"; "right_click"; "key"; "shortcut"; "paste" ]

/// Shortcuts that only move between windows or tabs: no effect is expected to be attributed to them.
let navigationShortcuts = set [ "Alt+Tab"; "Alt+Shift+Tab"; "Ctrl+Tab"; "Ctrl+Shift+Tab"; "Win+Tab" ]

let private inv = CultureInfo.InvariantCulture
let private tr (lang: Lang) (ja: string) (en: string) = match lang with Context.Lang.Ja -> ja | Context.Lang.En -> en
let private hms (t: DateTimeOffset) = t.ToString("HH:mm:ss", inv)

let private present (s: string option) = s |> Option.exists (fun s -> not (String.IsNullOrWhiteSpace s))

let private keysOf (e: Event) =
    match e.payload with
    | Some(Payload.Input(keys, _)) -> keys
    | _ -> None

/// True when the input has an element as its target (clicks always; keys, shortcuts and pastes when the collector
/// knew the focused element).
let private hasTarget (e: Event) = e.subject.kind = SubjectKind.Element

/// True when the target can be identified: an automation id, a name or a non-empty path, on the event or in the
/// element table.
let private hasHandle (table: IReadOnlyDictionary<string, ElementEntry>) (e: Event) =
    let s = e.subject
    let fromTable =
        match s.ref with
        | Some r ->
            match table.TryGetValue r with
            | true, el ->
                let d = el.descriptor
                present d.automationId || present d.name || (d.path |> Option.exists (fun p -> not p.IsEmpty))
            | _ -> false
        | None -> false
    present s.automationId || present s.name || present s.path || fromTable

/// Whether an effect is expected for an input (rule documented in docs/quality.md):
/// typing bursts and navigation keys (`key` without `keys`: characters, Space, Backspace, arrows, Home / End / PageUp /
/// PageDown), Tab / Shift+Tab, and window / tab switching shortcuts are not expected to have an attributed effect.
let expectsEffect (e: Event) =
    match e.verb, keysOf e with
    | "key", None -> false
    | "key", Some("Tab" | "Shift+Tab") -> false
    | "shortcut", Some k when navigationShortcuts.Contains k -> false
    | _ -> true

/// Partial events grouped into spans: consecutive partial events at most `window` apart form one cluster; a cluster is
/// reported when some window of length `window` inside it holds `threshold` or more partial events.
let partialSpans (window: TimeSpan) (threshold: int) (events: Event list) =
    let partials = events |> List.filter (fun e -> e.partial = Some true) |> List.toArray
    let clusters = ResizeArray<Event list>()
    let mutable current: Event list = []
    for e in partials do
        match current with
        | last :: _ when e.t - last.t <= window -> current <- e :: current
        | [] -> current <- [ e ]
        | _ ->
            clusters.Add(List.rev current)
            current <- [ e ]
    if not current.IsEmpty then clusters.Add(List.rev current)
    let densest (c: Event list) =
        let a = List.toArray c
        let mutable best = 0
        let mutable lo = 0
        for hi in 0 .. a.Length - 1 do
            while a.[hi].t - a.[lo].t > window do
                lo <- lo + 1
            best <- max best (hi - lo + 1)
        best
    clusters |> Seq.filter (fun c -> densest c >= max 1 threshold) |> Seq.toList

let private isProblem (state: HealthState) =
    match state with
    | HealthState.Degraded
    | HealthState.Unavailable
    | HealthState.Stopped -> true
    | HealthState.Healthy
    | HealthState.Disabled -> false

/// Spans of an unhealthy source: from a `source_health` with Degraded / Unavailable / Stopped to the next
/// `source_health` of that source with Healthy / Disabled (or the end of the recording; `None` as end event).
let healthSpans (events: Event list) =
    let opened = Dictionary<Source, Event * HealthState list>()
    let spans = ResizeArray<Event * HealthState list * Event option>()
    for e in events do
        match e.payload with
        | Some(Payload.SourceHealth(src, state, _, _, _)) ->
            match opened.TryGetValue src, isProblem state with
            | (true, (start, states)), true -> opened.[src] <- (start, states @ [ state ])
            | (true, (start, states)), false ->
                spans.Add(start, states, Some e)
                opened.Remove src |> ignore
            | (false, _), true -> opened.[src] <- (e, [ state ])
            | (false, _), false -> ()
        | _ -> ()
    for KeyValue(_, (start, states)) in opened do
        spans.Add(start, states, None)
    spans |> Seq.sortBy (fun (s, _, _) -> s.seq) |> Seq.toList

let private hintText (lang: Lang) (h: Hint) =
    match h with
    | Hint.MarkTarget -> tr lang "ここに mark を付けて、操作した対象を書き留める" "add a mark here naming what you operated"
    | Hint.Repeat -> tr lang "この操作をもう一度(アプリの反応を待って)" "repeat this step and wait for the application to react"
    | Hint.MarkEffect -> tr lang "ここに mark を付けて、この操作で起きるはずのことを書き留める" "add a mark here saying what this step should do"
    | Hint.RepeatSlowly -> tr lang "この区間の操作をもう一度、ゆっくり" "repeat the steps of this span more slowly"
    | Hint.RepeatSpan -> tr lang "この区間の操作をもう一度(情報源が一部見えていなかった)" "repeat the steps of this span (a source could not see everything)"

/// The text-format notation of one event, without the time column.
let describe (e: Event) = (TextFormat.marker e + " " + TextFormat.body e).Trim()

let private seconds (span: TimeSpan) = Math.Round(span.TotalSeconds, 1).ToString("0.#", inv)

/// Builds the report. `elements` may be None (then only the events' own subject fields count as handles).
let build (opts: Options) (lang: Lang) (recording: string) (elements: ElementTable option) (unreadable: int) (events: Event list) =
    let table = Dictionary<string, ElementEntry>()
    match elements with
    | Some t ->
        for el in t.elements do
            table.[el.ref] <- el
    | None -> ()
    let row kind (e: Event) hint =
        { kind = kind
          seq = e.seq
          endSeq = None
          t = e.t
          endT = None
          app = e.app |> Option.map (fun a -> a.exe)
          count = None
          description = describe e
          hint = hint
          hintText = hintText lang hint }
    let inputs = events |> List.filter (fun e -> inputVerbs.Contains e.verb)
    let noHandle =
        inputs
        |> List.filter (fun e -> hasTarget e && not (hasHandle table e))
        |> List.map (fun e -> row Kind.NoHandle e Hint.MarkTarget)
    let caused = events |> List.choose (fun e -> e.causedBy) |> HashSet
    // the first press of a double click: a click followed, as the next input, by a double_click on the same target
    // within a second has its effects attributed to the double_click
    let firstOfDouble =
        inputs
        |> List.pairwise
        |> List.choose (fun (a, b) ->
            if a.verb = "click" && b.verb = "double_click" && a.subject.ref = b.subject.ref && b.t - a.t <= TimeSpan.FromSeconds 1. then
                Some a.seq
            else
                None)
        |> set
    let noEffect =
        inputs
        |> List.filter (fun e -> expectsEffect e && not (caused.Contains e.seq) && not (firstOfDouble.Contains e.seq))
        |> List.map (fun e -> row Kind.NoEffect e Hint.Repeat)
    let weak =
        events
        |> List.filter (fun e -> e.causedBy.IsSome && e.causeConfidence = Some CauseConfidence.TimeWindowOnly)
        |> List.map (fun e -> row Kind.TimeWindowOnly e Hint.MarkEffect)
    let partial =
        partialSpans opts.partialWindow opts.partialThreshold events
        |> List.map (fun c ->
            let first = List.head c
            let last = List.last c
            let app =
                c
                |> List.choose (fun e -> e.app |> Option.map (fun a -> a.exe))
                |> List.countBy id
                |> List.sortBy (fun (exe, n) -> -n, exe)
                |> List.tryHead
                |> Option.map fst
            let reasons =
                c
                |> List.map (fun e -> defaultArg e.partialReason "?")
                |> List.countBy id
                |> List.sortBy (fun (r, n) -> -n, r)
                |> List.truncate 3
                |> List.map (fun (r, n) -> (if r = "?" then r else Text.token r) + $"×{n}")
            let dur = seconds (last.t - first.t)
            let reasonText = String.Join(", ", reasons)
            let text =
                tr lang $"{dur} 秒間に partial が {c.Length} 件 ({reasonText})" $"{c.Length} partial events in {dur}s ({reasonText})"
            { kind = Kind.PartialSpan
              seq = first.seq
              endSeq = Some last.seq
              t = first.t
              endT = Some last.t
              app = app
              count = Some c.Length
              description = text
              hint = Hint.RepeatSlowly
              hintText = hintText lang Hint.RepeatSlowly })
    let lastEvent = List.tryLast events
    let health =
        healthSpans events
        |> List.map (fun (start, states, stop) ->
            let endE = match stop with Some s -> Some s | None -> lastEvent
            let states = states |> List.distinct |> List.map string
            let until =
                match stop, endE with
                | Some s, _ -> tr lang $"#{s.seq} で回復" $"until #{s.seq}"
                | None, _ -> tr lang "記録の終わりまで" "until the end of the recording"
            let source =
                match start.payload with
                | Some(Payload.SourceHealth(src, _, _, _, _)) -> string src
                | _ -> "?"
            let detail =
                match start.payload with
                | Some(Payload.SourceHealth(_, _, dropped, errors, d)) ->
                    [ if dropped > 0L then yield $"dropped={dropped}"
                      if errors > 0L then yield $"errors={errors}"
                      yield! Option.toList (Text.quoteOpt d) ]
                | _ -> []
            { kind = Kind.SourceHealth
              seq = start.seq
              endSeq = endE |> Option.map (fun e -> e.seq)
              t = start.t
              endT = endE |> Option.map (fun e -> e.t)
              app = None
              count = None
              description = String.Join(" ", [ source; String.Join("/", states) ] @ detail @ [ until ])
              hint = Hint.RepeatSpan
              hintText = hintText lang Hint.RepeatSpan })
    let rows = noHandle @ noEffect @ weak @ partial @ health
    let countBy kind (exe: string) =
        rows |> List.filter (fun r -> r.kind = kind && r.app = Some exe) |> List.length
    let apps =
        events
        |> List.choose (fun e -> e.app |> Option.map (fun a -> a.exe, e))
        |> List.groupBy fst
        |> List.map (fun (exe, es) ->
            let es = es |> List.map snd
            { exe = exe
              events = es.Length
              inputs = es |> List.filter (fun e -> inputVerbs.Contains e.verb) |> List.length
              noHandle = countBy Kind.NoHandle exe
              noEffect = countBy Kind.NoEffect exe
              timeWindowOnly = countBy Kind.TimeWindowOnly exe
              partial = es |> List.filter (fun e -> e.partial = Some true) |> List.length })
        |> List.sortBy (fun a -> -a.events, a.exe)
    { recording = recording
      lang = Context.Lang.code lang
      firstSeq = events |> List.tryHead |> Option.map (fun e -> e.seq)
      lastSeq = lastEvent |> Option.map (fun e -> e.seq)
      events = events.Length
      inputs = inputs.Length
      toCheck = rows.Length
      unreadable = unreadable
      rows = rows
      apps = apps }

let private heading (lang: Lang) (k: Kind) =
    match k with
    | Kind.NoHandle ->
        tr lang "要素を特定する手がかりが無い入力(automationId・name・path なし)" "inputs on an element without an identifying handle (no automation id, name or path)"
    | Kind.NoEffect -> tr lang "効果が観測されなかった入力" "inputs with no observed effect"
    | Kind.TimeWindowOnly -> tr lang "原因の根拠が時間だけの効果(timeWindowOnly)" "effects attributed by time only (timeWindowOnly)"
    | Kind.PartialSpan -> tr lang "partial の多い区間" "spans with many partial events"
    | Kind.SourceHealth -> tr lang "情報源が Degraded / Unavailable / Stopped だった区間" "spans with a Degraded / Unavailable / Stopped source"

let private plural (word: string) (n: int) = if n = 1 then $"{n} {word}" else $"{n} {word}s"
let private events = plural "event"
let private inputs = plural "input"

let private kinds = [ Kind.NoHandle; Kind.NoEffect; Kind.TimeWindowOnly; Kind.PartialSpan; Kind.SourceHealth ]

/// The report as text: a header, one section per kind with rows (`#seq time description  >> hint`), and one summary
/// line per application.
let render (opts: Options) (r: Report) =
    let lang = (match Context.Lang.tryParse r.lang with Some l -> l | None -> Context.Lang.En)
    let sb = StringBuilder()
    let add (s: string) = sb.Append(s).Append('\n') |> ignore
    let range =
        match r.firstSeq, r.lastSeq with
        | Some a, Some b -> $"#{a}..#{b}, "
        | _ -> ""
    let summary =
        if r.toCheck = 0 then tr lang "要確認なし" "nothing to check"
        else tr lang $"要確認 {r.toCheck} 件" $"{r.toCheck} to check"
    add (tr lang $"観測品質: {r.recording}  ({range}{r.events} イベント、入力 {r.inputs})  {summary}"
            $"observation quality: {r.recording}  ({range}{events r.events}, {inputs r.inputs})  {summary}")
    for k in kinds do
        let rows = r.rows |> List.filter (fun x -> x.kind = k)
        if not rows.IsEmpty then
            add $"{heading lang k}: {rows.Length}"
            let shown = match opts.maxRowsPerKind with Some n -> List.truncate (max 0 n) rows | None -> rows
            for x in shown do
                let head =
                    match x.endSeq, x.endT with
                    | Some e, Some et when e <> x.seq -> $"#{x.seq}..#{e} {hms x.t}-{hms et}"
                    | _ -> $"#{x.seq} {hms x.t}"
                let app =
                    match x.kind, x.app with
                    | (Kind.PartialSpan | Kind.SourceHealth), Some a -> " (" + a + ")"
                    | _ -> ""
                add $"  {head} {x.description}{app}  >> {x.hintText}"
            if shown.Length < rows.Length then
                let more = rows.Length - shown.Length
                add (tr lang $"  … ほか {more} 件" $"  … {more} more")
    if not r.apps.IsEmpty then
        add (tr lang "アプリ別:" "by app:")
        for a in r.apps do
            add (
                tr lang
                    $"  {a.exe}: {a.events} イベント、入力 {a.inputs}; 手がかりなし {a.noHandle}、効果なし {a.noEffect}、時間だけの原因 {a.timeWindowOnly}、partial {a.partial}"
                    $"  {a.exe}: {events a.events}, {inputs a.inputs}; no handle {a.noHandle}, no effect {a.noEffect}, time-only cause {a.timeWindowOnly}, partial {a.partial}"
            )
    if r.unreadable > 0 then
        add (tr lang $"({r.unreadable} 行は読めなかったため除外)" $"({r.unreadable} unreadable lines left out)")
    sb.ToString().TrimEnd()

/// The report as JSON (indented; the `Json.indentedOptions` conventions: camelCase, absent fields omitted).
let toJson (r: Report) = Json.serializeIndented r

/// Lines of a recording: events of a readable major version; anything else is skipped and counted (extra fields that a
/// newer minor version adds are ignored).
let parseLines (lines: string seq) =
    let mutable skipped = 0
    let events =
        lines
        |> Seq.filter (fun l -> not (String.IsNullOrWhiteSpace l))
        |> Seq.choose (fun l ->
            try
                let e = Json.deserialize<Event> l
                if SchemaVersion.isReadable e.schemaVersion then Some e
                else
                    skipped <- skipped + 1
                    None
            with _ ->
                skipped <- skipped + 1
                None)
        |> Seq.toList
    events, skipped

/// An element table from JSON, or None (missing or unreadable).
let parseElements (json: string) =
    if String.IsNullOrWhiteSpace json then None
    else
        try Some(Json.deserialize<ElementTable> json) with _ -> None

// ---- C# entry points -------------------------------------------------------------------------------------------

type QualityResult(report: Report, text: string) =
    member _.Report = report
    member _.Text = text
    member _.Json = toJson report
    /// Number of rows (things to check).
    member _.Count = report.toCheck

type QualityReport =
    /// Builds the report from a recording's JSONL lines and (optionally) its element table JSON. `lang`: "ja" or "en"
    /// (anything else throws ArgumentException). `unreadable`: lines the store could not decrypt, added to the count.
    static member Build(recordingId: string, lines: string seq, elementsJson: string, lang: string, unreadable: int) =
        let l =
            match Context.Lang.tryParse lang with
            | Some l -> l
            | None -> invalidArg "lang" $"unknown language '{lang}' (ja, en)"
        let events, skipped = parseLines lines
        let report = build defaults l recordingId (parseElements elementsJson) (unreadable + skipped) events
        QualityResult(report, render defaults report)
