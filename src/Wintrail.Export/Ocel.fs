/// A recording as an OCEL 2.0 object-centric event log (JSON format, https://www.ocel-standard.org/).
///
/// One OCEL event per wintrail event (`type` = verb), related to the objects it touches: its subject, the top-level
/// window or dialog it happened in, the application, the workbook / sheet, the clipboard item whose keyed hash matches a
/// value, and the `interaction` (input + its effects) it belongs to. See docs/export.md for the mapping.
module Wintrail.Export.Ocel

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Encodings.Web
open System.Text.Json
open Wintrail.Schema

/// An OCEL attribute value. OCEL 2.0 types: string, time, integer, float, boolean.
[<RequireQualifiedAccess>]
type Value =
    | String of string
    | Integer of int64
    | Boolean of bool
    | Time of DateTimeOffset

module Value =
    /// OCEL type name of a value.
    let typeName (v: Value) =
        match v with
        | Value.String _ -> "string"
        | Value.Integer _ -> "integer"
        | Value.Boolean _ -> "boolean"
        | Value.Time _ -> "time"

type Attribute = { name: string; value: Value }

/// An object attribute value from `time` on (static attributes use the Unix epoch, as in the OCEL 2.0 examples).
type TimedAttribute =
    { name: string
      time: DateTimeOffset
      value: Value }

/// Event-to-object or object-to-object relationship.
type Relationship = { objectId: string; qualifier: string }

type OcelEvent =
    { id: string
      ``type``: string
      time: DateTimeOffset
      attributes: Attribute list
      relationships: Relationship list }

type OcelObject =
    { id: string
      ``type``: string
      attributes: TimedAttribute list
      relationships: Relationship list }

/// An event or object type with its attribute declarations (name, OCEL type name).
type TypeDecl =
    { name: string
      attributes: (string * string) list }

type Log =
    { objectTypes: TypeDecl list
      eventTypes: TypeDecl list
      objects: OcelObject list
      events: OcelEvent list }

/// Object type names and their (fixed) attribute declarations, in output order.
module ObjectType =
    [<Literal>]
    let Application = "application"

    [<Literal>]
    let Window = "window"

    [<Literal>]
    let Dialog = "dialog"

    [<Literal>]
    let Element = "element"

    [<Literal>]
    let File = "file"

    [<Literal>]
    let Workbook = "workbook"

    [<Literal>]
    let Sheet = "sheet"

    [<Literal>]
    let ClipboardItem = "clipboard_item"

    [<Literal>]
    let Interaction = "interaction"

    /// One turn of an AI chat (prompt + answer), `<recording id>:a…`.
    [<Literal>]
    let AiTurn = "ai_turn"

    /// The recording itself: every event relates to it, so events without any other object (mark, session_lock,
    /// power_suspend, ...) are not dropped by tools that discard object-less events.
    [<Literal>]
    let Recording = "recording"

    let private str names = names |> List.map (fun n -> n, "string")

    let all: TypeDecl list =
        [ { name = Recording; attributes = [] }
          { name = Application; attributes = str [ "exe"; "tech" ] }
          { name = Window; attributes = str [ "title"; "className" ] }
          { name = Dialog
            attributes = str [ "title"; "className"; "buttons"; "text" ] @ [ "modal", "boolean" ] }
          { name = Element
            attributes =
              str
                  [ "durableRef"
                    "automationId"
                    "name"
                    "controlType"
                    "className"
                    "frameworkId"
                    "path"
                    "topLevelExe"
                    "topLevelClassName"
                    "topLevelTitle" ] }
          { name = File; attributes = str [ "path"; "name"; "nameHash" ] @ [ "size", "integer" ] }
          { name = Workbook; attributes = str [ "name"; "path" ] }
          { name = Sheet; attributes = str [ "name"; "workbook" ] }
          { name = ClipboardItem
            attributes =
              [ "textHash", "string"
                "textLen", "integer"
                "formats", "string"
                "ownerExe", "string"
                "clipSeq", "integer"
                "history", "boolean" ] }
          { name = Interaction; attributes = str [ "verb" ] }
          { name = AiTurn
            attributes = str [ "site"; "app"; "promptKind"; "conversationHash" ] @ [ "turnIndex", "integer" ] } ]

/// Mutable object under construction (local to one `ofEvents` call).
type private ObjectBuilder =
    { id: string
      otype: string
      attributes: ResizeArray<TimedAttribute>
      relationships: ResizeArray<Relationship> }

let private epoch = DateTimeOffset.UnixEpoch

let private addRel (rels: ResizeArray<Relationship>) objectId qualifier =
    if not (rels.Exists(fun r -> r.objectId = objectId && r.qualifier = qualifier)) then
        rels.Add { objectId = objectId; qualifier = qualifier }

/// `before` / `after` as attributes: `<prefix>Kind` (Text | Masked | Empty | NotRead), `<prefix>Text` (Text only),
/// `<prefix>ValueType`, `<prefix>Len`, `<prefix>Hash` (Masked only; the hash only when the recording has one).
let private valueAttributes (prefix: string) (v: ValueRepr) : Attribute list =
    let a n v = { name = prefix + n; value = v }
    match v with
    | ValueRepr.Text t -> [ a "Kind" (Value.String "Text"); a "Text" (Value.String t) ]
    | ValueRepr.Masked(ty, len, hash) ->
        [ a "Kind" (Value.String "Masked")
          a "ValueType" (Value.String ty)
          a "Len" (Value.Integer(int64 len)) ]
        @ (hash |> Option.map (fun h -> a "Hash" (Value.String h)) |> Option.toList)
    | ValueRepr.Empty -> [ a "Kind" (Value.String "Empty") ]
    | ValueRepr.NotRead -> [ a "Kind" (Value.String "NotRead") ]

/// Payload fields that are about the event (fields that describe an object go to the object instead).
let private payloadAttributes (e: Event) (p: Payload) : Attribute list =
    let s n v = Some { name = n; value = Value.String v }
    let i n (v: int64) = Some { name = n; value = Value.Integer v }
    let b n v = Some { name = n; value = Value.Boolean v }
    let opt f n v = v |> Option.bind (f n)
    match p with
    | Payload.Input(keys, aiTurn, clipSeq, via, range, uniqueness, target) ->
        [ opt s "keys" keys
          opt i "clipSeq" clipSeq
          opt s "via" via
          opt s "aiTurn" aiTurn
          opt s "book" (range |> Option.bind (fun r -> r.book))
          opt s "sheet" (range |> Option.bind (fun r -> r.sheet))
          opt s "address" (range |> Option.bind (fun r -> r.address))
          opt i "uniqueAutomationId" (uniqueness |> Option.bind (fun u -> u.automationId) |> Option.map int64)
          opt i "uniqueName" (uniqueness |> Option.bind (fun u -> u.name) |> Option.map int64)
          opt i "uniquePath" (uniqueness |> Option.bind (fun u -> u.path) |> Option.map int64)
          opt b "targetEnabled" (target |> Option.map (fun t -> t.enabled))
          opt b "targetOffscreen" (target |> Option.map (fun t -> t.offscreen))
          opt b "targetReadOnly" (target |> Option.bind (fun t -> t.readOnly))
          opt s "targetPatterns" (target |> Option.map (fun t -> String.Join(",", t.patterns)))
          opt i "enabledMsBefore" (target |> Option.bind (fun t -> t.enabledAt) |> Option.map (fun at -> int64 (e.t - at).TotalMilliseconds)) ]
    | Payload.AiPrompt(site, kind, hash, _, attachments) ->
        [ s "site" site; s "promptKind" kind; opt s "promptHash" hash; i "attachments" (int64 attachments.Length) ]
    | Payload.AiAnswer turn -> [ i "turnIndex" (int64 turn) ]
    | Payload.Element(property, _) -> [ opt s "property" property ]
    | Payload.Window(_, _, modal) -> [ opt b "modal" modal ]
    | Payload.Dialog(icon = icon; defaultButton = defaultButton) -> [ opt s "icon" icon; opt s "defaultButton" defaultButton ]
    | Payload.Clipboard(clipSeq = clipSeq; history = history) -> [ opt i "clipSeq" clipSeq; opt b "history" history ]
    | Payload.ScreenCapture(tool, mode, rect, _, clipSeq, w, h) ->
        [ s "tool" tool
          s "mode" mode
          opt i "rectX" (rect |> Option.map (fun r -> int64 r.x))
          opt i "rectY" (rect |> Option.map (fun r -> int64 r.y))
          opt i "rectWidth" (rect |> Option.map (fun r -> int64 r.width))
          opt i "rectHeight" (rect |> Option.map (fun r -> int64 r.height))
          opt i "clipSeq" clipSeq
          opt i "imageWidth" (w |> Option.map int64)
          opt i "imageHeight" (h |> Option.map int64) ]
    | Payload.File(_, size) -> [ opt i "size" size ]
    | Payload.Excel(_, _, address, cells, areas, _, hasFormula, saveAsUI, success) ->
        [ opt s "address" address
          opt i "cells" cells
          opt i "areas" (areas |> Option.map int64)
          opt b "hasFormula" hasFormula
          opt b "saveAsUI" saveAsUI
          opt b "success" success ]
    | Payload.Session sessionId -> [ opt i "sessionId" (sessionId |> Option.map int64) ]
    | Payload.Ime(layout, imeOpen, conversionMode) ->
        [ s "keyboardLayout" layout; b "imeOpen" imeOpen; opt s "conversionMode" conversionMode ]
    | Payload.Responsiveness(state, pingMs) -> [ s "state" (Common.caseName state); i "pingMs" (int64 pingMs) ]
    | Payload.Process exitCode -> [ opt i "exitCode" (exitCode |> Option.map int64) ]
    | Payload.Mark label -> [ s "label" label ]
    | Payload.Recording(state = state; reason = reason; env = env) ->
        [ s "state" (Common.caseName state)
          opt s "reason" reason
          opt s "os" (env |> Option.map (fun x -> x.os))
          opt i "dpi" (env |> Option.bind (fun x -> x.dpi) |> Option.map int64)
          opt i "screens" (env |> Option.map (fun x -> int64 x.screens.Length))
          opt s "screenSizes" (env |> Option.filter (fun x -> not x.screens.IsEmpty) |> Option.map (fun x -> String.Join(",", x.screens |> List.map (fun z -> $"{z.width}x{z.height}"))))
          opt s "uiLanguage" (env |> Option.bind (fun x -> x.uiLanguage)) ]
    | Payload.AppSeen(exe, fileVersion, productVersion, bitness, tech) ->
        [ s "exe" exe
          opt s "fileVersion" fileVersion
          opt s "productVersion" productVersion
          opt i "bitness" (bitness |> Option.map int64)
          opt s "tech" (tech |> Option.map Common.caseName) ]
    | Payload.Busy(cursor, durationMs) -> [ s "cursor" cursor; opt i "durationMs" (durationMs |> Option.map int64) ]
    | Payload.SourceHealth(source, state, dropped, errors, detail) ->
        [ s "source" (Common.caseName source)
          s "state" (Common.caseName state)
          i "dropped" dropped
          i "errors" errors
          opt s "detail" detail ]
    |> List.choose id

/// Builds the OCEL log of a recording. `elements` is the recording's element table (elements.json), when there is one.
let ofEvents (options: Options) (elements: ElementTable option) (events: Event list) : Log =
    let events = Common.select options events
    let objects = Dictionary<string, ObjectBuilder>()
    let order = ResizeArray<ObjectBuilder>()

    let get otype id =
        match objects.TryGetValue id with
        | true, o -> o
        | _ ->
            let o =
                { id = id
                  otype = otype
                  attributes = ResizeArray()
                  relationships = ResizeArray() }
            objects.[id] <- o
            order.Add o
            o

    /// First value wins; written at the epoch (an attribute that does not change).
    let setStatic (o: ObjectBuilder) name (value: string option) =
        match value with
        | Some v when not (o.attributes.Exists(fun a -> a.name = name)) ->
            o.attributes.Add { name = name; time = epoch; value = Value.String v }
        | _ -> ()

    /// A new timed value whenever the value differs from the last one.
    let setTimed (o: ObjectBuilder) name (t: DateTimeOffset) (value: string option) =
        match value with
        | Some v ->
            let last = o.attributes |> Seq.tryFindBack (fun a -> a.name = name)
            if last |> Option.forall (fun a -> a.value <> Value.String v) then
                o.attributes.Add { name = name; time = t; value = Value.String v }
        | None -> ()

    let application (exe: string) (tech: AppTech option) =
        let o = get ObjectType.Application ("application:" + exe)
        setStatic o "exe" (Some exe)
        setStatic o "tech" (tech |> Option.map Common.caseName)
        o

    let appOf (e: Event) =
        e.app |> Option.map (fun a -> application a.exe a.tech)

    let linkApp (o: ObjectBuilder) (app: ObjectBuilder option) =
        app |> Option.iter (fun a -> addRel o.relationships a.id "app")

    let session = events |> List.tryHead |> Option.map (fun e -> e.session) |> Option.defaultValue ""
    let localId (ref: string) = session + ":" + ref

    /// Window or dialog by recording-local ref (`w…` / `d…`).
    let topLevel (ref: string) =
        if ref.StartsWith 'd' then get ObjectType.Dialog (localId ref) else get ObjectType.Window (localId ref)

    let element (e: Event) (ref: string) =
        let o = get ObjectType.Element (localId ref)
        match elements |> Option.bind (ElementTable.tryFind ref) with
        | Some entry ->
            let d = entry.descriptor
            setStatic o "durableRef" (Some(DurableRef.value entry.durableRef))
            setStatic o "automationId" d.automationId
            setStatic o "name" d.name
            setStatic o "controlType" d.controlType
            setStatic o "className" d.className
            setStatic o "frameworkId" d.frameworkId
            setStatic o "path" (d.path |> Option.map ElementPath.render)
            setStatic o "topLevelExe" (Some d.topLevel.exe)
            setStatic o "topLevelClassName" d.topLevel.className
            setStatic o "topLevelTitle" d.topLevel.title
        | None -> setStatic o "durableRef" (Some(DurableRef.value (DurableRef.create e.session ref)))
        // what the events say fills what the table did not have
        let s = e.subject
        setStatic o "automationId" s.automationId
        setStatic o "name" s.name
        setStatic o "controlType" s.controlType
        setStatic o "className" s.className
        match e.payload with
        | Some(Payload.Element(_, frameworkId)) -> setStatic o "frameworkId" frameworkId
        | _ -> ()
        setStatic o "path" s.path
        match s.topLevelRef with
        | Some tl -> addRel o.relationships (topLevel tl).id "in"
        | None -> linkApp o (appOf e)
        o

    let file (path: string option) (name: string option) =
        path
        |> Option.orElse name
        |> Option.map (fun key ->
            let o = get ObjectType.File ("file:" + key)
            setStatic o "path" path
            setStatic o "name" name
            o)

    let workbook (name: string) (path: string option) =
        let o = get ObjectType.Workbook ("workbook:" + name)
        setStatic o "name" (Some name)
        setStatic o "path" path
        o

    let sheet (book: string) (name: string) =
        let o = get ObjectType.Sheet ("sheet:" + book + "!" + name)
        setStatic o "name" (Some name)
        setStatic o "workbook" (Some book)
        addRel o.relationships (workbook book None).id "workbook"
        o

    /// Clipboard items are keyed by the clipboard sequence number when it was recorded (one item per copied content,
    /// `clipboard:<recording id>#clip<n>`), else by the keyed text hash (equal text = one item), else one item per update.
    let clipboardKey (e: Event) =
        match e.payload with
        | Some(Payload.Clipboard(clipSeq = Some n)) -> $"clipboard:{e.session}#clip{n}"
        | Some(Payload.Clipboard(_, _, Some hash, _, _, _, _)) -> "clipboard:" + hash
        | _ -> "clipboard:" + Common.eventId e

    let addInt (o: ObjectBuilder) name (v: int64 option) =
        if not (o.attributes.Exists(fun a -> a.name = name)) then
            v |> Option.iter (fun n -> o.attributes.Add { name = name; time = epoch; value = Value.Integer n })

    let clipboard (e: Event) =
        let o = get ObjectType.ClipboardItem (clipboardKey e)
        match e.payload with
        | Some(Payload.Clipboard(formats, textLen, textHash, ownerExe, clipSeq, history, _)) ->
            setStatic o "textHash" textHash
            addInt o "textLen" (textLen |> Option.map int64)
            setStatic o "formats" (if formats.IsEmpty then None else Some(String.Join(",", formats)))
            setStatic o "ownerExe" ownerExe
            addInt o "clipSeq" clipSeq
            if history = Some true && not (o.attributes.Exists(fun a -> a.name = "history")) then
                o.attributes.Add { name = "history"; time = epoch; value = Value.Boolean true }
            ownerExe |> Option.iter (fun exe -> addRel o.relationships (application exe None).id "owner")
        | _ -> ()
        o

    /// An AI chat turn (`<recording id>:a…`), its attributes from its prompt / answer.
    let aiTurn (ref: string) = get ObjectType.AiTurn (localId ref)

    let fillAiTurn (o: ObjectBuilder) (e: Event) =
        match e.payload with
        | Some(Payload.AiPrompt(site = site; promptKind = kind)) ->
            setStatic o "site" (Some site)
            setStatic o "promptKind" (Some kind)
        | _ -> ()
        setStatic o "app" (e.app |> Option.map (fun a -> a.exe))
        setStatic o "conversationHash" e.subject.conversationHash
        addInt o "turnIndex" (e.subject.turnIndex |> Option.map int64)
        // answered by the application (the browser for a site; the site is an attribute)
        e.app |> Option.iter (fun a -> addRel o.relationships (application a.exe a.tech).id "answered_by")

    /// An attached file, pseudonymous: keyed by its name hash.
    let attachedFile (a: AiAttachment) =
        a.nameHash
        |> Option.map (fun h ->
            let o = get ObjectType.File ("file:hash:" + h)
            setStatic o "nameHash" (Some h)
            addInt o "size" a.size
            o)

    // first pass: which inputs exist (targets of causedBy) and which clipboard hashes
    let inputs =
        events |> List.filter (fun e -> Verbs.isInput e.verb) |> List.map (fun e -> e.seq) |> set

    let clipboardByHash =
        events
        |> List.choose (fun e ->
            match e.subject.kind, e.payload with
            | SubjectKind.Clipboard, Some(Payload.Clipboard(_, _, Some hash, _, _, _, _)) -> Some(hash, clipboardKey e)
            | _ -> None)
        |> List.distinctBy fst
        |> dict

    /// Clipboard updates by their clipboard sequence number (the latest one wins).
    let updateByClipSeq =
        events
        |> List.choose (fun e ->
            match e.verb, e.payload with
            | "clipboard_update", Some(Payload.Clipboard(clipSeq = Some n)) -> Some(n, e)
            | _ -> None)
        |> dict

    let clipSeqOf (e: Event) =
        match e.payload with
        | Some(Payload.Input(clipSeq = s)) -> s
        | _ -> None

    /// The clipboard update a copy / cut produced: the first one after it, in the same process, within 5 s (with a
    /// larger clipSeq when both have one).
    let producedBy (cp: Event) =
        events
        |> List.tryFind (fun u ->
            u.verb = "clipboard_update" && u.seq > cp.seq && (u.t - cp.t).TotalSeconds <= 5.0
            && (match u.app, cp.app with Some a, Some b -> a.pid = b.pid | _ -> true)
            && (match clipSeqOf cp, (match u.payload with Some(Payload.Clipboard(clipSeq = s)) -> s | _ -> None) with
                | Some a, Some b -> b > a
                | _ -> true))

    let eventTypes = Dictionary<string, ResizeArray<string * string>>()
    let eventTypeOrder = ResizeArray<string>()

    let declare (verb: string) (attributes: Attribute list) =
        let decl =
            match eventTypes.TryGetValue verb with
            | true, d -> d
            | _ ->
                let d = ResizeArray()
                eventTypes.[verb] <- d
                eventTypeOrder.Add verb
                d
        for a in attributes do
            if not (decl.Exists(fun (n, _) -> n = a.name)) then
                decl.Add(a.name, Value.typeName a.value)

    let convert (e: Event) : OcelEvent =
              let rels = ResizeArray<Relationship>()
              let relate (o: ObjectBuilder) qualifier = addRel rels o.id qualifier
              let app = appOf e
              let s = e.subject
              let subjectObject =
                  match s.kind, s.ref with
                  | SubjectKind.Window, Some ref ->
                      let o = get ObjectType.Window (localId ref)
                      setStatic o "className" s.className
                      setTimed o "title" e.t s.name
                      linkApp o app
                      match e.payload with
                      | Some(Payload.Window(_, Some owner, _)) -> addRel o.relationships (topLevel owner).id "owner"
                      | _ -> ()
                      Some o
                  | SubjectKind.Dialog, Some ref ->
                      let o = get ObjectType.Dialog (localId ref)
                      match e.payload with
                      | Some(Payload.Dialog(title, className, buttons, text, owner, modal, _, _)) ->
                          setStatic o "title" title
                          setStatic o "className" className
                          setStatic o "buttons" (if buttons.IsEmpty then None else Some(String.Join("\n", buttons)))
                          setStatic o "text" (if text.IsEmpty then None else Some(String.Join("\n", text)))
                          if not (o.attributes.Exists(fun a -> a.name = "modal")) then
                              modal
                              |> Option.iter (fun m -> o.attributes.Add { name = "modal"; time = epoch; value = Value.Boolean m })
                          match owner with
                          | Some ow -> linkApp o (Some(application ow.exe None))
                          | None -> linkApp o app
                      | _ -> linkApp o app
                      setStatic o "title" s.name
                      setStatic o "className" s.className
                      Some o
                  | SubjectKind.Element, Some ref -> Some(element e ref)
                  | SubjectKind.File, _ -> file s.path s.name
                  | SubjectKind.Workbook, _ ->
                      let book =
                          match e.payload with
                          | Some(Payload.Excel(book = Some b)) -> Some b
                          | _ -> s.name
                      book |> Option.map (fun b -> workbook b s.path)
                  | SubjectKind.Sheet, _ ->
                      match e.payload, s.name with
                      | Some(Payload.Excel(book = Some b; sheet = sh)), name ->
                          sh |> Option.orElse name |> Option.map (sheet b)
                      | _ -> None
                  | SubjectKind.Clipboard, _ -> Some(clipboard e)
                  | SubjectKind.AiTurn, Some ref ->
                      let o = aiTurn ref
                      fillAiTurn o e
                      Some o
                  | _ -> None
              subjectObject |> Option.iter (fun o -> relate o "subject")
              relate (get ObjectType.Recording ("recording:" + e.session)) "recording"
              match s.kind, s.topLevelRef with
              | (SubjectKind.Window | SubjectKind.Dialog), _ -> ()
              | _, Some tl ->
                  let o = topLevel tl
                  linkApp o app
                  relate o "in"
              | _ -> ()
              app |> Option.iter (fun a -> relate a "app")
              match e.payload with
              | Some(Payload.Excel(book = Some b; sheet = sh)) ->
                  // the workbook / sheet the event is in, unless it is the subject itself
                  let unlessSubject (o: ObjectBuilder) qualifier =
                      if subjectObject |> Option.forall (fun so -> so.id <> o.id) then relate o qualifier
                  unlessSubject (workbook b None) "workbook"
                  sh |> Option.iter (fun n -> unlessSubject (sheet b n) "sheet")
              | Some(Payload.File(oldPath = Some old)) ->
                  file (Some old) None |> Option.iter (fun o -> relate o "renamed from")
              | _ -> ()
              // lineage (docs/lineage.md): copies and pastes relate to the clipboard item they produced / pasted; the
              // item relates to where it was copied from and pasted to, captures to the windows they captured
              let rangeSheet (r: RangeRef option) =
                  match r with
                  | Some { book = Some b; sheet = Some sh } -> Some(sheet b sh)
                  | Some { book = Some b } -> Some(workbook b None)
                  | _ -> None
              match e.verb, e.payload with
              | ("copy" | "cut"), Some(Payload.Input(aiTurn = ai; range = range)) ->
                  match producedBy e with
                  | Some u ->
                      let item = clipboard u
                      relate item "clipboard"
                      let source =
                          match ai, rangeSheet range with
                          | Some a, _ -> Some(aiTurn a)
                          | None, Some sh -> Some sh
                          | None, None -> subjectObject
                      source |> Option.iter (fun s -> addRel item.relationships s.id "copied_from")
                  | None -> ()
              | "paste", Some(Payload.Input(clipSeq = Some n; range = range)) ->
                  match updateByClipSeq.TryGetValue n with
                  | true, u when u.seq < e.seq ->
                      let item = clipboard u
                      relate item "clipboard"
                      match rangeSheet range |> Option.orElse subjectObject with
                      | Some target -> addRel item.relationships target.id "pasted_to"
                      | None -> ()
                  | _ -> ()
              | "ai_prompt", Some(Payload.AiPrompt(attachments = attachments)) ->
                  let turn = subjectObject
                  for a in attachments do
                      let attached =
                          match a.clipSeq with
                          | Some n ->
                              match updateByClipSeq.TryGetValue n with
                              | true, u when u.seq < e.seq -> Some(clipboard u)
                              | _ -> None
                          | None -> attachedFile a
                      match attached with
                      | Some o ->
                          relate o "attachment"
                          turn |> Option.iter (fun t -> addRel o.relationships t.id "attached_to")
                      | None -> ()
              | "screen_capture", Some(Payload.ScreenCapture(captured = captured; clipSeq = clipSeq)) ->
                  let windows =
                      captured |> List.choose (fun w -> w.windowRef |> Option.map (fun r -> topLevel r, w))
                  for o, w in windows do
                      setTimed o "title" e.t w.title
                      linkApp o (Some(application w.exe None))
                      relate o "captured_from"
                  match clipSeq |> Option.bind (fun n -> match updateByClipSeq.TryGetValue n with | true, u -> Some u | _ -> None) with
                  | Some u ->
                      let item = clipboard u
                      relate item "clipboard"
                      for o, _ in windows do
                          addRel item.relationships o.id "captured_from"
                  | None -> ()
              | _ -> ()
              // a masked value whose keyed hash equals a clipboard item's: the same text (same installation only)
              for qualifier, v in [ "value before", e.before; "value after", e.after ] do
                  match v with
                  | Some(ValueRepr.Masked(hash = Some h)) when s.kind <> SubjectKind.Clipboard ->
                      match clipboardByHash.TryGetValue h with
                      | true, id when objects.ContainsKey id -> addRel rels id qualifier
                      | true, id ->
                          // the item is first copied later in the recording: create it from its update event
                          events
                          |> List.tryFind (fun c -> clipboardKey c = id && c.subject.kind = SubjectKind.Clipboard)
                          |> Option.iter (fun c -> relate (clipboard c) qualifier)
                      | _ -> ()
                  | _ -> ()
              if options.interactionObjects then
                  if Verbs.isInput e.verb then
                      let o = get ObjectType.Interaction ("interaction:" + Common.eventId e)
                      setStatic o "verb" (Some e.verb)
                      relate o "input"
                  match e.causedBy with
                  | Some c when inputs.Contains c ->
                      addRel rels ("interaction:" + Common.eventIdOf e.session c) "effect"
                  | _ -> ()
              let attributes =
                  [ yield { name = "seq"; value = Value.Integer e.seq }
                    match e.actor with
                    | Some a -> yield { name = "actor"; value = Value.String(Common.actorName a) }
                    | None -> ()
                    yield
                        { name = "source"
                          value = Value.String(String.Join(",", e.source |> List.map Common.caseName)) }
                    yield { name = "subjectKind"; value = Value.String(Common.caseName s.kind) }
                    match e.causedBy with
                    | Some c -> yield { name = "causedBy"; value = Value.String(Common.eventIdOf e.session c) }
                    | None -> ()
                    match e.causeConfidence with
                    | Some c -> yield { name = "causeConfidence"; value = Value.String(Common.confidenceName c) }
                    | None -> ()
                    match e.count with
                    | Some n -> yield { name = "count"; value = Value.Integer(int64 n) }
                    | None -> ()
                    match e.partial with
                    | Some p -> yield { name = "partial"; value = Value.Boolean p }
                    | None -> ()
                    match e.partialReason with
                    | Some r -> yield { name = "partialReason"; value = Value.String r }
                    | None -> ()
                    yield! e.before |> Option.map (valueAttributes "before") |> Option.defaultValue []
                    yield! e.after |> Option.map (valueAttributes "after") |> Option.defaultValue []
                    yield! e.payload |> Option.map (payloadAttributes e) |> Option.defaultValue [] ]
              declare e.verb attributes
              { id = Common.eventId e
                ``type`` = e.verb
                time = e.t
                attributes = attributes
                relationships = List.ofSeq rels }

    let ocelEvents = events |> List.map convert

    // a workbook whose path is also a recorded file
    for o in List.ofSeq order do
        if o.otype = ObjectType.Workbook then
            match o.attributes |> Seq.tryFind (fun a -> a.name = "path") with
            | Some { value = Value.String p } when objects.ContainsKey("file:" + p) ->
                addRel o.relationships ("file:" + p) "file"
            | _ -> ()

    let used = order |> Seq.map (fun o -> o.otype) |> set

    { objectTypes = ObjectType.all |> List.filter (fun t -> used.Contains t.name)
      eventTypes =
        [ for verb in eventTypeOrder ->
              { name = verb
                attributes = List.ofSeq eventTypes.[verb] } ]
      objects =
        [ for o in order ->
              { id = o.id
                ``type`` = o.otype
                attributes = List.ofSeq o.attributes
                relationships = List.ofSeq o.relationships } ]
      events = ocelEvents }

let private writeValue (w: Utf8JsonWriter) (v: Value) =
    match v with
    | Value.String s -> w.WriteStringValue s
    | Value.Integer n -> w.WriteNumberValue n
    | Value.Boolean b -> w.WriteBooleanValue b
    | Value.Time t -> w.WriteStringValue(Common.time t)

let private writeRelationships (w: Utf8JsonWriter) (rels: Relationship list) =
    w.WriteStartArray "relationships"
    for r in rels do
        w.WriteStartObject()
        w.WriteString("objectId", r.objectId)
        w.WriteString("qualifier", r.qualifier)
        w.WriteEndObject()
    w.WriteEndArray()

let private writeTypes (w: Utf8JsonWriter) (property: string) (types: TypeDecl list) =
    w.WriteStartArray property
    for t in types do
        w.WriteStartObject()
        w.WriteString("name", t.name)
        w.WriteStartArray "attributes"
        for name, ty in t.attributes do
            w.WriteStartObject()
            w.WriteString("name", name)
            w.WriteString("type", ty)
            w.WriteEndObject()
        w.WriteEndArray()
        w.WriteEndObject()
    w.WriteEndArray()

/// The OCEL 2.0 JSON document (indented, UTF-8, non-ASCII as-is).
let toJson (log: Log) : string =
    use stream = new MemoryStream()
    use w =
        new Utf8JsonWriter(stream, JsonWriterOptions(Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping))
    w.WriteStartObject()
    writeTypes w "objectTypes" log.objectTypes
    writeTypes w "eventTypes" log.eventTypes
    w.WriteStartArray "objects"
    for o in log.objects do
        w.WriteStartObject()
        w.WriteString("id", o.id)
        w.WriteString("type", o.``type``)
        w.WriteStartArray "attributes"
        for a in o.attributes do
            w.WriteStartObject()
            w.WriteString("name", a.name)
            w.WriteString("time", Common.time a.time)
            w.WritePropertyName "value"
            writeValue w a.value
            w.WriteEndObject()
        w.WriteEndArray()
        writeRelationships w o.relationships
        w.WriteEndObject()
    w.WriteEndArray()
    w.WriteStartArray "events"
    for e in log.events do
        w.WriteStartObject()
        w.WriteString("id", e.id)
        w.WriteString("type", e.``type``)
        w.WriteString("time", Common.time e.time)
        w.WriteStartArray "attributes"
        for a in e.attributes do
            w.WriteStartObject()
            w.WriteString("name", a.name)
            w.WritePropertyName "value"
            writeValue w a.value
            w.WriteEndObject()
        w.WriteEndArray()
        writeRelationships w e.relationships
        w.WriteEndObject()
    w.WriteEndArray()
    w.WriteEndObject()
    w.Flush()
    Encoding.UTF8.GetString(stream.ToArray()) + "\n"
