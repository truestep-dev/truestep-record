/// Wire-level tests: run the real server over stdio and speak JSON-RPC to it.
module Truestep.Record.Mcp.Tests.ProtocolTests

open System
open System.Diagnostics
open System.IO
open System.Text.Json.Nodes
open Xunit
open Truestep.Record.Mcp.Tests.Fixture

type private Session(args: string) =
    let dll = Path.Combine(AppContext.BaseDirectory, "truestep-record-mcp.dll")
    let psi =
        ProcessStartInfo(
            "dotnet",
            $"\"{dll}\" {args}",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        )
    let p = Process.Start psi
    do p.ErrorDataReceived.Add(fun _ -> ())
    do p.BeginErrorReadLine()
    let mutable id = 0

    member _.Send(method: string, prms: JsonObject) =
        id <- id + 1
        let msg = JsonObject()
        msg["jsonrpc"] <- JsonValue.Create "2.0"
        msg["id"] <- JsonValue.Create id
        msg["method"] <- JsonValue.Create method
        msg["params"] <- prms
        p.StandardInput.WriteLine(msg.ToJsonString())
        p.StandardInput.Flush()
        let rec read () =
            // bounded: a stuck server fails the test with a message instead of hanging the run
            let pending = p.StandardOutput.ReadLineAsync()
            if not (pending.Wait(TimeSpan.FromSeconds 120.)) then failwith $"no answer to {method} within 120 s"
            let line = pending.Result
            if isNull line then failwith "server closed stdout"
            let node = JsonNode.Parse line
            // skip notifications; every stdout line must be JSON-RPC
            if isNull node["id"] then read () else node
        read ()

    member _.Notify(method: string) =
        p.StandardInput.WriteLine($"{{\"jsonrpc\":\"2.0\",\"method\":\"{method}\"}}")
        p.StandardInput.Flush()

    member this.Initialize(version: string) =
        let prms =
            JsonNode.Parse($"""{{"protocolVersion":"{version}","capabilities":{{}},"clientInfo":{{"name":"test","version":"0"}}}}""").AsObject()
        let r = this.Send("initialize", prms)
        this.Notify "notifications/initialized"
        r

    interface IDisposable with
        member _.Dispose() =
            try
                p.StandardInput.Close()
                if not (p.WaitForExit 5000) then p.Kill true
            with _ -> ()
            p.Dispose()

[<Fact>]
let ``protocol is pinned to 2025-11-25 even when the client asks for 2026-07-28`` () =
    use home = new TempHome()
    use s = new Session($"--home \"{home.Root}\"")
    let r = s.Initialize "2026-07-28"
    Assert.Equal("2025-11-25", r["result"].["protocolVersion"].GetValue<string>())
    Assert.Null(r["result"].["capabilities"].["experimental"])

[<Fact>]
let ``channels capability is declared only with --channels`` () =
    use home = new TempHome()
    use s = new Session($"--home \"{home.Root}\" --channels")
    let r = s.Initialize "2025-11-25"
    Assert.NotNull(r["result"].["capabilities"].["experimental"].["claude/channel"])

[<Fact>]
let ``tools are listed and events can be called`` () =
    use home = new TempHome()
    use s = new Session($"--home \"{home.Root}\"")
    s.Initialize "2025-11-25" |> ignore
    let tools =
        s.Send("tools/list", JsonObject()).["result"].["tools"].AsArray()
        |> Seq.map (fun t -> t["name"].GetValue<string>())
        |> Set.ofSeq
    Assert.Equal<Set<string>>(set [ "recordings"; "events"; "snapshot"; "digest"; "wait_for"; "context"; "lineage"; "quality" ], tools)
    let call = JsonNode.Parse("""{"name":"events","arguments":{"since":25,"kinds":"saved"}}""").AsObject()
    let r = s.Send("tools/call", call)
    let text = r["result"].["content"].[0].["text"].GetValue<string>()
    Assert.Contains("#29", text)
    Assert.Contains("saved", text)
