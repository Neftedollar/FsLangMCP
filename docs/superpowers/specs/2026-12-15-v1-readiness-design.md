# FsLangMCP 1.0: stabilize the 35-tool contract

**Scope chosen by the maintainer:** stabilize the existing 35 tools. This is a
release-readiness design, not a release announcement. Baseline: `main` at
`ceefe60` (2026-12-15 audit); last release [0.21.0](https://github.com/Neftedollar/FsLangMCP/releases/tag/v0.21.0).
Use [the roadmap](../../roadmap.md) as the exit checklist.

## Approaches

- **Selected: freeze the shipped surface.** Make inputs self-describing, test
  existing response semantics and fix proven violations. This keeps the migration
  small and makes a stable compatibility promise testable.
- **Deferred: add CLR exports and a build engine first.** [#154](https://github.com/Neftedollar/FsLangMCP/issues/154)
  and [#155](https://github.com/Neftedollar/FsLangMCP/issues/155) would improve
  verification, but bring artifact provenance and subprocess lifecycle into
  the contract. Target 1.x. For now distinguish F# declarations from CLR exports,
  FCS checks from Release builds and dead-code candidates from proven non-use.

Do not bundle unrelated dependency changes or new modes. Fix any confirmed
incorrect result, unsupported safety claim or compatibility regression before
releasing. Raise any required breaking change with the maintainer.

## What must remain true

Triage every open issue and unresolved user-facing review finding on the
candidate revision, including reports outside the older catch-all. Block on
incorrect definitive results, unsafe edits, broken supported setup or client
compatibility, unresolved security defects, or failures that make verification
unreliable. A proposed additional capability is not itself a blocker. Document
scope limits prominently; a documented limitation cannot excuse a false result.
Record a disposition and evidence link for each blocker or disputed report.

Use 0.21.0 wire behavior as the compatibility baseline. For each tool map
documented success and invalid-request paths to tests, plus applicable
incomplete, empty, stale, failure and retry cases. Pin the discriminators,
field types, coordinate bases and recovery semantics clients act on; do not
snapshot variable paths, timings or message prose. When documentation and
the wire disagree, reproduce first. Correct misleading docs if behavior is
sound; a wrong or unsafe result needs a fix, test and migration note. Escalate
incompatible fixes; do not silently ratify a bug.

## Acceptance and order

1. **Establish the baseline.** Compare the verified GitHub release packages
   (initialize, then tools/list over stdio). 0.19.0, 0.20.0 and 0.21.0 have
   identical sets of 35 names. The only input-schema delta is two optional
   `check` fields in 0.20.0: `compact` and `maxDiagnostics` (191 → 193).
   This satisfies the no-removal/no-rename criterion, not response compatibility.
   Preserve 0.21.0 names, input types, nullability, required sets and defaults.
   Pin the per-tool schemas, not just totals. In 1.x, incompatible changes to
   documented inputs or results require a major version; clients should tolerate
   additional optional fields. Do not silently redefine a verdict or error.
2. **Prove existing behavior under load.** Reuse
   [#360](https://github.com/Neftedollar/FsLangMCP/pull/360)'s real stdio tests
   for multi-page equivalence, stale restart and partial positive evidence.
   Verify actual execution, including on the packaged candidate. Under
   [#199](https://github.com/Neftedollar/FsLangMCP/issues/199), separate the
   [offset vs incomplete cursor failure](https://github.com/Neftedollar/FsLangMCP/actions/runs/45519373030/job/138887036472)
   from the [linked-source partial result](https://github.com/Neftedollar/FsLangMCP/actions/runs/45639056285/job/139292301699).
   Establish the phase and coverage before changing code. Prove the normal
   result and intentional deadline paths separately, with failure controls.
   Do not relax assertions, raise product timeouts, skip cases or rely on retry.
   Keep unexplained historical hangs visible; a current reproducible failure
   blocks release until fixed and verified.
3. **Describe every input.** 0.21.0 exposes descriptions for 35 tools but
   0 of 193 top-level input properties. Use the existing F# field documentation
   as source, supplement missing/ambiguous fields, and enrich the generated
   schema without changing binding. Prove all properties have useful nonblank
   descriptions over stdio, including packaged execution with no source tree.
   Check representative meaning (coordinate base, units, defaults, mutually
   exclusive query shapes), detect a missing/misassigned description, compare
   the entire non-description schema against baseline and record payload growth.
4. **Measure real operation.** Reproduce [#121](https://github.com/Neftedollar/FsLangMCP/issues/121)
   with a selected restored project in fresh sequential and concurrent subagent
   sessions, verify version and readiness plus a semantic request. Record host,
   SDK, pinned runtime tools, session count and failure envelopes. For release
   evidence require at least nine distinct fresh Claude Code subagent server
   processes on macOS, including a concurrent group of three, with no binding
   failure, plus packaged dependency and runtime configuration checks. A
   direct-stdio subprocess soak supplements but cannot replace the original
   host test. If unavailable, leave the gate unverified. A clean run is
   non-reproduction on that configuration, not proof a race is impossible.
   Benchmark a restored ten-project solution (same server, repeat selection,
   no restart, normal warm-up) and a 50k-line compiled F# project (first
   `find(kind="field")` in a fresh server with explicit project, no prewarm).
   Publish fixtures, independent expected sites, cache/coverage, hardware,
   SDK, package, request parameters and all five consecutive samples per
   workload. On the reference host (Apple M1 Pro, macOS 26.6.2, .NET SDK
   10.0.201), require each response within 2 s warm or 5 s cold measured
   end-to-end over stdio. Report median and maximum. Count failed or incomplete
   samples as failures, never discard them. Do not gate correctness CI on
   host speed.
5. **Document and verify the candidate.** Refresh the stale [#332](https://github.com/Neftedollar/FsLangMCP/pull/332)
   roadmap evidence, README, contributor/agent guidance, architecture and tool
   pages; reconcile names and examples with the wire. Run strict docs checks.
   From one reviewed source revision, run locked Release builds, full tests on
   both supported CI SDKs, coverage, stdio and pinned live FSAC on all CI OSes.
   Pack the tested bits, verify checksum and CLI/initialize/runtime versions,
   then smoke the isolated installed package. Retain results and unresolved
   risks. A local prerelease candidate is not a public release.
6. **Independent use and decision.** Seek a dedicated issue/discussion from
   someone other than the maintainer reporting stable use on a non-toy project,
   recording version, workload and limitations. Existing bug reports show use
   but are not a stability report. Collect in parallel; do not impersonate a
   user or count a local smoke test. Missing external evidence or a missed
   target stays open unless the maintainer explicitly changes the criterion.
   The release report must distinguish met, failed and unverified gates.
   No merge, tag, publication, external outreach or waiver is implied here.

The builder chooses the schema enrichment mechanism, fixture layout and
instrumentation after checking the actual dependencies. Favor small independent
changes with fresh review. Passing tests do not prove universal absence of races,
performance on other machines, compatibility of undocumented internals, or
stability for workloads not exercised.
