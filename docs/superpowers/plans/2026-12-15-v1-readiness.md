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

### Task 2: Cursor and linked-source evidence (#199)

**Files:** `tests/FsLangMcp.Tests/FindCursorBoundaryTests.fs`,
`tests/FsLangMcp.Tests/FindTests.fs`; isolate the FCS-only server fixture in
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
- [ ] Fix only demonstrated defects. Repeat the filtered run and the two #360
  stdio cases. Commit isolated changes; keep inconclusive evidence explicit.

### Task 3: Repeatable performance and binding evidence

**Files:** new `scripts/release_baselines.py`, `scripts/tests/test_release_baselines.py`,
`docs/release-evidence.md`. **Interface:** CLI `--server <dll>`, human-readable
JSON containing five elapsed samples, median, maximum, correctness and cache evidence.

- [ ] Test rejection of omitted/extra samples, wrong field positions, incomplete
  coverage, hot cache and one over-limit result, with passing controls at equality.
  Run `python3 -m unittest scripts.tests.test_release_baselines` first (red).
- [ ] Generate owned, restored 10-project and compiled 50k-line fixtures, derive
  site ranges from generation, exercise the real server as specified and reject
  invalid evidence. Repeat unit tests (green), then run the CLI on an idle host.
- [ ] Check packaged dependency/runtime data and record nine fresh original-client
  sessions including three concurrent, or report why unavailable. No substitute
  results. Commit the harness and evidence.

### Task 4: Documentation, local candidate and release report

**Files:** `Program.fs` (routing description only), `docs/roadmap.md`, `docs/release-evidence.md`, `README.md`,
`CONTRIBUTING.md`, `AGENT_INTEGRATION.md`, `docs/{architecture,getting-started,tools-reference,tools-detailed}.md`.
**Interface:** one row per tool and release gate; distinguish missing and failed checks.

- [ ] Map each success and applicable error/empty/retry path to evidence;
  compare names to stdio, classify open issues and avoid stale #332 assumptions.
  Explain FCS vs build, F# vs CLR, project reachability and cursor restart rules.
  Align the line-only private modifier preview in tool help and docs; document
  ignored compatibility arguments and the workspace-ancestor filtering fix.
- [ ] Run `dotnet run --project docs/FsLangMcp.Docs.fsproj --no-restore -c Release -- check --strict`;
  require zero errors. Commit docs separately.
- [ ] From a single clean revision run locked restore, Release build/test/pack
  with the same local prerelease Version and PackageVersion; require zero failures,
  no skipped release checks. Verify with `scripts/verify-package-version.py`,
  run stdio outside the tree and request independent final review.
- [ ] Report exact revision and checksum. Keep unrun CI SDKs, coverage, OS matrix,
  host-specific checks and missing third-party feedback open; no publication.
