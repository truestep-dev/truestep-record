/// OCEL 2.0 / XES export of the sample recording: golden files, structural validation, the causedBy mapping and the
/// privacy rule (an export adds nothing that is not already in the recording).
/// To accept an intended change: TRUESTEP_RECORD_UPDATE_GOLDEN=1 dotnet test, then review the diff of golden/*.
module Truestep.Record.Export.Tests.ExportTests

open System
open System.IO
open System.Text.Json
open System.Xml.Linq
open Xunit
open Truestep.Record.Schema
open Truestep.Record.Export

let private sampleLines () =
    File.ReadAllLines(Paths.file "samples/events-sample.jsonl")

let private sample () = sampleLines () |> Json.parseJsonl

let private elementsText () =
    File.ReadAllText(Paths.file "samples/elements-sample.json")

let private elements () =
    Some(Json.deserialize<ElementTable> (elementsText ()))

let private golden (name: string) (actual: string) =
    let path = Paths.testFile ("golden/" + name)
    let actual = actual.Replace("\r\n", "\n")
    if Environment.GetEnvironmentVariable "TRUESTEP_RECORD_UPDATE_GOLDEN" = "1" || not (File.Exists path) then
        File.WriteAllText(path, actual)
    Assert.Equal(File.ReadAllText(path).Replace("\r\n", "\n"), actual)

let private ocel options =
    Export.ocel options (elements ()) (sample ())

let private assertValid (errors: string list) =
    Assert.True(errors.IsEmpty, String.Join("\n", errors))

let private ocelEvent (log: Ocel.Log) seq =
    log.events |> List.find (fun e -> e.id = $"rec-20261201-090000-7f3a#{seq}")

let private rel objectId qualifier : Ocel.Relationship =
    { objectId = objectId
      qualifier = qualifier }

let private attr (e: Ocel.OcelEvent) name =
    e.attributes |> List.tryFind (fun a -> a.name = name) |> Option.map (fun a -> a.value)

// ---- OCEL 2.0 ----

[<Fact>]
let ``OCEL export of the sample recording`` () =
    golden "sample.ocel.json" (ocel Options.defaults)

[<Fact>]
let ``OCEL export is structurally valid OCEL 2.0 JSON`` () =
    assertValid (OcelValidator.validate (ocel Options.defaults))
    assertValid (OcelValidator.validate (ocel { Options.defaults with includeRecorder = true }))
    assertValid (OcelValidator.validate (ocel { Options.defaults with interactionObjects = false }))
    assertValid (OcelValidator.validate (Export.ocel Options.defaults None (sample ())))
    assertValid (OcelValidator.validate (Export.ocel Options.defaults None []))

[<Fact>]
let ``the validator rejects broken logs`` () =
    let json = ocel Options.defaults
    let broken =
        json.Replace("\"objectId\": \"application:EXCEL.EXE\"", "\"objectId\": \"application:NOPE.EXE\"")
    Assert.Contains(OcelValidator.validate broken, fun e -> e.Contains "unknown object application:NOPE.EXE")
    let badType = json.Replace("\"type\": \"integer\"", "\"type\": \"number\"")
    Assert.NotEmpty(OcelValidator.validate badType)
    let undeclared = json.Replace("\"name\": \"seq\",\n          \"type\"", "\"name\": \"seqq\",\n          \"type\"")
    Assert.Contains(OcelValidator.validate undeclared, fun e -> e.Contains "attribute seq not declared")

[<Fact>]
let ``recorder bookkeeping is left out unless asked for`` () =
    let types opts =
        Ocel.ofEvents opts (elements ()) (sample ()) |> fun l -> l.eventTypes |> List.map (fun t -> t.name)
    Assert.DoesNotContain("recording_state", types Options.defaults)
    Assert.DoesNotContain("source_health", types Options.defaults)
    let all = types { Options.defaults with includeRecorder = true }
    Assert.Contains("recording_state", all)
    Assert.Contains("source_health", all)
    let log = Ocel.ofEvents Options.defaults (elements ()) (sample ())
    Assert.Equal(53 - 5, log.events.Length) // 4 recording_state + 1 source_health

[<Fact>]
let ``causedBy is an event attribute and an interaction object shared by the input and its effects`` () =
    let log = Ocel.ofEvents Options.defaults (elements ()) (sample ())
    let click = ocelEvent log 46
    let invoke = ocelEvent log 47
    let dialog = ocelEvent log 48
    let interaction = "interaction:rec-20261201-090000-7f3a#46"
    Assert.Contains((rel interaction "input"), click.relationships)
    for effect in [ invoke; dialog ] do
        Assert.Contains((rel interaction "effect"), effect.relationships)
        Assert.Equal(Some(Ocel.Value.String "rec-20261201-090000-7f3a#46"), attr effect "causedBy")
    Assert.Equal(Some(Ocel.Value.String "sameElement"), attr invoke "causeConfidence")
    Assert.Equal(Some(Ocel.Value.String "sameProcess"), attr dialog "causeConfidence")
    // without interaction objects the attribute stays
    let plain = Ocel.ofEvents { Options.defaults with interactionObjects = false } (elements ()) (sample ())
    Assert.Equal(Some(Ocel.Value.String "rec-20261201-090000-7f3a#46"), attr (ocelEvent plain 47) "causedBy")
    Assert.DoesNotContain(plain.objects, fun o -> o.``type`` = Ocel.ObjectType.Interaction)

[<Fact>]
let ``element objects carry the durable descriptor from elements.json`` () =
    let log = Ocel.ofEvents Options.defaults (elements ()) (sample ())
    let e31 = log.objects |> List.find (fun o -> o.id = "rec-20261201-090000-7f3a:e31")
    let value name =
        e31.attributes |> List.find (fun a -> a.name = name) |> fun a -> a.value
    Assert.Equal(Ocel.Value.String "rec-20261201-090000-7f3a:e31", value "durableRef")
    Assert.Equal(Ocel.Value.String "/Pane[2]/Button[@Name='Delete']", value "path")
    Assert.Equal(Ocel.Value.String "StockLookup.exe", value "topLevelExe")
    Assert.Contains((rel "rec-20261201-090000-7f3a:w20" "in"), e31.relationships)

[<Fact>]
let ``a clipboard item is keyed by its hash and linked to the values with that hash`` () =
    let log = Ocel.ofEvents Options.defaults (elements ()) (sample ())
    let item = "clipboard:hmac:5f1c09a2b7e4d3c1"
    Assert.Single(log.objects, fun o -> o.``type`` = Ocel.ObjectType.ClipboardItem) |> ignore
    Assert.Contains((rel item "subject"), (ocelEvent log 9).relationships)
    Assert.Contains((rel item "value after"), (ocelEvent log 13).relationships)
    Assert.Contains((rel item "value after"), (ocelEvent log 5).relationships)

let private lineageSample () =
    File.ReadAllLines(Paths.file "samples/lineage-sample.jsonl") |> Json.parseJsonl

[<Fact>]
let ``OCEL export of the lineage sample: clipboard items by clipSeq, AI turns, captures`` () =
    let log = Ocel.ofEvents Options.defaults None (lineageSample ())
    golden "lineage.ocel.json" (Ocel.toJson log)
    assertValid (OcelValidator.validate (Ocel.toJson log))
    let s = "rec-20261201-140000-5d2e"
    let obj id = log.objects |> List.find (fun o -> o.id = id)
    let ev n = log.events |> List.find (fun e -> e.id = $"{s}#{n}")
    // the image: captured from the order window, attached to the AI turn
    let image = obj $"clipboard:{s}#clip120"
    Assert.Contains((rel $"{s}:w1" "captured_from"), image.relationships)
    Assert.Contains((rel $"{s}:a1" "attached_to"), image.relationships)
    Assert.Contains((rel $"{s}:w1" "captured_from"), (ev 4).relationships)
    Assert.Contains((rel image.id "attachment"), (ev 10).relationships)
    // the answer text: copied from the AI turn, pasted to the sheet
    let text = obj $"clipboard:{s}#clip125"
    Assert.Contains((rel $"{s}:a1" "copied_from"), text.relationships)
    Assert.Contains((rel "sheet:請求書管理.xlsx!請求一覧" "pasted_to"), text.relationships)
    Assert.Contains((rel text.id "clipboard"), (ev 12).relationships)
    Assert.Contains((rel text.id "clipboard"), (ev 15).relationships)
    // the Excel copy: copied from the sheet, pasted into the other book
    let cell = obj $"clipboard:{s}#clip128"
    Assert.Contains((rel "sheet:請求書管理.xlsx!請求一覧" "copied_from"), cell.relationships)
    Assert.Contains((rel "sheet:集計.xlsx!集計" "pasted_to"), cell.relationships)
    let turn = obj $"{s}:a1"
    Assert.Equal("ai_turn", turn.``type``)
    Assert.Contains((rel "application:msedge.exe" "answered_by"), turn.relationships)

// ---- privacy ----

/// Every string leaf of a JSON document.
let rec private strings (e: JsonElement) : string seq =
    seq {
        match e.ValueKind with
        | JsonValueKind.String -> yield e.GetString()
        | JsonValueKind.Object ->
            for p in e.EnumerateObject() do
                yield! strings p.Value
        | JsonValueKind.Array ->
            for x in e.EnumerateArray() do
                yield! strings x
        | _ -> ()
    }

/// What the recording already contains, as strings, plus the renderings the export may make of it.
let private recorded () =
    let fromJson (text: string) =
        use d = JsonDocument.Parse text
        strings d.RootElement |> List.ofSeq
    let leaves =
        (sampleLines () |> Seq.collect fromJson |> List.ofSeq) @ fromJson (elementsText ())
    let paths =
        (Option.get (elements ())).elements |> List.choose (fun e -> e.descriptor.path |> Option.map ElementPath.render)
    set (leaves @ paths)

/// A value is "already in the recording" when it is a recorded string, a join of recorded strings, an event id or a
/// verb + recorded name, or a structural word of the format.
let private assertFromRecording (vocabulary: Set<string>) (structural: Set<string>) (values: string seq) =
    let recorded = recorded ()
    let isRecorded (s: string) = recorded.Contains s
    let ok (s: string) =
        isRecorded s
        || structural.Contains s
        || Text.RegularExpressions.Regex.IsMatch(s, "^rec-[0-9]{8}-[0-9]{6}-[0-9a-f]{4}(#[0-9]+|:[0-9-]+|:start|:[wde][0-9]+|:[wd][0-9]+@[0-9]+)?$")
        || (s.Split(',') |> Array.forall isRecorded)
        || (s.Split('\n') |> Array.forall isRecorded)
        || (s.Split(' ', 2) |> function
            | [| verb; name |] -> vocabulary.Contains verb && isRecorded name
            | _ -> false)
        || fst (DateTimeOffset.TryParse(s, Globalization.CultureInfo.InvariantCulture))
    let bad = values |> Seq.filter (ok >> not) |> Seq.distinct |> List.ofSeq
    Assert.True(bad.IsEmpty, "not in the recording: " + String.Join(" | ", bad))

[<Fact>]
let ``OCEL export adds no value that is not in the recording`` () =
    let log = Ocel.ofEvents { Options.defaults with includeRecorder = true } (elements ()) (sample ())
    let valueStrings =
        [ for o in log.objects do
              for a in o.attributes do
                  match a.value with
                  | Ocel.Value.String s -> yield s
                  | _ -> ()
          for e in log.events do
              for a in e.attributes do
                  match a.value with
                  | Ocel.Value.String s -> yield s
                  | _ -> () ]
    // enum words that the recording encodes as JSON names or tags
    let structural =
        set [ "Text"; "Masked"; "Empty"; "NotRead"; "Window"; "Dialog"; "Element"; "Clipboard"; "File"; "Workbook"
              "Range"; "Session"; "Ime"; "Recording"; "Source" ]
    assertFromRecording Set.empty structural valueStrings

[<Fact>]
let ``masked values stay masked`` () =
    let log = Ocel.ofEvents Options.defaults (elements ()) (sample ())
    // the approval PIN (password field): masked, length only, no hash, no text
    let pin = ocelEvent log 39
    Assert.Equal(Some(Ocel.Value.String "Masked"), attr pin "afterKind")
    Assert.Equal(Some(Ocel.Value.Integer 4L), attr pin "afterLen")
    Assert.Equal(None, attr pin "afterHash")
    Assert.Equal(None, attr pin "afterText")
    // a hashed value: the hash as recorded, never a text
    let amount = ocelEvent log 38
    Assert.Equal(Some(Ocel.Value.String "hmac:3e8a51c0f2b79d64"), attr amount "afterHash")
    Assert.Equal(None, attr amount "afterText")
    // only values recorded as Text have a text attribute
    let texts =
        log.events |> List.filter (fun e -> (attr e "afterText").IsSome || (attr e "beforeText").IsSome)
    Assert.Equal<string list>(
        [ "rec-20261201-090000-7f3a#20"; "rec-20261201-090000-7f3a#43"; "rec-20261201-090000-7f3a#45" ],
        texts |> List.map (fun e -> e.id)
    )

// ---- XES ----

let private xes options = Export.xes options (sample ())

[<Fact>]
let ``XES export by window stint`` () =
    golden "sample-window.xes" (xes Options.defaults)

[<Fact>]
let ``XES export by day`` () =
    golden "sample-day.xes" (xes { Options.defaults with caseNotion = CaseNotion.Day })

[<Fact>]
let ``XES export is well-formed`` () =
    for options in
        [ Options.defaults
          { Options.defaults with caseNotion = CaseNotion.Day }
          { Options.defaults with includeRecorder = true } ] do
        assertValid (XesValidator.validate (xes options))
    assertValid (XesValidator.validate (Export.xes Options.defaults []))

[<Fact>]
let ``XES traces follow the foreground window`` () =
    let traces = Xes.traces Options.defaults (sample ())
    Assert.Equal<string list>(
        [ "rec-20261201-090000-7f3a:w3@3"
          "rec-20261201-090000-7f3a:w7@10"
          "rec-20261201-090000-7f3a:w9@21"
          "rec-20261201-090000-7f3a:w3@26"
          "rec-20261201-090000-7f3a:w7@35"
          "rec-20261201-090000-7f3a:w20@44" ],
        traces |> List.map (fun t -> t.id)
    )
    // the dialog opened from the order window stays in that stint
    let orderStint = traces.[1]
    Assert.Contains(orderStint.events, fun e -> e.verb = "dialog_open")
    // with the recorder's events, the ones before the first foreground form a start trace
    let all = Xes.traces { Options.defaults with includeRecorder = true } (sample ())
    Assert.Equal("rec-20261201-090000-7f3a:start", all.Head.id)
    Assert.Equal(1, (Xes.traces { Options.defaults with caseNotion = CaseNotion.Day } (sample ())).Length)

[<Fact>]
let ``XES traces are in time order when a source reported late`` () =
    // a late report (Excel's COM events, the recorder's own events): recorded after events with a later time
    let events = sample ()
    let stint = Xes.traces Options.defaults events |> List.item 1
    let a = stint.events.[1]
    let b = stint.events.[2]
    let late = events |> List.map (fun e -> if e.seq = b.seq then { e with t = a.t.AddMilliseconds -5. } else e)
    for options in [ Options.defaults; { Options.defaults with caseNotion = CaseNotion.Day } ] do
        assertValid (XesValidator.validate (Export.xes options late))
        for t in Xes.traces options late do
            let times = t.events |> List.map (fun e -> e.t)
            Assert.Equal<DateTimeOffset list>(List.sort times, times)
    let moved = Xes.traces Options.defaults late |> List.item 1
    // the late event stays in its stint, before the one it preceded in time; equal times keep recording order
    Assert.Equal<int64 list>([ b.seq; a.seq ], moved.events.[1..2] |> List.map (fun e -> e.seq))
    let tie = events |> List.map (fun e -> if e.seq = b.seq then { e with t = a.t } else e)
    Assert.Equal<int64 list>([ a.seq; b.seq ], (Xes.traces Options.defaults tie |> List.item 1).events.[1..2] |> List.map (fun e -> e.seq))

[<Fact>]
let ``XES activity is verb and subject name, resource is the actor`` () =
    let doc = XDocument.Parse(xes Options.defaults)
    let ns = XNamespace.Get Xes.Namespace
    let events = doc.Descendants(ns + "event") |> List.ofSeq
    let value (ev: XElement) key =
        ev.Elements()
        |> Seq.tryFind (fun a -> a.Attribute(XName.Get "key").Value = key)
        |> Option.map (fun a -> a.Attribute(XName.Get "value").Value)
    let save = events |> List.find (fun ev -> value ev "seq" = Some "15")
    Assert.Equal(Some "click Save", value save "concept:name")
    Assert.Equal(Some "user", value save "org:resource")
    let typing = events |> List.find (fun ev -> value ev "seq" = Some "37")
    Assert.Equal(Some "key txtAmount", value typing "concept:name")

[<Fact>]
let ``XES export adds no value that is not in the recording`` () =
    let doc = XDocument.Parse(xes { Options.defaults with includeRecorder = true })
    let ns = XNamespace.Get Xes.Namespace
    let values =
        [ for t in doc.Root.Elements(ns + "trace") do
              for a in t.Descendants(ns + "string") do
                  yield a.Attribute(XName.Get "value").Value ]
    let verbs = sample () |> List.map (fun e -> e.verb) |> set
    let structural =
        set [ "complete"; "Window"; "Dialog"; "Element"; "Clipboard"; "File"; "Workbook"; "Range"; "Session"; "Ime"
              "Recording"; "Source" ]
    assertFromRecording verbs structural values

// ---- C# entry point ----

[<Fact>]
let ``C# entry point exports and rejects unknown formats`` () =
    let lines = sampleLines ()
    Assert.Equal(ocel Options.defaults, Exporter.Export(lines, elementsText (), "ocel", null, false))
    Assert.Equal(xes { Options.defaults with caseNotion = CaseNotion.Day }, Exporter.Export(lines, null, "xes", "day", false))
    Assert.Throws<ArgumentException>(fun () -> Exporter.Export(lines, null, "csv", null, false) |> ignore) |> ignore
    Assert.Throws<ArgumentException>(fun () -> Exporter.Export(lines, null, "xes", "week", false) |> ignore) |> ignore

// ---- replay facts (docs/event-schema.md#replay-facts) ----

let private replaySample () = File.ReadAllLines(Paths.file "samples/replay-sample.jsonl") |> Json.parseJsonl

[<Fact>]
let ``replay facts become event attributes in OCEL and XES`` () =
    let log = Ocel.ofEvents { Options.defaults with includeRecorder = true } None (replaySample ())
    assertValid (OcelValidator.validate (Ocel.toJson log))
    let ev n = log.events |> List.find (fun e -> e.id = $"rec-20261201-110000-c4d2#{n}")
    Assert.Equal(Some(Ocel.Value.Integer 2L), attr (ev 5) "uniqueName")
    Assert.Equal(Some(Ocel.Value.Integer 1L), attr (ev 5) "uniqueAutomationId")
    Assert.Equal(Some(Ocel.Value.Boolean true), attr (ev 5) "targetEnabled")
    Assert.Equal(Some(Ocel.Value.String "Invoke"), attr (ev 5) "targetPatterns")
    Assert.Equal(Some(Ocel.Value.Time(DateTimeOffset(2026, 12, 1, 11, 0, 7, 800, TimeSpan.FromHours 9.))), attr (ev 5) "targetEnabledAt")
    Assert.Equal(Some(Ocel.Value.String "window"), attr (ev 5) "uniqueScope")
    Assert.Equal(Some(Ocel.Value.String "Question"), attr (ev 8) "icon")
    Assert.Equal(Some(Ocel.Value.String "Yes"), attr (ev 8) "defaultButton")
    Assert.Equal(Some(Ocel.Value.Integer 1300L), attr (ev 7) "durationMs")
    Assert.Equal(Some(Ocel.Value.Integer 144L), attr (ev 1) "dpi")
    Assert.Equal(Some(Ocel.Value.String "2.4.1"), attr (ev 2) "productVersion")
    // app_seen is recorder bookkeeping: left out by default
    let plain = Ocel.ofEvents Options.defaults None (replaySample ())
    Assert.DoesNotContain(plain.events, fun e -> e.id.EndsWith "#2")
    let x = Export.xes Options.defaults (replaySample ())
    assertValid (XesValidator.validate x)
    Assert.Contains("key=\"uniqueName\" value=\"2\"", x)
    Assert.Contains("key=\"icon\" value=\"Question\"", x)
    Assert.Contains("key=\"cursor\" value=\"wait\"", x)

[<Fact>]
let ``both exports use the same replay attribute names``() =
    let log = Ocel.ofEvents { Options.defaults with includeRecorder = true } None (replaySample ())
    let ocelNames = log.events |> List.collect (fun e -> e.attributes |> List.map (fun a -> a.name)) |> set
    let x = Export.xes { Options.defaults with includeRecorder = true } (replaySample ())
    for n in [ "uniqueName"; "uniqueScope"; "targetEnabled"; "targetPatterns"; "targetEnabledAt"; "icon"; "defaultButton"; "cursor"; "durationMs"; "dpi"; "productVersion" ] do
        Assert.Contains(n, ocelNames)
        Assert.Contains("key=\"" + n + "\"", x)

[<Fact>]
let ``exports name an aliased element by its canonical ref``() =
    let evs = replaySample () |> List.map (fun e -> if e.seq = 14L then { e with subject = { e.subject with ref = Some "e4" } } else e)
    let entry r aliases : ElementEntry =
        { ref = r
          durableRef = DurableRef.create "rec-20261201-110000-c4d2" r
          descriptor = { automationId = Some "issue"; name = None; controlType = Some "Button"; className = None; frameworkId = Some "DOM"; path = None; topLevel = { exe = "msedge.exe"; className = None; title = None } }
          firstSeq = 13L
          lastSeq = 14L
          aliases = aliases }
    let table = { ElementTable.empty "rec-20261201-110000-c4d2" with elements = [ entry "e5" (Some [ "e4" ]) ] }
    let x = Export.xesWith Options.defaults (Some table) evs
    Assert.DoesNotContain("value=\"e4\"", x)
    let json = Export.ocel Options.defaults (Some table) evs
    Assert.DoesNotContain("c4d2:e4\"", json)
    Assert.Equal<string option list>([ Some "e5"; Some "e5" ], ElementTable.canonicalize (Some table) evs |> List.filter (fun e -> e.seq >= 13L && e.seq <= 14L) |> List.map (fun e -> e.subject.ref))
