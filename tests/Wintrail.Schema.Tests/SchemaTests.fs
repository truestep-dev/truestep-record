module Wintrail.Schema.Tests.SchemaTests

open System
open System.Text.Json.Nodes
open Xunit
open Wintrail.Schema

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
[<InlineData("inputKind", "InputKind")>]
[<InlineData("sessionChange", "SessionChange")>]
[<InlineData("responsiveness", "Responsiveness")>]
[<InlineData("recordingState", "RecordingState")>]
[<InlineData("healthState", "HealthState")>]
let ``schema enums match the F# unions`` (def: string, typeName: string) =
    let t = typeof<Event>.Assembly.GetType("Wintrail.Schema." + typeName, true)
    Assert.Equal<Set<string>>(caseNames t, enumOf def)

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
        """{"schemaVersion":"0.1","seq":1,"t":"2026-12-01T09:00:00+09:00","session":"rec-x","source":["Uia"],"subject":{"kind":"Element"},"verb":"focus"}"""
    Assert.Empty(SchemaValidation.validate "event" ok)
    let bad (json: string) = Assert.NotEmpty(SchemaValidation.validate "event" json)
    bad (ok.Replace("\"verb\":\"focus\"", "\"verb\":\"focus\",\"screenshot\":\"...\""))
    bad (ok.Replace("\"Uia\"", "\"Camera\""))
    bad (ok.Replace("\"verb\":\"focus\",", "").Replace(",\"verb\":\"focus\"", ""))
    bad (ok.Replace("\"t\":\"2026-12-01T09:00:00+09:00\"", "\"t\":\"yesterday\""))
    bad (ok.Replace("\"schemaVersion\":\"0.1\"", "\"schemaVersion\":\"1.0\""))
    bad (ok.Replace("\"focus\"}", "\"focus\",\"payload\":{\"kind\":\"Keystrokes\",\"text\":\"secret\"}}"))

[<Fact>]
let ``snapshot folded from the sample validates`` () =
    let evs = RoundTripTests.sampleLines () |> Json.parseJsonl
    let snap = Snapshot.ofEvents "rec-20261201-090000-7f3a" evs
    Assert.Equal(int64 evs.Length, snap.seq)
    Assert.Empty(snap.dialogs) // the Confirm dialog was opened and closed
    Assert.Equal(Some "EXCEL.EXE", snap.foreground |> Option.bind (fun f -> f.app) |> Option.map (fun a -> a.exe))
    Assert.Equal(Some RecordingState.Paused, snap.recording)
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
    Assert.True(SchemaVersion.isReadable "0.7")
    Assert.False(SchemaVersion.isReadable "1.0")
    Assert.False(SchemaVersion.isReadable "garbage")
    let idInSchema = JsonNode.Parse(SchemaValidation.schemaText).["$id"].GetValue<string>()
    Assert.EndsWith(":" + SchemaVersion.Current, idInSchema)
