/// Options and helpers shared by the OCEL and XES exporters.
namespace Truestep.Record.Export

open System
open System.Globalization
open Truestep.Record.Schema

/// XES case notion: what one trace is.
[<RequireQualifiedAccess>]
type CaseNotion =
    /// One stint in a top-level window: from a `foreground` of a window until the next `foreground` of another window.
    | Window
    /// One local calendar day of the recording.
    | Day

type Options =
    {
        /// Also export the recorder's own bookkeeping (`recording_state`, `source_health`). Default false.
        includeRecorder: bool
        /// OCEL: one `interaction` object per input-family event, related to that input and to every event it caused
        /// (`causedBy`). Default true. The `causedBy` event attribute is written either way.
        interactionObjects: bool
        /// XES: what one trace is. Default `Window`.
        caseNotion: CaseNotion
    }

module Options =
    let defaults =
        { includeRecorder = false
          interactionObjects = true
          caseNotion = CaseNotion.Window }

/// Helpers used by both formats.
module Common =
    /// Verbs of the recorder itself, left out unless `includeRecorder`.
    let recorderVerbs = set [ "recording_state"; "source_health"; "app_seen" ]

    /// The events an export contains, in recording order.
    let select (options: Options) (events: Event list) =
        events
        |> List.filter (fun e -> options.includeRecorder || not (recorderVerbs.Contains e.verb))

    /// ISO 8601 with the recorded offset; fractional seconds without trailing zeros (the truestep-record JSON convention).
    let time (t: DateTimeOffset) =
        t.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture)

    /// Globally unique event id: `<recording id>#<seq>`.
    let eventId (e: Event) = $"{e.session}#{e.seq}"

    /// Id of the event that `seq` names in the same recording.
    let eventIdOf (session: string) (seq: int64) = $"{session}#{seq}"

    /// The word for the subject in an activity label: its name, else its automation id; None when it has neither.
    let subjectLabel (s: Subject) =
        s.name |> Option.orElse s.automationId |> Option.filter (String.IsNullOrWhiteSpace >> not)

    /// JSON name of a subject kind / enum case (`Window`, `Uia`, ...).
    let caseName (x: 'T) =
        match Reflection.FSharpValue.GetUnionFields(x, typeof<'T>) with
        | case, _ -> case.Name

    let actorName (a: Actor) =
        match a with
        | Actor.User -> "user"
        | Actor.App -> "app"
        | Actor.System -> "system"

    let confidenceName (c: CauseConfidence) =
        match c with
        | CauseConfidence.SameElement -> "sameElement"
        | CauseConfidence.SameProcess -> "sameProcess"
        | CauseConfidence.TimeWindowOnly -> "timeWindowOnly"

/// A replay-fact attribute value (docs/event-schema.md#replay-facts), shared by OCEL and XES so both use the same
/// names and types.
[<RequireQualifiedAccess>]
type ReplayValue =
    | Str of string
    | Int of int64
    | Bool of bool
    | Time of DateTimeOffset

module Replay =
    /// The replay facts of an event as attributes, with the same names in every export: `uniqueAutomationId`,
    /// `uniqueName`, `uniquePath`, `uniqueScope`, `targetEnabled`, `targetOffscreen`, `targetReadOnly`,
    /// `targetPatterns` (comma-joined), `targetEnabledAt`, `icon`, `defaultButton`, `cursor`, `durationMs`, `os`,
    /// `dpi`, `screens`, `screenSizes`, `uiLanguage`, `exe`, `fileVersion`, `productVersion`, `bitness`, `tech`.
    let attributes (e: Event) : (string * ReplayValue) list =
        let s n v = Some(n, ReplayValue.Str v)
        let i n (v: int) = Some(n, ReplayValue.Int(int64 v))
        let b n v = Some(n, ReplayValue.Bool v)
        let opt f n v = v |> Option.bind (f n)
        match e.payload with
        | Some(Payload.Input(uniqueness = u; target = t)) ->
            [ opt i "uniqueAutomationId" (u |> Option.bind (fun u -> u.automationId))
              opt i "uniqueName" (u |> Option.bind (fun u -> u.name))
              opt i "uniquePath" (u |> Option.bind (fun u -> u.path))
              opt s "uniqueScope" (u |> Option.bind (fun u -> u.scope))
              opt b "targetEnabled" (t |> Option.map (fun t -> t.enabled))
              opt b "targetOffscreen" (t |> Option.bind (fun t -> t.offscreen))
              opt b "targetReadOnly" (t |> Option.bind (fun t -> t.readOnly))
              opt s "targetPatterns" (t |> Option.map (fun t -> String.Join(",", t.patterns)))
              t |> Option.bind (fun t -> t.enabledAt) |> Option.map (fun at -> "targetEnabledAt", ReplayValue.Time at) ]
        | Some(Payload.Dialog(icon = icon; defaultButton = d)) -> [ opt s "icon" icon; opt s "defaultButton" d ]
        | Some(Payload.Busy(cursor, duration)) -> [ s "cursor" cursor; opt i "durationMs" duration ]
        | Some(Payload.Recording(env = Some env)) ->
            [ s "os" env.os
              opt i "dpi" env.dpi
              i "screens" env.screens.Length
              (if env.screens.IsEmpty then None
               else s "screenSizes" (String.Join(",", env.screens |> List.map (fun z -> $"{z.width}x{z.height}"))))
              opt s "uiLanguage" env.uiLanguage ]
        | Some(Payload.AppSeen(exe, fileVersion, productVersion, bitness, tech)) ->
            [ s "exe" exe
              opt s "fileVersion" fileVersion
              opt s "productVersion" productVersion
              opt i "bitness" bitness
              opt s "tech" (tech |> Option.map (fun t -> (Reflection.FSharpValue.GetUnionFields(t, typeof<AppTech>) |> fst).Name)) ]
        | _ -> []
        |> List.choose id

    let canonicalize (elements: ElementTable option) (events: Event list) = ElementTable.canonicalize elements events
