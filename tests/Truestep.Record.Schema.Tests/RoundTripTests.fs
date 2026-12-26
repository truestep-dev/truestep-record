module Truestep.Record.Schema.Tests.RoundTripTests

open System
open System.IO
open Xunit
open Truestep.Record.Schema

let sampleLines () =
    File.ReadAllLines(Paths.file "samples/events-sample.jsonl")
    |> Array.filter (fun l -> not (String.IsNullOrWhiteSpace l))

[<Fact>]
let ``sample events round-trip byte for byte`` () =
    for line in sampleLines () do
        let ev = Json.deserialize<Event> line
        Assert.Equal(line, Json.serialize ev)

[<Fact>]
let ``sample events are valid against the JSON Schema`` () =
    let lines = sampleLines ()
    Assert.True(lines.Length >= 20, "sample too small")
    for line in lines do
        match SchemaValidation.validate "event" line with
        | [] -> ()
        | errs -> failwithf "invalid sample event:\n%s\n%s" line (String.Join("\n", errs))

[<Fact>]
let ``sample sequence numbers are 1..n and causedBy points backwards`` () =
    let evs = sampleLines () |> Json.parseJsonl
    Assert.Equal<int64 list>([ 1L .. int64 evs.Length ], evs |> List.map (fun e -> e.seq))
    for e in evs do
        match e.causedBy with
        | Some c -> Assert.True(c < e.seq, $"#{e.seq} causedBy #{c}")
        | None -> ()

[<Fact>]
let ``element table sample round-trips and validates`` () =
    let text = File.ReadAllText(Paths.file "samples/elements-sample.json")
    let table = Json.deserialize<ElementTable> text
    Assert.Equal(text.TrimEnd(), Json.serializeIndented table)
    Assert.Empty(SchemaValidation.validate "elementTable" text)
    let e12 = ElementTable.tryFind "e12" table |> Option.get
    Assert.Equal(DurableRef "rec-20261201-090000-7f3a:e12", e12.durableRef)
    Assert.Equal(Some "txtCustomer", e12.descriptor.automationId)

let private t0 = DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours 9.0)

/// One event per payload case (and per ValueRepr case), built in F#: catches schema drift in either direction.
let everyPayload: Payload list =
    [ Payload.Window(Some "0x1A2B", Some "w1", Some true)
      Payload.Dialog(Some "Done", Some "#32770", [ "OK" ], [ "Done" ], Some { pid = 1; exe = "app.exe"; title = Some "App" }, Some true, Some "Question", Some "Yes")
      Payload.Element(Some "Value", Some "Win32")
      Payload.Input(Some "Ctrl+S", None, None, None, None, None, None)
      Payload.Input(None, Some "a3", Some 4711L, Some "command", Some { book = Some "b.xlsx"; sheet = Some "S"; address = Some "$B$3" }, None, None)
      Payload.AiPrompt("https://chatgpt.com", "ocr", Some "0123456789abcdef0123456789abcdef", ValueRepr.NotRead,
                       [ { kind = "image"; nameHash = Some "0123456789abcdef0123456789abcdef"; size = Some 1024L
                           mtime = Some(DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours 9.)); clipSeq = None }
                         { kind = "clipboard_image"; nameHash = None; size = None; mtime = None; clipSeq = Some 7L } ])
      Payload.AiPrompt("https://claude.ai", "other", None, ValueRepr.Text "hi", [])
      Payload.AiAnswer 3
      Payload.Clipboard([ "CF_UNICODETEXT" ], Some 3, Some "hmac:0123456789abcdef", None, None, None, None)
      Payload.Clipboard([ "CF_DIB" ], None, None, Some "EXCEL.EXE", Some 4712L, Some true, Some { book = Some "b.xlsx"; sheet = None; address = Some "$A$1:$B$2" })
      Payload.ScreenCapture("ScreenClippingHost.exe", "region", Some { x = 80; y = 120; width = 640; height = 200 },
                            [ { exe = "OrderApp.exe"; windowRef = Some "w4"; title = Some "Orders"; elementRef = Some "e9" }
                              { exe = "(not recorded app)"; windowRef = None; title = None; elementRef = None } ],
                            Some 4713L, Some 640, Some 200)
      Payload.File(Some @"~\old.txt", Some 10L)
      Payload.Excel(Some "b.xlsx", Some "S", Some "$A$1:$B$2", Some 4L, Some 1,
                    Some [ ValueRepr.Empty; ValueRepr.NotRead; ValueRepr.Text "x"; ValueRepr.Masked("number", 1, None) ],
                    Some false, Some true, Some true)
      Payload.Session(Some 2)
      Payload.Ime("0x0411", false, None)
      Payload.Responsiveness(Responsiveness.NotResponding, 5000)
      Payload.Process(Some -1)
      Payload.Mark "m"
      Payload.Recording(RecordingState.Stopped, None, None, None)
      Payload.Recording(RecordingState.Stopped, Some "expired", Some(DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours 9.)), None)
      Payload.SourceHealth(Source.Com, HealthState.Degraded, 3L, 1L, Some "RPC_E_CALL_REJECTED")
      // replay facts (docs/event-schema.md#replay-facts)
      Payload.Input(None, None, None, None, None,
                    Some { automationId = Some 1; name = Some 2; path = None; scope = Some "container" },
                    Some { enabled = true; offscreen = Some false; readOnly = Some false; patterns = [ "Invoke"; "ScrollItem" ]
                           enabledAt = Some(DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours 9.)) })
      Payload.Recording(RecordingState.Started, None, None,
                        Some { os = "Microsoft Windows 10.0.26100"; dpi = Some 144; screens = [ { width = 1920; height = 1080 } ]; uiLanguage = Some "ja-JP" })
      Payload.AppSeen("EXCEL.EXE", Some "16.0.17928.20114", Some "16.0.17928.20114", Some 64, Some AppTech.Office)
      Payload.Busy("wait", Some 1250) ]

[<Fact>]
let ``every payload case round-trips and validates`` () =
    let cases = FSharp.Reflection.FSharpType.GetUnionCases(typeof<Payload>)
    Assert.Equal(cases.Length, everyPayload |> List.map (fun p -> (FSharp.Reflection.FSharpValue.GetUnionFields(p, typeof<Payload>) |> fst).Name) |> List.distinct |> List.length)
    everyPayload
    |> List.iteri (fun i p ->
        let e =
            { Event.create "rec-test" (int64 i + 1L) t0 [ Source.Recorder ] (Subject.empty SubjectKind.Element) "test_verb" with
                payload = Some p
                partial = Some true
                partialReason = Some "test"
                count = Some 2
                actor = Some Actor.App
                before = Some(ValueRepr.Text "a")
                after = Some(ValueRepr.Masked("string", 2, Some "hmac:fedcba9876543210")) }
        let json = Json.serialize e
        Assert.Equal(e, Json.deserialize<Event> json)
        match SchemaValidation.validate "event" json with
        | [] -> ()
        | errs -> failwithf "%s\n%s" json (String.Join("\n", errs)))

[<Fact>]
let ``JSON conventions: internal kind tag, unwrapped fieldless cases, None omitted`` () =
    let e =
        { Event.create "rec-x" 1L t0 [ Source.WinEvent; Source.Uia ] (Subject.empty SubjectKind.Dialog) "dialog_open" with
            payload = Some(Payload.Dialog(None, None, [ "OK" ], [], None, None, None, None)) }
    let json = Json.serialize e
    Assert.Contains("\"source\":[\"WinEvent\",\"Uia\"]", json)
    Assert.Contains("\"subject\":{\"kind\":\"Dialog\"}", json)
    Assert.Contains("\"payload\":{\"kind\":\"Dialog\",\"buttons\":[\"OK\"],\"text\":[]}", json)
    Assert.DoesNotContain("null", json)
    Assert.DoesNotContain("Item1", json)
    Assert.DoesNotContain("causedBy", json)

[<Fact>]
let ``actor and causeConfidence are written as camelCase strings`` () =
    let e =
        { Event.create "rec-x" 2L t0 [ Source.Uia ] (Subject.empty SubjectKind.Element) "invoke" with
            actor = Some Actor.User
            causedBy = Some 1L
            causeConfidence = Some CauseConfidence.SameElement }
    let json = Json.serialize e
    Assert.Contains("\"actor\":\"user\"", json)
    Assert.Contains("\"causedBy\":1,\"causeConfidence\":\"sameElement\"", json)
    Assert.Equal(e, Json.deserialize<Event> json)
    Assert.Empty(SchemaValidation.validate "event" json)
    // causeConfidence without causedBy is invalid
    Assert.NotEmpty(SchemaValidation.validate "event" (Json.serialize { e with causedBy = None }))

[<Fact>]
let ``causedBy always points backwards at an input-family event, with a confidence`` () =
    let evs = sampleLines () |> Json.parseJsonl
    let bySeq s = evs |> List.find (fun e -> e.seq = s)
    for e in evs do
        match e.causedBy with
        | Some c ->
            Assert.True(Verbs.isInput (bySeq c).verb, $"#{e.seq} causedBy #{c} ({(bySeq c).verb})")
            Assert.True(e.causeConfidence.IsSome, $"#{e.seq} has no causeConfidence")
        | None -> Assert.True(e.causeConfidence.IsNone, $"#{e.seq}")

[<Fact>]
let ``sample actors are exactly what Actor.derive gives`` () =
    for e in sampleLines () |> Json.parseJsonl do
        Assert.True((Actor.ofEvent e = e.actor), $"#{e.seq} {e.verb}: written {e.actor}, derived {Actor.ofEvent e}")

[<Fact>]
let ``actor derivation`` () =
    let d verb kind hasApp cause = Actor.derive verb kind hasApp cause
    Assert.Equal(Some Actor.User, d "click" SubjectKind.Element true None)
    Assert.Equal(Some Actor.User, d "ai_prompt" SubjectKind.AiTurn true None)
    Assert.Equal(Some Actor.User, d "screen_capture" SubjectKind.Process false None)
    Assert.Equal(Some Actor.App, d "ai_answer" SubjectKind.AiTurn true None)
    Assert.Equal(Some Actor.User, d "shortcut" SubjectKind.Element false None)
    Assert.Equal(Some Actor.User, d "mark" SubjectKind.Recording false None)
    Assert.Equal(Some Actor.User, d "dialog_open" SubjectKind.Dialog true (Some CauseConfidence.SameProcess))
    Assert.Equal(Some Actor.User, d "invoke" SubjectKind.Element true (Some CauseConfidence.SameElement))
    Assert.Equal(Some Actor.User, d "file_changed" SubjectKind.File true (Some CauseConfidence.SameProcess))
    Assert.Equal(Some Actor.App, d "dialog_open" SubjectKind.Dialog true None)
    Assert.Equal(Some Actor.App, d "value_change" SubjectKind.Element true (Some CauseConfidence.TimeWindowOnly))
    Assert.Equal(Some Actor.System, d "file_changed" SubjectKind.File true None)
    Assert.Equal(Some Actor.System, d "session_lock" SubjectKind.Session false None)
    Assert.Equal(Some Actor.System, d "recording_state" SubjectKind.Recording false None)
    Assert.Equal(Some Actor.System, d "source_health" SubjectKind.Source false None)
    Assert.Equal(Some Actor.System, d "file_changed" SubjectKind.File false (Some CauseConfidence.TimeWindowOnly))
    Assert.Equal(None, d "window_show" SubjectKind.Window false None)
    // the C#-facing wrapper speaks JSON names
    Assert.Equal("user", Actor.Derive("invoke", "Element", true, "sameElement"))
    Assert.Equal("app", Actor.Derive("dialog_open", "Dialog", true, null))
    Assert.Equal("system", Actor.Derive("session_unlock", "Session", false, null))
    Assert.Null(Actor.Derive("window_show", "Window", false, null))

[<Fact>]
let ``sample covers the value representations, element paths, the WPF validation star and dialogs`` () =
    let evs = sampleLines () |> Json.parseJsonl
    let changes = evs |> List.filter (fun e -> e.verb = "value_change")
    Assert.Contains(changes, fun e -> e.after = Some ValueRepr.NotRead)
    Assert.Contains(changes, fun e -> match e.after with Some(ValueRepr.Masked(_, _, None)) -> true | _ -> false)
    Assert.Contains(changes, fun e -> match e.after with Some(ValueRepr.Masked(_, _, Some _)) -> true | _ -> false)
    Assert.Contains(changes, fun e -> match e.after with Some(ValueRepr.Text _) -> true | _ -> false)
    Assert.Contains(evs, fun e -> e.subject.kind = SubjectKind.Element && e.subject.path.IsSome)
    let bySeq s = evs |> List.find (fun e -> e.seq = s)
    // star: the click is the cause of the invoke AND of the validation error, not a chain through invoke
    let status = evs |> List.find (fun e -> e.verb = "itemstatus_change")
    let click = bySeq status.causedBy.Value
    Assert.Equal("click", click.verb)
    let invoke = evs |> List.find (fun e -> e.verb = "invoke" && e.causedBy = Some click.seq)
    Assert.Equal(Some CauseConfidence.SameElement, invoke.causeConfidence)
    let dialog = evs |> List.findBack (fun e -> e.verb = "dialog_open")
    match dialog.payload with
    | Some(Payload.Dialog(owner = Some owner)) -> Assert.Equal("StockLookup.exe", owner.exe)
    | p -> failwithf "unexpected payload %A" p
    Assert.Equal("click", (bySeq dialog.causedBy.Value).verb)
    Assert.Contains(evs, fun e -> e.verb = "dialog_close" && e.subject.ref = dialog.subject.ref)
    for verb in [ "session_lock"; "session_unlock" ] do
        Assert.Contains(evs, fun e -> e.verb = verb)

[<Fact>]
let ``a click inside a dialog is tied to its dialog_open by subject.topLevelRef`` () =
    let evs = sampleLines () |> Json.parseJsonl
    let opened = evs |> List.filter (fun e -> e.verb = "dialog_open")
    Assert.NotEmpty(opened)
    for d in opened do
        let dref = d.subject.ref.Value
        Assert.Equal("click", (evs |> List.find (fun e -> Some e.seq = d.causedBy)).verb)
        let inside = evs |> List.filter (fun e -> e.verb = "click" && e.subject.topLevelRef = Some dref)
        let click = Assert.Single(inside)
        Assert.True(click.seq > d.seq)
        let close = evs |> List.find (fun e -> e.verb = "dialog_close" && e.subject.ref = Some dref)
        Assert.Equal(Some click.seq, close.causedBy)
    // elements outside dialogs name their top-level window
    for e in evs |> List.filter (fun e -> e.subject.kind = SubjectKind.Element) do
        Assert.True(e.subject.topLevelRef.IsSome, $"#{e.seq}")

/// samples/browser-sample.jsonl: what the browser probe writes (docs/browser.md), with schema 0.2 unchanged.
let browserSampleLines () =
    File.ReadAllLines(Paths.file "samples/browser-sample.jsonl")
    |> Array.filter (fun l -> not (String.IsNullOrWhiteSpace l))

[<Fact>]
let ``browser sample round-trips, validates, and its causes and actors are consistent`` () =
    let lines = browserSampleLines ()
    for line in lines do
        Assert.Equal(line, Json.serialize (Json.deserialize<Event> line))
        match SchemaValidation.validate "event" line with
        | [] -> ()
        | errs -> failwithf "invalid browser sample event:\n%s\n%s" line (String.Join("\n", errs))
    let evs = lines |> Json.parseJsonl
    Assert.Equal<int64 list>([ 1L .. int64 evs.Length ], evs |> List.map (fun e -> e.seq))
    let bySeq s = evs |> List.find (fun e -> e.seq = s)
    for e in evs do
        Assert.True((Actor.ofEvent e = e.actor), $"#{e.seq} {e.verb}: written {e.actor}, derived {Actor.ofEvent e}")
        match e.causedBy with
        | Some c -> Assert.True(c < e.seq && Verbs.isInput (bySeq c).verb, $"#{e.seq} causedBy #{c}")
        | None -> ()
        if e.source |> List.contains Source.Browser then
            Assert.True(e.subject.url.IsSome, $"#{e.seq} has no url")
            Assert.DoesNotContain("?", e.subject.url.Value)
            match e.subject.path |> Option.filter (fun _ -> e.subject.kind = SubjectKind.Element) with
            | Some p -> Assert.True((ElementPath.tryParse p).IsSome, $"#{e.seq} path {p}")
            | None -> ()

/// samples/lineage-sample.jsonl: a capture → AI prompt (OCR) → answer → copy → paste into Excel chain (docs/lineage.md).
[<Fact>]
let ``lineage sample round-trips, validates, and its causes, actors and clipSeqs are consistent`` () =
    let lines = File.ReadAllLines(Paths.file "samples/lineage-sample.jsonl") |> Array.filter (fun l -> not (String.IsNullOrWhiteSpace l))
    for line in lines do
        Assert.Equal(line, Json.serialize (Json.deserialize<Event> line))
        match SchemaValidation.validate "event" line with
        | [] -> ()
        | errs -> failwithf "invalid lineage sample event:\n%s\n%s" line (String.Join("\n", errs))
    let evs = lines |> Json.parseJsonl
    Assert.Equal<int64 list>([ 1L .. int64 evs.Length ], evs |> List.map (fun e -> e.seq))
    let bySeq s = evs |> List.find (fun e -> e.seq = s)
    for e in evs do
        Assert.True((Actor.ofEvent e = e.actor), $"#{e.seq} {e.verb}: written {e.actor}, derived {Actor.ofEvent e}")
        match e.causedBy with
        | Some c -> Assert.True(c < e.seq && Verbs.isInput (bySeq c).verb, $"#{e.seq} causedBy #{c}")
        | None -> ()
    Assert.Contains(evs, fun e -> e.subject.kind = SubjectKind.AiTurn && e.subject.ref = Some "a1")
    Assert.Contains(evs, fun e -> match e.payload with Some(Payload.ScreenCapture(clipSeq = Some 120L)) -> true | _ -> false)

/// samples/replay-sample.jsonl: the replay facts (docs/event-schema.md#replay-facts) — env, app_seen, uniqueness and
/// target on clicks, a dialog's icon and default button, busy_start / busy_end, and a web element seen by UI Automation
/// and the page under one (canonical) ref.
[<Fact>]
let ``replay sample round-trips, validates, and its causes and actors are consistent`` () =
    let lines = File.ReadAllLines(Paths.file "samples/replay-sample.jsonl") |> Array.filter (fun l -> not (String.IsNullOrWhiteSpace l))
    for line in lines do
        Assert.Equal(line, Json.serialize (Json.deserialize<Event> line))
        match SchemaValidation.validate "event" line with
        | [] -> ()
        | errs -> failwithf "invalid replay sample event:\n%s\n%s" line (String.Join("\n", errs))
    let evs = lines |> Json.parseJsonl
    Assert.Equal<int64 list>([ 1L .. int64 evs.Length ], evs |> List.map (fun e -> e.seq))
    let bySeq s = evs |> List.find (fun e -> e.seq = s)
    for e in evs do
        Assert.True((Actor.ofEvent e = e.actor), $"#{e.seq} {e.verb}: written {e.actor}, derived {Actor.ofEvent e}")
        match e.causedBy with
        | Some c -> Assert.True(c < e.seq && Verbs.isInput (bySeq c).verb, $"#{e.seq} causedBy #{c}")
        | None -> ()
        if e.verb = "app_seen" then Assert.True(e.causedBy.IsNone)
    // the click on the web button and UI Automation's invoke of it share the canonical (DOM) ref
    let click = evs |> List.find (fun e -> e.verb = "click" && e.source |> List.contains Source.Browser)
    let invoke = evs |> List.find (fun e -> e.verb = "invoke")
    Assert.Equal(click.subject.ref, invoke.subject.ref)
    Assert.Equal(Some "t1", invoke.subject.topLevelRef)
    match (bySeq 5L).payload with
    | Some(Payload.Input(uniqueness = Some u; target = Some t)) ->
        Assert.Equal(Some 2, u.name)
        Assert.Equal(Some (bySeq 4L).t, t.enabledAt)
    | p -> failwithf "unexpected payload %A" p

[<Fact>]
let ``element entries may list aliases; the canonical entry is found by either ref`` () =
    let json =
        """{"schemaVersion":"0.2","recordingId":"rec-x","elements":[{"ref":"e5","durableRef":"rec-x:e5","descriptor":{"automationId":"issue","controlType":"Button","frameworkId":"DOM","topLevel":{"exe":"msedge.exe"}},"firstSeq":13,"lastSeq":14,"aliases":["e4"]}]}"""
    let table = Json.deserialize<ElementTable> json
    Assert.Equal(json, Json.serialize table)
    Assert.Empty(SchemaValidation.validate "elementTable" json)
    Assert.Equal(Some "e5", ElementTable.tryFindCanonical "e4" table |> Option.map (fun e -> e.ref))
    Assert.Equal(None, ElementTable.tryFind "e4" table)

[<Fact>]
let ``busy facts are the application's, app_seen is the recorder's`` () =
    Assert.Equal(Some Actor.App, Actor.derive "busy_start" SubjectKind.Window true (Some CauseConfidence.SameProcess))
    Assert.Equal(Some Actor.App, Actor.derive "busy_end" SubjectKind.Window true None)
    Assert.Equal(Some Actor.System, Actor.derive "app_seen" SubjectKind.Process true None)
