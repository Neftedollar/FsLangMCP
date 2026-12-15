/// fcs_analyzer_diagnostics (#72) — report F# *analyzer* diagnostics (distinct from
/// compiler diagnostics) for a project, grouped for agents.
///
/// HONEST CONTRACT. F# analyzers are NOT run by FCS; they run via the `fsharp-analyzers`
/// CLI / FSharp.Analyzers.SDK. This module therefore splits into two parts:
///   1. A pure SARIF parser + grouping/filtering/counts builder — fully exercised by tests
///      against fixture SARIF, so the agent-facing shape is trustworthy.
///   2. An environment-gated runner for a trusted CLI on the server's PATH. The CLI
///      uses its existing analyzer configuration; package references do not load plugins.
module FsLangMcp.AnalyzerDiagnostics

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open FsLangMcp.Types

// ─── Normalized diagnostic ────────────────────────────────────────────────────────────

/// One analyzer diagnostic normalized from a SARIF result.
type AnalyzerDiagnostic =
    { Analyzer: string
      Code: string
      Severity: string
      Message: string
      File: string option
      StartLine: int option
      StartColumn: int option
      EndLine: int option
      EndColumn: int option
      Fix: string option }

// ─── SARIF parsing and normalization ─────────────────────────────────────────────────

let private prop (key: string) (node: JsonNode) : JsonNode option =
    match node with
    | :? JsonObject as o ->
        match o[key] with
        | null -> None
        | v -> Some v
    | _ -> None

let private asString (node: JsonNode) : string option =
    match node with
    | null -> None
    | _ ->
        try
            Some(node.GetValue<string>())
        with _ ->
            None

let private asInt (node: JsonNode) : int option =
    match node with
    | null -> None
    | _ ->
        try
            Some(node.GetValue<int>())
        with _ ->
            try
                Some(int (node.GetValue<double>()))
            with _ ->
                None

let private tryArray (node: JsonNode option) =
    match node with
    | Some(:? JsonArray as arr) -> Some(Seq.toList arr)
    | None
    | Some _ -> None

/// Convert a SARIF artifact `uri` (often `file:///...`) to a local path; pass other forms through.
let private uriToPath (uri: string) =
    if String.IsNullOrWhiteSpace uri then
        uri
    elif uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase) then
        try
            Uri(uri).LocalPath
        with _ ->
            uri
    else
        uri

/// Normalize a SARIF `result.level` into the tool's severity vocabulary. SARIF levels are
/// none | note | warning | error; an omitted level defaults to "warning" (the usual rule
/// defaultConfiguration). note/none collapse to "info".
let severityFromLevel (level: string option) : string =
    match level |> Option.map (fun s -> s.Trim().ToLowerInvariant()) with
    | Some "error" -> "error"
    | Some "warning" -> "warning"
    | Some "note" -> "info"
    | Some "none" -> "info"
    | Some other when not (String.IsNullOrWhiteSpace other) -> other
    | _ -> "warning"

let private parseResult driverName (result: JsonNode) =
    let stringProperty key node = node |> prop key |> Option.bind asString
    let stringIfPresent (row: JsonObject) key =
        not (row.ContainsKey key) || Option.isSome (stringProperty key row)

    let validLevel (row: JsonObject) =
        match stringProperty "level" row with
        | Some "none"
        | Some "note"
        | Some "warning"
        | Some "error" -> true
        | None -> not (row.ContainsKey "level")
        | Some _ -> false // Unknown levels are not SARIF severities.

    match result |> prop "message", result with
    | Some message, (:? JsonObject as row) when stringIfPresent row "ruleId" && validLevel row ->
        let text =
            stringProperty "text" message
            |> Option.orElseWith (fun () -> stringProperty "markdown" message)
            |> Option.orElseWith (fun () -> stringProperty "id" message)

        match text with
        | None -> Error "SARIF result has no valid message."
        | Some text ->
            let ruleId = stringProperty "ruleId" result |> Option.defaultValue "unknown"

            let physical =
                prop "locations" result
                |> tryArray
                |> Option.bind List.tryHead
                |> Option.bind (prop "physicalLocation")

            let file =
                physical
                |> Option.bind (prop "artifactLocation")
                |> Option.bind (stringProperty "uri")
                |> Option.map uriToPath

            let region = physical |> Option.bind (prop "region")
            let regionInt key = region |> Option.bind (prop key) |> Option.bind asInt

            Ok
                { Analyzer = driverName
                  Code = ruleId
                  Severity = severityFromLevel (stringProperty "level" result)
                  Message = text
                  File = file
                  StartLine = regionInt "startLine"
                  StartColumn = regionInt "startColumn"
                  EndLine = regionInt "endLine"
                  EndColumn = regionInt "endColumn"
                  Fix = None }
    | _ -> Error "Invalid SARIF result entry."

let private traverse parse nodes =
    let rec loop accumulated = function
        | [] -> Ok(List.rev accumulated)
        | node :: rest ->
            match parse node with
            | Ok value -> loop (value :: accumulated) rest
            | Error reason -> Error reason

    loop [] nodes

let private parseRun (run: JsonNode) =
    let successfulInvocation invocation =
        match prop "executionSuccessful" invocation with
        | Some(:? JsonValue as value) -> value.TryGetValue<bool>() = (true, true)
        | None
        | Some _ -> false

    match run with
    | :? JsonObject as row ->
        let successfulInvocations invocations =
            not (List.isEmpty invocations) && List.forall successfulInvocation invocations

        let executionSucceeded =
            not (row.ContainsKey "invocations")
            || (tryArray (prop "invocations" run) |> Option.exists successfulInvocations)

        if not executionSucceeded then
            Error "SARIF records an unsuccessful or invalid invocation."
        else
            let driverName =
                prop "tool" run
                |> Option.bind (prop "driver")
                |> Option.bind (prop "name")
                |> Option.bind asString
                |> Option.filter (String.IsNullOrWhiteSpace >> not)

            match driverName, tryArray (prop "results" run) with
            | None, _ -> Error "SARIF run has no valid tool driver name."
            | Some _, None -> Error "SARIF run has no valid results array."
            | Some analyzer, Some results -> traverse (parseResult analyzer) results
    | _ -> Error "Invalid SARIF run entry."

/// Require the report structure emitted by the CLI, including an explicit results array.
/// Optional result coordinates remain best-effort; malformed evidence is not a clean run.
let parseSarif (sarif: string) : Result<AnalyzerDiagnostic list, string> =
    try
        let root = JsonNode.Parse(sarif)

        if (prop "version" root |> Option.bind asString) <> Some "2.1.0" then
            Error "Expected a SARIF 2.1.0 report."
        else
            match tryArray (prop "runs" root) with
            | None
            | Some [] -> Error "SARIF report has no valid runs."
            | Some runs -> traverse parseRun runs |> Result.map List.concat
    with
    | :? JsonException
    | :? ArgumentException -> Error "Could not parse the SARIF report."

// ─── Grouping / filtering / counts (the agent-facing shape) ─────────────────────────────

let private normalizeSeverityFilter (s: string) =
    match s.Trim().ToLowerInvariant() with
    | "warn" -> "warning"
    | "information" -> "info"
    | other -> other

let internal isSupportedSeverity severity =
    match severity |> Option.filter (String.IsNullOrWhiteSpace >> not) |> Option.map normalizeSeverityFilter with
    | None
    | Some "error"
    | Some "warning"
    | Some "hint" // Keep the documented filter even though SARIF note/none normalize to info.
    | Some "info" -> true
    | Some _ -> false // Not in the normalized diagnostic vocabulary.

/// Keep only diagnostics whose normalized severity matches `severity` (case-insensitive).
/// None / blank ⇒ no filtering.
let applySeverityFilter (severity: string option) (diags: AnalyzerDiagnostic list) =
    match severity |> Option.filter (String.IsNullOrWhiteSpace >> not) with
    | None -> diags
    | Some s ->
        let want = normalizeSeverityFilter s
        diags |> List.filter (fun d -> d.Severity = want)

let private diagnosticToJson (d: AnalyzerDiagnostic) : JsonNode =
    let rangeNode: JsonNode =
        match d.StartLine with
        | None -> null
        | Some sl ->
            jobj
                [ "startLine", jint sl
                  "startColumn", d.StartColumn |> Option.map jint |> Option.defaultValue null
                  "endLine", d.EndLine |> Option.map jint |> Option.defaultValue null
                  "endColumn", d.EndColumn |> Option.map jint |> Option.defaultValue null ]
            :> JsonNode

    jobj
        [ "analyzer", jstr d.Analyzer
          "code", jstr d.Code
          "severity", jstr d.Severity
          "message", jstr d.Message
          "file", d.File |> Option.map jstr |> Option.defaultValue null
          "range", rangeNode
          "fix", d.Fix |> Option.map jstr |> Option.defaultValue null ]
    :> JsonNode

let private groupCount (selector: AnalyzerDiagnostic -> string) (diags: AnalyzerDiagnostic list) : JsonNode =
    diags
    |> List.countBy selector
    |> List.sortBy fst
    |> List.map (fun (key, n) -> key, jint n)
    |> jobj
    :> JsonNode

/// Build the `counts` node over the (severity-filtered) set; `returned` is the page size.
let countsNode (diags: AnalyzerDiagnostic list) (returned: int) : JsonNode =
    jobj
        [ "total", jint diags.Length
          "returned", jint returned
          "byAnalyzer", groupCount (fun d -> d.Analyzer) diags
          "bySeverity", groupCount (fun d -> d.Severity) diags ]
    :> JsonNode

// ─── Response builders ─────────────────────────────────────────────────────────────────

[<Literal>]
let noAnalyzersNote = "add analyzers via fcs_analyzer_setup_preview"

/// Setting this env var to "1"/"true" prevents even probing the CLI.
[<Literal>]
let disableRunEnvVar = "FSLANGMCP_DISABLE_ANALYZER_RUN"

let internal runIsDisabled () =
    Environment.GetEnvironmentVariable disableRunEnvVar
    |> Option.ofObj
    |> Option.exists (fun value -> value = "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase))

/// No analyzer configuration at all → the minimal "nothing to read" shape.
let noAnalyzersResponse () : JsonNode =
    jobj
        [ "status", jstr "no_analyzers"
          "analyzersConfigured", jbool false
          "analyzerPackages", JsonArray() :> JsonNode
          "note", jstr noAnalyzersNote ]
    :> JsonNode

let private emptyCounts () : JsonNode =
    jobj
        [ "total", jint 0
          "returned", jint 0
          "byAnalyzer", jobj [] :> JsonNode
          "bySeverity", jobj [] :> JsonNode ]
    :> JsonNode

/// Analyzers ARE configured, but we could not run them (no CLI / running disabled).
/// Truthfully reports the configured packages with empty diagnostics + a clear note.
let configuredNotRunResponse (packagesJson: JsonNode array) disabled configErrors : JsonNode =
    let reason =
        if disabled then
            $"Analyzer execution is disabled by {disableRunEnvVar}."
        else
            "The fsharp-analyzers CLI is unavailable on the server's PATH. A trusted CLI and its analyzer paths must already be configured; package references alone do not load analyzers."

    let note =
        match configErrors with
        | [] -> reason
        | errors ->
            let details = String.concat "; " errors
            $"{reason} Analyzer configuration was incomplete: {details}"

    jobj
        [ "status", jstr "analyzers_configured"
          "analyzersConfigured", jbool true
          "analyzerPackages", JsonArray(packagesJson) :> JsonNode
          "runnerAvailable", jbool false
          "diagnostics", JsonArray() :> JsonNode
          "counts", emptyCounts ()
          "note", jstr note ]
    :> JsonNode

/// Analyzers configured and a runner was found, but the run errored. Still reports the
/// configured packages; surfaces the error in `note` rather than dropping the signal.
let private emptyFailedResponse (packagesJson: JsonNode array) (error: string) : JsonNode =
    jobj
        [ "status", jstr "run_failed"
          "analyzersConfigured", jbool true
          "analyzerPackages", JsonArray(packagesJson) :> JsonNode
          "runnerAvailable", jbool true
          "diagnostics", JsonArray() :> JsonNode
          "counts", emptyCounts ()
          "note", jstr $"fsharp-analyzers run failed: {error}" ]
    :> JsonNode

let private findingsResponse
    (status: string)
    (note: string)
    (packagesJson: JsonNode array)
    (diags: AnalyzerDiagnostic list)
    (severity: string option)
    (maxResults: int)
    : JsonNode =
    let filtered = applySeverityFilter severity diags
    let page = filtered |> List.truncate (max 1 maxResults)
    let diagnosticsArray = page |> List.map diagnosticToJson |> List.toArray

    jobj
        [ "status", jstr status
          "analyzersConfigured", jbool true
          "analyzerPackages", JsonArray(packagesJson) :> JsonNode
          "runnerAvailable", jbool true
          "diagnostics", JsonArray(diagnosticsArray) :> JsonNode
          "counts", countsNode filtered page.Length
          "truncated", jbool (filtered.Length > page.Length)
          "note", jstr note ]
    :> JsonNode

let okResponse packagesJson diags severity maxResults =
    findingsResponse
        "ok"
        "Analyzer findings from the fsharp-analyzers run — these are ANALYZER diagnostics, NOT compiler diagnostics (use check for compiler errors)."
        packagesJson
        diags
        severity
        maxResults

/// Preserve diagnostics from successful members without presenting an incomplete sweep as ok.
let runFailedResponse packagesJson error diags severity maxResults =
    match diags with
    | [] -> emptyFailedResponse packagesJson error
    | findings ->
        findingsResponse
            "run_failed"
            $"Analyzer coverage is incomplete: {error}. Diagnostics are from successful project runs only."
            packagesJson
            findings
            severity
            maxResults

// ─── Live runner ──────────────────────────────────────────────────────────────────────

type internal RunProcess = string -> string seq -> TimeSpan -> ProcessRunner.ProcessOutput

/// Probe whether the `fsharp-analyzers` CLI is invokable. Returns the resolved command or
/// None when it is not installed or running is disabled. The CLI supports `--help`
/// (including 0.37.2, which rejects `--version`). Probe without loading analyzers.
let internal detectRunner (runProcess: RunProcess) disabled : string option =
    if disabled then
        None
    else
        try
            let result = runProcess "fsharp-analyzers" [ "--help" ] (TimeSpan.FromSeconds(15.0))

            if result.ExitCode = 0 then
                Some "fsharp-analyzers"
            else
                None
        with _ ->
            None

/// Run only the configured CLI with its existing configuration and working directory.
/// A report alone does not prove the CLI finished; confirm the exit and SARIF evidence.
let internal runAnalyzers
    (runProcess: RunProcess)
    (command: string)
    (projectPath: string)
    : Result<AnalyzerDiagnostic list, string> =
    let reportPath =
        Path.Combine(Path.GetTempPath(), $"fslangmcp_analyzers_{Guid.NewGuid():N}.sarif")

    let runTimeout = TimeSpan.FromSeconds(120.0)

    try
        try
            let result = runProcess command [ "--project"; projectPath; "--report"; reportPath ] runTimeout
            // The CLI returns -2 when analyzers emitted errors (254 in Unix exit status).
            let findingsExit = result.ExitCode = -2 || (not (OperatingSystem.IsWindows()) && result.ExitCode = 254)

            if result.ExitCode <> 0 && not findingsExit then
                let stderr = result.StandardError.Trim()
                let prefix = $"fsharp-analyzers exited with code {result.ExitCode}"
                Error(if String.IsNullOrWhiteSpace stderr then prefix else $"{prefix}: {stderr}")
            elif not (File.Exists reportPath) then
                Error $"fsharp-analyzers produced no report (exit {result.ExitCode})."
            else
                match parseSarif (File.ReadAllText reportPath) with
                | Ok findings when findingsExit && not (List.exists (fun d -> d.Severity = "error") findings) ->
                    Error $"fsharp-analyzers exited with code {result.ExitCode} but reported no error-level findings."
                | evidence -> evidence
        with ex ->
            Error ex.Message
    finally
        try
            if File.Exists reportPath then
                File.Delete reportPath
        with _ ->
            ()
