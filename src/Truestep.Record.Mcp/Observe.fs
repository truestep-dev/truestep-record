/// The observation tools (pure functions over the store, so they are testable without a protocol).
module Truestep.Record.Mcp.Observe

open System
open System.Threading
open System.Threading.Tasks
open Truestep.Record.Schema
open Truestep.Record.Render
open Truestep.Record.Mcp.Store

let private noRecording (store: Store) =
    $"NO RECORDING found under {store.Root}. Start one with `truestep-record record`."

let private withRecording (store: Store) (recording: string) (f: string -> Event list -> int -> string) =
    match store.Resolve recording with
    | None ->
        if String.IsNullOrEmpty recording then noRecording store
        else
            let known = String.Join(", ", store.List())
            $"UNKNOWN RECORDING {recording}. Known: {known}"
    | Some id ->
        let events, skipped = store.ReadEvents id
        let text = f id events skipped
        if skipped > 0 then text + $"\n({skipped} unreadable lines skipped)" else text

/// Kinds filter: comma-separated verbs ("dialog_open") or text markers ("dialog+", "file~").
let private matchesKinds (kinds: string) =
    match kinds with
    | null
    | "" -> fun (_: Event) -> true
    | k ->
        let set = k.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries) |> Set.ofArray
        fun e -> set.Contains e.verb || set.Contains(TextFormat.marker e)

let events (store: Store) (recording: string) (since: int64) (kinds: string) (budget: int) =
    withRecording store recording (fun id evs _ ->
        let slice = evs |> List.filter (fun e -> e.seq > since && matchesKinds kinds e)
        let label = if since > 0L then Some $"#{since}" else None
        $"recording {id}\n" + TextFormat.render { budget = (if budget > 0 then Some budget else None); since = label } slice)

let snapshot (store: Store) (recording: string) =
    withRecording store recording (fun id evs _ -> TextFormat.renderSnapshot (Snapshot.ofEvents id evs))

let snapshotJson (store: Store) (recording: string) =
    match store.Resolve recording with
    | Some id -> Some(Snapshot.ofEvents id (fst (store.ReadEvents id)))
    | None -> None

let digest (store: Store) (recording: string) (since: int64) =
    withRecording store recording (fun id evs _ ->
        $"recording {id}\n" + Digest.render (evs |> List.filter (fun e -> e.seq > since)))

/// The key for context-pack item ids, derived from the installation's hash key (`key.bin`; read, never created here).
let private idKey (store: Store) =
    let path = IO.Path.Combine(store.Root, "key.bin")
    try
        if IO.File.Exists path then Option.ofObj (Context.ContextPack.IdKey(IO.File.ReadAllBytes path)) else None
    with _ -> None

/// The context pack (docs/context.md) built from the recording only: never a live read of the screen, never values
/// other than those the recording already holds (typed values recorded while the user's value permission was on).
let context (store: Store) (recording: string) (goal: string) (template: string) (minutes: int) (exclude: string) (budget: int) (lang: string) =
    match Context.tryTemplate (if String.IsNullOrWhiteSpace template then "howto" else template) with
    | None -> $"UNKNOWN TEMPLATE {template}. Use one of: howto, error, improve."
    | Some tpl ->
        let parsed =
            if String.IsNullOrWhiteSpace lang then Some(Context.Lang.ofCulture Globalization.CultureInfo.CurrentUICulture)
            else Context.Lang.tryParse lang
        match parsed with
        | None -> $"UNKNOWN LANGUAGE {lang}. Use ja or en."
        | Some l ->
            withRecording store recording (fun id evs skipped ->
                let elements =
                    match store.Reader.ReadElementsJson id with
                    | null -> None
                    | json -> (try Some(Json.deserialize<ElementTable> json) with _ -> None)
                let exclude =
                    (if isNull exclude then "" else exclude).Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
                    |> Set.ofArray
                let pack =
                    Context.build
                        { Context.defaultInput evs with
                            elements = elements
                            goal = goal
                            template = tpl
                            lang = l
                            minutes = max 1 (min minutes (7 * 24 * 60))
                            exclude = exclude
                            budget = (if budget > 0 then Some budget else None)
                            now = Some DateTimeOffset.Now
                            capture = None // never: the server cannot read the screen
                            unreadable = skipped
                            idKey = idKey store }
                pack.markdown.TrimEnd())

/// The observation quality report (docs/quality.md) of a recording: read-only, from its events and element table.
let quality (store: Store) (recording: string) (lang: string) =
    let parsed =
        if String.IsNullOrWhiteSpace lang then Some(Context.Lang.ofCulture Globalization.CultureInfo.CurrentUICulture)
        else Context.Lang.tryParse lang
    match parsed with
    | None -> $"UNKNOWN LANGUAGE {lang}. Use ja or en."
    | Some l ->
        withRecording store recording (fun id events _ ->
            let elements = Quality.parseElements (store.Reader.ReadElementsJson id)
            // unreadable lines: withRecording adds its own note, so the report does not count them again
            let report = Quality.build Quality.defaults l id elements 0 events
            Quality.render { Quality.defaults with maxRowsPerKind = Some 30 } report)

/// Lineage of one target (docs/lineage.md), from the recording only.
let lineage (store: Store) (recording: string) (excel: string) (seq: int64) (ref: string) (lang: string) =
    let lang =
        if String.IsNullOrWhiteSpace lang then Context.Lang.code (Context.Lang.ofCulture Globalization.CultureInfo.CurrentUICulture)
        else lang
    let seq = if seq > 0L then Nullable seq else Nullable()
    let given = [ not (String.IsNullOrWhiteSpace excel); seq.HasValue; not (String.IsNullOrWhiteSpace ref) ] |> List.filter id |> List.length
    if given <> 1 then "LINEAGE needs exactly one target: excel ('Book!Sheet!B3'), seq or ref."
    else
        withRecording store recording (fun id evs _ ->
            let lines = evs |> List.map Json.toJsonLine
            let r = Lineage.LineageQuery.Run(lines, excel, seq, ref, lang, false)
            if r.Ok then $"recording {id}\n" + r.Text.TrimEnd() else "NOT FOUND: " + r.Text)

let recordings (store: Store) =
    match store.Recordings() with
    | [] -> noRecording store
    | infos ->
        let lines =
            infos
            |> List.map (fun r ->
                if r.Events = 0L || not r.First.HasValue || not r.Last.HasValue then
                    $"{r.Id}  (empty)"
                else
                    $"{r.Id}  {r.First.Value:``yyyy-MM-dd HH:mm``} .. {r.Last.Value:``HH:mm``}  {r.Events} events")
        String.Join("\n", lines)

/// `waitFor` with its polling made observable (tests): `afterPoll` runs after every unsuccessful read of the store.
/// The timeout is measured with a monotonic clock (Stopwatch), not wall-clock time.
let waitForCore (poll: TimeSpan) (afterPoll: unit -> unit) (store: Store) (recording: string) (kinds: string) (since: int64) (timeoutSec: int) (ct: CancellationToken) =
    task {
        match store.Resolve recording with
        | None -> return noRecording store
        | Some id ->
            let start = if since >= 0L then since else store.LastSeq id
            let timeout = TimeSpan.FromSeconds(float (max 1 (min timeoutSec 600)))
            let clock = Diagnostics.Stopwatch.StartNew()
            let matches = matchesKinds kinds
            let mutable result = None
            while result.IsNone && clock.Elapsed < timeout && not ct.IsCancellationRequested do
                let hits = fst (store.ReadEventsAfter(id, start)) |> List.filter matches
                if hits.IsEmpty then
                    afterPoll ()
                    do! Task.Delay(poll, ct)
                else
                    result <- Some(TextFormat.render { TextFormat.defaults with since = Some $"#{start}" } hits)
            match result with
            | Some r -> return r
            | None -> return $"NOTHING OBSERVED matching '{kinds}' after #{start} within {timeoutSec}s"
    }

/// Waits until an event matching `kinds` appears after `since` (default: the current end), polling the store.
let waitFor store recording kinds since timeoutSec ct =
    waitForCore (TimeSpan.FromMilliseconds 250.) ignore store recording kinds since timeoutSec ct
