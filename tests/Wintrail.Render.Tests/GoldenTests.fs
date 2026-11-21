/// Golden tests: the text format is part of the contract with the model reading it.
/// To accept an intended change: WINTRAIL_UPDATE_GOLDEN=1 dotnet test, then review the diff of golden/*.txt.
module Wintrail.Render.Tests.GoldenTests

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

let private sample () =
    File.ReadAllLines(Path.Combine(repoRoot, "samples", "events-sample.jsonl")) |> Json.parseJsonl

let private golden (name: string) (actual: string) =
    let path = Path.Combine(goldenDir, name)
    let actual = actual.Replace("\r\n", "\n").TrimEnd() + "\n"
    if Environment.GetEnvironmentVariable "WINTRAIL_UPDATE_GOLDEN" = "1" || not (File.Exists path) then
        File.WriteAllText(path, actual)
    let expected = File.ReadAllText(path).Replace("\r\n", "\n")
    Assert.Equal(expected, actual)

[<Fact>]
let ``timeline of the sample recording`` () =
    golden "timeline.txt" (TextFormat.render TextFormat.defaults (sample ()))

[<Fact>]
let ``timeline under a small budget reports what was omitted`` () =
    golden "timeline-budget.txt" (TextFormat.render { TextFormat.defaults with budget = Some 300 } (sample ()))

[<Fact>]
let ``timeline since a mark`` () =
    let evs = sample ()
    let mark = evs |> List.find (fun e -> e.verb = "mark")
    let after = evs |> List.filter (fun e -> e.seq > mark.seq)
    golden "timeline-since-mark.txt" (TextFormat.render { TextFormat.defaults with since = Some $"#{mark.seq} \"invoice 1 done\"" } after)

[<Fact>]
let ``nothing observed`` () =
    golden "nothing.txt" (TextFormat.render { TextFormat.defaults with since = Some "#33" } [])

[<Fact>]
let ``snapshot with an open dialog`` () =
    let evs = sample () |> List.takeWhile (fun e -> e.verb <> "dialog_close")
    golden "snapshot.txt" (TextFormat.renderSnapshot (Snapshot.ofEvents "rec-20261201-090000-7f3a" evs))

[<Fact>]
let ``digest of the sample recording`` () =
    golden "digest.txt" (Digest.render (sample ()))

[<Fact>]
let ``screen text is quoted, escaped and cut`` () =
    Assert.Equal("\"say \\\"hi\\\"\\nnow\"", Text.quote "say \"hi\"\r\nnow")
    let hidden = "ok" + Char.ConvertFromUtf32 0xE0049 + Char.ConvertFromUtf32 0xE0047 + "\u200B"
    Assert.Equal("\"ok\"", Text.quote hidden)
    let long = String('x', 100)
    Assert.Equal("\"" + String('x', Text.maxQuoted) + "…\"", Text.quote long)

[<Fact>]
let ``budgeted output stays within the budget`` () =
    for budget in [ 100; 300; 1000 ] do
        let out = TextFormat.render { TextFormat.defaults with budget = Some budget } (sample ())
        Assert.True(Text.tokens out <= budget, $"budget {budget}: {Text.tokens out} tokens")

[<Fact>]
let ``C# entry point renders JSONL`` () =
    let lines = File.ReadAllLines(Path.Combine(repoRoot, "samples", "events-sample.jsonl"))
    Assert.StartsWith("events  (#1..#53", TextFormat.TextFormatter.RenderJsonl(lines, 0))
