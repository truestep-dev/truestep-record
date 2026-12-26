/// Lineage (docs/lineage.md): golden chains over samples/lineage-sample.jsonl and the linking rules.
/// To accept an intended change: TRUESTEP_RECORD_UPDATE_GOLDEN=1 dotnet test, then review the diff of golden/lineage-*.txt.
module Truestep.Record.Render.Tests.LineageTests

open System
open System.IO
open Xunit
open Truestep.Record.Schema
open Truestep.Record.Render
open Truestep.Record.Render.Lineage

let private repoRoot =
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "repository root not found"
        elif File.Exists(Path.Combine(d.FullName, "global.json")) then d.FullName
        else up d.Parent
    up (DirectoryInfo AppContext.BaseDirectory)

let private golden (name: string) (actual: string) =
    let path = Path.Combine(repoRoot, "tests", "Truestep.Record.Render.Tests", "golden", name)
    let actual = actual.Replace("\r\n", "\n").TrimEnd() + "\n"
    if Environment.GetEnvironmentVariable "TRUESTEP_RECORD_UPDATE_GOLDEN" = "1" || not (File.Exists path) then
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
            | Some(Payload.Input(keys, ai, Some _, via, range, u, tg)) when e.verb = "paste" -> { e with payload = Some(Payload.Input(keys, ai, None, via, range, u, tg)) }
            | _ -> e)
    let n = build false evs (Target.Seq 15L) |> ok
    let clip = n.from |> List.exactlyOne
    Assert.Equal("clipboard", clip.kind)
    Assert.True(match clip.link with Some(Link.Inferred _) -> true | _ -> false)

[<Fact>]
let ``an answer's copy button without a clipboard number links the change right after it, as inferred`` () =
    let evs =
        sample ()
        |> List.map (fun e ->
            match e.payload with
            | Some(Payload.Input(keys, ai, Some _, via, range, u, tg)) when e.verb = "copy" && ai.IsSome -> { e with payload = Some(Payload.Input(keys, ai, None, via, range, u, tg)) }
            | _ -> e)
    let n = build false evs (Target.Seq 13L) |> ok
    let copy = n.from |> List.exactlyOne
    Assert.Equal("copy", copy.kind)
    match copy.link with
    | Some(Link.Inferred r) -> Assert.Contains("by timing", r)
    | l -> failwithf "expected inferred, got %A" l

// ---- small synthetic recordings for the linking rules

let private t0 = DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.FromHours 9.)

let private ev seq (sec: float) verb (kind: SubjectKind) (app: (int * string) option) payload =
    { Event.create "rec-x" seq (t0.AddSeconds sec) [ Source.Input ] (Subject.empty kind) verb with
        app = app |> Option.map (fun (pid, exe) -> { pid = pid; exe = exe; title = None; tech = None })
        payload = payload }

let private excel = Some(4120, "EXCEL.EXE")
let private range b s a = Some { book = Some b; sheet = Some s; address = Some a }
let private sheetChange seq sec book sheet address cause =
    { ev seq sec "sheet_change" SubjectKind.Range excel (Some(Payload.Excel(Some book, Some sheet, Some address, None, None, None, None, None, None))) with
        causedBy = cause
        causeConfidence = cause |> Option.map (fun _ -> CauseConfidence.SameProcess) }
let private clip seq sec app owner formats clipSeq =
    ev seq sec "clipboard_update" SubjectKind.Clipboard app (Some(Payload.Clipboard(formats, None, None, owner, Some clipSeq, None, None)))

[<Fact>]
let ``a copied Excel range is followed at the asked cell's offset`` () =
    let evs =
        [ sheetChange 1L 0. "a.xlsx" "S" "$A$5" None
          sheetChange 2L 1. "a.xlsx" "S" "$A$1" None
          ev 3L 10. "copy" SubjectKind.Element excel (Some(Payload.Input(Some "Ctrl+C", None, Some 10L, None, range "a.xlsx" "S" "$A$1:$A$10", None, None)))
          clip 4L 10.1 excel (Some "EXCEL.EXE") [ "CF_UNICODETEXT"; "CF_BITMAP" ] 11L
          ev 5L 20. "paste" SubjectKind.Element excel (Some(Payload.Input(Some "Ctrl+V", None, Some 11L, None, range "b.xlsx" "T" "$B$1:$B$10", None, None)))
          sheetChange 6L 20.1 "b.xlsx" "T" "$B$1:$B$10" (Some 5L) ]
    let n = build false evs (Target.Excel(Some "b", Some "T", "B5")) |> ok
    let rec all (n: Node) = [ yield n; for f in n.from do yield! all f ]
    let values = all n |> List.filter (fun x -> x.kind = "value") |> List.map (fun x -> x.seq)
    Assert.Equal<int64 option list>([ Some 6L; Some 1L ], values) // B5 ← A5 (not A1)
    // an Office range copy offers CF_BITMAP with text: it is text, not an image
    Assert.DoesNotContain("image", (all n |> List.find (fun x -> x.kind = "clipboard")).text)
    // a two-cell copy pasted into ten cells repeats: B5 is A1 again (offset 4 mod 2)
    let small =
        evs |> List.map (fun e ->
            match e.payload with
            | Some(Payload.Input(k, ai, cs, via, Some r, u, tg)) when e.verb = "copy" -> { e with payload = Some(Payload.Input(k, ai, cs, via, Some { r with address = Some "$A$1:$A$2" }, u, tg)) }
            | _ -> e)
    let n2 = build false small (Target.Excel(Some "b", Some "T", "B5")) |> ok
    Assert.Equal<int64 option list>([ Some 6L; Some 2L ], all n2 |> List.filter (fun x -> x.kind = "value") |> List.map (fun x -> x.seq))

[<Fact>]
let ``an update without an owner never matches an arbitrary copy, and an equal-clipSeq capture wins`` () =
    let edge = Some(6120, "msedge.exe")
    let capture =
        ev 2L 1.5 "screen_capture" SubjectKind.Process None (Some(Payload.ScreenCapture("ScreenClippingHost.exe", "region", None, [], Some 21L, None, None)))
    let evs =
        [ ev 1L 1. "copy" SubjectKind.Element edge (Some(Payload.Input(Some "Ctrl+C", None, Some 20L, None, None, None, None)))
          capture
          clip 3L 1.6 None (Some "ScreenClippingHost.exe") [ "CF_DIB" ] 21L ]
    let n = build false evs (Target.Seq 3L) |> ok
    let first = n.from |> List.exactlyOne
    Assert.Equal("screen_capture", first.kind)
    // the same update owned by the copying app but with the capture's number: still the capture first
    let owned = evs |> List.map (fun e -> if e.seq = 3L then { e with app = (ev 0L 0. "" SubjectKind.Process edge None).app } else e)
    Assert.Equal("screen_capture", ((build false owned (Target.Seq 3L) |> ok).from |> List.exactlyOne).kind)
    // without a capture, an ownerless update is not tied to the copy
    let noCapture = evs |> List.filter (fun e -> e.seq <> 2L)
    Assert.True(((build false noCapture (Target.Seq 3L) |> ok).from |> List.exactlyOne).kind <> "copy")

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
