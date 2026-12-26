/// Validation against schema/truestep-record-event.schema.json (draft 2020-12).
module Truestep.Record.Schema.Tests.SchemaValidation

open System.IO
open System.Text.Json.Nodes
open Json.Schema

let schemaText = File.ReadAllText(Paths.file "schema/truestep-record-event.schema.json")

/// The root schema validates events; other definitions are validated by re-rooting the same document
/// (same $defs, different top-level $ref) so that every definition is exercised from the one published file.
let private schemaFor (def: string) =
    let node = JsonNode.Parse(schemaText).AsObject()
    node["$ref"] <- JsonValue.Create("#/$defs/" + def)
    node["$id"] <- JsonValue.Create("urn:truestep:record:test:" + def)
    JsonSchema.FromText(node.ToJsonString())

let private cache = System.Collections.Concurrent.ConcurrentDictionary<string, JsonSchema>()

let private options =
    EvaluationOptions(OutputFormat = OutputFormat.List, RequireFormatValidation = true)

/// JsonSchema.Net 7.x: evaluating a JsonSchema from several threads at once is not thread-safe (spurious oneOf /
/// required failures when test classes run in parallel), so evaluations are serialised.
let private evaluateLock = obj ()

/// Returns the validation errors (empty = valid).
let validate (def: string) (json: string) : string list =
    let schema = cache.GetOrAdd(def, schemaFor)
    let instance = JsonNode.Parse json
    let result = lock evaluateLock (fun () -> schema.Evaluate(instance, options))
    if result.IsValid then
        []
    else
        [ for d in result.Details do
              if not (isNull d.Errors) then
                  for KeyValue(k, v) in d.Errors do
                      yield $"{d.InstanceLocation} ({d.EvaluationPath}) {k}: {v}" ]
        |> function
            | [] -> [ "invalid (no details)" ]
            | errs -> errs
