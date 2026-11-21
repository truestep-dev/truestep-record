module Wintrail.Schema.Tests.RoundTripTests

open System
open System.IO
open Xunit
open Wintrail.Schema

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
      Payload.Dialog([ "OK" ], [ "Done" ], None, Some "app.exe")
      Payload.Element(Some "Value", Some "Win32")
      Payload.Input(InputKind.Shortcut, Some "Ctrl+S")
      Payload.Clipboard([ "CF_UNICODETEXT" ], Some 3, Some "hmac:0123456789abcdef", None)
      Payload.File(Some @"~\old.txt", Some 10L)
      Payload.Excel(Some "b.xlsx", Some "S", Some "$A$1:$B$2", Some 4L, Some 1,
                    Some [ ValueRepr.Empty; ValueRepr.NotRead; ValueRepr.Text "x"; ValueRepr.Masked("number", 1, None) ],
                    Some false, Some true, Some true)
      Payload.Session(SessionChange.RemoteDisconnect, Some 2)
      Payload.Ime("0x0411", false, None)
      Payload.Responsiveness(Responsiveness.NotResponding, 5000)
      Payload.Process(Some -1)
      Payload.Mark "m"
      Payload.Recording(RecordingState.Stopped, None)
      Payload.SourceHealth(Source.Com, HealthState.Degraded, 3L, 1L, Some "RPC_E_CALL_REJECTED") ]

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
            payload = Some(Payload.Dialog([ "OK" ], [], None, None)) }
    let json = Json.serialize e
    Assert.Contains("\"source\":[\"WinEvent\",\"Uia\"]", json)
    Assert.Contains("\"subject\":{\"kind\":\"Dialog\"}", json)
    Assert.Contains("\"payload\":{\"kind\":\"Dialog\",\"buttons\":[\"OK\"],\"texts\":[]}", json)
    Assert.DoesNotContain("null", json)
    Assert.DoesNotContain("Item1", json)
    Assert.DoesNotContain("causedBy", json)
