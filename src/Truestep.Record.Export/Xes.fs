/// A recording as an IEEE 1849-2016 XES event log: one case notion, one trace per case.
///
/// concept:name = verb + subject name ("click Save"), time:timestamp = event time, org:resource = actor. Traces are
/// top-level window stints or days (`Options.caseNotion`). See docs/export.md.
module Truestep.Record.Export.Xes

open System
open System.IO
open System.Text
open System.Xml
open Truestep.Record.Schema

/// XES attribute value (the XES types this export uses).
[<RequireQualifiedAccess>]
type XValue =
    | String of string
    | Date of DateTimeOffset
    | Int of int64
    | Boolean of bool

type Trace =
    { id: string
      attributes: (string * XValue) list
      events: Event list }

/// Activity name: the verb, plus the subject's name (or automation id) when it has one.
let activity (e: Event) =
    match Common.subjectLabel e.subject with
    | Some label -> e.verb + " " + label
    | None -> e.verb

/// Splits the exported events into traces.
/// Window: a trace starts at each `foreground` of a window other than the current one (`<recording>:<ref>@<seq>`);
/// events before the first foreground form the trace `<recording>:start`. Everything in between belongs to the stint,
/// whatever its process (a session lock while Excel is in front is part of the Excel stint).
/// Day: one trace per local date of the event time (`<recording>:yyyy-MM-dd`).
/// Which trace an event belongs to follows recording order (`seq`); within a trace the events are then put in time
/// order (ties keep recording order), as XES requires: a source can report an event after events with a later time
/// (Excel's COM events arrive late, the recorder stamps its own events on arrival).
let traces (options: Options) (events: Event list) : Trace list =
    let events = Common.select options events
    let inTimeOrder (t: Trace) =
        { t with events = t.events |> List.sortBy (fun e -> e.t.UtcTicks, e.seq) }
    match options.caseNotion with
    | CaseNotion.Day ->
        events
        |> List.groupBy (fun e -> e.t.ToString("yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture))
        |> List.map (fun (day, evs) ->
            let session = (List.head evs).session
            { id = $"{session}:{day}"
              attributes = [ "day", XValue.String day ]
              events = evs }
            |> inTimeOrder)
    | CaseNotion.Window ->
        let foregroundRef (e: Event) =
            match e.verb, e.subject.kind, e.subject.ref with
            | "foreground", (SubjectKind.Window | SubjectKind.Dialog), Some ref -> Some ref
            | _ -> None
        let folder (acc: (string option * Trace) list) (e: Event) =
            let acc =
                match foregroundRef e, acc with
                | Some ref, (current, _) :: _ when current = Some ref -> acc
                | Some ref, _ ->
                    let attributes =
                        [ yield "windowRef", XValue.String ref
                          match e.subject.name with
                          | Some title -> yield "window", XValue.String title
                          | None -> ()
                          match e.app with
                          | Some a -> yield "app", XValue.String a.exe
                          | None -> () ]
                    (Some ref,
                     { id = $"{e.session}:{ref}@{e.seq}"
                       attributes = attributes
                       events = [] })
                    :: acc
                | None, [] -> [ None, { id = $"{e.session}:start"; attributes = []; events = [] } ]
                | None, _ -> acc
            match acc with
            | (r, t) :: rest -> (r, { t with events = e :: t.events }) :: rest
            | [] -> []
        events
        |> List.fold folder []
        |> List.rev
        |> List.map (fun (_, t) -> inTimeOrder { t with events = List.rev t.events })

let private eventAttributes (e: Event) : (string * XValue) list =
    [ yield "concept:name", XValue.String(activity e)
      yield "lifecycle:transition", XValue.String "complete"
      yield "time:timestamp", XValue.Date e.t
      match e.actor with
      | Some a -> yield "org:resource", XValue.String(Common.actorName a)
      | None -> ()
      yield "verb", XValue.String e.verb
      yield "seq", XValue.Int e.seq
      yield "subjectKind", XValue.String(Common.caseName e.subject.kind)
      match e.subject.ref with
      | Some r -> yield "subjectRef", XValue.String r
      | None -> ()
      match e.subject.topLevelRef with
      | Some r -> yield "topLevelRef", XValue.String r
      | None -> ()
      match e.app with
      | Some a -> yield "app", XValue.String a.exe
      | None -> ()
      match e.payload with
      | Some(Payload.Input(keys = Some keys)) -> yield "keys", XValue.String keys
      | _ -> ()
      // replay facts (docs/event-schema.md#replay-facts): the same names and types as in OCEL
      for n, v in Replay.attributes e do
          yield
              n,
              (match v with
               | ReplayValue.Str x -> XValue.String x
               | ReplayValue.Int x -> XValue.Int x
               | ReplayValue.Bool x -> XValue.Boolean x
               | ReplayValue.Time x -> XValue.Date x)
      match e.causedBy with
      | Some c -> yield "causedBy", XValue.Int c
      | None -> ()
      match e.causeConfidence with
      | Some c -> yield "causeConfidence", XValue.String(Common.confidenceName c)
      | None -> ()
      match e.count with
      | Some n -> yield "count", XValue.Int(int64 n)
      | None -> ()
      match e.partial with
      | Some p -> yield "partial", XValue.Boolean p
      | None -> () ]

let private writeAttribute (w: XmlWriter) (key: string, value: XValue) =
    let element, text =
        match value with
        | XValue.String s -> "string", s
        | XValue.Date t -> "date", Common.time t
        | XValue.Int n -> "int", n.ToString(Globalization.CultureInfo.InvariantCulture)
        | XValue.Boolean b -> "boolean", (if b then "true" else "false")
    w.WriteStartElement element
    w.WriteAttributeString("key", key)
    w.WriteAttributeString("value", text)
    w.WriteEndElement()

/// XES namespace as written by OpenXES / ProM and the IEEE 1849-2016 examples.
[<Literal>]
let Namespace = "http://www.xes-standard.org/"

let private extensions =
    [ "Concept", "concept"; "Time", "time"; "Organizational", "org"; "Lifecycle", "lifecycle" ]

/// The XES document (UTF-8, indented).
let toXml (options: Options) (events: Event list) : string =
    let traces = traces options events
    let settings =
        XmlWriterSettings(Indent = true, IndentChars = "  ", NewLineChars = "\n", Encoding = UTF8Encoding(false))
    use stream = new MemoryStream()
    use w = XmlWriter.Create(stream, settings)
    w.WriteStartDocument()
    w.WriteStartElement("log", Namespace)
    w.WriteAttributeString("xes.version", "1849-2016")
    for name, prefix in extensions do
        w.WriteStartElement "extension"
        w.WriteAttributeString("name", name)
        w.WriteAttributeString("prefix", prefix)
        w.WriteAttributeString("uri", $"http://www.xes-standard.org/{prefix}.xesext")
        w.WriteEndElement()
    w.WriteStartElement "global"
    w.WriteAttributeString("scope", "trace")
    writeAttribute w ("concept:name", XValue.String "__INVALID__")
    w.WriteEndElement()
    w.WriteStartElement "global"
    w.WriteAttributeString("scope", "event")
    writeAttribute w ("concept:name", XValue.String "__INVALID__")
    writeAttribute w ("lifecycle:transition", XValue.String "complete")
    writeAttribute w ("time:timestamp", XValue.Date DateTimeOffset.UnixEpoch)
    w.WriteEndElement()
    for name, keys in [ "Activity", "concept:name"; "Verb", "verb" ] do
        w.WriteStartElement "classifier"
        w.WriteAttributeString("name", name)
        w.WriteAttributeString("keys", keys)
        w.WriteEndElement()
    match Common.select options events with
    | first :: _ -> writeAttribute w ("concept:name", XValue.String first.session)
    | [] -> ()
    writeAttribute
        w
        ("caseNotion",
         XValue.String(
             match options.caseNotion with
             | CaseNotion.Window -> "window"
             | CaseNotion.Day -> "day"
         ))
    for t in traces do
        w.WriteStartElement "trace"
        writeAttribute w ("concept:name", XValue.String t.id)
        for a in t.attributes do
            writeAttribute w a
        for e in t.events do
            w.WriteStartElement "event"
            for a in eventAttributes e do
                writeAttribute w a
            w.WriteEndElement()
        w.WriteEndElement()
    w.WriteEndElement()
    w.WriteEndDocument()
    w.Flush()
    Encoding.UTF8.GetString(stream.ToArray()) + "\n"
