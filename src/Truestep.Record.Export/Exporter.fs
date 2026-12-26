/// Entry points: F# (`Export.ocel`, `Export.xes`) and C# (`Exporter.Export`, used by `truestep-record export`).
namespace Truestep.Record.Export

open System
open Truestep.Record.Schema

module Export =
    /// OCEL 2.0 JSON of a recording's events; `elements` = its elements.json, when there is one.
    let ocel (options: Options) (elements: ElementTable option) (events: Event list) =
        Ocel.ofEvents options elements (Replay.canonicalize elements events) |> Ocel.toJson

    /// IEEE 1849 XES of a recording's events.
    let xes (options: Options) (events: Event list) = Xes.toXml options events

    /// XES with element refs canonicalized by the element table (aliases of web elements; `Replay.canonicalize`).
    let xesWith (options: Options) (elements: ElementTable option) (events: Event list) =
        Xes.toXml options (Replay.canonicalize elements events)

/// For C# callers.
type Exporter =
    /// Exports JSONL lines as `format` ("ocel" | "xes"). `elementsJson` is the content of elements.json, or null.
    /// `caseNotion` ("window" | "day") applies to XES. Throws ArgumentException on an unknown format or case notion.
    static member Export
        (lines: string seq, elementsJson: string, format: string, caseNotion: string, includeRecorder: bool)
        : string =
        let notion =
            match caseNotion with
            | null
            | "window" -> CaseNotion.Window
            | "day" -> CaseNotion.Day
            | other -> raise (ArgumentException $"unknown case notion: {other} (window | day)")
        let options =
            { Options.defaults with
                includeRecorder = includeRecorder
                caseNotion = notion }
        let events = Json.parseJsonl lines
        let elements =
            if String.IsNullOrWhiteSpace elementsJson then
                None
            else
                Some(Json.deserialize<ElementTable> elementsJson)
        match format with
        | "ocel" -> Export.ocel options elements events
        | "xes" -> Export.xesWith options elements events
        | other -> raise (ArgumentException $"unknown export format: {other} (jsonl | ocel | xes)")
