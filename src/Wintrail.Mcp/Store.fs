/// Read-only access to the local recordings (layout: see docs/architecture.md, "Storage").
module Wintrail.Mcp.Store

open System
open System.IO
open Wintrail.Schema

let defaultRoot () =
    match Environment.GetEnvironmentVariable "WINTRAIL_HOME" with
    | null
    | "" -> Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.LocalApplicationData, "wintrail")
    | v -> v

type Store(root: string) =
    member _.Root = root
    member _.RecordingsDir = Path.Combine(root, "recordings")

    /// Recording ids, oldest first.
    member this.List() =
        if Directory.Exists this.RecordingsDir then
            Directory.GetDirectories this.RecordingsDir
            |> Array.map Path.GetFileName
            |> Array.sort
            |> Array.toList
        else
            []

    member this.Resolve(recording: string) =
        match recording with
        | null
        | "" -> this.List() |> List.tryLast
        | id when this.List() |> List.contains id -> Some id
        | _ -> None

    member this.EventsFile(id: string) =
        Path.Combine(this.RecordingsDir, id, "events.jsonl")

    /// All complete events of a recording. A partially written last line (the recorder is appending) is ignored;
    /// lines of an unreadable major version are skipped and counted.
    member this.ReadEvents(id: string) : Event list * int =
        let path = this.EventsFile id
        if not (File.Exists path) then
            [], 0
        else
            use fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
            use r = new StreamReader(fs)
            let text = r.ReadToEnd()
            let complete =
                let i = text.LastIndexOf '\n'
                if i < 0 then "" else text.Substring(0, i)
            let mutable skipped = 0
            let events =
                complete.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                |> Array.choose (fun line ->
                    try
                        let e = Json.deserialize<Event> line
                        if SchemaVersion.isReadable e.schemaVersion then Some e
                        else
                            skipped <- skipped + 1
                            None
                    with _ ->
                        skipped <- skipped + 1
                        None)
                |> Array.toList
            events, skipped
