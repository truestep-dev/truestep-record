/// Read-only access to the local recordings, through the same reader as the CLI (Truestep.Record.Store.RecordingReader:
/// the SQLite store and legacy events.jsonl directories; layout: docs/architecture.md, "Storage").
module Truestep.Record.Mcp.Store

open System
open Truestep.Record.Schema
open Truestep.Record.Store

let defaultRoot () = StoreLayout.DefaultRoot()

type Store(root: string, reader: IRecordingReader) =
    new(root: string) = Store(root, RecordingReader root)

    member _.Root = root
    member _.Reader = reader

    /// Recordings (id, number of events, first / last time), oldest first.
    member _.Recordings() = reader.List() |> List.ofSeq

    /// Recording ids, oldest first.
    member _.List() = reader.Ids() |> List.ofSeq

    member this.Resolve(recording: string) =
        match recording with
        | null
        | "" -> reader.Latest() |> Option.ofObj
        | id when reader.Exists id -> Some id
        | _ -> None

    member _.LastSeq(id: string) = reader.LastSeq id

    /// Events with seq > `after`. A partially written last line (a legacy recorder appending) is ignored; events of an
    /// unreadable major version, unparseable lines and stored rows that fail to decrypt are skipped and counted.
    member _.ReadEventsAfter(id: string, after: int64) : Event list * int =
        let lines = reader.ReadEvents(id, after)
        let mutable skipped = lines.Unreadable
        let events =
            lines.Lines
            |> Seq.choose (fun line ->
                try
                    let e = Json.deserialize<Event> line
                    if SchemaVersion.isReadable e.schemaVersion then
                        Some e
                    else
                        skipped <- skipped + 1
                        None
                with _ ->
                    skipped <- skipped + 1
                    None)
            |> Seq.toList
        events, skipped

    /// All complete events of a recording (see ReadEventsAfter).
    member this.ReadEvents(id: string) : Event list * int = this.ReadEventsAfter(id, 0L)
