/// `subject.path` of Element subjects: the string rendering of an element descriptor's `PathStep` list, FlaUI-XPath
/// style, from the top-level window (not itself a step) down to the element, e.g.
/// "/Window[@AutomationId='child']/Edit[@Name='Customer']/Pane[2]".
namespace Truestep.Record.Schema

open System
open System.Text

[<RequireQualifiedAccess>]
module ElementPath =
    /// Escapes a value for a '...' literal: a single quote is doubled ("Customer's" -> "Customer''s").
    let escape (value: string) = value.Replace("'", "''")

    let private present (s: string option) =
        match s with
        | Some v when v <> "" -> Some v
        | _ -> None

    /// One step: the UIA ControlType name plus one predicate, by preference `[@AutomationId='…']`, else `[@Name='…']`,
    /// else the 1-based index among siblings of the same ControlType (`[2]`), else none. Empty strings count as absent
    /// (UIA reports a missing AutomationId / Name as ""). `className` is not part of the string form.
    let renderStep (s: PathStep) =
        if String.IsNullOrEmpty s.controlType then
            invalidArg (nameof s) "a path step needs a ControlType name"
        match present s.automationId, present s.name, s.index with
        | Some id, _, _ -> $"{s.controlType}[@AutomationId='{escape id}']"
        | None, Some n, _ -> $"{s.controlType}[@Name='{escape n}']"
        | None, None, Some i when i >= 1 -> $"{s.controlType}[{i}]"
        | None, None, Some i -> invalidArg (nameof s) $"PathStep.index is 1-based, got {i}"
        | None, None, None -> s.controlType

    /// Renders the steps below the top-level window, outermost first. No steps = the window itself ("").
    let render (steps: PathStep list) =
        steps |> List.map (fun s -> "/" + renderStep s) |> String.concat ""

    /// A step with only the given fields (convenience for building paths in code and tests).
    let step controlType automationId name index =
        { controlType = controlType
          automationId = automationId
          name = name
          className = None
          index = index }

    /// Parses a path produced by `render`. Each step yields exactly the one predicate it carries (className = None),
    /// so `render (parse s) = s` for every well-formed `s`. None if malformed.
    let tryParse (path: string) : PathStep list option =
        let n = path.Length
        let rec steps i acc =
            if i = n then
                Some(List.rev acc)
            elif path.[i] <> '/' then
                None
            else
                let start = i + 1
                let mutable j = start
                while j < n && Char.IsLetterOrDigit path.[j] do
                    j <- j + 1
                if j = start then
                    None
                else
                    let ct = path.Substring(start, j - start)
                    if j = n || path.[j] = '/' then
                        steps j (step ct None None None :: acc)
                    elif path.[j] <> '[' then
                        None
                    else
                        predicate ct (j + 1) acc
        and predicate ct i acc =
            let literal (prefix: string) make =
                // '…' with '' as an escaped quote, then ']'
                let mutable k = i + prefix.Length
                let sb = StringBuilder()
                let mutable closed = false
                let mutable bad = false
                while not closed && not bad do
                    if k >= n then bad <- true
                    elif path.[k] = '\'' && k + 1 < n && path.[k + 1] = '\'' then
                        sb.Append '\'' |> ignore
                        k <- k + 2
                    elif path.[k] = '\'' then
                        closed <- true
                        k <- k + 1
                    else
                        sb.Append path.[k] |> ignore
                        k <- k + 1
                if bad || k >= n || path.[k] <> ']' then None
                else steps (k + 1) (make (sb.ToString()) :: acc)
            let rest = path.Substring i
            if rest.StartsWith "@AutomationId='" then
                literal "@AutomationId='" (fun v -> step ct (Some v) None None)
            elif rest.StartsWith "@Name='" then
                literal "@Name='" (fun v -> step ct None (Some v) None)
            else
                let close = path.IndexOf(']', i)
                match close with
                | -1 -> None
                | c ->
                    match Int32.TryParse(path.AsSpan(i, c - i), Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture) with
                    | true, idx when idx >= 1 -> steps (c + 1) (step ct None None (Some idx) :: acc)
                    | _ -> None
        if path = "" then Some [] else steps 0 []
