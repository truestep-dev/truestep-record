/// Options and helpers shared by the OCEL and XES exporters.
namespace Wintrail.Export

open System
open System.Globalization
open Wintrail.Schema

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

    /// ISO 8601 with the recorded offset; fractional seconds without trailing zeros (the wintrail JSON convention).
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
