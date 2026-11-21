module Wintrail.Mcp.Tests.ObserveTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Xunit
open Wintrail.Schema
open Wintrail.Mcp
open Wintrail.Mcp.Tests.Fixture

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
    let store = Store.Store(Path.Combine(Path.GetTempPath(), "wintrail-none-" + Guid.NewGuid().ToString "N"))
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
let ``wait_for returns the event once it is appended`` () =
    task {
        use home = new TempHome()
        let waiting = Observe.waitFor home.Store "" "dialog_open" -1L 10 CancellationToken.None
        do! Task.Delay 400
        let dialog = (sampleLines ()).[15].Replace("\"seq\":16", "\"seq\":54")
        File.AppendAllText(home.EventsFile, dialog + "\n")
        let! text = waiting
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
    Assert.True(File.Exists(Path.Combine(stored.Root, "wintrail.db")))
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
        let waiting = Observe.waitFor home.Store "" "dialog_open" -1L 10 CancellationToken.None
        do! Task.Delay 400
        home.Append [ (sampleLines ()).[15].Replace("\"seq\":16", "\"seq\":54") ]
        let! text = waiting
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
