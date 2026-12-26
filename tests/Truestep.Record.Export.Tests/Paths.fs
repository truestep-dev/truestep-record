module Truestep.Record.Export.Tests.Paths

open System.IO

/// Repository root (the directory holding global.json), found by walking up from the test binary.
let repoRoot =
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "repository root (global.json) not found"
        elif File.Exists(Path.Combine(d.FullName, "global.json")) then d.FullName
        else up d.Parent
    up (DirectoryInfo(System.AppContext.BaseDirectory))

let file (relative: string) = Path.Combine(repoRoot, relative)

let testFile (relative: string) =
    Path.Combine(repoRoot, "tests", "Truestep.Record.Export.Tests", relative)
