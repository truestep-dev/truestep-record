module Wintrail.Mcp.Tests.Fixture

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

/// A temporary wintrail home with the sample recording.
type TempHome() =
    let root = Path.Combine(Path.GetTempPath(), "wintrail-mcp-test-" + Guid.NewGuid().ToString "N")
    do
        let dir = Path.Combine(root, "recordings", RecordingId)
        Directory.CreateDirectory dir |> ignore
        File.WriteAllLines(Path.Combine(dir, "events.jsonl"), sampleLines ())
    member _.Root = root
    member _.EventsFile = Path.Combine(root, "recordings", RecordingId, "events.jsonl")
    member _.Store = Wintrail.Mcp.Store.Store root
    interface IDisposable with
        member _.Dispose() =
            try Directory.Delete(root, true) with _ -> ()
