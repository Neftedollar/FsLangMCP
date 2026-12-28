---
title: Tools reference
description: All 35 FsLangMCP tools, grouped by intent with parameters, defaults, and response behavior.
toc:
  from: 2
  to: 2
---

FsLangMCP exposes 35 tools over MCP stdio, grouped below by intent. Start with `find` and `check` — they cover the two most common agent questions ("where is X?" and "did my edit compile?"). The other 33 tools provide deeper access to specific compiler, LSP, and project capabilities.

Input positions (`line`, `character`) are **0-based**. FCS output ranges may use 1-based lines; see each tool's response contract. `projectPath` is optional on most tools after `set_project` — it falls back to the active project.

Arguments are **strictly typed JSON** (since v0.15.0): string-encoded scalars such as `"42"` or `"true"` are not coerced into numeric or boolean fields and fail with a structured invalid-arguments error. Send `42` and `true`, not their quoted forms.

---

## Headline tools

These two tools replace the legacy search/check entry points removed in v0.11.0. Reach for them first.

### `find`

**Purpose:** Multi-project semantic search — definitions, references, record-field set sites, and member call-sites — resolved by FCS, unioned across every solution `.fsproj`.

**Key args:**
- `query` — symbol name, dotted suffix, or qualified name for legacy site search; pair with
  `countsOnly=true` for a one-name count-only inventory
- `queries` — 1–50 distinct non-blank names after trimming; selects count-only inventory and
  cannot be combined with `query`
- `countsOnly` — defaults to `true` with `queries`; omitted for legacy single-query site search
- `kind` — `auto` | `symbol` | `members` | `field` | `definition` | `position`. `symbol` includes definitions and references; `definition` returns only definitions. `auto` (default) unions symbol/member/field sites.
- `member` — narrow to a specific member name when `kind=members`
- `field` — with `kind=field`, `query` is the declaring record type and `field` selects its field;
  alternatively use exact `query="Card.Name"` without `field`. Bare field names are not resolved
- `scope` — `auto` | `file` | `project` | `workspace` (default: `auto`); file requires `path`, project requires one member `.fsproj`
- `contextLines` — non-negative requested surrounding source-line count (default: `0`);
  delivery is capped at 8 lines per side and every source-line snippet at 512 UTF-16 code units
- `includeSiteTypes` — add `siteType` (the field's type as resolved TODAY) to every record-field row (default: `false`)
- `maxResults` — page size from 1 to 1000 (default: `80`)
- `timeoutMs` — non-negative end-to-end budget including admission, resolution, discovery,
  sweep, fallback, and bounded response construction; `0` returns an immediate typed timeout
  (default: `120000`)
- `cursor` — a stateless v2 continuation issued by `find`; it is bound to the canonical request
  and complete result stream, while `maxResults` and `timeoutMs` may change between pages

**Use when:** "Where is `X` defined?", "What calls `OrderId`?", "Which files set this record field?"

**Position mode:** `kind=position` requires a single `query` plus `path` and 0-based `line`.
The symbol name is resolved from the line rather than from `query`. Optional `word` filters the
candidates even when a 0-based `character` is supplied. With `character`, select the candidate at
that column or the first candidate if none covers it. Without `character`, omit the 0-based
`occurrence` or pass `-1` for the first candidate; an oversized value selects the last.
Values below `-1` are invalid even when `character` is supplied.

**Inventory:** omitted/`auto` `kind` becomes `symbol`; `definition` is the only other supported
kind. Exact matching is the default and `exact=false` means case-insensitive substring matching,
not wildcards. Inventory returns no sites or snippets. Each query has independent
definition/reference/unique-site totals, matched-symbol ambiguity evidence, and `perProject`
counts pointing into the shared normalized `.fsproj` `projectLedger`. Linked physical
ranges de-duplicate independently as definitions and references; `uniqueSites` is their union, so
cross-project classification differences can make `definitions + references > uniqueSites`.
They also count once in every compiling project, and overlapping query rows are not a union.
`categoryCountsMayOverlap=true` records this rule. Incomplete counts are lower bounds: incomplete
zero is indeterminate, while only complete zero is `not_found`. `ambiguous=true` is conclusive,
`false` requires complete counts with at most one matched symbol, and incomplete non-ambiguous
evidence returns `null`.

Inventory has no v1 pagination and rejects member/field/position selectors, `includeSiteTypes=true`,
positive `contextLines`, cursors, and `queries` with `countsOnly=false`. A complete serialized
inventory above 60,000 UTF-16 code units returns `find_inventory_response_budget`; split the batch
or narrow to one project, for example:

```text
find { "queries": ["OrderId", "OrderService"], "scope": "project", "projectPath": "src/Core/Core.fsproj" }
```

`testProjectDetection="project_health_heuristic"` identifies the syntactic XML/package grouping:
`isTestProject=true` means recognized test project, `false` means unmarked project, and a missing
project reports `null`. Inherited or conditional MSBuild properties may not be recognized, while
unreadable XML currently falls back to `false`. Validate important groups; neither value proves
test or production execution, and a reference does not prove behavioral coverage.

**Sweep breadth:** every legacy site-search response that completes a sweep carries
`resolution.scopeResolved`, top-level `projectsSwept`, and a `scopeNote` explaining how many projects were actually swept
and the exact recipe to widen (`scope='workspace'` with a `.sln`/`.slnx` `projectPath`) or narrow
(a single `.fsproj` `projectPath`) it — so you don't pay for a whole-workspace sweep just to
discover which recipe would have been faster. Inventory instead reports top-level `scopeResolved`
plus project counters under `coverage` and the complete `projectLedger`. See
`docs/tools-detailed.md`.

**Field-impact mode:** use `query="Card", kind="field", field="Name"`, or exact
`query="Card.Name", kind="field"` without a selector. A full declaring-type match takes
precedence over dotted shorthand, including an unused type. Explicit selectors and
`exact=false` retain declaring-type matching. Short type names/suffixes match all matching
declaring types; qualify the namespace/module to disambiguate, rather than expecting a first-record choice.
Only actual FCS use sites establish a field
match; name-only FSAC fallback is skipped. A zero is not proof that a declaration is absent,
and incomplete sweeps withhold provisional shorthand sites. `kind=field` classifies each site as `field-set-literal` | `field-set-update`
| `field-set-mutation` | `field-pattern` | `field-read` — the five shapes a field-type change edits
differently. Add `includeSiteTypes=true` for a `siteType` column carrying the field's type as the
CURRENT typecheck resolves it at that site, plus a `siteTypes` ledger (`typed + degraded ==
fieldSites`). It never predicts the post-edit type: edit the sites, then run `check`. A site
compiled by several swept projects that resolve it differently keeps the first project's answer in
`siteType`/`project` and lists the rest in `siteTypeAlternatives`, each entry naming the type and the
projects that resolved it (counted by `siteTypes.typedDifferentlyByAnotherProject`, a subset of
`typed`). That column has deterministic per-site caps, independent of `maxResults`, cursor, and
response-budget boundaries; anything left out is reported as
`siteTypeAlternativesOmitted` / `projectsOmitted` / `siteTypes.alternativesTruncatedRows`, never
dropped silently. The response budget can omit only a suffix of complete canonical site rows. See
`docs/tools-detailed.md`.
`siteTypeAlternativesOffset` records the first omitted alternative's zero-based index when capped;
it is metadata, not a separate continuation input.

**Changed in v0.16.0:** `field-set-mutation` (`x.Field <- v`) and `field-pattern`
(`| { Field = x } ->`) are new kinds — both used to be reported as `field-read`, mislabeling a
write as a read. `fieldRead` counts in `breakdown` drop accordingly; the new
`fieldSetMutation` / `fieldPattern` counters make up the difference.

**Absence contract:** inspect `outcome` and `coverage.complete`. A complete miss returns
`outcome="not_found"` and `resolution.matched=false`. An exact definition lookup with zero
source sites can instead return the additive `outcome="external_definition"` and
`resolution.matched=true` when FCS observed one unambiguous referenced non-F# type. Read
`resolution.externalDefinition` for identity and the referenced-API route.
A failed/timed-out/busy project makes absence
indeterminate (`status="unknown"`, `outcome="indeterminate"`, `matched=null`); positive results
from an incomplete sweep return `status="partial"`. A busy `perProject` entry carries
`errorKind="fcs_worker_busy"` and `retryable=true`; `projectsBusy` keeps it separate from failures.

**Delivery completeness:** `coverage.complete` means every requested project was analyzed;
`resolution.complete` / `resultSetComplete` mean this response contains the entire site set from offset zero. A page
capped by `maxResults`, and every nonzero cursor page, has `resolution.complete=false` even if
the project sweep completed. Follow `truncated` / `nextCursor` and reconcile the collected rows
with `totalEstimate.sites` before treating a refactor count as exhaustive.

**Cursor consistency:** never reuse an offset-only legacy cursor with `find`. A changed request
returns `cursor_query_mismatch`; a changed source, resolved position symbol, project set, coverage
category, diagnostic identity, or canonical site stream returns `cursor_stale`. Both require a
restart without the cursor. `cursor_validation_incomplete` is different: it returns no sites and
sets `retrySameCursor=true`, so retry the same cursor with a larger `timeoutMs`. An initial
deadline-partial result is useful but has `nextCursor=null` and requires restarting at page zero.
The token contains hashes rather than query/path/source text and retains no per-cursor server
state; it is a consistency check, not a claim of an atomic filesystem snapshot.

**Deadlines:** phases share one clock, reserving at most 250 ms inside `timeoutMs` for response
construction. `coverage.phases` identifies expired/not-started work; `projectsNotStarted` does not
inflate `projectsTimedOut`. Shared workers retain separate caller deadlines and keep admission
protection until actual completion. A `find_response_timeout` requires restarting without a
cursor (`paginationRestartRequired=true`) on an initial request, even if project coverage
completed; a continuation maps the same expiry to `cursor_validation_incomplete` and same-cursor
retry. Diagnostic totals are exhaustive only when `projectDiagnosticsCountComplete=true`; at most
200 are projected, and the final size limit may deliver fewer.
If `breakdownComplete=false`, per-kind counts are only the prefix counted before expiry, not a
complete reconciliation of `totalSites`. A later response timeout can leave this flag true when
the counting pass had already finished.

**Cost evidence:** handler-produced `find` success and typed-error responses include ten fixed,
non-overlapping integer
`phaseTimingsMs` fields (`admission`, `positionResolution`, `targetDiscovery`, `projectOptions`,
`snapshot`, `fcsSweep`, `classification`, `fsacFallback`, `responseConstruction`, `unattributed`)
whose sum is `elapsedMs`. SDK argument-binding errors, transport failures, and health responses
are outside this contract. Sampling precedes the last production size-check serialization and
transport, so these are diagnostics rather than latency guarantees. `cacheState.projectOptions`
and `cacheState.projectUses` each expose request-observed `hits`, `misses`, `incomplete`, and
`state`; they do not describe FCS-internal caches. A warm hit can skip base compiler work, while
kind narrowing alone cannot remove a cold FCS check. The first sweep in a new selection or after
a restart can be much slower than subsequent searches over unchanged projects; FSAC readiness/index warmth does
not establish FCS project-use cache warmth. See the measured example and caveats in
[Cost and cache evidence](tools-detailed.md#cost-and-cache-evidence). Later projects receive only
the remaining shared timeout budget.

**Serialized response ceiling:** the complete indented JSON shipped by the MCP transport is capped
at 60,000 UTF-16 code units, measured with the same production serializer as the transport. The
guard includes early error results as well as sites, diagnostics, per-project rows, coverage, and
all other metadata. A page may
therefore return fewer than `maxResults`; `returnedSiteCount`/`cursorAdvancedBy` report the actual
prefix and `nextCursor` advances by exactly that count. `responseTruncatedByBudget` and the
per-section fields report cuts. `lineText` and each `before`/`after` entry carry truncation and
source-column offsets while `range` remains the exact full-source semantic range. If the next site
still cannot fit after optional metadata rows are removed, `status="aborted"` with
`errorCode="find_site_exceeds_response_budget"` returns a typed retry recipe and `nextCursor=null`;
the server never emits a zero-progress continuation cursor. Because the planner already tested one
site with optional metadata removed, reducing `maxResults` cannot make this response fit:
`recovery.sameCursorRetry.allowed=false`. Restart without a cursor before reducing context or
metadata, or before changing query, scope, project, path, or position.

---

### `check`

**Purpose:** One trustworthy verdict for the current FCS/check profile — `clean` | `errors` |
`unknown`. The default uses a fresh in-process type-check; fast mode requires complete, current,
project-bound FSAC coverage before it can return `clean`.

**Key args:**
- `scope` — `auto` | `file` | `project` | `workspace` | `snippet` | `script` (default: `auto`)
- `path` — source path; `.fsx` selects an independent script context even with `scope=file`
- `snippet` — inline source when `scope=snippet`
- `snippetPosition` — `start` | `end` (default: `end`); compile-order placement for a snippet
- `speed` — `trusted` (default; fresh check) | `fast` (cached FSAC snapshot)
- `severity` — filter results by severity level
- `compact` — group repeated diagnostics with occurrence counts and additional locations (default: `false`)
- `maxDiagnostics` — cap diagnostic rows after grouping (default: `50`, range: `1..1000`)

**Use when:** "Did my edit compile?", "Are there errors in this file?", "Is the workspace clean?"

**Build-profile boundary:** `clean` means zero errors under the compiler options represented by
the current FCS/check profile. It does not prove every build configuration. Release-only
diagnostics such as FS3511 can appear only under optimized compilation; before merge or release,
run `dotnet build -c Release --warnaserror`.

**Script scope:** checks an on-disk `.fsx` with SDK references, NuGet `#r`, and relative `#load`,
without evaluating top-level code. It ignores the active project and requires `speed=trusted`.
Package reference resolution can run restore. `sourceFiles` reports the closure and `evaluated`
is false; missing SDK pins and timeouts return `unknown`, never false-clean.

**Compact output:** preserves full diagnostic counts/verdicts while grouping rows by code,
severity, message, and optional `resolvedType`. Each row retains a full representative plus
`count`, up to 20 additional `locations`, `locationsTruncated`, and `omittedLocationCount`.
`diagnosticsTruncated` reports omitted rows separately. Use `compact=false` and a larger
`maxDiagnostics`, or narrow the scope, to recover individual diagnostic ranges.
A separate 60,000-code-unit production-JSON limit may further reduce locations or rows;
`responseTruncatedByBudget` and `diagnosticsTruncatedByBudget` disclose this. If coverage metadata
alone cannot fit, a typed `unknown` response recommends narrowing the scope.

**Snippet scope:** diagnostics describe the snippet's *content* only. Bare expression code
without a `module` header is valid — the missing-module FS0222 and source-file-bookkeeping
FS0225 are wrapper artifacts and are filtered out, along with diagnostics belonging to other
project files. Each surviving diagnostic reports `file: "snippet"` (the caller sent text, not
a file), and duplicates are collapsed. `snippetPosition=end` preserves v0.17.1 behavior and lets
the snippet consume symbols from every evaluated project source file; `start` checks before all
project source files. The response echoes the normalized effective placement. This does not run
against a built assembly, so generated or emitted symbols absent from evaluated source files stay
out of scope.

In `speed=fast`, inspect `complete`, `expectedFiles`, `missingFiles`, `staleFiles`, and
`sessionGeneration`. Current errors remain actionable with `complete=false`; an incomplete
zero-error snapshot is `unknown`, never `clean`.

For an infrastructure-blocked `unknown`, inspect `blockingReason` (or workspace
`blockingReasons`/`perProject[].blockingReason`). SDK pin failures are typed as `sdk_not_found` and
include the requested SDK, installed SDKs, selected dotnet host/root evidence, `global.json`, and
remedies. Timeout, busy, and generic failures retain different `errorKind` values.
Cancellation and an otherwise-untyped unavailable FSAC snapshot are likewise distinct as
`cancelled` and `fsac_unavailable`.

**Project-scope coverage boundary:** a resolved `scope=project` response always includes
`downstreamProjectsChecked: false`, `recommendedScope: "workspace"`, and `coverageNote`.
A clean project verdict says only that the selected project is clean; apps/tests that reference
it were not analyzed. Use `scope=workspace` with a solution or directory `projectPath` to cover
those consumers. `scope=workspace` with a single `.fsproj` is rejected rather than returning a
misleading one-project workspace verdict. The tool deliberately does not start another MSBuild
sweep merely to count downstream projects.

**Diagnostic counts:** `totalDiagnostics = errorCount + warningCount + infoCount`, always —
`infoCount` tallies the Info/Hidden diagnostics in the full set, and `belowSeverityFloorCount`
(plus a `diagnosticsNote` when nonzero) explains how many of them the `severity` floor excluded
from the `diagnostics` array. `scope='workspace'` carries the same `infoCount` on every
**successfully analyzed** `perProject[]` entry, not just the workspace total — a timed-out,
unrestored, or errored entry carries no counts at all.

---

## Navigate / understand

### `set_project`

**Purpose:** Initialize or switch the FSAC/LSP project context. Must be called before raw LSP-proxy tools.

**Key args:**
- `projectPath` (required) — `.fsproj`, `.sln`, `.slnx`, or directory path; a directory recursively selects one candidate and reports ambiguity for multiple candidates
- `restartLsp` — request an FSAC restart (default `true`)

Re-selecting the same effective project/solution and workspace root with explicit
`restartLsp=false` retains the FCS analysis cache when the selected project list
also matches. Changes to the selected context or member list and accepted restarts
still invalidate analysis. Retained entries continue to revalidate source, project,
and dependency content; this is not a stale-cache mode or a faster initial sweep.

**Response includes:** `loadedProjects`, `readiness` (`lsp` / `projectOptions` / `symbolIndex` flags plus `symbolIndexState` / `symbolIndexHint`), `lspLifecycleState`, `sessionGeneration`, `lspRestartRequested`, legacy `lspRestarted`, `lspReplacedExistingProcess`, and `fslangmcpVersion`. `lspRestarted` keeps mirroring the request for compatibility; `lspReplacedExistingProcess=true` means a pre-existing FSAC process was actually replaced, so first launch reports `false` there. With live FSAC, `restartLsp=false` returns `status="restart_required"` if the selected target, workspace root or loadable project inventory changed. The active context is left unchanged.

`symbolIndexState` includes a `not_warmed` state — the warm-up window elapsed with no warm signal *observed*, which is not proof the index failed to warm (`check` and every FCS-derived `find` site are unaffected either way; `find`'s zero-hit fallback IS the symbol index, so read its `fsacFallbackState` before reading a zero-hit `find` as absence — see `docs/tools-detailed.md`). On an unsatisfiable `global.json` SDK pin (`rollForward: "disable"` pinning a version not installed), `set_project` instead returns a typed `{status: "infrastructure_error", errorKind: "sdk_not_found", ...}` envelope carrying the requested version, the `global.json` path, and the installed SDK list — not a readiness payload.

**Use when:** Starting a session or switching to a different project. Call once; context persists.

---

### `project_health`

**Purpose:** Fast read-only preflight for one F# project. Reports FCS trust status, project options availability, source file readability, analyzer setup, test project discovery, and current LSP readiness. Project files, properties, package/project references, and imported configuration come from the same MSBuild-evaluated ProjInfo snapshot used by project inspection, so SDK default items, `Condition`, and `Directory.Build.*` imports are applied. Does not start FSAC, build, or run tests.

**Key args:**
- `projectPath` — optional after `set_project`

The `evaluation` object identifies the evaluated source and restore state. LSP readiness is context-bound: a live, ready session for project A is not reported as ready while inspecting unrelated project B; use `workspace.lspContextMatched` and `workspace.lspLoadedProjects` to diagnose that case.

**Test-discovery honesty:** reverse test discovery evaluates every candidate `.fsproj` under the workspace root, and a candidate that fails to evaluate (commonly `project evaluation busy` — MSBuild evaluation is admitted one project at a time) is no longer dropped. `tests.discoveryComplete` says whether every candidate was read; failures are listed in `tests.unevaluatedProjects` (with `tests.unevaluatedProjectCount`), and a sweep that found nothing while some candidate failed reports `tests.status="test_discovery_incomplete"` rather than `no_test_projects_found`. Read `no_test_projects_found` as conclusive only with `discoveryComplete: true`.

**Use when:** Diagnosing why FCS tools return incomplete data, or before starting a long agent run.

---

### `fcs_project_outline`

**Purpose:** Agent-friendly compact outline over all filtered compile files in the project. Skips generated/build artifacts.

**Key args:**
- `projectPath` — optional after `set_project`
- `maxFiles` / `maxResultsPerFile` — cap output on large projects
- `filter` — regex on entry names or signatures, not filenames
- `nameContains` — match any listed substring in the name or signature, ignoring case. If both filters are supplied, both must pass. For a known file use `fcs_file_outline(path)`.
- `includeTests` — include test source files; defaults to `true` when a test project is targeted directly
- `timeoutMs` — non-negative end-to-end budget; default `60000`. Includes FCS queue admission,
  project evaluation, and every file scan.

When `filter` or `nameContains` is present, filtering happens before `maxFiles`/cursor pagination,
so `totalEstimate.files` and `nextCursor` describe matching files rather than every compile file.
Directly targeting a test project includes evaluated sources such as `tests/.../Program.fs` and
`Tests.fs` by default; test-result, coverage, `bin`, and `obj` artifacts remain excluded.

Read `status` (`ok` / `partial` / `unknown`) with `coverage`. The ledger reconciles
`filesRequested` into `filesScanned`, `filesTimedOut`, `filesFailed`, and `filesNotStarted`, and
includes bounded phase/issue rows. A zero budget deterministically returns typed
`project_outline_timeout` without starting project evaluation. Queue wait consumes the same budget.
If cancellation or expiry wins while non-cancellable FCS/MSBuild work remains active, the shared
FCS admission slot stays owned until that actual work settles, and no later file starts.

For filtered calls, `filterCoverage.complete=false` means the matching-file count is only a lower
bound. Such a response deliberately has `nextCursor=null`, `totalEstimateIsLowerBound=true`, and
`paginationRestartRequired=true`; retry from the beginning rather than treating a cursor page as
an exhaustive continuation.

**Use when:** Getting a structural overview of the whole project before editing or reviewing it.

---

### `fcs_file_outline`

**Purpose:** Compact F# outline for one file. `summaryOnly=true` (default) returns module/type headers, attributes, per-kind member counts, a bounded CustomOperation index, and bounded parse/check diagnostics while keeping token cost low. Full counts and explicit array/budget truncation fields distinguish complete from partial output; the fully serialized response is capped at 60,000 characters.

**Key args:**
- `path` (required) — absolute path to `.fs` file
- `summaryOnly` — `true` (default) for headers+counts+attributes; `false` for full name/kind/range/signature/accessibility/attributes entries
- `text` — full unsaved buffer; see [source context and reachability](tools-detailed.md#source-context-and-reachability) for project-listed and linked files

**Use when:** Understanding a single file's structure before editing it.

**`downgradedToSummary`:** a `summaryOnly=false` request whose full per-member entries would
cross the same response-size budget `fcs_public_api` uses is downgraded to the header-only
shape instead of ever returning the oversized payload, flagged by `downgradedToSummary: true`
plus a `hint` naming `maxResults` as the narrowing knob. `summaryOnly` in the response always
echoes what was requested; check `downgradedToSummary` for what was actually returned. The final
size guard also accounts for CustomOperation rows, parse/check diagnostics, and the response
envelope; `responseTruncatedByBudget` plus per-array fields report any additional cuts.

---

### `fsharp_project_inspect`

**Purpose:** Read-only project inspection backed by an evaluated ProjInfo/MSBuild snapshot. Returns project identity, SDK-default and imported compile items in compiler order, conditional/imported package and project references, and signature/implementation pairing. Raw XML is not treated as the effective project model. Does not build, restore, or edit files.

**Key args:**
- `projectPath` — optional after `set_project`
- `includeGeneratedFiles` — include build-generated sources (`*.AssemblyInfo.fs`, the SDK's
  `*.AssemblyAttributes.fs` stub) in the compile order (default `false`). When excluded, they
  are counted in `filterSummary.exclusionsByReason` under `assembly_info_file`, so the
  exclusion names what the file is — and which flag surfaces it.

The response includes `evaluation.status`, `evaluation.source`, `evaluation.imports`, and per-section `evaluationSource` metadata. An evaluation failure is explicit (`evaluation.status = "unavailable"`) instead of silently falling back to an incomplete XML interpretation.

**Use when:** Checking compile order, package references, or `.fsi` pairing without reading raw XML.

---

### `fcs_symbol_at_word`

**Purpose:** Tolerant FCS symbol lookup by line plus word/occurrence. Returns symbol identity, kind, type string, definition range, and optional documentation. Does not require an exact cursor column.

**Key args:**
- `path` (required) — absolute path to `.fs` file
- `line` (required) — 0-based line number
- `word` — optional identifier filter; omit to consider all candidates on the line
- `occurrence` — 0-based candidate index (0 selects the first match, 1 the second). Omitted or negative requires a unique candidate; multiple matches return `ambiguous_word`.
- `text` — optional full unsaved buffer; see [source context and reachability](tools-detailed.md#source-context-and-reachability)

**Response coordinates:** `line` and `candidate`/`candidates` line/columns are 0-based.
`definitionRange` uses 1-based lines and 0-based columns. End columns are exclusive.
An external symbol can resolve with a null `definitionRange`: the tool does not turn a foreign compiler path into a local source location.

**Use when:** Inspecting what a specific identifier means without knowing its exact column.

---

### `fcs_get_project_options`

**Purpose:** Diagnostic helper to retrieve FSharp compiler `OtherOptions` for a `.fsproj` via proj-info.

**Key args:**
- `projectPath` — optional after `set_project`

**Use when:** Debugging compilation flag issues or verifying what compiler options are in effect.

---

## Diagnose / fix

### `fcs_explain_diagnostic`

**Purpose:** Explain a compiler diagnostic in plain language with repair context: title, explanation, likely causes, repair hints, and related tools. Curated for ~25 common diagnostics.

**Key args:**
- `code` — diagnostic code string (`"FS0039"`)
- `errorNumber` — numeric code (39) — alternative to `code`
- `path` + `line` + `character` — auto-fetch the diagnostic via FCS (alternative to code)
- `message` — raw error message to enrich hints

**Use when:** `check` returns an FS error you need to turn into a fix. Feed it `check`'s `errorNumberText`. Unknown codes return `status=unknown_code`.

---

### `fcs_diagnostic_fixes`

**Purpose:** Fetch a file's diagnostics, then request code-action fixes for each and group them per diagnostic: range, severity, code, message, and available fixes with titles and edit summaries.

The tool describes suggested fixes; it does not apply them or guarantee their
validity. For a changed buffer, `unknown` / `diagnostics_stale` means FSAC did
not supply diagnostics proven current for that buffer, not that there are no fixes.

**Key args:**
- `path` (required) — absolute path to the file
- `line` / `character` — narrow to one position (otherwise all diagnostics)
- `text` — pass unsaved buffer content

**Use when:** Asking "what fixes are available for this file's errors?" in one call instead of round-tripping through raw LSP.

---

### `fcs_check_compile_order`

**Purpose:** Detect when FS0039 "not defined" is a compile-order problem — a symbol used in a file that appears *before* the defining file in `<Compile>` order. Returns `{ symbol, definedIn, usedIn, fix }`. Only module-level definitions are considered, not parameters, locals or members with the same name. `projectsFailed` lists projects that could not be checked; `status` is then `partial`, or `error` when no project was checked.

**Key args:**
- `projectPath` — optional after `set_project`
- `symbol` — narrow to one symbol name

**Use when:** `check` reports FS0039 and `fcs_suggest_open` finds no missing `open`. This distinguishes a compile-order problem from a namespace problem.

---

### `fcs_suggest_open`

**Purpose:** Given an unresolved symbol name (FS0039), return ranked `open` directive candidates — project-local first, then referenced assemblies.

**Key args:**
- `symbolName` (required) — the unresolved name
- `projectPath` — explicit `.fsproj`, or select a project first with `set_project`
- `includeReferences` — include referenced assemblies (default `true`)

`path`, `text`, and `projectOptions` are accepted but ignored for compatibility; they do not select or modify the project context.

**Use when:** `check` reports "X is not defined" and you need the right namespace or module to open.

---

## Refactor preview

### `fcs_rename_preview`

**Purpose:** Preview a semantic rename's full impact without writing anything. Returns edits grouped by file with `originalLineText` / `previewLineText`, plus `totalEdits`, `fileCount`, and a `crossProject` flag.

**Key args:**
- `path` (required) — file containing the symbol to rename
- `line` / `character` (required, 0-based) — position of the symbol
- `newName` (required) — the new name
- `text` — pass unsaved buffer content

**Use when:** Checking blast radius before committing a rename. Request the `WorkspaceEdit` with `textDocument_rename`, then apply it in the client. Neither call writes files.

If the source or its parent directory is missing when the preview reads it,
the response is `status: "infrastructure_error"`, `errorKind: "file_not_found"`,
`retryable: false`. Correct the path or supply `text` at a project-listed
source path. An unchanged retry or FSAC restart will not create the file.
Version 0.21.0 returned retryable `disconnected` in this case. An actual
transport disconnect remains retryable.

---

### `fcs_refactor_impact`

**Purpose:** Full blast-radius preview — uses, tests, compile order (for moves), public API surface (for signature/delete changes) — orchestrated in one call into `{ target, impact, tests, compileOrder?, apiSurface?, verify[] }`.

**Key args:**
- `symbol` — symbol name, OR `path` + `line` + `character` for exact position
- `kind` — `rename` | `signature` | `move` | `delete` | `auto`

**Use when:** Before any rename, move, or delete. Gives the project-wide picture; use `fcs_rename_preview` for the exact edits.

The report is `status="succeeded", complete=true` only when the `find` delivery, test
coverage/delivery, and any requested public-API scan are exhaustive. Otherwise it returns
`status="partial"`: inspect
`impact.complete` / `impact.nextCursor` and `tests.status` / `tests.coverage` /
`tests.nextCursor`. For `kind=signature|delete`, inspect `apiSurface.complete`, `truncated`, and
`nextCursor`; an incomplete miss reports `isPublic=null`, never a false `false`. A target already
observed on a truncated page remains `isPublic=true`, but the report stays partial because
`apiSurface.scanComplete=false`. While impact rows
are paginated, `fileCount` and `projectCount` are explicitly
lower bounds even though `totalSites` remains the full count; `crossProject` is `null` until the
whole site set is delivered, while `observedCrossProject` describes the current page.

---

### `fcs_make_internal_visible`

**Purpose:** Preview removing `private` from a declaration selected by line. Returns `{ status, edits, appliedPreview, originalLineText }` without writing the file.

**Key args:**
- `path` (required)
- `line` (required, 0-based) — declaration line to scan
- `character` (required, 0-based) — retained for compatibility; ignored, so it cannot disambiguate declarations on the same line

**Use when:** Tests need to call internal members. Apply the returned edit, then verify with `check`.

---

### `fcs_tests_for_symbol`

**Purpose:** List tests that likely cover a symbol. Sweeps test projects (detected via `<IsTestProject>` or xunit/nunit/expecto refs), excludes definition sites, and tags each reference site with its enclosing test name when one can be established without crossing a binding/module boundary.

**Key args:**
- `symbolQuery` (required) — symbol name to look for in test files
- `projectPath` — optional after `set_project`
- `text` — ignored for compatibility; this sweep reads project sources on disk
- `maxResults` / `cursor` — page reference sites (default page size: 100)
- `timeoutMs` — non-negative whole-sweep wall-clock budget (default: 120000)

`testCount` and `siteCount` are the full reference-site count (the former is retained for
compatibility); `uniqueTestCount` counts distinct enclosing tests. Top-level fixture sites remain
in those site counts with no `enclosingTest`. Read
`coverage.complete` plus requested/scanned/failed/timed-out/busy project counts and `perProject` before
trusting zero. For an explicit production `.fsproj`, the tool reuses the active containing
solution as its separate discovery context when available (`requestedProjectPath`,
`discoveryProjectPath`, `usedActiveSolutionContext`). Without such context it returns
`unknown`/`indeterminate` with a hint to set or pass the containing solution/workspace directory.
An admission-limited project is `status="busy"`, `errorKind="fcs_worker_busy"`, and
`retryable=true`; retry it after the active worker completes.

**Use when:** "What tests cover this function?" — gives the test-coverage slice that `find` (which returns all uses) doesn't directly filter.

Limiting the result to test projects is not a speed guarantee: FCS may still need to check project
dependencies before it can resolve those test references.

---

## Review / cleanup

### `fcs_dead_code`

**Purpose:** List likely-unused `private` / `internal` bindings as cleanup candidates. Sweeps the selected project or solution members via `GetAllUsesOfAllSymbols` and flags definitions with no observed non-definition use in that sweep. Public symbols are excluded by default.

**Key args:**
- `projectPath` — optional after `set_project`
- `includePublic` — extend scan to public symbols

**Use when:** Identifying dead code before a cleanup pass. Always verify candidates with `find` before removing.

References in other swept projects keep a symbol off the candidate list. References
outside the sweep, dynamic uses, and test-only versus production use are not
classified. For test references, also inspect `fcs_tests_for_symbol` and its coverage.

**Coverage:** `succeeded` and `complete: true` mean all discovered F# projects were scanned. `partial` means some were scanned; candidates are provisional because unscanned projects may contain uses. `unknown` means none were scanned. Check `projectsRequested`, `projectsScanned`, and `projectFailures` (project path, error kind, and message). An empty candidate list is not a clean result unless coverage is complete.

---

### `fcs_review_scan`

**Purpose:** Scan source for AST-level review candidates — interesting spots to eyeball, not a linter. Categories: `match_wildcard`, `try_with`, `raise_or_failwith`, `mutable_binding`, `blocking_call`, `cast_or_box`, `reflection`, `large_function`.

**Key args:**
- `path` — one file, OR `projectPath` — a project, solution or directory (falls back to `set_project`)
- `categories` — narrow to specific categories
- `maxResults` — cap output

**Use when:** Code review or audit passes. Parse-only, writes nothing.

**Coverage honesty:** a file with a syntax error is listed in `parseErrors` (its candidates may be incomplete), and in project mode in-scope compiled files and solution members that cannot be found or read are listed in `unresolvedFiles`. Either downgrades `status` from `succeeded` to `partial` — never trust a scan's coverage without checking `status` and `scanned`. Filter-excluded entries (generated, obj/bin, tests) are not counted: their absence is expected pre-build; use `project_health` (`files.missingFiles`) for unfiltered fsproj hygiene.

---

### `fcs_public_api`

**Purpose:** Emit the F# public declaration surface with signatures, sorted stably by `fullName` then member name. Diff two F# snapshots with this tool; inspect a built assembly to compare CLR exports.

**Key args:**
- `projectPath` — optional after `set_project`
- `includeInternal` — add internal symbols
- `namespaceFilter` — substring filter on `FullName`
- `maxResults` / `cursor` — pagination

**Use when:** API-stability diffs, breaking-change detection, or generating a changelog. Prefer over `fcs_project_outline` for API work.

**Completeness:** `status` is `partial` instead of `ok` when the project has compile errors (`errorCount`) or missing source files (`missingFiles`). Declarations that do not compile are absent, so do not diff such a snapshot.

**Page budget:** a page also closes on a shared response-size budget, not `maxResults` alone —
API-dense types (long member lists) can cross it before the count cap does. `truncatedByBudget:
true` flags a budget-close specifically; either close reason adds a `hint` naming
`namespaceFilter` with real remainder namespaces to narrow the next call. See
`docs/tools-detailed.md`.

---

### `fcs_signature_status`

**Purpose:** Report `.fsi`-vs-impl drift for one `.fs` file: members public in the impl but missing from the `.fsi` (`missingFromSig`) and `.fsi` entries with no impl match (`staleInSig`), each with a `fullName`; missing ones also have a signature preview. Module values and functions, types, exceptions and modules are compared by full name. Members of a type are not compared.

**Key args:**
- `path` (required) — the `.fs` implementation file
- `projectPath` — optional after `set_project`

**Use when:** Maintaining `.fsi` signature files; detecting silently hidden members.

---

### `fcs_create_file_plan`

**Purpose:** Plan WHERE a new `.fs` file belongs in compile order, without creating it. Recommends an insertion index, infers the namespace/module convention from neighbours, and emits the exact `<Compile Include=...>` edit plus a dependency note.

**Key args:**
- `fileName` (required) — the proposed new file name
- `projectPath` — optional after `set_project`

**Use when:** Adding a new source file. Pair with `fcs_check_compile_order` after adding the file.

---

## Analyzers

### `fcs_analyzer_diagnostics`

**Purpose:** Report F# analyzer diagnostics (not compiler diagnostics), grouped by analyzer and severity. Runs the `fsharp-analyzers` CLI when available and parses its SARIF output.

**Key args:**
- `projectPath` — optional after `set_project`
- `severity` — case-insensitive filter: `error`, `warning` (alias `warn`), `info` (alias `information`), or `hint`; omit or pass blank for all. SARIF `note` and `none` normalize to `info`, not `hint`.
- `maxResults` — cap returned diagnostic rows (default 200, maximum 1000)

**Use when:** Reading analyzer findings after wiring up analyzers. `project_health` reports whether analyzers are configured; this reports the actual diagnostics.

Run only in a trusted workspace with a trusted CLI and plugins. The server resolves
`fsharp-analyzers` on its `PATH`; you configure the CLI's plugin discovery separately
(for example, its default `packages/Analyzers` location). Project package references
indicate setup, not plugins that the server will install or load automatically.
Set `FSLANGMCP_DISABLE_ANALYZER_RUN=1` on the server to disable analyzer execution.
Check `status` and `note` before trusting zero. `ok` can be a successful empty run;
`no_analyzers` means none are configured, and `analyzers_configured` means the runner is
disabled or unavailable. `run_failed` reports failure or incomplete coverage and can still
include findings from successful members of a solution. Those findings are not exhaustive.
When findings are reported, `counts.total`, `counts.byAnalyzer`, and `counts.bySeverity`
cover the severity-filtered findings before the row cap. `counts.returned` counts delivered
rows; `truncated=true` indicates the cap omitted rows, not that a project run failed.

---

### `fcs_analyzer_setup_preview`

**Purpose:** Plan what to add to enable F# analyzers — analyzer package refs, `GeneratePathProperty`, `FSharp.Analyzers.Build`, `FSharpAnalyzersOtherFlags`, local manifest — without applying anything.

**Key args:**
- `projectPath` — optional after `set_project`

**Use when:** Setting up analyzers from scratch. Pair with `fcs_analyzer_diagnostics` to read diagnostics after applying the plan.

---

## NuGet / types

### `fcs_nuget_types`

**Purpose:** Enumerate all types in one referenced assembly. Returns display name, full name, kind, accessibility, and obsolete status.

**Key args:**
- `packageId` (required) — the NuGet package id OR an assembly simple name it ships, matched exactly and case-insensitively (e.g. `"Spectre.Console"`, or `"Microsoft.Orleans.Core.Abstractions"` for the assembly `Orleans.Core.Abstractions`)
- `maxResults` / `cursor` — pagination (default 500, max 2000)

**Use when:** Discovering what types a specific NuGet package exposes. A package whose assembly is named differently resolves under either spelling, and a package shipping several assemblies returns all of them in one call (#191). On a miss the response carries `hint` + `candidatePackages`. Prefix matching is still rejected: `Spectre.Console` never resolves to `Spectre.Console.Cli`.

---

### `fcs_nuget_members`

**Purpose:** Enumerate members of one type from a referenced assembly. Returns name, kind, signature (including generic constraints), exact metadata accessibility when available, abstractness, structured generic parameters, obsolete status, and XML doc summary.

**Key args:**
- `packageId` (required) — the NuGet package id OR an assembly simple name it ships (same matching as `fcs_nuget_types`)
- `typeName` (required) — type name to enumerate
- `maxResults` / `cursor` — pagination (default 500, max 2000)

**Use when:** Inspecting a specific type's API after `fcs_nuget_types` identified it.

Protected members remain in the default externally visible surface. Set
`includeNonPublic=true` for internal/private rows. Each method row includes
`isAbstract` and `genericParameters: [{ name, constraints }]`; the same constraints
are appended to `signature` (for example `where T : class, new()`). Metadata is read
without loading or executing the target assembly; exact accessibility and abstractness
come from ECMA-335 when the row is unambiguous. Otherwise they fall back to FCS's
source-language/dispatch-slot view.

---

### `fcs_referenced_symbols`

**Purpose:** Substring search across all referenced assemblies (NuGet + framework) by `DisplayName` or `FullName`. Paginated. First call triggers `ParseAndCheckProject`.

**Key args:**
- `query` (required) — substring to search
- `includeNonPublic` — include non-public symbols
- `maxResults` — default 200, max 1000

**Use when:** "What assemblies define something like `IMemoryCache`?" — cross-assembly search when you don't know the exact assembly. Prefer `fcs_nuget_types` when you already know the package id or the assembly name.

---

## Exact-position helpers

The `textDocument_*` tools and `fsharp_signature_data` are direct proxies to
fsautocomplete and require `set_project` plus LSP readiness. `fcs_signature_help`
runs in-process and instead needs FCS project context via `projectPath`,
`projectOptions`, or a source path inside a project. Prefer the semantic tools
above for free-form agent flows.

### `textDocument_completion`

**Purpose:** Raw LSP `textDocument/completion` at an exact position.

**Key args:** `path`, `line`, `character` (0-based), `text` (unsaved content)

**Use when:** Exact-position IDE completion. For symbol semantics, use `fcs_symbol_at_word` instead.

---

### `textDocument_formatting`

**Purpose:** Raw LSP formatting via Fantomas. Returns formatted text and edits; does not write to disk.

**Key args:** `path`, `text` (unsaved content)

**Use when:** Formatting a file or buffer via Fantomas through the LSP layer.

---

### `textDocument_codeAction`

**Purpose:** Raw LSP `codeAction` at an exact position with empty diagnostic context. Useful for debugging FSAC.

**Key args:** `path`, `line`, `character` (0-based), `text` (unsaved content)

**Use when:** FSAC debugging. For agent repair flows, prefer `fcs_diagnostic_fixes` which supplies diagnostic context automatically.

---

### `textDocument_rename`

**Purpose:** Raw LSP semantic rename at an exact position. Returns a raw `WorkspaceEdit`.

**Key args:** `path`, `line`, `character` (0-based), `newName`, `text` (unsaved content)

**Use when:** Requesting the semantic edit after `fcs_rename_preview` confirms the scope. Inspect and apply the returned `WorkspaceEdit` in the client; the server does not write files.

---

### `fcs_signature_help`

**Purpose:** Exact-position FCS signature help around a call site. Returns overloads and parameters.

**Key args:** `path`, `line`, `character` (0-based), `text` (unsaved content), `projectPath` / `projectOptions`

Use an exact call-site position. See [source context and reachability](tools-detailed.md#source-context-and-reachability) for project or script selection.

**Use when:** Low-level call-site signature inspection when FSAC's view isn't sufficient.

---

### `fsharp_signature_data`

**Purpose:** Structured FSAC `fsharp/signatureData` at an exact call-site position.

**Key args:** `path`, `line`, `character` (0-based)

**Use when:** Validating FSAC's current workspace view of a call site's signature. Requires `set_project` and `readiness.lsp=true`.

---

## Meta

### `fslangmcp_version`

**Purpose:** Returns the current server process's product version and name. It may differ from the installation on disk after an update. Pass `{}`; no project context or side effects.

**Use when:** Filing UX feedback (include the version so reports can be matched to a release). Also surfaced in `set_project` and `fsharp_runtime_status` responses.

---

### `fsharp_runtime_status`

**Purpose:** Read-only snapshot of the FsLangMCP process runtime state: managed-heap sizes by generation/LOH/POH, GC collection counts, `isServerGC` flag, assembly load count, FCS checker/cache state, project-options load/reload telemetry, FSAC child-process working set, and `process.threads` (OS process/ThreadPool counts plus pending/completed work items).

`fcs.projectOptions` distinguishes all load attempts from true stale-cache reloads,
cache validations, and in-flight evaluations. At an OS-visible thread count of 128 or
more, `process.threads.health` becomes `warning` and recommends restarting the parent
MCP process. This is a safety signal, not proof of a leak: retained ProjInfo/MSBuild
nodes are one known cause, but thread count alone cannot identify ownership.

**Use when:** Memory/thread growth monitoring during long multi-agent sessions. Never triggers a GC collection, walks the heap, suspends threads, or forces a restart.
