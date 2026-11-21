/// Observation snapshot: the current state derived from the event stream (what is open, focused, responsive).
namespace Wintrail.Schema

open System

type OpenDialog =
    { ref: string
      title: string option
      className: string option
      buttons: string list
      ownerExe: string option
      openedSeq: int64
      causedBy: int64 option }

type ProcessState =
    { pid: int
      exe: string
      responsiveness: Responsiveness
      lastPingMs: int option }

type FocusInfo =
    { app: AppInfo option
      subject: Subject
      seq: int64 }

type Snapshot =
    { schemaVersion: string
      session: string
      /// Last event folded into this snapshot.
      seq: int64
      t: DateTimeOffset option
      recording: RecordingState option
      foreground: FocusInfo option
      focus: FocusInfo option
      dialogs: OpenDialog list
      processes: ProcessState list }

module Snapshot =
    let empty session =
        { schemaVersion = SchemaVersion.Current
          session = session
          seq = 0L
          t = None
          recording = None
          foreground = None
          focus = None
          dialogs = []
          processes = [] }

    let private upsertProcess (p: ProcessState) (ps: ProcessState list) =
        p :: (ps |> List.filter (fun q -> q.pid <> p.pid))

    /// Folds one event into the snapshot. Pure and deterministic.
    let apply (s: Snapshot) (e: Event) : Snapshot =
        let s = { s with seq = e.seq; t = Some e.t }
        let here = { app = e.app; subject = e.subject; seq = e.seq }
        match e.verb, e.payload with
        | "foreground", _ -> { s with foreground = Some here }
        | "focus", _ -> { s with focus = Some here }
        | "dialog_open", Some(Payload.Dialog(buttons, _, _, ownerExe)) ->
            let d =
                { ref = defaultArg e.subject.ref (sprintf "#%d" e.seq)
                  title = e.subject.name
                  className = e.subject.className
                  buttons = buttons
                  ownerExe = ownerExe |> Option.orElse (e.app |> Option.map (fun a -> a.exe))
                  openedSeq = e.seq
                  causedBy = e.causedBy }
            { s with dialogs = s.dialogs @ [ d ] }
        | ("dialog_close" | "window_destroy"), _ ->
            match e.subject.ref with
            | Some r -> { s with dialogs = s.dialogs |> List.filter (fun d -> d.ref <> r) }
            | None -> s
        | "app_responsiveness", Some(Payload.Responsiveness(state, pingMs)) ->
            match e.app with
            | Some a ->
                let p =
                    { pid = a.pid
                      exe = a.exe
                      responsiveness = state
                      lastPingMs = Some pingMs }
                { s with processes = upsertProcess p s.processes }
            | None -> s
        | "process_exit", _ ->
            match e.app with
            | Some a -> { s with processes = s.processes |> List.filter (fun p -> p.pid <> a.pid) }
            | None -> s
        | "recording_state", Some(Payload.Recording(state, _)) -> { s with recording = Some state }
        | _ -> s

    let ofEvents session (events: Event seq) = Seq.fold apply (empty session) events
