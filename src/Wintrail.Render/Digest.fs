/// digest(since): a short summary of what happened — side effects first (dialogs, files, saves), then activity.
module Wintrail.Render.Digest

open System
open System.Text
open Wintrail.Schema

let render (events: Event list) =
    match events with
    | [] -> "digest: NOTHING OBSERVED"
    | first :: _ ->
        let last = List.last events
        let sb = StringBuilder()
        let add (s: string) = sb.Append(s).Append('\n') |> ignore
        let span = last.t - first.t
        add $"digest #{first.seq}..#{last.seq}  ({events.Length} events over {int span.TotalMinutes}m{span.Seconds:D2}s)"
        let pick verb = events |> List.filter (fun e -> e.verb = verb)
        let dialogs = pick "dialog_open"
        if not dialogs.IsEmpty then
            add $"dialogs opened: {dialogs.Length}"
            for d in dialogs do
                add ("  " + TextFormat.line first.t d)
        let files =
            events |> List.filter (fun e -> e.subject.kind = SubjectKind.File)
        if not files.IsEmpty then
            add $"file changes: {files.Length}"
            for f in files |> List.distinctBy (fun f -> f.subject.path) do
                let shown =
                    match f.subject.path, f.subject.name with
                    | Some p, _ -> Text.quotePath p
                    | None, Some n -> Text.quote n
                    | None, None -> String.Empty
                add $"  {TextFormat.marker f} {shown}"
        let saves = pick "workbook_after_save"
        if not saves.IsEmpty then
            add $"workbook saves: {saves.Length}"
        let problems =
            events
            |> List.filter (fun e ->
                match e.payload with
                | Some(Payload.Responsiveness(state, _)) -> state <> Responsiveness.Responsive
                // Disabled = turned off by the user's settings (no folder, Excel not allowed): not a blind spot
                | Some(Payload.SourceHealth(_, state, _, _, _)) -> state <> HealthState.Healthy && state <> HealthState.Disabled
                | _ -> e.partial = Some true)
        if not problems.IsEmpty then
            add $"problems / blind spots: {problems.Length}"
            for p in problems |> List.truncate 5 do
                add ("  " + TextFormat.line first.t p)
        let turnedOff =
            events
            |> List.choose (fun e ->
                match e.payload with
                | Some(Payload.SourceHealth(source, HealthState.Disabled, _, _, _)) -> Some(string source)
                | _ -> None)
            |> List.distinct
        if not turnedOff.IsEmpty then
            add ("turned off by settings: " + String.Join(", ", turnedOff))
        add "activity by app:"
        events
        |> List.choose (fun e -> e.app |> Option.map (fun a -> a.exe, e))
        |> List.groupBy fst
        |> List.sortByDescending (fun (_, es) -> es.Length)
        |> List.iter (fun (exe, es) ->
            let verbs =
                es
                |> List.countBy (fun (_, e) -> TextFormat.marker e)
                |> List.sortByDescending snd
                |> List.truncate 6
                |> List.map (fun (m, n) -> $"{m}×{n}")
            add $"  {exe}: {es.Length} events ({String.Join(' ', verbs)})")
        sb.ToString().TrimEnd()
