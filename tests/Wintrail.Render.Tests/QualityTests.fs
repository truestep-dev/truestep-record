/// Observation quality report (docs/quality.md): golden files over the samples and a fixture with every problem kind.
/// To accept an intended change: WINTRAIL_UPDATE_GOLDEN=1 dotnet test, then review the diff of golden/quality-*.
module Wintrail.Render.Tests.QualityTests

open System
open System.IO
open Xunit
open Wintrail.Schema
open Wintrail.Render

let private repoRoot =
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "repository root not found"
        elif File.Exists(Path.Combine(d.FullName, "global.json")) then d.FullName
        else up d.Parent
    up (DirectoryInfo AppContext.BaseDirectory)

let private goldenDir = Path.Combine(repoRoot, "tests", "Wintrail.Render.Tests", "golden")
let private fixtures = Path.Combine(repoRoot, "tests", "Wintrail.Render.Tests", "fixtures")

let private golden (name: string) (actual: string) =
    let path = Path.Combine(goldenDir, name)
    let actual = actual.Replace("\r\n", "\n").TrimEnd() + "\n"
    if Environment.GetEnvironmentVariable "WINTRAIL_UPDATE_GOLDEN" = "1" || not (File.Exists path) then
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
    // #4 (focus observed) and #10 have no handle; #28 has none on the event but a name in the element table
    Assert.Equal<int64 list>([ 4L; 10L ], seqs Quality.Kind.NoHandle)
    // #6 typing, #7 Tab, #9 Alt+Tab and #11 (the first press of the double click #12) expect no effect
    Assert.Equal<int64 list>([ 8L; 10L ], seqs Quality.Kind.NoEffect)
    Assert.Equal<int64 list>([ 14L; 16L ], seqs Quality.Kind.TimeWindowOnly)
    Assert.Equal<int64 list>([ 17L ], seqs Quality.Kind.PartialSpan)
    Assert.Equal<int64 list>([ 21L; 25L ], seqs Quality.Kind.SourceHealth)
    let health = r.rows |> List.filter (fun x -> x.kind = Quality.Kind.SourceHealth)
    Assert.Equal<int64 option list>([ Some 24L; Some 30L ], health |> List.map (fun x -> x.endSeq))
    Assert.Equal(9, r.toCheck)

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
