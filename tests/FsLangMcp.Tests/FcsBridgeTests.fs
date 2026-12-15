module FsLangMcp.Tests.FcsBridgeTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Text
open System.Text.Encodings.Web
open System.Text.Json
open System.Text.Json.Nodes
open Xunit
open FsLangMcp.Types
open FsLangMcp.Tools
open FsLangMcp.FcsBridge
open FsLangMcp.Program

// ─── ToolError serialization tests ────────────────────────────────────────────
// These tests call the real toolErrorToJson from Tools.fs so that regressions
// in the serialization logic are caught directly.

[<Fact>]
let ``ToolError InvalidArgs serializes with correct errorKind and message`` () =
    let json = toolErrorToJson (InvalidArgs "bad argument")
    Assert.Contains("\"errorKind\":\"InvalidArgs\"", json)
    Assert.Contains("bad argument", json)

[<Fact>]
let ``ToolError NotReady serializes with correct errorKind`` () =
    let json = toolErrorToJson (NotReady "not loaded")
    Assert.Contains("\"errorKind\":\"NotReady\"", json)
    Assert.Contains("not loaded", json)

[<Fact>]
let ``ToolError InfraFailure serializes with correct errorKind`` () =
    let ex = Exception("oops")
    let json = toolErrorToJson (InfraFailure ex)
    Assert.Contains("\"errorKind\":\"InfraFailure\"", json)
    Assert.Contains("oops", json)

[<Fact>]
let ``ToolError FcsAborted serializes with correct errorKind`` () =
    let json = toolErrorToJson (FcsAborted "cancelled")
    Assert.Contains("\"errorKind\":\"FcsAborted\"", json)
    Assert.Contains("cancelled", json)

[<Fact>]
let ``ToolError FileNotFound serializes with correct errorKind`` () =
    let json = toolErrorToJson (FileNotFound "/some/path")
    Assert.Contains("\"errorKind\":\"FileNotFound\"", json)
    Assert.Contains("/some/path", json)

[<Fact>]
let ``ToolError message with quotes is properly escaped`` () =
    let json = toolErrorToJson (InvalidArgs "message with \"quotes\"")
    Assert.Contains("\"errorKind\":\"InvalidArgs\"", json)
    // System.Text.Json with UnsafeRelaxedJsonEscaping escapes inner quotes as \" (not \u0022)
    Assert.Contains("\\\"quotes\\\"", json)

[<Fact>]
let ``renderToken preserves F# type signature characters without unicode escaping`` () =
    // Regression for STJ default encoder mangling 'a -> 'b to \u0027a -\u003E \u0027b
    let renderOpts =
        JsonSerializerOptions(Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true)

    let node = JsonObject()
    node["typeString"] <- JsonValue.Create("'a -> 'b when 'a : comparison")
    let rendered = JsonSerializer.Serialize(node, renderOpts)
    Assert.Contains("'a -> 'b", rendered)
    Assert.DoesNotContain("\\u0027", rendered)
    Assert.DoesNotContain("\\u003E", rendered)

// Helpers

let private checker =
    FSharpChecker.Create(
        keepAssemblyContents = true,
        keepAllBackgroundResolutions = true,
        keepAllBackgroundSymbolUses = true
    )

let private asTask workflow =
    Async.StartAsTask(workflow, cancellationToken = CancellationToken.None)

/// Write a temp .fs file, return its path
let private writeTempFs (content: string) =
    let path = Path.Combine(Path.GetTempPath(), $"fslangmcp_test_%O{Guid.NewGuid()}.fs")
    File.WriteAllText(path, content)
    path

let private findRepoRoot () =
    let rec loop (dir: DirectoryInfo) =
        if isNull dir then
            failwith "Could not locate FsLangMcp repo root."
        elif File.Exists(Path.Combine(dir.FullName, "FsLangMcp.fsproj")) then
            dir.FullName
        else
            loop dir.Parent

    loop (DirectoryInfo(AppContext.BaseDirectory))

let private jsonArrayLength (node: JsonNode) = (node :?> JsonArray).Count

let private awaitObservedCount description expected (readCount: unit -> int) =
    task {
        let elapsed = System.Diagnostics.Stopwatch.StartNew()

        while readCount () <> expected && elapsed.Elapsed < TimeSpan.FromSeconds(5.0) do
            do! Task.Delay(10)

        Assert.True(
            readCount () = expected,
            $"Timed out waiting for {description}: expected {expected}, observed {readCount ()}."
        )
    }

let private writeSimpleProject (root: string) (projectName: string) (symbolName: string) =
    let dir = Path.Combine(root, projectName)
    Directory.CreateDirectory(dir) |> ignore

    let sourcePath = Path.Combine(dir, "Library.fs")
    File.WriteAllText(sourcePath, $"module %s{projectName}.Library\n\nlet %s{symbolName} = 42\n")

    let projectPath = Path.Combine(dir, $"%s{projectName}.fsproj")

    File.WriteAllText(
        projectPath,
        String.concat
            Environment.NewLine
            [ "<Project Sdk=\"Microsoft.NET.Sdk\">"
              "  <PropertyGroup>"
              "    <TargetFramework>net10.0</TargetFramework>"
              "  </PropertyGroup>"
              "  <ItemGroup>"
              "    <Compile Include=\"Library.fs\" />"
              "  </ItemGroup>"
              "</Project>" ]
    )

    sourcePath, projectPath

let private writeProjectWithSource (root: string) (projectName: string) (source: string) =
    let dir = Path.Combine(root, projectName)
    Directory.CreateDirectory(dir) |> ignore

    let sourcePath = Path.Combine(dir, "Library.fs")
    File.WriteAllText(sourcePath, source)

    let projectPath = Path.Combine(dir, $"%s{projectName}.fsproj")

    File.WriteAllText(
        projectPath,
        String.concat
            Environment.NewLine
            [ "<Project Sdk=\"Microsoft.NET.Sdk\">"
              "  <PropertyGroup>"
              "    <TargetFramework>net10.0</TargetFramework>"
              "  </PropertyGroup>"
              "  <ItemGroup>"
              "    <Compile Include=\"Library.fs\" />"
              "  </ItemGroup>"
              "</Project>" ]
    )

    sourcePath, projectPath

let private writeSolution (root: string) (fileName: string) (projectPaths: string list) =
    Directory.CreateDirectory(root) |> ignore
    let solutionPath = Path.Combine(root, fileName)

    let lines =
        projectPaths
        |> List.mapi (fun index projectPath ->
            let projectName = Path.GetFileNameWithoutExtension(projectPath)
            let relativePath = Path.GetRelativePath(root, projectPath)
            let projectGuid = $"00000000-0000-0000-0000-%012d{index + 1}"

            $"Project(\"{{F2A71F9B-5D33-465A-A702-920D77279786}}\") = \"{projectName}\", \"{relativePath}\", \"{{{projectGuid}}}\"")

    File.WriteAllLines(solutionPath, lines)
    solutionPath

let private admissionFindArgs (projectPath: string) (timeoutMs: int) : FindArgs =
    { query = "value"
      kind = Some "symbol"
      scope = Some "project"
      exact = Some true
      ``member`` = None
      field = None
      path = None
      line = None
      word = None
      occurrence = None
      character = None
      contextLines = Some 0
      includeDeclaration = None
      includeInfo = None
      includePerProject = Some true
      includeSiteTypes = None
      projectPath = Some projectPath
      maxResults = Some 10
      timeoutMs = Some timeoutMs
      cursor = None }

let private findPhaseStatus (result: JsonNode) (phaseName: string) =
    (result["coverage"]["phases"] :?> JsonArray)
    |> Seq.find (fun phase -> phase["phase"].GetValue<string>() = phaseName)
    |> fun phase -> phase["status"].GetValue<string>()

let private captureRetainedOperation
    (completion: TaskCompletionSource<Task>)
    (retainUntil: Task -> unit)
    (operation: Task)
    =
    completion.TrySetResult(operation) |> ignore
    retainUntil operation

let private awaitFullGateAvailability (gate: SemaphoreSlim) capacity : Task =
    task {
        let mutable acquired = 0

        try
            while acquired < capacity do
                do! gate.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5.0))
                acquired <- acquired + 1
        finally
            if acquired > 0 then
                gate.Release(acquired) |> ignore
    }

let private awaitExactCompletion (operation: Task) : Task =
    task {
        let observe =
            task {
                try
                    do! operation
                with _ ->
                    ()
            }

        do! observe.WaitAsync(TimeSpan.FromSeconds(5.0))
        Assert.True(operation.IsCompleted)
    }

[<Fact>]
let ``find immediate expiry with malformed project path stays typed`` () : Task =
    task {
        let malformedProjectPath = "\u0000broken.fsproj"
        let bridge = FcsBridge()
        let deadline = FindRequestDeadline(0)

        let! result =
            bridge.FindWithinDeadline(
                admissionFindArgs malformedProjectPath 0,
                deadline,
                CancellationToken.None,
                ignore,
                None
            )

        Assert.Equal("unknown", result["status"].GetValue<string>())
        Assert.Equal("find_timeout", result["errorKind"].GetValue<string>())
        Assert.Equal("timed_out", findPhaseStatus result "admission")
        Assert.Equal("not_started", findPhaseStatus result "target_discovery")
        Assert.Equal(1, result["projectsRequested"].GetValue<int>())
        Assert.Equal(1, result["projectsNotStarted"].GetValue<int>())
        let project = (result["perProject"] :?> JsonArray)[0]
        Assert.Equal(malformedProjectPath, project["fsproj"].GetValue<string>())
        Assert.Equal("not_started", project["status"].GetValue<string>())
        Assert.True(project["retryable"].GetValue<bool>())
    }

[<Theory>]
[<InlineData(false, false)>]
[<InlineData(false, true)>]
[<InlineData(true, false)>]
[<InlineData(true, true)>]
let ``find malformed paths remain invalid inputs during final continuation expiry`` (fileScope: bool, continuation: bool) : Task =
    task {
        let malformed = "\u0000broken.fsproj"
        let expired = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable measured = false
        let bridge =
            FcsBridge(findFinalResponseBeforeMeasureOverride = (fun () ->
                measured <- true
                expired.TrySetResult(()) |> ignore))

        let request =
            { admissionFindArgs malformed 20_000 with
                scope = Some(if fileScope then "file" else "project")
                projectPath = if fileScope then None else Some malformed
                path = if fileScope then Some malformed else None
                cursor =
                    if continuation then
                        let identity = String.replicate 43 "A"
                        Some(FsLangMcp.Cursor.encodeFindV2 1 identity identity)
                    else
                        None }

        let deadline = FindRequestDeadline(20_000, responseExpirySignal = expired.Task)
        let! result = bridge.FindWithinDeadline(request, deadline, CancellationToken.None, ignore, None)
        Assert.True(measured)
        Assert.Equal("invalid_args", result["status"].GetValue<string>())
        Assert.Contains("invalid path", result["message"].GetValue<string>())
        Assert.Null(result["retrySameCursor"])
        Assert.Null(result["nextCursor"])
        Assert.Equal(0L, bridge.ProjectOptionsLoadCount)
        Assert.Equal(0L, bridge.ProjectUsesStartedCount)
    }

[<Theory>]
[<InlineData("missing-context")>]
[<InlineData("page-size")>]
[<InlineData("position-line")>]
let ``find expired continuations do not override mandatory request errors`` (reason: string) : Task =
    task {
        let identity = String.replicate 43 "A"
        let initial =
            { admissionFindArgs "\u0000broken.fsproj" 0 with
                cursor = Some(FsLangMcp.Cursor.encodeFindV2 1 identity identity) }

        let request =
            match reason with
            | "missing-context" -> { initial with projectPath = None; scope = Some "workspace" }
            | "page-size" -> { initial with maxResults = Some 0 }
            | "position-line" -> { initial with kind = Some "position"; path = Some "\u0000broken.fs" }
            | _ -> failwith "Unknown mandatory-input control."

        let! result = FcsBridge().FindWithinDeadline(request, FindRequestDeadline(0), CancellationToken.None, ignore, None)
        Assert.Equal("invalid_args", result["status"].GetValue<string>())
        Assert.Null(result["retrySameCursor"])
        Assert.Null(result["nextCursor"])
    }

[<Fact>]
let ``project evaluation rejects distinct keys without queueing and admits retry after completion`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_eval_admission_{Guid.NewGuid():N}")
        let projectPath name = Path.Combine(root, $"{name}.fsproj")
        let projectA = projectPath "A"
        let projectB = projectPath "B"
        let aStarted = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let bStarted = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let releaseA = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let releaseB = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        Directory.CreateDirectory(root) |> ignore

        let controlledLoad (path: string) : Task =
            (task {
                if String.Equals(Path.GetFullPath(path), Path.GetFullPath(projectA), StringComparison.Ordinal) then
                    aStarted.TrySetResult(()) |> ignore
                    do! releaseA.Task
                    return raise (InvalidOperationException("controlled A completion"))
                elif String.Equals(Path.GetFullPath(path), Path.GetFullPath(projectB), StringComparison.Ordinal) then
                    bStarted.TrySetResult(()) |> ignore
                    do! releaseB.Task
                    return raise (InvalidOperationException("controlled B completion"))
                else
                    return raise (InvalidOperationException($"Unexpected admitted project: {path}"))
             }
             :> Task)

        let bridge = FcsBridge(projectEvaluationBeforeLoadOverride = controlledLoad)

        try
            let firstA = bridge.GetEvaluatedProjectSnapshot(projectA)
            do! aStarted.Task.WaitAsync(TimeSpan.FromSeconds(1.0))

            // Same key must join the existing Lazy rather than consume/reject a slot.
            let sharedA = bridge.GetEvaluatedProjectSnapshot(projectA)

            let rejectedPaths =
                [| yield projectB
                   for index in 1..8 -> projectPath $"Rejected{index}" |]

            let rejectedTasks = rejectedPaths |> Array.map bridge.GetEvaluatedProjectSnapshot

            let! rejected =
                Task.WhenAll(rejectedTasks).WaitAsync(TimeSpan.FromSeconds(1.0))

            for result in rejected do
                match result with
                | Error message -> Assert.Contains("project evaluation busy", message)
                | Ok _ -> Assert.Fail("A distinct project unexpectedly entered the active evaluation slot.")

            Assert.False(firstA.IsCompleted)
            Assert.False(sharedA.IsCompleted)
            Assert.Equal(1L, bridge.ProjectEvaluationStartedCount)
            Assert.Equal(int64 rejectedPaths.Length, bridge.ProjectEvaluationRejectedCount)
            Assert.Equal(1, bridge.ProjectEvaluationActiveCount)
            Assert.Equal(1, bridge.ProjectEvaluationMaxObservedConcurrency)
            Assert.Equal(1, bridge.ProjectOptionsInFlightCount)

            releaseA.TrySetResult(()) |> ignore

            let! _ =
                Task.WhenAll([| firstA; sharedA |]).WaitAsync(TimeSpan.FromSeconds(1.0))

            Assert.Equal(0, bridge.ProjectEvaluationActiveCount)
            Assert.Equal(0, bridge.ProjectOptionsInFlightCount)

            // Once A really completes and releases admission, retrying the formerly
            // rejected B key starts a new loader instead of inheriting a busy failure.
            let retryB = bridge.GetEvaluatedProjectSnapshot(projectB)
            do! bStarted.Task.WaitAsync(TimeSpan.FromSeconds(1.0))
            Assert.False(retryB.IsCompleted)
            Assert.Equal(2L, bridge.ProjectEvaluationStartedCount)
            Assert.Equal(1, bridge.ProjectEvaluationActiveCount)
            Assert.Equal(1, bridge.ProjectOptionsInFlightCount)

            releaseB.TrySetResult(()) |> ignore
            let! _ = retryB.WaitAsync(TimeSpan.FromSeconds(1.0))
            Assert.Equal(0, bridge.ProjectEvaluationActiveCount)
            Assert.Equal(0, bridge.ProjectOptionsInFlightCount)
        finally
            releaseA.TrySetResult(()) |> ignore
            releaseB.TrySetResult(()) |> ignore

            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find project-options expiry retains actual evaluation and rejects a distinct key`` () : Task =
    task {
        use outerGate = new SemaphoreSlim(2, 2)
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_options_deadline_{Guid.NewGuid():N}")
        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let firstExpiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable deadlineSignal = firstExpiry
        let mutable blockFirst = 1
        let retained = TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously)

        let beforeLoad (_: string) : Task =
            (task {
                if Interlocked.Exchange(&blockFirst, 0) = 1 then
                    entered.TrySetResult(()) |> ignore
                    do! release.Task
             }
             :> Task)

        let emptySweep (_: string) =
            Task.FromResult<FSharpSymbolUse array * FSharpDiagnostic array>([||], [||])

        let bridge =
            FcsBridge(
                projectEvaluationBeforeLoadOverride = beforeLoad,
                projectSweepWorkerOverride = emptySweep
            )

        let runFind args =
            let deadline =
                FindRequestDeadline(20_000, semanticExpirySignal = deadlineSignal.Task)

            runLimitedWithFindDeadlineRetained
                outerGate
                CancellationToken.None
                deadline
                (fun sharedDeadline retainUntil ->
                    let captureAndRetain operation =
                        captureRetainedOperation retained retainUntil operation

                    bridge.FindWithinDeadline(
                        args,
                        sharedDeadline,
                        CancellationToken.None,
                        captureAndRetain,
                        None
                    ))

        try
            let _, firstProject = writeSimpleProject root "FirstOptions" "value"
            let _, secondProject = writeSimpleProject root "SecondOptions" "value"

            let firstCaller = runFind (admissionFindArgs firstProject 20_000)
            do! entered.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            firstExpiry.TrySetResult(()) |> ignore
            let! expired = firstCaller.WaitAsync(TimeSpan.FromSeconds(5.0))

            Assert.Equal("unknown", expired["status"].GetValue<string>())
            Assert.Equal("find_timeout", expired["errorKind"].GetValue<string>())
            Assert.Equal(1, expired["projectsRequested"].GetValue<int>())
            Assert.Equal(1, expired["projectsSwept"].GetValue<int>())
            Assert.Equal(1, expired["projectsTimedOut"].GetValue<int>())
            Assert.Equal("timed_out", findPhaseStatus expired "project_sweep")
            let timedOutProject = (expired["perProject"] :?> JsonArray)[0]
            Assert.Equal("timed_out", timedOutProject["status"].GetValue<string>())
            Assert.True(timedOutProject["retryable"].GetValue<bool>())
            Assert.Equal(1, bridge.ProjectEvaluationActiveCount)
            Assert.Equal(1, bridge.ProjectOptionsInFlightCount)
            Assert.Equal(0L, bridge.ProjectOptionsLoadCount)
            Assert.Equal(0L, bridge.ProjectUsesStartedCount)
            Assert.Equal(1, outerGate.CurrentCount)

            // The second request may enter the second outer slot, but the project-options
            // admission has no queue and must reject this distinct key immediately.
            deadlineSignal <-
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let! busy =
                runFind (admissionFindArgs secondProject 20_000)
                |> _.WaitAsync(TimeSpan.FromSeconds(5.0))

            Assert.Equal("unknown", busy["status"].GetValue<string>())
            Assert.True(busy["projectsBusy"].GetValue<int>() = 1, busy.ToJsonString())
            Assert.Equal(0, busy["projectsTimedOut"].GetValue<int>())
            Assert.Equal(1L, bridge.ProjectEvaluationRejectedCount)
            Assert.Equal(1, bridge.ProjectEvaluationActiveCount)
            Assert.Equal(1, bridge.ProjectOptionsInFlightCount)
            Assert.Equal(0L, bridge.ProjectOptionsLoadCount)
            Assert.Equal(0L, bridge.ProjectUsesStartedCount)
            Assert.Equal(1, outerGate.CurrentCount)

            release.TrySetResult(()) |> ignore

            let! retainedOperation = retained.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            do! awaitExactCompletion retainedOperation
            do! awaitFullGateAvailability outerGate 2

            Assert.Equal(0, bridge.ProjectEvaluationActiveCount)
            Assert.Equal(0, bridge.ProjectOptionsInFlightCount)
            Assert.Equal(2, outerGate.CurrentCount)
        finally
            release.TrySetResult(()) |> ignore

            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find cancellation retains an admitted project-options evaluation`` () : Task =
    task {
        use outerGate = new SemaphoreSlim(1, 1)
        use cancellation = new CancellationTokenSource()
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_options_cancel_{Guid.NewGuid():N}")
        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let retained = TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously)

        let beforeLoad (_: string) : Task =
            (task {
                entered.TrySetResult(()) |> ignore
                do! release.Task
             }
             :> Task)

        let bridge = FcsBridge(projectEvaluationBeforeLoadOverride = beforeLoad)

        try
            let _, projectPath = writeSimpleProject root "CancelledOptions" "value"
            let deadline = FindRequestDeadline(20_000)

            let request =
                runLimitedWithFindDeadlineRetained
                    outerGate
                    cancellation.Token
                    deadline
                    (fun sharedDeadline retainUntil ->
                        let captureAndRetain operation =
                            captureRetainedOperation retained retainUntil operation

                        bridge.FindWithinDeadline(
                            admissionFindArgs projectPath 20_000,
                            sharedDeadline,
                            cancellation.Token,
                            captureAndRetain,
                            None
                        ))

            do! entered.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            cancellation.Cancel()
            let! _ = Assert.ThrowsAnyAsync<OperationCanceledException>(fun () -> request :> Task)

            Assert.Equal(1, bridge.ProjectEvaluationActiveCount)
            Assert.Equal(1, bridge.ProjectOptionsInFlightCount)
            Assert.Equal(0L, bridge.ProjectOptionsLoadCount)
            Assert.Equal(0L, bridge.ProjectUsesStartedCount)
            Assert.Equal(0, outerGate.CurrentCount)

            release.TrySetResult(()) |> ignore

            let! retainedOperation = retained.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            do! awaitExactCompletion retainedOperation
            do! awaitFullGateAvailability outerGate 1

            Assert.Equal(0, bridge.ProjectEvaluationActiveCount)
            Assert.Equal(0, bridge.ProjectOptionsInFlightCount)
            Assert.Equal(1, outerGate.CurrentCount)
        finally
            release.TrySetResult(()) |> ignore

            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find rejects visible mid-sweep input drift and does not cache the failed sweep`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_sweep_drift_{Guid.NewGuid():N}")
        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable starts = 0

        let sweep (_: string) : Task<FSharpSymbolUse array * FSharpDiagnostic array> =
            task {
                if Interlocked.Increment(&starts) = 1 then
                    entered.TrySetResult(()) |> ignore
                    do! release.Task

                return [||], [||]
            }

        let bridge = FcsBridge(projectSweepWorkerOverride = sweep)

        try
            let source, project = writeSimpleProject root "DriftingSweep" "value"
            let original = File.ReadAllText(source)
            let stamp = File.GetLastWriteTimeUtc(source)
            let args = admissionFindArgs project 20_000
            let firstRequest = bridge.Find(args)
            do! entered.Task.WaitAsync(TimeSpan.FromSeconds(10.0))
            File.WriteAllText(source, original.Replace("value", "other"))
            File.SetLastWriteTimeUtc(source, stamp)
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(source))
            release.TrySetResult(()) |> ignore
            let! first = firstRequest
            Assert.Equal("indeterminate", first.["resolution"].["outcome"].GetValue<string>())
            Assert.False(first.["coverage"].["complete"].GetValue<bool>())
            Assert.Equal(0, jsonArrayLength first["sites"])
            let failure = first["perProject"][0]
            Assert.Equal("project_inputs_changed", failure["errorKind"].GetValue<string>())
            Assert.True(failure["retryable"].GetValue<bool>())

            File.WriteAllText(source, original)
            File.SetLastWriteTimeUtc(source, stamp)
            let! retry = bridge.Find(args)
            Assert.True(retry.["coverage"].["complete"].GetValue<bool>())
            Assert.Equal(2, Volatile.Read(&starts))
            let! cached = bridge.Find(args)
            Assert.True(cached.["coverage"].["complete"].GetValue<bool>())
            Assert.Equal(2, Volatile.Read(&starts))
        finally
            release.TrySetResult(()) |> ignore

            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find compiles pinned source even when disk goes A to B to A during the sweep`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_sweep_aba_{Guid.NewGuid():N}")

        try
            let source, project = writeSimpleProject root "PinnedSweep" "value"
            let original = File.ReadAllText(source)
            let alternate = original.Replace("value", "other")
            let stamp = File.GetLastWriteTimeUtc(source)
            let mutable transitions = 0

            let write (text: string) =
                File.WriteAllText(source, text)
                File.SetLastWriteTimeUtc(source, stamp)

            let bridge =
                FcsBridge(projectSweepPinnedInputsLeaseOverride = fun _ ->
                    write alternate
                    Interlocked.Increment(&transitions) |> ignore
                    { new IDisposable with
                        member _.Dispose() =
                            write original
                            Interlocked.Increment(&transitions) |> ignore })

            let args = { admissionFindArgs project 20_000 with kind = Some "definition" }
            let! inFlight = bridge.Find(args)
            Assert.Equal(2, Volatile.Read(&transitions))
            Assert.Equal(original, File.ReadAllText(source))
            Assert.True(inFlight.["coverage"].["complete"].GetValue<bool>(), inFlight.ToJsonString())
            Assert.Equal(1, jsonArrayLength inFlight["sites"])

            let! absent = bridge.Find({ args with query = "other" })
            Assert.True(absent.["coverage"].["complete"].GetValue<bool>(), absent.ToJsonString())
            Assert.Equal("not_found", absent.["outcome"].GetValue<string>())
            Assert.Equal(0, jsonArrayLength absent["sites"])
            Assert.Equal(2, Volatile.Read(&transitions)) // Probe the published cache, not another compile.
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find compiles pinned CLR metadata even when disk goes A to B to A during the sweep`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_sweep_clr_aba_{Guid.NewGuid():N}")
        let projectXml items =
            $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup>{items}</ItemGroup></Project>"""

        let build (path: string) =
            task {
                let psi = System.Diagnostics.ProcessStartInfo("dotnet")
                psi.UseShellExecute <- false
                psi.RedirectStandardOutput <- true
                psi.RedirectStandardError <- true
                for arg in [ "build"; path; "-m:1"; "-nologo"; "--disable-build-servers"; "-nodeReuse:false"
                             "-p:UseSharedCompilation=false"; "-p:NuGetAudit=false" ] do
                    psi.ArgumentList.Add(arg)
                use child = System.Diagnostics.Process.Start(psi)
                let stdout = child.StandardOutput.ReadToEndAsync()
                let stderr = child.StandardError.ReadToEndAsync()
                use timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60.0))
                try
                    do! child.WaitForExitAsync(timeout.Token)
                with :? OperationCanceledException ->
                    if not child.HasExited then child.Kill(true)
                    raise (TimeoutException("Fixture build timed out."))
                let! output = stdout
                let! errors = stderr
                Assert.True(child.ExitCode = 0, output + errors)
            }

        let makeVariant (name: string) =
            task {
                let dir = Path.Combine(root, name)
                Directory.CreateDirectory(dir) |> ignore
                let project = Path.Combine(dir, "Contracts.csproj")
                File.WriteAllText(project, projectXml "")
                File.WriteAllText(Path.Combine(dir, "Widget.cs"),
                    $"namespace Contracts {{ public static class Widget {{ public static int {name} => 42; }} }}")
                do! build project
                return File.ReadAllBytes(Path.Combine(dir, "bin", "Debug", "net10.0", "Contracts.dll"))
            }

        try
            let! original = makeVariant "OldValue"
            let! alternate = makeVariant "NewValue"
            let consumer = Path.Combine(root, "Consumer")
            Directory.CreateDirectory(consumer) |> ignore
            let reference = Path.Combine(consumer, "Contracts.dll")
            File.WriteAllBytes(reference, original)
            let stamp = File.GetLastWriteTimeUtc(reference)
            let project = Path.Combine(consumer, "Consumer.fsproj")
            // Keep the alternative spelling in this real compile-and-cache
            // regression, so omitting slash options from the key cannot pass.
            let flags = System.Security.SecurityElement.Escape($"-I:\"{consumer}\" /reference:Contracts.dll")
            let xml = (projectXml """<Compile Include="Main.fs" />""").Replace("</PropertyGroup>", $"<OtherFlags>{flags}</OtherFlags></PropertyGroup>")
            File.WriteAllText(project, xml)
            File.WriteAllText(Path.Combine(consumer, "Main.fs"), "module Consumer\nlet value = Contracts.Widget.OldValue\n")
            do! build project
            let mutable transitions = 0
            let mutable leaseCalls = 0

            let write (bytes: byte array) =
                File.WriteAllBytes(reference, bytes)
                File.SetLastWriteTimeUtc(reference, stamp)
                Interlocked.Increment(&transitions) |> ignore

            let bridge =
                FcsBridge(projectSweepPinnedInputsLeaseOverride = fun _ ->
                    if Interlocked.Increment(&leaseCalls) = 1 then
                        write alternate
                        { new IDisposable with
                            member _.Dispose() = write original }
                    else
                        { new IDisposable with member _.Dispose() = () })

            let args = { admissionFindArgs project 20_000 with kind = Some "definition" }
            let! during = bridge.Find(args)
            Assert.True(during.["coverage"].["complete"].GetValue<bool>(), during.ToJsonString())
            Assert.Equal(0, during.["projectDiagnosticsTotalCount"].GetValue<int>())
            Assert.Equal(2, Volatile.Read(&transitions))
            let! again = bridge.Find(args)
            let! fresh = FcsBridge().Find(args)
            Assert.Equal(0, fresh.["projectDiagnosticsTotalCount"].GetValue<int>())
            Assert.Equal(fresh.["projectDiagnosticsTotalCount"].GetValue<int>(), again.["projectDiagnosticsTotalCount"].GetValue<int>())
            Assert.Equal(2, Volatile.Read(&transitions)) // Still the cached result.

            // A persistent rebuild at the same path/mtime must also invalidate
            // the shared FCS snapshot; an app-cache miss alone is not enough.
            write alternate
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(reference))
            let! changed = bridge.Find(args)
            let! freshChanged = FcsBridge().Find(args)
            Assert.True(changed.["coverage"].["complete"].GetValue<bool>(), changed.ToJsonString())
            Assert.Equal(1, freshChanged.["projectDiagnosticsTotalCount"].GetValue<int>())
            Assert.Equal(1, changed.["projectDiagnosticsTotalCount"].GetValue<int>())
            Assert.Contains("FS0039", changed.["projectDiagnostics"].ToJsonString())
            Assert.Equal(2, Volatile.Read(&leaseCalls))

            write original
            let! restored = bridge.Find(args)
            Assert.Equal(0, restored.["projectDiagnosticsTotalCount"].GetValue<int>())
            Assert.Equal(2, Volatile.Read(&leaseCalls)) // The original fingerprint is unchanged.
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``timed out project-use sweep retains actual-worker admission across distinct keys`` () : Task =
    task {
        use outerGate = new SemaphoreSlim(2, 2)
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_project_uses_admission_{Guid.NewGuid():N}")
        let firstStarted = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let releaseFirst = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let firstDeadline = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable deadlineSignal = firstDeadline
        let mutable workerStarts = 0
        let retained = TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously)

        let controlledSweep
            (_projectPath: string)
            : Task<FSharpSymbolUse array * FSharpDiagnostic array> =
            task {
                let ordinal = Interlocked.Increment(&workerStarts)

                if ordinal = 1 then
                    firstStarted.TrySetResult(()) |> ignore
                    do! releaseFirst.Task

                return [||], [||]
            }

        let bridge =
            FcsBridge(
                freshProjectCheckConcurrencyOverride = 1,
                projectSweepWorkerOverride = controlledSweep
            )

        let runFind args =
            let deadline =
                FindRequestDeadline(20_000, semanticExpirySignal = deadlineSignal.Task)

            runLimitedWithFindDeadlineRetained
                outerGate
                CancellationToken.None
                deadline
                (fun sharedDeadline retainUntil ->
                    let captureAndRetain operation =
                        captureRetainedOperation retained retainUntil operation

                    bridge.FindWithinDeadline(
                        args,
                        sharedDeadline,
                        CancellationToken.None,
                        captureAndRetain,
                        None
                    ))

        try
            let _, firstProject = writeSimpleProject root "FirstSweep" "value"
            let _, secondProject = writeSimpleProject root "SecondSweep" "value"

            // Pre-resolve MSBuild options so the controlled deadline exercises the
            // ProjectSweepUses boundary rather than project evaluation.
            let! firstSnapshot = bridge.GetEvaluatedProjectSnapshot(firstProject)
            let! secondSnapshot = bridge.GetEvaluatedProjectSnapshot(secondProject)
            Assert.True(Result.isOk firstSnapshot)
            Assert.True(Result.isOk secondSnapshot)

            let firstCaller = runFind (admissionFindArgs firstProject 20_000)
            do! firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            firstDeadline.TrySetResult(()) |> ignore
            let! firstResult = firstCaller.WaitAsync(TimeSpan.FromSeconds(5.0))

            Assert.Equal("unknown", firstResult["status"].GetValue<string>())
            Assert.Equal(1, Volatile.Read(&workerStarts))
            Assert.Equal(0L, bridge.ProjectUsesRejectedCount)
            Assert.Equal(1, bridge.ProjectUsesActiveCount)
            Assert.Equal(1, bridge.ProjectUsesInFlightCount)
            Assert.Equal(1, outerGate.CurrentCount)

            // A different snapshot must be rejected while the timed-out caller's real
            // FCS worker is still alive. Exact-key single-flight alone cannot prove this.
            deadlineSignal <-
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let! secondResult =
                runFind (admissionFindArgs secondProject 20_000)
                |> _.WaitAsync(TimeSpan.FromSeconds(5.0))

            Assert.Equal("unknown", secondResult["status"].GetValue<string>())
            Assert.Equal(1, secondResult["projectsBusy"].GetValue<int>())
            Assert.Equal(0, secondResult["projectsFailed"].GetValue<int>())
            Assert.Equal(0, secondResult["projectsTimedOut"].GetValue<int>())

            let coverage = secondResult["coverage"]
            Assert.False(coverage["complete"].GetValue<bool>())
            Assert.Equal(1, coverage["projectsBusy"].GetValue<int>())

            let perProject = secondResult["perProject"] :?> JsonArray
            Assert.Equal(1, perProject.Count)
            let busyProject = perProject[0]
            Assert.Equal("busy", busyProject["status"].GetValue<string>())
            Assert.Equal("fcs_worker_busy", busyProject["errorKind"].GetValue<string>())
            Assert.True(busyProject["retryable"].GetValue<bool>())
            Assert.Equal(1, Volatile.Read(&workerStarts))
            Assert.Equal(1L, bridge.ProjectUsesRejectedCount)
            Assert.Equal(1, bridge.ProjectUsesMaxObservedConcurrency)
            Assert.Equal(1, outerGate.CurrentCount)

            releaseFirst.TrySetResult(()) |> ignore

            let! retainedOperation = retained.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            do! awaitExactCompletion retainedOperation
            do! awaitFullGateAvailability outerGate 2

            Assert.Equal(0, bridge.ProjectUsesActiveCount)
            Assert.Equal(0, bridge.ProjectUsesInFlightCount)
            Assert.Equal(2, outerGate.CurrentCount)

            let! retry = runFind (admissionFindArgs secondProject 20_000)
            Assert.Equal("succeeded", retry["status"].GetValue<string>())
            Assert.Equal("complete", findPhaseStatus retry "admission")
            Assert.Equal(2, Volatile.Read(&workerStarts))
            Assert.Equal(2L, bridge.ProjectUsesStartedCount)
            Assert.Equal(2, outerGate.CurrentCount)
        finally
            releaseFirst.TrySetResult(()) |> ignore

            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find expiry during position resolution returns before the retained worker completes`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_position_deadline_{Guid.NewGuid():N}")
        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let expiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let retained = TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously)

        let beforePositionCompute () : Task =
            (task {
                entered.TrySetResult(()) |> ignore
                do! release.Task
             }
             :> Task)

        let bridge =
            FcsBridge(
                findPositionResolutionBeforeComputeOverride = beforePositionCompute,
                findDeadlineSignalOverride = (fun () -> expiry.Task)
            )

        try
            let sourcePath, projectPath = writeSimpleProject root "PositionDeadline" "value"

            let args =
                { admissionFindArgs projectPath 20_000 with
                    kind = Some "position"
                    path = Some sourcePath
                    line = Some 2
                    word = Some "value" }

            let deadline = FindRequestDeadline(20_000, semanticExpirySignal = expiry.Task)

            let captureAndRetain operation =
                captureRetainedOperation retained ignore operation

            let request =
                bridge.FindWithinDeadline(
                    args,
                    deadline,
                    CancellationToken.None,
                    captureAndRetain,
                    None
                )

            do! entered.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            expiry.TrySetResult(()) |> ignore
            let! result = request.WaitAsync(TimeSpan.FromSeconds(5.0))

            Assert.Equal("unknown", result["status"].GetValue<string>())
            Assert.Equal("find_timeout", result["errorKind"].GetValue<string>())
            Assert.Equal("timed_out", findPhaseStatus result "position_resolution")
            Assert.Equal("not_started", findPhaseStatus result "target_discovery")
            Assert.Equal(0L, bridge.FindPositionResolutionComputeCount)
            Assert.Equal(0L, bridge.ProjectOptionsLoadCount)
            Assert.Equal(0L, bridge.ProjectUsesStartedCount)
            Assert.Equal(1, bridge.FindPositionResolutionActiveCount)
            Assert.Equal(1, bridge.FindPositionResolutionInFlightCount)

            release.TrySetResult(()) |> ignore

            let! retainedOperation = retained.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            do! awaitExactCompletion retainedOperation

            Assert.Equal(0, bridge.FindPositionResolutionActiveCount)
            Assert.Equal(0, bridge.FindPositionResolutionInFlightCount)
        finally
            release.TrySetResult(()) |> ignore

            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Theory>]
[<InlineData(false, false)>]
[<InlineData(false, true)>]
[<InlineData(true, false)>]
[<InlineData(true, true)>]
let ``cold position project-options continuation follows all parent waiters``
    (keepFollower: bool, explicitProject: bool)
    : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_position_nested_{Guid.NewGuid():N}")
        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let firstExpiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let secondExpiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let retained = System.Collections.Concurrent.ConcurrentBag<Task>()
        let requests = ResizeArray<Task<JsonNode>>()

        let beforeLoad (_: string) : Task =
            task {
                entered.TrySetResult(()) |> ignore
                do! release.Task
            }

        let emptySweep (_: string) =
            Task.FromResult<FSharpSymbolUse array * FSharpDiagnostic array>([||], [||])

        let bridge =
            FcsBridge(
                projectEvaluationBeforeLoadOverride = beforeLoad,
                projectSweepWorkerOverride = emptySweep
            )

        let mutable failure = None

        try
            let sourcePath, projectPath = writeSimpleProject root "PositionNestedOptions" "value"

            let args =
                { admissionFindArgs projectPath 30_000 with
                    kind = Some "position"
                    path = Some sourcePath
                    projectPath = if explicitProject then Some projectPath else None
                    line = Some 2
                    word = Some "value" }

            let start (expiry: TaskCompletionSource<unit>) =
                let request =
                    bridge.FindWithinDeadline(
                        args,
                        FindRequestDeadline(30_000, semanticExpirySignal = expiry.Task),
                        CancellationToken.None,
                        retained.Add,
                        None
                    )

                requests.Add request
                request

            let first = start firstExpiry
            do! entered.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            let second = start secondExpiry
            do! awaitObservedCount "two position callers" 2 (fun () -> bridge.FindPositionResolutionWaiterCount)
            Assert.Equal(1, bridge.ProjectOptionsWaiterCount)
            Assert.Equal(0L, bridge.ProjectOptionsLoadCount)

            firstExpiry.TrySetResult(()) |> ignore

            if not keepFollower then
                secondExpiry.TrySetResult(()) |> ignore

            let! expired = first.WaitAsync(TimeSpan.FromSeconds(5.0))
            Assert.Equal("find_timeout", expired["errorKind"].GetValue<string>())
            Assert.Equal("timed_out", findPhaseStatus expired "position_resolution")

            if keepFollower then
                Assert.False(second.IsCompleted)
                Assert.Equal(1, bridge.FindPositionResolutionWaiterCount)
                release.TrySetResult(()) |> ignore
                let! result = second.WaitAsync(TimeSpan.FromSeconds(20.0))
                Assert.Equal("succeeded", result["status"].GetValue<string>())
                Assert.Equal("complete", findPhaseStatus result "position_resolution")
                Assert.Equal(1L, bridge.ProjectOptionsLoadCount)
            else
                let! alsoExpired = second.WaitAsync(TimeSpan.FromSeconds(5.0))
                Assert.Equal("find_timeout", alsoExpired["errorKind"].GetValue<string>())
                Assert.Equal(1, bridge.ProjectEvaluationActiveCount)
                Assert.Equal(1, bridge.FindPositionResolutionActiveCount)
        with ex ->
            failure <- Some ex

        // Public timeouts precede actual completion. Release every hook, drain both
        // public calls and each exact retained position worker, then remove its files.
        // This also runs on assertion failure; no cleanup timeout can hide live work.
        release.TrySetResult(()) |> ignore

        for request in requests do
            try
                let! _ = request
                ()
            with ex ->
                if failure.IsNone then failure <- Some ex

        for worker in retained do
            try
                do! worker
            with
            | :? TimeoutException -> ()
            | ex -> if failure.IsNone then failure <- Some ex

        Assert.Equal(0, bridge.ProjectEvaluationActiveCount)
        Assert.Equal(0, bridge.ProjectOptionsInFlightCount)
        Assert.Equal(0, bridge.FindPositionResolutionActiveCount)
        Assert.Equal(0, bridge.FindPositionResolutionInFlightCount)

        if Directory.Exists root then
            Directory.Delete(root, true)

        match failure with
        | Some ex -> return raise ex
        | None -> Assert.Equal((if keepFollower then 1L else 0L), bridge.ProjectOptionsLoadCount)
    }

[<Fact>]
let ``find expiry during sln discovery stops line materialization and releases retained admission`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_sln_deadline_{Guid.NewGuid():N}")
        use outerGate = new SemaphoreSlim(1, 1)
        use release = new ManualResetEventSlim(false)
        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let expiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let retained = TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable lineSteps = 0
        let mutable projectSteps = 0

        let beforeDiscoveryStep phase _ =
            if phase = "sln-line" then
                let current = Interlocked.Increment(&lineSteps)

                if current = 4 then
                    entered.TrySetResult(()) |> ignore
                    expiry.TrySetResult(()) |> ignore
                    release.Wait()
            elif phase = "sln-project" then
                Interlocked.Increment(&projectSteps) |> ignore

        let controlledSweep (_: string) =
            Task.FromResult<FSharpSymbolUse array * FSharpDiagnostic array>([||], [||])

        let bridge =
            FcsBridge(
                findTargetDiscoveryBeforeStepOverride = beforeDiscoveryStep,
                projectSweepWorkerOverride = controlledSweep
            )

        try
            let missingProjects =
                [ for index in 1..12 -> Path.Combine(root, $"Missing{index}.fsproj") ]

            let solutionPath = writeSolution root "Deadline.sln" missingProjects

            let args =
                { admissionFindArgs solutionPath 20_000 with
                    scope = Some "workspace" }

            let deadline = FindRequestDeadline(20_000, semanticExpirySignal = expiry.Task)

            let request =
                runLimitedWithFindDeadlineRetained
                    outerGate
                    CancellationToken.None
                    deadline
                    (fun sharedDeadline retainUntil ->
                        let captureAndRetain operation =
                            captureRetainedOperation retained retainUntil operation

                        bridge.FindWithinDeadline(
                            args,
                            sharedDeadline,
                            CancellationToken.None,
                            captureAndRetain,
                            None
                        ))

            do! entered.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            let! result = request.WaitAsync(TimeSpan.FromSeconds(5.0))

            Assert.Equal("unknown", result["status"].GetValue<string>())
            Assert.Equal("find_timeout", result["errorKind"].GetValue<string>())
            Assert.Equal("timed_out", findPhaseStatus result "target_discovery")
            Assert.Equal("not_started", findPhaseStatus result "project_sweep")
            Assert.Equal("not_started", findPhaseStatus result "fsac_fallback")
            Assert.Equal(4, Volatile.Read(&lineSteps))
            Assert.Equal(3, Volatile.Read(&projectSteps))
            Assert.Equal(0L, bridge.ProjectUsesStartedCount)
            Assert.Equal(1, bridge.FindTargetDiscoveryActiveCount)
            Assert.Equal(1, bridge.FindTargetDiscoveryInFlightCount)
            Assert.Equal(0, outerGate.CurrentCount)

            release.Set()

            let! retainedOperation = retained.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            do! awaitExactCompletion retainedOperation
            do! awaitFullGateAvailability outerGate 1

            Assert.Equal(4, Volatile.Read(&lineSteps))
            Assert.Equal(3, Volatile.Read(&projectSteps))
            Assert.Equal(0, bridge.FindTargetDiscoveryActiveCount)
            Assert.Equal(0, bridge.FindTargetDiscoveryInFlightCount)
            Assert.Equal(1, outerGate.CurrentCount)
        finally
            release.Set()

            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find expiry during nearest project discovery stops before the next directory`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_nearest_deadline_{Guid.NewGuid():N}")
        let nested = Path.Combine(root, "A", "B")
        Directory.CreateDirectory(nested) |> ignore
        let sourcePath = Path.Combine(nested, "Library.fs")
        File.WriteAllText(sourcePath, "module Nested\nlet value = 42\n")
        let expiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable directorySteps = 0
        let mutable fileSteps = 0

        let beforeDiscoveryStep phase _ =
            if phase = "nearest-project-directory" then
                let current = Interlocked.Increment(&directorySteps)

                if current = 2 then
                    expiry.TrySetResult(()) |> ignore
            elif phase = "nearest-project-file" then
                Interlocked.Increment(&fileSteps) |> ignore

        let bridge = FcsBridge(findTargetDiscoveryBeforeStepOverride = beforeDiscoveryStep)

        try
            let args =
                { admissionFindArgs "" 20_000 with
                    projectPath = None
                    path = Some sourcePath }

            let deadline = FindRequestDeadline(20_000, semanticExpirySignal = expiry.Task)

            let! result =
                bridge.FindWithinDeadline(args, deadline, CancellationToken.None, ignore, None)

            Assert.Equal("unknown", result["status"].GetValue<string>())
            Assert.Equal("find_timeout", result["errorKind"].GetValue<string>())
            Assert.Equal("timed_out", findPhaseStatus result "target_discovery")
            Assert.Equal(2, Volatile.Read(&directorySteps))
            Assert.Equal(1, Volatile.Read(&fileSteps))
            Assert.Equal(0L, bridge.ProjectOptionsLoadCount)
            Assert.Equal(0L, bridge.ProjectUsesStartedCount)
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Theory>]
[<InlineData(8)>]
[<InlineData(128)>]
let ``find expiry during missing project rows stops shaping and reports honest phases`` (missingCount: int) : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_missing_rows_{Guid.NewGuid():N}")
        let expiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable missingRowSteps = 0
        let mutable sweepStarts = 0
        let mutable snapshotStarts = 0

        let beforeDiscoveryStep phase _ =
            if phase = "missing-project-row" then
                let current = Interlocked.Increment(&missingRowSteps)

                if current = 3 then
                    expiry.TrySetResult(()) |> ignore

        let controlledSweep (_: string) =
            Interlocked.Increment(&sweepStarts) |> ignore
            Task.FromResult<FSharpSymbolUse array * FSharpDiagnostic array>([||], [||])

        let bridge =
            FcsBridge(
                findTargetDiscoveryBeforeStepOverride = beforeDiscoveryStep,
                projectSweepWorkerOverride = controlledSweep,
                findResponseConstructionBeforeStepOverride = (fun phase _ ->
                    if phase = "snapshot-start" then snapshotStarts <- snapshotStarts + 1)
            )

        try
            let _, loadableProject = writeSimpleProject root "Loadable" "value"

            let missingProjects =
                [ for index in 1..missingCount -> Path.Combine(root, $"Missing{index}.fsproj") ]

            let solutionPath =
                writeSolution root "MissingRows.sln" (loadableProject :: missingProjects)

            let args =
                { admissionFindArgs solutionPath 20_000 with
                    scope = Some "workspace" }

            let deadline = FindRequestDeadline(20_000, semanticExpirySignal = expiry.Task)

            let! result =
                bridge.FindWithinDeadline(args, deadline, CancellationToken.None, ignore, None)

            Assert.Equal("unknown", result["status"].GetValue<string>())
            Assert.Equal("find_timeout", result["errorKind"].GetValue<string>())
            Assert.Equal(3, Volatile.Read(&missingRowSteps))
            Assert.Equal(0, Volatile.Read(&sweepStarts))
            Assert.Equal(0, snapshotStarts)
            Assert.Equal(missingCount + 1, result["projectsRequested"].GetValue<int>())
            Assert.Equal(1, result["projectsSwept"].GetValue<int>())
            Assert.Equal(missingCount, result["projectsMissing"].GetValue<int>())
            Assert.Equal(1, result["projectsNotStarted"].GetValue<int>())
            Assert.Equal(2, result["perProject"].AsArray().Count)
            Assert.Equal("project", (result["resolution"]["scopeResolved"]).GetValue<string>())
            Assert.Equal("not_started", (result["resolution"]["fsacFallbackState"]).GetValue<string>())
            Assert.Equal("incomplete-target-discovery", (result["resolution"]["via"]).GetValue<string>())
            Assert.Equal("timed_out", findPhaseStatus result "target_discovery")
            Assert.Equal("not_started", findPhaseStatus result "project_sweep")
            Assert.Equal("not_started", findPhaseStatus result "fsac_fallback")
            Assert.Equal("complete", findPhaseStatus result "response_construction")
            Assert.False((result["coverage"]["complete"]).GetValue<bool>())
            Assert.False(result["resultSetComplete"].GetValue<bool>())
            Assert.Null(result["nextCursor"])
            Assert.Empty(result["sites"].AsArray())
            Assert.True(result["totalEstimateIsLowerBound"].GetValue<bool>())
            Assert.True(result["paginationRestartRequired"].GetValue<bool>())
            Assert.Equal("deadline_incomplete", result["paginationIncompleteReason"].GetValue<string>())
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find slnx discovery checks continuation between XML nodes`` () =
    let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_slnx_deadline_{Guid.NewGuid():N}")
    Directory.CreateDirectory(root) |> ignore

    try
        let solutionPath = Path.Combine(root, "Deadline.slnx")

        let projects =
            [ for index in 1..12 -> $"  <Project Path=\"Missing{index}.fsproj\" />" ]
            |> String.concat Environment.NewLine

        File.WriteAllText(solutionPath, $"<Solution>{Environment.NewLine}{projects}{Environment.NewLine}</Solution>")
        let mutable nodeSteps = 0
        let mutable canContinue = true

        let beforeStep phase _ =
            if phase = "slnx-node" then
                let current = Interlocked.Increment(&nodeSteps)

                if current = 4 then
                    canContinue <- false

        Assert.Throws<TimeoutException>(fun () ->
            FsLangMcp.ProjectFiles.SolutionParsing.discoverProjectsForFind
                solutionPath
                beforeStep
                (fun () -> canContinue)
            |> ignore)
        |> ignore

        Assert.Equal(4, Volatile.Read(&nodeSteps))
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

[<Fact>]
let ``find discovery expiry retains the worker rejects a distinct key and admits retry`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_discovery_deadline_{Guid.NewGuid():N}")
        let firstRoot = Path.Combine(root, "FirstWorkspace")
        let secondRoot = Path.Combine(root, "SecondWorkspace")
        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let firstExpiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable deadlineSignal = firstExpiry
        let mutable blockFirst = 1
        let retained = TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously)

        let beforeDiscoveryCompute phase : Task =
            (task {
                if phase = "projects" && Interlocked.Exchange(&blockFirst, 0) = 1 then
                    entered.TrySetResult(()) |> ignore
                    do! release.Task
             }
             :> Task)

        let emptySweep (_: string) =
            Task.FromResult<FSharpSymbolUse array * FSharpDiagnostic array>([||], [||])

        let bridge =
            FcsBridge(
                freshProjectCheckConcurrencyOverride = 1,
                findTargetDiscoveryBeforeComputeOverride = beforeDiscoveryCompute,
                findDeadlineSignalOverride = (fun () -> deadlineSignal.Task),
                projectSweepWorkerOverride = emptySweep
            )

        let workspaceArgs workspace =
            { admissionFindArgs workspace 20_000 with
                scope = Some "workspace" }

        let runFind args =
            let deadline =
                FindRequestDeadline(20_000, semanticExpirySignal = deadlineSignal.Task)

            bridge.FindWithinDeadline(args, deadline, CancellationToken.None, ignore, None)

        try
            let _ = writeSimpleProject firstRoot "First" "value"
            let _ = writeSimpleProject secondRoot "Second" "value"

            let firstDeadline =
                FindRequestDeadline(20_000, semanticExpirySignal = firstExpiry.Task)

            let captureAndRetain operation =
                captureRetainedOperation retained ignore operation

            let first =
                bridge.FindWithinDeadline(
                    workspaceArgs firstRoot,
                    firstDeadline,
                    CancellationToken.None,
                    captureAndRetain,
                    None
                )

            do! entered.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            firstExpiry.TrySetResult(()) |> ignore
            let! expired = first.WaitAsync(TimeSpan.FromSeconds(5.0))

            Assert.Equal("unknown", expired["status"].GetValue<string>())
            Assert.Equal("find_timeout", expired["errorKind"].GetValue<string>())
            Assert.Equal("timed_out", findPhaseStatus expired "target_discovery")
            Assert.Equal(0L, bridge.FindTargetDiscoveryComputeCount)
            Assert.Equal(0L, bridge.ProjectOptionsLoadCount)
            Assert.Equal(0L, bridge.ProjectUsesStartedCount)
            Assert.Equal(1, bridge.FindTargetDiscoveryActiveCount)
            Assert.Equal(1, bridge.FindTargetDiscoveryInFlightCount)

            deadlineSignal <-
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let! busy =
                (runFind (workspaceArgs secondRoot)).WaitAsync(TimeSpan.FromSeconds(5.0))

            Assert.Equal("unknown", busy["status"].GetValue<string>())
            Assert.Equal("fcs_worker_busy", busy["errorKind"].GetValue<string>())
            Assert.Equal("busy", findPhaseStatus busy "target_discovery")
            Assert.Equal(1L, bridge.FindTargetDiscoveryRejectedCount)
            Assert.Equal(0L, bridge.FindTargetDiscoveryComputeCount)

            release.TrySetResult(()) |> ignore

            let! retainedOperation = retained.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            do! awaitExactCompletion retainedOperation

            Assert.Equal(0, bridge.FindTargetDiscoveryActiveCount)
            Assert.Equal(0, bridge.FindTargetDiscoveryInFlightCount)

            let! retry =
                (runFind (workspaceArgs secondRoot)).WaitAsync(TimeSpan.FromSeconds(20.0))

            Assert.Equal("succeeded", retry["status"].GetValue<string>())
            Assert.Equal(1L, bridge.FindTargetDiscoveryComputeCount)
            Assert.Equal(2L, bridge.FindTargetDiscoveryStartedCount)
            Assert.Equal(1L, bridge.ProjectUsesStartedCount)
        finally
            release.TrySetResult(()) |> ignore

            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find project discovery lets a long follower outlive a short leader`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_discovery_waiters_{Guid.NewGuid():N}")
        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let shortExpiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let longExpiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable projectWorkerStarts = 0

        let beforeDiscoveryCompute phase : Task =
            (task {
                if phase = "projects" then
                    Interlocked.Increment(&projectWorkerStarts) |> ignore
                    entered.TrySetResult(()) |> ignore
                    do! release.Task
             }
             :> Task)

        let emptySweep (_: string) =
            Task.FromResult<FSharpSymbolUse array * FSharpDiagnostic array>([||], [||])

        let bridge =
            FcsBridge(
                findTargetDiscoveryBeforeComputeOverride = beforeDiscoveryCompute,
                projectSweepWorkerOverride = emptySweep
            )

        try
            let _, projectPath = writeSimpleProject root "DiscoveryFollower" "value"
            let! warmed = bridge.GetEvaluatedProjectSnapshot(projectPath)
            Assert.True(Result.isOk warmed)
            let solutionPath = writeSolution root "Follower.sln" [ projectPath ]

            let args =
                { admissionFindArgs solutionPath 20_000 with
                    scope = Some "workspace" }

            let runFind expiry =
                let deadline = FindRequestDeadline(20_000, semanticExpirySignal = expiry)
                bridge.FindWithinDeadline(args, deadline, CancellationToken.None, ignore, None)

            let shortLeader = runFind shortExpiry.Task
            do! entered.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            let longFollower = runFind longExpiry.Task

            do!
                awaitObservedCount
                    "two project-discovery waiters"
                    2
                    (fun () -> bridge.FindTargetDiscoveryWaiterCount)

            shortExpiry.TrySetResult(()) |> ignore
            let! expired = shortLeader.WaitAsync(TimeSpan.FromSeconds(5.0))

            Assert.Equal("unknown", expired["status"].GetValue<string>())
            Assert.Equal("find_timeout", expired["errorKind"].GetValue<string>())
            Assert.Equal("timed_out", findPhaseStatus expired "target_discovery")
            Assert.False(longFollower.IsCompleted)
            Assert.Equal(1, bridge.FindTargetDiscoveryWaiterCount)

            release.TrySetResult(()) |> ignore
            let! succeeded = longFollower.WaitAsync(TimeSpan.FromSeconds(20.0))

            Assert.Equal("succeeded", succeeded["status"].GetValue<string>())
            Assert.Equal(1, Volatile.Read(&projectWorkerStarts))
            Assert.Equal(1L, bridge.FindTargetDiscoveryStartedCount)
            Assert.Equal(1L, bridge.FindTargetDiscoveryComputeCount)
            Assert.Equal(0, bridge.FindTargetDiscoveryActiveCount)
            Assert.Equal(0, bridge.FindTargetDiscoveryInFlightCount)
            Assert.Equal(0, bridge.FindTargetDiscoveryWaiterCount)
        finally
            release.TrySetResult(()) |> ignore

            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find project discovery lets a long leader outlive a short follower`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_discovery_leader_{Guid.NewGuid():N}")
        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let shortExpiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let longExpiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let requests = ResizeArray<Task<JsonNode>>()
        let retainedWorkers = System.Collections.Concurrent.ConcurrentQueue<Task>()
        let mutable projectWorkerStarts = 0

        let beforeDiscoveryCompute phase : Task =
            (task {
                if phase = "projects" then
                    Interlocked.Increment(&projectWorkerStarts) |> ignore
                    entered.TrySetResult(()) |> ignore
                    do! release.Task
             }
             :> Task)

        let emptySweep (_: string) =
            Task.FromResult<FSharpSymbolUse array * FSharpDiagnostic array>([||], [||])

        let bridge =
            FcsBridge(
                findTargetDiscoveryBeforeComputeOverride = beforeDiscoveryCompute,
                projectSweepWorkerOverride = emptySweep
            )

        // task awaits DisposeAsync even when an assertion fails before release.
        use cleanup =
            { new IAsyncDisposable with
                member _.DisposeAsync() =
                    ValueTask(
                        task {
                            release.TrySetResult(()) |> ignore

                            for request in requests do
                                do! awaitExactCompletion request

                            // Expired requests may leave lifecycle work behind.
                            for worker in retainedWorkers do
                                do! awaitExactCompletion worker

                            // Leave the fixture intact if draining times out.
                            if Directory.Exists root then
                                Directory.Delete(root, true)
                        }
                    ) }

        let _, projectPath = writeSimpleProject root "DiscoveryLeader" "value"
        let! warmed = bridge.GetEvaluatedProjectSnapshot(projectPath)
        Assert.True(Result.isOk warmed)
        let solutionPath = writeSolution root "Leader.sln" [ projectPath ]

        let args =
            { admissionFindArgs solutionPath 20_000 with
                scope = Some "workspace" }

        let runFind expiry =
            let deadline = FindRequestDeadline(20_000, semanticExpirySignal = expiry)

            let operation =
                bridge.FindWithinDeadline(args, deadline, CancellationToken.None, retainedWorkers.Enqueue, None)

            requests.Add(operation)
            operation

        let longLeader = runFind longExpiry.Task
        do! entered.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
        let shortFollower = runFind shortExpiry.Task

        do!
            awaitObservedCount
                "two project-discovery waiters"
                2
                (fun () -> bridge.FindTargetDiscoveryWaiterCount)

        shortExpiry.TrySetResult(()) |> ignore
        let! expired = shortFollower.WaitAsync(TimeSpan.FromSeconds(5.0))

        Assert.Equal("unknown", expired["status"].GetValue<string>())
        Assert.Equal("find_timeout", expired["errorKind"].GetValue<string>())
        Assert.Equal("timed_out", findPhaseStatus expired "target_discovery")
        Assert.False(longLeader.IsCompleted)
        Assert.Equal(1, bridge.FindTargetDiscoveryActiveCount)
        Assert.Equal(1, bridge.FindTargetDiscoveryInFlightCount)
        Assert.Equal(1, bridge.FindTargetDiscoveryWaiterCount)

        release.TrySetResult(()) |> ignore
        let! succeeded = longLeader.WaitAsync(TimeSpan.FromSeconds(20.0))

        Assert.Equal("succeeded", succeeded["status"].GetValue<string>())
        Assert.Equal(1, Volatile.Read(&projectWorkerStarts))
        Assert.Equal(1L, bridge.FindTargetDiscoveryStartedCount)
        Assert.Equal(1L, bridge.FindTargetDiscoveryComputeCount)
        Assert.Equal(0, bridge.FindTargetDiscoveryActiveCount)
        Assert.Equal(0, bridge.FindTargetDiscoveryInFlightCount)
        Assert.Equal(0, bridge.FindTargetDiscoveryWaiterCount)
    }

[<Fact>]
let ``find nearest project discovery uses the same waiter-aware lifecycle`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_nearest_waiters_{Guid.NewGuid():N}")
        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let shortExpiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let longExpiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable nearestWorkerStarts = 0

        let beforeDiscoveryCompute phase : Task =
            (task {
                if phase = "nearest-project" then
                    Interlocked.Increment(&nearestWorkerStarts) |> ignore
                    entered.TrySetResult(()) |> ignore
                    do! release.Task
             }
             :> Task)

        let emptySweep (_: string) =
            Task.FromResult<FSharpSymbolUse array * FSharpDiagnostic array>([||], [||])

        let bridge =
            FcsBridge(
                findTargetDiscoveryBeforeComputeOverride = beforeDiscoveryCompute,
                projectSweepWorkerOverride = emptySweep
            )

        try
            let sourcePath, projectPath = writeSimpleProject root "NearestFollower" "value"
            let! warmed = bridge.GetEvaluatedProjectSnapshot(projectPath)
            Assert.True(Result.isOk warmed)

            let args =
                { admissionFindArgs "" 20_000 with
                    projectPath = None
                    path = Some sourcePath }

            let runFind expiry =
                let deadline = FindRequestDeadline(20_000, semanticExpirySignal = expiry)
                bridge.FindWithinDeadline(args, deadline, CancellationToken.None, ignore, None)

            let shortLeader = runFind shortExpiry.Task
            do! entered.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            let longFollower = runFind longExpiry.Task

            do!
                awaitObservedCount
                    "two nearest-project waiters"
                    2
                    (fun () -> bridge.FindTargetDiscoveryWaiterCount)

            shortExpiry.TrySetResult(()) |> ignore
            let! expired = shortLeader.WaitAsync(TimeSpan.FromSeconds(5.0))

            Assert.Equal("unknown", expired["status"].GetValue<string>())
            Assert.Equal("find_timeout", expired["errorKind"].GetValue<string>())
            Assert.False(longFollower.IsCompleted)
            Assert.Equal(1, bridge.FindTargetDiscoveryWaiterCount)

            release.TrySetResult(()) |> ignore
            let! succeeded = longFollower.WaitAsync(TimeSpan.FromSeconds(20.0))

            Assert.Equal("succeeded", succeeded["status"].GetValue<string>())
            Assert.Equal(1, Volatile.Read(&nearestWorkerStarts))
            Assert.Equal(2L, bridge.FindTargetDiscoveryStartedCount)
            Assert.Equal(2L, bridge.FindTargetDiscoveryComputeCount)
            Assert.Equal(0, bridge.FindTargetDiscoveryActiveCount)
            Assert.Equal(0, bridge.FindTargetDiscoveryInFlightCount)
            Assert.Equal(0, bridge.FindTargetDiscoveryWaiterCount)
        finally
            release.TrySetResult(()) |> ignore

            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find position resolution lets a long follower outlive a short leader`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_position_waiters_{Guid.NewGuid():N}")
        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let shortExpiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let longExpiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let beforePositionCompute () : Task =
            (task {
                entered.TrySetResult(()) |> ignore
                do! release.Task
             }
             :> Task)

        let emptySweep (_: string) =
            Task.FromResult<FSharpSymbolUse array * FSharpDiagnostic array>([||], [||])

        let bridge =
            FcsBridge(
                findPositionResolutionBeforeComputeOverride = beforePositionCompute,
                projectSweepWorkerOverride = emptySweep
            )

        try
            let sourcePath, projectPath = writeSimpleProject root "PositionFollower" "value"
            let! warmed = bridge.GetEvaluatedProjectSnapshot(projectPath)
            Assert.True(Result.isOk warmed)

            let args =
                { admissionFindArgs projectPath 20_000 with
                    kind = Some "position"
                    path = Some sourcePath
                    line = Some 2
                    word = Some "value" }

            let runFind expiry =
                let deadline = FindRequestDeadline(20_000, semanticExpirySignal = expiry)
                bridge.FindWithinDeadline(args, deadline, CancellationToken.None, ignore, None)

            let shortLeader = runFind shortExpiry.Task
            do! entered.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            let longFollower = runFind longExpiry.Task

            do!
                awaitObservedCount
                    "two position-resolution waiters"
                    2
                    (fun () -> bridge.FindPositionResolutionWaiterCount)

            shortExpiry.TrySetResult(()) |> ignore
            let! expired = shortLeader.WaitAsync(TimeSpan.FromSeconds(5.0))

            Assert.Equal("unknown", expired["status"].GetValue<string>())
            Assert.Equal("timed_out", findPhaseStatus expired "position_resolution")
            Assert.False(longFollower.IsCompleted)
            Assert.Equal(1, bridge.FindPositionResolutionWaiterCount)

            release.TrySetResult(()) |> ignore
            let! succeeded = longFollower.WaitAsync(TimeSpan.FromSeconds(20.0))

            Assert.Equal("succeeded", succeeded["status"].GetValue<string>())
            Assert.Equal(1L, bridge.FindPositionResolutionStartedCount)
            Assert.Equal(1L, bridge.FindPositionResolutionComputeCount)
            Assert.Equal(0, bridge.FindPositionResolutionActiveCount)
            Assert.Equal(0, bridge.FindPositionResolutionInFlightCount)
            Assert.Equal(0, bridge.FindPositionResolutionWaiterCount)
        finally
            release.TrySetResult(()) |> ignore

            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find project options lets a long follower outlive a short leader`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_options_waiters_{Guid.NewGuid():N}")
        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let shortExpiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let longExpiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let beforeLoad (_: string) : Task =
            (task {
                entered.TrySetResult(()) |> ignore
                do! release.Task
             }
             :> Task)

        let emptySweep (_: string) =
            Task.FromResult<FSharpSymbolUse array * FSharpDiagnostic array>([||], [||])

        let bridge =
            FcsBridge(
                projectEvaluationBeforeLoadOverride = beforeLoad,
                projectSweepWorkerOverride = emptySweep
            )

        try
            let _, projectPath = writeSimpleProject root "OptionsFollower" "value"
            let args = admissionFindArgs projectPath 20_000

            let runFind expiry =
                let deadline = FindRequestDeadline(20_000, semanticExpirySignal = expiry)
                bridge.FindWithinDeadline(args, deadline, CancellationToken.None, ignore, None)

            let shortLeader = runFind shortExpiry.Task
            do! entered.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            let longFollower = runFind longExpiry.Task

            do!
                awaitObservedCount
                    "two project-options waiters"
                    2
                    (fun () -> bridge.ProjectOptionsWaiterCount)

            shortExpiry.TrySetResult(()) |> ignore
            let! expired = shortLeader.WaitAsync(TimeSpan.FromSeconds(5.0))

            Assert.Equal("unknown", expired["status"].GetValue<string>())
            Assert.Equal(1, expired["projectsTimedOut"].GetValue<int>())
            Assert.False(longFollower.IsCompleted)
            Assert.Equal(1, bridge.ProjectOptionsWaiterCount)

            release.TrySetResult(()) |> ignore
            let! succeeded = longFollower.WaitAsync(TimeSpan.FromSeconds(20.0))

            Assert.Equal("succeeded", succeeded["status"].GetValue<string>())
            Assert.Equal(1L, bridge.ProjectEvaluationStartedCount)
            Assert.Equal(1L, bridge.ProjectOptionsLoadCount)
            Assert.Equal(0, bridge.ProjectEvaluationActiveCount)
            Assert.Equal(0, bridge.ProjectOptionsInFlightCount)
            Assert.Equal(0, bridge.ProjectOptionsWaiterCount)
        finally
            release.TrySetResult(()) |> ignore

            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find analysis snapshot lets a long follower outlive a short leader`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_snapshot_waiters_{Guid.NewGuid():N}")
        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let shortExpiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let longExpiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let beforeSnapshotCompute () =
            entered.TrySetResult(()) |> ignore
            release.Task.GetAwaiter().GetResult()

        let emptySweep (_: string) =
            Task.FromResult<FSharpSymbolUse array * FSharpDiagnostic array>([||], [||])

        let bridge =
            FcsBridge(
                analysisSnapshotKeyBeforeComputeOverride = beforeSnapshotCompute,
                projectSweepWorkerOverride = emptySweep
            )

        try
            let _, projectPath = writeSimpleProject root "SnapshotFollower" "value"
            let! warmed = bridge.GetEvaluatedProjectSnapshot(projectPath)
            Assert.True(Result.isOk warmed)
            let args = admissionFindArgs projectPath 20_000

            let runFind expiry =
                let deadline = FindRequestDeadline(20_000, semanticExpirySignal = expiry)
                bridge.FindWithinDeadline(args, deadline, CancellationToken.None, ignore, None)

            let shortLeader = runFind shortExpiry.Task
            do! entered.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
            let longFollower = runFind longExpiry.Task

            do!
                awaitObservedCount
                    "two analysis-snapshot waiters"
                    2
                    (fun () -> bridge.SnapshotComputationWaiterCount)

            shortExpiry.TrySetResult(()) |> ignore
            let! expired = shortLeader.WaitAsync(TimeSpan.FromSeconds(5.0))

            Assert.Equal("unknown", expired["status"].GetValue<string>())
            Assert.Equal(1, expired["projectsTimedOut"].GetValue<int>())
            Assert.False(longFollower.IsCompleted)
            Assert.Equal(1, bridge.SnapshotComputationWaiterCount)

            release.TrySetResult(()) |> ignore
            let! succeeded = longFollower.WaitAsync(TimeSpan.FromSeconds(20.0))

            Assert.Equal("succeeded", succeeded["status"].GetValue<string>())
            Assert.Equal(1L, bridge.SnapshotComputationStartedCount)
            Assert.Equal(0, bridge.SnapshotComputationActiveCount)
            Assert.Equal(0, bridge.SnapshotComputationInFlightCount)
            Assert.Equal(0, bridge.SnapshotComputationWaiterCount)
        finally
            release.TrySetResult(()) |> ignore

            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find expiry during zero-hit FSAC fallback stays typed and indeterminate`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_fallback_deadline_{Guid.NewGuid():N}")
        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let completed = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let expiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let emptySweep (_: string) =
            Task.FromResult<FSharpSymbolUse array * FSharpDiagnostic array>([||], [||])

        let fallback (_: string) =
            task {
                entered.TrySetResult(()) |> ignore

                try
                    do! release.Task
                    return FindFsacProbeResult.Available 0
                finally
                    completed.TrySetResult(()) |> ignore
            }

        let bridge =
            FcsBridge(
                projectSweepWorkerOverride = emptySweep,
                findDeadlineSignalOverride = (fun () -> expiry.Task)
            )

        try
            let _, projectPath = writeSimpleProject root "FallbackDeadline" "value"
            let args = { admissionFindArgs projectPath 20_000 with query = "missing" }
            let request = bridge.Find(args, fsacProbe = fallback)
            do! entered.Task.WaitAsync(TimeSpan.FromSeconds(20.0))
            expiry.TrySetResult(()) |> ignore
            let! result = request.WaitAsync(TimeSpan.FromSeconds(5.0))

            Assert.Equal("unknown", result["status"].GetValue<string>())
            Assert.Equal("indeterminate", result["outcome"].GetValue<string>())
            Assert.Null(result["resolution"]["matched"])
            Assert.Equal("timed_out", (result["resolution"]["fsacFallbackState"]).GetValue<string>())
            Assert.Equal("incomplete-fsac-fallback", (result["resolution"]["via"]).GetValue<string>())
            Assert.Equal("timed_out", findPhaseStatus result "fsac_fallback")
            Assert.True((result["coverage"]["complete"]).GetValue<bool>())
            Assert.False(result["resultSetComplete"].GetValue<bool>())
            Assert.False(completed.Task.IsCompleted)

            release.TrySetResult(()) |> ignore
            do! completed.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
        finally
            release.TrySetResult(()) |> ignore

            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find response construction expiry returns a typed restart-required envelope`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_response_deadline_{Guid.NewGuid():N}")
        let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let completed = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let expiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let emptySweep (_: string) =
            Task.FromResult<FSharpSymbolUse array * FSharpDiagnostic array>([||], [||])

        let beforeResponse () : Task =
            (task {
                entered.TrySetResult(()) |> ignore

                try
                    do! release.Task
                finally
                    completed.TrySetResult(()) |> ignore
             }
             :> Task)

        let bridge =
            FcsBridge(
                projectSweepWorkerOverride = emptySweep,
                findResponseDeadlineSignalOverride = (fun () -> expiry.Task),
                findResponseConstructionBeforeStartOverride = beforeResponse
            )

        try
            let _, projectPath = writeSimpleProject root "ResponseDeadline" "value"
            let request = bridge.Find({ admissionFindArgs projectPath 20_000 with query = "missing" })
            do! entered.Task.WaitAsync(TimeSpan.FromSeconds(20.0))
            expiry.TrySetResult(()) |> ignore
            let! result = request.WaitAsync(TimeSpan.FromSeconds(5.0))

            Assert.Equal("unknown", result["status"].GetValue<string>())
            Assert.Equal("find_response_timeout", result["errorKind"].GetValue<string>())
            Assert.Equal("timed_out", findPhaseStatus result "response_construction")
            Assert.True((result["coverage"]["complete"]).GetValue<bool>())
            Assert.False(result["resultSetComplete"].GetValue<bool>())
            Assert.True(result["truncated"].GetValue<bool>())
            Assert.True(result["paginationRestartRequired"].GetValue<bool>())
            Assert.Null(result["nextCursor"])
            Assert.Empty((result["sites"]).AsArray())
            Assert.False(completed.Task.IsCompleted)

            release.TrySetResult(()) |> ignore
            do! completed.Task.WaitAsync(TimeSpan.FromSeconds(5.0))
        finally
            release.TrySetResult(()) |> ignore

            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find response expiry during post-sweep shaping stops before later response work`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_shaping_deadline_{Guid.NewGuid():N}")
        let expiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable shapingSteps = 0
        let mutable laterSteps = 0

        let emptySweep (_: string) =
            Task.FromResult<FSharpSymbolUse array * FSharpDiagnostic array>([||], [||])

        let beforeResponseStep phase _ =
            if phase = "post-sweep-shaping" then
                Interlocked.Increment(&shapingSteps) |> ignore
                expiry.TrySetResult(()) |> ignore
            else
                Interlocked.Increment(&laterSteps) |> ignore

        let bridge =
            FcsBridge(
                projectSweepWorkerOverride = emptySweep,
                findResponseDeadlineSignalOverride = (fun () -> expiry.Task),
                findResponseConstructionBeforeStepOverride = beforeResponseStep
            )

        let noFsacHits (_: string) =
            Task.FromResult(FindFsacProbeResult.Available 0)

        try
            let _, projectPath = writeSimpleProject root "ShapingDeadline" "value"

            let! result =
                bridge.Find(
                    { admissionFindArgs projectPath 20_000 with query = "missing" },
                    fsacProbe = noFsacHits
                )

            Assert.Equal("unknown", result["status"].GetValue<string>())
            Assert.Equal("find_response_timeout", result["errorKind"].GetValue<string>())
            Assert.Equal("timed_out", findPhaseStatus result "response_construction")
            Assert.Equal(1, Volatile.Read(&shapingSteps))
            Assert.Equal(0, Volatile.Read(&laterSteps))
            Assert.Empty(result["sites"].AsArray())
            Assert.Empty(result["projectDiagnostics"].AsArray())
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find response shaping expiry marks retained category counts as incomplete`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_breakdown_deadline_{Guid.NewGuid():N}")
        let expiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable expireDuringShaping = false

        let beforeResponseStep phase index =
            if expireDuringShaping && phase = "post-sweep-shaping" && index = 1 then
                expiry.TrySetResult(()) |> ignore

        let bridge =
            FcsBridge(
                findResponseDeadlineSignalOverride = (fun () -> expiry.Task),
                findResponseConstructionBeforeStepOverride = beforeResponseStep
            )

        let countBreakdown (result: JsonNode) =
            result["breakdown"].AsObject()
            |> Seq.sumBy (fun entry -> entry.Value.GetValue<int>())

        try
            let _, projectPath =
                writeProjectWithSource root "BreakdownDeadline"
                    "module BreakdownDeadline\nlet value = 42\nlet first = value\nlet second = value\n"
            let args = admissionFindArgs projectPath 20_000
            let! complete = bridge.Find(args)

            Assert.Equal("succeeded", complete["status"].GetValue<string>())
            Assert.True(complete["breakdownComplete"].GetValue<bool>())
            let totalSites = complete["totalSites"].GetValue<int>()
            Assert.True(totalSites > 1)
            Assert.Equal(totalSites, countBreakdown complete)

            expireDuringShaping <- true
            let! partial = bridge.Find(args)

            Assert.Equal("find_response_timeout", partial["errorKind"].GetValue<string>())
            Assert.True((partial["coverage"]["complete"]).GetValue<bool>())
            Assert.Equal(totalSites, partial["totalSites"].GetValue<int>())
            Assert.False(partial["breakdownComplete"].GetValue<bool>())
            Assert.Equal(1, countBreakdown partial)
            Assert.False(partial["resultSetComplete"].GetValue<bool>())
            Assert.Empty(partial["sites"].AsArray())
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Theory>]
[<InlineData("diagnostic-collection")>]
[<InlineData("diagnostic-json")>]
let ``find diagnostic shaping caps projection before budgeting and observes controlled expiry`` (expiryPhase: string) : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_diagnostics_deadline_{Guid.NewGuid():N}")
        let diagnosticPath = Path.Combine(root, "DiagnosticSource.fsx")
        let mutable responseExpiry =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let mutable expireAtStep = 0
        let mutable diagnosticSteps = 0
        let mutable diagnosticJsonSteps = 0

        try
            Directory.CreateDirectory(root) |> ignore

            let diagnosticSource =
                [ yield "module DiagnosticSource"

                  for index in 1..260 do
                      yield $"let value{index} : int = \"wrong\"" ]
                |> String.concat Environment.NewLine

            File.WriteAllText(diagnosticPath, diagnosticSource)
            let sourceText = SourceText.ofString diagnosticSource
            let! options, _ = checker.GetProjectOptionsFromScript(diagnosticPath, sourceText) |> asTask
            let! checkedProject = checker.ParseAndCheckProject(options) |> asTask
            let diagnostics = checkedProject.Diagnostics
            Assert.True(diagnostics.Length > 200, $"Expected >200 controlled diagnostics, got {diagnostics.Length}.")

            let controlledSweep (_: string) =
                Task.FromResult<FSharpSymbolUse array * FSharpDiagnostic array>([||], diagnostics)

            let beforeResponseStep phase _ =
                let current =
                    match phase with
                    | "diagnostic-collection" -> Interlocked.Increment(&diagnosticSteps)
                    | "diagnostic-json" -> Interlocked.Increment(&diagnosticJsonSteps)
                    | _ -> 0

                if phase = expiryPhase && Volatile.Read(&expireAtStep) > 0 && current = Volatile.Read(&expireAtStep) then
                    responseExpiry.TrySetResult(()) |> ignore

            let bridge =
                FcsBridge(
                    projectSweepWorkerOverride = controlledSweep,
                    findResponseDeadlineSignalOverride = (fun () -> responseExpiry.Task),
                    findResponseConstructionBeforeStepOverride = beforeResponseStep
                )

            let noFsacHits (_: string) =
                Task.FromResult(FindFsacProbeResult.Available 0)

            let _, projectPath = writeSimpleProject root "DiagnosticDeadline" "value"
            let args = { admissionFindArgs projectPath 20_000 with query = "missing" }

            let! capped = bridge.Find(args, fsacProbe = noFsacHits)
            Assert.Equal("succeeded", capped["status"].GetValue<string>())
            Assert.Equal("complete", findPhaseStatus capped "admission")
            let expectedErrors = diagnostics |> Array.filter (fun diagnostic -> diagnostic.Severity = FSharpDiagnosticSeverity.Error) |> Array.length
            let delivered = capped["projectDiagnostics"].AsArray().Count
            Assert.InRange(delivered, 1, 200)
            Assert.Equal(delivered, capped["projectDiagnosticsReturnedCount"].GetValue<int>())
            Assert.Equal(expectedErrors, capped["projectDiagnosticsTotalCount"].GetValue<int>())
            Assert.True(capped["projectDiagnosticsCountComplete"].GetValue<bool>())
            Assert.True(capped["projectDiagnosticsTruncated"].GetValue<bool>())
            Assert.Equal(diagnostics.Length, Volatile.Read(&diagnosticSteps))
            Assert.Equal(200, Volatile.Read(&diagnosticJsonSteps))
            Assert.True(renderedLength capped <= FindResponseBudget.MaxSerializedChars)

            responseExpiry <-
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            Volatile.Write(&diagnosticSteps, 0)
            Volatile.Write(&diagnosticJsonSteps, 0)
            Volatile.Write(&expireAtStep, 3)

            let! expired = bridge.Find(args, fsacProbe = noFsacHits)
            Assert.Equal("unknown", expired["status"].GetValue<string>())
            Assert.Equal("find_response_timeout", expired["errorKind"].GetValue<string>())
            Assert.Equal("timed_out", findPhaseStatus expired "response_construction")
            let expiredDuringCollection = expiryPhase = "diagnostic-collection"
            Assert.Equal((if expiredDuringCollection then 3 else diagnostics.Length), Volatile.Read(&diagnosticSteps))
            Assert.Equal((if expiredDuringCollection then 0 else 3), Volatile.Read(&diagnosticJsonSteps))
            Assert.Equal(not expiredDuringCollection, expired["projectDiagnosticsCountComplete"].GetValue<bool>())
            Assert.Empty(expired["projectDiagnostics"].AsArray())
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find source context streams each file once for many distant sites`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_context_scan_{Guid.NewGuid():N}")
        let mutable fileScans = 0
        let mutable lineReads = 0

        let beforeResponseStep phase _ =
            match phase with
            | "line-context-file" -> fileScans <- fileScans + 1
            | "line-context" -> lineReads <- lineReads + 1
            | _ -> ()

        let sourceLines =
            [ yield "module SourceWindow"
              yield "let value = 42"
              for _ in 1..5000 -> "// a gap before the page's later matches"
              for index in 1..100 -> $"let item{index} = value + {index}" ]

        let bridge = FcsBridge(findResponseConstructionBeforeStepOverride = beforeResponseStep)

        try
            let _, projectPath = writeProjectWithSource root "SourceWindow" (String.concat "\n" sourceLines)
            let! result =
                bridge.Find(
                    { admissionFindArgs projectPath 20_000 with
                        contextLines = Some 8
                        maxResults = Some 1000 }
                )

            Assert.True(result["status"].GetValue<string>() = "succeeded", renderToken result)
            Assert.True(result["totalSites"].GetValue<int>() > 50)
            Assert.Equal(1, fileScans)
            Assert.InRange(lineReads, 5000, sourceLines.Length + 1)
            Assert.NotEmpty(result["sites"].AsArray())
            Assert.True(renderedLength result <= FindResponseBudget.MaxSerializedChars)
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Theory>]
[<InlineData("response-planning")>]
[<InlineData("response-json-copy")>]
[<InlineData("response-serialization")>]
[<InlineData("response-serialization-complete")>]
let ``find response planner expiry preserves coverage but requires a fresh page`` (expiryPhase: string) : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_planner_deadline_{Guid.NewGuid():N}")
        let expiry = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable expiryObserved = false
        let mutable laterSteps = 0

        let beforeResponseStep phase _ =
            if expiryObserved then
                laterSteps <- laterSteps + 1
            elif phase = expiryPhase then
                expiryObserved <- true
                expiry.TrySetResult(()) |> ignore

        let bridge =
            FcsBridge(
                findResponseDeadlineSignalOverride = (fun () -> expiry.Task),
                findResponseConstructionBeforeStepOverride = beforeResponseStep
            )

        try
            let _, projectPath = writeSimpleProject root "PlannerDeadline" "value"
            let args = { admissionFindArgs projectPath 20_000 with includeSiteTypes = Some true }
            let! result = bridge.Find(args)

            Assert.True(expiryObserved, $"Did not reach {expiryPhase}.")
            Assert.Equal(0, laterSteps)
            Assert.Equal("partial", result["status"].GetValue<string>())
            Assert.Equal("find_response_timeout", result["errorKind"].GetValue<string>())
            Assert.True((result["resolution"]["matched"]).GetValue<bool>())
            Assert.True((result["coverage"]["complete"]).GetValue<bool>())
            Assert.Equal("timed_out", findPhaseStatus result "response_construction")
            Assert.True(result["breakdownComplete"].GetValue<bool>())
            Assert.False((result["resolution"]["complete"]).GetValue<bool>())
            Assert.False(result["resultSetComplete"].GetValue<bool>())
            Assert.True(result["totalSites"].GetValue<int>() > 0)
            Assert.True(result["paginationRestartRequired"].GetValue<bool>())
            Assert.True(result["truncated"].GetValue<bool>())
            Assert.Equal(0, result["returnedSiteCount"].GetValue<int>())
            Assert.Equal(0, result["cursorAdvancedBy"].GetValue<int>())
            Assert.Empty(result["sites"].AsArray())
            Assert.Null(result["nextCursor"])
            Assert.True(renderedLength result <= FindResponseBudget.MaxSerializedChars)
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``find reuses only the exact final measured response and still guards early errors`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_final_measurement_{Guid.NewGuid():N}")
        let mutable finalMeasurements = 0
        let mutable extraMeasurements = 0

        let beforeResponseStep phase _ =
            if phase = "response-serialization-complete" then
                finalMeasurements <- finalMeasurements + 1

        let bridge =
            FcsBridge(
                findResponseConstructionBeforeStepOverride = beforeResponseStep,
                findFinalResponseBeforeMeasureOverride = (fun () -> extraMeasurements <- extraMeasurements + 1)
            )

        try
            let _, projectPath =
                writeProjectWithSource root "FinalMeasurement"
                    (String.concat "\n"
                        [ yield "module FinalMeasurement"
                          yield "let value = 42"
                          for index in 1..100 -> $"let item{index} = value + {index}" ])

            let args = { admissionFindArgs projectPath 20_000 with maxResults = Some 1000 }
            let! result = bridge.Find(args)
            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.True(result["sites"].AsArray().Count > 1)
            Assert.Equal(1, finalMeasurements)
            Assert.Equal(0, extraMeasurements)
            Assert.True(renderedLength result <= FindResponseBudget.MaxSerializedChars)

            // A later call on the same bridge cannot inherit the first result's
            // measurement. This caller-controlled early error must still be capped.
            let! oversizedError =
                bridge.Find({ args with kind = Some(String.replicate 60_001 "x") })

            Assert.Equal(1, finalMeasurements)
            Assert.Equal(1, extraMeasurements)
            Assert.Equal("find_response_exceeds_budget", oversizedError["errorCode"].GetValue<string>())
            Assert.True(renderedLength oversizedError <= FindResponseBudget.MaxSerializedChars)
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``fcs_parse_and_check_file succeeds on valid F# snippet`` () : Task =
    task {
        let src =
            """
module TestModule

let add x y = x + y

let result = add 1 2
"""

        let path = writeTempFs src

        try
            let sourceText = SourceText.ofString src
            let! opts, _ = checker.GetProjectOptionsFromScript(path, sourceText) |> asTask
            let parsingOpts, _ = checker.GetParsingOptionsFromProjectOptions(opts)
            let! parseResults = checker.ParseFile(path, sourceText, parsingOpts) |> asTask
            let! _, checkAnswer = checker.ParseAndCheckFileInProject(path, 0, sourceText, opts) |> asTask

            match checkAnswer with
            | FSharpCheckFileAnswer.Succeeded results ->
                Assert.True(results.HasFullTypeCheckInfo, "Should have full type check info")
                Assert.False(parseResults.ParseHadErrors, "Parse should not have errors")
            | FSharpCheckFileAnswer.Aborted -> Assert.Fail("Type checking was aborted unexpectedly")
        finally
            if File.Exists(path) then
                File.Delete(path)
    }

[<Fact>]
let ``FcsBridge uses explicit fsproj projectPath without projectOptions`` () : Task =
    task {
        let root = findRepoRoot ()
        let sourcePath = Path.Combine(root, "FcsBridge.fs")
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.ParseAndCheckFile(
                { path = sourcePath
                  text = None
                  projectPath = Some projectPath
                  projectOptions = None }
            )

        Assert.Equal("ionide-proj-info", result["optionsSource"].GetValue<string>())
        Assert.Equal(Path.GetFullPath(projectPath), result["projectFileName"].GetValue<string>())
        Assert.True(result["hasFullTypeCheckInfo"].GetValue<bool>())
        Assert.Equal(0, jsonArrayLength result["parseDiagnostics"])
        let checkDiagnosticsJson = result["checkDiagnostics"].ToJsonString()
        Assert.True(
            jsonArrayLength result["checkDiagnostics"] = 0,
            $"Unexpected check diagnostics: %s{checkDiagnosticsJson}"
        )

        let! cachedResult =
            bridge.ParseAndCheckFile(
                { path = Path.Combine(root, "Program.fs")
                  text = None
                  projectPath = Some projectPath
                  projectOptions = None }
            )

        Assert.Equal("ionide-proj-info", cachedResult["optionsSource"].GetValue<string>())
        Assert.Equal(Path.GetFullPath(projectPath), cachedResult["projectFileName"].GetValue<string>())
    }

[<Fact>]
let ``FcsBridge project symbol cache is keyed by auto-discovered project`` () : Task =
    task {
        let projectRunId = Guid.NewGuid().ToString("N")

        let tempRoot =
            Path.Combine(Path.GetTempPath(), $"fslangmcp_projects_%s{projectRunId}")

        let bridge = FcsBridge()

        try
            let projectAFile, _ = writeSimpleProject tempRoot "ProjectA" "onlyInProjectA"
            let projectBFile, _ = writeSimpleProject tempRoot "ProjectB" "onlyInProjectB"

            let! resultA =
                bridge.ProjectSymbolUses(
                    { path = projectAFile
                      text = None
                      projectPath = None
                      projectOptions = None
                      symbolQuery = "onlyInProjectA"
                      exact = Some true
                      maxResults = Some 10
                      cursor = None }
                )

            let! resultB =
                bridge.ProjectSymbolUses(
                    { path = projectBFile
                      text = None
                      projectPath = None
                      projectOptions = None
                      symbolQuery = "onlyInProjectB"
                      exact = Some true
                      maxResults = Some 10
                      cursor = None }
                )

            Assert.Equal("succeeded", resultA["status"].GetValue<string>())
            Assert.Equal("succeeded", resultB["status"].GetValue<string>())
            Assert.True(resultA["matchedCount"].GetValue<int>() > 0)
            Assert.True(resultB["matchedCount"].GetValue<int>() > 0)
            Assert.Contains("ProjectA.fsproj", resultA["projectFileName"].GetValue<string>())
            Assert.Contains("ProjectB.fsproj", resultB["projectFileName"].GetValue<string>())
        finally
            if Directory.Exists(tempRoot) then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``FcsBridge CompileProject succeeds through FCS project typecheck`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_compile_ok_%s{runId}")

        let bridge = FcsBridge()

        try
            let _, projectPath = writeSimpleProject tempRoot "CompileOk" "compileValue"

            let! result =
                bridge.CompileProject(
                    { projectPath = Some projectPath
                      workspacePath = None
                      timeoutMs = Some 30000 }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.Equal("fcs-parse-and-check-project", result["backend"].GetValue<string>())
            Assert.Equal("ionide-proj-info", result["optionsSource"].GetValue<string>())
            Assert.False(result["cached"].GetValue<bool>())
            Assert.Equal(0, result["errorCount"].GetValue<int>())
            Assert.Null(result["exitCode"])

            let! cachedResult =
                bridge.CompileProject(
                    { projectPath = Some projectPath
                      workspacePath = None
                      timeoutMs = Some 30000 }
                )

            Assert.Equal("succeeded", cachedResult["status"].GetValue<string>())
            Assert.True(cachedResult["cached"].GetValue<bool>())
        finally
            if Directory.Exists(tempRoot) then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``FcsBridge CompileProject invalidates a same-mtime content edit (P1-07)`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_compile_snapshot_%s{runId}")
        let validSource = "module SameMtime.Library\n\nlet value: int = 42\n"
        let invalidSource = "module SameMtime.Library\n\nlet value: int = ()\n"
        let bridge = FcsBridge()

        try
            Assert.Equal(validSource.Length, invalidSource.Length)

            let sourcePath, projectPath =
                writeProjectWithSource tempRoot "SameMtime" validSource

            let! before =
                bridge.CompileProject(
                    { projectPath = Some projectPath
                      workspacePath = None
                      timeoutMs = Some 30000 }
                )

            Assert.Equal("succeeded", before["status"].GetValue<string>())
            Assert.False(before["cached"].GetValue<bool>())

            // Preserve both metadata fields used by the former cache key. Only the
            // bytes change, so a metadata-only key would return the cached success.
            let originalMtime = File.GetLastWriteTimeUtc sourcePath
            File.WriteAllText(sourcePath, invalidSource)
            File.SetLastWriteTimeUtc(sourcePath, originalMtime)

            Assert.Equal(originalMtime, File.GetLastWriteTimeUtc sourcePath)
            Assert.Equal(int64 validSource.Length, FileInfo(sourcePath).Length)

            let! after =
                bridge.CompileProject(
                    { projectPath = Some projectPath
                      workspacePath = None
                      timeoutMs = Some 30000 }
                )

            Assert.Equal("failed", after["status"].GetValue<string>())
            Assert.False(after["cached"].GetValue<bool>())
            Assert.True(after["errorCount"].GetValue<int>() > 0)
        finally
            if Directory.Exists(tempRoot) then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``analysis snapshot key distinguishes compile order and normalized source paths (P1-07)`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_snapshot_key_%s{runId}")
        Directory.CreateDirectory(tempRoot) |> ignore

        try
            let source = "module Snapshot\n\nlet value = 1\n"

            let sourcePaths =
                [| "A.fs"; "B.fs"; "C.fs"; "D.fs" |]
                |> Array.map (fun fileName ->
                    let path = Path.Combine(tempRoot, fileName)
                    File.WriteAllText(path, source)
                    path)

            let sharedMtime = DateTime.UtcNow.AddMinutes(-1.0)
            sourcePaths |> Array.iter (fun path -> File.SetLastWriteTimeUtc(path, sharedMtime))

            let! baseOptions, _ =
                checker.GetProjectOptionsFromScript(sourcePaths[0], SourceText.ofString source)
                |> asTask

            let optionsFor sources =
                { baseOptions with
                    ProjectFileName = Path.Combine(tempRoot, "Snapshot.fsproj")
                    ProjectId = Some "snapshot-key-test"
                    SourceFiles = sources }

            let forward = optionsFor [| sourcePaths[0]; sourcePaths[1] |]
            let reversed = optionsFor [| sourcePaths[1]; sourcePaths[0] |]
            let sameBytesAtDifferentPaths = optionsFor [| sourcePaths[2]; sourcePaths[3] |]
            let samePathsRelativeToProject = optionsFor [| "A.fs"; "B.fs" |]

            let forwardKey = AnalysisSnapshotKey.create forward

            Assert.True(
                (forwardKey = AnalysisSnapshotKey.create samePathsRelativeToProject),
                "equivalent absolute and project-relative source paths must normalize to one key"
            )

            Assert.True((forwardKey <> AnalysisSnapshotKey.create reversed), "compile order must change the key")

            Assert.True(
                (forwardKey <> AnalysisSnapshotKey.create sameBytesAtDifferentPaths),
                "normalized source paths must change the key even when content and metadata match"
            )
        finally
            if Directory.Exists(tempRoot) then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``analysis snapshot key includes each resolved variant of the same referenced project`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_snapshot_variant_{Guid.NewGuid():N}")
        Directory.CreateDirectory(root) |> ignore

        try
            let sourceA = Path.Combine(root, "A.fs")
            let sourceB = Path.Combine(root, "B.fs")
            let sourceRoot = Path.Combine(root, "Root.fs")
            for source in [ sourceA; sourceB; sourceRoot ] do
                File.WriteAllText(source, "module Shared\nlet value = 0\n")

            let! baseOptions, _ =
                checker.GetProjectOptionsFromScript(sourceRoot, SourceText.ofString(File.ReadAllText(sourceRoot)))
                |> asTask

            let variant output (source: string) =
                let options =
                    { baseOptions with
                        ProjectFileName = Path.Combine(root, "Shared.fsproj")
                        ProjectId = Some output
                        SourceFiles = [| source |]
                        ReferencedProjects = [||] }
                FSharpReferencedProject.FSharpReference(Path.Combine(root, output + ".dll"), options)

            let rootOptions =
                { baseOptions with
                    ProjectFileName = Path.Combine(root, "Root.fsproj")
                    ProjectId = Some "Root"
                    SourceFiles = [| sourceRoot |]
                    ReferencedProjects = [| variant "A" sourceA; variant "B" sourceB |] }

            let before = AnalysisSnapshotKey.create rootOptions
            let stamp = File.GetLastWriteTimeUtc(sourceB)
            File.WriteAllText(sourceB, "module Shared\nlet value = 1\n")
            File.SetLastWriteTimeUtc(sourceB, stamp)
            Assert.NotEqual<string>(before, AnalysisSnapshotKey.create rootOptions)
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``FcsBridge CompileProject reports FCS typecheck errors`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_compile_fail_%s{runId}")

        let bridge = FcsBridge()

        try
            let sourcePath, projectPath =
                writeSimpleProject tempRoot "CompileFail" "compileValue"

            File.WriteAllText(sourcePath, "module CompileFail.Library\n\nlet broken: int = \"not an int\"\n")

            let! result =
                bridge.CompileProject(
                    { projectPath = Some projectPath
                      workspacePath = None
                      timeoutMs = Some 30000 }
                )

            Assert.Equal("failed", result["status"].GetValue<string>())
            Assert.Equal("fcs-parse-and-check-project", result["backend"].GetValue<string>())
            Assert.True(result["errorCount"].GetValue<int>() > 0)
            Assert.True((result["diagnostics"] :?> JsonArray).Count > 0)
        finally
            if Directory.Exists(tempRoot) then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``FcsBridge CompileProject rejects non fsproj paths`` () : Task =
    task {
        let bridge = FcsBridge()

        let! ex =
            Assert.ThrowsAsync<ArgumentException>(fun () ->
                bridge.CompileProject(
                    { projectPath = Some(Path.Combine(Path.GetTempPath(), "NotAProject.fs"))
                      workspacePath = None
                      timeoutMs = Some 30000 }
                ))

        Assert.Contains("projectPath must point to an .fsproj file", ex.Message)
    }

[<Fact>]
let ``fcs_file_symbols returns expected symbols from a simple module`` () : Task =
    task {
        let src =
            """
module SymbolModule

let myValue = 42

let myFunction x = x + 1

type MyRecord = { Field1: int; Field2: string }
"""

        let path = writeTempFs src

        try
            let sourceText = SourceText.ofString src
            let! opts, _ = checker.GetProjectOptionsFromScript(path, sourceText) |> asTask
            let parsingOpts, _ = checker.GetParsingOptionsFromProjectOptions(opts)
            let! _ = checker.ParseFile(path, sourceText, parsingOpts) |> asTask
            let! _, checkAnswer = checker.ParseAndCheckFileInProject(path, 0, sourceText, opts) |> asTask

            match checkAnswer with
            | FSharpCheckFileAnswer.Succeeded results ->
                let definedSymbols =
                    results.GetAllUsesOfAllSymbolsInFile()
                    |> Seq.filter (fun su -> su.IsFromDefinition)
                    |> Seq.map (fun su -> su.Symbol.DisplayName)
                    |> Seq.toList

                // Should contain our defined names
                Assert.Contains("myValue", definedSymbols)
                Assert.Contains("myFunction", definedSymbols)
                Assert.Contains("MyRecord", definedSymbols)
            | FSharpCheckFileAnswer.Aborted -> Assert.Fail("Type checking was aborted unexpectedly")
        finally
            if File.Exists(path) then
                File.Delete(path)
    }

[<Fact>]
let ``fcs_project_symbol_uses finds a symbol by name`` () : Task =
    task {
        let src =
            """
module SearchModule

let targetFunction x y = x * y

let callSite = targetFunction 3 4
"""

        let path = writeTempFs src

        try
            let sourceText = SourceText.ofString src
            let! opts, _ = checker.GetProjectOptionsFromScript(path, sourceText) |> asTask
            let! projectResults = checker.ParseAndCheckProject(opts) |> asTask

            let allUses = projectResults.GetAllUsesOfAllSymbols()

            let targetUses =
                allUses
                |> Seq.filter (fun su ->
                    su.Symbol.DisplayName.Contains("targetFunction", StringComparison.OrdinalIgnoreCase))
                |> Seq.toArray

            Assert.True(targetUses.Length > 0, "Should find at least one use of targetFunction")

            // Should find both definition and call site
            let hasDefinition = targetUses |> Array.exists (fun su -> su.IsFromDefinition)
            Assert.True(hasDefinition, "Should find the definition of targetFunction")
        finally
            if File.Exists(path) then
                File.Delete(path)
    }

[<Fact>]
let ``fcs_file_outline returns compact definitions without local noise`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_outline_%s{runId}")
        let bridge = FcsBridge()

        try
            let sourcePath, projectPath =
                writeProjectWithSource
                    tempRoot
                    "OutlineProject"
                    "module OutlineProject.Library\n\nlet publicValue =\n    let localValue = 1\n    localValue + 1\n\ntype PublicRecord = { Name: string }\n"

            let! result =
                bridge.FileOutline(
                    { path = sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      includePrivate = None
                      includeLocal = Some false
                      summaryOnly = Some false
                      maxResults = Some 50 }
                )

            let entries = result["entries"] :?> JsonArray
            let names = entries |> Seq.map (fun node -> node["name"].GetValue<string>()) |> Seq.toList

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.Contains("publicValue", names)
            Assert.Contains("PublicRecord", names)
            Assert.DoesNotContain("localValue", names)
        finally
            if Directory.Exists(tempRoot) then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``fcs_find_symbol groups definitions and references with source context`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_symbol_%s{runId}")
        let bridge = FcsBridge()

        try
            let sourcePath, projectPath =
                writeProjectWithSource
                    tempRoot
                    "FindSymbolProject"
                    "module FindSymbolProject.Library\n\nlet targetValue = 41\n\nlet useValue = targetValue + 1\n"

            let! result =
                bridge.FindSymbol(
                    { path = sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      symbolQuery = "targetValue"
                      exact = Some true
                      maxResults = Some 20
                      contextLines = Some 1
                      includeDeclaration = Some true
                      includeInfo = None
                      cursor = None }
                )

            let symbols = result["symbols"] :?> JsonArray
            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.True(symbols.Count >= 1)

            let first = symbols[0]
            Assert.True(first["definitionCount"].GetValue<int>() >= 1)
            Assert.True(first["referenceCount"].GetValue<int>() >= 1)
            let firstReference = (first["references"] :?> JsonArray)[0]
            Assert.Contains("targetValue", firstReference["lineText"].GetValue<string>())
        finally
            if Directory.Exists(tempRoot) then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``fcs_symbol_at_word returns ambiguity then resolves occurrence`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_symbol_at_word_%s{runId}")
        let bridge = FcsBridge()

        try
            let sourcePath, projectPath =
                writeProjectWithSource
                    tempRoot
                    "WordProject"
                    "module WordProject.Library\n\nlet targetValue = 41\n\nlet useValue = targetValue + targetValue\n"

            let! ambiguous =
                bridge.SymbolAtWord(
                    { path = sourcePath
                      line = 4
                      word = Some "targetValue"
                      occurrence = None
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      includeDocumentation = Some false }
                )

            Assert.Equal("ambiguous_word", ambiguous["status"].GetValue<string>())
            Assert.Equal(2, (ambiguous["candidates"] :?> JsonArray).Count)

            let! resolved =
                bridge.SymbolAtWord(
                    { path = sourcePath
                      line = 4
                      word = Some "targetValue"
                      occurrence = Some 0
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      includeDocumentation = Some false }
                )

            Assert.Equal("ok", resolved["status"].GetValue<string>())
            Assert.Equal("targetValue", resolved["symbolName"].GetValue<string>())
        finally
            if Directory.Exists(tempRoot) then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``fcs_project_outline returns filtered per file outline`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_project_outline_%s{runId}")
        let bridge = FcsBridge()

        try
            let _, projectPath = writeSimpleProject tempRoot "ProjectOutline" "projectOutlineValue"

            let! result =
                bridge.ProjectOutline(
                    { projectPath = Some projectPath
                      workspacePath = Some tempRoot
                      includePrivate = None
                      includeTests = None
                      includeGeneratedFiles = None
                      maxFiles = Some 10
                      maxResultsPerFile = Some 50
                      summaryOnly = None
                      cursor = None
                      filter = None
                      nameContains = None
                      timeoutMs = None }
                )

            Assert.Equal("ok", result["status"].GetValue<string>())
            Assert.Equal(1, (result["filterSummary"]["includedFiles"]).GetValue<int>())
            Assert.Equal(1, (result["files"] :?> JsonArray).Count)
        finally
            if Directory.Exists(tempRoot) then
                Directory.Delete(tempRoot, true)
    }

// ─── Part A: path validation tests ────────────────────────────────────────────

[<Fact>]
let ``fcs_find_symbol returns InvalidArgument error when path is a directory`` () : Task =
    task {
        let bridge = FcsBridge()
        let dir = Path.GetTempPath() // always exists as a directory

        let! result =
            bridge.FindSymbol(
                { path = dir
                  text = None
                  projectPath = None
                  projectOptions = None
                  symbolQuery = "anySymbol"
                  exact = Some false
                  maxResults = Some 10
                  contextLines = Some 0
                  includeDeclaration = Some true
                  includeInfo = None
                  cursor = None }
            )

        Assert.Equal("error", result["status"].GetValue<string>())
        Assert.Equal("InvalidArgument", result["errorKind"].GetValue<string>())
        Assert.Contains("not a directory", result["message"].GetValue<string>())
        Assert.Contains("fcs_find_symbol", result["message"].GetValue<string>())
    }

[<Fact>]
let ``fcs_find_symbol returns InvalidArgument error when path does not exist`` () : Task =
    task {
        let bridge = FcsBridge()
        let missing = Path.Combine(Path.GetTempPath(), $"does_not_exist_%O{Guid.NewGuid()}.fs")

        let! result =
            bridge.FindSymbol(
                { path = missing
                  text = None
                  projectPath = None
                  projectOptions = None
                  symbolQuery = "anySymbol"
                  exact = Some false
                  maxResults = Some 10
                  contextLines = Some 0
                  includeDeclaration = Some true
                  includeInfo = None
                  cursor = None }
            )

        Assert.Equal("error", result["status"].GetValue<string>())
        Assert.Equal("InvalidArgument", result["errorKind"].GetValue<string>())
        Assert.Contains("does not exist or is not readable", result["message"].GetValue<string>())
    }

[<Fact>]
let ``fcs_file_outline returns InvalidArgument error when path is a directory`` () : Task =
    task {
        let bridge = FcsBridge()
        let dir = Path.GetTempPath()

        let! result =
            bridge.FileOutline(
                { path = dir
                  text = None
                  projectPath = None
                  projectOptions = None
                  includePrivate = None
                  includeLocal = None
                  summaryOnly = None
                  maxResults = None }
            )

        Assert.Equal("error", result["status"].GetValue<string>())
        Assert.Equal("InvalidArgument", result["errorKind"].GetValue<string>())
        Assert.Contains("fcs_file_outline", result["message"].GetValue<string>())
    }

[<Fact>]
let ``fcs_file_symbols returns InvalidArgument error when path does not exist`` () : Task =
    task {
        let bridge = FcsBridge()
        let missing = Path.Combine(Path.GetTempPath(), $"does_not_exist_%O{Guid.NewGuid()}.fs")

        let! result =
            bridge.FileSymbols(
                { path = missing
                  text = None
                  projectPath = None
                  projectOptions = None
                  includeAllUses = None
                  maxResults = None }
            )

        Assert.Equal("error", result["status"].GetValue<string>())
        Assert.Equal("InvalidArgument", result["errorKind"].GetValue<string>())
        Assert.Contains("fcs_file_symbols", result["message"].GetValue<string>())
    }

// ─── Regression: validateSourcePath unsaved-buffer workflow (#77 VERIFY) ─────

[<Fact>]
let ``fcs_parse_and_check_file bypasses File.Exists gate when non-empty text is supplied`` () : Task =
    // Finding 1: a synthetic-buffer call (path does not exist on disk, text is supplied)
    // must NOT return InvalidArgument — FCS should use the supplied text.
    task {
        let bridge = FcsBridge()
        let syntheticPath = Path.Combine(Path.GetTempPath(), $"synthetic_%O{Guid.NewGuid()}.fs")

        let! result =
            bridge.ParseAndCheckFile(
                { path = syntheticPath
                  text = Some "module Foo\nlet x = 1"
                  projectPath = None
                  projectOptions = None }
            )

        // Must not return an InvalidArgument error due to the missing file.
        let status = (result["status"]).GetValue<string>()
        Assert.NotEqual<string>("error", status)
    }

[<Fact>]
let ``fcs_file_outline bypasses File.Exists gate when non-empty text is supplied`` () : Task =
    // Finding 1: directory rejection still fires even when text is supplied.
    task {
        let bridge = FcsBridge()
        let syntheticPath = Path.Combine(Path.GetTempPath(), $"synthetic_%O{Guid.NewGuid()}.fs")

        let! result =
            bridge.FileOutline(
                { path = syntheticPath
                  text = Some "module Bar\nlet y = 2"
                  projectPath = None
                  projectOptions = None
                  includePrivate = None
                  includeLocal = None
                  summaryOnly = None
                  maxResults = None }
            )

        let status = (result["status"]).GetValue<string>()
        Assert.NotEqual<string>("error", status)
    }

[<Fact>]
let ``fcs_parse_and_check_file accepts fsx and uses script inference`` () : Task =
    task {
        let bridge = FcsBridge()
        let scriptPath = Path.Combine(Path.GetTempPath(), $"fslangmcp_script_%O{Guid.NewGuid()}.fsx")

        try
            File.WriteAllText(scriptPath, "let answer = 42\n")

            let! result =
                bridge.ParseAndCheckFile(
                    { path = scriptPath
                      text = None
                      projectPath = None
                      projectOptions = None }
                )

            Assert.NotEqual<string>("error", result["status"].GetValue<string>())
            Assert.Equal("scriptInference", result["optionsSource"].GetValue<string>())
        finally
            if File.Exists scriptPath then
                File.Delete scriptPath
    }

[<Fact>]
let ``fcs_parse_and_check_file refreshes cached script options when load directives change`` () : Task =
    task {
        let bridge = FcsBridge()
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_script_refresh_%O{Guid.NewGuid()}")
        let scriptPath = Path.Combine(root, "Main.fsx")
        let loadedPath = Path.Combine(root, "Loaded.fsx")

        try
            Directory.CreateDirectory(root) |> ignore
            File.WriteAllText(scriptPath, "let answer = 42\n")
            File.WriteAllText(loadedPath, "module Loaded\nlet answer = 42\n")

            let args text =
                { path = scriptPath
                  text = text
                  projectPath = None
                  projectOptions = None }

            let! before = bridge.ParseAndCheckFile(args None)
            Assert.Equal("scriptInference", before["optionsSource"].GetValue<string>())

            let beforeSourceFiles =
                (before["projectSourceFiles"] :?> JsonArray)
                |> Seq.map (fun item -> item.GetValue<string>())
                |> Seq.toArray

            Assert.DoesNotContain(Path.GetFullPath(loadedPath), beforeSourceFiles)

            // ClearAnalysisCaches is what set_project uses. Script options may survive
            // only when their source (including #load/#r/#I directives) is unchanged.
            bridge.ClearAnalysisCaches()

            let updated = "#load \"Loaded.fsx\"\nopen Loaded\nlet fromLoad = answer\n"
            let! after = bridge.ParseAndCheckFile(args (Some updated))

            Assert.Equal("scriptInference", after["optionsSource"].GetValue<string>())

            let sourceFiles =
                (after["projectSourceFiles"] :?> JsonArray)
                |> Seq.map (fun item -> item.GetValue<string>())
                |> Seq.toArray

            Assert.Contains(Path.GetFullPath(loadedPath), sourceFiles)
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``fcs_file_outline still rejects a directory path even when text is supplied`` () : Task =
    // Finding 1: the directory guard must remain active even with a non-empty text buffer.
    task {
        let bridge = FcsBridge()
        let dir = Path.GetTempPath()

        let! result =
            bridge.FileOutline(
                { path = dir
                  text = Some "module Ignored"
                  projectPath = None
                  projectOptions = None
                  includePrivate = None
                  includeLocal = None
                  summaryOnly = None
                  maxResults = None }
            )

        Assert.Equal("error", result["status"].GetValue<string>())
        Assert.Equal("InvalidArgument", result["errorKind"].GetValue<string>())
    }

// ─── FindMemberUsages (#107) ──────────────────────────────────────────────────

let private styleProjectSource =
    String.concat
        "\n"
        [ "module Theme.Style"
          ""
          "type Style ="
          "    { fg: string }"
          ""
          "    member this.Foreground = this.fg"
          ""
          "    member this.GetForeground () = this.fg"
          ""
          "let private sample = { fg = \"blue\" }"
          ""
          "let a = sample.Foreground"
          ""
          "let b = sample.Foreground"
          ""
          "let c = sample.GetForeground ()" ]

[<Fact>]
let ``FindMemberUsages returns call sites for a record member`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_member_%s{runId}")
        let bridge = FcsBridge()

        try
            let sourcePath, projectPath =
                writeProjectWithSource tempRoot "ThemeStyle" styleProjectSource

            let! result =
                bridge.FindMemberUsages(
                    { typeName = "Style"
                      memberName = "Foreground"
                      path = Some sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      exact = Some true
                      maxResults = Some 100
                      cursor = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            // Definition + 2 usages — exact count depends on FCS reporting style,
            // but it must be > 0 and not include GetForeground sites.
            Assert.True(result["matchedCount"].GetValue<int>() >= 2)

            let uses = result["uses"] :?> JsonArray

            for use_ in uses do
                Assert.Equal("Foreground", (use_["symbol"]["displayName"]).GetValue<string>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``FindMemberUsages returns zero matches for unknown member`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_member_none_%s{runId}")
        let bridge = FcsBridge()

        try
            let sourcePath, projectPath =
                writeProjectWithSource tempRoot "ThemeStyle2" styleProjectSource

            let! result =
                bridge.FindMemberUsages(
                    { typeName = "Style"
                      memberName = "NonExistentMember"
                      path = Some sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      exact = Some true
                      maxResults = Some 100
                      cursor = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.Equal(0, result["matchedCount"].GetValue<int>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``FindMemberUsages distinguishes between members on the same type`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_member_two_%s{runId}")
        let bridge = FcsBridge()

        try
            let sourcePath, projectPath =
                writeProjectWithSource tempRoot "ThemeStyle3" styleProjectSource

            // Foreground (property) — used twice in source
            let! fgResult =
                bridge.FindMemberUsages(
                    { typeName = "Style"
                      memberName = "Foreground"
                      path = Some sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      exact = Some true
                      maxResults = Some 100
                      cursor = None }
                )

            // GetForeground (method) — used once
            let! getFgResult =
                bridge.FindMemberUsages(
                    { typeName = "Style"
                      memberName = "GetForeground"
                      path = Some sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      exact = Some true
                      maxResults = Some 100
                      cursor = None }
                )

            Assert.True(fgResult["matchedCount"].GetValue<int>() >= 2)
            Assert.True(getFgResult["matchedCount"].GetValue<int>() >= 1)

            // Crucially, asking for "Foreground" (exact) must NOT match GetForeground sites.
            // The two queries return disjoint use sets; no use in fgResult.uses can be GetForeground.
            let fgUses = fgResult["uses"] :?> JsonArray

            for use_ in fgUses do
                let displayName = (use_["symbol"]["displayName"]).GetValue<string>()
                Assert.NotEqual<string>("GetForeground", displayName)
                Assert.Equal("Foreground", displayName)
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``FindMemberUsages errors when neither path nor projectPath provided`` () : Task =
    task {
        let bridge = FcsBridge()

        let! ex =
            Assert.ThrowsAsync<ArgumentException>(fun () ->
                bridge.FindMemberUsages(
                    { typeName = "Style"
                      memberName = "Foreground"
                      path = None
                      text = None
                      projectPath = None
                      projectOptions = None
                      exact = Some true
                      maxResults = Some 10
                      cursor = None }
                ))

        Assert.Contains("projectPath", ex.Message)
    }

[<Fact>]
let ``FindMemberUsages paginates via cursor`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_member_paginate_%s{runId}")
        let bridge = FcsBridge()

        try
            let sourcePath, projectPath =
                writeProjectWithSource tempRoot "ThemeStylePage" styleProjectSource

            // Page size = 1; the fixture has at least 2 Foreground uses.
            let! page1 =
                bridge.FindMemberUsages(
                    { typeName = "Style"
                      memberName = "Foreground"
                      path = Some sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      exact = Some true
                      maxResults = Some 1
                      cursor = None }
                )

            Assert.Equal("succeeded", page1["status"].GetValue<string>())
            Assert.Equal(1, ((page1["uses"]) :?> JsonArray).Count)

            let nextCursor = page1["nextCursor"]
            Assert.NotNull(nextCursor)
            let cursorStr = nextCursor.GetValue<string>()
            Assert.False(System.String.IsNullOrWhiteSpace cursorStr)

            // Second page returns the remaining use(s).
            let! page2 =
                bridge.FindMemberUsages(
                    { typeName = "Style"
                      memberName = "Foreground"
                      path = Some sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      exact = Some true
                      maxResults = Some 1
                      cursor = Some cursorStr }
                )

            Assert.Equal("succeeded", page2["status"].GetValue<string>())
            Assert.True(((page2["uses"]) :?> JsonArray).Count >= 1)

            // The two pages return different use sites (different ranges).
            let getStart (page: JsonNode) =
                let u = ((page["uses"]) :?> JsonArray)[0]
                let r = u["range"]
                (r["startLine"].GetValue<int>(), r["startColumn"].GetValue<int>())

            Assert.NotEqual(getStart page1, getStart page2)
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``FindMemberUsages substring typeName does not false-match siblings sharing a prefix`` () : Task =
    // Regression for review note: with exact=false, typeName="Style" should NOT
    // match members declared on a *different* type whose DisplayName starts with
    // "Style" (e.g. StyleSheet). DisplayName matching is exact even when
    // exact=false; substring is only applied to FullName.
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_find_member_prefix_%s{runId}")
        let bridge = FcsBridge()

        let source =
            String.concat
                "\n"
                [ "module Theme.Mixed"
                  ""
                  "type Style ="
                  "    { fg: string }"
                  "    member this.Foreground = this.fg"
                  ""
                  "type StyleSheet ="
                  "    { rules: int }"
                  "    member this.Foreground = this.rules"
                  ""
                  "let s1 = { fg = \"x\" }"
                  "let s2 = { rules = 1 }"
                  ""
                  "let a = s1.Foreground"
                  "let b = s2.Foreground" ]

        try
            let sourcePath, projectPath =
                writeProjectWithSource tempRoot "ThemeMixed" source

            let! result =
                bridge.FindMemberUsages(
                    { typeName = "Style"
                      memberName = "Foreground"
                      path = Some sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      exact = Some false // substring mode — the dangerous one
                      maxResults = Some 100
                      cursor = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())

            // The s2.Foreground use is on StyleSheet, not Style. Querying with
            // typeName="Style" + exact=false should *not* pull in StyleSheet sites.
            //
            // FCS reports each use along with its symbol. We can't introspect the
            // declaring type from the JSON, so instead assert by sheer count: the
            // s1 fixture contributes 1 definition + 1 use = 2 matches; StyleSheet
            // (if leaked) would push this above. Combined with the previous test
            // verifying exact-match correctness, this guards the substring-typeName
            // regression flagged in review.
            let matched = result["matchedCount"].GetValue<int>()
            Assert.True(matched <= 3, $"expected ≤3 Style.Foreground matches, got {matched} (StyleSheet leakage)")
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── Accessibility surface in symbol JSON (#110) ──────────────────────────────

[<Fact>]
let ``symbol JSON exposes accessibility for private/internal/public members`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_acc_%s{runId}")
        let bridge = FcsBridge()

        let source =
            String.concat
                "\n"
                [ "module Theme.Access"
                  ""
                  "let publicValue = 1"
                  "let internal internalValue = 2"
                  "let private privateValue = 3" ]

        try
            let sourcePath, projectPath = writeProjectWithSource tempRoot "ThemeAcc" source

            let! result =
                bridge.FileSymbols(
                    { path = sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      includeAllUses = None
                      maxResults = Some 100 }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())

            let symbols = (result["symbols"]) :?> JsonArray

            let findAcc name =
                symbols
                |> Seq.tryPick (fun s ->
                    if (s["symbol"]["displayName"]).GetValue<string>() = name then
                        Some((s["symbol"]["accessibility"]).GetValue<string>())
                    else
                        None)

            Assert.Equal(Some "public", findAcc "publicValue")
            Assert.Equal(Some "internal", findAcc "internalValue")
            Assert.Equal(Some "private", findAcc "privateValue")
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── fcs_check_file (#109) ───────────────────────────────────────────────────

[<Fact>]
let ``CheckFile returns succeeded with errorCount=0 for a clean project`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_checkfile_ok_%s{runId}")
        let bridge = FcsBridge()

        try
            let sourcePath, projectPath = writeSimpleProject tempRoot "CheckOk" "value"

            let! result =
                bridge.CheckFile(
                    { path = sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.Equal(0, result["errorCount"].GetValue<int>())
            Assert.True(result["hasFullTypeCheckInfo"].GetValue<bool>())
            Assert.False(result["parseHadErrors"].GetValue<bool>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``CheckFile totalDiagnostics matches parseDiagnostics + checkDiagnostics`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_checkfile_shape_%s{runId}")
        let bridge = FcsBridge()

        try
            let sourcePath, projectPath = writeSimpleProject tempRoot "CheckShape" "value"

            let! result =
                bridge.CheckFile(
                    { path = sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None }
                )

            Assert.Equal(
                result["totalDiagnostics"].GetValue<int>(),
                ((result["parseDiagnostics"]) :?> JsonArray).Count
                + ((result["checkDiagnostics"]) :?> JsonArray).Count
            )
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// #190: errorCount used to be read back off the JSON `severity` field via
// JsonValue.TryGetValue<int>, but diagnosticToJson serializes severity as text (e.g.
// "Error") so the int read never matched — errorCount was silently 0 even with a real
// type error. This test would have failed before the fix.
[<Fact>]
let ``CheckFile reports errorCount>0 for a real type error, and totalDiagnostics = errorCount + warningCount + infoCount`` ()
    : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_checkfile_counts_%s{runId}")
        let bridge = FcsBridge()

        try
            let sourcePath, projectPath = writeSimpleProject tempRoot "CheckCounts" "value"
            File.WriteAllText(sourcePath, "module CheckCounts.Library\n\nlet value: int = \"oops\"\n")

            let! result =
                bridge.CheckFile(
                    { path = sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None }
                )

            Assert.True(result["errorCount"].GetValue<int>() > 0, "Expected the real type error to be counted")

            Assert.Equal(
                result["totalDiagnostics"].GetValue<int>(),
                result["errorCount"].GetValue<int>()
                + result["warningCount"].GetValue<int>()
                + result["infoCount"].GetValue<int>()
            )
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── fcs_type_at_position fuzzy (#111) ───────────────────────────────────────

[<Fact>]
let ``TypeAtPosition no_symbol includes lineText + surroundingLines for misalignment visibility`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_tap_nosym_%s{runId}")
        let bridge = FcsBridge()

        try
            let src =
                String.concat
                    "\n"
                    [ "module TestModule"
                      ""
                      "let aValue = 42"
                      ""
                      "let unrelated () = ()" ]

            let sourcePath, projectPath = writeProjectWithSource tempRoot "TapNoSym" src

            // line 1 (blank-ish) — no symbol at col 0
            let! result =
                bridge.TypeAtPosition(
                    { path = sourcePath
                      line = 1
                      character = 0
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      fuzzy = None }
                )

            Assert.Equal("no_symbol", result["status"].GetValue<string>())
            // The lineText must always be present so 1-based vs 0-based mistakes are visible.
            let lineText = result["lineText"].GetValue<string>()
            Assert.Equal("", lineText)
            // Pin the actual nearby source, not just the number of rows.
            let surrounding = result["surroundingLines"] :?> JsonArray
            Assert.Equal<int array>([| 0; 1; 2 |], surrounding |> Seq.map (fun row -> row["line"].GetValue<int>()) |> Seq.toArray)
            Assert.Equal<string array>(
                [| "module TestModule"; ""; "let aValue = 42" |],
                surrounding |> Seq.map (fun row -> row["text"].GetValue<string>()) |> Seq.toArray)
            // fuzzy flag echoed back
            Assert.False(result["fuzzy"].GetValue<bool>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Theory>]
[<InlineData(false, 8, 8, false)>]
[<InlineData(true, 8, 8, false)>]
[<InlineData(true, 15, 10, true)>]
let ``TypeAtPosition resolves the known symbol and distinguishes exact from fuzzy hits``
    (fuzzy: bool, character: int, resolvedCharacter: int, snapped: bool) : Task =
    task {
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_tap_%O{Guid.NewGuid()}")
        let bridge = FcsBridge()

        try
            let sourcePath, projectPath =
                writeProjectWithSource tempRoot "TapKnown" "module M\n\nlet aValue = 42\n"
            let args =
                { path = sourcePath; line = 2; character = character; text = None
                  projectPath = Some projectPath; projectOptions = None; fuzzy = Some fuzzy }

            if snapped then
                // Column 15 is outside the line, but the identifier end at 10 is
                // exactly within the documented five-column search radius.
                let! exactMiss = bridge.TypeAtPosition({ args with fuzzy = Some false })
                Assert.Equal("no_symbol", exactMiss["status"].GetValue<string>())

            let! result = bridge.TypeAtPosition(args)
            Assert.Equal("ok", result["status"].GetValue<string>())
            Assert.Equal("aValue", result["symbolName"].GetValue<string>())
            Assert.Equal("M.aValue", result["fullName"].GetValue<string>())
            Assert.Equal("val aValue: int", result["typeString"].GetValue<string>())
            Assert.Equal(snapped, result["fuzzySnap"].GetValue<bool>())
            Assert.Equal(2, result["resolvedLine"].GetValue<int>())
            Assert.Equal(resolvedCharacter, result["resolvedCharacter"].GetValue<int>())
        finally
            if Directory.Exists tempRoot then Directory.Delete(tempRoot, true)
    }

[<Theory>]
[<InlineData(16)>]
[<InlineData(25)>]
let ``TypeAtPosition fuzzy search does not invent a hit beyond its radius`` (character: int) : Task =
    task {
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_tap_far_%O{Guid.NewGuid()}")
        try
            let sourcePath, projectPath =
                writeProjectWithSource tempRoot "TapFar" "module M\n\nlet aValue = 42\n"
            let! result = FcsBridge().TypeAtPosition(
                { path = sourcePath; line = 2; character = character; text = None
                  projectPath = Some projectPath; projectOptions = None; fuzzy = Some true })
            Assert.Equal("no_symbol", result["status"].GetValue<string>())
            Assert.True(result["fuzzy"].GetValue<bool>())
            Assert.Equal("let aValue = 42", result["lineText"].GetValue<string>())
            Assert.Null(result["symbolName"])
        finally
            if Directory.Exists tempRoot then Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``SymbolAtWord resolves the active public tool path from an unsaved buffer`` () : Task =
    task {
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_symbol_buffer_%O{Guid.NewGuid()}")
        try
            let sourcePath, projectPath =
                writeProjectWithSource tempRoot "SymbolBuffer" "module M\n\nlet aValue = 42\n"
            let bridge = FcsBridge()
            let args : FcsSymbolAtWordArgs =
                { path = sourcePath; line = 2; word = Some "aValue"; occurrence = None
                  text = None; projectPath = Some projectPath; projectOptions = None
                  includeDocumentation = Some false }
            let! disk = bridge.SymbolAtWord(args)
            Assert.Equal("ok", disk["status"].GetValue<string>())
            Assert.Equal("M.aValue", disk["fullName"].GetValue<string>())
            Assert.Equal("val aValue: int", disk["typeString"].GetValue<string>())

            let buffer = "module M\n\nlet aValue = \"unsaved\"\n"
            let! unsaved = bridge.SymbolAtWord({ args with text = Some buffer })
            Assert.Equal("ok", unsaved["status"].GetValue<string>())
            Assert.Equal("aValue", unsaved["symbolName"].GetValue<string>())
            Assert.Equal("M.aValue", unsaved["fullName"].GetValue<string>())
            Assert.Equal("val aValue: string", unsaved["typeString"].GetValue<string>())
            Assert.Equal("module M\n\nlet aValue = 42\n", File.ReadAllText(sourcePath))

            let! restored = bridge.SymbolAtWord(args)
            Assert.Equal("ok", restored["status"].GetValue<string>())
            Assert.Equal("val aValue: int", restored["typeString"].GetValue<string>())
        finally
            if Directory.Exists tempRoot then Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``script ownership timeout preserves standalone inference but never downgrades a known compile item`` () : Task =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_script_owner_{Guid.NewGuid():N}")
        try
            let _, project = writeSimpleProject root "Owner" "value"
            let compiled = Path.Combine(root, "Compiled.fsx")
            let standalone = Path.Combine(root, "Standalone.fsx")
            for path in [ compiled; standalone ] do
                File.WriteAllText(path, "module Script\nlet answer = 42\n")
            let projectXml = File.ReadAllText(project)
            File.WriteAllText(project, projectXml.Replace("</ItemGroup>", """<Compile Include="../Compiled.fsx" /></ItemGroup>"""))

            let bridge =
                FcsBridge(projectOptionsCacheValidationBeforeComputeOverride = fun _ ->
                    raise (TimeoutException("selected project refresh")))
            let query path explicitProject token =
                bridge.SymbolAtWord(
                    { path = path; line = 1; word = Some "answer"; occurrence = None
                      text = None; projectPath = explicitProject; projectOptions = None
                      includeDocumentation = Some false },
                    selectedProject = (project, token))
            let! seeded = query compiled None CancellationToken.None
            Assert.Equal("ionide-proj-info", seeded["optionsSource"].GetValue<string>())
            let! result = query standalone None CancellationToken.None
            Assert.Equal("ok", result["status"].GetValue<string>())
            Assert.Equal("scriptInference", result["optionsSource"].GetValue<string>())
            for path, explicitProject in [ compiled, None; standalone, Some project ] do
                let! failure =
                    Assert.ThrowsAsync<TimeoutException>(fun () -> query path explicitProject CancellationToken.None :> Task)
                Assert.Equal("selected project refresh", failure.Message)
            let! _ = Assert.ThrowsAnyAsync<OperationCanceledException>(fun () -> query standalone None (CancellationToken(true)) :> Task)
            ()
        finally
            if Directory.Exists root then Directory.Delete(root, true)
    }

// ─── fcs_signature_help ─────────────────────────────────────────────────────

[<Fact>]
let ``SignatureHelp resolves instance overloads using UTF-16 coordinates`` () : Task =
    task {
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_signature_{Guid.NewGuid()}")

        try
            let call = "let value = \"🙂\".IndexOf(\"x\")"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "Signatures" $"module M\n{call}\n"

            let! result =
                FcsBridge().SignatureHelp(
                    { path = sourcePath
                      line = 1
                      character = call.IndexOf('(')
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None }
                )

            Assert.Equal("ok", result["status"].GetValue<string>())
            let overloads = result["overloads"] :?> JsonArray

            Assert.All(overloads, fun row ->
                Assert.StartsWith("IndexOf(", row["signature"].GetValue<string>())
                Assert.Equal("Microsoft.FSharp.Core.int", row["returnType"].GetValue<string>()))

            let singleParameterTypes =
                overloads
                |> Seq.choose (fun row ->
                    let parameters = row["parameters"] :?> JsonArray

                    if parameters.Count = 1 then
                        let parameter = parameters[0]
                        Some(parameter["type"].GetValue<string>())
                    else
                        None)
                |> Set.ofSeq

            Assert.Contains("Microsoft.FSharp.Core.char", singleParameterTypes)
            Assert.Contains("Microsoft.FSharp.Core.string", singleParameterTypes)
        finally
            if Directory.Exists tempRoot then Directory.Delete(tempRoot, true)
    }

[<Theory>]
[<InlineData(0, 0, "no_overloads")>]
[<InlineData(0, 1, "invalid_args")>]
[<InlineData(1, 0, "invalid_args")>]
let ``SignatureHelp validates coordinates against an empty unsaved buffer`` line character expectedStatus : Task =
    task {
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_signature_empty_{Guid.NewGuid()}")

        try
            let sourcePath, projectPath = writeProjectWithSource tempRoot "Signatures" "module M\nlet value = 42\n"

            let! result =
                FcsBridge().SignatureHelp(
                    { path = sourcePath
                      line = line
                      character = character
                      text = Some ""
                      projectPath = Some projectPath
                      projectOptions = None }
                )

            Assert.Equal<string>(expectedStatus, result["status"].GetValue<string>())
        finally
            if Directory.Exists tempRoot then Directory.Delete(tempRoot, true)
    }

// ─── fcs_validate_snippet (#112) ─────────────────────────────────────────────

[<Fact>]
let ``ValidateSnippet returns succeeded with errorCount=0 for a valid trivial snippet`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.ValidateSnippet(
                { content = "module FsLangMcp.SnippetValidationOk\n\nlet x = 1 + 2\n"
                  mode = Some "fs"
                  projectPath = Some projectPath }
            )

        Assert.Equal("succeeded", result["status"].GetValue<string>())
        Assert.Equal(0, result["errorCount"].GetValue<int>())
        Assert.Equal("fs", result["mode"].GetValue<string>())
    }

[<Fact>]
let ``ValidateSnippet flags a type error in the snippet`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.ValidateSnippet(
                { content = "module FsLangMcp.SnippetValidationBad\n\nlet x: int = \"not an int\"\n"
                  mode = Some "fs"
                  projectPath = Some projectPath }
            )

        // We don't require status="aborted" — type errors typically yield status="succeeded"
        // with errorCount>0 (parse OK, check populated diagnostics).
        Assert.True(result["errorCount"].GetValue<int>() > 0, "Expected at least one error diagnostic")
        Assert.True(result["totalDiagnostics"].GetValue<int>() > 0)

        // #190: infoCount closes totalDiagnostics = errorCount + warningCount + infoCount.
        Assert.Equal(
            result["totalDiagnostics"].GetValue<int>(),
            result["errorCount"].GetValue<int>()
            + result["warningCount"].GetValue<int>()
            + result["infoCount"].GetValue<int>()
        )
    }

[<Fact>]
let ``ValidateSnippet rejects unknown mode`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.ValidateSnippet(
                { content = "module M\nlet x = 1\n"
                  mode = Some "garbage"
                  projectPath = Some projectPath }
            )

        Assert.Equal("invalid_args", result["status"].GetValue<string>())
    }

[<Fact>]
let ``ValidateSnippet requires projectPath`` () : Task =
    task {
        let bridge = FcsBridge()

        let! result =
            bridge.ValidateSnippet(
                { content = "module M\nlet x = 1\n"
                  mode = None
                  projectPath = None }
            )

        Assert.Equal("invalid_args", result["status"].GetValue<string>())
    }

[<Fact>]
let ``ValidateSnippet cleans up the temp file after running`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let ownedRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_snippet_test_{Guid.NewGuid():N}")
        let bridge = FcsBridge(snippetTempDirectoryOverride = ownedRoot)

        try
            let! _ =
                bridge.ValidateSnippet(
                    { content = "module M\nlet x = 1\n"
                      mode = Some "fs"
                      projectPath = Some projectPath }
                )

            Assert.Empty(Directory.GetFiles(ownedRoot))
        finally
            TestRunTrace.deleteOwnedDirectory "ValidateSnippet cleanup test" ownedRoot
    }

// ─── fcs_referenced_symbols + fcs_nuget_types (#113) ─────────────────────────

[<Fact>]
let ``ReferencedSymbols finds known framework type System.IO.File`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.ReferencedSymbols(
                { query = "System.IO.File"
                  projectPath = Some projectPath
                  includeNonPublic = None
                  maxResults = Some 50
                  cursor = None }
            )

        Assert.Equal("ok", result["status"].GetValue<string>())
        let resultsArray = result["results"] :?> JsonArray
        Assert.True(resultsArray.Count > 0, "Expected at least one match for System.IO.File")

        // First match should have an accessibility of "public" (default filter is public-only).
        let firstNode = resultsArray[0]
        let firstAcc = firstNode["accessibility"].GetValue<string>()
        Assert.Contains(firstAcc, [ "public"; "unknown" ])
    }

[<Fact>]
let ``ReferencedSymbols returns invalid_args for empty query`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.ReferencedSymbols(
                { query = "   "
                  projectPath = Some projectPath
                  includeNonPublic = None
                  maxResults = None
                  cursor = None }
            )

        Assert.Equal("invalid_args", result["status"].GetValue<string>())
        Assert.Contains("query", (result["message"].GetValue<string>()).ToLowerInvariant())
    }

[<Fact>]
let ``ReferencedSymbols returns invalid_args when projectPath is None`` () : Task =
    task {
        let bridge = FcsBridge()

        let! result =
            bridge.ReferencedSymbols(
                { query = "Anything"
                  projectPath = None
                  includeNonPublic = None
                  maxResults = None
                  cursor = None }
            )

        Assert.Equal("invalid_args", result["status"].GetValue<string>())
        Assert.Contains("projectpath", (result["message"].GetValue<string>()).ToLowerInvariant())
    }

[<Fact>]
let ``NugetTypes enumerates types from a known framework assembly`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.NugetTypes(
                { packageId = "FSharp.Core"
                  projectPath = Some projectPath
                  includeNonPublic = None
                  maxResults = Some 50
                  cursor = None }
            )

        Assert.Equal("ok", result["status"].GetValue<string>())
        let matched = (result["matchedAssemblies"] :?> JsonArray)
        Assert.True(matched.Count > 0, "Expected FSharp.Core to match at least one assembly")
        let resultsArray = result["results"] :?> JsonArray
        Assert.True(resultsArray.Count > 0, "Expected non-empty type list from FSharp.Core")
    }

[<Fact>]
let ``NugetTypes returns empty results + zero matched assemblies for an unknown package`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.NugetTypes(
                { packageId = "Definitely.Not.A.Real.Package.zzz9999"
                  projectPath = Some projectPath
                  includeNonPublic = None
                  maxResults = Some 10
                  cursor = None }
            )

        Assert.Equal("ok", result["status"].GetValue<string>())
        Assert.Equal(0, (result["matchedAssemblies"] :?> JsonArray).Count)
        Assert.Equal(0, (result["results"] :?> JsonArray).Count)
    }

[<Fact>]
let ``NugetTypes returns invalid_args for empty packageId`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.NugetTypes(
                { packageId = ""
                  projectPath = Some projectPath
                  includeNonPublic = None
                  maxResults = None
                  cursor = None }
            )

        Assert.Equal("invalid_args", result["status"].GetValue<string>())
        Assert.Contains("packageid", (result["message"].GetValue<string>()).ToLowerInvariant())
    }

[<Fact>]
let ``NugetTypes returns invalid_args when projectPath is None`` () : Task =
    task {
        let bridge = FcsBridge()

        let! result =
            bridge.NugetTypes(
                { packageId = "FSharp.Core"
                  projectPath = None
                  includeNonPublic = None
                  maxResults = None
                  cursor = None }
            )

        Assert.Equal("invalid_args", result["status"].GetValue<string>())
    }

[<Fact>]
let ``NugetTypes does not match System.* assemblies for packageId='System'`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.NugetTypes(
                { packageId = "System"
                  projectPath = Some projectPath
                  includeNonPublic = None
                  maxResults = Some 10
                  cursor = None }
            )

        // Strict dotted-segment match: 'System' must match the *exact* assembly named
        // 'System' (if loaded) but NOT every System.Foo.Bar assembly. We expect either
        // an empty list (current netN.0 typically loads no plain 'System' assembly) or
        // exactly one match — not the dozens you'd see under reverse-prefix matching.
        let matched = result["matchedAssemblies"] :?> JsonArray
        Assert.True(matched.Count <= 1, $"Expected at most 1 'System' assembly, got %d{matched.Count}")
    }

// ─── fcs_nuget_members (#125) ─────────────────────────────────────────────────

[<Fact>]
let ``NugetMembers enumerates members from FSharp.Core FSharpList`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.NugetMembers(
                { packageId = "FSharp.Core"
                  typeName = "FSharpList"
                  projectPath = Some projectPath
                  includeNonPublic = None
                  maxResults = Some 100
                  cursor = None }
            )

        Assert.Equal("ok", result["status"].GetValue<string>())
        let matchedTypes = result["matchedTypes"] :?> JsonArray
        Assert.True(matchedTypes.Count > 0, "Expected FSharpList to match at least one type in FSharp.Core")
        let results = result["results"] :?> JsonArray
        Assert.True(results.Count > 0, "Expected non-empty member list for FSharpList")

        // Every entry must have the required shape fields
        for item in results do
            Assert.NotNull(item["name"])
            Assert.NotNull(item["kind"])
            Assert.NotNull(item["signature"])
            Assert.NotNull(item["accessibility"])
            Assert.NotNull(item["isObsolete"])
            // signature must be a non-empty string
            let signature = item["signature"].GetValue<string>()
            let memberName = item["name"]
            Assert.False(String.IsNullOrWhiteSpace signature, $"Member {memberName} must have a non-empty signature")
    }

[<Fact>]
let ``NugetMembers surfaces multiple entries including union cases for FSharpOption`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.NugetMembers(
                { packageId = "FSharp.Core"
                  typeName = "FSharpOption"
                  projectPath = Some projectPath
                  includeNonPublic = None
                  maxResults = Some 100
                  cursor = None }
            )

        Assert.Equal("ok", result["status"].GetValue<string>())
        let matchedTypes = result["matchedTypes"] :?> JsonArray
        Assert.True(matchedTypes.Count > 0, "Expected FSharpOption to match at least one type in FSharp.Core")

        let results = result["results"] :?> JsonArray
        // FSharpOption has union cases (Some, None) plus instance members (IsNone, IsSome, Value)
        let unionCases =
            results
            |> Seq.filter (fun entry -> entry["kind"].GetValue<string>() = "union-case")
            |> Seq.map (fun entry -> entry["name"].GetValue<string>())
            |> Set.ofSeq
        Assert.Equal<Set<string>>(set [ "Some"; "None" ], unionCases)

        // Overloads: if there are multiple entries sharing the same name, they must have distinct signatures
        let byName =
            results
            |> Seq.cast<JsonNode>
            |> Seq.groupBy (fun e -> e["name"].GetValue<string>())
            |> Seq.filter (fun (_, grp) -> Seq.length grp > 1)

        for (name, grp) in byName do
            let sigs = grp |> Seq.map (fun e -> e["signature"].GetValue<string>()) |> Seq.toList
            let distinct = sigs |> List.distinct
            let joined = String.concat "; " sigs
            Assert.True(
                distinct.Length = sigs.Length,
                $"Overloads of '{name}' must have distinct signatures; got duplicates: {joined}")
    }

[<Fact>]
let ``NugetMembers returns empty matchedTypes for unknown type name`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.NugetMembers(
                { packageId = "FSharp.Core"
                  typeName = "ThereIsNoTypeWithThisNameXyz9999"
                  projectPath = Some projectPath
                  includeNonPublic = None
                  maxResults = Some 10
                  cursor = None }
            )

        Assert.Equal("ok", result["status"].GetValue<string>())
        Assert.Equal(0, (result["matchedTypes"] :?> JsonArray).Count)
        Assert.Equal(0, (result["results"] :?> JsonArray).Count)
    }

[<Fact>]
let ``NugetMembers returns invalid_args for empty packageId`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.NugetMembers(
                { packageId = ""
                  typeName = "FSharpList"
                  projectPath = Some projectPath
                  includeNonPublic = None
                  maxResults = None
                  cursor = None }
            )

        Assert.Equal("invalid_args", result["status"].GetValue<string>())
        Assert.Contains("packageid", (result["message"].GetValue<string>()).ToLowerInvariant())
    }

[<Fact>]
let ``NugetMembers returns invalid_args for empty typeName`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.NugetMembers(
                { packageId = "FSharp.Core"
                  typeName = "   "
                  projectPath = Some projectPath
                  includeNonPublic = None
                  maxResults = None
                  cursor = None }
            )

        Assert.Equal("invalid_args", result["status"].GetValue<string>())
        Assert.Contains("typename", (result["message"].GetValue<string>()).ToLowerInvariant())
    }

[<Fact>]
let ``NugetMembers returns invalid_args when projectPath is None`` () : Task =
    task {
        let bridge = FcsBridge()

        let! result =
            bridge.NugetMembers(
                { packageId = "FSharp.Core"
                  typeName = "FSharpList"
                  projectPath = None
                  includeNonPublic = None
                  maxResults = None
                  cursor = None }
            )

        Assert.Equal("invalid_args", result["status"].GetValue<string>())
        Assert.Contains("projectpath", (result["message"].GetValue<string>()).ToLowerInvariant())
    }

// ─── fcs_make_internal_visible (#118) ────────────────────────────────────────

[<Fact>]
let ``MakeInternalVisible drops 'private' from a let binding`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_miv_let_%s{runId}")
        let bridge = FcsBridge()

        try
            // line 0: module ...
            // line 1: (blank)
            // line 2: let private foo = 1
            let src = "module MivLet.Library\n\nlet private foo = 1\n"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "MivLet" src

            // Position the cursor on "foo" — character 12 = 'f' in "let private foo = 1".
            // 0..3 "let ", 4..10 "private", 11 " ", 12 "f"
            let! result =
                bridge.MakeInternalVisible(
                    { path = sourcePath
                      line = 2
                      character = 12
                      text = None
                      projectPath = Some projectPath }
                )

            Assert.Equal("ok", result["status"].GetValue<string>())
            let preview = result["appliedPreview"].GetValue<string>()
            Assert.Equal("let foo = 1", preview)

            let edits = result["edits"] :?> JsonArray
            Assert.Equal(1, edits.Count)
            let editEntry = edits[0]
            let range = editEntry["range"]
            // The removed span is the leading space + "private" (8 chars: " private").
            Assert.Equal(3, range["startColumn"].GetValue<int>())
            Assert.Equal(11, range["endColumn"].GetValue<int>())
            Assert.Equal(2, range["startLine"].GetValue<int>())
            Assert.Equal(2, range["endLine"].GetValue<int>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``MakeInternalVisible drops 'private' from a let rec binding`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_miv_letrec_%s{runId}")
        let bridge = FcsBridge()

        try
            // line 2: let rec private go n = if n = 0 then 0 else go (n - 1)
            let src = "module MivLetRec.Library\n\nlet rec private go n = if n = 0 then 0 else go (n - 1)\n"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "MivLetRec" src

            // character 16 = 'g' in "let rec private go" — 0..3 "let ", 4..6 "rec", 7 " ", 8..14 "private", 15 " ", 16 "g"
            let! result =
                bridge.MakeInternalVisible(
                    { path = sourcePath
                      line = 2
                      character = 16
                      text = None
                      projectPath = Some projectPath }
                )

            Assert.Equal("ok", result["status"].GetValue<string>())
            let preview = result["appliedPreview"].GetValue<string>()
            Assert.Contains("let rec go", preview)
            Assert.DoesNotContain("private", preview)
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``MakeInternalVisible returns no_action when line has no 'private' modifier`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_miv_nopriv_%s{runId}")
        let bridge = FcsBridge()

        try
            let src = "module MivNoPriv.Library\n\nlet foo = 1\n"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "MivNoPriv" src

            let! result =
                bridge.MakeInternalVisible(
                    { path = sourcePath
                      line = 2
                      character = 4
                      text = None
                      projectPath = Some projectPath }
                )

            Assert.Equal("no_action", result["status"].GetValue<string>())
            Assert.Contains("No `private` modifier", result["reason"].GetValue<string>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``MakeInternalVisible returns no_action when position has no symbol`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_miv_nosym_%s{runId}")
        let bridge = FcsBridge()

        try
            // Cursor on an empty line — no symbol present.
            let src = "module MivNoSym.Library\n\n\nlet private foo = 1\n"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "MivNoSym" src

            let! result =
                bridge.MakeInternalVisible(
                    { path = sourcePath
                      line = 2 // the blank line
                      character = 0
                      text = None
                      projectPath = Some projectPath }
                )

            Assert.Equal("no_action", result["status"].GetValue<string>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``MakeInternalVisible handles attribute prefix on the same line`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_miv_attr_%s{runId}")
        let bridge = FcsBridge()

        try
            // The very pattern used by FsLangMcp's own xunit fixtures.
            let src = "module MivAttr.Library\n\n[<System.Obsolete>] let private foo = 1\n"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "MivAttr" src

            // character anywhere on the `let private foo = 1` part — pick a column
            // far enough right to be safely past the attribute block.
            let! result =
                bridge.MakeInternalVisible(
                    { path = sourcePath
                      line = 2
                      character = 35
                      text = None
                      projectPath = Some projectPath }
                )

            Assert.Equal("ok", result["status"].GetValue<string>())
            let preview = result["appliedPreview"].GetValue<string>()
            Assert.DoesNotContain("private", preview)
            Assert.Contains("[<System.Obsolete>]", preview)
            Assert.Contains("let foo = 1", preview)
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``MakeInternalVisible does not match the 'privately' identifier`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_miv_boundary_%s{runId}")
        let bridge = FcsBridge()

        try
            // "privately" should NOT trip the " private" token boundary check.
            let src = "module MivBoundary.Library\n\nlet privately = 1\n"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "MivBoundary" src

            let! result =
                bridge.MakeInternalVisible(
                    { path = sourcePath
                      line = 2
                      character = 5
                      text = None
                      projectPath = Some projectPath }
                )

            Assert.Equal("no_action", result["status"].GetValue<string>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── should-1: FindPrivateSpan must not strip 'private' from string literals ──

[<Fact>]
let ``MakeInternalVisible does not strip 'private' from inside a string literal`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_miv_strlit_%s{runId}")
        let bridge = FcsBridge()

        try
            // The word " private" appears inside a string literal on the let binding
            // line. FindPrivateSpan must reject this match and return no_action.
            let src = "module MivStrLit.Library\n\nlet msg = \"before private after\"\n"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "MivStrLit" src

            // Position cursor on the `let` keyword (column 0).
            let! result =
                bridge.MakeInternalVisible(
                    { path = sourcePath
                      line = 2
                      character = 0
                      text = None
                      projectPath = Some projectPath }
                )

            Assert.Equal("no_action", result["status"].GetValue<string>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── should-1 (verbatim string): FindPrivateSpan must not corrupt verbatim literals ──

[<Fact>]
let ``MakeInternalVisible does not strip private from inside a verbatim string`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_miv_verbatim_%s{runId}")
        let bridge = FcsBridge()

        try
            // The fixture uses a literal " private" (space-then-private) inside the
            // verbatim string so that IndexOf(" private") returns a non-(-1) position,
            // forcing PositionIsUnsafe to traverse state-2 and confirm the position is
            // inside the verbatim literal. The previous @"C:\private\path" fixture had
            // no space before "private", so IndexOf returned -1 and the test passed for
            // the wrong reason (short-circuit before state-2 was ever reached).
            let src = "module M\n\nlet x = @\"hello private world\"\n"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "MivVerbatim" src

            let! result =
                bridge.MakeInternalVisible(
                    { path = sourcePath
                      line = 2
                      character = 0
                      text = None
                      projectPath = Some projectPath }
                )

            Assert.Equal("no_action", result["status"].GetValue<string>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── should-1 (triple-quoted string): FindPrivateSpan must not corrupt triple literals ──

[<Fact>]
let ``MakeInternalVisible does not strip private from inside a triple-quoted string`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_miv_triple_%s{runId}")
        let bridge = FcsBridge()

        try
            // Triple-quoted string contains the word "private" — must not be stripped.
            let src = "module M\n\nlet s = \"\"\"contains private\"\"\"\n"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "MivTriple" src

            let! result =
                bridge.MakeInternalVisible(
                    { path = sourcePath
                      line = 2
                      character = 0
                      text = None
                      projectPath = Some projectPath }
                )

            Assert.Equal("no_action", result["status"].GetValue<string>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── should-1 (verbatim doubled-quote escape): "" inside @"..." must not end the literal ──

[<Fact>]
let ``MakeInternalVisible handles doubled-quote escape inside verbatim string`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_miv_vbat2_%s{runId}")
        let bridge = FcsBridge()

        try
            // Verbatim literal that contains a doubled quote (the F# way to embed " in @"...")
            // followed by " private " — the inner " private " is INSIDE the same verbatim string
            // because "" is the verbatim escape, not a close+reopen.
            let src = "module M\n\nlet s = @\"prefix\"\" private inner\"\n"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "MivVbat2" src

            let! result =
                bridge.MakeInternalVisible(
                    { path = sourcePath
                      line = 2
                      character = 8
                      text = None
                      projectPath = Some projectPath }
                )

            Assert.Equal("no_action", result["status"].GetValue<string>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── should-2 (block comment): PositionIsUnsafe must skip (* ... *) regions ────

[<Fact>]
let ``MakeInternalVisible does not strip private from inside a block comment`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_miv_blk_%s{runId}")
        let bridge = FcsBridge()

        try
            // The " private" inside the block comment must not be stripped.
            let src = "module M\n\n(* let private commented = 1 *) let other = 1\n"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "MivBlk" src

            let! result =
                bridge.MakeInternalVisible(
                    { path = sourcePath
                      line = 2
                      character = 0
                      text = None
                      projectPath = Some projectPath }
                )

            Assert.Equal("no_action", result["status"].GetValue<string>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``MakeInternalVisible refuses to edit when unclosed block-comment opener precedes private`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_miv_blkopen_%s{runId}")
        let bridge = FcsBridge()

        try
            // The (* opener appears BEFORE " private" with no closing *) on the same
            // line — PositionIsUnsafe sets past=true (conservative refusal) because
            // depth > 0 when the scan window ends.
            let src = "module M\n\nlet x = 1 (* let private foo = 1\n"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "MivBlkOpen" src

            // Cursor at line=2, character=0
            let! result =
                bridge.MakeInternalVisible(
                    { path = sourcePath
                      line = 2
                      character = 0
                      text = None
                      projectPath = Some projectPath }
                )

            Assert.Equal("no_action", result["status"].GetValue<string>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── should-2 (block comment, post-comment binding): pos AFTER closed block comment must be editable ──

[<Fact>]
let ``MakeInternalVisible strips private from a binding that follows a closed block comment on the same line`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_miv_postblock_%s{runId}")
        let bridge = FcsBridge()

        try
            // Closed block comment BEFORE a real `let private foo` on the same line.
            // The tool MUST strip private from the real declaration, not refuse.
            let src = "module MivPostBlock.Library\n\n(* doc *) let private foo = 1\n"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "MivPostBlock" src

            // Cursor on `foo` — after the block comment + "let private ".
            // Pos: 0..8 "(* doc *)", 9 " ", 10..12 "let", 13 " ", 14..20 "private", 21 " ", 22 "f"
            let! result =
                bridge.MakeInternalVisible(
                    { path = sourcePath
                      line = 2
                      character = 22
                      text = None
                      projectPath = Some projectPath }
                )

            Assert.Equal("ok", result["status"].GetValue<string>())
            let preview = result["appliedPreview"].GetValue<string>()
            Assert.Contains("(* doc *)", preview)
            Assert.DoesNotContain("private", preview)
            Assert.Contains("let foo = 1", preview)
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── should-2: PositionIsUnsafe must not treat // inside a string as a line comment ──

[<Fact>]
let ``MakeInternalVisible ignores // inside a string literal and strips private after the URL`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_miv_url_%s{runId}")
        let bridge = FcsBridge()

        try
            // The old commentStart = IndexOf("//") would have cut off at the "http://",
            // making the whole "let private bar" line unreachable.
            let src = "module M\n\nlet url = \"http://x.com\"\nlet private bar = 1\n"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "MivUrl" src

            // Cursor on line 3 (0-based), character 12 = 'b' in "let private bar"
            // 0..2 "let", 3 " ", 4..10 "private", 11 " ", 12 "b"
            let! result =
                bridge.MakeInternalVisible(
                    { path = sourcePath
                      line = 3
                      character = 12
                      text = None
                      projectPath = Some projectPath }
                )

            Assert.Equal("ok", result["status"].GetValue<string>())
            let preview = result["appliedPreview"].GetValue<string>()
            Assert.Contains("let bar = 1", preview)
            Assert.DoesNotContain("private", preview)
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── should-4: FindPrivateSpan must recognise the 'and' keyword ──────────────

[<Fact>]
let ``MakeInternalVisible strips 'private' from an 'and' binding in a mutual recursion`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_miv_and_%s{runId}")
        let bridge = FcsBridge()

        try
            // Two mutually recursive bindings; the second uses `and private bar`.
            // Cursor is placed on line 1 (the `and private bar` line).
            let src = "module MivAnd.Library\n\nlet rec foo = 1\nand private bar = 2\n"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "MivAnd" src

            // Line 3 (0-based), column 12 = 'b' in "and private bar"
            // 0..2 "and", 3 " ", 4..10 "private", 11 " ", 12 "b"
            let! result =
                bridge.MakeInternalVisible(
                    { path = sourcePath
                      line = 3
                      character = 12
                      text = None
                      projectPath = Some projectPath }
                )

            Assert.Equal("ok", result["status"].GetValue<string>())
            let preview = result["appliedPreview"].GetValue<string>()
            Assert.Contains("and bar", preview)
            Assert.DoesNotContain("private", preview)
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── fcs_find_symbol projectDiagnostics scoping (#116) ───────────────────────

[<Fact>]
let ``FindSymbol projectDiagnostics is scoped to matched files`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_fs_scope_%s{runId}")
        let bridge = FcsBridge()

        try
            // Two-file project. SymbolA exists only in fileA; fileB is unrelated.
            let dir = Path.Combine(tempRoot, "FsScope")
            Directory.CreateDirectory(dir) |> ignore
            let fileAPath = Path.Combine(dir, "LibA.fs")
            let fileBPath = Path.Combine(dir, "LibB.fs")
            File.WriteAllText(fileAPath, "module FsScope.LibA\n\nlet symbolA = 1\n")
            File.WriteAllText(fileBPath, "module FsScope.LibB\n\nlet symbolB = 2\n")

            let projectPath = Path.Combine(dir, "FsScope.fsproj")

            File.WriteAllText(
                projectPath,
                String.concat
                    Environment.NewLine
                    [ "<Project Sdk=\"Microsoft.NET.Sdk\">"
                      "  <PropertyGroup>"
                      "    <TargetFramework>net10.0</TargetFramework>"
                      "  </PropertyGroup>"
                      "  <ItemGroup>"
                      "    <Compile Include=\"LibA.fs\" />"
                      "    <Compile Include=\"LibB.fs\" />"
                      "  </ItemGroup>"
                      "</Project>" ]
            )

            let! result =
                bridge.FindSymbol(
                    { path = fileAPath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      symbolQuery = "symbolA"
                      exact = Some true
                      maxResults = Some 10
                      contextLines = Some 0
                      includeDeclaration = Some true
                      includeInfo = None
                      cursor = None }
            )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.Equal("matched-files", result["projectDiagnosticsScope"].GetValue<string>())
            Assert.False(result["includeInfo"].GetValue<bool>())

            // Scoped to files that contain matches for "symbolA": fileA only, not fileB.
            // For a clean project, the diagnostics array is empty — main contract is
            // it shouldn't contain entries from fileB.
            let diags = result["projectDiagnostics"] :?> JsonArray

            for i in 0 .. diags.Count - 1 do
                let d = diags[i]
                let file = d["file"].GetValue<string>()
                Assert.DoesNotContain("LibB.fs", file)
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``FindSymbol includeInfo=true echoes flag and preserves scoping`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_fs_info_%s{runId}")
        let bridge = FcsBridge()

        try
            let sourcePath, projectPath =
                writeProjectWithSource
                    tempRoot
                    "FsInfo"
                    "module FsInfo.Library\n\nlet value = 1\n"

            let! result =
                bridge.FindSymbol(
                    { path = sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      symbolQuery = "value"
                      exact = Some true
                      maxResults = Some 10
                      contextLines = Some 0
                      includeDeclaration = Some true
                      includeInfo = Some true
                      cursor = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.True(result["includeInfo"].GetValue<bool>())
            Assert.Equal("matched-files", result["projectDiagnosticsScope"].GetValue<string>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── should-3: FindSymbol zero-match scoping black-hole ──────────────────────

[<Fact>]
let ``FindSymbol returns errors-only-no-matches scope and empty diagnostics for clean project with no hits`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_fs_nomatch_%s{runId}")
        let bridge = FcsBridge()

        try
            // Clean project — no errors, just a simple binding.
            let sourcePath, projectPath =
                writeProjectWithSource
                    tempRoot
                    "FsNoMatch"
                    "module FsNoMatch.Library\n\nlet value = 1\n"

            // Query a symbol that does not exist in the project.
            let! result =
                bridge.FindSymbol(
                    { path = sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      symbolQuery = "Nonexistent"
                      exact = Some true
                      maxResults = Some 10
                      contextLines = Some 0
                      includeDeclaration = Some true
                      includeInfo = None
                      cursor = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            // Zero matches → scope must flip to the fallback regime.
            Assert.Equal("errors-only-no-matches", result["projectDiagnosticsScope"].GetValue<string>())
            // Clean project has no errors → diagnostics array is empty.
            let diags = result["projectDiagnostics"] :?> JsonArray
            Assert.Equal(0, diags.Count)
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── should-3: FindSymbol must surface Error diagnostics on broken projects ───

[<Fact>]
let ``FindSymbol surfaces error-severity diagnostics under errors-only-no-matches scope`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_fs_brokenproj_%s{runId}")
        let bridge = FcsBridge()

        try
            // Deliberate compile error: int field assigned a string literal.
            let src = "module BrokenProj.Library\n\nlet x : int = \"not_an_int\"\n"
            let sourcePath, projectPath = writeProjectWithSource tempRoot "BrokenProj" src

            let! result =
                bridge.FindSymbol(
                    { path = sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      symbolQuery = "Nonexistent"
                      exact = Some true
                      maxResults = Some 10
                      contextLines = Some 0
                      includeDeclaration = Some true
                      includeInfo = None
                      cursor = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.Equal("errors-only-no-matches", result["projectDiagnosticsScope"].GetValue<string>())
            Assert.Equal(0, result["matchedFileCount"].GetValue<int>())

            // At least one Error-severity diagnostic must surface.
            let diags = result["projectDiagnostics"] :?> JsonArray
            Assert.True(diags.Count > 0, "Expected at least one error diagnostic from broken project")

            let mutable hasError = false

            for i in 0 .. diags.Count - 1 do
                let d = diags[i]
                let sev = d["severity"].GetValue<string>()
                if sev = "Error" then hasError <- true

            Assert.True(hasError, "Expected at least one Error-severity diagnostic")
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── fcs_record_field_audit (#114) ────────────────────────────────────────────

[<Fact>]
let ``RecordFieldAudit finds literal { Field = expr } construction site`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_rfa_lit_%s{runId}")
        let bridge = FcsBridge()

        try
            let src =
                String.concat
                    "\n"
                    [ "module RfaLit.Library"
                      ""
                      "type MyRole = { Propose: int -> int }"
                      ""
                      "let stub: MyRole = { Propose = fun x -> x + 1 }"
                      "" ]

            let sourcePath, projectPath = writeProjectWithSource tempRoot "RfaLit" src

            let! result =
                bridge.RecordFieldAudit(
                    { typeName = "MyRole"
                      fieldName = "Propose"
                      path = Some sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      maxResults = Some 10
                      cursor = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.True(result["matchedCount"].GetValue<int>() >= 1, "Expected at least one matched site")
            let sites = result["sites"] :?> JsonArray
            Assert.True(sites.Count >= 1)
            let firstSite = sites[0]
            let firstForm = firstSite["form"].GetValue<string>()
            Assert.Equal("literal", firstForm)
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``RecordFieldAudit detects with-update form from surrounding text`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_rfa_with_%s{runId}")
        let bridge = FcsBridge()

        try
            let src =
                String.concat
                    "\n"
                    [ "module RfaWith.Library"
                      ""
                      "type MyRole = { Propose: int -> int; Other: int }"
                      ""
                      "let base1: MyRole = { Propose = id; Other = 0 }"
                      "let updated = { base1 with Propose = fun x -> x * 2 }"
                      "" ]

            let sourcePath, projectPath = writeProjectWithSource tempRoot "RfaWith" src

            let! result =
                bridge.RecordFieldAudit(
                    { typeName = "MyRole"
                      fieldName = "Propose"
                      path = Some sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      maxResults = Some 10
                      cursor = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            let sites = result["sites"] :?> JsonArray
            // We expect at least 2 Propose sites (literal + with-update).
            Assert.True(sites.Count >= 2, $"Expected >=2 sites, got %d{sites.Count}")
            // At least one site must be detected as with-update.
            let forms =
                [ for i in 0 .. sites.Count - 1 ->
                      let s = sites[i]
                      s["form"].GetValue<string>() ]

            Assert.Contains("with-update", forms)
            Assert.Contains("literal", forms)
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``RecordFieldAudit returns zero sites when typeName does not match any record`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_rfa_notype_%s{runId}")
        let bridge = FcsBridge()

        try
            let src =
                String.concat
                    "\n"
                    [ "module RfaNoType.Library"
                      ""
                      "type Real = { Field: int }"
                      "let r: Real = { Field = 1 }"
                      "" ]

            let sourcePath, projectPath = writeProjectWithSource tempRoot "RfaNoType" src

            let! result =
                bridge.RecordFieldAudit(
                    { typeName = "Nonexistent"
                      fieldName = "Field"
                      path = Some sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      maxResults = None
                      cursor = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.Equal(0, result["matchedCount"].GetValue<int>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``RecordFieldAudit returns zero sites when fieldName is not a field on the type`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_rfa_nofield_%s{runId}")
        let bridge = FcsBridge()

        try
            let src =
                String.concat
                    "\n"
                    [ "module RfaNoField.Library"
                      ""
                      "type Real = { Field: int }"
                      "let r: Real = { Field = 1 }"
                      "" ]

            let sourcePath, projectPath = writeProjectWithSource tempRoot "RfaNoField" src

            let! result =
                bridge.RecordFieldAudit(
                    { typeName = "Real"
                      fieldName = "MissingField"
                      path = Some sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      maxResults = None
                      cursor = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.Equal(0, result["matchedCount"].GetValue<int>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``RecordFieldAudit returns invalid_args for empty typeName`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.RecordFieldAudit(
                { typeName = "   "
                  fieldName = "Foo"
                  path = None
                  text = None
                  projectPath = Some projectPath
                  projectOptions = None
                  maxResults = None
                  cursor = None }
            )

        Assert.Equal("invalid_args", result["status"].GetValue<string>())
        Assert.Contains("typename", (result["message"].GetValue<string>()).ToLowerInvariant())
    }

[<Fact>]
let ``RecordFieldAudit returns invalid_args for empty fieldName`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.RecordFieldAudit(
                { typeName = "Anything"
                  fieldName = ""
                  path = None
                  text = None
                  projectPath = Some projectPath
                  projectOptions = None
                  maxResults = None
                  cursor = None }
            )

        Assert.Equal("invalid_args", result["status"].GetValue<string>())
        Assert.Contains("fieldname", (result["message"].GetValue<string>()).ToLowerInvariant())
    }

// ─── #122 — parse-tree-based formOf regression tests ─────────────────────────
// These tests cover the failure mode of the old textual heuristic: fields that
// appear 3+ lines below the `with` keyword in a multi-line record-update
// expression were previously misclassified as "literal".

[<Fact>]
let ``RecordFieldAudit 5-field with-update — all fields tagged with-update including deep ones`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_rfa_5wu_%s{runId}")
        let bridge = FcsBridge()

        try
            // F4 is 3 lines below `with`, F5 is 4 lines below — both would have
            // been misclassified as "literal" by the old 2-line lookback heuristic.
            let src =
                String.concat
                    "\n"
                    [ "module Rfa5Wu.Library"
                      ""
                      "type R = { F1: int; F2: int; F3: int; F4: int; F5: int }"
                      ""
                      "let base1: R = { F1=1; F2=2; F3=3; F4=4; F5=5 }"
                      "let updated ="
                      "    { base1 with"
                      "        F1 = 10"
                      "        F2 = 20"
                      "        F3 = 30"
                      "        F4 = 40"
                      "        F5 = 50 }"
                      "" ]

            let sourcePath, projectPath = writeProjectWithSource tempRoot "Rfa5Wu" src

            // Test each deep field individually (F4 and F5 are the ones that failed
            // under the old heuristic — they are the primary acceptance criterion).
            for fieldName in [ "F1"; "F2"; "F3"; "F4"; "F5" ] do
                let! result =
                    bridge.RecordFieldAudit(
                        { typeName = "R"
                          fieldName = fieldName
                          path = Some sourcePath
                          text = None
                          projectPath = Some projectPath
                          projectOptions = None
                          maxResults = Some 20
                          cursor = None }
                    )

                Assert.Equal("succeeded", result["status"].GetValue<string>())
                let sites = result["sites"] :?> JsonArray
                Assert.True(sites.Count >= 1, $"Expected at least 1 site for {fieldName}")

                let forms =
                    [ for i in 0 .. sites.Count - 1 do
                          let s = sites[i]
                          yield s["form"].GetValue<string>() ]

                // Schema: allowed values are exactly "literal", "with-update", "unknown"
                for form in forms do
                    Assert.True(List.contains form [ "literal"; "with-update"; "unknown" ], $"Unexpected form value: {form}")

                // The update site (in `updated`) must be tagged "with-update".
                Assert.True(
                    forms |> List.contains "with-update",
                    $"Field {fieldName} update site must be tagged with-update; got: {forms}"
                )

                // No update site must be wrongly tagged "literal".
                // There may be a literal site (from `base1` construction) — that is correct.
                // We verify that the forms list is NOT all-literal (meaning the with-update
                // site is present and correctly classified).
                Assert.True(
                    not (forms |> List.forall (fun f -> f = "literal")),
                    $"At least one {fieldName} site should be with-update, not all literal; got: {forms}"
                )
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``RecordFieldAudit pure literal — all fields tagged literal`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_rfa_lit2_%s{runId}")
        let bridge = FcsBridge()

        try
            let src =
                String.concat
                    "\n"
                    [ "module RfaLit2.Library"
                      ""
                      "type S = { X: int; Y: string }"
                      ""
                      "let s1: S = { X = 1; Y = \"hello\" }"
                      "let s2: S = { X = 2; Y = \"world\" }"
                      "" ]

            let sourcePath, projectPath = writeProjectWithSource tempRoot "RfaLit2" src

            for fieldName in [ "X"; "Y" ] do
                let! result =
                    bridge.RecordFieldAudit(
                        { typeName = "S"
                          fieldName = fieldName
                          path = Some sourcePath
                          text = None
                          projectPath = Some projectPath
                          projectOptions = None
                          maxResults = Some 10
                          cursor = None }
                    )

                Assert.Equal("succeeded", result["status"].GetValue<string>())
                let sites = result["sites"] :?> JsonArray
                Assert.True(sites.Count >= 2, $"Expected at least 2 literal sites for {fieldName}")

                let forms =
                    [ for i in 0 .. sites.Count - 1 do
                          let s = sites[i]
                          yield s["form"].GetValue<string>() ]

                // Schema check
                for form in forms do
                    Assert.True(List.contains form [ "literal"; "with-update"; "unknown" ], $"Unexpected form value: {form}")

                // All construction sites must be literal; no with-update expected.
                Assert.DoesNotContain("with-update", forms)
                Assert.Contains("literal", forms)
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``RecordFieldAudit mixed literal and with-update — each site classified independently`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_rfa_mixed_%s{runId}")
        let bridge = FcsBridge()

        try
            // The same field `Val` appears in both a literal construction and a
            // multi-line with-update expression.  The classifier must tag each site
            // independently — proving it is per-occurrence, not per-file.
            let src =
                String.concat
                    "\n"
                    [ "module RfaMixed.Library"
                      ""
                      "type T = { Val: int; Other: int }"
                      ""
                      "let t1: T = { Val = 1; Other = 0 }"  // literal
                      "let t2: T ="
                      "    { t1 with"
                      "        Other = 99"
                      "        Val = 42 }"  // with-update, 2 lines below `with`
                      "" ]

            let sourcePath, projectPath = writeProjectWithSource tempRoot "RfaMixed" src

            let! result =
                bridge.RecordFieldAudit(
                    { typeName = "T"
                      fieldName = "Val"
                      path = Some sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      maxResults = Some 10
                      cursor = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            let sites = result["sites"] :?> JsonArray
            Assert.True(sites.Count >= 2, $"Expected >=2 Val sites, got %d{sites.Count}")

            let forms =
                [ for i in 0 .. sites.Count - 1 do
                      let s = sites[i]
                      yield s["form"].GetValue<string>() ]

            // Schema: every form value must be in the allowed set
            for form in forms do
                Assert.True(List.contains form [ "literal"; "with-update"; "unknown" ], $"Unexpected form value: {form}")

            // The file has both forms — both must appear in the results.
            Assert.Contains("literal", forms)
            Assert.Contains("with-update", forms)
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── #122 — parse-tree walker miss: member-body regression ───────────────────

[<Fact>]
let ``RecordFieldAudit classifies record literal inside a type member body (not 'unknown')`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_rfa_member_%s{runId}")
        let bridge = FcsBridge()

        try
            // Record literal inside a class member body — historically a position the
            // parse-tree walker did not descend into (SynModuleDecl.Types is unhandled).
            // The textual fallback must rescue it so the form is never "unknown".
            let src =
                String.concat
                    "\n"
                    [ "module RfaMember.Library"
                      ""
                      "type Role = { Propose: int -> int }"
                      ""
                      "type Builder() ="
                      "    member _.Make () : Role = { Propose = fun x -> x + 1 }"
                      "" ]

            let sourcePath, projectPath = writeProjectWithSource tempRoot "RfaMember" src

            let! result =
                bridge.RecordFieldAudit(
                    { typeName = "Role"
                      fieldName = "Propose"
                      path = Some sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      maxResults = Some 10
                      cursor = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.True(result["matchedCount"].GetValue<int>() >= 1, "Expected at least one matched site")

            let sites = result["sites"] :?> JsonArray
            Assert.True(sites.Count >= 1, "Expected at least one site in the result")

            // The critical assertion: the member-body site must not silently degrade to
            // "unknown" when the parse-tree walker misses it — the textual fallback must
            // rescue it so we never regress below v0.8.1 behaviour for these site classes.
            let firstSite = sites[0]
            let firstForm = firstSite["form"].GetValue<string>()
            Assert.NotEqual<string>("unknown", firstForm)
            Assert.True(
                List.contains firstForm [ "literal"; "with-update" ],
                $"Expected 'literal' or 'with-update', got '%s{firstForm}'"
            )
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── #124 — FieldFormClassifier walker expansion ──────────────────────────────
// Three regression tests proving ParsedInput.fold covers AST arms the old hand-rolled
// walker missed: SynModuleDecl.Types (member bodies), SynExpr.ForEach (for-loops),
// and SynExpr.LetOrUseBang (CE bind continuations).
//
// Each fixture includes a `{ x with Field = ... }` expression within the 3-line
// fallback lookback window of the target literal.  Under the OLD walker (dict-miss
// → fallback heuristic), the fallback sees ` with ` in that window and mis-classifies
// the target as "with-update".  Under the NEW walker (ParsedInput.fold dict-hit),
// the target is correctly tagged "literal" by parse-tree descent, bypassing the
// fallback entirely.  The assertion `Assert.Equal("literal", ...)` therefore
// distinguishes the two paths and will FAIL on a regression to the old walker.

[<Fact>]
let ``RecordFieldAudit classifies record literal inside type member body via parse-tree (not textual fallback)`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_rfa_124a_%s{runId}")
        let bridge = FcsBridge()

        try
            // Fixture layout (1-based FCS line numbers):
            //   line 5: { Propose = id }               ← literal (base1)
            //   line 7: { base1 with Propose = ... }   ← with-update (upd); contains " with "
            //   line 8: type Builder() =
            //   line 9: member _.Make () : R = { Propose = fun x -> x + 1 }  ← TARGET literal
            //
            // The fallback's 3-line lookback for the line-9 site scans source lines 7–9
            // (0-indexed 6–8).  Line 7 contains " with ", so the fallback returns
            // "with-update" for the member-body literal — misclassifying it.
            //
            // The new ParsedInput.fold walker descends into SynModuleDecl.Types and records
            // the dict entry for the member-body field directly from the parse tree, so
            // formOf hits the dict and returns "literal" without consulting the fallback.
            //
            // Fixture has a `with`-update line 2 lines above the target literal.
            // Under the OLD walker (dict-miss → fallback heuristic), the target would be
            // misclassified as "with-update" because the fallback's 3-line lookback would
            // see the ` with ` keyword.  Under the NEW walker (ParsedInput.fold dict-hit),
            // the target is correctly tagged "literal" by the parse tree, bypassing the
            // fallback entirely.  The assertion below distinguishes these two paths.
            let src =
                String.concat
                    "\n"
                    [ "module RfaMemBody.Library"
                      ""
                      "type R = { Propose: int -> int }"
                      ""
                      "let base1 : R = { Propose = id }"
                      ""
                      "let upd = { base1 with Propose = fun y -> y + 1 }"
                      "type Builder() ="
                      "    member _.Make () : R = { Propose = fun x -> x + 1 }"
                      "" ]

            let sourcePath, projectPath = writeProjectWithSource tempRoot "RfaMemBody" src

            let! result =
                bridge.RecordFieldAudit(
                    { typeName = "R"
                      fieldName = "Propose"
                      path = Some sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      maxResults = Some 10
                      cursor = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.True(result["matchedCount"].GetValue<int>() >= 3, "Expected >= 3 matched sites (base1 literal, upd with-update, member body literal)")

            let sites = result["sites"] :?> JsonArray
            Assert.True(sites.Count >= 3, "Expected >= 3 sites in result")

            // Find the member-body site: it is on line 9 (1-based FCS).
            // Lines 7 and 8 are the with-update expression and the type header —
            // the fallback's lookback sees " with " on line 7 and would return
            // "with-update" if the dict miss path were taken.
            let siteStartLine (node: JsonNode) =
                let range = node["range"]
                range["startLine"].GetValue<int>()

            let memberBodySite =
                sites
                |> Seq.cast<JsonNode>
                |> Seq.find (fun s -> siteStartLine s = 9)

            Assert.Equal("literal", memberBodySite["form"].GetValue<string>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``RecordFieldAudit classifies record literal inside for-loop body via parse-tree`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_rfa_124b_%s{runId}")
        let bridge = FcsBridge()

        try
            // Fixture layout (1-based FCS line numbers):
            //   line 5: { F = 0 }                      ← literal (base2)
            //   line 6: let go () =
            //   line 7:     let upd = { base2 with F = 99 }  ← with-update; contains " with "
            //   line 8:     for i in [ 1; 2; 3 ] do
            //   line 9:         let acc = { F = i }    ← TARGET literal (inside ForEach body)
            //
            // The fallback's 3-line lookback for the line-9 site scans source lines 7–9
            // (0-indexed 6–8).  Line 7 contains " with ", so the fallback returns
            // "with-update" for the for-loop literal — misclassifying it.
            //
            // The old hand-rolled walker's `_ -> ()` arm silently dropped SynExpr.ForEach;
            // ParsedInput.fold visits ForEach bodies automatically and records the dict entry
            // for the for-loop literal, so formOf hits the dict and returns "literal".
            //
            // Fixture has a `with`-update line 2 lines above the target literal.
            // Under the OLD walker (dict-miss → fallback heuristic), the target would be
            // misclassified as "with-update" because the fallback's 3-line lookback would
            // see the ` with ` keyword.  Under the NEW walker (ParsedInput.fold dict-hit),
            // the target is correctly tagged "literal" by the parse tree, bypassing the
            // fallback entirely.  The assertion below distinguishes these two paths.
            let src =
                String.concat
                    "\n"
                    [ "module RfaForLoop.Library"
                      ""
                      "type R = { F: int }"
                      ""
                      "let base2 : R = { F = 0 }"
                      "let go () ="
                      "    let upd = { base2 with F = 99 }"
                      "    for i in [ 1; 2; 3 ] do"
                      "        let acc = { F = i }"
                      "        ignore acc"
                      "" ]

            let sourcePath, projectPath = writeProjectWithSource tempRoot "RfaForLoop" src

            let! result =
                bridge.RecordFieldAudit(
                    { typeName = "R"
                      fieldName = "F"
                      path = Some sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      maxResults = Some 10
                      cursor = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.True(result["matchedCount"].GetValue<int>() >= 3, "Expected >= 3 matched sites (base2 literal, upd with-update, for-loop body literal)")

            let sites = result["sites"] :?> JsonArray
            Assert.True(sites.Count >= 3, "Expected >= 3 sites in result")

            // Find the for-loop body site: it is on line 9 (1-based FCS).
            // Lines 7 and 8 are the with-update expression and the for-loop header —
            // the fallback's lookback sees " with " on line 7 and would return
            // "with-update" if the dict miss path were taken.
            let siteStartLine (node: JsonNode) =
                let range = node["range"]
                range["startLine"].GetValue<int>()

            let forLoopSite =
                sites
                |> Seq.cast<JsonNode>
                |> Seq.find (fun s -> siteStartLine s = 9)

            Assert.Equal("literal", forLoopSite["form"].GetValue<string>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``RecordFieldAudit classifies record literal in CE bind continuation via parse-tree`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_rfa_124c_%s{runId}")
        let bridge = FcsBridge()

        try
            // Fixture layout (1-based FCS line numbers):
            //   line 5:  { F = 0 }                      ← literal (base3)
            //   line 6:  let go () =
            //   line 7:      async {
            //   line 8:          let base4 = { base3 with F = 1 }  ← with-update; contains " with "
            //   line 9:          let! r = async.Return base4.F
            //   line 10:         return { F = r }        ← TARGET literal (in CE bind continuation)
            //
            // The fallback's 3-line lookback for the line-10 site scans source lines 8–10
            // (0-indexed 7–9).  Line 8 contains " with ", so the fallback returns
            // "with-update" for the CE-bind literal — misclassifying it.
            //
            // The old walker handled SynExpr.LetOrUse but NOT SynExpr.LetOrUseBang;
            // ParsedInput.fold visits both automatically since it descends into every node.
            // The dict entry for the CE-bind literal is recorded from the parse tree, so
            // formOf hits the dict and returns "literal" without consulting the fallback.
            //
            // Fixture has a `with`-update line 2 lines above the target literal.
            // Under the OLD walker (dict-miss → fallback heuristic), the target would be
            // misclassified as "with-update" because the fallback's 3-line lookback would
            // see the ` with ` keyword.  Under the NEW walker (ParsedInput.fold dict-hit),
            // the target is correctly tagged "literal" by the parse tree, bypassing the
            // fallback entirely.  The assertion below distinguishes these two paths.
            let src =
                String.concat
                    "\n"
                    [ "module RfaCeBang.Library"
                      ""
                      "type R = { F: int }"
                      ""
                      "let base3 : R = { F = 0 }"
                      "let go () ="
                      "    async {"
                      "        let base4 = { base3 with F = 1 }"
                      "        let! r = async.Return base4.F"
                      "        return { F = r }"
                      "    }"
                      "" ]

            let sourcePath, projectPath = writeProjectWithSource tempRoot "RfaCeBang" src

            let! result =
                bridge.RecordFieldAudit(
                    { typeName = "R"
                      fieldName = "F"
                      path = Some sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      maxResults = Some 10
                      cursor = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.True(result["matchedCount"].GetValue<int>() >= 3, "Expected >= 3 matched sites (base3 literal, base4 with-update, CE-bind literal)")

            let sites = result["sites"] :?> JsonArray
            Assert.True(sites.Count >= 3, "Expected >= 3 sites in result")

            // Find the CE-bind continuation site: it is on line 10 (1-based FCS).
            // Lines 8 and 9 are the with-update expression and the let! bind —
            // the fallback's lookback sees " with " on line 8 and would return
            // "with-update" if the dict miss path were taken.
            let siteStartLine (node: JsonNode) =
                let range = node["range"]
                range["startLine"].GetValue<int>()

            let ceBangSite =
                sites
                |> Seq.cast<JsonNode>
                |> Seq.find (fun s -> siteStartLine s = 10)

            Assert.Equal("literal", ceBangSite["form"].GetValue<string>())
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

// ─── #120 — ArgsValidation.requireNonBlank regression tests ───────────────────

[<Fact>]
let ``ProjectSymbolUses returns invalid_args envelope for blank symbolQuery`` () : Task =
    task {
        let path = writeTempFs "module Blank\n"

        try
            let bridge = FcsBridge()

            let! result =
                bridge.ProjectSymbolUses(
                    { path = path
                      text = None
                      projectPath = None
                      projectOptions = None
                      symbolQuery = "   "
                      exact = None
                      maxResults = None
                      cursor = None }
                )

            Assert.Equal("invalid_args", result["status"].GetValue<string>())
            Assert.Contains("symbolquery", (result["message"].GetValue<string>()).ToLowerInvariant())
        finally
            if File.Exists(path) then File.Delete(path)
    }

[<Fact>]
let ``FindMemberUsages returns invalid_args envelope for blank typeName`` () : Task =
    task {
        let bridge = FcsBridge()

        let! result =
            bridge.FindMemberUsages(
                { typeName = "   "
                  memberName = "Foreground"
                  path = None
                  text = None
                  projectPath = None
                  projectOptions = None
                  exact = None
                  maxResults = None
                  cursor = None }
            )

        Assert.Equal("invalid_args", result["status"].GetValue<string>())
        Assert.Contains("typename", (result["message"].GetValue<string>()).ToLowerInvariant())
    }

[<Fact>]
let ``FindMemberUsages returns invalid_args envelope for blank memberName`` () : Task =
    task {
        let bridge = FcsBridge()

        let! result =
            bridge.FindMemberUsages(
                { typeName = "Style"
                  memberName = ""
                  path = None
                  text = None
                  projectPath = None
                  projectOptions = None
                  exact = None
                  maxResults = None
                  cursor = None }
            )

        Assert.Equal("invalid_args", result["status"].GetValue<string>())
        Assert.Contains("membername", (result["message"].GetValue<string>()).ToLowerInvariant())
    }

[<Fact>]
let ``FindSymbol returns invalid_args envelope for blank symbolQuery`` () : Task =
    task {
        let path = writeTempFs "module Blank\n"

        try
            let bridge = FcsBridge()

            let! result =
                bridge.FindSymbol(
                    { path = path
                      text = None
                      projectPath = None
                      projectOptions = None
                      symbolQuery = ""
                      exact = None
                      maxResults = None
                      contextLines = None
                      includeDeclaration = None
                      includeInfo = None
                      cursor = None }
                )

            Assert.Equal("invalid_args", result["status"].GetValue<string>())
            Assert.Contains("symbolquery", (result["message"].GetValue<string>()).ToLowerInvariant())
        finally
            if File.Exists(path) then File.Delete(path)
    }

[<Fact>]
let ``MakeInternalVisible returns invalid_args envelope for blank path`` () : Task =
    task {
        let bridge = FcsBridge()

        let! result =
            bridge.MakeInternalVisible(
                { path = "   "
                  line = 0
                  character = 0
                  text = None
                  projectPath = None }
            )

        Assert.Equal("invalid_args", result["status"].GetValue<string>())
        Assert.Contains("path", (result["message"].GetValue<string>()).ToLowerInvariant())
    }

// ─── fcs_suggest_open (#67) ───────────────────────────────────────────────────

[<Fact>]
let ``SuggestOpen returns invalid_args envelope for blank symbolName`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.SuggestOpen(
                { symbolName = ""
                  projectPath = Some projectPath
                  path = None
                  text = None
                  projectOptions = None
                  includeReferences = None
                  maxResults = None }
            )

        Assert.Equal("invalid_args", result["status"].GetValue<string>())
        Assert.Contains("symbolname", (result["message"].GetValue<string>()).ToLowerInvariant())
    }

[<Fact>]
let ``SuggestOpen returns invalid_args envelope when projectPath is None`` () : Task =
    task {
        let bridge = FcsBridge()

        let! result =
            bridge.SuggestOpen(
                { symbolName = "File"
                  projectPath = None
                  path = None
                  text = None
                  projectOptions = None
                  includeReferences = None
                  maxResults = None }
            )

        Assert.Equal("invalid_args", result["status"].GetValue<string>())
        Assert.Contains("projectpath", (result["message"].GetValue<string>()).ToLowerInvariant())
    }

[<Fact>]
let ``SuggestOpen finds System.IO.File in BCL references`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.SuggestOpen(
                { symbolName = "File"
                  projectPath = Some projectPath
                  path = None
                  text = None
                  projectOptions = None
                  includeReferences = Some true
                  maxResults = Some 50 }
            )

        Assert.Equal("ok", result["status"].GetValue<string>())
        let candidates = result["candidates"] :?> JsonArray
        Assert.True(candidates.Count > 0, "Expected at least one candidate for 'File'")

        // There must be at least one candidate with openPath="System.IO"
        // and entityFullName containing "System.IO.File".
        // Note: when FsLangMcp.fsproj itself uses System.IO.File, FCS may surface it
        // as a "project" tier hit (symbol use in project files) even though it is a BCL type.
        // We assert the path and full-name shape but not the source tier.
        let ioFileCandidate =
            candidates
            |> Seq.cast<JsonNode>
            |> Seq.tryFind (fun c ->
                c["openPath"].GetValue<string>() = "System.IO"
                && c["entityFullName"].GetValue<string>().Contains("System.IO.File"))

        Assert.True(ioFileCandidate.IsSome, "Expected a candidate with openPath='System.IO' and entityFullName containing 'System.IO.File'")
    }

[<Fact>]
let ``SuggestOpen finds project-local module`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_sopen_67a_%s{runId}")
        let bridge = FcsBridge()

        try
            let src =
                String.concat
                    "\n"
                    [ "namespace MyApp.Tools"
                      ""
                      "module StringHelpers ="
                      "    let greet name = $\"Hello, {name}!\""
                      "" ]

            let _sourcePath, projectPath = writeProjectWithSource tempRoot "MyApp_Tools" src

            let! result =
                bridge.SuggestOpen(
                    { symbolName = "StringHelpers"
                      projectPath = Some projectPath
                      path = None
                      text = None
                      projectOptions = None
                      includeReferences = Some false
                      maxResults = Some 10 }
                )

            Assert.Equal("ok", result["status"].GetValue<string>())
            let candidates = result["candidates"] :?> JsonArray
            Assert.True(candidates.Count > 0, "Expected at least one project-local candidate for 'StringHelpers'")

            let localCandidate =
                candidates
                |> Seq.cast<JsonNode>
                |> Seq.tryFind (fun c ->
                    c["source"].GetValue<string>() = "project"
                    && c["openPath"].GetValue<string>().Contains("MyApp"))

            Assert.True(localCandidate.IsSome, "Expected a project-local candidate with openPath containing 'MyApp'")
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``SuggestOpen returns empty candidates for nonexistent symbol`` () : Task =
    task {
        let root = findRepoRoot ()
        let projectPath = Path.Combine(root, "FsLangMcp.fsproj")
        let bridge = FcsBridge()

        let! result =
            bridge.SuggestOpen(
                { symbolName = "DefinitelyNonexistentSymbolName9999"
                  projectPath = Some projectPath
                  path = None
                  text = None
                  projectOptions = None
                  includeReferences = Some true
                  maxResults = Some 20 }
            )

        Assert.Equal("ok", result["status"].GetValue<string>())
        Assert.Equal(0, result["candidateCount"].GetValue<int>())
        let candidates = result["candidates"] :?> JsonArray
        Assert.Equal(0, candidates.Count)
    }

[<Fact>]
let ``SuggestOpen project-local candidates appear before reference candidates`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_sopen_67b_%s{runId}")
        let bridge = FcsBridge()

        try
            // Define a local module named "Path" — same name as System.IO.Path in BCL.
            // The fixture also USES System.IO.Path directly so FCS surfaces the BCL type as
            // a project symbol-use even on FCS versions where reference symbols are not
            // included in GetAllUsesOfAllSymbols by default. Without the usage line, FCS may
            // return only 1 candidate (the project-local module), making the ranking test vacuous.
            let src =
                String.concat
                    "\n"
                    [ "namespace MyApp.Util"
                      ""
                      "module Path ="
                      "    let combine a b = sprintf \"%s/%s\" a b"
                      ""
                      "let demo () = System.IO.Path.GetFileName \"/tmp/foo\"  // forces BCL Path into symbol uses"
                      "" ]

            let _sourcePath, projectPath = writeProjectWithSource tempRoot "MyApp_Util" src

            let! result =
                bridge.SuggestOpen(
                    { symbolName = "Path"
                      projectPath = Some projectPath
                      path = None
                      text = None
                      projectOptions = None
                      includeReferences = Some true
                      maxResults = Some 50 }
                )

            Assert.Equal("ok", result["status"].GetValue<string>())
            let candidates = result["candidates"] :?> JsonArray

            // Fixture has BOTH a local `MyApp.Util.Path` module AND uses `System.IO.Path` (so FCS
            // surfaces the BCL `Path` class as a project symbol-use). The audit returns at least
            // 2 candidates; assertion verifies (a) both tiers populated, (b) project tier ranked
            // first, (c) reference tier wasn't fully deduped away. All three properties together
            // prove the ranking concat ordering at FcsBridge.fs:3066-3068 is correct AND that
            // the test isn't vacuous on FCS versions where BCL symbols don't appear in
            // GetAllUsesOfAllSymbols by default.
            Assert.True(
                candidates.Count >= 2,
                $"Expected both project + reference candidates for 'Path', got {candidates.Count}. " +
                "If FCS truly cannot find a project tier hit, the fixture needs to use the type more visibly.")

            // Assert ranking: first candidate must be the project entry
            let firstCandidate = candidates.Item(0)
            Assert.Equal("project", firstCandidate["source"].GetValue<string>())

            // Assert at least one reference candidate survives dedup (proves reference tier isn't completely eaten)
            let hasReference =
                candidates
                |> Seq.cast<System.Text.Json.Nodes.JsonNode>
                |> Seq.exists (fun c -> c["source"].GetValue<string>() = "reference")

            Assert.True(hasReference, "Expected at least one reference candidate to prove ranking matters when both tiers exist.")
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }


// ─── fcs_file_outline summaryOnly (#100) ──────────────────────────────────────
// Default summaryOnly=true emits module/type headers + per-kind memberCounts only
// (no per-member signatures), so a 5k-line file never overflows the token ceiling.

[<Fact>]
let ``fcs_file_outline defaults to summaryOnly: headers + memberCounts, no signatures`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_outline_summary_%s{runId}")
        let bridge = FcsBridge()

        try
            let source =
                String.concat
                    "\n"
                    [ "module OutlineSummary.Library"
                      ""
                      "type Rec = { Name: string }"
                      ""
                      "type Choice ="
                      "    | A"
                      "    | B"
                      ""
                      "let f (x: int) = x + 1"
                      ""
                      "let g (y: int) = y * 2" ]

            let sourcePath, projectPath = writeProjectWithSource tempRoot "OutlineSummary" source

            // Default: summaryOnly omitted → true at runtime.
            let! result =
                bridge.FileOutline(
                    { path = sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      includePrivate = None
                      includeLocal = None
                      summaryOnly = None
                      maxResults = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.True(result["summaryOnly"].GetValue<bool>(), "the default must be summaryOnly=true")

            let entries = result["entries"] :?> JsonArray
            let kinds = entries |> Seq.map (fun e -> e["kind"].GetValue<string>()) |> Seq.toList

            // Only container headers survive — functions are collapsed into memberCounts.
            Assert.Contains("module", kinds)
            Assert.DoesNotContain("function_or_value", kinds)

            // Header entries carry no per-member signature payload.
            for e in entries do
                Assert.Null(e["signature"])

            // memberCounts tallies the dropped functions (true totals).
            let counts = result["memberCounts"] :?> JsonObject
            Assert.NotNull(counts)
            Assert.True(counts.ContainsKey("function_or_value"), "memberCounts must tally the dropped functions")
            Assert.True(counts["function_or_value"].GetValue<int>() >= 2, "f and g must both be counted")
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``fcs_file_outline summaryOnly=false restores full per-member entries with signatures`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_outline_full_%s{runId}")
        let bridge = FcsBridge()

        try
            let source =
                String.concat
                    "\n"
                    [ "module OutlineFull.Library"; ""; "let f (x: int) = x + 1"; ""; "let g (y: int) = y * 2" ]

            let sourcePath, projectPath = writeProjectWithSource tempRoot "OutlineFull" source

            let! result =
                bridge.FileOutline(
                    { path = sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      includePrivate = None
                      includeLocal = None
                      summaryOnly = Some false
                      maxResults = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.False(result["summaryOnly"].GetValue<bool>(), "summaryOnly=false was requested")

            let entries = result["entries"] :?> JsonArray
            let names = entries |> Seq.map (fun e -> e["name"].GetValue<string>()) |> Seq.toList

            // Full mode keeps the function members AND their signatures.
            Assert.Contains("f", names)
            Assert.Contains("g", names)

            for e in entries do
                Assert.NotNull(e["signature"])

            // memberCounts is present in BOTH modes so callers can rely on the shape.
            Assert.NotNull(result["memberCounts"])
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
        }

[<Fact>]
let ``fcs_file_outline surfaces type attributes and CustomOperation names in both summary modes`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_outline_attributes_%s{runId}")
        let bridge = FcsBridge()

        try
            let source =
                String.concat
                    "\n"
                    [ "module OutlineAttributes.Library"
                      ""
                      "open System.Diagnostics"
                      ""
                      "[<DebuggerDisplay(\"Builder\")>]"
                      "type WorkflowBuilder() ="
                      "    [<CustomOperation(\"handleQuery\")>]"
                      "    member _.HandleQuery(state: int, handler: int -> int) = handler state" ]

            let sourcePath, projectPath = writeProjectWithSource tempRoot "OutlineAttributes" source

            let args summaryOnly =
                { path = sourcePath
                  text = None
                  projectPath = Some projectPath
                  projectOptions = None
                  includePrivate = None
                  includeLocal = None
                  summaryOnly = Some summaryOnly
                  maxResults = None }

            let! summary = bridge.FileOutline(args true)
            let! full = bridge.FileOutline(args false)

            for result in [ summary; full ] do
                Assert.Equal("succeeded", result["status"].GetValue<string>())
                Assert.Equal(1, result["customOperationCount"].GetValue<int>())
                Assert.False(result["customOperationsTruncated"].GetValue<bool>())
                Assert.False(result["customOperationsTruncatedByBudget"].GetValue<bool>())

                let operation = (result["customOperations"] :?> JsonArray)[0]
                Assert.Equal("handleQuery", operation["operationName"].GetValue<string>())
                Assert.Equal("HandleQuery", operation["memberName"].GetValue<string>())

            let summaryType =
                (summary["entries"] :?> JsonArray)
                |> Seq.find (fun entry -> entry["name"].GetValue<string>() = "WorkflowBuilder")

            let summaryAttributes =
                summaryType["attributes"].AsArray()
                |> Seq.map _.GetValue<string>()
                |> Seq.toArray

            Assert.Contains("System.Diagnostics.DebuggerDisplayAttribute", summaryAttributes)

            let fullMember =
                (full["entries"] :?> JsonArray)
                |> Seq.find (fun entry -> entry["name"].GetValue<string>() = "HandleQuery")

            let memberAttributes =
                fullMember["attributes"].AsArray()
                |> Seq.map _.GetValue<string>()
                |> Seq.toArray

            Assert.Contains("Microsoft.FSharp.Core.CustomOperationAttribute", memberAttributes)
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``fcs_file_outline bounds a large CustomOperation index in summary mode`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_outline_operation_budget_%s{runId}")
        let bridge = FcsBridge()

        try
            let longOperationName index =
                $"operation{index}_" + String.replicate 520 "x"

            let operationMembers =
                [ 1..120 ]
                |> List.collect (fun index ->
                    [ $"    [<CustomOperation(\"{longOperationName index}\")>]"
                      $"    member _.Step{index}(state: int, value: int) = state + value" ])

            let source =
                String.concat
                    "\n"
                    ([ "module OutlineOperationBudget.Library"
                       ""
                       "type WorkflowBuilder() =" ]
                     @ operationMembers)

            let sourcePath, projectPath = writeProjectWithSource tempRoot "OutlineOperationBudget" source

            let! result =
                bridge.FileOutline(
                    { path = sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      includePrivate = None
                      includeLocal = None
                      summaryOnly = Some true
                      maxResults = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.Equal(120, result["customOperationCount"].GetValue<int>())
            Assert.True(result["customOperationsTruncated"].GetValue<bool>())
            Assert.True(result["customOperationsTruncatedByBudget"].GetValue<bool>())
            Assert.True((result["customOperations"] :?> JsonArray).Count < 120)

            // responseCharBudget is 45k at depth zero; the 60k shipped-response
            // assertion includes the containing JSON's indentation/field overhead.
            Assert.True(renderedLength result <= 60_000, $"Outline response was {renderedLength result} chars.")
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }

[<Fact>]
let ``fcs_file_outline bounds diagnostic-heavy malformed files by the complete response size`` () : Task =
    task {
        let runId = Guid.NewGuid().ToString("N")
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fslangmcp_outline_diagnostic_budget_%s{runId}")
        let bridge = FcsBridge()

        try
            let brokenBindings =
                [ 1..1000 ]
                |> List.map (fun index -> $"let value%d{index} : int = \"not an int\"")

            let source =
                String.concat "\n" ([ "module OutlineDiagnosticBudget.Library"; "" ] @ brokenBindings)

            let sourcePath, projectPath = writeProjectWithSource tempRoot "OutlineDiagnosticBudget" source

            let! result =
                bridge.FileOutline(
                    { path = sourcePath
                      text = None
                      projectPath = Some projectPath
                      projectOptions = None
                      includePrivate = None
                      includeLocal = None
                      summaryOnly = Some true
                      maxResults = None }
                )

            Assert.Equal("succeeded", result["status"].GetValue<string>())
            Assert.Equal(60_000, result["responseBudgetChars"].GetValue<int>())

            let returnedCheckDiagnostics = (result["checkDiagnostics"] :?> JsonArray).Count
            let fullCheckDiagnosticCount = result["checkDiagnosticCount"].GetValue<int>()

            Assert.True(fullCheckDiagnosticCount >= 1000, $"Expected 1000 type errors, got %d{fullCheckDiagnosticCount}.")
            Assert.True(returnedCheckDiagnostics < fullCheckDiagnosticCount)
            Assert.True(result["checkDiagnosticsTruncated"].GetValue<bool>())
            Assert.True(result["responseTruncatedByBudget"].GetValue<bool>())
            Assert.NotNull(result["diagnosticsHint"])

            let shippedLength = renderedLength result
            Assert.True(shippedLength <= 60_000, $"Outline response was %d{shippedLength} chars.")
        finally
            if Directory.Exists tempRoot then
                Directory.Delete(tempRoot, true)
    }
