/// Observation quality report (docs/quality.md): golden files over the samples and a fixture with every problem kind.
/// To accept an intended change: TRUESTEP_RECORD_UPDATE_GOLDEN=1 dotnet test, then review the diff of golden/quality-*.
module Truestep.Record.Render.Tests.QualityTests

open System
open System.IO
open Xunit
open Truestep.Record.Schema
open Truestep.Record.Render

let private repoRoot =
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "repository root not found"
        elif File.Exists(Path.Combine(d.FullName, "global.json")) then d.FullName
        else up d.Parent
    up (DirectoryInfo AppContext.BaseDirectory)

let private goldenDir = Path.Combine(repoRoot, "tests", "Truestep.Record.Render.Tests", "golden")
let private fixtures = Path.Combine(repoRoot, "tests", "Truestep.Record.Render.Tests", "fixtures")

let private golden (name: string) (actual: string) =
    let path = Path.Combine(goldenDir, name)
    let actual = actual.Replace("\r\n", "\n").TrimEnd() + "\n"
    if Environment.GetEnvironmentVariable "TRUESTEP_RECORD_UPDATE_GOLDEN" = "1" || not (File.Exists path) then
        File.WriteAllText(path, actual)
    let expected = File.ReadAllText(path).Replace("\r\n", "\n")
    Assert.Equal(expected, actual)

let private report (lang: string) (eventsPath: string) (elementsPath: string option) =
    let lines = File.ReadAllLines eventsPath
    let elements = elementsPath |> Option.map File.ReadAllText |> Option.defaultValue null
    let id = (Json.deserialize<Event> lines.[0]).session
    Quality.QualityReport.Build(id, lines, elements, lang, 0)

let private fixture lang =
    report lang (Path.Combine(fixtures, "quality.jsonl")) (Some(Path.Combine(fixtures, "quality-elements.json")))

let private sample lang =
    report lang (Path.Combine(repoRoot, "samples", "events-sample.jsonl")) (Some(Path.Combine(repoRoot, "samples", "elements-sample.json")))

let private browser lang =
    report lang (Path.Combine(repoRoot, "samples", "browser-sample.jsonl")) None

[<Fact>]
let ``quality of the fixture (en)`` () = golden "quality-fixture-en.txt" (fixture "en").Text

[<Fact>]
let ``quality of the fixture (ja)`` () = golden "quality-fixture-ja.txt" (fixture "ja").Text

[<Fact>]
let ``quality of the fixture (JSON)`` () = golden "quality-fixture.json" (fixture "en").Json

[<Fact>]
let ``quality of the sample recording (en, ja, JSON)`` () =
    golden "quality-sample-en.txt" (sample "en").Text
    golden "quality-sample-ja.txt" (sample "ja").Text
    golden "quality-sample.json" (sample "en").Json

[<Fact>]
let ``quality of the browser sample`` () =
    golden "quality-browser-en.txt" (browser "en").Text

[<Fact>]
let ``every problem kind is found in the fixture, and only where expected`` () =
    let r = (fixture "en").Report
    let seqs kind = r.rows |> List.filter (fun x -> x.kind = kind) |> List.map (fun x -> x.seq)
    // #4 has no handle but a sameElement effect (its focus) tells what it was; #28 has none on the event but a name in
    // the element table
    Assert.Equal<int64 list>([ 10L ], seqs Quality.Kind.NoHandle)
    // #6 typing, #7 Tab, #9 Alt+Tab and #11 (the first press of the double click #12) expect no effect
    Assert.Equal<int64 list>([ 8L; 10L ], seqs Quality.Kind.NoEffect)
    Assert.Equal<int64 list>([ 14L; 16L ], seqs Quality.Kind.TimeWindowOnly)
    Assert.Equal<int64 list>([ 17L ], seqs Quality.Kind.PartialSpan)
    // #21 errors went up (closed by #24, no new errors); #25 Unavailable to the end; #30 still Degraded, no new errors
    Assert.Equal<int64 list>([ 21L; 25L ], seqs Quality.Kind.SourceHealth)
    let health = r.rows |> List.filter (fun x -> x.kind = Quality.Kind.SourceHealth)
    Assert.Equal<int64 option list>([ Some 24L; Some 31L ], health |> List.map (fun x -> x.endSeq))
    Assert.Equal(8, r.toCheck)

[<Fact>]
let ``fields of a later minor version are ignored`` () =
    // #8 carries `uniqueness`, `subject.enabled` and `payload.target`, which 0.2 does not define
    let line = File.ReadAllLines(Path.Combine(fixtures, "quality.jsonl")).[7]
    Assert.Contains("\"uniqueness\"", line)
    let events, skipped = Quality.parseLines [ line ]
    Assert.Equal(0, skipped)
    Assert.Equal(8L, (List.exactlyOne events).seq)

[<Fact>]
let ``partial spans need the threshold inside one window`` () =
    let at (s: float) seq =
        { Event.create "rec-x" seq (DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours 9.).AddSeconds s) [ Source.Uia ] (Subject.empty SubjectKind.Element) "focus" with
            partial = Some true }
    let w = TimeSpan.FromSeconds 60.
    // three partials, each 50 s apart: one cluster, but never three in one window
    Assert.Empty(Quality.partialSpans w 3 [ at 0. 1L; at 50. 2L; at 100. 3L ])
    Assert.Equal(1, (Quality.partialSpans w 3 [ at 0. 1L; at 20. 2L; at 40. 3L; at 200. 4L ]).Length)

[<Fact>]
let ``screen strings in rows are quoted like the timeline`` () =
    let r = (fixture "en").Report
    let row = r.rows |> List.find (fun x -> x.seq = 8L)
    Assert.Contains("\"Post \\\"now\\\"\"", row.description)
    Assert.All(r.rows, fun x -> Assert.DoesNotContain("\n", x.description))

[<Fact>]
let ``empty recording renders nothing to check`` () =
    let r = Quality.QualityReport.Build("rec-empty", [], null, "en", 0)
    Assert.Equal(0, r.Count)
    Assert.Contains("nothing to check", r.Text)
    Assert.Throws<ArgumentException>(fun () -> Quality.QualityReport.Build("rec-empty", [], null, "fr", 0) |> ignore) |> ignore

[<Fact>]
let ``rows per kind can be capped and the rest is counted`` () =
    let r = (fixture "en").Report
    let text = Quality.render { Quality.defaults with maxRowsPerKind = Some 1 } r
    Assert.Contains("  … 1 more", text)

// ---- rules on single events ---------------------------------------------------------------------------------------

let private t0 = DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours 9.)
let private app = Some { pid = 7; exe = "app.exe"; title = None; tech = None }

let private input seq (s: float) verb (keys: string option) (subject: Subject) =
    { Event.create "rec-x" seq (t0.AddSeconds s) [ Source.Input ] subject verb with
        app = app
        payload = Some(Payload.Input(keys, None, None, None, None, None, None)) }

let private effect seq (s: float) cause conf =
    { Event.create "rec-x" seq (t0.AddSeconds s) [ Source.Uia ] { Subject.empty SubjectKind.Window with ref = Some "w1" } "title_change" with
        app = app
        causedBy = Some cause
        causeConfidence = Some conf }

let private element ref ct = { Subject.empty SubjectKind.Element with ref = Some ref; controlType = Some ct }

let private rowsOf kind events =
    (Quality.build Quality.defaults Context.Lang.En "rec-x" None 0 events).rows
    |> List.filter (fun r -> r.kind = kind)
    |> List.map (fun r -> r.seq)

[<Fact>]
let ``Excel grid inputs and typing bursts are never without a handle`` () =
    let cell = { element "e1" "DataItem" with className = Some "EXCEL7" }
    let ranged =
        { input 2L 2. "shortcut" (Some "Ctrl+B") (element "e2" "DataItem") with
            payload = Some(Payload.Input(Some "Ctrl+B", None, None, None, Some { book = None; sheet = Some "S"; address = Some "$A$1" }, None, None)) }
    let events =
        [ input 1L 1. "shortcut" (Some "Ctrl+B") cell
          ranged
          input 3L 3. "key" None (element "e3" "Pane")           // typing burst
          input 4L 4. "click" None (element "e4" "Pane")          // only a time-window effect: still listed
          effect 5L 4.1 4L CauseConfidence.TimeWindowOnly
          input 6L 6. "click" None (element "e5" "Pane")          // a sameProcess effect: known from it
          effect 7L 6.1 6L CauseConfidence.SameProcess ]
    Assert.Equal<int64 list>([ 4L ], rowsOf Quality.Kind.NoHandle events)

[<Fact>]
let ``caret, selection, Escape and F2 keys expect no effect`` () =
    let named verb k = input 1L 0. verb (Some k) (element "e1" "Edit")
    for k in [ "Ctrl+Left"; "Ctrl+Shift+End"; "Shift+Down"; "Ctrl+A"; "Ctrl+PageDown" ] do
        Assert.False(Quality.expectsEffect (named "shortcut" k), k)
    Assert.False(Quality.expectsEffect (named "shortcut" "F2"))
    Assert.False(Quality.expectsEffect (named "key" "Escape"))
    Assert.True(Quality.expectsEffect (named "shortcut" "Ctrl+S"))
    Assert.True(Quality.expectsEffect (named "key" "Enter"))

[<Fact>]
let ``Enter and Delete are listed only outside an Edit whose values were not read`` () =
    let readEdit =
        { Event.create "rec-x" 9L (t0.AddSeconds 9.) [ Source.Uia ] (element "e2" "Edit") "value_change" with
            app = app
            after = Some ValueRepr.Empty }
    let events =
        [ input 1L 0. "key" (Some "Enter") (element "e1" "Edit")      // values not read: nothing to observe
          input 2L 3. "key" (Some "Delete") (element "e2" "Edit")     // values read: an effect was expected
          input 3L 6. "key" (Some "Enter") (element "e3" "Button")
          readEdit ]
    Assert.Equal<int64 list>([ 2L; 3L ], rowsOf Quality.Kind.NoEffect events)

[<Fact>]
let ``an input followed within 2 s by an input with effects in the same process is not listed`` () =
    let other = { app.Value with pid = 8 }
    let events =
        [ input 1L 0. "click" None (element "e1" "Button")
          input 2L 1.5 "click" None (element "e2" "Button")
          effect 3L 1.6 2L CauseConfidence.SameProcess
          input 4L 10. "click" None (element "e3" "Button")
          { input 5L 11. "click" None (element "e4" "Button") with app = Some other }
          { effect 6L 11.1 5L CauseConfidence.SameProcess with app = Some other }
          input 7L 20. "click" None (element "e5" "Button")
          input 8L 22.5 "click" None (element "e6" "Button")
          effect 9L 22.6 8L CauseConfidence.SameProcess ]
    Assert.Equal<int64 list>([ 4L; 7L ], rowsOf Quality.Kind.NoEffect events)

[<Fact>]
let ``the tray's report starts at the last recording start and caps rows per kind`` () =
    let lines = File.ReadAllLines(Path.Combine(fixtures, "quality.jsonl"))
    let restart = lines.[0].Replace("\"seq\":1,", "\"seq\":100,")
    let r = Quality.QualityReport.Build("rec-x", Array.append lines [| restart |], null, "en", 0, true, 0)
    Assert.Equal(1, r.Report.events)
    let capped = Quality.QualityReport.Build("rec-x", lines, null, "en", 0, false, 1)
    Assert.Contains("  … 1 more", capped.Text)
    Assert.Equal(capped.Count, (Quality.QualityReport.Build("rec-x", lines, null, "en", 0)).Count)

[<Fact>]
let ``the recorder's bookkeeping never counts as an effect, even with a cause an older recorder gave it`` () =
    let health seq (s: float) =
        { Event.create "rec-x" seq (t0.AddSeconds s) [ Source.Recorder ] { Subject.empty SubjectKind.Source with name = Some "Clipboard" } "source_health" with
            causedBy = Some 1L
            causeConfidence = Some CauseConfidence.TimeWindowOnly }
    let events = [ input 1L 0. "click" None (element "e1" "Button"); health 2L 0.5; health 3L 0.6 ]
    Assert.Empty(rowsOf Quality.Kind.TimeWindowOnly events)
    // the click had no effect of its own: still listed
    Assert.Equal<int64 list>([ 1L ], rowsOf Quality.Kind.NoEffect events)
