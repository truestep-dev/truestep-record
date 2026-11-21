/// Lineage (docs/lineage.md): golden chains over samples/lineage-sample.jsonl and the linking rules.
/// To accept an intended change: WINTRAIL_UPDATE_GOLDEN=1 dotnet test, then review the diff of golden/lineage-*.txt.
module Wintrail.Render.Tests.LineageTests

open System
open System.IO
open Xunit
open Wintrail.Schema
open Wintrail.Render
open Wintrail.Render.Lineage

let private repoRoot =
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "repository root not found"
        elif File.Exists(Path.Combine(d.FullName, "global.json")) then d.FullName
        else up d.Parent
    up (DirectoryInfo AppContext.BaseDirectory)

let private golden (name: string) (actual: string) =
    let path = Path.Combine(repoRoot, "tests", "Wintrail.Render.Tests", "golden", name)
    let actual = actual.Replace("\r\n", "\n").TrimEnd() + "\n"
    if Environment.GetEnvironmentVariable "WINTRAIL_UPDATE_GOLDEN" = "1" || not (File.Exists path) then
        File.WriteAllText(path, actual)
    Assert.Equal(File.ReadAllText(path).Replace("\r\n", "\n"), actual)

let private sample () =
    File.ReadAllLines(Path.Combine(repoRoot, "samples", "lineage-sample.jsonl")) |> Json.parseJsonl

let private ok =
    function
    | Ok n -> n
    | Error e -> failwith e

let private show ja target =
    let n = build ja (sample ()) target |> ok
    summary ja n + "\n\n" + render ja n

let private links (n: Node) =
    let rec go (n: Node) = [ yield n; for f in n.from do yield! go f ]
    go n

[<Fact>]
let ``Excel cell pasted from an AI answer to an OCR prompt with a screen capture (ja)`` () =
    golden "lineage-excel-ja.txt" (show true (Target.tryParseExcel "請求書管理!請求一覧!B3" |> Option.get))

[<Fact>]
let ``Excel cell pasted from an AI answer to an OCR prompt with a screen capture (en)`` () =
    golden "lineage-excel-en.txt" (show false (Target.tryParseExcel "請求書管理.xlsx!請求一覧!$B$3" |> Option.get))

[<Fact>]
let ``a range copied from another workbook is followed into that range's own lineage`` () =
    golden "lineage-recursive-ja.txt" (show true (Target.tryParseExcel "[集計.xlsx]集計!C5" |> Option.get))

[<Fact>]
let ``a paste whose clipboard number matches no update is unknown`` () =
    golden "lineage-unknown-en.txt" (show false (Target.Ref "e6"))
    let n = build false (sample ()) (Target.Ref "e6") |> ok
    let paste = n.from |> List.exactlyOne
    Assert.Equal("paste", paste.kind)
    let certain = match paste.link with Some(Link.Certain _) -> true | _ -> false
    Assert.True(certain, "the paste is the change's cause (same element)")
    match (paste.from |> List.exactlyOne).link with
    | Some(Link.Unknown _) -> ()
    | l -> failwithf "expected unknown, got %A" l

[<Fact>]
let ``typed values are linked to the window in front before, as low-confidence inference`` () =
    golden "lineage-typed-en.txt" (show false (Target.Seq 27L))

[<Fact>]
let ``certain links: paste clipSeq equals the update's, copy just below it, capture by clipSeq`` () =
    let n = build false (sample ()) (Target.Excel(None, Some "請求一覧", "B3")) |> ok
    let all = links n
    let find kind = all |> List.find (fun x -> x.kind = kind)
    let certain (x: Node) = match x.link with Some(Link.Certain _) -> true | _ -> false
    Assert.True(certain (find "paste"), "sheet_change ← paste: the paste's range is the changed cell")
    Assert.True(certain (find "clipboard"), "paste ← clipboard: same clipSeq")
    Assert.True(certain (find "copy"), "clipboard ← copy: first change after the copy")
    Assert.True(certain (find "ai_answer"), "copy ← answer: aiTurn")
    Assert.True(certain (find "ai_prompt"), "answer ← prompt: same turn")
    Assert.True(certain (find "screen_capture"), "image ← capture: same clipSeq")
    Assert.Equal(Some 4L, (find "screen_capture").seq)
    Assert.Equal(Some 10L, (find "ai_prompt").seq)

[<Fact>]
let ``without clipSeq a paste is linked to the last clipboard change, as inferred`` () =
    let evs =
        sample ()
        |> List.map (fun e ->
            match e.payload with
            | Some(Payload.Input(keys, ai, Some _, via, range)) when e.verb = "paste" -> { e with payload = Some(Payload.Input(keys, ai, None, via, range)) }
            | _ -> e)
    let n = build false evs (Target.Seq 15L) |> ok
    let clip = n.from |> List.exactlyOne
    Assert.Equal("clipboard", clip.kind)
    Assert.True(match clip.link with Some(Link.Inferred _) -> true | _ -> false)

[<Fact>]
let ``an answer's copy button without a clipboard number links the change right after it`` () =
    let evs =
        sample ()
        |> List.map (fun e ->
            match e.payload with
            | Some(Payload.Input(keys, ai, Some _, via, range)) when e.verb = "copy" && ai.IsSome -> { e with payload = Some(Payload.Input(keys, ai, None, via, range)) }
            | _ -> e)
    let n = build false evs (Target.Seq 13L) |> ok
    let copy = n.from |> List.exactlyOne
    Assert.Equal("copy", copy.kind)
    match copy.link with
    | Some(Link.Certain r) -> Assert.Contains("right after the answer's copy", r)
    | l -> failwithf "expected certain, got %A" l

[<Fact>]
let ``JSON form of a lineage tree`` () =
    let n = build false (sample ()) (Target.Seq 18L) |> ok
    golden "lineage-clip.json" (Json.serializeIndented n)

[<Theory>]
[<InlineData("Book!Sheet!B3", "Book", "Sheet", "B3")>]
[<InlineData("請求一覧!$B$3", "", "請求一覧", "B3")>]
[<InlineData("b3", "", "", "B3")>]
[<InlineData("[集計.xlsx]集計!C5", "集計.xlsx", "集計", "C5")>]
[<InlineData("'Sheet ''A'''!$AA$10", "", "Sheet 'A'", "AA10")>]
let ``Excel targets parse`` (s: string, book: string, sheet: string, cell: string) =
    let opt (x: string) = if x = "" then None else Some x
    Assert.Equal(Some(Target.Excel(opt book, opt sheet, cell)), Target.tryParseExcel s)

[<Fact>]
let ``bad Excel targets do not parse, cells and areas`` () =
    Assert.Equal(None, Target.tryParseExcel "Sheet!")
    Assert.Equal(None, Target.tryParseExcel "Sheet!B")
    Assert.Equal(None, Target.tryParseExcel "")
    Assert.True(Cells.contains "$A$1:$C$3" (2, 2))
    Assert.False(Cells.contains "$A$1:$C$3" (4, 2))
    Assert.True(Cells.contains "$A$1,$B$2:$B$9" (2, 5))
    Assert.True(Cells.contains "$B:$B" (2, 70000))
    Assert.True(Cells.sameBook "請求書管理" "請求書管理.xlsx")
    Assert.False(Cells.sameBook "請求書" "請求書管理.xlsx")

[<Fact>]
let ``tool catalog: exes and domains`` () =
    Assert.Equal(Some "capture", Catalog.ofExe "screenclippinghost.exe" |> Option.map (fun t -> t.role))
    Assert.Equal(Some "ai_chat", Catalog.ofHost "chatgpt.com" |> Option.map (fun t -> t.role))
    Assert.Equal(Some "translate", Catalog.ofHost "www.deepl.com" |> Option.map (fun t -> t.role))
    Assert.Equal(None, Catalog.ofHost "notdeepl.com")
    Assert.Equal(Some "ocr", Catalog.ofUrl (Some "https://lens.google.com/search") |> Option.map (fun t -> t.role))

[<Fact>]
let ``unknown targets are errors, not exceptions`` () =
    Assert.True(Result.isError (build true (sample ()) (Target.Seq 999L)))
    Assert.True(Result.isError (build true (sample ()) (Target.Seq 2L)))
    Assert.True(Result.isError (build true (sample ()) (Target.Ref "e99")))
    Assert.True(Result.isError (build true (sample ()) (Target.Excel(Some "x", None, "Z9"))))
