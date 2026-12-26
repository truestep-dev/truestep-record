/// Well-formedness and structure of an IEEE 1849-2016 XES document: XML that parses (no DTD), a `log` root in the XES
/// namespace with `xes.version`, attribute elements of the standard types with `key` and `value` and values of that
/// type, declared extensions for every prefixed key, and every event with concept:name and time:timestamp, in time
/// order within its trace. No XSD is vendored (the IEEE schema's license is unclear), so this is a structural check.
module Truestep.Record.Export.Tests.XesValidator

open System
open System.IO
open System.Xml
open System.Xml.Linq

let private ns = XNamespace.Get "http://www.xes-standard.org/"

let private attributeTypes =
    set [ "string"; "date"; "int"; "float"; "boolean"; "id"; "list"; "container" ]

let private valueOk (ty: string) (v: string) =
    let inv = Globalization.CultureInfo.InvariantCulture
    match ty with
    | "date" ->
        try
            XmlConvert.ToDateTimeOffset v |> ignore
            true
        with :? FormatException ->
            false
    | "int" -> fst (Int64.TryParse(v, Globalization.NumberStyles.Integer, inv))
    | "float" -> fst (Double.TryParse(v, Globalization.NumberStyles.Float, inv))
    | "boolean" -> v = "true" || v = "false"
    | _ -> true

/// Returns the problems found (empty = valid). Throws XmlException when the document is not well-formed XML.
let validate (xml: string) : string list =
    let settings = XmlReaderSettings(DtdProcessing = DtdProcessing.Prohibit)
    use reader = XmlReader.Create(new StringReader(xml), settings)
    let doc = XDocument.Load reader
    let log = doc.Root
    let prefixes =
        log.Elements(ns + "extension") |> Seq.map (fun e -> e.Attribute(XName.Get "prefix").Value) |> set
    let attrs (parent: XElement) =
        parent.Elements() |> Seq.filter (fun e -> attributeTypes.Contains e.Name.LocalName) |> List.ofSeq
    let key (a: XElement) = a.Attribute(XName.Get "key").Value
    let find (parent: XElement) (k: string) =
        attrs parent |> List.tryFind (fun a -> key a = k)
    [ if log.Name <> ns + "log" then
          yield $"root is {log.Name}, not {{{ns}}}log"
      if isNull (log.Attribute(XName.Get "xes.version")) then
          yield "log has no xes.version"
      for a in log.Descendants() |> Seq.filter (fun e -> attributeTypes.Contains e.Name.LocalName) do
          let k = a.Attribute(XName.Get "key")
          let v = a.Attribute(XName.Get "value")
          if a.Name.Namespace <> ns then
              yield $"{a.Name}: not in the XES namespace"
          if isNull k then
              yield $"{a.Name}: no key"
          elif k.Value.Contains ':' && not (prefixes.Contains(k.Value.Split(':').[0])) then
              yield $"{k.Value}: extension prefix not declared"
          if a.Name.LocalName <> "list" && a.Name.LocalName <> "container" then
              if isNull v then
                  yield $"{a.Name.LocalName} {k}: no value"
              elif not (valueOk a.Name.LocalName v.Value) then
                  yield $"{a.Name.LocalName} {k.Value}: '{v.Value}' is not a {a.Name.LocalName}"
      for trace in log.Elements(ns + "trace") do
          let name = find trace "concept:name"
          if name.IsNone then
              yield "trace without concept:name"
          let last = ref DateTimeOffset.MinValue
          for ev in trace.Elements(ns + "event") do
              if (find ev "concept:name").IsNone then
                  yield "event without concept:name"
              match find ev "time:timestamp" with
              | Some t when t.Name.LocalName = "date" ->
                  let time = XmlConvert.ToDateTimeOffset(t.Attribute(XName.Get "value").Value)
                  if time < last.Value then
                      yield $"trace {name |> Option.map key}: events out of time order"
                  last.Value <- time
              | _ -> yield "event without a date time:timestamp" ]
