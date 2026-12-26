/// JSON encoding shared by every truestep-record tool (and by consumers of Truestep.Record.Schema).
/// Conventions: union = {"kind": "<CaseName>", ...named fields}; fieldless cases and single-case unions unwrapped
/// ("Uia", "rec-...:e12"); camelCase; None fields omitted; non-ASCII written as-is (UTF-8).
module Truestep.Record.Schema.Json

open System.Text.Encodings.Web
open System.Text.Json
open System.Text.Json.Serialization

let private build indented =
    let fs =
        JsonFSharpOptions
            .Default()
            .WithUnionInternalTag()
            .WithUnionTagName("kind")
            .WithUnionNamedFields()
            .WithUnionUnwrapFieldlessTags()
            .WithUnionUnwrapSingleCaseUnions()
            .WithSkippableOptionFields(SkippableOptionFields.Always)

    let o =
        JsonSerializerOptions(
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = indented,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        )

    o.DefaultIgnoreCondition <- JsonIgnoreCondition.WhenWritingNull
    o.Converters.Add(JsonFSharpConverter(fs))
    o

/// Compact (one line): for JSONL.
let options = build false

/// Indented: for elements.json, snapshots and docs.
let indentedOptions = build true

let serialize (x: 'T) = JsonSerializer.Serialize(x, options)
let serializeIndented (x: 'T) = JsonSerializer.Serialize(x, indentedOptions)
let deserialize<'T> (json: string) : 'T = JsonSerializer.Deserialize<'T>(json, options)

/// One event per line. Blank lines are skipped.
let parseJsonl (lines: string seq) : Event list =
    lines
    |> Seq.filter (fun l -> not (System.String.IsNullOrWhiteSpace l))
    |> Seq.map deserialize<Event>
    |> Seq.toList

let toJsonLine (e: Event) = serialize e
