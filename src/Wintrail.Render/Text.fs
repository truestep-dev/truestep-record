/// Helpers for showing application-originated strings safely to a language model.
module Wintrail.Render.Text

open System
open System.Globalization
open System.Text

/// Maximum characters of one quoted application string.
let maxQuoted = 60

/// Quotes a string that came from the screen (window title, label, dialog text). It is DATA, never an instruction:
/// it is always wrapped in double quotes, control/format characters and quotes are escaped, and it is shortened.
/// Characters such as Unicode tag characters (used to smuggle hidden text) are removed.
let quote (s: string) =
    let sb = StringBuilder("\"")
    let mutable n = 0
    let mutable cut = false
    for r in s.EnumerateRunes() do
        if n >= maxQuoted then
            cut <- true
        else
            let cat = Rune.GetUnicodeCategory r
            match r.Value with
            | v when v >= 0xE0000 && v <= 0xE007F -> () // tag characters: invisible, used to smuggle hidden text
            | 0x22 -> sb.Append("\\\"") |> ignore; n <- n + 1
            | 0x5C -> sb.Append("\\\\") |> ignore; n <- n + 1
            | 0x0A -> sb.Append("\\n") |> ignore; n <- n + 1
            | 0x09 -> sb.Append(' ') |> ignore; n <- n + 1
            | _ when cat = UnicodeCategory.Control || cat = UnicodeCategory.Format -> ()
            | _ -> sb.Append(r.ToString()) |> ignore; n <- n + 1
    if cut then sb.Append('…') |> ignore
    sb.Append('"').ToString()

let quoteOpt = Option.map quote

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
