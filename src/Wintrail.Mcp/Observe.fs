/// The observation tools (pure functions over the store, so they are testable without a protocol).
module Wintrail.Mcp.Observe

open System
open System.Threading
open System.Threading.Tasks
open Wintrail.Schema
open Wintrail.Render
open Wintrail.Mcp.Store

let private noRecording (store: Store) =
    $"NO RECORDING found under {store.RecordingsDir}. Start one with `wintrail record`."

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

let recordings (store: Store) =
    match store.List() with
    | [] -> noRecording store
    | ids ->
        let lines =
            ids
            |> List.map (fun id ->
                let evs, _ = store.ReadEvents id
                match evs with
                | [] -> $"{id}  (empty)"
                | first :: _ ->
                    let last = List.last evs
                    $"{id}  {first.t:``yyyy-MM-dd HH:mm``} .. {last.t:``HH:mm``}  {evs.Length} events")
        String.Join("\n", lines)

/// Waits until an event matching `kinds` appears after `since` (default: the current end), polling the file.
let waitFor (store: Store) (recording: string) (kinds: string) (since: int64) (timeoutSec: int) (ct: CancellationToken) =
    task {
        match store.Resolve recording with
        | None -> return noRecording store
        | Some id ->
            let current () = fst (store.ReadEvents id)
            let start =
                if since >= 0L then since
                else current () |> List.tryLast |> Option.map (fun e -> e.seq) |> Option.defaultValue 0L
            let deadline = DateTime.UtcNow.AddSeconds(float (max 1 (min timeoutSec 600)))
            let matches = matchesKinds kinds
            let mutable result = None
            while result.IsNone && DateTime.UtcNow < deadline && not ct.IsCancellationRequested do
                let hits = current () |> List.filter (fun e -> e.seq > start && matches e)
                if hits.IsEmpty then
                    do! Task.Delay(250, ct)
                else
                    result <- Some(TextFormat.render { TextFormat.defaults with since = Some $"#{start}" } hits)
            match result with
            | Some r -> return r
            | None -> return $"NOTHING OBSERVED matching '{kinds}' after #{start} within {timeoutSec}s"
    }
