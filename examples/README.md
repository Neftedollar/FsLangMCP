# FsLangMCP — Quickstart Example

[Project site](https://neftedollar.com/FsLangMCP/) · [Installation](https://neftedollar.com/FsLangMCP/guide/getting-started/) · [Client setup](https://neftedollar.com/FsLangMCP/guide/configuration/) · [Tool reference](https://neftedollar.com/FsLangMCP/tools/reference/)

This folder contains a minimal two-project F# solution designed to let you verify
FsLangMCP works end-to-end in under three minutes. It demonstrates the two headline
tools — `find` (cross-project semantic search) and `check` (compile verdict) — on a
case where naive text search falls short.

**Time to first success: ~3 minutes.**

---

## What is in `quickstart/`

```
quickstart/
├── Quickstart.slnx          ← two-project solution
├── Domain/
│   ├── Domain.fsproj        ← library: defines Order
│   └── Order.fs             ← type Order + module Order (describe, isLargeOrder)
└── App/
    ├── App.fsproj           ← console app, references Domain
    └── Program.fs           ← constructs Order values, calls Order.describe
```

The cross-project contrast encoded here:

```
rg "Order" examples/quickstart/Domain/    # finds the definition — misses App/
find(query="Order")                       # sweeps both projects, returns all sites
```

`Order` is defined in `Domain/Order.fs` and constructed in `App/Program.fs`. A
search scoped to one project misses the other's use sites. `find` resolves across
every `.fsproj` in the solution via the F# compiler — no text matching.

---

## Prerequisites

| Requirement | Check |
|-------------|-------|
| .NET SDK 10+ on PATH | `dotnet --version` → `10.x` |
| FsLangMCP installed | `dotnet tool install -g FsLangMcp` |
| FSAC toolchain | `fslangmcp --bootstrap-tools` (one-time) |
| An MCP-capable agent | Claude Code, Cursor, Copilot CLI, Codex |

The `--bootstrap-tools` step fetches the supported `fsautocomplete`, Fantomas,
and `ionide.projinfo.tool` versions and creates the Fantomas command alias FSAC
expects. Run it once after install; it writes nothing into the example project.

---

## MCP server config

Add to your agent's MCP config. For Claude Code, use `.mcp.json` in the repo root:

```json
{
  "mcpServers": {
    "fslangmcp": { "command": "fslangmcp" }
  }
}
```

Same `{ "command": "fslangmcp" }` entry for Cursor (`.cursor/mcp.json`) and any
other stdio MCP client. The server is a dotnet global tool on PATH — no working
directory, no environment variables, no wrapper script needed.

---

## First success path

Run `dotnet restore /absolute/path/to/examples/quickstart/Quickstart.slnx` first,
then make these tool calls in order. The abbreviated responses omit fields.
The counts and cross-project rename were checked over stdio with live FSAC on
the working build; they are not a promise about older installed packages.

### 1. Load the solution

Tool: **`set_project`**

```json
{ "projectPath": "/absolute/path/to/examples/quickstart/Quickstart.slnx" }
```

> Substitute the real absolute path. The server accepts `.slnx`, `.sln`, `.fsproj`,
> or a directory.

Response shape:

```json
{
  "status": "ok",
  "result": {
    "lspRestartRequested": true,
    "lspRestarted": true,
    "lspReplacedExistingProcess": false,
    "workspaceLoadStatus": "ready",
    "loadedProjects": [
      "…/Domain/Domain.fsproj",
      "…/App/App.fsproj"
    ],
    "readiness": {
      "lsp": true,
      "projectOptions": true,
      "symbolIndex": false,
      "symbolIndexState": "warming"
    }
  }
}
```

`result.readiness.symbolIndex` can start false while the index warms in the
background. `check` and `find` remain available when `projectOptions` is true.

---

### 2. Get a compile verdict

Tool: **`check`** — no arguments needed.

```json
{}
```

Response shape:

```json
{
  "status": "succeeded",
  "verdict": "clean",
  "analyzed": true,
  "scope": "workspace",
  "speed": "trusted",
  "errorCount": 0,
  "warningCount": 0,
  "infoCount": 0,
  "totalDiagnostics": 0,
  "belowSeverityFloorCount": 0,
  "fresh": true,
  "groundTruth": true,
  "diagnostics": []
}
```

`verdict` is one of `clean | errors | unknown`. `fresh: true` means the check ran
a new in-process FCS type-check, not a stale cached snapshot. This solution
produces a clean verdict. `totalDiagnostics` always equals
`errorCount + warningCount + infoCount` — it counts every severity, including
Info/Hidden, so it can be larger than `errorCount + warningCount` alone or than
`diagnostics.length`; `belowSeverityFloorCount` (plus a `diagnosticsNote` when
it's nonzero) explains the gap when the `severity` floor excludes diagnostics
from the list.

---

### 3. Find the cross-project usages of `Order`

Tool: **`find`**

```json
{ "query": "Order" }
```

Response shape (abbreviated — `sites` contains one entry per project here for
readability; your run will show all sites):

```json
{
  "status": "succeeded",
  "query": "Order",
  "kind": "auto",
  "exact": true,
  "resolution": {
    "matched": true,
    "kindResolved": "auto",
    "scopeResolved": "workspace",
    "projectsSwept": 2,
    "via": "fcs-multiproject-sweep",
    "fcsSiteCount": 17,
    "fsacFallbackHits": 0
  },
  "projectsSwept": 2,
  "totalSites": 17,
  "breakdown": {
    "definitions": 2,
    "references": 5,
    "fieldSetLiteral": 6,
    "fieldSetUpdate": 0,
    "fieldSetMutation": 0,
    "fieldPattern": 0,
    "fieldRead": 4,
    "memberUsages": 0
  },
  "sites": [
    {
      "file": "…/Domain/Order.fs",
      "range": { "startLine": 4, "startColumn": 5, "endLine": 4, "endColumn": 10 },
      "kind": "definition",
      "project": "Domain",
      "symbolFullName": "Domain.Order",
      "lineText": "type Order = {"
    },
    {
      "file": "…/App/Program.fs",
      "range": { "startLine": 4, "startColumn": 8, "endLine": 4, "endColumn": 10 },
      "kind": "field-set-literal",
      "project": "App",
      "symbolFullName": "Domain.Order.Id",
      "lineText": "    [ { Id = 1; Customer = \"Alice\"; Amount = 250.00m }"
    }
  ],
  "scopeNote": "find swept 2 member projects of '…/Quickstart.slnx'. To narrow to just one project (faster, but misses cross-project usages), pass its .fsproj as projectPath."
}
```

Key observation: `resolution.projectsSwept = 2` and 17 sites appear from **both**
projects — 8 in `Domain/Order.fs` (definitions, references, field reads) and 9 in
`App/Program.fs` (references and field-set literals).
`rg "Order" examples/quickstart/Domain/` would return only the Domain sites.

Each site carries `file`, `range` (1-based startLine/endLine, 0-based
startColumn/endColumn), `kind` (definition | reference | field-set-literal |
field-set-update | field-set-mutation | field-pattern | field-read |
member-usage), `project`, `symbolFullName`, and `lineText`.

Add `"includeSiteTypes": true` to a `kind=field` call and each field-site row also
carries `siteType` — the field's type as the current typecheck resolves it at that
site — plus a top-level `siteTypes` ledger. It reports today's type only; after
editing the sites, run `check` for the post-edit verdict.

Every response that completes a sweep also carries a top-level `scopeNote` —
here it names the 2 projects actually swept and the recipe (a single `.fsproj`
`projectPath`) to narrow to one project next time.

---

### 4. Outline a file

Tool: **`fcs_file_outline`**

```json
{ "path": "/absolute/path/to/examples/quickstart/Domain/Order.fs" }
```

Response shape (`summaryOnly=true` is the default — returns type/module headers only,
no per-member signatures):

```json
{
  "status": "succeeded",
  "file": "…/Domain/Order.fs",
  "summaryOnly": true,
  "count": 7,
  "memberCounts": { "record": 1, "module": 1, "function_or_value": 2, "field": 3 },
  "entries": [
    {
      "name": "Order",
      "kind": "record",
      "fullName": "Domain.Order",
      "range": { "startLine": 3, "startColumn": 0, "endLine": 8, "endColumn": 1 }
    },
    {
      "name": "Order",
      "kind": "module",
      "fullName": "Domain.Order",
      "range": { "startLine": 10, "startColumn": 0, "endLine": 18, "endColumn": 28 }
    }
  ]
}
```

Pass `summaryOnly: false` to request full per-member signatures. Use
`fcs_project_outline` with a `.fsproj` for a project overview.

### 5. Inspect a cross-project rename without writing files

`find {"query":"Order","kind":"field","field":"Id"}` returns two record
constructions and one read. To locate the callable instead, run
`find {"query":"describe","kind":"definition"}`. Its range starts at `13:8`
in `Domain/Order.fs` (1-based line, 0-based column).

Use the zero-based line and a column inside the identifier for `fcs_rename_preview`:

```json
{"path":"/absolute/path/to/examples/quickstart/Domain/Order.fs","line":12,"character":9,"newName":"describeOrder"}
```

Expect `crossProject=true`, `totalEdits=2` and `fileCount=2`: one edit in
`Domain/Order.fs` and one in `App/Program.fs`. For the raw `WorkspaceEdit`,
call `textDocument_rename` with the same arguments. Neither writes to disk;
inspect and apply the edit in the client if you intend to rename.

---

## What just happened

The agent got compiler-resolved, cross-project answers — no grep.

FCS loaded both projects, resolved symbol references across the project boundary,
and returned structured site data (file, range, kind, lineText) for `Order` in
the solution. The `check` call was a fresh FCS type-check; it did not run the
build or the console app.

---

## Verify the example builds

```bash
cd examples/quickstart
dotnet restore
dotnet build   # → Build succeeded. 0 Warning(s). 0 Error(s).
dotnet run --project App/App.fsproj
# Order #1 for Alice: $250.00
# Order #2 for Bob: $1500.00 [LARGE]
```

---

## End-of-run summary

- **Cross-project find demonstrated**: `Order` is defined in `Domain/Order.fs` and
  constructed in `App/Program.fs`. `find(query="Order")` returns sites from both
  projects; searching `Domain/` alone misses the sites in `App/`.

- **Build result**: `dotnet build` exits 0 with 0 warnings and 0 errors on .NET 10.

- **Grep-vs-find contrast encoded**: field-set-literal sites in `App/Program.fs`
  (`{ Id = 1; ... }`) are invisible to a text search scoped to the Domain project.
  `find` resolves them via the F# compiler across the project boundary.

- **`check` gives a fresh verdict**: `verdict: "clean"`, `fresh: true`,
  `groundTruth: true` — not a stale cache read.

- **Rename preview is read-only**: FSAC reports edits in both projects, with no
  change to either source file.
