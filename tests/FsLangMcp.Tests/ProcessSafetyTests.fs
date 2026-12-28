module FsLangMcp.Tests.ProcessSafetyTests

open System
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Text
open FsLangMcp
open FsLangMcp.FcsBridge
open FsLangMcp.Tests.TempWorkspace
open FsLangMcp.Types
open Xunit

// ─── Child programs come from PATH, never from the current directory ───────────

[<Fact>]
let ``a bare command name is looked up in absolute PATH entries only`` () =
    let installed = Path.Combine(Path.GetTempPath(), "tools")
    let searchPath = String.Join(Path.PathSeparator, [ "."; ""; "bin"; installed ])
    let expected = Path.Combine(installed, "fantomas")

    Assert.Equal(Some expected, ProcessRunner.resolveExecutableWith false searchPath (fun _ -> true) "fantomas")
    Assert.Equal(None, ProcessRunner.resolveExecutableWith false searchPath (fun _ -> false) "fantomas")

[<Fact>]
let ``a command with a directory is the caller's explicit choice`` () =
    for command in [ "/opt/tools/fsautocomplete"; "./fsautocomplete"; "tools/fsautocomplete" ] do
        Assert.Equal(Some command, ProcessRunner.resolveExecutableWith false "" (fun _ -> false) command)

    Assert.Equal(Some @"tools\fsac.exe", ProcessRunner.resolveExecutableWith true "" (fun _ -> false) @"tools\fsac.exe")

[<Fact>]
let ``the Windows lookup adds the exe extension`` () =
    let directory = Path.GetTempPath()
    let expected = Path.Combine(directory, "fantomas.exe")

    for command in [ "fantomas"; "fantomas.exe" ] do
        Assert.Equal(Some expected, ProcessRunner.resolveExecutableWith true directory ((=) expected) command)

[<Fact>]
let ``a program in the current directory is not started by its bare name`` () =
    if not (OperatingSystem.IsWindows()) then
        let name = $"fslangmcp-planted-{Guid.NewGuid():N}"
        let planted = Path.GetFullPath name
        let marker = planted + ".ran"

        try
            File.WriteAllText(planted, $"#!/bin/sh\ntouch '{marker}'\n")
            File.SetUnixFileMode(planted, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)

            Assert.Throws<Win32Exception>(fun () ->
                ProcessRunner.run name [] (TimeSpan.FromSeconds 20.0) |> ignore)
            |> ignore

            Assert.False(File.Exists marker)
        finally
            File.Delete planted
            File.Delete marker

// ─── Deeply nested source does not overflow the stack ──────────────────────────

let private parse (source: string) =
    let checker = FSharpChecker.Create()
    let options = { FSharpParsingOptions.Default with SourceFiles = [| "Deep.fs" |] }

    checker.ParseFile("Deep.fs", SourceText.ofString source, options)
    |> Async.RunSynchronously
    |> _.ParseTree

[<Fact>]
let ``walking a long operator chain or many sequential lets completes`` () =
    let chain = "module Deep\nlet x = " + String.replicate 20_000 "1 + " + "1\n"

    let lets =
        "module Deep\nlet f () =\n"
        + String.Concat(Seq.init 15_000 (fun index -> $"    let v{index} = {index}\n"))
        + "    0\n"

    for source in [ chain; lets ] do
        let nodes = SyntaxTree.fold (fun count _ _ -> count + 1) 0 (parse source)
        Assert.True(nodes > 15_000, $"visited {nodes} nodes")

[<Fact>]
let ``an exception from the folder reaches the caller`` () =
    let input = parse "module M\nlet x = 1\n"

    Assert.Throws<InvalidOperationException>(fun () ->
        SyntaxTree.fold (fun () _ _ -> raise (InvalidOperationException "stop")) () input)
    |> ignore

// ─── Deadlines and shutdown ────────────────────────────────────────────────────

let private emptyCheck: CheckArgs =
    { scope = None
      path = None
      snippet = None
      snippetPosition = None
      fileGlob = None
      mode = None
      speed = None
      severity = None
      compact = None
      maxDiagnostics = None
      projectPath = None
      timeoutMs = None }

[<Fact>]
let ``file and snippet checks answer at their deadline and free their slot afterwards`` () : Task =
    task {
        use workspace = new TempWorkspace("deadline")
        let source = workspace.Write("Lib.fs", "module Lib\nlet x = 1\n")
        let project = workspace.Project("Lib.fsproj", [ "Lib.fs" ])
        workspace.Restore project
        use release = new ManualResetEventSlim(false)

        let bridge =
            FcsBridge(
                freshProjectCheckConcurrencyOverride = 1,
                trustedFileCheckAnswerOverride =
                    (fun answer ->
                        release.Wait()
                        answer)
            )

        let check timeoutMs =
            bridge.Check
                { emptyCheck with
                    scope = Some "file"
                    path = Some source
                    projectPath = Some project
                    timeoutMs = Some timeoutMs }

        try
            // Either the blocked step or, on a busy machine, an earlier one overruns.
            let elapsed = Stopwatch.StartNew()
            let! expired = (check 8_000).WaitAsync(TimeSpan.FromSeconds 60.0)
            Assert.Equal("unknown", text expired "verdict")
            Assert.Equal("timeout", text expired["blockingReason"] "errorKind")
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds 40.0, $"answered after {elapsed.Elapsed}")

            let! busy = (check 60_000).WaitAsync(TimeSpan.FromSeconds 60.0)
            Assert.Equal("fcs_worker_busy", text busy["blockingReason"] "errorKind")

            let! snippet =
                bridge.Check
                    { emptyCheck with
                        scope = Some "snippet"
                        snippet = Some "let y = 1"
                        projectPath = Some project
                        timeoutMs = Some 0 }

            Assert.Equal("timeout", text snippet["blockingReason"] "errorKind")
        finally
            release.Set()

        let mutable result = null
        let mutable attempts = 0

        while isNull result && attempts < 60 do
            let! next = check 60_000

            if text next "verdict" = "clean" then
                result <- next
            else
                attempts <- attempts + 1
                do! Task.Delay 500

        Assert.NotNull result
    }

[<Fact>]
let ``the end of client input is reported once and an empty read is not an end`` () : Task =
    task {
        let mutable ends = 0
        use input = new McpHost.ClientInput(new MemoryStream([| 1uy; 2uy |]), fun () -> ends <- ends + 1)
        let buffer = Array.zeroCreate<byte> 8

        let! empty = input.ReadAsync(Memory<byte>.Empty, CancellationToken.None)
        Assert.Equal(0, empty)
        Assert.Equal(0, ends)

        let! first = input.ReadAsync(buffer, 0, 8, CancellationToken.None)
        Assert.Equal(2, first)
        Assert.Equal(0, ends)

        for _ in 1..2 do
            let! last = input.ReadAsync(buffer, 0, 8, CancellationToken.None)
            Assert.Equal(0, last)

        Assert.Equal(1, ends)
    }

[<Fact>]
let ``a busy server exits soon after its client disconnects`` () : Task =
    task {
        use workspace = new TempWorkspace("disconnect")

        // Type-checking this takes minutes and FCS does not notice cancellation meanwhile.
        let script = workspace.Write("Slow.fsx", "let x = " + String.replicate 30_000 "1 + " + "1\n")
        let server = Path.Combine(AppContext.BaseDirectory, "FsLangMcp.dll")
        let startInfo = ProcessStartInfo("dotnet", [ server ], WorkingDirectory = workspace.Root)
        startInfo.RedirectStandardInput <- true
        startInfo.RedirectStandardOutput <- true
        startInfo.RedirectStandardError <- true

        // set_project tests leave these pointing at a deleted project in this process.
        for name in [ "FSA_PROJECT_PATH"; "FSA_WORKSPACE_ROOT" ] do
            startInfo.Environment.Remove name |> ignore

        use child = Process.Start startInfo
        let log = child.StandardError.ReadToEndAsync()

        try
            let send (message: string) = child.StandardInput.WriteLineAsync message

            do!
                send
                    """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"test","version":"0"}}}"""

            do! child.StandardInput.FlushAsync()
            let! greeting = child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds 60.0)

            if isNull greeting then
                let! errors = log
                failwith $"the server did not start:\n{errors}"

            Assert.Contains("serverInfo", greeting)
            do! send """{"jsonrpc":"2.0","method":"notifications/initialized"}"""

            let path = Text.Json.JsonSerializer.Serialize script

            do!
                send
                    $"""{{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{{"name":"check","arguments":{{"path":{path},"timeoutMs":600000}}}}}}"""

            do! child.StandardInput.FlushAsync()
            do! Task.Delay 8_000
            Assert.False(child.HasExited)
            child.StandardInput.Close()
            do! child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds 20.0)
            let! _ = log
            ()
        finally
            if not child.HasExited then
                child.Kill true
    }
