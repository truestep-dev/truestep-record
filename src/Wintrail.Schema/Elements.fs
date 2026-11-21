/// Durable element references: the element table that turns recording-local refs (`e12`) into descriptors that can
/// be matched again later (by a reader, a test, or a tool that generates automation from a recording).
namespace Wintrail.Schema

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

/// One step from the top-level window down to the element (UIA control view).
type PathStep =
    { controlType: string
      automationId: string option
      name: string option
      className: string option
      /// 0-based index among siblings with the same controlType (only when needed to disambiguate).
      index: int option }

/// How to find the element again. Fields are ordered by matching strength: automationId, then name + controlType,
/// then className, then path. Any field may be absent (legacy apps often lack automationId and name).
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
      lastSeq: int64 }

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
