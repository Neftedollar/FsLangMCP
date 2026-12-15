# Release performance and client-binding evidence

Run the performance harness on an idle host with the SDK available on `PATH`.
Use the DLL from the exact artifact being evaluated, with its sidecars and
dependencies next to it. A build-tree DLL is useful for development controls;
it is not evidence from running the installed package.

```sh
python3 -m scripts.release_baselines --server /absolute/path/to/FsLangMcp.dll
```

The script writes JSON to stdout and exits nonzero if any requirement fails or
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

On macOS 26.6.2 arm64, with SDK 10.0.201 and loaded .NET 10.0.5, the existing
0.21.0 Release DLL reported no inherited runtime override names. Warm passed:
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
