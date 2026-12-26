module Truestep.Record.Schema.Tests.SchemaTests

open System
open System.Text.Json.Nodes
open Xunit
open Truestep.Record.Schema

let private schemaDefs () =
    JsonNode.Parse(SchemaValidation.schemaText).["$defs"].AsObject()

let private enumOf (def: string) =
    (schemaDefs ()).[def].["enum"].AsArray() |> Seq.map (fun n -> n.GetValue<string>()) |> Set.ofSeq

let private caseNames (t: Type) =
    FSharp.Reflection.FSharpType.GetUnionCases t |> Array.map (fun c -> c.Name) |> Set.ofArray

[<Theory>]
[<InlineData("source", "Source")>]
[<InlineData("appTech", "AppTech")>]
[<InlineData("subjectKind", "SubjectKind")>]
[<InlineData("responsiveness", "Responsiveness")>]
[<InlineData("recordingState", "RecordingState")>]
[<InlineData("healthState", "HealthState")>]
let ``schema enums match the F# unions`` (def: string, typeName: string) =
    let t = typeof<Event>.Assembly.GetType("Truestep.Record.Schema." + typeName, true)
    Assert.Equal<Set<string>>(caseNames t, enumOf def)

let private jsonNames (values: 'T list) =
    values |> List.map (fun v -> (Json.serialize v).Trim '"') |> Set.ofList

[<Fact>]
let ``schema actor and causeConfidence enums match the JSON names of the F# unions`` () =
    let actors = jsonNames [ Actor.User; Actor.App; Actor.System ]
    Assert.Equal((caseNames typeof<Actor>).Count, actors.Count)
    Assert.Equal<Set<string>>(set [ "user"; "app"; "system" ], actors)
    Assert.Equal<Set<string>>(actors, enumOf "actor")
    let confidences = jsonNames [ CauseConfidence.SameElement; CauseConfidence.SameProcess; CauseConfidence.TimeWindowOnly ]
    Assert.Equal((caseNames typeof<CauseConfidence>).Count, confidences.Count)
    Assert.Equal<Set<string>>(set [ "sameElement"; "sameProcess"; "timeWindowOnly" ], confidences)
    Assert.Equal<Set<string>>(confidences, enumOf "causeConfidence")

[<Fact>]
let ``schema payload kinds match the F# Payload union`` () =
    let kinds =
        (schemaDefs ()).["payload"].["oneOf"].AsArray()
        |> Seq.map (fun c -> c.["properties"].["kind"].["const"].GetValue<string>())
        |> Set.ofSeq
    Assert.Equal<Set<string>>(caseNames typeof<Payload>, kinds)

[<Fact>]
let ``schema rejects unknown fields, unknown kinds and missing required fields`` () =
    let ok =
        """{"schemaVersion":"0.2","seq":1,"t":"2026-12-01T09:00:00+09:00","session":"rec-x","source":["Uia"],"subject":{"kind":"Element"},"verb":"focus"}"""
    Assert.Empty(SchemaValidation.validate "event" ok)
    let bad (json: string) = Assert.NotEmpty(SchemaValidation.validate "event" json)
    bad (ok.Replace("\"verb\":\"focus\"", "\"verb\":\"focus\",\"screenshot\":\"...\""))
    bad (ok.Replace("\"Uia\"", "\"Camera\""))
    bad (ok.Replace("\"verb\":\"focus\",", "").Replace(",\"verb\":\"focus\"", ""))
    bad (ok.Replace("\"t\":\"2026-12-01T09:00:00+09:00\"", "\"t\":\"yesterday\""))
    bad (ok.Replace("\"schemaVersion\":\"0.2\"", "\"schemaVersion\":\"1.0\""))
    bad (ok.Replace("\"focus\"}", "\"focus\",\"payload\":{\"kind\":\"Keystrokes\",\"text\":\"secret\"}}"))

[<Fact>]
let ``snapshot folded from the sample validates`` () =
    let evs = RoundTripTests.sampleLines () |> Json.parseJsonl
    let snap = Snapshot.ofEvents "rec-20261201-090000-7f3a" evs
    Assert.Equal(int64 evs.Length, snap.seq)
    Assert.Empty(snap.dialogs) // both dialogs were opened and closed
    Assert.Equal(Some "StockLookup.exe", snap.foreground |> Option.bind (fun f -> f.app) |> Option.map (fun a -> a.exe))
    Assert.Equal(Some RecordingState.Stopped, snap.recording)
    let amount = snap.values |> List.find (fun v -> v.ref = "e13")
    Assert.Equal(ValueRepr.Masked("string", 4, Some "hmac:3e8a51c0f2b79d64"), amount.value)
    let item = snap.values |> List.find (fun v -> v.ref = "e30")
    Assert.Equal(ValueRepr.Text "A-1042", item.value)
    Assert.Contains(snap.processes, fun p -> p.exe = "msedge.exe" && p.responsiveness = Responsiveness.Slow)
    let json = Json.serialize snap
    Assert.Equal(snap, Json.deserialize<Snapshot> json)
    Assert.Empty(SchemaValidation.validate "snapshot" json)

[<Fact>]
let ``open dialog stays in the snapshot until closed`` () =
    let evs = RoundTripTests.sampleLines () |> Json.parseJsonl
    let upToDialog = evs |> List.takeWhile (fun e -> e.verb <> "dialog_close")
    let snap = Snapshot.ofEvents "rec" upToDialog
    let d = Assert.Single(snap.dialogs)
    Assert.Equal(Some "Confirm", d.title)
    Assert.Equal<string list>([ "Yes"; "No" ], d.buttons)
    Assert.Equal<string list>([ "Save this order?" ], d.text)
    Assert.Equal(Some "SampleOrderApp.exe", d.owner |> Option.map (fun o -> o.exe))
    Assert.Equal(Some 15L, d.causedBy)

[<Fact>]
let ``durable refs parse at the last colon`` () =
    Assert.Equal(Some("rec-1", "e12"), DurableRef.tryParse "rec-1:e12")
    Assert.Equal(None, DurableRef.tryParse "nocolon")
    Assert.Equal(None, DurableRef.tryParse "rec-1:")
    Assert.Equal("rec-1:e12", DurableRef.create "rec-1" "e12" |> DurableRef.value)

[<Fact>]
let ``schema version compatibility is by major`` () =
    Assert.True(SchemaVersion.isReadable "0.1")
    Assert.True(SchemaVersion.isReadable "0.2")
    Assert.True(SchemaVersion.isReadable "0.7")
    Assert.False(SchemaVersion.isReadable "1.0")
    Assert.False(SchemaVersion.isReadable "garbage")
    let idInSchema = JsonNode.Parse(SchemaValidation.schemaText).["$id"].GetValue<string>()
    Assert.EndsWith(":" + SchemaVersion.Current, idInSchema)

let private st = ElementPath.step

[<Fact>]
let ``element paths: one predicate per step, by preference, with quotes doubled`` () =
    let one s = ElementPath.renderStep s
    Assert.Equal("Edit[@AutomationId='txtAmount']", one (st "Edit" (Some "txtAmount") (Some "Amount") (Some 2)))
    Assert.Equal("Edit[@Name='Customer']", one (st "Edit" None (Some "Customer") (Some 2)))
    Assert.Equal("Edit[@Name='Customer']", one (st "Edit" (Some "") (Some "Customer") None))
    Assert.Equal("Pane[2]", one (st "Pane" (Some "") (Some "") (Some 2)))
    Assert.Equal("Pane", one (st "Pane" None None None))
    Assert.Equal("Edit[@Name='Customer''s note']", one (st "Edit" None (Some "Customer's note") None))
    Assert.Equal("it''s ''quoted''", ElementPath.escape "it's 'quoted'")
    Assert.Throws<ArgumentException>(fun () -> one (st "Pane" None None (Some 0)) |> ignore) |> ignore
    Assert.Throws<ArgumentException>(fun () -> one (st "" (Some "x") None None) |> ignore) |> ignore
    Assert.Equal(
        "/Window[@AutomationId='child']/Edit[@Name='Customer']/Pane[2]",
        ElementPath.render [ st "Window" (Some "child") None None; st "Edit" None (Some "Customer") None; st "Pane" None None (Some 2) ]
    )
    Assert.Equal("", ElementPath.render [])

[<Theory>]
[<InlineData("")>]
[<InlineData("/Pane")>]
[<InlineData("/Window[@AutomationId='child']/Edit[@Name='Customer']/Pane[2]")>]
[<InlineData("/Group[@Name='Notes']/Edit[@Name='Customer''s note']")>]
[<InlineData("/Edit[@Name='a]/b''']/Button[@AutomationId='''']/Pane[12]")>]
let ``element paths round-trip through PathStep lists`` (path: string) =
    let steps = ElementPath.tryParse path |> Option.get
    Assert.Equal(path, ElementPath.render steps)
    Assert.Equal<PathStep list>(steps, ElementPath.tryParse (ElementPath.render steps) |> Option.get)

[<Fact>]
let ``parsed steps carry the 1-based index and unescaped values`` () =
    let steps = ElementPath.tryParse "/Pane[2]/Edit[@Name='Customer''s note']" |> Option.get
    Assert.Equal<PathStep list>([ st "Pane" None None (Some 2); st "Edit" None (Some "Customer's note") None ], steps)

[<Theory>]
[<InlineData("Pane")>]
[<InlineData("/")>]
[<InlineData("/Pane[0]")>]
[<InlineData("/Pane[x]")>]
[<InlineData("/Pane[@Name='open]")>]
[<InlineData("/Pane[@Name='a'']")>]
[<InlineData("/Pane[@ClassName='x']")>]
[<InlineData("/Pane[1]x")>]
let ``malformed element paths do not parse`` (path: string) =
    Assert.Equal(None, ElementPath.tryParse path)

[<Fact>]
let ``sample subject paths parse, and match the element table where both exist`` () =
    let evs = RoundTripTests.sampleLines () |> Json.parseJsonl
    let table = Json.deserialize<ElementTable> (IO.File.ReadAllText(Paths.file "samples/elements-sample.json"))
    let withPath = evs |> List.filter (fun e -> e.subject.kind = SubjectKind.Element && e.subject.path.IsSome)
    Assert.NotEmpty(withPath)
    for e in withPath do
        let p = e.subject.path.Value
        Assert.True((ElementPath.tryParse p).IsSome, p)
        match e.subject.ref |> Option.bind (fun r -> ElementTable.tryFind r table) with
        | Some el -> Assert.Equal(p, ElementPath.render (defaultArg el.descriptor.path []))
        | None -> ()
    Assert.Contains(withPath, fun e -> e.subject.ref = Some "e31") // indexed step, in the table with index = 2
