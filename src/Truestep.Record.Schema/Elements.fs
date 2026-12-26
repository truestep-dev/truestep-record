/// Durable element references: the element table that turns recording-local refs (`e12`) into descriptors that can
/// be matched again later (by a reader, a test, or a tool that generates automation from a recording).
namespace Truestep.Record.Schema

/// `"<recordingId>:<ref>"`, e.g. `"rec-20261201-090000-7f3a:e12"`. Globally unique provenance of an element observation.
type DurableRef = DurableRef of string

module DurableRef =
    let create (recordingId: string) (localRef: string) = DurableRef(recordingId + ":" + localRef)

    let value (DurableRef s) = s

    /// Splits at the LAST ':' (recording ids never contain ':'). None if malformed.
    let tryParse (s: string) =
        let i = s.LastIndexOf ':'
        if i <= 0 || i = s.Length - 1 then None else Some(s.Substring(0, i), s.Substring(i + 1))

/// The top-level window an element lives in.
type TopLevel =
    { exe: string
      className: string option
      title: string option }

/// One step below the top-level window down to the element (UIA control view). The top-level window itself is not a
/// step (it is `ElementDescriptor.topLevel`). `ElementPath.render` turns a step list into the `subject.path` string.
type PathStep =
    { controlType: string
      automationId: string option
      name: string option
      className: string option
      /// 1-based index among siblings with the same controlType (1 = first), only when needed to disambiguate.
      /// Same base as the `[n]` predicate of the string form.
      index: int option }

/// How to find the element again. Fields are ordered by matching strength: automationId, then name + controlType,
/// then className, then path (steps below `topLevel`; rendered as `subject.path` by `ElementPath.render`). Any field may be absent (legacy apps often lack automationId and name).
type ElementDescriptor =
    { automationId: string option
      name: string option
      controlType: string option
      className: string option
      frameworkId: string option
      path: PathStep list option
      topLevel: TopLevel }

type ElementEntry =
    { ref: string
      durableRef: DurableRef
      descriptor: ElementDescriptor
      firstSeq: int64
      lastSeq: int64
      /// Other refs of the same element: a web element seen both through UI Automation (Chromium's accessibility tree)
      /// and through the browser probe (DOM) is one element; the canonical entry (the DOM one) lists the other refs.
      /// Events use the canonical ref from the moment the match is known (earlier events may carry an alias).
      aliases: string list option }

/// `elements.json` next to `events.jsonl`.
type ElementTable =
    { schemaVersion: string
      recordingId: string
      elements: ElementEntry list }

module ElementTable =
    let empty recordingId =
        { schemaVersion = SchemaVersion.Current
          recordingId = recordingId
          elements = [] }

    let tryFind (localRef: string) (table: ElementTable) =
        table.elements |> List.tryFind (fun e -> e.ref = localRef)

    /// The entry of a ref, also when the ref is an alias of another entry (then the canonical entry is returned).
    let tryFindCanonical (localRef: string) (table: ElementTable) =
        match tryFind localRef table with
        | Some e -> Some e
        | None ->
            table.elements
            |> List.tryFind (fun e -> e.aliases |> Option.exists (List.contains localRef))

    /// Events with element refs as the table names them: a ref that is only an alias of another entry is replaced by
    /// the canonical ref (`tryFindCanonical`), so one element reads as one ref (exports, context packs).
    let canonicalize (table: ElementTable option) (events: Event list) =
        match table with
        | Some t when t.elements |> List.exists (fun x -> x.aliases.IsSome) ->
            let canonical (r: string) =
                match tryFind r t with
                | Some _ -> r
                | None -> tryFindCanonical r t |> Option.map (fun x -> x.ref) |> Option.defaultValue r
            events
            |> List.map (fun e ->
                match e.subject.ref with
                | Some r when r.StartsWith "e" && canonical r <> r -> { e with subject = { e.subject with ref = Some(canonical r) } }
                | _ -> e)
        | _ -> events
