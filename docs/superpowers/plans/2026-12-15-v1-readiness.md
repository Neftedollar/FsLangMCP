# FsLangMCP 1.0 stabilization Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Produce a reviewable local candidate and a release decision backed by evidence.

**Architecture:** Keep the typed FsMcp handler path. Decorate its generated input schemas
once, using compiler XML. Test the stdio boundary against the last shipped package;
keep benchmark measurements separate from pass/fail correctness tests.

**Tech Stack:** F# on .NET 10, FsMcp.Server 2.0.0, xUnit, Python unittest, Nacara.

**Spec:** [35-tool design](../specs/2026-12-15-v1-readiness-design.md)

## Global Constraints

- 35 names, 193 input properties, 0.21.0 baseline. No new modes or binding changes.
- Locked restore, warnings as errors, no new packages, no changes to product deadlines.
- Five consecutive measurements each: warm ≤2 s, cold ≤5 s. No dropped failures.
- Keep #360's history separate. No merge, publication, global install or external contact.

## Review Focus

- A same-name argument in two records gets the wrong meaning.
- A build passes but the installed tool cannot find XML outside the repo.
- A partial or retried result passes as a successful single page.
- A warm FCS cache is misreported as a cold field lookup.
- Passing on one OS/client is mistaken for a portable release.

---

### Task 1: Contract and argument help

**Files:** `FsLangMcp.fsproj`, `Types.fs`, `TypedToolDiagnostics.fs`, new
`scripts/tests/test_input_schema_e2e.py` and `scripts/tests/input-schema-0.21.0.json`,
`.github/workflows/ci.yml`. Reuse `StdioClient` from `test_sdk_pin_preflight_e2e.py`.
**Interface:** `define<'TArgs>` still returns the SDK definition result. Read
`P:<record full name>.<field>` summaries by type, never by field alone.

- [ ] Capture the unmodified 0.21.0 input schemas. Test `tools/list`:
  `assert actual_without_property_descriptions == baseline`, exact name
  uniqueness, nonblank field text, zero-based positions, per-tool timeout units,
  inventory limits and a specific same-name negative control.
- [ ] Run `python3 -m unittest -v scripts.tests.test_input_schema_e2e` with
  `FSLANGMCP_SERVER_DLL` set to 0.21.0; require the description check to fail.
- [ ] Enable XML docs, supply missing summaries, normalize whitespace and enrich
  only direct properties. Use the assembly location, not cwd. Ensure the package
  contains its data. Keep the handler and required keys unchanged.
- [ ] Run the same test on the build and extracted package plus
  `scripts.tests.test_typed_arguments_e2e`. Wire the test into post-build CI.
  Record serialized bytes and prove a missing or swapped description is detected.
- [ ] Commit the tested schema change independently.

### Task 1b: Prevent empty project scans under agent worktrees

**Files:** `ProjectFiles.fs`, `tests/FsLangMcp.Tests/ProjectFilesTests.fs`.
**Interface:** the shared filter used by project outline, project inspection
and project review. [Reproduction on 0.21.0](https://github.com/Neftedollar/FsLangMCP/issues/100#issuecomment-7716715697).

- [ ] Prove ordinary files disappear under `.codex/worktrees` and `.claude`;
  test all three scan defaults and both first-level and nested exclusions.
- [ ] Bound directory classification to the selected workspace for in-tree
  sources. Keep the workspace boundary, file-kind rules, case handling, volume
  roots, link opt-in and exclusions for true cache/build/test folders intact.
  Preserve conservative classification outside that boundary.
- [ ] Run the focused ProjectFiles tests red/green. Recheck all three tools
  over stdio on ordinary vs nested restored copies. Commit independently.

### Task 1c: Correct CLR overload flags (#232)

**Files:** `MetadataAccessibility.fs`, `FcsBridge.fs`,
`tests/FsLangMcp.Tests/NugetClassFieldTests.fs`.
**Interface:** keep `fcs_nuget_members` row shapes and boolean `isAbstract`.
[0.21.0 evidence](https://github.com/Neftedollar/FsLangMCP/issues/100#issuecomment-7716940399).

- [ ] Extend the C# fixture with overloaded abstract + concrete virtual methods
  and same-name concrete virtual methods of different visibility. Reproduce
  wrong flags through the handler, asserting by signature, not array order.
- [ ] Resolve overloaded metadata only on unambiguous identity, retaining
  unanimous and unresolved fallback behavior. No target assembly execution,
  no new dependencies, no arity-only guesses. Guard unrelated accessors,
  type-owner collisions and unsupported signatures. Keep retrieval bounded.
- [ ] Run focused NuGet and metadata tests. Repeat the independent compiled
  fixture with both visibility modes against the fixed server, commit separately.

### Task 1d: Restore FCS call-site signature help

**Files:** `FcsBridge.fs`, `tests/FsLangMcp.Tests/FcsBridgeTests.fs`,
`scripts/tests/test_symbol_coordinates_e2e.py` as needed.
**Interface:** `fcs_signature_help` at the documented zero-based call site.

- [ ] Verify 0.21.0 incorrectly returns `no_overloads` for at/after the opening
  parenthesis of `System.String.Concat("A","B")` and `System.Math.Abs(-2)`.
  Add real assertions on method name, parameter types and distinct overloads.
- [ ] Use compiler-derived callee names and end position with the checked file's
  matching parse context, respecting unsaved text. Keep the JSON success shape,
  retain meaningful empty cases and reject invalid coordinates without exceptions.
  Test a negative and a nested/multiline call; no textual pseudo-parser.
- [ ] Run focused tests and direct stdio with explicit and selected project.
  Document any residual unsupported cases. Commit independently.

### Task 1e: Avoid fictitious local definition paths

**Files:** `FcsBridge.fs`, `scripts/tests/test_symbol_coordinates_e2e.py`,
`tests/FsLangMcp.Tests/FcsBridgeTests.fs` if needed.
**Interface:** nullable `fcs_symbol_at_word.definitionRange`; preserve the
symbol identity and all other fields.
[Reproduction](https://github.com/Neftedollar/FsLangMCP/issues/100#issuecomment-7717872462).

- [ ] Reproduce the released bogus local prefix on a compiler-supplied foreign
  path for `List.map`. Test the wire with an actual non-local declaration,
  a local use and unsaved input, including a new file with no disk copy.
- [ ] Do not invent a local path for metadata. Return the existing no-source
  value when that declaration cannot be located locally. Preserve legitimate
  local and linked declarations and coordinate bases; no unrelated changes
  to the shared range serializer, file reads, or source retrieval.
- [ ] Run focused coordinates, signature and symbol tests; verify a clean
  Release build, and commit independently.

### Task 2: Cursor and linked-source evidence (#199)

**Files:** `tests/FsLangMcp.Tests/FindCursorBoundaryTests.fs`,
`tests/FsLangMcp.Tests/FindTests.fs`, `tests/FsLangMcp.Tests/ScriptCheckTests.fs`;
isolate the FCS-only server fixture in
`scripts/tests/test_set_project_cache_e2e.py` and reuse #360's additional
tests from its own revision.
**Interface:** real `FindWithinDeadline` results, serialized phase and coverage
evidence, unchanged recovery and restart flags.

- [ ] Run `dotnet test -c Release --no-build --filter "FullyQualifiedName~FindCursorBoundaryTests|FullyQualifiedName~FindLinkedSourceTests"`.
  Instrument a controlled load or forced phase failure before attributing cause.
- [ ] Test both pre/post-measure signals, true/false expiry and the unforced
  retry separately. Require exactly the original error or the injected
  `cursor_validation_incomplete` at the expected step. Check complete coverage
  and physical linked rows on success; mutate coverage to partial to prove rejection.
- [ ] Separately pin the FCS-only cache test's child FSAC command to an
  absent executable inside its temporary fixture. A zero-hit lookup otherwise
  starts a live FSAC, legitimately preventing a no-restart workspace switch.
  Check with and without FSAC present; do not disable the live runtime smoke.
- [ ] Resolve Debug FS3511 at ScriptCheckTests.fs:144 (10.0.100, 10.0.201).
  Move the constrained generic expression outside the task if necessary;
  preserve the assertions. No warning suppression. Test Debug and Release.
- [ ] Fix only demonstrated defects. Repeat the filtered run and the two #360
  stdio cases. Commit isolated changes; keep inconclusive evidence explicit.

### Task 2a: Respect linked source ownership in single-file tools

**Files:** `Program.fs`, `FcsBridge.fs`, `scripts/tests/test_symbol_coordinates_e2e.py`,
and `tests/FsLangMcp.Tests/FcsBridgeTests.fs` if necessary.
**Interface:** current `fcs_symbol_at_word`, `fcs_file_outline`, and
`fcs_signature_help`. No new arguments. Selected-project defaults must not
override explicit input or silently assign unrelated files to another project.

- [ ] Reuse the linked .fs fixture from 1d, with opposite conditional types.
  Show wrong declaration lines and inferred types when selected context is
  ignored in symbol and outline; test each tool on an unrelated project file
  after selection as well as the linked file. Verify omitted word on the wire.
- [ ] Share narrowly scoped selected-.fsproj fallback using actual evaluated
  source membership for all three. When the current project is unrelated,
  keep normal file discovery. Preserve explicit projectPath and nonempty
  projectOptions, standalone scripts and solution behavior. Do not swallow
  cancellation, hide explicit failures or assume XML covers evaluated items.
- [ ] Verify selected vs explicit answers, linked and unrelated files, scripts,
  raw options, and focused tests. Keep unrelated tool paths intact and commit.

### Task 2b: Correct live analyzer detection and reporting

**Files:** `AnalyzerDiagnostics.fs`, analyzer orchestration in `FcsBridge.fs`,
`tests/FsLangMcp.Tests/AnalyzerDiagnosticsTests.fs`, optional focused stdio test.
**Interface:** existing `fcs_analyzer_diagnostics` arguments and statuses. Only
the explicitly configured CLI on PATH and its configured analyzers. No global
installs, manifest execution, shell commands from project data, or new modes.

- [ ] Test detection with the pinned CLI 0.37.2 behavior (`--version` fails,
  `--help` succeeds), disabled and unavailable runner, valid empty and nonempty
  SARIF, malformed/unsuccessful report, missing report, and a solution with
  both results and an incomplete run. Reproduce the prior false negative first.
- [ ] Preserve explicit opt-out, existing process lifetime limits and cleanup.
  Accept a valid successful error-level report even when the CLI uses its
  findings exit code (-2, 254 on Unix). Do not label incomplete evidence
  `ok` or silently drop failures. Maintain filtering and accurate counts.
- [ ] Verify against real pinned CLI, a restored fixture with two IONIDE-006
  findings and a clean control; no assumption that PATH means plugins are
  configured. Keep trust and configuration requirements explicit. Run
  focused tests and commit separately.

### Task 2c: Send FSAC the projects in a solution

**Files:** `LspBridge.fs`, `tests/FsLangMcp.Tests/LspBridgeTests.fs`, optional
isolated real-FSAC smoke under `scripts/`. **Interface:** existing workspace
selection, lifecycle and readiness. No new tools, arguments or retries.

- [ ] Demonstrate the supported FSAC 0.83.0 rejects .slnx and .sln as
  individual MSBuild projects while set_project reports ready. Prove the
  outgoing load lists F# project URIs (both current casing variants), not the
  solution URI. Verify two projects, spaces, a single project and no selection.
- [ ] Use the existing resolved project inventory for explicit .sln/.slnx;
  do not narrow FCS, change the selected path/root, skip nested pin checks,
  parse solutions again, or change standalone project or automatic discovery.
  Cover startup, lazy start and restarts as applicable. Preserve existing error
  envelopes, avoid advertising success for an empty explicit solution.
- [ ] Confirm a real live fcs_rename_preview for Quickstart Order.describe
  (zero-based 12:9) includes Domain and App with two edits and no writes;
  show both formats. Verify focused regressions and commit. Do not infer that
  workspace loading alone proves every project or file type-checks.

### Task 3: Repeatable performance and binding evidence

**Files:** new `scripts/release_baselines.py`, `scripts/tests/test_release_baselines.py`,
`docs/release-evidence.md`. **Interface:** CLI `--server <dll>`, human-readable
JSON containing five elapsed samples, median, maximum, correctness and cache evidence.

- [ ] Test rejection of omitted/extra samples, wrong field positions, incomplete
  coverage, hot cache and one over-limit result, with passing controls at equality.
  Run `python3 -m unittest scripts.tests.test_release_baselines` first (red).
- [ ] Match the reference fixture: generate ten independent net10.0 projects
  P1…P10 with Values.fs definitions `P1.Values.sample` … `P10.Values.sample`.
  Repeat `set_project` with restartLsp=false on the same .slnx, verify
  projectOptions and all project identities. Default warm-up of eight projects
  is partial by design. Prime all ten via untimed workspace definition lookup,
  then prove ten exact files, ten project-options and project-uses hits, zero
  misses and complete coverage before and after measured selections.
- [ ] Cold: use ten net10.0 compile items M0.fs…M9.fs, 5,000 nonblank lines
  each, same workload as controller reference in the task workspace. For each
  sample start and initialize a fresh server, call only
  `find(query="Workload6.Row", kind="field", field="Count", scope="project", projectPath=…, timeoutMs=90000)`
  on that project before any warming. Require exact file, kind and 1-based
  line/0-based columns for each of the three expected sites, complete coverage
  and projectOptions/projectUses each one miss, no hits or incompletes.
- [ ] For both: exclude fixture creation, restore/build and handshake from the
  stdio wall times. Include the response. Require every one of five consecutive
  samples (warm ≤2s, cold ≤5s, compare before rounding). Report all failures
  and distinguish unavailable evidence. Do not implicitly change GC or other
  runtime settings, don't make timing a CI test. Keep JSON readable on stdout
  and signal failure with the exit code. Include the actual server version,
  runtime, SDK and OS, distinguish custom runtime overrides explicitly.
- [ ] Document Claude Code replay: macOS 6 fresh sequential subagents and 3
  concurrent, verify distinct fsharp_runtime_status.process.pid and
  fslangmcp_version.fslangmcpVersion, set_project with LSP/projectOptions and
  semantic success. Never run Claude from this task; no signed-in client.
  Direct stdio controls are supplemental, not equivalents. The controller
  will run installed-package baselines, binding controls and all SDK gates.
- [ ] Generate owned, restored 10-project and compiled 50k-line fixtures, derive
  site ranges from generation, exercise the real server as specified and reject
  invalid evidence. Repeat unit tests (green), then run the CLI on an idle host.
- [ ] Check packaged dependency/runtime data and record nine fresh original-client
  sessions including three concurrent, or report why unavailable. No substitute
  results. Commit the harness and evidence.

### Task 4: Documentation, local candidate and release report

**Files:** `Program.fs` (routing descriptions only), `Types.fs` (find.kind help),
`scripts/tests/test_input_schema_e2e.py`, `docs/roadmap.md`, `docs/release-evidence.md`,
`examples/README.md`, `docs/static/llms-full.txt`, `README.md`, `CHANGELOG.md`,
`CONTRIBUTING.md`, `AGENT_INTEGRATION.md`, `docs/{architecture,getting-started,tools-reference,tools-detailed}.md`.
**Interface:** one row per tool and release gate; distinguish missing and failed checks.

- [ ] Map each success and applicable error/empty/retry path to evidence;
  compare names to stdio, classify open issues and avoid stale #332 assumptions.
  Explain FCS vs build, F# vs CLR, project reachability and cursor restart rules.
  Align the line-only private modifier preview in tool help and docs; document
  ignored compatibility arguments, the workspace-ancestor filtering fix and
  overload metadata correction. Add unreleased notes, not a publication date.
- [ ] Clarify that `find.kind=symbol` includes references while preserving the
  existing list of kinds. Pin in the input-schema test. Note optional word,
  coordinates and omitted/negative occurrence, no invention of foreign paths,
  project-listed unsaved/linked sources and recovery for unlisted paths.
  Explain explicit, selected, solution and script contexts. `fcs_suggest_open`
  ignores path/text/projectOptions; `fcs_tests_for_symbol` ignores text.
  Neither rename nor preview writes: the client applies the WorkspaceEdit.
- [ ] Use the checked Quickstart.slnx in short examples: Order has 17 sites,
  field Id has two constructions and one read. `describe` definition 13:8
  (one-based line) and preview at zero-based 12:9 with newName describeOrder
  covers Domain and App (two edits). Only claim this with verified live FSAC.
  Avoid hard-coding a running version. Align the LLM and agent quick references.
  Architecture: compare all Compile items in project order and direct dependencies.
  Explain analyzer CLI trust, PATH, separate plugin configuration, disable flag.
  Describe no-cursor incomplete results and restart vs retry, not just truncation.
- [ ] Run `dotnet run --project docs/FsLangMcp.Docs.fsproj --no-restore -c Release -- check --strict`;
  require zero errors. Commit docs separately.
- [ ] From a single clean revision run locked restore, Release build/test/pack
  with the same local prerelease Version and PackageVersion; require zero failures,
  no skipped release checks. Verify with `scripts/verify-package-version.py`,
  run stdio outside the tree and request independent final review.
- [ ] Report exact revision and checksum. Keep unrun CI SDKs, coverage, OS matrix,
  host-specific checks and missing third-party feedback open; no publication.
