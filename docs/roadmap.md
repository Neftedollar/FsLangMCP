# Roadmap

A living document. **Not a delivery contract** — priorities shift with real usage signal.

## Current status

Version 1.0 stabilizes the **35 MCP tools** from [0.21.0](https://github.com/Neftedollar/FsLangMCP/releases/tag/v0.21.0). New modes are deferred to 1.x. Incompatible changes to documented inputs or results require a major version; consumers should tolerate new optional fields.

The [1.0.1 patch](release-evidence.md#101-patch) restores search coverage on large
project graphs and corrects constructor references. It adds no tools or input fields.

The [1.0.2 patch](release-evidence.md#102-patch) updates the project site and
NuGet listing without changing the server or its tool contract.

## 1.0 exit criteria

The maintainer accepted four [known limitations](release-evidence.md#release-decision) for 1.0.0: the cold-search target, the original Claude Code replay, independent user evidence and one unexplained parallel test failure. The [release evidence matrix](release-evidence.md#release-gates) retains those checks for follow-up. Package, CI and live platform checks still apply.

### Issue triage

This inventory classifies the 21 issues open during the December 15, 2026 audit, plus separately observed risks. A missing priority label is not evidence that a gate is met.

| Disposition | Issues and boundary |
| --- | --- |
| Reliability, in scope | [#199](https://github.com/Neftedollar/FsLangMCP/issues/199): the cursor-expiry and linked-source guards have targeted coverage; the original CI causes are not established. [#271](https://github.com/Neftedollar/FsLangMCP/issues/271#issuecomment-7736522592): after 1.0.0, two hosted Arm64 runs passed on image `20261207.0551.1` and [#378](https://github.com/Neftedollar/FsLangMCP/pull/378) restored `macos-latest`. |
| Contract expansion, deferred to 1.x | [#154](https://github.com/Neftedollar/FsLangMCP/issues/154) CLR exports (current `fcs_public_api` is F# declarations), and [#155](https://github.com/Neftedollar/FsLangMCP/issues/155) Release/`--warnaserror` profile (use a real Release build now). [#156](https://github.com/Neftedollar/FsLangMCP/issues/156): `fcs_dead_code` already unions static references across swept solution members; a single-project sweep cannot see downstream uses, and the tool does not classify test-only use or prove non-use. [#228](https://github.com/Neftedollar/FsLangMCP/issues/228) CLR-oriented type names is separate from [#232](https://github.com/Neftedollar/FsLangMCP/pull/232)'s overload metadata correction. |
| Additional capabilities, outside the freeze | [#231](https://github.com/Neftedollar/FsLangMCP/issues/231) SDK override, [#226](https://github.com/Neftedollar/FsLangMCP/issues/226) referenced source/decompilation, [#208](https://github.com/Neftedollar/FsLangMCP/issues/208) snippet execution, [#198](https://github.com/Neftedollar/FsLangMCP/issues/198) repo-wide multi-solution search, [#197](https://github.com/Neftedollar/FsLangMCP/issues/197) inferred signatures/compiled arity, [#195](https://github.com/Neftedollar/FsLangMCP/issues/195) CLR dumps, [#158](https://github.com/Neftedollar/FsLangMCP/issues/158) extract-member impact, [#157](https://github.com/Neftedollar/FsLangMCP/issues/157) field projection, [#153](https://github.com/Neftedollar/FsLangMCP/issues/153) module inventory, [#76](https://github.com/Neftedollar/FsLangMCP/issues/76) debugger, [#73](https://github.com/Neftedollar/FsLangMCP/issues/73) tree-sitter, [#63](https://github.com/Neftedollar/FsLangMCP/issues/63) general workspace edit handling, and [#55](https://github.com/Neftedollar/FsLangMCP/issues/55) project file operations. |
| Supporting work | [#213](https://github.com/Neftedollar/FsLangMCP/issues/213) dogfood harness and [#144](https://github.com/Neftedollar/FsLangMCP/issues/144) growth. Neither counts as a third-party stability report. |
| Compatibility correction | [Rename preview](tools-reference.md#fcs_rename_preview) distinguishes missing source files from transport disconnects. Callers upgrading from 0.21.0 should handle non-retryable `file_not_found`. |
| Unresolved client and dependency risks | [#121](https://github.com/Neftedollar/FsLangMCP/issues/121) still needs original-client replay. [#170](https://github.com/Neftedollar/FsLangMCP/issues/170) documents the separately installed runtime tools' dependency risk; the server's package audit does not cover it. |

The [unsaved rename regression](release-evidence.md#unsaved-rename-regression)
needs the exact candidate's live FSAC check on every CI platform. An older
smoke checking only the replacement string would miss a stale range.

## Deferred items / planned work

Ordered roughly by impact, not by date:

- **Walker performance benchmark** — `FieldFormClassifier` was rewritten in v0.9.0 (#124) to use `ParsedInput.fold`. The acceptance criteria called the new walker "comparable or shorter" than the old recursion but didn't benchmark cold-cache cost on large projects. Add a benchmark; profile if regression appears.
- **Killer-story blog content** — "VS.Threading rescue across 9 broken subagent sessions" and "Dogfooding loop on FsLangMcp 0.5 → 0.9" — adoption work targeted at the multi-agent F# audience.
- **`fcs_make_internal_visible` Variant B** — propose an `InternalsVisibleTo` attribute for the test project. Today only Variant A ships: preview removing `private` from one line, without writing the file.

## Will NOT do

Explicit non-goals — bring them up only if a strong adoption signal flips the call:

- **Compete with Ionide for editor use.** FsLangMcp is for agents. Human IDE workflows are well-served by Ionide / `fsautocomplete` directly; rebuilding that experience on top of MCP would dilute focus.
- **Replace `dotnet build` for ground-truth project validation.** FCS is faster, but `FSharpChecker` may serve from cached ASTs and miss cross-project staleness. For absolute certainty across project boundaries, `dotnet build` remains authoritative.
- **First-class Paket support.** `.fsproj` + NuGet `PackageReference` is the primary target. Paket users can almost certainly get FsLangMcp working but it isn't on the CI matrix.

## How priorities work

Triage order, highest first:

1. **Bug fixes** — anything where the documented contract is wrong on the wire.
2. **Security fixes** — vulnerable transitive packages, untrusted-input issues.
3. **Infrastructure / build** — keep CI green and `dotnet pack` working.
4. **Features** — new tools and response fields once the surface is stable.
5. **Polish** — error-message wording, tool descriptions, doc edits.
6. **Content** — blog posts, demos, conference talks.

Every reproducible UX behavior is filed directly as one bounded issue with version, request,
observed result, expected result, and acceptance criteria. New evidence for the exact same behavior
is added to that issue; unrelated observations are never batched into a numbered catch-all.
Positive/non-actionable notes stay in the originating report until they form a concrete request.
