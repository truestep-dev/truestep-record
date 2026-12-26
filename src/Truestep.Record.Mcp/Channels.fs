/// Optional push of selected events as Claude Code channel notifications (`notifications/claude/channel`).
/// Push is best effort (no delivery confirmation): the pull tools (`events(since)`) are the source of truth.
module Truestep.Record.Mcp.Channels

open System
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open ModelContextProtocol
open ModelContextProtocol.Server
open Truestep.Record.Schema
open Truestep.Record.Render

/// Events worth interrupting for: dialogs, hangs, recording state changes and blind spots.
let shouldPush (e: Event) =
    match e.verb, e.payload with
    | "dialog_open", _ -> true
    | "app_responsiveness", Some(Payload.Responsiveness(Responsiveness.NotResponding, _)) -> true
    | "recording_state", _ -> true
    | "source_health", Some(Payload.SourceHealth(_, state, _, _, _)) -> state = HealthState.Stopped
    | _ -> false

/// Content (1 line) and meta (identifier keys only: Claude Code drops other keys).
let message (t0: DateTimeOffset) (e: Event) =
    let content = TextFormat.line t0 e
    content, [ "seq", string e.seq; "verb", e.verb ]

let send (server: McpServer) (content: string) (meta: (string * string) list) : Task =
    let p = JsonObject()
    p["content"] <- JsonValue.Create content
    let m = JsonObject()
    for (k, v) in meta do
        m[k] <- JsonValue.Create v
    p["meta"] <- m
    server.SendNotificationAsync("notifications/claude/channel", p, McpJsonUtilities.DefaultOptions, CancellationToken.None)

/// Runs `step` every `interval` until `ct` is cancelled. A failing step never ends the loop: the next try waits
/// twice as long as the previous one (up to `maxDelay`), the first failure of a run is logged, then at most one line
/// per `logEvery`, and recovery is logged. Only cancellation stops it.
let poll (interval: TimeSpan) (maxDelay: TimeSpan) (logEvery: TimeSpan) (log: string -> unit) (ct: CancellationToken) (step: unit -> Task) =
    task {
        let mutable failures = 0
        let mutable lastLog = DateTime.MinValue
        let mutable unlogged = 0
        let mutable delay = interval
        while not ct.IsCancellationRequested do
            let! waited =
                task {
                    try
                        do! Task.Delay(delay, ct)
                        return true
                    with :? OperationCanceledException -> return false
                }
            if waited && not ct.IsCancellationRequested then
                let! error =
                    task {
                        try
                            do! step ()
                            return None
                        with
                        | :? OperationCanceledException when ct.IsCancellationRequested -> return None
                        | ex -> return Some ex
                    }
                match error with
                | None when failures = 0 -> ()
                | None ->
                    if not ct.IsCancellationRequested then log $"channel push: working again after {failures} failed attempts"
                    failures <- 0
                    unlogged <- 0
                    lastLog <- DateTime.MinValue
                    delay <- interval
                | Some ex ->
                    failures <- failures + 1
                    let ticks = min maxDelay.Ticks (interval.Ticks * (1L <<< min (failures - 1) 30))
                    delay <- TimeSpan.FromTicks(max ticks interval.Ticks)
                    let now = DateTime.UtcNow
                    if now - lastLog >= logEvery then
                        let more = if unlogged > 0 then $"; {unlogged} more failures since the last report" else ""
                        log $"channel push failed (retry in {delay.TotalSeconds:F0}s{more}): {ex.Message}"
                        lastLog <- now
                        unlogged <- 0
                    else
                        unlogged <- unlogged + 1
    }

/// Tails the latest recording and pushes matching events, at most `maxPerMinute`.
let run (server: McpServer) (store: Store.Store) (maxPerMinute: int) (log: string -> unit) (ct: CancellationToken) =
    let mutable started = false
    let mutable recording = None
    let mutable lastSeq = 0L
    let sent = Collections.Generic.Queue<DateTime>()
    let start () =
        // events already recorded when the server starts are not pushed
        recording <- store.Resolve null
        lastSeq <- (match recording with Some id -> store.LastSeq id | None -> 0L)
        started <- true
    try start () with ex -> log $"channel push: store not readable yet: {ex.Message}"
    let step () : Task =
        task {
            if not started then start ()
            let latest = store.Resolve null
            if latest <> recording then
                recording <- latest
                lastSeq <- 0L
            match recording with
            | None -> ()
            | Some id ->
                let evs = store.ReadEventsAfter(id, lastSeq) |> fst
                match evs with
                | [] -> ()
                | first :: _ ->
                    lastSeq <- (List.last evs).seq
                    for e in evs |> List.filter shouldPush do
                        while sent.Count > 0 && (DateTime.UtcNow - sent.Peek()).TotalSeconds > 60.0 do
                            sent.Dequeue() |> ignore
                        if sent.Count < maxPerMinute then
                            sent.Enqueue DateTime.UtcNow
                            let content, meta = message first.t e
                            do! send server content meta
        }
    poll (TimeSpan.FromSeconds 1.0) (TimeSpan.FromMinutes 1.0) (TimeSpan.FromMinutes 5.0) log ct step
