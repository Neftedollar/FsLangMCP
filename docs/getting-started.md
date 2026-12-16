---
title: Getting started
description: Install FsLangMCP, connect an MCP client, and run the core set_project → find → check loop.
---

FsLangMCP is an MCP stdio server that gives AI coding agents real F# compiler semantics — cross-project `find`, a trustworthy `check` verdict, type inspection, rename preview, dead-code detection, and more — via FCS in-process and an FsAutoComplete LSP child process. The single sentence version: it replaces grep with the actual compiler. For the full motivation, see [Why your AI agent shouldn't grep F#](why-agents-grep-fsharp.md).

## Prerequisites

- .NET SDK 10 or later on PATH (`dotnet --version`)

## Install

Install [FsLangMCP from NuGet](https://www.nuget.org/packages/FsLangMcp/) as a global tool.
Before running bootstrap, review [the pinned dependencies](https://github.com/Neftedollar/FsLangMCP#dependency-security-and-updates):
this step can downgrade existing global tools.

```bash
dotnet tool install -g FsLangMcp
fslangmcp --bootstrap-tools
```

FsLangMCP delegates LSP, formatting, and project evaluation to external tools.
Bootstrap reads the exact FSAC, Fantomas, and ProjInfo pins embedded in the
installed FsLangMCP release, installs or downgrades to them, and creates the
Fantomas command alias required by FSAC. It never selects an unreviewed latest
version.

Already installed? Check the [latest release](https://github.com/Neftedollar/FsLangMCP/releases/latest),
run `dotnet tool update -g FsLangMcp`, then rerun bootstrap and restart your MCP client.

## Configure your MCP client

Tell your agent's MCP client where to find the server. The minimal config (works in any client that accepts the standard JSON format):

```json
{
  "mcpServers": {
    "fslangmcp": { "command": "fslangmcp" }
  }
}
```

For per-client instructions — Claude Code, Cursor, Codex, Copilot, generic stdio — see [MCP client configuration](configuration.md).

## The core loop

### Step 1 — initialize once per session

Call `set_project` with the path to your `.fsproj`, `.sln`, `.slnx`, or project directory. A directory is searched recursively when it has no top-level workspace file: one nested project/solution is selected, while multiple candidates return `ambiguous_workspace` so you can choose explicitly. You only need to do this once; the project context persists for all subsequent calls.

```text
set_project { "projectPath": "/abs/quickstart/Quickstart.slnx" }
```

The response includes `readiness` flags (`lsp`, `projectOptions`, `symbolIndex`) and `loadedProjects`. Wait until `readiness.lsp` is `true` before calling LSP-proxy tools. If `symbolIndex` is `false`, follow `symbolIndexState` and the actionable `symbolIndexHint`; `check` and `find`'s own FCS sweep remain available while the FSAC index warms. Only `find`'s zero-hit fallback rides on the index — it reports `fsacFallbackState` when it could not run.

### Step 2 — use `find` and `check` as your primary entry points

**`find`** answers "where is X used or defined?" across every project in the solution. It resolves definitions, references, record-field set sites, and member call-sites in one sweep — no grep noise from comments or unrelated types:

```text
find { "query": "describe", "kind": "definition" }
find { "query": "Order" }
find { "query": "Order", "kind": "field", "field": "Id" }
```

`kind=symbol` includes references; use `kind=definition` for just definitions.
For an exhaustive refactor count, check that `coverage.complete=true` and that you have the
whole site set (`resolution.complete=true` on a single response, or all pages of one cursor
sequence). A final cursor page is not exhaustive by itself. An incomplete response can have no
cursor: fix the coverage problem and restart from page one. A stale or mismatch cursor also
requires a restart; retry the same cursor only when `retrySameCursor=true`.

**`check`** answers "did my edit compile?" with a fresh in-process type-check. It never reports a stale-cache false-clean:

```text
check {}                           // workspace after selecting the solution
check { "scope": "file", "path": "/abs/quickstart/Domain/Order.fs" }
```

`clean` is scoped to the current FCS/check profile. It is not proof that every build
configuration is clean: optimized Release compilation can surface configuration-specific
diagnostics such as FS3511. Before merge or release, run
`dotnet build -c Release --warnaserror`.

### Step 3 — dig deeper as needed

Once you have a base signal from `find` and `check`, the other 33 tools let you go deeper: understand project structure (`fcs_project_outline`, `fcs_file_outline`), diagnose errors (`fcs_explain_diagnostic`, `fcs_suggest_open`), preview refactors (`fcs_rename_preview`, `fcs_refactor_impact`), scan for cleanup candidates (`fcs_dead_code`, `fcs_review_scan`), and more.

### Minimal session example

Restore the [two-project Quickstart](https://github.com/Neftedollar/FsLangMCP/tree/main/examples), substitute its absolute path for `/abs/quickstart`, and wait for both FSAC and project options to be ready.

```text
set_project {"projectPath":"/abs/quickstart/Quickstart.slnx"}
→ Domain and App loaded; readiness.lsp=true, readiness.projectOptions=true
check {}
→ verdict="clean", fresh=true
find {"query":"Order"}
→ 17 sites across both projects
find {"query":"Order","kind":"field","field":"Id"}
→ two record constructions and one field read
find {"query":"describe","kind":"definition"}
→ Domain/Order.fs at 13:8 (1-based line, 0-based column)
fcs_rename_preview {"path":"/abs/quickstart/Domain/Order.fs","line":12,"character":9,"newName":"describeOrder"}
→ crossProject=true, totalEdits=2, fileCount=2 (Domain and App); no writes
```

`textDocument_rename` returns the corresponding `WorkspaceEdit` for the client to apply; the server does not write files.

## Next steps

- **Hands-on examples**: [the quickstart repository](https://github.com/Neftedollar/FsLangMCP/tree/main/examples) — runnable traces for common agent tasks.
- **All 35 tools**: [Tools reference](tools-reference.md) — the complete surface grouped by intent.
- **Troubleshooting**: [Troubleshooting](troubleshooting.md) — symptom-keyed remediation.
- **Multi-agent patterns**: [Agent integration guide](https://github.com/Neftedollar/FsLangMCP/blob/main/AGENT_INTEGRATION.md) — tool-discipline snippets, subagent briefs, and feedback routing.
- **Release checks and their limits**: [Release evidence](https://github.com/Neftedollar/FsLangMCP/blob/main/docs/release-evidence.md).
