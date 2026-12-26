/// Lineage: where a value came from, walked back through the recording (docs/lineage.md).
///
/// From a target (an Excel cell, an element, or an event) the walk follows only recorded links: value change → the
/// paste that caused it → the clipboard content with the same clipboard sequence number → the copy that produced it
/// → what was copied (an Excel range, whose own lineage is followed; an AI answer → its prompt → the prompt's
/// attachments → pasted images → the screen capture that made them → the windows captured). Every step says how it is
/// linked to the step it explains: **certain** (equal sequence numbers, the same clipboard number, `causedBy` on the
/// same element or range) or **inferred** (with the reason), or **unknown** (with why the trail ends).
/// Pure and deterministic; the output is fixed by golden tests (tests/Truestep.Record.Render.Tests/golden/lineage-*.txt).
module Truestep.Record.Render.Lineage

open System
open System.Collections.Generic
open System.Globalization
open System.Text.Json
open System.Text.Json.Nodes
open Truestep.Record.Schema

// ---- tool catalog (shared/tool-catalog.json) --------------------------------------------------------------------

/// A tool that transforms or carries content: role `ocr` | `ai_chat` | `translate` | `capture`.
type Tool =
    { role: string
      name: string
      /// A capture tool that can also put recognised text on the clipboard.
      alsoOcr: bool
      /// The role is only a possibility (the app does many other things).
      weak: bool }

module Catalog =
    let private parse (o: JsonElement) =
        let str (n: string) = match o.TryGetProperty n with | true, v when v.ValueKind = JsonValueKind.String -> v.GetString() | _ -> ""
        let flag (n: string) = match o.TryGetProperty n with | true, v -> v.ValueKind = JsonValueKind.True | _ -> false
        { role = str "role"; name = str "name"; alsoOcr = flag "alsoOcr"; weak = flag "weak" }

    let private exes, private domains =
        use s = typeof<Tool>.Assembly.GetManifestResourceStream "tool-catalog.json"
        use doc = JsonDocument.Parse s
        let root = doc.RootElement
        let table (name: string) =
            [ for p in root.GetProperty(name).EnumerateObject() -> p.Name.ToLowerInvariant(), parse p.Value ]
        Map.ofList (table "exes"), table "domains"

    /// The tool of an executable (file name, case-insensitive).
    let ofExe (exe: string) =
        if String.IsNullOrEmpty exe then None else exes |> Map.tryFind (exe.ToLowerInvariant())

    /// The tool of a web host (the domain itself or a subdomain of it).
    let ofHost (host: string) =
        if String.IsNullOrEmpty host then None
        else
            let h = host.ToLowerInvariant()
            domains |> List.tryFind (fun (d, _) -> h = d || h.EndsWith("." + d)) |> Option.map snd

    let hostOf (url: string) =
        match Uri.TryCreate(url, UriKind.Absolute) with
        | true, u -> Some u.Host
        | _ -> None

    let ofUrl (url: string option) = url |> Option.bind hostOf |> Option.bind ofHost

    /// Executables of capture tools (role capture, or ocr tools that select a region on the screen).
    let captureExes =
        exes |> Map.toList |> List.filter (fun (_, t) -> t.role = "capture") |> List.map fst

// ---- targets ----------------------------------------------------------------------------------------------------

[<RequireQualifiedAccess>]
type Target =
    /// An Excel cell: optional book (with or without extension), optional sheet, and the cell (`B3`, `$B$3`).
    | Excel of book: string option * sheet: string option * cell: string
    /// An event by its seq.
    | Seq of int64
    /// An element by its recording-local ref (`e12`): its last value change (or paste).
    | Ref of string

module Cells =
    /// Column letters to a 1-based number ("A" = 1, "AA" = 27).
    let private col (letters: string) =
        letters |> Seq.fold (fun n c -> n * 26 + (int (Char.ToUpperInvariant c) - int 'A' + 1)) 0

    /// `B3` / `$B$3` → (column, row).
    let tryCell (s: string) =
        let s = s.Replace("$", "").Trim()
        let letters = s |> Seq.takeWhile Char.IsAsciiLetter |> Seq.toArray |> String
        let digits = s.Substring letters.Length
        if letters.Length > 0 && letters.Length <= 3 && digits.Length > 0 && digits |> Seq.forall Char.IsAsciiDigit then
            match Int32.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, r when r > 0 -> Some(col letters, r)
            | _ -> None
        else None

    /// One area (`$A$1:$C$3`, `B3`, `$A:$A`, `$2:$2`) as (c1, r1, c2, r2); whole columns / rows are unbounded.
    let private tryArea (s: string) =
        let part (p: string) =
            let p = p.Replace("$", "").Trim()
            match tryCell p with
            | Some(c, r) -> Some(c, r, c, r)
            | None when p.Length > 0 && p |> Seq.forall Char.IsAsciiLetter -> let c = col p in Some(c, 1, c, Int32.MaxValue)
            | None when p.Length > 0 && p |> Seq.forall Char.IsAsciiDigit -> let r = int p in Some(1, r, Int32.MaxValue, r)
            | None -> None
        match s.Split ':' with
        | [| a |] -> part a
        | [| a; b |] ->
            match part a, part b with
            | Some(c1, r1, _, _), Some(_, _, c2, r2) -> Some(min c1 c2, min r1 r2, max c1 c2, max r1 r2)
            | _ -> None
        | _ -> None

    /// The areas of an address (`$A$1:$B$2,$D$4`).
    let areas (address: string) =
        address.Split(',', StringSplitOptions.RemoveEmptyEntries) |> Array.choose tryArea |> List.ofArray

    let contains (address: string) (c: int, r: int) =
        areas address |> List.exists (fun (c1, r1, c2, r2) -> c >= c1 && c <= c2 && r >= r1 && r <= r2)

    /// The first cell of an address (top-left of its first area).
    let first (address: string) =
        match areas address with
        | (c, r, _, _) :: _ when c < Int32.MaxValue && r < Int32.MaxValue -> Some(c, r)
        | _ -> None

    /// Same workbook: equal, or equal without the extension (`請求一覧` = `請求一覧.xlsx`), case-insensitive.
    let sameBook (wanted: string) (recorded: string) =
        let stem (s: string) = IO.Path.GetFileNameWithoutExtension s
        String.Equals(wanted, recorded, StringComparison.OrdinalIgnoreCase)
        || String.Equals(stem wanted, stem recorded, StringComparison.OrdinalIgnoreCase)
           && (not (IO.Path.HasExtension wanted) || not (IO.Path.HasExtension recorded))

module Target =
    /// `Book!Sheet!B3`, `Sheet!B3`, `B3`, or Excel's own `[Book.xlsx]Sheet!B3` / `'Sheet name'!$B$3`.
    let tryParseExcel (s: string) : Target option =
        if String.IsNullOrWhiteSpace s then None
        else
            let s = s.Trim()
            let i = s.LastIndexOf '!'
            let cell = if i < 0 then s else s.Substring(i + 1)
            match Cells.tryCell cell with
            | None -> None
            | Some _ ->
                let rest = if i < 0 then "" else s.Substring(0, i)
                let unquote (x: string) =
                    let x = x.Trim()
                    let x = if x.Length >= 2 && x.StartsWith '\'' && x.EndsWith '\'' then x.Substring(1, x.Length - 2) else x
                    x.Replace("''", "'")
                let book, sheet =
                    if rest = "" then None, None
                    elif rest.StartsWith "[" && rest.Contains "]" then
                        let j = rest.IndexOf ']'
                        Some(rest.Substring(1, j - 1)), Some(unquote (rest.Substring(j + 1)))
                    else
                        let rest = unquote rest
                        match rest.LastIndexOf '!' with
                        | -1 -> None, Some rest
                        | k -> Some(unquote (rest.Substring(0, k))), Some(unquote (rest.Substring(k + 1)))
                Some(Target.Excel(book |> Option.filter ((<>) ""), sheet |> Option.filter ((<>) ""), cell.Replace("$", "").ToUpperInvariant()))

// ---- the lineage tree -------------------------------------------------------------------------------------------

/// How a step is linked to the step it explains.
[<RequireQualifiedAccess>]
type Link =
    /// Equal sequence numbers, the same clipboard number, or a cause on the same element / range.
    | Certain of reason: string
    /// A heuristic (time, same application, same hash, a nearby event); the reason says which.
    | Inferred of reason: string
    /// The trail ends here; the reason says why.
    | Unknown of reason: string

/// One step. `kind`: value | paste | clipboard | copy | range | ai_answer | ai_prompt | attachment | screen_capture |
/// ocr | tool | typed | view | input | unknown. `text` is the step in the requested language; `brief` a short form
/// for the one-line summary. `from` = what this step came from.
type Node =
    { kind: string
      seq: int64 option
      t: DateTimeOffset option
      text: string
      brief: string
      link: Link option
      from: Node list }

let private inv = CultureInfo.InvariantCulture
let private hms (t: DateTimeOffset) = t.ToString("HH:mm:ss", inv)
let private hm (t: DateTimeOffset) = t.ToString("HH:mm", inv)

type private Ctx =
    { ja: bool
      events: Event list
      bySeq: Map<int64, Event>
      visited: HashSet<int64>
      mutable depth: int
      /// The cell asked about (Excel target), consumed by the first value step: its offset from the changed range's
      /// top-left cell maps it into a copied source range.
      mutable asked: (int * int) option
      /// Offset of the asked cell within the pasted range (columns, rows), for the copied range of the same chain.
      mutable offset: int * int }

let private tr (c: Ctx) (ja: string) (en: string) = if c.ja then ja else en

let private node kind (e: Event option) text brief link from =
    { kind = kind
      seq = e |> Option.map (fun e -> e.seq)
      t = e |> Option.map (fun e -> e.t)
      text = text
      brief = brief
      link = link
      from = from }

let private unknown (c: Ctx) (ja: string) (en: string) =
    let r = tr c ja en
    node "unknown" None r (tr c "不明" "unknown") (Some(Link.Unknown r)) []

let private exeOf (e: Event) = e.app |> Option.map (fun a -> a.exe) |> Option.defaultValue ""

let private clipSeqOf (e: Event) =
    match e.payload with
    | Some(Payload.Input(clipSeq = s)) -> s
    | Some(Payload.Clipboard(clipSeq = s)) -> s
    | Some(Payload.ScreenCapture(clipSeq = s)) -> s
    | _ -> None

let private rangeOf (e: Event) =
    match e.payload with
    | Some(Payload.Input(range = r)) -> r
    | Some(Payload.Clipboard(range = r)) -> r
    | _ -> None

let private isText (formats: string list) =
    formats
    |> List.exists (fun f ->
        f = "CF_UNICODETEXT" || f = "CF_TEXT" || f = "CF_OEMTEXT" || f = "HTML Format" || f = "Rich Text Format" || f = "Csv"
        || f = "CSV" || f = "text/plain" || f = "text/html")

/// Plain text on the clipboard (not HTML: a browser's "Copy image" offers HTML with the bitmap).
let private isPlainText (formats: string list) =
    formats |> List.exists (fun f -> f = "CF_UNICODETEXT" || f = "CF_TEXT" || f = "CF_OEMTEXT" || f = "text/plain")

/// An image: a bitmap format and no plain text (Office offers CF_BITMAP with copied cells, and text).
let private isBitmap (formats: string list) =
    not (isPlainText formats)
    && formats |> List.exists (fun f -> f = "CF_DIB" || f = "CF_DIBV5" || f = "CF_BITMAP" || f = "PNG" || f = "image/png")

let private rangeText (book: string option) (sheet: string option) (address: string option) =
    let cell =
        match sheet, address with
        | Some sh, Some a -> Text.quote sh + "!" + Text.token a
        | None, Some a -> Text.token a
        | Some sh, None -> Text.quote sh
        | None, None -> ""
    match book with
    | Some b when cell <> "" -> cell + " (" + Text.quote b + ")"
    | Some b -> Text.quote b
    | None -> cell

let private elementText (e: Event) =
    let s = e.subject
    [ s.controlType |> Option.map Text.token
      s.name |> Option.map Text.quote
      s.automationId |> Option.map (fun a -> "#" + Text.token a) ]
    |> List.choose id
    |> String.concat " "

let private siteOf (e: Event) = e.subject.url |> Option.bind Catalog.hostOf

let private where (c: Ctx) (e: Event) =
    match siteOf e, e.app with
    | Some h, _ -> h
    | None, Some a -> a.exe
    | None, None -> tr c "（アプリ不明）" "(unknown app)"

let private secondsBetween (a: DateTimeOffset) (b: DateTimeOffset) = int (abs (b - a).TotalSeconds)

let private toolName (t: Tool) = t.name

let private kindWord (c: Ctx) (kind: string) =
    match kind with
    | "ocr" -> "OCR"
    | "transcribe" -> tr c "文字起こし" "transcription"
    | "translate" -> tr c "翻訳" "translation"
    | "table" -> tr c "表の作成" "table"
    | "summarize" -> tr c "要約" "summary"
    | "extract" -> tr c "抽出" "extraction"
    | "code" -> tr c "コード" "code"
    | "other" -> tr c "その他" "other"
    | k -> k

// ---- walking back -----------------------------------------------------------------------------------------------


/// The clipboard update holding the content with sequence number `n` (the latest one, before `seq`).
let private updateWithClipSeq (c: Ctx) (n: int64) (seq: int64) =
    c.events
    |> List.filter (fun e -> e.verb = "clipboard_update" && e.seq < seq && clipSeqOf e = Some n)
    |> List.tryLast

let private guard (c: Ctx) (e: Event) (f: unit -> Node) (cycle: unit -> Node) =
    if c.depth > 24 || not (c.visited.Add e.seq) then cycle ()
    else
        c.depth <- c.depth + 1
        try f () finally c.depth <- c.depth - 1

let rec private captureNode (c: Ctx) (s: Event) (link: Link option) : Node =
    match s.payload with
    | Some(Payload.ScreenCapture(tool, mode, _, captured, _, _, _)) ->
        let modeText =
            match mode with
            | "region" -> tr c "範囲" "region"
            | "window" -> tr c "ウィンドウ" "window"
            | "fullscreen" -> tr c "全画面" "full screen"
            | _ -> tr c "方法不明" "unknown mode"
        let toolText = if tool = "PrintScreen" then "PrintScreen" else Catalog.ofExe tool |> Option.map toolName |> Option.defaultValue tool
        let what =
            match captured with
            | [] -> tr c "（下のウィンドウは不明）" "(the windows under it are not known)"
            | ws ->
                ws
                |> List.map (fun w ->
                    if w.exe = "(not recorded app)" then tr c "（記録対象外のアプリ）" "(not recorded app)"
                    else w.exe + (w.title |> Option.map (fun t -> " " + Text.quote t) |> Option.defaultValue ""))
                |> String.concat ", "
        let brief =
            match captured with
            | w :: _ when w.exe <> "(not recorded app)" ->
                let title = w.title |> Option.map (fun t -> " " + Text.quote t) |> Option.defaultValue ""
                tr c $"{hm s.t} 画面キャプチャ: {w.exe}{title}" $"{hm s.t} screen capture of {w.exe}{title}"
            | _ -> tr c $"{hm s.t} 画面キャプチャ" $"{hm s.t} screen capture"
        node "screen_capture" (Some s)
            (tr c $"{hms s.t} 画面キャプチャ（{modeText}、{toolText}）: {what}" $"{hms s.t} screen capture ({modeText}, {toolText}) of {what}")
            brief link []
    | _ -> node "screen_capture" (Some s) (tr c $"{hms s.t} 画面キャプチャ" $"{hms s.t} screen capture") (tr c "画面キャプチャ" "screen capture") link []

/// The screen capture that produced clipboard content `u` (same clipSeq), else a recent capture by the same tool.
and private captureFor (c: Ctx) (u: Event) =
    let captures = c.events |> List.filter (fun e -> e.verb = "screen_capture" && e.seq < u.seq + 50L && e.t <= u.t + TimeSpan.FromSeconds 2.)
    match clipSeqOf u with
    | Some n ->
        match captures |> List.filter (fun s -> clipSeqOf s = Some n) |> List.tryLast with
        | Some s -> Some(s, Link.Certain(tr c "同じクリップボード番号" "same clipboard sequence number"))
        | None -> None
    | None -> None
    |> Option.orElse (
        let owner =
            match u.payload with
            | Some(Payload.Clipboard(ownerExe = o)) -> o
            | _ -> None
        captures
        |> List.filter (fun s ->
            s.t <= u.t && secondsBetween s.t u.t <= 60
            && (match s.payload, owner with
                | Some(Payload.ScreenCapture(tool = tool)), Some o -> String.Equals(tool, o, StringComparison.OrdinalIgnoreCase)
                | Some(Payload.ScreenCapture(tool = "PrintScreen")), None -> true
                | _ -> false))
        |> List.tryLast
        |> Option.map (fun s ->
            s, Link.Inferred(tr c $"同じツールの {secondsBetween s.t u.t} 秒前のキャプチャ" $"a capture by the same tool {secondsBetween s.t u.t} s earlier")))

and private clipNode (c: Ctx) (u: Event) (link: Link option) : Node =
    guard c u (fun () ->
        let formats, len, hash, owner, history =
            match u.payload with
            | Some(Payload.Clipboard(f, l, h, o, _, hist, _)) -> f, l, h, o, hist = Some true
            | _ -> [], None, None, None, false
        let owner = owner |> Option.orElse (u.app |> Option.map (fun a -> a.exe))
        let what =
            if isBitmap formats then tr c "画像" "image"
            else
                match len with
                | Some l -> tr c $"テキスト {l}文字" $"text, {l} chars"
                | None when isText formats -> tr c "テキスト" "text"
                | None -> String.Join("+", formats |> List.truncate 2 |> List.map Text.token)
        let ownerText = owner |> Option.map (fun o -> tr c $"、{o}" $", {o}") |> Option.defaultValue ""
        let clip = clipSeqOf u |> Option.map (fun n -> $" clip#{n}") |> Option.defaultValue ""
        let from =
            if history then
                let earlier =
                    match hash with
                    | Some h ->
                        c.events
                        |> List.filter (fun e -> e.verb = "clipboard_update" && e.seq < u.seq && (match e.payload with Some(Payload.Clipboard(textHash = Some h2; history = hi)) -> h2 = h && hi <> Some true | _ -> false))
                        |> List.tryLast
                    | None -> None
                match earlier with
                | Some e -> [ clipNode c e (Some(Link.Inferred(tr c "同じテキストのハッシュ（以前のコピー）" "same text hash as an earlier copy"))) ]
                | None -> [ unknown c "クリップボード履歴（Win+V）から戻された内容。元のコピーは記録にない" "put back from the clipboard history (Win+V); the original copy is not in the recording" ]
            else
                let capture = captureFor c u
                let certainCapture = capture |> Option.filter (fun (_, l) -> match l with Link.Certain _ -> true | _ -> false)
                match (if certainCapture.IsSome then None else copyFor c u) with
                | Some(cp, l) -> [ copyNode c cp (Some l) ]
                | None ->
                    let tool = owner |> Option.bind Catalog.ofExe
                    match capture with
                    | Some(s, l) when isText formats ->
                        // text produced from a capture: OCR by the capture / OCR tool
                        let name = tool |> Option.map toolName |> Option.orElse owner |> Option.defaultValue "?"
                        [ node "ocr" (Some s) (tr c $"{name} で画像から文字認識（OCR）" $"text recognized from the image by {name} (OCR)")
                              (tr c $"OCR（{name}）" $"OCR ({name})") (Some l) [ captureNode c s (Some(Link.Certain(tr c "認識した範囲" "the region recognized"))) ] ]
                    | Some(s, l) -> [ captureNode c s (Some l) ]
                    | None ->
                        match tool with
                        | Some t when t.role = "ocr" || t.alsoOcr && isText formats ->
                            [ node "ocr" None (tr c $"{t.name} が文字認識した内容（認識した範囲は記録にない）" $"text recognized by {t.name} (the region is not recorded)")
                                  (tr c $"OCR（{t.name}）" $"OCR ({t.name})")
                                  (Some(Link.Inferred(tr c "クリップボードの所有者が OCR ツール" "the clipboard owner is an OCR tool"))) [] ]
                        | _ ->
                            let o = defaultArg owner "?"
                            [ unknown c $"{o} がクリップボードに入れた（コピー操作は記録にない）" $"put on the clipboard by {o} (the copy itself is not recorded)" ]
        node "clipboard" (Some u)
            (tr c $"{hms u.t} クリップボード（{what}{ownerText}）{clip}" $"{hms u.t} clipboard ({what}{ownerText}){clip}")
            (tr c $"クリップボード（{what}{ownerText}）" $"clipboard ({what}{ownerText})") link from)
        (fun () -> node "clipboard" (Some u) (tr c $"{hms u.t} クリップボード（上と同じ）" $"{hms u.t} clipboard (see above)") "" link [])

/// The copy / cut that produced clipboard update `u`: same process as the owner, at most 5 s before. Certain when its
/// clipSeq is just below the update's (no other clipboard change in between).
and private copyFor (c: Ctx) (u: Event) =
    // only a copy in the owner's process: an update without a known owner (a capture tool, the clipboard history)
    // never matches an arbitrary copy
    let pid = u.app |> Option.map (fun a -> a.pid)
    let candidates =
        match pid with
        | None -> []
        | Some pid ->
            c.events
            |> List.filter (fun e ->
                (e.verb = "copy" || e.verb = "cut") && e.seq < u.seq && e.t <= u.t + TimeSpan.FromSeconds 0.5
                && (u.t - e.t).TotalSeconds <= 5.0
                && e.app |> Option.exists (fun a -> a.pid = pid))
    match candidates |> List.tryLast with
    | None -> None
    | Some cp ->
        match clipSeqOf cp, clipSeqOf u with
        | Some a, Some b when b > a ->
            let between =
                c.events |> List.exists (fun e -> e.verb = "clipboard_update" && e.seq < u.seq && (match clipSeqOf e with Some n -> n > a && n < b | None -> false))
            if between then Some(cp, Link.Inferred(tr c "直前のコピー（間に別のクリップボード変更あり）" "the copy just before (another clipboard change in between)"))
            else Some(cp, Link.Certain(tr c "コピー後の最初のクリップボード変更（同じアプリ）" "the first clipboard change after the copy, same application"))
        | None, _ when (match cp.payload with Some(Payload.Input(aiTurn = Some _)) -> true | _ -> false) && u.t >= cp.t && (u.t - cp.t).TotalSeconds <= 1.0 ->
            // an answer's Copy button (the page's copy carries no clipboard number): the change right after it, by timing
            Some(cp, Link.Inferred(tr c "回答のコピー直後のクリップボード変更（同じアプリ、1 秒以内。番号なし、時刻で判定）" "the clipboard change right after the answer's copy (same application, within 1 s; no clipboard number, by timing)"))
        | _ when u.causedBy = Some cp.seq ->
            Some(cp, Link.Inferred(tr c "直前のコピー（同じアプリ、2 秒以内）" "the copy just before (same application, within 2 s)"))
        | _ -> Some(cp, Link.Inferred(tr c $"{secondsBetween cp.t u.t} 秒前のコピー（同じアプリ）" $"the copy {secondsBetween cp.t u.t} s earlier (same application)"))

and private copyNode (c: Ctx) (cp: Event) (link: Link option) : Node =
    guard c cp (fun () ->
        let verbWord = if cp.verb = "cut" then tr c "切り取り" "cut" else tr c "コピー" "copied"
        let range = rangeOf cp
        let src =
            match range with
            | Some r when r.address.IsSome -> rangeText r.book r.sheet r.address
            | _ ->
                match elementText cp, siteOf cp with
                | "", Some h -> h
                | "", None -> ""
                | t, _ -> t
        let via = match cp.payload with Some(Payload.Input(via = Some "command")) -> tr c "（コマンド）" " (command)" | _ -> ""
        let aiTurn = match cp.payload with Some(Payload.Input(aiTurn = a)) -> a | _ -> None
        let from =
            match aiTurn with
            | Some a ->
                match aiTurnNodes c a cp.seq with
                | Some n -> [ { n with link = Some(Link.Certain(tr c "回答の中でコピー" "copied inside this answer")) } ]
                | None -> [ unknown c $"AI の回答（{a}）からコピーしたが、その回答は記録にない" $"copied from an AI answer ({a}) that is not in the recording" ]
            | None ->
                match range with
                | Some r when r.address.IsSome -> [ excelRangeNode c r cp ]
                | _ ->
                    let tool = Catalog.ofUrl cp.subject.url |> Option.orElse (Catalog.ofExe (exeOf cp))
                    match tool with
                    | Some t when t.role = "ai_chat" ->
                        // a copy in an AI chat without a known turn: the last answer shown there before the copy
                        let answer =
                            c.events
                            |> List.filter (fun e -> e.verb = "ai_answer" && e.seq < cp.seq && (siteOf e = siteOf cp && siteOf cp <> None || siteOf cp = None && exeOf e = exeOf cp))
                            |> List.tryLast
                        match answer |> Option.bind (fun a -> a.subject.ref |> Option.bind (fun r -> aiTurnNodes c r cp.seq)) with
                        | Some n -> [ { n with link = Some(Link.Inferred(tr c "コピーの前にそのチャットで最後に表示された回答" "the last answer shown in that chat before the copy")) } ]
                        | None -> [ node "tool" None (tr c $"{t.name} の画面からコピー（回答は特定できない）" $"copied from {t.name} (the answer is not known)") t.name
                                       (Some(Link.Inferred(tr c "コピーしたアプリ / サイトが AI チャット" "the app / site is an AI chat"))) [] ]
                    | Some t when t.role = "ocr" || t.role = "translate" ->
                        let role = if t.role = "ocr" then "OCR" else tr c "翻訳" "translation"
                        [ node "tool" None (tr c $"{t.name} の結果（{role}）" $"result of {t.name} ({role})") $"{role} ({t.name})"
                              (Some(Link.Inferred(tr c "コピーしたアプリ / サイトの種類" "the kind of app / site copied from"))) [] ]
                    | _ -> []
        let srcJa = if src = "" then "" else " の " + src
        let srcEn = if src = "" then "" else ": " + src
        let srcBrief = if src = "" then "" else " " + src
        let place = where c cp
        node "copy" (Some cp)
            (tr c $"{hms cp.t} {place}{srcJa} で{verbWord}{via}" $"{hms cp.t} {verbWord}{via} in {place}{srcEn}")
            (tr c $"{place}{srcJa} から{verbWord}" $"{verbWord} from {place}{srcBrief}") link from)
        (fun () -> node "copy" (Some cp) (tr c $"{hms cp.t} コピー（上と同じ）" $"{hms cp.t} copy (see above)") "" link [])

/// A copied Excel range: the last recorded change of its first cell before the copy, followed further.
and private excelRangeNode (c: Ctx) (r: RangeRef) (cp: Event) : Node =
    let text = rangeText r.book r.sheet r.address
    // the asked cell's offset, wrapped by the copied range's size (a small range pasted into a larger one repeats)
    let source =
        match r.address |> Option.map Cells.areas with
        | Some((c1, r1, c2, r2) :: _) when c2 < Int32.MaxValue && r2 < Int32.MaxValue ->
            let w, h = c2 - c1 + 1, r2 - r1 + 1
            Some(c1 + fst c.offset % w, r1 + snd c.offset % h)
        | _ -> r.address |> Option.bind Cells.first
    let change =
        match source with
        | Some cell ->
            c.events
            |> List.filter (fun e ->
                e.verb = "sheet_change" && e.seq < cp.seq
                && (match e.payload with
                    | Some(Payload.Excel(book = b; sheet = sh; address = Some a)) ->
                        (r.book.IsNone || b |> Option.exists (fun b -> Cells.sameBook r.book.Value b))
                        && (r.sheet.IsNone || sh = r.sheet)
                        && Cells.contains a cell
                    | _ -> false))
            |> List.tryLast
        | None -> None
    let from =
        match change with
        | Some v ->
            c.asked <- source
            [ valueNode c v (Some(Link.Inferred(tr c "コピー前にこのセルが最後に変更された記録" "the last recorded change of this cell before the copy"))) ]
        | None -> [ unknown c "このセルの変更は記録にない（記録前からの値、数式、またはファイルから）" "no recorded change of this cell (there before the recording, a formula, or from a file)" ]
    node "range" None (tr c $"Excel の範囲 {text}" $"Excel range {text}") text (Some(Link.Certain(tr c "コピーした範囲" "the range copied"))) from

/// The AI turn `a`: its answer (before `limit`) explained by its prompt.
and private aiTurnNodes (c: Ctx) (a: string) (limit: int64) : Node option =
    let turn = c.events |> List.filter (fun e -> e.subject.kind = SubjectKind.AiTurn && e.subject.ref = Some a && e.seq < limit)
    let answer = turn |> List.filter (fun e -> e.verb = "ai_answer") |> List.tryLast
    let prompt = turn |> List.filter (fun e -> e.verb = "ai_prompt") |> List.tryLast
    match answer, prompt with
    | None, None -> None
    | Some ans, _ ->
        let turnIndex =
            ans.subject.turnIndex |> Option.orElse (match ans.payload with Some(Payload.AiAnswer n) -> Some n | _ -> None)
        let turnText = match turnIndex with Some n -> tr c $"、{n} 回目" $", turn {n}" | None -> ""
        let from =
            match prompt with
            | Some p -> [ promptNode c p (Some(Link.Certain(tr c "同じターン" "same turn"))) ]
            | None -> [ unknown c "このターンのプロンプトは記録にない" "the prompt of this turn is not in the recording" ]
        Some(node "ai_answer" (Some ans) (tr c $"{hms ans.t} AI の回答（{where c ans}{turnText}）" $"{hms ans.t} AI answer ({where c ans}{turnText})")
                 (tr c $"{where c ans} の AI 回答{turnText}" $"AI answer in {where c ans}{turnText}") None from)
    | None, Some p -> Some(promptNode c p None)

and private promptNode (c: Ctx) (p: Event) (link: Link option) : Node =
    guard c p (fun () ->
        match p.payload with
        | Some(Payload.AiPrompt(site, kind, _, text, attachments)) ->
            let place = match Catalog.hostOf site with Some h -> h | None -> site
            let conv = p.subject.conversationHash
            let turnText = match p.subject.turnIndex with Some n -> tr c $"、{n} 回目" $", turn {n}" | None -> ""
            let textPart = match text with ValueRepr.Text t -> " " + Text.quote t | _ -> ""
            let attachText =
                if attachments.IsEmpty then "" else tr c $"、添付 {attachments.Length} 件" $", {attachments.Length} attachment(s)"
            let fromAttachments = attachments |> List.map (attachmentNode c p)
            // nothing attached is linked: an image pasted into the same chat since its previous prompt
            let pasted =
                if fromAttachments |> List.exists (fun n -> not n.from.IsEmpty) then []
                else
                    let previous =
                        c.events
                        |> List.filter (fun e -> e.verb = "ai_prompt" && e.seq < p.seq && e.subject.conversationHash = conv && conv.IsSome)
                        |> List.tryLast
                        |> Option.map (fun e -> e.seq)
                        |> Option.defaultValue 0L
                    c.events
                    |> List.filter (fun e ->
                        e.verb = "paste" && e.seq < p.seq && e.seq > previous && secondsBetween e.t p.t <= 600
                        && (siteOf e = siteOf p && siteOf p <> None || siteOf p = None && exeOf e = exeOf p))
                    |> List.choose (fun e ->
                        match clipSeqOf e |> Option.bind (fun n -> updateWithClipSeq c n e.seq) with
                        | Some u when (match u.payload with Some(Payload.Clipboard(formats = f)) -> isBitmap f | _ -> false) -> Some(e, u)
                        | _ -> None)
                    |> List.tryLast
                    |> Option.map (fun (e, u) ->
                        node "attachment" (Some e) (tr c $"{hms e.t} 同じチャットに画像を貼り付け" $"{hms e.t} image pasted into the same chat") (tr c "画像" "image")
                            (Some(Link.Inferred(tr c $"プロンプトの {secondsBetween e.t p.t} 秒前に同じチャットへ貼り付けた画像" $"image pasted into the same chat {secondsBetween e.t p.t} s before the prompt")))
                            [ clipNode c u (Some(Link.Certain(tr c "同じクリップボード番号" "same clipboard sequence number"))) ])
                    |> Option.toList
            node "ai_prompt" (Some p)
                (tr c $"{hms p.t} AI へのプロンプト（種類: {kindWord c kind}、{place}{turnText}{attachText}）{textPart}"
                     $"{hms p.t} AI prompt (kind: {kindWord c kind}, {place}{turnText}{attachText}){textPart}")
                (tr c $"プロンプト（{kindWord c kind}）" $"prompt ({kindWord c kind})") link (fromAttachments @ pasted)
        | _ -> node "ai_prompt" (Some p) (tr c $"{hms p.t} AI へのプロンプト" $"{hms p.t} AI prompt") (tr c "プロンプト" "prompt") link [])
        (fun () -> node "ai_prompt" (Some p) (tr c $"{hms p.t} プロンプト（上と同じ）" $"{hms p.t} prompt (see above)") "" link [])

and private attachmentNode (c: Ctx) (p: Event) (a: AiAttachment) : Node =
    let size = a.size |> Option.map (fun s -> ", " + Text.size s) |> Option.defaultValue ""
    let kindText =
        match a.kind with
        | "clipboard_image" -> tr c "貼り付けた画像" "pasted image"
        | "image" -> tr c "画像" "image"
        | "file" -> tr c "ファイル" "file"
        | k -> k
    let attached = Some(Link.Certain(tr c "プロンプトに添付" "attached to the prompt"))
    let from =
        match a.clipSeq with
        | Some n ->
            match updateWithClipSeq c n p.seq with
            | Some u -> [ clipNode c u (Some(Link.Certain(tr c "同じクリップボード番号" "same clipboard sequence number"))) ]
            | None -> [ unknown c "貼り付けた画像のクリップボード変更は記録にない" "the clipboard change of the pasted image is not in the recording" ]
        | None when a.kind = "image" || a.kind = "file" ->
            // a file or uploaded image: a screen capture shortly before the prompt
            c.events
            |> List.filter (fun e -> e.verb = "screen_capture" && e.seq < p.seq && secondsBetween e.t p.t <= 300)
            |> List.tryLast
            |> Option.map (fun s ->
                captureNode c s (Some(Link.Inferred(tr c $"プロンプトの {secondsBetween s.t p.t} 秒前の画面キャプチャ（保存して添付した可能性）" $"a screen capture {secondsBetween s.t p.t} s before the prompt (possibly saved and attached)"))))
            |> Option.toList
        | None -> []
    let mtime =
        match a.mtime with
        | Some t ->
            let at = t.ToString("yyyy-MM-dd HH:mm", inv)
            tr c $"、更新 {at}" $", modified {at}"
        | None -> ""
    node "attachment" None (tr c $"添付: {kindText}{size}{mtime}" $"attachment: {kindText}{size}{mtime}") kindText attached from

and private typedNode (c: Ctx) (v: Event) (k: Event) (link: Link option) : Node =
    let count = match k.count with Some n -> tr c $"（{n} キー）" $" ({n} keys)" | None -> ""
    let keys = match k.payload with Some(Payload.Input(keys = Some ks)) -> " " + ks | _ -> ""
    let view =
        c.events
        |> List.filter (fun e -> e.verb = "foreground" && e.seq < k.seq && e.app.IsSome && exeOf e <> exeOf v && secondsBetween e.t k.t <= 300)
        |> List.tryLast
        |> Option.map (fun f ->
            let title = f.subject.name |> Option.orElse (f.app |> Option.bind (fun a -> a.title)) |> Option.map (fun t -> " " + Text.quote t) |> Option.defaultValue ""
            node "view" (Some f) (tr c $"{hms f.t} 直前に前面にあった画面: {exeOf f}{title}" $"{hms f.t} in front just before: {exeOf f}{title}")
                (tr c $"入力前に見ていた {exeOf f}{title}" $"{exeOf f}{title} in view before")
                (Some(Link.Inferred(tr c "手入力。直前に前面だった画面を見て入力した可能性（低い確度）" "typed; possibly copied by eye from the window in front just before (low confidence)"))) [])
        |> Option.toList
    node "typed" (Some k) (tr c $"{hms k.t} キーボードで入力{count}{keys}" $"{hms k.t} typed{count}{keys}") (tr c "手入力" "typed") link view

and private valueNode (c: Ctx) (v: Event) (link: Link option) : Node =
    guard c v (fun () ->
        let target =
            match v.payload with
            | Some(Payload.Excel(book, sheet, address, _, _, _, _, _, _)) -> rangeText book sheet address
            | _ -> elementText v
        let value =
            match v.after with
            | Some(ValueRepr.Text t) -> " " + Text.quote t
            | Some(ValueRepr.Masked(ty, len, _)) -> tr c $"（{ty} {len}文字、伏せ字）" $" ({ty}, {len} chars, masked)"
            | _ -> ""
        let address = match v.payload with Some(Payload.Excel(address = a)) -> a | _ -> None
        // the asked cell's offset in the changed (pasted) range, for the copied source range further back
        c.offset <-
            match c.asked, address |> Option.bind Cells.first with
            | Some(ac, ar), Some(fc, fr) when ac >= fc && ar >= fr -> ac - fc, ar - fr
            | _ -> 0, 0
        c.asked <- None
        let cause = v.causedBy |> Option.bind c.bySeq.TryFind
        let from =
            match cause with
            | Some p when p.verb = "paste" ->
                let sameRange =
                    match rangeOf p, address with
                    | Some r, Some a -> r.address |> Option.exists (fun pa -> pa.Replace("$", "") = a.Replace("$", "") || (Cells.first a |> Option.exists (Cells.contains pa)))
                    | _ -> false
                let l =
                    if v.causeConfidence = Some CauseConfidence.SameElement then Link.Certain(tr c "この変更の原因（同じ要素）" "the cause of this change (same element)")
                    elif sameRange then Link.Certain(tr c "選択していた範囲への貼り付け" "pasted into this range (the selection)")
                    elif v.causeConfidence = Some CauseConfidence.SameProcess then Link.Inferred(tr c "変更の直前、同じアプリでの貼り付け" "the paste just before the change, same application")
                    else Link.Inferred(tr c "変更の直前の貼り付け（時刻のみ一致）" "the paste just before the change (time only)")
                [ pasteNode c p (Some l) ]
            | Some k when k.verb = "key" || k.verb = "shortcut" && (match k.payload with Some(Payload.Input(keys = Some ks)) -> ks.StartsWith "F" | _ -> false) ->
                [ typedNode c v k (Some(Link.Inferred(tr c "変更の直前のキー入力" "the key input just before the change"))) ]
            | Some i ->
                let text = ($"{hms i.t} {i.verb} {elementText i}").TrimEnd()
                [ node "input" (Some i) text i.verb
                      (Some(Link.Inferred(tr c "変更の直前の操作（貼り付けでもキー入力でもない）" "the input just before the change (neither a paste nor typing)"))) [] ]
            | None ->
                // no recorded cause: the same text as a clipboard content (keyed hash)
                let hash = match v.after with Some(ValueRepr.Masked(_, _, Some h)) -> Some h | _ -> None
                let clip =
                    hash
                    |> Option.bind (fun h ->
                        c.events
                        |> List.filter (fun e -> e.verb = "clipboard_update" && e.seq < v.seq && (match e.payload with Some(Payload.Clipboard(textHash = Some h2)) -> h2 = h | _ -> false))
                        |> List.tryLast)
                match clip with
                | Some u -> [ clipNode c u (Some(Link.Inferred(tr c "長さとハッシュがクリップボードの内容と一致" "length and hash match a clipboard content"))) ]
                | None -> [ unknown c "原因の操作は記録にない（アプリが設定した値、または入力が記録されていない）" "no recorded cause (set by the application, or the input was not recorded)" ]
        node "value" (Some v)
            (tr c $"{hms v.t} {exeOf v} の {target} に値が入った{value}" $"{hms v.t} value written to {target} in {exeOf v}{value}")
            (tr c $"{hm v.t} {target}" $"{hm v.t} {target}") link from)
        (fun () -> node "value" (Some v) (tr c $"{hms v.t} 値（上と同じ）" $"{hms v.t} value (see above)") "" link [])

and private pasteNode (c: Ctx) (p: Event) (link: Link option) : Node =
    guard c p (fun () ->
        let keys =
            match p.payload with
            | Some(Payload.Input(keys = Some k)) -> k
            | Some(Payload.Input(via = Some "command")) -> tr c "コマンド" "command"
            | _ -> ""
        let into =
            match rangeOf p with
            | Some r when r.address.IsSome -> rangeText r.book r.sheet r.address
            | _ -> elementText p
        let from =
            match clipSeqOf p with
            | Some n ->
                match updateWithClipSeq c n p.seq with
                | Some u -> [ clipNode c u (Some(Link.Certain(tr c $"同じクリップボード番号 clip#{n}" $"same clipboard sequence number clip#{n}"))) ]
                | None ->
                    [ unknown c "貼り付けた内容のコピーは記録にない（クリップボード履歴・Office のクリップボード、または記録開始前のコピー）"
                          "the pasted content was not copied while recording (clipboard history, the Office clipboard, or copied before the recording)" ]
            | None ->
                match c.events |> List.filter (fun e -> e.verb = "clipboard_update" && e.seq < p.seq) |> List.tryLast with
                | Some u -> [ clipNode c u (Some(Link.Inferred(tr c "貼り付け前の最後のクリップボード変更（番号は未記録）" "the last clipboard change before the paste (no sequence number recorded)"))) ]
                | None -> [ unknown c "貼り付け前のクリップボード変更は記録にない" "no clipboard change recorded before the paste" ]
        let intoText = if into = "" then "" else tr c $" の {into}" $" into {into}"
        let keysText = if keys = "" then "" else $" ({keys})"
        node "paste" (Some p)
            (tr c $"{hms p.t} {where c p}{intoText} に貼り付け{keysText}" $"{hms p.t} pasted{intoText} in {where c p}{keysText}")
            (tr c $"{hm p.t} 貼り付け" $"{hm p.t} pasted") link from)
        (fun () -> node "paste" (Some p) (tr c $"{hms p.t} 貼り付け（上と同じ）" $"{hms p.t} paste (see above)") "" link [])

// ---- entry points -----------------------------------------------------------------------------------------------

let private context ja (events: Event list) =
    { ja = ja
      events = events |> List.sortBy (fun e -> e.seq)
      bySeq = events |> List.map (fun e -> e.seq, e) |> Map.ofList
      visited = HashSet()
      depth = 0
      asked = None
      offset = (0, 0) }

/// The lineage of the value of one event (value_change / text_change / sheet_change / paste / copy / clipboard_update
/// / ai_prompt / ai_answer / screen_capture).
let private ofEvent (c: Ctx) (e: Event) : Result<Node, string> =
    match e.verb with
    | "value_change" | "text_change" | "sheet_change" | "name_change" -> Ok(valueNode c e None)
    | "paste" -> Ok(pasteNode c e None)
    | "copy" | "cut" -> Ok(copyNode c e None)
    | "clipboard_update" -> Ok(clipNode c e None)
    | "ai_prompt" -> Ok(promptNode c e None)
    | "ai_answer" ->
        match e.subject.ref |> Option.bind (fun r -> aiTurnNodes c r (e.seq + 1L)) with
        | Some n -> Ok n
        | None -> Ok(node "ai_answer" (Some e) (tr c $"{hms e.t} AI の回答" $"{hms e.t} AI answer") "" None [])
    | "screen_capture" -> Ok(captureNode c e None)
    | v ->
        Error(tr c $"イベント #{e.seq}（{v}）は値・貼り付け・コピー・クリップボード・AI・キャプチャのイベントではない"
                  $"event #{e.seq} ({v}) is not a value, paste, copy, clipboard, AI or capture event")

/// Builds the lineage tree of a target. `ja` = Japanese text, else English.
let build (ja: bool) (events: Event list) (target: Target) : Result<Node, string> =
    let c = context ja events
    match target with
    | Target.Seq n ->
        match c.bySeq.TryFind n with
        | Some e -> ofEvent c e
        | None -> Error(tr c $"イベント #{n} は記録にない" $"no event #{n} in the recording")
    | Target.Ref r ->
        let ofRef = c.events |> List.filter (fun e -> e.subject.ref = Some r)
        let value = ofRef |> List.filter (fun e -> e.verb = "value_change" || e.verb = "text_change") |> List.tryLast
        let paste = ofRef |> List.filter (fun e -> e.verb = "paste") |> List.tryLast
        match value, paste with
        | Some v, Some p when p.seq > v.seq -> Ok(pasteNode c p None)
        | Some v, _ -> Ok(valueNode c v None)
        | None, Some p -> Ok(pasteNode c p None)
        | None, None -> Error(tr c $"{r} の値の変更も貼り付けも記録にない" $"no value change or paste of {r} in the recording")
    | Target.Excel(book, sheet, cell) ->
        match Cells.tryCell cell with
        | None -> Error(tr c $"セル {cell} を読めない" $"cannot read the cell {cell}")
        | Some at ->
            let change =
                c.events
                |> List.filter (fun e ->
                    e.verb = "sheet_change"
                    && (match e.payload with
                        | Some(Payload.Excel(book = b; sheet = sh; address = Some a)) ->
                            (book.IsNone || b |> Option.exists (Cells.sameBook book.Value))
                            && (sheet.IsNone || sh |> Option.exists (fun s -> String.Equals(s, sheet.Value, StringComparison.OrdinalIgnoreCase)))
                            && Cells.contains a at
                        | _ -> false))
                |> List.tryLast
            match change with
            | Some v ->
                c.asked <- Some at
                Ok(valueNode c v None)
            | None ->
                let name = rangeText book sheet (Some cell)
                Error(tr c $"{name} の変更は記録にない" $"no recorded change of {name}")

/// True when the lineage reaches a source beyond the paste: a copy, an Excel range, an AI turn, an attachment, a
/// screen capture, an OCR / translation tool.
let isInformative (n: Node) =
    let rec go (n: Node) =
        List.contains n.kind [ "copy"; "range"; "ai_answer"; "ai_prompt"; "attachment"; "screen_capture"; "ocr"; "tool" ] || List.exists go n.from
    go n

let private linkLabel ja (l: Link) =
    match l with
    | Link.Certain r -> (if ja then "確実: " else "certain: ") + r
    | Link.Inferred r -> (if ja then "推定: " else "inferred: ") + r
    | Link.Unknown _ -> if ja then "不明" else "unknown"

/// The tree as text, one step per line, indented by depth: `← [certain: reason] #seq text`.
let render (ja: bool) (root: Node) : string =
    let sb = System.Text.StringBuilder()
    let rec go depth (n: Node) =
        let indent = String(' ', depth * 2)
        let seq = n.seq |> Option.map (fun s -> $"#{s} ") |> Option.defaultValue ""
        match n.link with
        | None -> sb.Append(indent).Append(seq).Append(n.text).Append('\n') |> ignore
        | Some(Link.Unknown r) -> sb.Append(indent).Append("← ? ").Append(r).Append('\n') |> ignore
        | Some l -> sb.Append(indent).Append("← [").Append(linkLabel ja l).Append("] ").Append(seq).Append(n.text).Append('\n') |> ignore
        for f in n.from do
            go (depth + 1) f
    go 0 root
    sb.ToString()

/// One line: the steps' brief forms from the target back to the origin, `←`-joined; inferred steps marked.
let summary (ja: bool) (root: Node) : string =
    let parts = ResizeArray<string>()
    let rec go (n: Node) =
        let shown = n.kind <> "range" && (n.kind <> "clipboard" || not (n.from |> List.exists (fun f -> List.contains f.kind [ "copy"; "screen_capture"; "ocr"; "clipboard" ])))
        if n.brief <> "" && shown then
            let mark = match n.link with Some(Link.Inferred _) -> (if ja then "（推定）" else " (inferred)") | _ -> ""
            parts.Add(n.brief + mark)
        for f in n.from do
            go f
    go root
    String.Join(" ← ", parts)

/// The answer to a lineage question as text: the one-line summary, then the tree; or as indented JSON
/// (`{"summary": …, "tree": Node}`). `Error` = the target was not found (the message says why).
let answer (ja: bool) (asJson: bool) (events: Event list) (target: Target) : Result<string, string> =
    build ja events target
    |> Result.map (fun n ->
        if asJson then
            let o = JsonObject()
            o["summary"] <- JsonValue.Create(summary ja n)
            o["tree"] <- JsonNode.Parse(Json.serialize n)
            o.ToJsonString(Json.indentedOptions)
        else summary ja n + "\n\n" + render ja n)

/// For C# callers (the CLI): one of `excel` ("Book!Sheet!B3"), `seq` or `elementRef` names the target; `lang` "ja" |
/// "en". `Ok` false = `Text` is the reason.
type LineageResult = { Ok: bool; Text: string }

type LineageQuery =
    static member Run(lines: string seq, excel: string, seq: Nullable<int64>, elementRef: string, lang: string, json: bool) : LineageResult =
        let ja = not (isNull lang) && lang.Trim().ToLowerInvariant().StartsWith "ja"
        let target =
            if not (String.IsNullOrWhiteSpace excel) then
                match Target.tryParseExcel excel with
                | Some t -> Ok t
                | None -> Error((if ja then "Excel のセルを読めない: " else "cannot read the Excel cell: ") + excel + " (Book!Sheet!B3)")
            elif seq.HasValue then Ok(Target.Seq seq.Value)
            elif not (String.IsNullOrWhiteSpace elementRef) then Ok(Target.Ref(elementRef.Trim()))
            else Error(if ja then "対象（--excel / --seq / --ref）がない" else "no target (--excel, --seq or --ref)")
        match target |> Result.bind (answer ja json (Json.parseJsonl lines)) with
        | Ok text -> { Ok = true; Text = text }
        | Error why -> { Ok = false; Text = why }
