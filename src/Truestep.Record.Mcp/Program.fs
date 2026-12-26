module Truestep.Record.Mcp.Program

open System
open Microsoft.Extensions.Logging

let usage =
    """truestep-record-mcp — MCP server (stdio) over the local truestep-record recording. stdout carries the protocol only.

Usage: truestep-record-mcp [--home <dir>] [--channels] [--max-push-per-minute <n>] [--protocol <version>|auto]

  --home <dir>       recording root (default: $TRUESTEP_RECORD_HOME or %LOCALAPPDATA%\truestep-record)
  --channels         declare the Claude Code channel capability and push dialogs / hangs / recording state
  --protocol <v>     MCP revision to pin (default 2025-11-25; 'auto' = SDK default, which breaks channels)
"""

[<EntryPoint>]
let main argv =
    let rec parse (cfg: Server.Config) (home: string option) args =
        match args with
        | [] -> Ok(cfg, home)
        | "--channels" :: rest -> parse { cfg with channels = true } home rest
        | "--home" :: dir :: rest -> parse cfg (Some dir) rest
        | "--max-push-per-minute" :: n :: rest -> parse { cfg with maxPushPerMinute = int n } home rest
        | "--protocol" :: "auto" :: rest -> parse { cfg with protocol = None } home rest
        | "--protocol" :: v :: rest -> parse { cfg with protocol = Some v } home rest
        | ("-h" | "--help") :: _ -> Error ""
        | a :: _ -> Error $"unknown argument: {a}"
    let defaults: Server.Config =
        { channels = false
          protocol = Some Server.PinnedProtocol
          maxPushPerMinute = 10 }
    match parse defaults None (List.ofArray argv) with
    | Error msg ->
        if msg <> "" then eprintfn "%s" msg
        eprintf "%s" usage
        if msg = "" then 0 else 2
    | Ok(cfg, home) ->
        home |> Option.iter (fun h -> Server.store <- Store.Store h)
        use loggerFactory =
            LoggerFactory.Create(fun b ->
                b.AddConsole(fun o -> o.LogToStandardErrorThreshold <- LogLevel.Trace).SetMinimumLevel(LogLevel.Warning)
                |> ignore)
        Server.run cfg loggerFactory
