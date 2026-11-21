/// Optional push of selected events as Claude Code channel notifications (`notifications/claude/channel`).
/// Push is best effort (no delivery confirmation): the pull tools (`events(since)`) are the source of truth.
module Wintrail.Mcp.Channels

open System
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open ModelContextProtocol
open ModelContextProtocol.Server
open Wintrail.Schema
open Wintrail.Render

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

/// Tails the latest recording and pushes matching events, at most `maxPerMinute`.
let run (server: McpServer) (store: Store.Store) (maxPerMinute: int) (log: string -> unit) (ct: CancellationToken) =
    task {
        let mutable recording = store.Resolve null
        let mutable lastSeq =
            match recording with
            | Some id -> store.ReadEvents id |> fst |> List.tryLast |> Option.map (fun e -> e.seq) |> Option.defaultValue 0L
            | None -> 0L
        let sent = Collections.Generic.Queue<DateTime>()
        try
            while not ct.IsCancellationRequested do
                do! Task.Delay(1000, ct)
                let latest = store.Resolve null
                if latest <> recording then
                    recording <- latest
                    lastSeq <- 0L
                match recording with
                | None -> ()
                | Some id ->
                    let evs = store.ReadEvents id |> fst |> List.filter (fun e -> e.seq > lastSeq)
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
        with
        | :? OperationCanceledException -> ()
        | ex -> log $"channel push stopped: {ex.Message}"
    }
