module Truestep.Record.Mcp.Tests.Fixture

open System
open System.IO

let repoRoot =
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "repository root not found"
        elif File.Exists(Path.Combine(d.FullName, "global.json")) then d.FullName
        else up d.Parent
    up (DirectoryInfo AppContext.BaseDirectory)

let sampleLines () = File.ReadAllLines(Path.Combine(repoRoot, "samples", "events-sample.jsonl"))

[<Literal>]
let RecordingId = "rec-20261201-090000-7f3a"

/// A temporary truestep-record home with the sample recording.
type TempHome() =
    let root = Path.Combine(Path.GetTempPath(), "truestep-record-mcp-test-" + Guid.NewGuid().ToString "N")
    do
        let dir = Path.Combine(root, "recordings", RecordingId)
        Directory.CreateDirectory dir |> ignore
        File.WriteAllLines(Path.Combine(dir, "events.jsonl"), sampleLines ())
    member _.Root = root
    member _.EventsFile = Path.Combine(root, "recordings", RecordingId, "events.jsonl")
    member _.Store = Truestep.Record.Mcp.Store.Store root
    interface IDisposable with
        member _.Dispose() =
            try Directory.Delete(root, true) with _ -> ()

/// The same sample recording, in the SQLite store (record.db) instead of events.jsonl.
type StoreHome() =
    let root = Path.Combine(Path.GetTempPath(), "truestep-record-mcp-store-test-" + Guid.NewGuid().ToString "N")
    let keys = Truestep.Record.Store.DataKeys.ForRoot root
    let append (lines: string seq) =
        use w = Truestep.Record.Store.StoreWriter.Open(root, keys, RecordingId)
        for l in lines do
            w.Add l
    do append (sampleLines ())
    member _.Root = root
    member _.Store = Truestep.Record.Mcp.Store.Store root
    /// Appends events the way a running recorder does (one committed batch).
    member _.Append(lines: string seq) = append lines
    interface IDisposable with
        member _.Dispose() =
            try Directory.Delete(root, true) with _ -> ()
