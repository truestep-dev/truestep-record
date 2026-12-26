/// Structural validator for OCEL 2.0 JSON: ocel/ocel20-structure.schema.json (shapes) plus the cross-references the
/// specification requires and a JSON schema cannot express: unique type names and ids, event / object types that are
/// declared, relationships to existing objects, attributes that are declared for their type and have a value of the
/// declared OCEL type (string, time, integer, float, boolean).
module Truestep.Record.Export.Tests.OcelValidator

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Json.Schema

let private schema =
    lazy (JsonSchema.FromText(File.ReadAllText(Paths.testFile "ocel/ocel20-structure.schema.json")))

/// JsonSchema.Net 7.x: evaluating a JsonSchema from several threads at once is not thread-safe, so evaluations are
/// serialised (test classes run in parallel).
let private evaluateLock = obj ()

let private schemaErrors (json: string) =
    let options = EvaluationOptions(OutputFormat = OutputFormat.List, RequireFormatValidation = true)
    let instance = JsonNode.Parse json
    let result = lock evaluateLock (fun () -> schema.Value.Evaluate(instance, options))
    if result.IsValid then
        []
    else
        [ for d in result.Details do
              if not (isNull d.Errors) then
                  for KeyValue(k, v) in d.Errors do
                      yield $"schema: {d.InstanceLocation} {k}: {v}" ]
        |> function
            | [] -> [ "schema: invalid (no details)" ]
            | errs -> errs

let private arr (e: JsonElement) (name: string) =
    match e.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.Array -> v.EnumerateArray() |> List.ofSeq
    | _ -> []

let private str (e: JsonElement) (name: string) = e.GetProperty(name).GetString()

let private duplicates (xs: string list) =
    xs |> List.countBy id |> List.filter (fun (_, n) -> n > 1) |> List.map fst

let private valueMatches (ty: string) (v: JsonElement) =
    match ty, v.ValueKind with
    | "string", JsonValueKind.String -> true
    | "time", JsonValueKind.String -> fst (DateTimeOffset.TryParse(v.GetString(), Globalization.CultureInfo.InvariantCulture))
    | "integer", JsonValueKind.Number -> fst (v.TryGetInt64())
    | "float", JsonValueKind.Number -> true
    | "boolean", (JsonValueKind.True | JsonValueKind.False) -> true
    | _ -> false

/// Returns the problems found (empty = valid).
let validate (json: string) : string list =
    match schemaErrors json with
    | _ :: _ as errs -> errs
    | [] ->
        use doc = JsonDocument.Parse json
        let root = doc.RootElement
        let types (property: string) =
            [ for t in arr root property ->
                  str t "name", [ for a in arr t "attributes" -> str a "name", str a "type" ] ]
        let objectTypes = types "objectTypes"
        let eventTypes = types "eventTypes"
        let objects = arr root "objects"
        let events = arr root "events"
        let objectIds = objects |> List.map (fun o -> str o "id") |> set
        [ for d in duplicates (List.map fst objectTypes) -> $"duplicate object type {d}"
          for d in duplicates (List.map fst eventTypes) -> $"duplicate event type {d}"
          for name, attrs in objectTypes @ eventTypes do
              for d in duplicates (List.map fst attrs) -> $"type {name}: duplicate attribute {d}"
          for d in duplicates (objects |> List.map (fun o -> str o "id")) -> $"duplicate object id {d}"
          for d in duplicates (events |> List.map (fun e -> str e "id")) -> $"duplicate event id {d}"
          for kind, items, declared in [ "object", objects, dict objectTypes; "event", events, dict eventTypes ] do
              for item in items do
                  let id = str item "id"
                  let ty = str item "type"
                  match declared.TryGetValue ty with
                  | false, _ -> yield $"{kind} {id}: undeclared type {ty}"
                  | true, attrs ->
                      let attrs = dict attrs
                      for a in arr item "attributes" do
                          let name = str a "name"
                          match attrs.TryGetValue name with
                          | false, _ -> yield $"{kind} {id}: attribute {name} not declared for {ty}"
                          | true, aty when not (valueMatches aty (a.GetProperty "value")) ->
                              yield $"{kind} {id}: attribute {name} is not a {aty}"
                          | _ -> ()
                  for r in arr item "relationships" do
                      let target = str r "objectId"
                      if not (objectIds.Contains target) then
                          yield $"{kind} {id}: relationship to unknown object {target}" ]
