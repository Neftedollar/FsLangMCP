# FsLangMCP — semantic F# for your AI coding agent

**Give your agent the F# compiler.** Trace a symbol across projects, type-check an edit, or preview a rename before touching a file. FsLangMCP brings F# compiler semantics to Claude Code, Codex, Cursor, GitHub Copilot and other MCP clients.

[![CI](https://github.com/Neftedollar/FsLangMCP/actions/workflows/ci.yml/badge.svg)](https://github.com/Neftedollar/FsLangMCP/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/FsLangMcp.svg)](https://www.nuget.org/packages/FsLangMcp/)
[![Downloads](https://img.shields.io/nuget/dt/FsLangMcp.svg)](https://www.nuget.org/packages/FsLangMcp/)
[![Target](https://img.shields.io/badge/target-net10.0-blue.svg)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)

[Project site](https://neftedollar.com/FsLangMCP/) · [Get started](https://neftedollar.com/FsLangMCP/guide/getting-started/) · [Connect your MCP client](https://neftedollar.com/FsLangMCP/guide/configuration/) · [Explore the tools](https://neftedollar.com/FsLangMCP/tools/reference/) · [What's new](https://neftedollar.com/FsLangMCP/changelog/releases/)

<p align="center">
  <img src="docs/static/agent-session.gif" width="840"
       alt="An AI agent answering 'where is Order used, and does it compile?' against examples/quickstart: set_project, then check returns clean, then find resolves 17 cross-project Order sites including 9 in App that grep-on-Domain missed. Real MCP calls, no grep." />
</p>
<p align="center"><sub>An agent working a real task against <a href="examples/quickstart"><code>examples/quickstart</code></a> — <code>set_project</code> → <code>check</code> (clean) → <code>find</code> (17 cross-project sites). Real <a href="https://neftedollar.com/FsLangMCP/tools/reference/">MCP calls</a>, no grep.</sub></p>

## Why

Text search misses the semantics F# depends on — partial application, aliased `open`s, shadowed bindings, cross-project uses, record-field set-sites, CE custom-operations — and over-matches comments and strings. FsLangMCP resolves symbols via the real compiler (FCS in-process + FSAC LSP), so your agent gets trustworthy answers instead of grep noise.

In a small A/B test on our own codebase, agents fell back to text search **28% of the time instead of 56%** after we reorganized the tools around common tasks. This compared two earlier tool sets, not the current release. [See the experiment and its limits](https://neftedollar.com/FsLangMCP/concepts/why-semantic-fsharp/#what-we-measured-and-how-honestly).

## Quickstart

**Prerequisites:** [.NET SDK 10 or later](https://dotnet.microsoft.com/download/dotnet) on PATH. Install FsLangMCP as a .NET global tool.

Review [dependency security and updates](#dependency-security-and-updates) before
bootstrapping. Bootstrap reads the manifest embedded in the installed release,
installs or downgrades the global FSAC, ProjInfo, and Fantomas tools to the pinned
versions, and creates the `dotnet-fantomas` command alias required by FSAC formatting.

```bash
dotnet tool install -g FsLangMcp
fslangmcp --bootstrap-tools
```

If your client uses `mcpServers` JSON, add:

```json
{
  "mcpServers": {
    "fslangmcp": { "command": "fslangmcp" }
  }
}
```

For client-specific setup, see [Claude Code](https://neftedollar.com/FsLangMCP/guide/configuration/#claude-code), [Codex](https://neftedollar.com/FsLangMCP/guide/configuration/#codex-openai), [Cursor](https://neftedollar.com/FsLangMCP/guide/configuration/#cursor), or [VS Code with GitHub Copilot](https://neftedollar.com/FsLangMCP/guide/configuration/#vs-code-with-github-copilot).

Call `set_project` with your `.fsproj`, `.sln`, or `.slnx` path, then use `find` to trace a symbol or `check` to type-check.

[Follow the quickstart](https://neftedollar.com/FsLangMCP/guide/getting-started/) · [Try the runnable examples](examples/) · [Troubleshoot setup](https://neftedollar.com/FsLangMCP/guide/troubleshooting/) · [Teach your agent when to use these tools](AGENT_INTEGRATION.md)

## Changelog

[Release notes](https://neftedollar.com/FsLangMCP/changelog/releases/) · [GitHub releases](https://github.com/Neftedollar/FsLangMCP/releases) · [Changelog source](CHANGELOG.md)

## What You Get

35 tools in 8 groups. [Full tools reference](https://neftedollar.com/FsLangMCP/tools/reference/).

### Headline tools

| Tool | What it does |
|------|--------------|
| `find` | Multi-project semantic search, or count-only inventory for 1–50 names in one shared project sweep. Handler-produced success and typed-error responses report fixed phase timings and request-observed project-options/project-use cache decisions; SDK binding, transport, and health responses are outside that contract. Legacy site-search calls and their stateless v2 cursor contract are unchanged. |
| `check` | One trustworthy verdict (`clean`/`errors`/`unknown`) for the current FCS/check profile. Default mode is a fresh FCS check; fast FSAC mode returns `clean` only with complete current coverage. An `unknown` caused by SDK/preflight failure includes a typed `blockingReason`. Project scope warns that downstream consumers were not checked; workspace scope requires a solution or directory. |

Narrow an ordinary site search when you need only one project, or request counts for several
names without source snippets:

```text
find { "query": "OrderId", "kind": "symbol", "scope": "project", "projectPath": "src/Core/Core.fsproj" }
find { "queries": ["OrderId", "OrderService"], "projectPath": "src/Core/Core.fsproj", "scope": "project" }
```

The paths are illustrative. Inventory rows keep independent definition/reference/unique-site
totals and point into the shared `projectLedger`. Its `testProjectDetection` value identifies the
project-health XML/package heuristic: `isTestProject=true` means recognized test project,
`false` means unmarked project, and a missing project reports `null`. These groups are not proof of
test or production execution. An incomplete count is a lower bound; narrow the project, split the
query batch, or retry with a larger `timeoutMs` before treating zero as absence. See the
[`find` guide](https://neftedollar.com/FsLangMCP/tools/details/#count-only-inventory) for the full contract.

`check` is the fast semantic edit loop, not the final Release gate. A `clean` verdict covers the
compiler options in its current FCS/check profile; configuration-specific diagnostics such as
Release-only FS3511 can still appear under optimized compilation. Before merge or release, run
`dotnet build -c Release --warnaserror`.

### Notable response fields

`check` reports `clean` only for what it checked. With workspace scope, `projectsMissing`
counts projects that the solution declares but that do not exist on disk; each has a
`perProject` row, and the verdict is then `errors` or `unknown`. With project scope,
`blockingReason.errorKind: "path_not_in_project"` means the checked project does not
compile the requested `path`. For a snippet checked against a solution without a `path`,
`projectSelectionNote` says which project was used.

`fcs_tests_for_symbol` reports `complete: false` when a solution member is missing or a
test project has compile errors; `coverage.projectsMissing` and
`coverage.projectsWithErrors` count them. `find` with file scope reports
`path_not_in_project` when the project does not compile that file.

These tools answer `status: "partial"` when they could not cover everything:

| Tool | `partial` means |
|------|-----------------|
| `fcs_review_scan` | a file did not parse (`parseErrors`), or a file or project is missing or unreadable (`unresolvedFiles`) |
| `fcs_check_compile_order` | some projects could not be checked (`projectsFailed`); `error` when none could |
| `fcs_public_api` | the project has compile errors (`errorCount`) or missing sources (`missingFiles`), so declarations may be absent |
| `fcs_project_outline` | see `coverage`; without a filter, `nextCursor` still continues after a file that failed |

`fcs_signature_status` rows have `fullName`, and declarations are matched by kind and full
name. Members of a type are not compared. In `project_health`, `lastBuildSucceeded` is
`null` when a source or the project file is newer than the built assembly.

When only a file is given, the server uses the nearest project that lists that file, or
that may include it through a glob or import. It does not evaluate a project that does
not list the file.

Trusted `check` diagnostics can include `resolvedType` and `resolvedConstructorRange`
when a type mismatch points exactly to a constructor call or one of its arguments.
`resolvedType` is the compiler-resolved fully qualified type definition name (including
FCS generic arity, such as ``FSharp.Data.Adaptive.HashSet`1``).
The range identifies the constructor name using the same coordinates as other diagnostic
ranges. This helps expose collisions between opened namespaces without guessing which
alternative the caller intended. Original compiler messages and ranges remain unchanged.
The fields are absent when constructor identity or attribution is uncertain, and in fast mode.

### Navigate / understand

| Tool | What it does |
|------|--------------|
| `set_project` | Initialize or switch FSAC/LSP context. Results are bound to the active project and session generation; a no-restart cross-project switch is rejected. |
| `project_health` | Fast read-only preflight: options readiness, source files, analyzer setup, test project discovery. No build, no tests. |
| `fcs_project_outline` | Deadline-bounded project outline (default `timeoutMs=60000`). `coverage` reports requested/scanned/timed-out/failed/not-started files; filtered incomplete discovery returns no continuation cursor. Direct test projects include compile sources while result/build artifacts stay excluded. |
| `fcs_file_outline` | Per-file outline with attributes, bounded/truncation-aware CustomOperation and diagnostic arrays, and a hard serialized-response guard; `summaryOnly=true` (default) keeps token cost low. |
| `fsharp_project_inspect` | Read-only `.fsproj` inspection: compile order, references, signature/implementation pairing. |
| `fcs_symbol_at_word` | Tolerant symbol lookup by line + word — no exact cursor column needed. |
| `fcs_get_project_options` | Get compiler `OtherOptions` for a `.fsproj` via proj-info. Diagnostic helper. |

### Diagnose / fix

| Tool | What it does |
|------|--------------|
| `fcs_explain_diagnostic` | Plain-language explanation + repair hints for a compiler diagnostic code (e.g. FS0039). |
| `fcs_diagnostic_fixes` | Fetch a file's diagnostics and request code-action fixes, grouped per diagnostic. |
| `fcs_check_compile_order` | Detect when FS0039 is a compile-order problem, not a missing `open`. |
| `fcs_suggest_open` | Given an unresolved symbol name, return ranked `open` directive candidates. |

### Refactor preview

| Tool | What it does |
|------|--------------|
| `fcs_rename_preview` | Preview a semantic rename's full impact (edits grouped by file, with before/after text) without writing. |
| `fcs_refactor_impact` | Blast-radius preview: uses, tests, compile order, public API — all orchestrated in one call. |
| `fcs_make_internal_visible` | Preview removing `private` from a declaration selected by line; `character` is required but ignored. Writes nothing. |
| `fcs_tests_for_symbol` | Coverage-aware, bounded test-project sweep. Returns reference sites plus enclosing test names, separate site/unique-test counts, pagination, and per-project failure/timeout evidence. |

### Review / cleanup

| Tool | What it does |
|------|--------------|
| `fcs_dead_code` | List likely-unused `private`/`internal` bindings as cleanup candidates. |
| `fcs_review_scan` | Scan source for AST-level review candidates: match wildcards, `mutable`, blocking calls, casts, reflection. |
| `fcs_public_api` | Emit the project's full public API surface in stable order — useful for API-diff snapshots. Module values use `name: type` signatures, with `(mutable)` for mutable bindings. |
| `fcs_signature_status` | Report `.fsi`-vs-impl drift: members hidden from signature or stale in signature. |
| `fcs_create_file_plan` | Plan where a new `.fs` file belongs in compile order; writes nothing. |

### Analyzers

| Tool | What it does |
|------|--------------|
| `fcs_analyzer_diagnostics` | Report F# analyzer diagnostics (SARIF-backed, grouped by analyzer and severity). |
| `fcs_analyzer_setup_preview` | Plan what to add to enable analyzers in a `.fsproj`; writes nothing. |

### NuGet / types

| Tool | What it does |
|------|--------------|
| `fcs_nuget_types` | Enumerate types in one referenced assembly, by NuGet package id or by the assembly `SimpleName` it ships (exact, case-insensitive). |
| `fcs_nuget_members` | Enumerate members of one type, including metadata accessibility, abstractness, and generic constraints. |
| `fcs_referenced_symbols` | Substring search across all referenced assemblies (NuGet + framework). |

### Exact-position helpers

The raw `textDocument_*` tools and `fsharp_signature_data` require `set_project`
and LSP readiness. `fcs_signature_help` runs in-process with FCS project context.
Prefer the semantic tools above for free-form agent flows.

| Tool | What it does |
|------|--------------|
| `textDocument_completion` | Raw LSP completion at an exact position. |
| `textDocument_formatting` | Raw LSP formatting via Fantomas; returns edits, does not write to disk. |
| `textDocument_codeAction` | Raw LSP code-action proxy (with empty diagnostic context). |
| `textDocument_rename` | Raw LSP semantic rename; returns `WorkspaceEdit`. |
| `fcs_signature_help` | Exact-position FCS signature help around a call site. |
| `fsharp_signature_data` | Structured FSAC `fsharp/signatureData` at an exact call-site position. |

### Meta

| Tool | What it does |
|------|--------------|
| `fslangmcp_version` | Reports the running server's version, which may differ from the on-disk installation. Pass `{}`. |
| `fsharp_runtime_status` | Read-only runtime snapshot: heap/GC, FCS cache, project-options load/reload telemetry (`evaluationMode="isolated_helper"`), FSAC working set, and `process.threads`; emits a heuristic restart warning above the anomalous thread threshold. |

## Example Agent Session

Restore the [two-project Quickstart](examples/README.md), substitute its absolute path for `/abs/quickstart`, and wait for both FSAC and project options to be ready.

```
1. set_project  {"projectPath": "/abs/quickstart/Quickstart.slnx"}
   → Domain and App loaded; readiness.lsp=true, readiness.projectOptions=true

2. check  {}
   → verdict="clean", fresh=true

3. find  {"query": "Order"}
   → 17 sites across both projects

4. find  {"query": "Order", "kind": "field", "field": "Id"}
   → two record constructions and one field read

5. find  {"query": "describe", "kind": "definition"}
   → Domain/Order.fs at 13:8 (1-based line, 0-based column)

6. fcs_rename_preview  {"path": "/abs/quickstart/Domain/Order.fs", "line": 12, "character": 9, "newName": "describeOrder"}
   → crossProject=true, totalEdits=2, fileCount=2 (Domain and App); no writes
```

To rename for real, request `textDocument_rename` and apply its returned `WorkspaceEdit` in the client. Neither tool writes files. A fresh `check` is an FCS verdict, not a substitute for your Release build or tests.

## Runtime Options

Command-line args:

- `--project <path>` / `-p <path>` — pre-load a project on startup
- `--fsac-command <cmd>` — override the `fsautocomplete` executable
- `--fsac-args "<args>"` — pass extra args to FSAC
- `--bootstrap-tools` — install or downgrade global runtime tools to the versions pinned by this release
- `--version` — print the packaged FsLangMCP version and exit

Environment fallbacks: `FSAC_COMMAND`, `FSAC_ARGS`, `FSA_PROJECT_PATH`.

### Garbage collector

FsLangMCP ships with **Workstation GC + Concurrent GC** baked in via `runtimeconfig.template.json`. This is the recommended profile for stdio MCP servers per [FsMcp's runtime tuning guide](https://github.com/Neftedollar/FsMcp/blob/main/docs/runtime-tuning.md): FCS workloads are bursty (load → idle → next request), and Server GC's "don't release until OS pressure" produces alarming RSS growth on dev laptops. Override if needed:

- `DOTNET_gcServer=1` — opt into Server GC (higher throughput, holds memory longer)
- `DOTNET_GCHeapHardLimitPercent=0xA` — cap heap at 10% of RAM (either GC mode)

## MCP Stdio Config

**Installed tool:**

```json
{
  "mcpServers": {
    "fsharp": {
      "command": "fslangmcp",
      "args": ["--project", "/absolute/path/to/App.fsproj"]
    }
  }
}
```

**Local dev (without install):**

```json
{
  "mcpServers": {
    "fsharp": {
      "command": "dotnet",
      "args": [
        "run", "--project", "/path/to/FsLangMcp.fsproj",
        "--", "--project", "/absolute/path/to/App.fsproj"
      ]
    }
  }
}
```

## Parallel Agent Usage

Pass `projectPath` explicitly on every FCS tool call — FCS tools cache project-wide results per resolved `.fsproj`, so agents targeting different projects share no stale caches.

```json
{ "path": "/absolute/path/to/File.fs", "projectPath": "/absolute/path/to/App.fsproj" }
```

Concurrency limits:

- `FSLANGMCP_MAX_CONCURRENT_FCS=2`
- `FSLANGMCP_SEMANTIC_WARMUP=0` disables upfront semantic warm-up. By default, project selection (including `--project` / `FSA_PROJECT_PATH`) warms the shared `find` cache for up to eight loaded F# projects, waiting up to 20 seconds. `set_project` reports `semanticWarmup.selected`, `warmed` and `complete` separately from readiness. Searches still analyze uncovered or changed projects on demand; a start without a selected project does no warm-up.
- LSP tools are always serialized. FSAC owns one mutable workspace, so LSP concurrency is intentionally not configurable.

Process and RPC timeouts (milliseconds):

- `FSLANGMCP_LSP_STARTUP_TIMEOUT_MS=60000`
- `FSLANGMCP_LSP_REQUEST_TIMEOUT_MS=30000`
- `FSLANGMCP_PROJ_INFO_TIMEOUT_MS=120000`
- `FSLANGMCP_BOOTSTRAP_TIMEOUT_MS=300000`
- `FSLANGMCP_PROCESS_OUTPUT_LIMIT_CHARS=4194304` (per redirected stream; excess output is drained but not retained)

## Response Shape

- **Success**: `{"status": "ok", ...fields}` or `{"status": "ok", "result": <payload>}`
- **Not ready**: `{"status": "not_ready", "message": "..."}` — FSAC workspace still loading
- **Wrong FSAC context**: `{"status": "context_mismatch", "contextMatched": false, ...}`
- **Restart required**: `{"status": "restart_required", ...}` — a live FSAC belongs to another project and the requested no-restart switch was not applied
- **Invalid args**: `{"status": "invalid_args", "message": "..."}` — required arg blank/missing
- **Infrastructure failure**: `{"status": "infrastructure_error", "errorKind": "...", "message": "..."}`

`set_project` keeps the boolean readiness flags for compatibility and adds
`readiness.symbolIndexState` / `readiness.symbolIndexHint` when the symbol index
is not ready. `lspRestartRequested` reports intent; legacy `lspRestarted` keeps
mirroring that request, while `lspReplacedExistingProcess` reports whether a
running FSAC process was actually replaced. FSAC-derived responses include
`activeProjectPath`, `contextMatched`, and `sessionGeneration`.

`find` has its own completeness contract: `status="partial"` means matches were
found but some projects were not analyzed; `status="unknown"` plus
`resolution.matched=null` means absence could not be proven. Separately,
`coverage.complete` says whether the project sweep finished, while
`resolution.complete` says whether this response delivered the entire site set; follow
`truncated` / `nextCursor` and verify `totalEstimate.sites` before treating a refactor count as
exhaustive. A v2 cursor may be retried with a different `maxResults` or `timeoutMs`, but changing
any result-shaping input returns `cursor_query_mismatch`; a changed source/result/coverage stream
returns `cursor_stale`, including removal of the last or selected declared solution member.
Deadline-incomplete initial pages have no cursor and require a restart; deadline-incomplete
continuations return no sites with `retrySameCursor=true`. This also applies when constructing
the final validation-error response exhausts the deadline: a well-formed continuation returns
`cursor_validation_incomplete` and can be retried to obtain the actual validation result.
Malformed cursors and invalid/missing-context requests keep their typed rejection routes.
`check(path="script.fsx")` uses the script's own SDK, `#r`/NuGet and relative `#load`
context, rather than an active project's references. It never evaluates the script:
`scope="script"`, `mode="fsx"`, `optionsSource="script"`, `scriptPath`, `sourceFiles`,
and `evaluated=false` describe that coverage. Package reference resolution can run restore.
Missing exact SDK pins and timeouts yield `unknown` with a structured blocker.

`check(compact=true)` groups repeated diagnostics before the default 50-row cap.
`diagnosticsGrouped`, `diagnosticGroupCount`, `surfacedDiagnosticCount`, and `maxDiagnostics`
describe the presentation; each group retains a full representative and adds `count`, up to
20 additional `locations`, `locationsTruncated`, and `omittedLocationCount`.
`diagnosticsTruncated` reports omitted rows, not hidden severity levels or grouped occurrences.
Use `compact=false, maxDiagnostics=1000` (or a narrower scope) for individual ranges.
The full counts, `belowSeverityFloorCount`, and verdict are unchanged by grouping or row limits.
`responseBudgetChars` caps the complete production JSON at 60,000 UTF-16 code units.
`responseTruncatedByBudget`, `diagnosticsTruncatedByBudget`, and `responseSizeHint` distinguish
size-driven reductions from requested row limits. Oversized coverage metadata returns a bounded
`unknown`/`check_response_metadata_exceeds_budget` response rather than partial coverage as clean.

`check(speed="fast")`
similarly exposes expected/received/missing/stale file coverage and never turns an
incomplete empty snapshot into `clean`.

For capped linked-field type alternatives, `siteTypeAlternativesOmitted` reports how many
alternatives were omitted and `siteTypeAlternativesOffset` identifies the first omitted index.
These per-site values are independent of page size and response budget.

LSP positions (`line`, `character`) are **0-based**.

## Development Commands

```bash
just restore
just check    # build + tests
just analyze  # F# analyzers via FSharp.Analyzers.Build
```

Wired analyzers: `Ionide.Analyzers`, `G-Research.FSharp.Analyzers`, `FSharp.Analyzers.Build`.

For local development, restore the local analyzer tool:

```bash
dotnet tool restore
```

## Known Issues

- LSP proxy tools return `{"status": "not_ready"}` if called before `fsautocomplete` finishes loading. `set_project` waits up to 30 seconds for workspace readiness; the preceding RPC handshake has its own configurable 60-second timeout and kills/reset FSAC on expiry.
- FCS does not expose cancellation once synchronous compiler work has started.
  `find` and project/workspace `check` still return at their requested deadline;
  identical retries share the real in-flight worker, while a different key is
  rejected as busy instead of joining an unbounded queue. The admitted worker
  may continue until FCS returns. Restart FsLangMCP to terminate a genuinely
  stuck in-process compiler operation.
- For source queries, use the project that actually lists the file, including linked sources or project-listed files whose unsaved text you supply. An unrelated project does not make a file reachable. Use standalone script checking for `.fsx` files outside a project; it does not sweep the solution.
- If `fcs_rename_preview` reports `file_not_found`, correct the path or send the unsaved buffer in `text`. Version 0.21.0 reported this case as `disconnected` even when FSAC was healthy.
- `project_health` can summarize solution members; for an ambiguous directory, choose an explicit `.fsproj`, `.sln` or `.slnx`.
- `dotnet tool update -g FsLangMcp` does not affect an already-running server process — it's long-lived once your MCP client spawns it. Call `fslangmcp_version` to confirm which version is actually running rather than assuming the on-disk one; version-sensitive testing needs a fresh MCP connection. See [Troubleshooting version skew](https://neftedollar.com/FsLangMCP/guide/troubleshooting/#version-skew-tools-behave-differently-than-expected).

## About Tool Dependencies

`dotnet tool` packages cannot automatically install other global tools during
installation. The reviewed compatibility set is pinned in
[`dotnet-tools.json`](dotnet-tools.json):

- `fsautocomplete` `0.83.0`
- `ionide.projinfo.tool` `0.74.2`
- `fantomas` `7.0.5`

Install that exact set (including FSAC's required Fantomas command alias) for
normal use:

```bash
fslangmcp --bootstrap-tools
```

For repository development, `just runtime-tools` materializes the same versions
under `.runtime-tools/`, and `just live-fsac` performs a real MCP → FSAC and
ProjInfo smoke. Both paths validate the same exact root manifest; the repository
path is isolated from any other globally installed tools.

### Dependency security and updates

The FsLangMCP package graph and the libraries bundled inside separately installed
runtime tools are different audit scopes. The pins above include advisory-listed
MessagePack (FSAC/Fantomas) and System.Drawing.Common (ProjInfo) assemblies.
[#170](https://github.com/Neftedollar/FsLangMCP/issues/170) records the affected
versions and the reachability assessment. No exploit was demonstrated in the
supported flows assessed there; that is **not proof of safety**. Running a tool
as a child process is not a security sandbox.

Changing a NuGet reference in FsLangMCP or your project does not replace those
bundled assemblies. FsLangMCP can adopt compatible upstream fixes or a verified
replacement, but documenting the risk does not remove the vulnerabilities.

- Keep your .NET SDK and project dependencies updated. Use
  [NuGet Audit](https://learn.microsoft.com/en-us/nuget/concepts/auditing-packages)
  for direct and transitive project dependencies; a clean project audit does not
  cover the libraries bundled inside installed tools.
- Follow [FsLangMCP releases](https://github.com/Neftedollar/FsLangMCP/releases)
  and security updates from FSAC, Fantomas, and ProjInfo. After updating FsLangMCP,
  rerun `fslangmcp --bootstrap-tools` and restart your MCP connection. Bootstrap
  selects the installed release's exact reviewed pins, not the latest upstream
  versions, and can downgrade manually updated tools. Reinstalling unchanged pins
  does not remediate their advisories; newer tool versions need compatibility and
  dependency checks before they enter the supported set.
- Load only projects you trust. Use an isolated environment for untrusted code;
  do not treat the MCP server or its child processes as a security boundary.
  Reading a project evaluates it with MSBuild, which can run code from the project and
  its imports. For a directory or solution this covers every member: `project_health`
  with `workspacePath` evaluates each `.fsproj` below that directory.
- FsLangMCP starts its own tools from `PATH` only. FSAC starts `dotnet` itself when it
  formats code, and .NET looks in the current directory (the workspace root) first.

Treat this as a documented dependency risk, not an advisory-free toolchain. If
your security policy disallows these dependencies, do not use the affected
toolchain until a suitable remediation is available.
