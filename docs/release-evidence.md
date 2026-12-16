# 1.0 release evidence

A checklist and evidence inventory, not an acceptance report. **Published** means
the unmodified release artifact; **working build** means a local build from the
stabilization branch, which can also report `0.21.0`. Neither is the final clean
prerelease. A missing or unrun check is **unverified**; a check with a wrong
result or a missed limit is **failed**. A pass applies only to the artifact,
environment, and assertions that were exercised.

## 1.0.2 patch

[Site and package metadata](https://github.com/Neftedollar/FsLangMCP/pull/384)
are the only changes since 1.0.1 apart from the version and release documentation.
The package project URL points to the [site](https://neftedollar.com/FsLangMCP/);
the repository URL still points to GitHub. The packaged README is
[NUGET.md](../NUGET.md). There are no new server capabilities or changes to
the [known limitations](#release-decision).

## 1.0.1 patch

The [server changes](https://github.com/Neftedollar/FsLangMCP/pull/381) passed
[1,216 tests](https://github.com/Neftedollar/FsLangMCP/actions/runs/49564287153)
and [live checks on Linux, macOS and Windows](https://github.com/Neftedollar/FsLangMCP/actions/runs/49564286950)
on main at `456a146`, before the version bump. The tag workflow independently tests
the versioned package and checks its input schemas.

On the [Orleans fixture](https://github.com/Neftedollar/FsLangMCP/pull/381#issuecomment-7737382327),
the patched server analyzed all 13 projects and returned all ten expected sites
across five pages. This verifies coverage, not cold-start latency. The limitations
below remain; improved field-test diagnostics do not establish the cause of #199.

## Release decision

The maintainer accepted the following limitations for 1.0.0 on December 15, 2026.
They remain follow-up work, not passing checks. The local RC8 measurements
below used [b6f2bfc](https://github.com/Neftedollar/FsLangMCP/commit/b6f2bfc0e1ecbb72c4a6e46339872bc24f146c69),
not the final tagged package.

- **Cold search:** the five first field lookups took 7.891, 8.831, 8.473,
  8.142 and 7.929 seconds on the reference hardware with default settings.
  All returned three correct sites but exceeded 5 seconds (median 8.142 s).
  The five repeat selections took 0.281, 0.275, 0.275, 0.269 and 0.268 seconds.
  See the [measurement protocol](#performance-replay).
- **Original client:** the six sequential and three overlapping direct stdio
  sessions passed. They did not exercise [#121](https://github.com/Neftedollar/FsLangMCP/issues/121)
  inside signed-in Claude Code on macOS.
- **Independent use:** there was no dedicated third-party stability report for
  a non-trivial project.
- **Reliability:** one local parallel test returned zero of four field sites.
  A four-thread run passed. Forced response expiry can also produce that
  symptom with complete project coverage, but the original response did not
  record enough evidence to establish the cause. Track [#199](https://github.com/Neftedollar/FsLangMCP/issues/199).

## Release gates

| Gate | Evidence and status before final candidate verification |
| --- | --- |
| Three-release name stability | **Met for names.** Checksum-verified [0.19.0](https://github.com/Neftedollar/FsLangMCP/releases/tag/v0.19.0), [0.20.0](https://github.com/Neftedollar/FsLangMCP/releases/tag/v0.20.0), and [0.21.0](https://github.com/Neftedollar/FsLangMCP/releases/tag/v0.21.0) each advertised the same 35 names over stdio. Only optional `check.compact` and `check.maxDiagnostics` were added (191 → 193 → 193 properties). This does not establish response compatibility. |
| Input shape and help | [Schema tests](../scripts/tests/test_input_schema_e2e.py) compare complete wire schemas with the [0.21.0 fixture](../scripts/tests/input-schema-0.21.0.json) after removing property descriptions. Published 0.21.0 had 0 of 193 described properties; the working build has all 193. Record the byte cost on the exact candidate. |
| Tool behavior and blocker triage | See [contract evidence](#tool-contract-evidence) and [issue triage](roadmap.md#issue-triage). Verify the corrected missing-source discriminator on the installed candidate. Evidence on supported paths does not close missing branches. |
| Cursor/load reliability | `FindCursorIntegrationTests`, `FindCursorBoundaryTests` and `FindLinkedSourceTests` cover coherent traversal, stale restart, deadline behavior and linked sources. [#360](https://github.com/Neftedollar/FsLangMCP/pull/360) added [stdio traversal and partial-result probes](../scripts/tests/test_set_project_cache_e2e.py); rerun them on the installed candidate. [#199](https://github.com/Neftedollar/FsLangMCP/issues/199)'s [cursor](https://github.com/Neftedollar/FsLangMCP/actions/runs/45519373030/job/138887036472) and [linked-source](https://github.com/Neftedollar/FsLangMCP/actions/runs/45639056285/job/139292301699) failures are distinct. Guard coverage is not proof of the exact historic failures or hang causes. |
| Warm performance | Development control met the 2 s per-sample limit; idle-host candidate verification is unverified here. See [performance replay](#performance-replay). |
| Cold performance | **Failed** in the development control: all five semantic lookups passed, but each exceeded 5 s. This was not an idle-host candidate run. |
| Original-client binding and host coverage | **Unavailable**: no signed-in Claude Code replay here. Require the [nine-session replay](#claude-code-binding-replay-macos) and exact runtime/package identities. Other clients and direct stdio are not substitutes for this host check. |
| Documentation | Validate with `dotnet run --project docs/FsLangMcp.Docs.fsproj --no-restore -c Release -- check --strict` and `python3 scripts/audit-tool-descriptions.py`. The live working-build Quickstart corroborates the documented coordinates, counts, and read-only edits; it does not validate every host or page example. |
| Clean candidate build and package | On one exact revision run locked restore, warning-free Release build, full tests with no skipped release checks, and pack with matching `Version` and `PackageVersion`. Verify checksum, CLI/initialize/tool versions with [the package verifier](../scripts/verify-package-version.py), and run isolated package stdio outside the source tree. Record artifact-specific results separately. |
| CI SDKs, coverage, and OS matrix | **Unverified here.** Run [.NET SDK 10.0.100 and 10.0.400 tests and coverage](../.github/workflows/ci.yml) and [pinned live FSAC](../.github/workflows/live-fsac.yml) on Linux, macOS, and Windows for the candidate. Old CI success and a local macOS run do not satisfy these gates. |
| Independent review and third-party use | Review the exact candidate revision independently. A third-party report of stable use on a non-toy project is **missing**; issue traffic, maintainers' smoke tests, and sample-project success are not substitutes. |

## Tool contract evidence

Both the live matrix and the publish job invoke the package verifier with
`--input-baseline scripts/tests/input-schema-0.21.0.json`. The installed tool
must return the released input shapes and nonblank help for every direct
property over `tools/list`. This catches missing XML help even when the DLL
and all three reported versions are correct. It does not check every response.

The rows match the 35 `tools/list` names from the working build. A direct
stdio smoke called every registered tool on one restored library; it checked
tool-specific fields, not just transport success. Some correct outcomes in that
fixture are empty or incomplete. A separate published-0.21.0 edge probe covered
several invalid inputs, cursors and recovery paths. References to .NET test
groups below identify narrower handler or helper evidence, not necessarily
wire tests. The [schema tests](../scripts/tests/test_input_schema_e2e.py) send one
malformed binding to every tool and require MCP `isError=true`; this is separate
from domain errors after binding. “Gap” identifies an unverified branch, not a
confirmed failure or a claim that no indirect test exists.

| Tool | Success or useful empty evidence | Error, partial, stale, or retry evidence |
| --- | --- | --- |
| `check` | Stdio and Quickstart: fresh clean FCS verdict; `CheckTests` also covers compiler errors. Live toolchain checks FSAC diagnostics and unsaved reanalysis. | `CheckTests`: bad speed/snippet/path, cold cache and empty glob are not clean; `ScriptCheckTests`: SDK pin failure and recovery. Neither runs a Release build on the user's project. |
| `fcs_analyzer_diagnostics` | Live configured CLI: two IONIDE-006 findings, severity filter/cap and successful empty report; plain-library stdio: `no_analyzers`. `AnalyzerDiagnosticsTests` covers parser and counts. | Disabled or absent CLI reports `analyzers_configured`; unusable plugin setup fails and a partial solution preserves known findings. No general plugin compatibility or cross-OS claim. |
| `fcs_analyzer_setup_preview` | Stdio returned a nonempty plan; `AnalyzerSetupPreviewTests` covers custom packages and a partly configured project. | Tests cover missing context. Gap: fully configured/no-edit case over stdio. |
| `fcs_check_compile_order` | Stdio: zero problems on the library; `CompileOrderTests`: reversed file order flags a problem and symbol filter narrows. | Tests cover missing context; gap: incomplete evaluation through the tool. |
| `fcs_create_file_plan` | Stdio returns the planned filename without creating it; `CreateFilePlanTests` covers anchors, namespace convention, and end insertion. | Missing project rejected in tests and published stdio; gap: absent insertion anchor and unavailable evaluation at the wire boundary. |
| `fcs_dead_code` | `DeadCodeTests`: unused private candidates, optional public candidates. Working-build stdio: Quickstart's `describe` is a candidate when scanning Domain alone, but not with App included. | `test_set_project_cache_e2e`: clean empty, failed project, partial results and compiler errors distinguished; FCS-only selection with missing project is not authoritative. No test-only classification or proof of non-use. |
| `fcs_diagnostic_fixes` | Live FSAC produced an FS0039 range and grouped fix title/kind/summary; clean-file stdio returns zero. `DiagnosticFixesTests` covers grouping and edit summaries. | Live changed buffer reported `unknown` / `diagnostics_stale`; published stdio rejects absent source. Gap: endpoint timeout/recovery and correctness of all suggested edits. |
| `fcs_explain_diagnostic` | Stdio: FS0039 curated explanation and auto-fetch from supplied unsaved text. | `ExplainDiagnosticTests`: malformed input and `unknown_code`; gap: position auto-fetch with no diagnostic. |
| `fcs_file_outline` | Stdio and Quickstart: summary headers; `FcsBridgeTests` and `test_symbol_coordinates_e2e`: full mode and linked/unsaved source. | Typed-arguments tests reject malformed path inputs; `FileOutlineBudgetTests` covers downgrade and narrowing. Gap: final-cap interaction with diagnostics and CustomOperation data over stdio. |
| `fcs_get_project_options` | Stdio and live toolchain: project identity and positive `optionsCount` matching `otherOptions`. | Published stdio: missing context and missing `.fsproj` return errors, not empty option success. Gap: transient evaluation retry. |
| `fcs_make_internal_visible` | Stdio previews `let private` removal and yields the same edit for different columns; `FcsBridgeTests` covers `and`, comments, strings, and `no_action`. | Blank path or omitted required column rejected. The text heuristic is not proof of a safe edit for every declaration form. |
| `fcs_nuget_members` | Stdio returns framework members; `NugetClassFieldTests` and independent compiled CLR fixtures distinguish overload visibility and abstractness. | `FcsBridgeTests` covers invalid input; `NugetClassFieldTests` distinguishes missing type from missing package. Gap: end-to-end traversal/recovery and unsupported metadata identities. |
| `fcs_nuget_types` | Stdio returns framework types; published edge probe advanced a real cursor. `NugetPackageMapTests` covers package/assembly mapping. | Published probe rejects malformed cursor; `NugetClassFieldTests` covers package misses and hints. Gap: full traversal and multi-assembly package resolution on the same installed candidate. |
| `fcs_project_outline` | `OutlineE2ETests`: filter before pagination, test-project source and linked/missing files. Stdio confirms the workspace-ancestor filtering correction. | Tests cover invalid limits, deterministic zero-budget `unknown`, and failed discovery: partial, no continuation, restart after resolving coverage; cancellation retains worker ownership. |
| `fcs_public_api` | Stdio reports F# declarations; `PublicApiTests` and `PublicApiCharBudgetTests` cover visibility and full cursor traversal. | Published stdio rejects missing context, missing project and malformed cursor; tests cover invalidation after source/compile-graph changes. Gap: authoritative zero after unavailable evaluation. |
| `fcs_refactor_impact` | `RefactorImpactTests`: cross-project uses/tests, breaking signature, move order. Stdio without test coverage returns correctly partial. | Tests cover missing target, incomplete pagination and indeterminate API membership. Gap: malformed kind through the public endpoint. |
| `fcs_referenced_symbols` | Stdio finds framework symbols; published probe advances a cursor and returns a no-match result without one. | Published probe rejects malformed cursor; `FcsBridgeTests` covers missing project and blank query. Gap: missing reference in a partially usable project. |
| `fcs_rename_preview` | Live Quickstart: two edits in two files; `RenamePreviewTests` covers grouped edits and no-op/malformed replies. | `LspBridgeTests` covers missing source and parent without a buffer: `infrastructure_error` / `file_not_found`, not retryable. Previously reported as retryable `disconnected`. Check successful previews in the same generation before and after this error. Gap: full live no-op and unsaved/linked rename coverage. |
| `fcs_review_scan` | Stdio inspects the source; `ReviewScanTests` covers categories, limits and project mode without a build. Workspace-ancestor regression exercised around checkout paths. | Unknown category/missing target tests; missing in-scope files cause `partial` rather than a clean scan. Out-of-scope files do not count against coverage. |
| `fcs_signature_help` | `test_symbol_coordinates_e2e`: real FCS overloads at/after the parenthesis, nested unsaved CRLF calls, explicit/selected/linked contexts. | Same stdio tests distinguish invalid coordinates from valid no-call results. Gap: every FCS unavailability mode. |
| `fcs_signature_status` | Stdio: `no_signature_file`; `SignatureStatusTests` covers matching `.fsi`, missing members and stale declarations. | Tests reject a `.fsi` input path. Gap: unavailable project/signature check through the full tool chain. |
| `fcs_suggest_open` | Stdio finds `System.Text` for `StringBuilder`; `FcsBridgeTests` covers local-first and legitimate empty results. | Stdio rejects path-only context; tests cover blank symbol name. Explicit-project control confirms compatibility fields are ignored. Gap: partial reference coverage. |
| `fcs_symbol_at_word` | `test_symbol_coordinates_e2e`: real identity, mixed coordinate bases, linked and unsaved files, and external symbol with no local definition range. | Same tests cover `invalid_line`, `invalid_occurrence`, `no_candidate`, `ambiguous_word` and explicit selection recovery. Gap: every project-evaluation failure. |
| `fcs_tests_for_symbol` | `TestsForSymbolTests`: reference sites, enclosing tests, pagination, and true empty. Production-only stdio returns indeterminate rather than a false zero. | Tests cover blank query, one-budget timeout and retryable busy, plus solution-widening hints. Does not execute tests or prove behavioral coverage. |
| `find` | Stdio: 17 Quickstart sites and complete field/definition controls. Inventory, linked and foreign-definition regressions independently verify exact sites and coverage. | `FindTests` / `FindCursorIntegrationTests` / `FindCursorBoundaryTests`: malformed shapes/cursors, incomplete zero, partial positive, stale restart and same-cursor retry after incomplete validation. Package controls must rerun. |
| `fsharp_project_inspect` | Stdio returns compile order; `ProjectHealthTests` covers evaluated options, imports and external links (not XML-only lookup). | Published stdio rejects missing context and target. Gap: unavailable evaluation and generated-file toggle on the installed candidate. |
| `fsharp_runtime_status` | Stdio returns running version; `RuntimeStatusTests` covers totals, absent child and explicit unavailable counters. | Live toolchain observes child disappearance/replacement. No extra domain-invalid path documented; malformed binder inputs are covered separately. |
| `fsharp_signature_data` | Live stdio returned an FSAC `signatureData` envelope at a call site. | Published stdio rejects missing source. Gap: empty, wrong-context and fresh-generation recovery through this endpoint. |
| `fslangmcp_version` | Direct stdio equals initialize version; package verifier also checks archive and CLI. An SDK pin error leaves the server able to answer this call. | No domain-invalid or partial static payload expected; the compatibility `_placeholder` is covered by binder rejection. |
| `project_health` | Stdio reports discovery state; `ProjectHealthTests` covers restored and unrestored options and solution summaries. | `test_sdk_pin_preflight_e2e` pins SDK blocker; tests cover missing project, incomplete test discovery and different live LSP context. Preflight does not build or test. |
| `set_project` | Live `.sln` and `.slnx` Quickstart load both existing projects; cache stdio tests cover retained hits and refresh. | `LspBridgeTests` covers ambiguous/invalid/not-ready cases; SDK pin stdio and empty-solution control reject unsupported inputs. Live toolchain tests restart and generation advance. |
| `textDocument_codeAction` | `CodeActionTests` verifies serialized ranges/context; live stdio accepts null/list with empty diagnostic context, not proof of a usable fix. | Published stdio rejects missing source. Gap: real nonempty action and distinction between empty and transient failure for this endpoint. |
| `textDocument_completion` | Live stdio found `Length` at a known call site. | Published stdio rejects missing source. Gap: valid empty, unsaved completion and recovery after restart. |
| `textDocument_formatting` | Live toolchain checks formatted output and real edits via pinned Fantomas/FSAC. | Published stdio rejects missing source. Gap: no-op, unsaved formatting and unavailable formatter through the MCP endpoint. |
| `textDocument_rename` | Live Quickstart returned `WorkspaceEdit` for both projects with unchanged source hashes; live toolchain covers buffers and recovery after FSAC replacement. | Published stdio rejects missing source. Gap: complete shadowing/aliased-open and no-op matrix; missing file behavior differs from `fcs_rename_preview`. |

### Unsaved rename regression

An earlier edit for `sum` can replace only `plu` in a new `plus` buffer:
checking `newText` alone misses the trailing letter. [The bridge tests](../tests/FsLangMcp.Tests/LspBridgeTests.fs)
withhold matching acknowledgements and check the request never leaves the bridge.
The [live smoke](../scripts/runtime-toolchain.py) now checks both endpoints against
successive unsaved identifiers of different lengths and applies the exact
single-file edits in memory. Run it against the installed package. This control
does not establish freshness of other open files. Missing-source errors are
covered separately from acknowledgement timeouts.

## Performance replay

For release acceptance use the idle reference host: Apple M1 Pro, macOS 26.6.2,
and .NET SDK 10.0.201 on `PATH`. Record the chip and OS version separately
(`sysctl -n machdep.cpu.brand_string` and `sw_vers -productVersion`); check
both `warm.sdkVersion` and `cold.sdkVersion` in the report. A `passed` result
checks the measured workloads and artifact metadata, not the reference host,
its load, or the absence of runtime overrides. Other hosts are useful controls
but cannot satisfy this gate.

Use the DLL from the exact artifact being evaluated, with its sidecars and
dependencies next to it. A build-tree DLL is useful for development controls;
it is not evidence from running the installed package.

```sh
python3 -m scripts.release_baselines --server /absolute/path/to/FsLangMcp.dll
```

The script writes JSON to stdout and exits nonzero if a harness check fails or
cannot be verified. `failed` means an observed result was wrong or over budget;
`unavailable` means required evidence could not be collected. Both may occur in
one run: keep the full output, including every attempted sample. The harness
does not retry or drop unsuccessful samples, adjust runtime settings, or run as
a timing test in CI. Unit tests exercise the gate independently of real timings:
`python3 -m unittest scripts.tests.test_release_baselines`.
An invalid received response retains its round-trip timing. A transport failure
without a received response retains the elapsed lower bound
(`timingComplete=false`); it can prove an overrun but cannot contribute a
complete median or maximum.
Leave the testing-only `FSLANGMCP_SERVER_DLL` variable unset; the harness takes
its server path from `--server`.

The JSON records the running server version from MCP initialization, selected
fixture SDK, OS/architecture, loaded runtime from the server process on macOS
or Linux, and the supplied DLL's runtime and dependency metadata. Process
mapping evidence can be unavailable (for example, if `lsof` cannot inspect
the macOS process); an installed-runtime list is not a substitute. Configured
runtime properties come from the DLL's runtimeconfig file. Inherited
`DOTNET_*`, `COMPlus_*`, `COREHOST_*`, `FSLANGMCP_*`, and `FSAC_*`
setting names are listed without their values. For an intentional override,
record the relevant non-secret values separately and label the result as
custom; do not count it as a shipping-default run.

| Gate | Measured request | Evidence required |
| --- | --- | --- |
| Warm, ≤2 s each | Five repeat `set_project` calls on the same ten-project `.slnx` in one session, with `restartLsp=false` | Project-options readiness and all ten exact project paths on each selection. Untimed controls before the first selection and after every measured selection prove complete coverage, ten exact definitions in ten files, and ten hits, zero misses and zero incompletes in both cache ledgers. |
| Cold, ≤5 s each | Five first `find` calls, each in a fresh initialized process, for `Workload6.Row`, `kind=field`, `field=Count`, `scope=project`, `timeoutMs=90000` | Complete analysis and delivery of three exact field sites in `M6.fs`, with one miss, zero hits and zero incompletes in each cache ledger. |

Warm first loads the ten independent `net10.0` projects (`P1` through `P10`).
The default automatic semantic warm-up only warms eight projects. An untimed
workspace definition lookup for `sample` primes the remaining two. The next
lookup must independently verify all ten FCS hits; `projectOptions=true` or
FSAC readiness alone would not prove that.

Cold builds one `net10.0` project with ten ordered compile items
(`M0.fs` through `M9.fs`), each exactly 5,000 nonblank lines. Its three expected
sites have 1-based lines and 0-based, end-exclusive columns: literal assignment
at `3:[22,27)`, read at `4:[19,26)` (the FCS range includes `x.`), and record
update at `5:[28,33)`. There is no `set_project`, version-tool call, or other
tool call before the measured request; fresh process caches do not imply
cold OS filesystem caches.

Fixture creation, restore/build, process startup and the MCP handshake are
excluded. Elapsed time includes request send, server work, and receipt and
decoding of the response, not just internal handler time. Compare each full
elapsed value to the limit before rounding. Medians and maxima are summaries,
not substitutes for all five samples. These gates do not measure IDE/LSP
startup or imply other projects or workloads meet the same targets.

### Development control (not release acceptance)

On macOS 26.6.2 arm64, with SDK 10.0.201 and loaded .NET 10.0.5, the working
Release DLL from the `6ec2f4e` source state reported version `0.21.0` and no
inherited runtime override names. It was not the published 0.21.0 binary. Warm passed:
1.182, 1.147, 1.162, 1.191 and 1.152 s (median 1.162 s; max 1.191 s).
Cold failed the latency gate: 7.580, 7.582, 7.579, 8.300 and 8.003 s
(median 7.582 s; max 8.300 s); all five cold responses nevertheless passed
the semantic and cache checks. The machine had other active workloads. This
was neither an idle-host acceptance run nor a result for the release candidate.

## Claude Code binding replay (macOS)

This gate needs the **original signed-in Claude Code client** with the intended
candidate installed and configured as its direct FsLangMCP MCP server. Before
launching subagents, record the artifact/version, client version, macOS build,
SDK and MCP launch configuration (without secrets). In an isolated workspace,
prepare a restored F# project with a known definition, for example
`Lib.Say.hello` in `Library.fs`. Do not inherit an already-open MCP session.

For each fresh subagent, in its own MCP session:

1. Call `fsharp_runtime_status` with `{"includeProcessIds":true}` and record
   `process.pid`. Call `fslangmcp_version` and record `fslangmcpVersion`; it must
   equal the candidate version, not just the installed version on disk.
2. Call `set_project` on the fixture's absolute path with LSP startup enabled
   (the default). Require `status="ok"`, the exact selected project,
   `result.readiness.lsp=true` and `result.readiness.projectOptions=true`.
3. Use `find` with `kind="definition"`, `query="Lib.Say.hello"` and
   `scope="project"`. Require `status="succeeded"`, complete coverage and
   delivery, and exactly the expected FCS definition, file and source range.
   Preserve the responses and keep the PID, version, readiness and semantic
   outcome together in the per-session record.

Run six fresh subagents sequentially, waiting for each to finish before
starting the next. Then start three fresh subagents concurrently; confirm that
their sessions actually overlap while performing the checks. Require nine
distinct non-null MCP server PIDs and nine successful records. Merely seeing
nine requests, successful handshakes, or an installed version does not show
nine client bindings. Record unavailable access, missing telemetry or any
failed session explicitly rather than substituting another client.

No signed-in Claude Code replay was available for this task; the nine-session
original-client gate is **unavailable**. Direct stdio controls can verify
transport and isolated server processes, but are not evidence of Claude Code
subagent binding.
