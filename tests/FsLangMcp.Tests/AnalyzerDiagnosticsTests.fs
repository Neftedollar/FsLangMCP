module FsLangMcp.Tests.AnalyzerDiagnosticsTests

// ─── #72: fcs_analyzer_diagnostics — report F# ANALYZER diagnostics, grouped ────────────
//
// Use real stdio for unavailable/disabled CLI, and a portable process double for report
// and exit combinations, without installing packages or changing the test host environment.

open System
open System.Diagnostics
open System.IO
open System.Text.Json.Nodes
open System.Threading.Tasks
open Xunit
open FsLangMcp.Types
open FsLangMcp.FcsBridge

// ── JSON helpers ────────────────────────────────────────────────────────────────────────

let private gs (node: JsonNode) (key: string) = node[key].GetValue<string>()
let private gb (node: JsonNode) (key: string) = node[key].GetValue<bool>()
let private gi (node: JsonNode) (key: string) = node[key].GetValue<int>()

let private arr (node: JsonNode) (key: string) =
    match node[key] with
    | :? JsonArray as a -> a |> Seq.toList
    | _ -> []

// ── Fixtures ──────────────────────────────────────────────────────────────────────────

let private temporaryDirectory () =
    let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_analyzers_{Guid.NewGuid():N}")
    Directory.CreateDirectory(root) |> ignore
    root

let private withTempDir (f: string -> unit) =
    let root = temporaryDirectory ()

    try
        f root
    finally
        if Directory.Exists root then
            try
                Directory.Delete(root, true)
            with _ ->
                ()

let private writeProjectWithAnalyzer (root: string) =
    File.WriteAllText(Path.Combine(root, "Library.fs"), "module Library\n\nlet value = 1\n")
    let projectPath = Path.Combine(root, "Library.fsproj")

    File.WriteAllText(
        projectPath,
        String.concat
            "\n"
            [ "<Project Sdk=\"Microsoft.NET.Sdk\">"
              "  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>"
              "  <ItemGroup><Compile Include=\"Library.fs\" /></ItemGroup>"
              "  <ItemGroup>"
              "    <PackageReference Include=\"Ionide.Analyzers\" Version=\"0.15.0\">"
              "      <IncludeAssets>analyzers</IncludeAssets>"
              "      <PrivateAssets>all</PrivateAssets>"
              "    </PackageReference>"
              "  </ItemGroup>"
              "</Project>" ]
    )

    projectPath

let private writeProjectWithoutAnalyzer (root: string) =
    File.WriteAllText(Path.Combine(root, "Library.fs"), "module Library\n\nlet value = 1\n")
    let projectPath = Path.Combine(root, "Library.fsproj")

    File.WriteAllText(
        projectPath,
        String.concat
            "\n"
            [ "<Project Sdk=\"Microsoft.NET.Sdk\">"
              "  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>"
              "  <ItemGroup><Compile Include=\"Library.fs\" /></ItemGroup>"
              "</Project>" ]
    )

    projectPath

let private adArgs (projectPath: string option) (severity: string option) (maxResults: int option) : FcsAnalyzerDiagnosticsArgs =
    { projectPath = projectPath
      severity = severity
      maxResults = maxResults }

/// Fixture SARIF v2.1.0: three results across two analyzers and three severities, including
/// a `note` level (→ info) and a result with a partial region (startLine only).
let private fixtureSarif =
    """
{
  "version": "2.1.0",
  "runs": [
    {
      "tool": { "driver": { "name": "Ionide.Analyzers" } },
      "results": [
        { "ruleId": "IONIDE-001", "level": "warning", "message": { "text": "prefer ignore" },
          "locations": [ { "physicalLocation": { "artifactLocation": { "uri": "file:///proj/Foo.fs" },
            "region": { "startLine": 10, "startColumn": 5, "endLine": 10, "endColumn": 20 } } } ] },
        { "ruleId": "IONIDE-002", "level": "error", "message": { "text": "bad thing" },
          "locations": [ { "physicalLocation": { "artifactLocation": { "uri": "file:///proj/Bar.fs" },
            "region": { "startLine": 3 } } } ] }
      ]
    },
    {
      "tool": { "driver": { "name": "G-Research.FSharp.Analyzers" } },
      "results": [
        { "ruleId": "GRA-STRING-001", "level": "note", "message": { "text": "a note" },
          "locations": [ { "physicalLocation": { "artifactLocation": { "uri": "file:///proj/Baz.fs" },
            "region": { "startLine": 1, "startColumn": 1 } } } ] }
      ]
    }
  ]
}
"""

// ── Bridge orchestration ────────────────────────────────────────────────────────────────

let private runStdio root path disableRun projectPath severity =
    task {
        let executable = if OperatingSystem.IsWindows() then "FsLangMcp.exe" else "FsLangMcp"
        let psi = ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, executable))
        psi.WorkingDirectory <- root
        psi.UseShellExecute <- false
        psi.RedirectStandardInput <- true
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.Environment["PATH"] <- path
        psi.Environment.Remove("FSA_PROJECT_PATH") |> ignore
        psi.Environment.Remove(FsLangMcp.AnalyzerDiagnostics.disableRunEnvVar) |> ignore

        if disableRun then
            psi.Environment[FsLangMcp.AnalyzerDiagnostics.disableRunEnvVar] <- "TrUe"

        use server = Process.Start(psi)
        let stderr = server.StandardError.ReadToEndAsync()
        let timeout = TimeSpan.FromSeconds(20.0)

        let send (frame: string) = task {
            do! server.StandardInput.WriteLineAsync(frame)
            do! server.StandardInput.FlushAsync()
        }

        try
            do!
                send
                    """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"analyzer-regression-test","version":"1.0"}}}"""

            let! initialized = server.StandardOutput.ReadLineAsync().WaitAsync(timeout)
            Assert.Equal(1, gi (JsonNode.Parse(initialized)) "id")
            do! send """{"jsonrpc":"2.0","method":"notifications/initialized"}"""

            let arguments = jobj [ "projectPath", jstr projectPath; "severity", jstr severity ]

            do!
                send
                    $"""{{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{{"name":"fcs_analyzer_diagnostics","arguments":{arguments.ToJsonString()}}}}}"""

            let! raw = server.StandardOutput.ReadLineAsync().WaitAsync(timeout)
            let response = JsonNode.Parse(raw)
            Assert.Equal(2, gi response "id")
            let payload = Assert.Single(arr response["result"] "content")

            server.StandardInput.Close()
            do! server.WaitForExitAsync().WaitAsync(timeout)
            let! errors = stderr
            Assert.True(server.ExitCode = 0, errors)
            return JsonNode.Parse(gs payload "text")
        finally
            if not server.HasExited then
                server.Kill(true)
                server.WaitForExit()
    }

let private processOutput exitCode : FsLangMcp.ProcessRunner.ProcessOutput =
    { ExitCode = exitCode
      StandardOutput = ""
      StandardError = ""
      StandardOutputTruncated = false
      StandardErrorTruncated = false }

let private cliDouble (outcomes: Map<string, int * string option>) =
    let reports = ResizeArray<string * string>()

    let run command arguments _ =
        Assert.Equal("fsharp-analyzers", command)

        match Seq.toList arguments with
        | [ "--help" ] -> processOutput 0
        | [ "--version" ] -> processOutput 2
        | [ "--project"; projectPath; "--report"; reportPath ] ->
            reports.Add(projectPath, reportPath)
            let exitCode, sarif = Map.find projectPath outcomes
            sarif |> Option.iter (fun report -> File.WriteAllText(reportPath, report))
            processOutput exitCode
        | other -> invalidArg (nameof arguments) $"Unexpected CLI arguments: {other}"

    run, reports

let private emptySarif =
    """{"version":"2.1.0","runs":[{"tool":{"driver":{"name":"Ionide.Analyzers.Cli"}},"results":[],"invocations":[{"executionSuccessful":true}]}]}"""

[<Theory>]
[<InlineData(false, "")>]
[<InlineData(true, "")>]
[<InlineData(false, "hint")>]
[<InlineData(true, "hint")>]
let ``analyzer_diagnostics reports configured packages when the runner is unavailable or disabled`` disabled severity =
    task {
        let root = temporaryDirectory ()

        try
            let projectPath = writeProjectWithAnalyzer root
            let! result = runStdio root root disabled projectPath severity

            Assert.Equal("analyzers_configured", gs result "status")
            Assert.True(gb result "analyzersConfigured")
            Assert.False(gb result "runnerAvailable")
            Assert.Empty(arr result "diagnostics")
            Assert.Contains("Ionide.Analyzers", arr result "analyzerPackages" |> List.map (fun p -> gs p "packageId"))
            Assert.Equal(disabled, (gs result "note").Contains(FsLangMcp.AnalyzerDiagnostics.disableRunEnvVar))
        finally
            Directory.Delete(root, true)
    }

[<Fact>]
let ``analyzer_diagnostics opts out before probing even an available CLI`` () =
    withTempDir (fun root ->
        let projectPath = writeProjectWithAnalyzer root
        let invocations = ResizeArray<string>()
        let alwaysAvailable command _ _ =
            invocations.Add(command)
            processOutput 0

        let result = FcsBridge().AnalyzerDiagnosticsUsing(adArgs (Some projectPath) None None, true, alwaysAvailable)

        Assert.Equal("analyzers_configured", gs result "status")
        Assert.Empty(invocations))

[<Theory>]
[<InlineData(0, 0)>]
[<InlineData(0, 3)>]
[<InlineData(-2, 3)>]
[<InlineData(254, 3)>]
let ``analyzer_diagnostics probes CLI help and interprets successful and findings exits`` exitCode count =
    withTempDir (fun root ->
        let projectPath = writeProjectWithAnalyzer root
        let report = if count = 0 then emptySarif else fixtureSarif.Replace(", \"level\": \"warning\"", "")
        let run, reports = cliDouble (Map.ofList [ projectPath, (exitCode, Some report) ])
        let result = FcsBridge().AnalyzerDiagnosticsUsing(adArgs (Some projectPath) None None, false, run)

        if exitCode = 254 && OperatingSystem.IsWindows() then
            Assert.Equal("run_failed", gs result "status")
        else
            Assert.Equal("ok", gs result "status")
            Assert.Equal(count, gi result["counts"] "total")
            Assert.Equal(count, List.length (arr result "diagnostics"))

            if count > 0 then
                Assert.Equal(1, gi (result["counts"]["bySeverity"]) "warning")
                Assert.Equal(1, gi (result["counts"]["bySeverity"]) "error")

        Assert.True(gb result "runnerAvailable")
        let _, reportPath = Assert.Single(reports)
        Assert.False(File.Exists reportPath))

[<Theory>]
[<InlineData("syntax", 0)>]
[<InlineData("no-runs", 0)>]
[<InlineData("driver-missing", 0)>]
[<InlineData("no-results", 0)>]
[<InlineData("null-result", 0)>]
[<InlineData("message-missing", 0)>]
[<InlineData("level-invalid", 0)>]
[<InlineData("level-unknown", 0)>]
[<InlineData("unsuccessful", 0)>]
[<InlineData("invalid-invocations", 0)>]
[<InlineData("empty-invocations", 0)>]
[<InlineData("valid", 255)>]
[<InlineData("valid", -2)>]
[<InlineData("missing", 0)>]
let ``analyzer_diagnostics never calls incomplete CLI evidence clean`` evidence exitCode =
    withTempDir (fun root ->
        let projectPath = writeProjectWithAnalyzer root
        let report =
            match evidence with
            | "syntax" -> Some "{"
            | "no-runs" -> Some """{"version":"2.1.0","runs":[]}"""
            | "driver-missing" -> Some """{"version":"2.1.0","runs":[{"results":[]}]}"""
            | "no-results" -> Some(emptySarif.Replace("\"results\":[],", ""))
            | "null-result" -> Some(emptySarif.Replace("\"results\":[]", "\"results\":[null]"))
            | "message-missing" -> Some(emptySarif.Replace("\"results\":[]", "\"results\":[{}]"))
            | "level-invalid" -> Some(fixtureSarif.Replace("\"level\": \"warning\"", "\"level\": false"))
            | "level-unknown" -> Some(fixtureSarif.Replace("\"warning\"", "\"unexpected\""))
            | "unsuccessful" -> Some(emptySarif.Replace("\"executionSuccessful\":true", "\"executionSuccessful\":false"))
            | "invalid-invocations" -> Some(emptySarif.Replace("[{\"executionSuccessful\":true}]", "null"))
            | "empty-invocations" -> Some(emptySarif.Replace("[{\"executionSuccessful\":true}]", "[]"))
            | "valid" -> Some emptySarif
            | "missing" -> None
            | other -> invalidArg (nameof evidence) $"Unrecognized test fixture: {other}"

        let run, reports = cliDouble (Map.ofList [ projectPath, (exitCode, report) ])
        let result = FcsBridge().AnalyzerDiagnosticsUsing(adArgs (Some projectPath) None None, false, run)

        Assert.Equal("run_failed", gs result "status")
        Assert.Contains("Library.fsproj", gs result "note")
        Assert.Empty(arr result "diagnostics")
        let _, reportPath = Assert.Single(reports)
        Assert.False(File.Exists reportPath))

[<Theory>]
[<InlineData("warn", 2, 1)>]
[<InlineData("error", 0, 0)>]
let ``analyzer_diagnostics retains filtered findings and identifies incomplete solution runs`` severity total returned =
    withTempDir (fun root ->
        let writeMember name writeProject =
            let directory = Path.Combine(root, name)
            Directory.CreateDirectory(directory) |> ignore
            writeProject directory

        let findings = writeMember "Findings" writeProjectWithAnalyzer
        let failure = writeMember "Failure" writeProjectWithAnalyzer
        writeMember "NotConfigured" writeProjectWithoutAnalyzer |> ignore
        let solution = Path.Combine(root, "Workspace.slnx")

        File.WriteAllText(
            solution,
            """<Solution><Project Path="Findings/Library.fsproj" /><Project Path="Failure/Library.fsproj" /><Project Path="NotConfigured/Library.fsproj" /><Project Path="Missing/Library.fsproj" /></Solution>"""
        )

        let warnings =
            fixtureSarif
                .Replace(", \"level\": \"warning\"", "")
                .Replace(", \"level\": \"error\"", "")

        let run, reports = cliDouble (Map.ofList [ findings, (0, Some warnings); failure, (0, Some "{") ])
        let result = FcsBridge().AnalyzerDiagnosticsUsing(adArgs (Some solution) (Some severity) (Some 1), false, run)

        Assert.Equal("run_failed", gs result "status")
        let note = gs result "note"
        Assert.Contains(failure, note)
        Assert.Contains(Path.Combine(root, "Missing", "Library.fsproj"), note)
        Assert.DoesNotContain("NotConfigured", note)
        Assert.Equal(total, gi result["counts"] "total")
        Assert.Equal(returned, gi result["counts"] "returned")
        Assert.Equal(returned, List.length (arr result "diagnostics"))
        Assert.Equal(total > returned, gb result "truncated")
        Assert.Equal(2, reports.Count))

[<Fact>]
let ``analyzer_diagnostics rejects an unsupported severity without probing the CLI`` () =
    withTempDir (fun root ->
        let projectPath = writeProjectWithAnalyzer root
        let invocations = ResizeArray<string>()
        let run command _ _ =
            invocations.Add(command)
            processOutput 0

        let result =
            FcsBridge().AnalyzerDiagnosticsUsing(adArgs (Some projectPath) (Some "unknown") None, false, run)

        Assert.Equal("invalid_args", gs result "status")
        Assert.Empty(invocations))

[<Fact>]
let ``analyzer_diagnostics accepts hint without remapping SARIF notes or none`` () =
    withTempDir (fun root ->
        let projectPath = writeProjectWithAnalyzer root
        let report = fixtureSarif.Replace("\"level\": \"warning\"", "\"level\": \"none\"")
        let run, reports = cliDouble (Map.ofList [ projectPath, (0, Some report) ])
        let result =
            FcsBridge().AnalyzerDiagnosticsUsing(adArgs (Some projectPath) (Some " HiNt ") None, false, run)

        Assert.Equal("ok", gs result "status")
        Assert.True(gb result "runnerAvailable")
        Assert.Single(reports) |> ignore
        Assert.Empty(arr result "diagnostics")
        Assert.Equal(0, gi result["counts"] "total"))

[<Fact>]
let ``analyzer_diagnostics returns no_analyzers for a project without analyzers`` () : Task =
    task {
        withTempDir (fun root ->
            let projectPath = writeProjectWithoutAnalyzer root
            let bridge = FcsBridge()
            let result = bridge.AnalyzerDiagnostics(adArgs (Some projectPath) None None).Result

            Assert.Equal("no_analyzers", gs result "status")
            Assert.False(gb result "analyzersConfigured")
            Assert.Empty(arr result "analyzerPackages")
            Assert.Contains("fcs_analyzer_setup_preview", gs result "note"))
    }

[<Fact>]
let ``analyzer_diagnostics returns invalid_args without a project context`` () : Task =
    task {
        let bridge = FcsBridge()
        let! result = bridge.AnalyzerDiagnostics(adArgs None None None)

        Assert.Equal("invalid_args", gs result "status")
        Assert.Contains("project context", gs result "message")
    }

// ── Pure SARIF parsing ──────────────────────────────────────────────────────────────────

let private parseFixture () =
    match FsLangMcp.AnalyzerDiagnostics.parseSarif fixtureSarif with
    | Ok findings -> findings
    | Error reason -> failwith $"Valid fixture rejected: {reason}"

[<Fact>]
let ``parseSarif normalizes analyzer, code, severity, file and range`` () =
    let diags = parseFixture ()

    Assert.Equal(3, diags.Length)

    let first = diags |> List.find (fun d -> d.Code = "IONIDE-001")
    Assert.Equal("Ionide.Analyzers", first.Analyzer)
    Assert.Equal("warning", first.Severity)
    Assert.Equal(Some 10, first.StartLine)
    Assert.Equal(Some 20, first.EndColumn)
    Assert.True(first.File |> Option.exists (fun f -> f.EndsWith("Foo.fs")))

[<Fact>]
let ``parseSarif maps the SARIF note level to info`` () =
    let diags = parseFixture ()
    let note = diags |> List.find (fun d -> d.Code = "GRA-STRING-001")
    Assert.Equal("info", note.Severity)
    Assert.Equal("G-Research.FSharp.Analyzers", note.Analyzer)

[<Fact>]
let ``severityFromLevel maps levels and defaults a missing level to warning`` () =
    Assert.Equal("error", FsLangMcp.AnalyzerDiagnostics.severityFromLevel (Some "error"))
    Assert.Equal("warning", FsLangMcp.AnalyzerDiagnostics.severityFromLevel (Some "warning"))
    Assert.Equal("info", FsLangMcp.AnalyzerDiagnostics.severityFromLevel (Some "note"))
    Assert.Equal("warning", FsLangMcp.AnalyzerDiagnostics.severityFromLevel None)

// ── Grouping / counts / filter / pagination ─────────────────────────────────────────────

[<Fact>]
let ``okResponse groups counts by analyzer and by severity over the full set`` () =
    let diags = parseFixture ()
    let result = FsLangMcp.AnalyzerDiagnostics.okResponse [||] diags None 200

    Assert.Equal("ok", gs result "status")
    Assert.Equal(3, (result["diagnostics"] :?> JsonArray).Count)

    let counts = result["counts"]
    Assert.Equal(3, gi counts "total")
    Assert.Equal(3, gi counts "returned")
    Assert.False(gb result "truncated")

    let byAnalyzer = counts["byAnalyzer"]
    Assert.Equal(2, gi byAnalyzer "Ionide.Analyzers")
    Assert.Equal(1, gi byAnalyzer "G-Research.FSharp.Analyzers")

    let bySeverity = counts["bySeverity"]
    Assert.Equal(1, gi bySeverity "error")
    Assert.Equal(1, gi bySeverity "warning")
    Assert.Equal(1, gi bySeverity "info")

[<Fact>]
let ``okResponse severity filter keeps only the matching severity`` () =
    let diags = parseFixture ()
    let result = FsLangMcp.AnalyzerDiagnostics.okResponse [||] diags (Some "error") 200

    Assert.Equal(1, (result["diagnostics"] :?> JsonArray).Count)
    let counts = result["counts"]
    Assert.Equal(1, gi counts "total")
    Assert.Equal(1, gi counts["bySeverity"] "error")
    // The filtered-out severities must not appear in the by-severity counts.
    Assert.Null(counts["bySeverity"]["warning"])
    Assert.Null(counts["bySeverity"]["info"])

[<Fact>]
let ``okResponse caps the list at maxResults but counts reflect the full total`` () =
    let diags = parseFixture ()
    let result = FsLangMcp.AnalyzerDiagnostics.okResponse [||] diags None 2

    // Page is capped to 2 …
    Assert.Equal(2, (result["diagnostics"] :?> JsonArray).Count)
    // … but the counts still reflect all three diagnostics.
    let counts = result["counts"]
    Assert.Equal(3, gi counts "total")
    Assert.Equal(2, gi counts "returned")
    Assert.True(gb result "truncated")

// ── Shared config detection (ProjectHealth.detectAnalyzerConfig) ─────────────────────────

[<Fact>]
let ``detectAnalyzerConfig flags a configured project and lists the package`` () =
    withTempDir (fun root ->
        let projectPath = writeProjectWithAnalyzer root

        match FsLangMcp.ProjectHealth.detectAnalyzerConfig projectPath with
        | Error e -> Assert.Fail($"expected Ok, got Error: {e}")
        | Ok cfg ->
            Assert.True(cfg.Configured)
            Assert.Contains("Ionide.Analyzers", cfg.Packages |> List.map (fun p -> p.PackageId)))

[<Fact>]
let ``detectAnalyzerConfig reports an un-configured project as not configured`` () =
    withTempDir (fun root ->
        let projectPath = writeProjectWithoutAnalyzer root

        match FsLangMcp.ProjectHealth.detectAnalyzerConfig projectPath with
        | Error e -> Assert.Fail($"expected Ok, got Error: {e}")
        | Ok cfg ->
            Assert.False(cfg.Configured)
            Assert.Empty(cfg.Packages))

// Codex review: analyzer PackageReferences centralized in Directory.Build.props (not the
// .fsproj) must still count as Configured — otherwise fcs_analyzer_diagnostics silently
// skips the CLI and project_health reports "no analyzers" for a genuinely-configured project.
[<Fact>]
let ``detectAnalyzerConfig honors analyzer refs centralized in Directory.Build.props`` () =
    withTempDir (fun root ->
        // .fsproj has NO analyzer ref; the analyzer is centralized in the import.
        let projectPath = writeProjectWithoutAnalyzer root

        File.WriteAllText(
            Path.Combine(root, "Directory.Build.props"),
            String.concat
                "\n"
                [ "<Project>"
                  "  <ItemGroup>"
                  "    <PackageReference Include=\"G-Research.FSharp.Analyzers\" Version=\"0.15.0\">"
                  "      <IncludeAssets>analyzers</IncludeAssets>"
                  "    </PackageReference>"
                  "  </ItemGroup>"
                  "</Project>" ]
        )

        match FsLangMcp.ProjectHealth.detectAnalyzerConfig projectPath with
        | Error e -> Assert.Fail($"expected Ok, got Error: {e}")
        | Ok cfg ->
            Assert.True(cfg.Configured, "analyzer in Directory.Build.props must count as configured")
            Assert.Contains("G-Research.FSharp.Analyzers", cfg.Packages |> List.map (fun p -> p.PackageId)))

// The false-positive guard: a bare .editorconfig (no analyzer package anywhere) must NOT
// read as configured — nearly every project has one, and it is not an analyzer signal.
[<Fact>]
let ``detectAnalyzerConfig does not flag a bare .editorconfig as configured`` () =
    withTempDir (fun root ->
        let projectPath = writeProjectWithoutAnalyzer root
        File.WriteAllText(Path.Combine(root, ".editorconfig"), "root = true\n[*.fs]\nindent_size = 4\n")

        match FsLangMcp.ProjectHealth.detectAnalyzerConfig projectPath with
        | Error e -> Assert.Fail($"expected Ok, got Error: {e}")
        | Ok cfg ->
            Assert.False(cfg.Configured, "a bare .editorconfig is not an analyzer signal")
            Assert.Empty(cfg.Packages))
