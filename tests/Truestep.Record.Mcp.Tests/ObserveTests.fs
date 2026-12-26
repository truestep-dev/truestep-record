module Truestep.Record.Mcp.Tests.ObserveTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Xunit
open Truestep.Record.Schema
open Truestep.Record.Mcp
open Truestep.Record.Mcp.Tests.Fixture

[<Fact>]
let ``events since a seq, filtered by kind`` () =
    use home = new TempHome()
    let text = Observe.events home.Store "" 10L "dialog+,file~" 0
    Assert.Contains("recording " + RecordingId, text)
    Assert.Contains("#16", text)
    Assert.Contains("#19", text)
    Assert.Contains("#30", text)
    Assert.Contains("#48", text)
    Assert.DoesNotContain("#9 ", text)
    Assert.Contains("(#16..#48, 4 events", text)

[<Fact>]
let ``snapshot, digest and recordings`` () =
    use home = new TempHome()
    Assert.Contains("dialogs: none open", Observe.snapshot home.Store "")
    Assert.Contains("dialogs opened: 2", Observe.digest home.Store "" 0L)
    Assert.Contains($"{RecordingId}  2026-12-01 09:00 .. 10:05  53 events", Observe.recordings home.Store)
    Assert.StartsWith("UNKNOWN RECORDING nope", Observe.snapshot home.Store "nope")

[<Fact>]
let ``no recording yet`` () =
    let store = Store.Store(Path.Combine(Path.GetTempPath(), "truestep-record-none-" + Guid.NewGuid().ToString "N"))
    Assert.StartsWith("NO RECORDING", Observe.events store "" 0L "" 0)

[<Fact>]
let ``a half-written last line is ignored`` () =
    use home = new TempHome()
    File.AppendAllText(home.EventsFile, "{\"schemaVersion\":\"0.2\",\"seq\":54,")
    let evs, skipped = home.Store.ReadEvents RecordingId
    Assert.Equal(53, evs.Length)
    Assert.Equal(0, skipped)

[<Fact>]
let ``lines of another major version are skipped and reported`` () =
    use home = new TempHome()
    let line = (sampleLines ()).[0].Replace("\"schemaVersion\":\"0.2\",\"seq\":1", "\"schemaVersion\":\"1.0\",\"seq\":54")
    File.AppendAllText(home.EventsFile, line + "\n")
    Assert.Contains("(1 unreadable lines skipped)", Observe.events home.Store "" 30L "" 0)

[<Fact>]
let ``lineage answers from the recording only, and needs exactly one target`` () =
    let root = Path.Combine(Path.GetTempPath(), "truestep-record-mcp-lineage-" + Guid.NewGuid().ToString "N")
    try
        let dir = Path.Combine(root, "recordings", "rec-20261201-140000-5d2e")
        Directory.CreateDirectory dir |> ignore
        File.Copy(Path.Combine(repoRoot, "samples", "lineage-sample.jsonl"), Path.Combine(dir, "events.jsonl"))
        let store = Store.Store root
        let text = Observe.lineage store "" "請求一覧!B3" 0L "" "en"
        Assert.StartsWith("recording rec-20261201-140000-5d2e", text)
        Assert.Contains("[certain: same clipboard sequence number clip#125]", text)
        Assert.Contains("AI prompt (kind: OCR", text)
        Assert.Contains("← [確実: 同じターン]", Observe.lineage store "" "" 11L "" "ja")
        Assert.StartsWith("NOT FOUND", Observe.lineage store "" "" 0L "e99" "en")
        Assert.StartsWith("LINEAGE needs exactly one target", Observe.lineage store "" "B3" 5L "" "en")
        Assert.StartsWith("LINEAGE needs exactly one target", Observe.lineage store "" "" 0L "" "en")
    finally
        try Directory.Delete(root, true) with _ -> ()

/// Generous bounds: they only matter when something is wrong (a loaded CI host must not make these tests fail).
let private generousSec = 120
let private generous = TimeSpan.FromSeconds(float generousSec)

/// Starts wait_for and returns it once it has read the store at least once without a match, so the event appended
/// next is certainly appended while it waits (no fixed sleep).
let private startWaiting (store: Store.Store) =
    task {
        let polled = TaskCompletionSource()
        let waiting =
            Observe.waitForCore (TimeSpan.FromMilliseconds 250.) (fun () -> polled.TrySetResult() |> ignore) store "" "dialog_open" -1L generousSec CancellationToken.None
        do! polled.Task.WaitAsync generous
        Assert.False(waiting.IsCompleted)
        return waiting
    }

[<Fact>]
let ``wait_for returns the event once it is appended`` () =
    task {
        use home = new TempHome()
        let! waiting = startWaiting home.Store
        let dialog = (sampleLines ()).[15].Replace("\"seq\":16", "\"seq\":54")
        File.AppendAllText(home.EventsFile, dialog + "\n")
        let! text = waiting.WaitAsync generous
        Assert.Contains("#54", text)
        Assert.Contains("dialog+", text)
    }

[<Fact>]
let ``wait_for times out with NOTHING OBSERVED`` () =
    task {
        use home = new TempHome()
        let! text = Observe.waitFor home.Store "" "dialog_open" -1L 1 CancellationToken.None
        Assert.StartsWith("NOTHING OBSERVED matching 'dialog_open' after #53", text)
    }

[<Fact>]
let ``the store and events.jsonl give the same answers`` () =
    use legacy = new TempHome()
    use stored = new StoreHome()
    Assert.True(File.Exists(Path.Combine(stored.Root, "record.db")))
    Assert.False(Directory.Exists(Path.Combine(stored.Root, "recordings")))
    Assert.Equal(Observe.recordings legacy.Store, Observe.recordings stored.Store)
    Assert.Equal(Observe.events legacy.Store "" 10L "dialog+,file~" 0, Observe.events stored.Store "" 10L "dialog+,file~" 0)
    Assert.Equal(Observe.events legacy.Store "" 0L "" 500, Observe.events stored.Store "" 0L "" 500)
    Assert.Equal(Observe.snapshot legacy.Store "", Observe.snapshot stored.Store "")
    Assert.Equal(Observe.digest legacy.Store "" 0L, Observe.digest stored.Store "" 0L)
    Assert.Equal(53L, stored.Store.LastSeq RecordingId)

[<Fact>]
let ``wait_for sees events committed to the store`` () =
    task {
        use home = new StoreHome()
        let! waiting = startWaiting home.Store
        home.Append [ (sampleLines ()).[15].Replace("\"seq\":16", "\"seq\":54") ]
        let! text = waiting.WaitAsync generous
        Assert.Contains("#54", text)
        Assert.Contains("dialog+", text)
    }

[<Fact>]
let ``channel push selects dialogs, hangs and recording state`` () =
    let evs = sampleLines () |> Json.parseJsonl
    let pushed = evs |> List.filter Channels.shouldPush |> List.map (fun e -> e.verb)
    Assert.Equal<string list>([ "recording_state"; "dialog_open"; "recording_state"; "recording_state"; "dialog_open"; "recording_state" ], pushed)
    let content, meta = Channels.message evs.Head.t evs.[15]
    Assert.Contains("dialog+", content)
    Assert.Equal<(string * string) list>([ "seq", "16"; "verb", "dialog_open" ], meta)

[<Fact>]
let ``channel push survives failing iterations and stops only when cancelled`` () =
    task {
        let logs = Collections.Concurrent.ConcurrentQueue<string>()
        let mutable calls = 0
        // completed by the loop's own recovery line, not from inside the 7th step: the loop logs "working again" only
        // after that step has returned, so a signal from the step races with the log (seen under parallel load)
        let recovered = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        let log (line: string) =
            logs.Enqueue line
            if line.Contains "working again" then recovered.TrySetResult() |> ignore
        use cts = new CancellationTokenSource()
        let step () : Task =
            task {
                calls <- calls + 1
                match calls with
                | n when n <= 5 -> raise (IOException $"store busy {n}")
                | 6 -> raise (InvalidOperationException "transport closed")
                | _ -> ()
            }
        let loop =
            Channels.poll (TimeSpan.FromMilliseconds 1.0) (TimeSpan.FromMilliseconds 20.0) (TimeSpan.FromMinutes 5.0) log cts.Token step
        do! recovered.Task.WaitAsync(TimeSpan.FromSeconds 10.0)
        Assert.False(loop.IsCompleted)                              // still running after six failures
        let lines = List.ofSeq logs
        Assert.Equal(2, lines.Length)                               // first failure, then "working again"
        Assert.Contains("store busy 1", lines.[0])
        Assert.Contains("working again after 6 failed attempts", lines.[1])
        cts.Cancel()
        do! loop.WaitAsync(TimeSpan.FromSeconds 10.0)               // ends quietly on cancellation
        Assert.True(loop.IsCompletedSuccessfully)
    }

[<Fact>]
let ``context pack from the recording, with exclusions and a budget`` () =
    use home = new StoreHome()
    let text = Observe.context home.Store "" "fix this error" "error" 120 "apps" 0 "en"
    Assert.StartsWith("# Work context", text)
    Assert.Contains("[user] fix this error", text)
    Assert.Contains("## Request to the AI", text)
    Assert.DoesNotContain("EXCEL.EXE — in front", text) // section excluded
    Assert.Contains("The user left out", text)
    // never a capture of the screen
    Assert.DoesNotContain("foreground window", text.ToLowerInvariant().Replace("foreground application", ""))
    let small = Observe.context home.Store "" "x" "howto" 120 "" 400 "ja"
    Assert.Contains("分量の上限", small)
    Assert.StartsWith("UNKNOWN TEMPLATE", Observe.context home.Store "" "" "nope" 15 "" 0 "en")
    Assert.StartsWith("UNKNOWN LANGUAGE fr.", Observe.context home.Store "" "" "howto" 15 "" 0 "fr")

[<Fact>]
let ``the context tool cannot capture: its description says so and it has no capture parameter`` () =
    let m = typeof<Server.Tools>.GetMethod "context"
    let desc = (m.GetCustomAttributes(typeof<System.ComponentModel.DescriptionAttribute>, false).[0] :?> System.ComponentModel.DescriptionAttribute).Description
    Assert.Contains("can never", desc)
    for p in m.GetParameters() do
        Assert.DoesNotContain("capture", p.Name.ToLowerInvariant())
        Assert.DoesNotContain("value", p.Name.ToLowerInvariant())

[<Fact>]
let ``quality report of the recording`` () =
    use home = new StoreHome()
    let text = Observe.quality home.Store "" "en"
    Assert.StartsWith($"observation quality: {RecordingId}", text)
    Assert.Contains("by app:", text)
    Assert.StartsWith("観測品質:", Observe.quality home.Store RecordingId "ja")
    Assert.StartsWith("UNKNOWN LANGUAGE fr.", Observe.quality home.Store "" "fr")
    Assert.StartsWith("UNKNOWN RECORDING", Observe.quality home.Store "rec-nope" "en")

[<Fact>]
let ``the quality tool is read-only: no parameter but the language and the recording`` () =
    let m = typeof<Server.Tools>.GetMethod "quality"
    Assert.Equal<string list>([ "lang"; "recording" ], m.GetParameters() |> Array.map (fun p -> p.Name) |> List.ofArray)
