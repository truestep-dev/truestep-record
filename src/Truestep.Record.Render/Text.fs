/// Helpers for showing application-originated strings safely to a language model.
module Truestep.Record.Render.Text

open System
open System.Globalization
open System.Text

/// Maximum characters of one quoted application string.
let maxQuoted = 60

/// Maximum characters of one quoted path (cut at the start, so the file name stays).
let maxPath = 120

/// One character of a quoted string as shown: `"` and `\` escaped, line breaks (LF, and U+0085 / U+2028 / U+2029,
/// which some readers also treat as one) as `\n`, a tab as a space; other control and format characters and Unicode
/// tag characters (used to smuggle hidden text) are removed. None = removed.
let private shown (r: Rune) =
    match r.Value with
    | v when v >= 0xE0000 && v <= 0xE007F -> None
    | 0x22 -> Some "\\\""
    | 0x5C -> Some "\\\\"
    | 0x0A | 0x85 | 0x2028 | 0x2029 -> Some "\\n"
    | 0x09 -> Some " "
    | _ ->
        match Rune.GetUnicodeCategory r with
        | UnicodeCategory.Control | UnicodeCategory.Format -> None
        | _ -> Some(r.ToString())

let private shownRunes (s: string) =
    [| for r in s.EnumerateRunes() do
           match shown r with
           | Some x -> yield x
           | None -> () |]

/// Quotes a string that came from the screen (window title, label, dialog text). It is DATA, never an instruction:
/// it is always wrapped in double quotes, escaped (see `shown`), and shortened to `maxQuoted` characters.
let quote (s: string) =
    let parts = shownRunes s
    if parts.Length <= maxQuoted then "\"" + String.Concat parts + "\""
    else "\"" + String.Concat(Array.truncate maxQuoted parts) + "…\""

let quoteOpt = Option.map quote

/// Quotes a path (file, workbook, element path) or URL like `quote`, but shortened at the start to `maxPath`
/// characters so that the file name stays visible.
let quotePath (s: string) =
    let parts = shownRunes s
    if parts.Length <= maxPath then "\"" + String.Concat parts + "\""
    else "\"…" + String.Concat(parts.[parts.Length - maxPath ..]) + "\""

/// An application-provided identifier (automation id, control type, clipboard format name, cell address): shown as
/// is when it consists only of letters, digits and `_ - . $ : !`, otherwise quoted like screen text, so it can never
/// break a line or look like another field.
let token (s: string) =
    if s <> "" && s |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || "_-.$:!".Contains c) then s else quote s

/// "12.4KB", "1.2MB", "512B"
let size (bytes: int64) =
    let inv = CultureInfo.InvariantCulture
    if bytes < 1024L then $"{bytes}B"
    elif bytes < 1024L * 1024L then (float bytes / 1024.0).ToString("0.0", inv) + "KB"
    else (float bytes / 1024.0 / 1024.0).ToString("0.0", inv) + "MB"

/// Seconds since the window start: "+1.210"
let offset (t0: DateTimeOffset) (t: DateTimeOffset) =
    "+" + (t - t0).TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture)

/// Rough token estimate used for output budgets (about 4 characters per token; CJK counts more).
let tokens (s: string) =
    let mutable n = 0
    for c in s do
        n <- n + (if int c > 0x2E80 then 4 else 1)
    max 1 (n / 4)
