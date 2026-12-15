#!/usr/bin/env python3
"""Measure the warm selection and cold field-search release gates over MCP stdio."""

from __future__ import annotations

import argparse
import json
import math
import os
import platform
import queue
import re
import statistics
import subprocess
import tempfile
import time
from contextlib import contextmanager
from dataclasses import dataclass
from pathlib import Path

if __package__:
    from .tests.test_sdk_pin_preflight_e2e import StdioClient, canonical_path
else:
    from tests.test_sdk_pin_preflight_e2e import StdioClient, canonical_path

SAMPLES = 5
EXCEPTIONS = (AssertionError, KeyError, OSError, ValueError, TypeError, queue.Empty, subprocess.SubprocessError)
WIRE_ERRORS = EXCEPTIONS + (AttributeError, IndexError)
COUNTERS = ("hits", "misses", "incomplete", "state")
CACHE_KEYS = ("projectOptions", "projectUses")
RANGE_KEYS = ("startLine", "startColumn", "endLine", "endColumn")


@dataclass(frozen=True)
class Fixture:
    selection: Path
    projects: tuple[Path, ...]
    sites: tuple[tuple, ...]

    @property
    def warm(self) -> bool:
        return self.selection.suffix == ".slnx"


def write_project(project: Path, files: list[str]) -> None:
    compile_items = "\n".join(f'    <Compile Include="{name}" />' for name in files)
    project.write_text(
        '<Project Sdk="Microsoft.NET.Sdk">\n'
        '  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>\n'
        f'  <ItemGroup>\n{compile_items}\n  </ItemGroup>\n</Project>\n',
        encoding="utf-8",
    )


def make_warm_fixture(root: Path) -> Fixture:
    projects, sites = [], []
    for number in range(1, 11):
        name = f"P{number}"
        directory = root / name
        directory.mkdir(parents=True)
        project = directory / f"{name}.fsproj"
        source = directory / "Values.fs"
        write_project(project, [source.name])
        source.write_text(f'module {name}.Values\nlet sample = "{name}"\n', encoding="utf-8")
        projects.append(project)
        sites.append((canonical_path(source), "definition", f"{name}.Values.sample", 2, 4, 2, 10))
    members = "\n".join(f'  <Project Path="{path.relative_to(root).as_posix()}" />' for path in projects)
    solution = root / "Warm.slnx"
    solution.write_text(f"<Solution>\n{members}\n</Solution>\n", encoding="utf-8")
    return Fixture(solution, tuple(projects), tuple(sites))


COMPUTE = """let compute{i} (qty:int) (cost:int) =
    let vat = {vat}
    let amount = qty * cost
    let discount = amount / 20
    let discounted = amount - discount
    let tax = discounted * vat / 100
    let subtotal = discounted + tax
    let shipping =
        if qty > {i} then 0
        elif qty <= 0 then 0
        else 40
    let total = subtotal + shipping
    if qty < 0 then None
    elif cost < 0 then None
    else Some total
"""


def make_cold_fixture(root: Path) -> Fixture:
    root.mkdir()
    project = root / "Cold.fsproj"
    files = [f"M{i}.fs" for i in range(10)]
    write_project(project, files)
    body = "".join(COMPUTE.format(i=i, vat=i % 27) for i in range(333))
    site_lines = (
        ("field-set-literal", 'let seed = { Key = 1; Count = 2; Status = "new" }', "Count"),
        ("field-read", "let size (x:Row) = x.Count", "x.Count"),  # FCS spans the receiver too.
        ("field-set-update", "let copy (x:Row) = { x with Count = 2 }", "Count"),
    )
    sites = []
    for number, name in enumerate(files):
        path = root / name
        lines = [f"module Workload{number}", "type Row = { Key : int; Count : int; Status : string }"]
        for kind, line, span in site_lines:
            lines.append(line)
            if number == 6:
                start = line.index(span)
                sites.append((canonical_path(path), kind, "Workload6.Row.Count",
                              len(lines), start, len(lines), start + len(span)))
        path.write_text("\n".join(lines) + "\n" + body, encoding="utf-8")
    return Fixture(project, (project,), tuple(sites))


def pick(payload: dict, keys) -> dict:
    return {key: payload.get(key) for key in keys}


def check_fields(errors: list[str], label: str, actual: dict, expected: dict) -> None:
    for key, value in expected.items():
        observed = actual.get(key)
        if type(observed) is not type(value) or observed != value:
            errors.append(f"{label}.{key}: expected {value!r}, got {observed!r}")


def evidence(errors: list[str], **details) -> dict:
    return {"status": "failed" if errors else "passed", "errors": errors, **details}


def strict_json_loads(text: str):
    def finite_float(token: str) -> float:
        value = float(token)
        if not math.isfinite(value):
            raise ValueError(f"nonfinite JSON number: {token}")
        return value

    # parse_constant catches NaN/Infinity; parse_float also catches exponent overflow.
    return json.loads(text, parse_constant=finite_float, parse_float=finite_float)


def sanitize_nonfinite(value, errors: list[str]):
    # StdioClient already decoded the outer JSON envelope. Preserve malformed
    # numbers as strings in raw evidence instead of losing the strict JSON report.
    if isinstance(value, float) and not math.isfinite(value):
        errors.append(f"invalid MCP response: nonfinite JSON number: {value!r}")
        return repr(value)
    if isinstance(value, dict):
        return {key: sanitize_nonfinite(child, errors) for key, child in value.items()}
    if isinstance(value, list):
        return [sanitize_nonfinite(child, errors) for child in value]
    return value


def selection_evidence(payload: dict, fixture: Fixture) -> dict:
    result = payload.get("result") or {}
    selected = pick(result, ("projectPath", "solutionMode", "loadedProjects", "lspRestartRequested",
                             "semanticWarmup"))
    errors = []
    check_fields(errors, "set_project", payload, {"status": "ok"})
    check_fields(errors, "selection", selected, {"solutionMode": True, "lspRestartRequested": False})
    options_ready = (result.get("readiness") or {}).get("projectOptions")
    if options_ready is not True:
        errors.append("selection.readiness.projectOptions is not true")
    if not selected["projectPath"] or canonical_path(selected["projectPath"]) != canonical_path(fixture.selection):
        errors.append("selection.projectPath is not the requested solution")
    loaded = selected["loadedProjects"]
    if not isinstance(loaded, list) or sorted(map(canonical_path, loaded)) != sorted(map(canonical_path, fixture.projects)):
        errors.append("selection.loadedProjects is not the exact project inventory")
    return evidence(errors, projectOptionsReady=options_ready, **selected)


def find_evidence(payload: dict, fixture: Fixture, *, prime: bool = False) -> dict:
    projects, count = len(fixture.projects), len(fixture.sites)
    requested = ({"scopeResolved": "workspace", "kindResolved": "definition"} if fixture.warm
                 else {"scopeResolved": "project", "kindResolved": "field"})
    errors = []
    top = {"status": "succeeded", "outcome": "matched", "projectsSwept": projects,
           "resultSetComplete": True, "totalSites": count, "returnedSiteCount": count}
    optional_delivery = {
        "truncated": False, "nextCursor": None, "deliveryStatus": "complete",
        "sitesTruncatedByBudget": False, "paginationRestartRequired": False,
        "retrySameCursor": False, "totalEstimateIsLowerBound": False,
        "paginationIncompleteReason": None,
    }
    top.update({key: value for key, value in optional_delivery.items() if key in payload})
    check_fields(errors, "find", payload, top)
    resolution = {"complete": True, "fcsSiteCount": count, **requested}
    check_fields(errors, "resolution", payload.get("resolution") or {}, resolution)
    coverage = pick(payload.get("coverage") or {}, (
        "complete", "projectsRequested", "projectsAnalyzed", "projectsFailed", "projectsMissing",
        "projectsTimedOut", "projectsBusy", "projectsNotStarted",
    ))
    check_fields(errors, "coverage", coverage, dict(
        complete=True, projectsRequested=projects, projectsAnalyzed=projects,
        projectsFailed=0, projectsMissing=0, projectsTimedOut=0, projectsBusy=0, projectsNotStarted=0,
    ))
    caches = {name: pick((payload.get("cacheState") or {}).get(name) or {}, COUNTERS)
              for name in CACHE_KEYS}
    if not prime:
        hits, misses = (projects, 0) if fixture.warm else (0, 1)
        for name, ledger in caches.items():
            check_fields(errors, name, ledger, dict(hits=hits, misses=misses, incomplete=0, state="observed"))

    rows = payload.get("sites")
    actual = []
    if isinstance(rows, list):
        for item in rows:
            coordinates = pick(item.get("range") or {}, RANGE_KEYS)
            if (isinstance(item.get("file"), str)
                    and isinstance(item.get("kind"), str)
                    and isinstance(item.get("symbolFullName"), str)
                    and all(type(value) is int for value in coordinates.values())):
                actual.append((canonical_path(item["file"]), item["kind"], item["symbolFullName"],
                               *coordinates.values()))
    exact_sites = isinstance(rows, list) and len(rows) == count and sorted(actual) == sorted(fixture.sites)
    if not exact_sites:
        errors.append("find.sites did not match the exact file, kind, symbol and source ranges")
    return evidence(errors, response=pick(payload, top), coverage=coverage, cacheState=caches,
                    exactSites=exact_sites, **({"sites": rows} if not exact_sites or not fixture.warm else {}))


def combined_status(statuses) -> str:
    seen = set(statuses)
    return "failed" if "failed" in seen else "unavailable" if "unavailable" in seen else "passed"


def summarize(samples: list[dict], limit: float) -> dict:
    times = [sample.get("elapsedSeconds") for sample in samples]
    valid = [type(t) in (float, int) and math.isfinite(t) and t >= 0 for t in times]
    complete = len(times) == SAMPLES and all(valid) and all(
        sample.get("timingComplete", True) for sample in samples
    )
    overruns = [i for i, (t, ok) in enumerate(zip(times, valid), 1) if ok and t > limit]
    return {
        "status": combined_status([
            *(sample["status"] for sample in samples),
            "passed" if complete else "unavailable", "failed" if overruns else "passed",
        ]),
        "limitSeconds": limit,
        "samples": samples,
        "completeTimings": complete,
        "medianSeconds": statistics.median(times) if complete else None,
        "maximumSeconds": max(times) if complete else None,
        "overLimitSamples": overruns,
    }


def unavailable(error: Exception) -> dict:
    return {"status": "unavailable", "errors": [f"{type(error).__name__}: {error}"]}


@contextmanager
def connection(server: Path, directory: Path):
    client = StdioClient(server, directory)
    try:
        response = client.request("initialize", {
            "protocolVersion": "2024-11-05", "capabilities": {},
            "clientInfo": {"name": "release-baselines", "version": "1"},
        })
        version = response["result"]["serverInfo"]["version"]
        if not isinstance(version, str) or not version:
            raise ValueError("server version unavailable in initialize response")
        client.notify("notifications/initialized", {})
        yield client, version
    finally:
        client.close()


def observe(client, tool, arguments, validate, *, timed: bool = False) -> dict:
    start = time.perf_counter()

    def timing(complete: bool) -> dict:
        return {"elapsedSeconds": time.perf_counter() - start, "timingComplete": complete} if timed else {}

    # Keep receipt separate from decoding tool content: a corrupt response has
    # a measured round trip, while a disconnect or timeout only has a lower bound.
    try:
        response = client.request("tools/call", {"name": tool, "arguments": arguments})
    except WIRE_ERRORS as exc:
        return {**unavailable(exc), **timing(False)}
    try:
        numerical_errors = []
        response = sanitize_nonfinite(response, numerical_errors)
        if numerical_errors:
            return {**evidence(numerical_errors, response=response), **timing(True)}
        result = response["result"]
        if result.get("isError"):
            return {**evidence(["MCP tool error"], response=response), **timing(True)}
        payload = strict_json_loads(result["content"][0]["text"])
    except WIRE_ERRORS as exc:
        return {**evidence([f"invalid MCP response: {exc}"], response=response), **timing(True)}
    measurement = timing(True)
    try:
        result = validate(payload)
    except WIRE_ERRORS as exc:
        result = evidence([f"invalid evidence: {exc}"], response=payload)
    return {**result, **measurement}


def command(args: list[str], cwd: Path) -> str:
    run = subprocess.run(args, cwd=cwd, text=True, capture_output=True, timeout=300)
    if run.returncode != 0:
        raise ValueError(f"{' '.join(args)} exited {run.returncode}\n{run.stdout}{run.stderr}")
    return run.stdout.strip()


def runtime_observation(client: StdioClient, directory: Path, version: str) -> dict:
    # Observe the loaded runtime, not just the list installed on disk. This is
    # outside the measured request and needs no pre-find tool call or env changes.
    pid = client._process.pid
    try:
        if platform.system() == "Linux":
            mappings = Path(f"/proc/{pid}/maps").read_text(encoding="utf-8")
        elif platform.system() == "Darwin":
            mappings = command(["lsof", "-nP", "-p", str(pid), "-Fn"], directory)
        else:
            raise ValueError("loaded-runtime inspection implemented on Linux and macOS")
        found = set(re.findall(r"/shared/Microsoft\.NETCore\.App/([^/\s]+)/libcoreclr\.(?:so|dylib)\b", mappings))
        if len(found) != 1:
            raise ValueError("could not identify one loaded Microsoft.NETCore.App from process mappings")
        result = evidence([], runtimeVersion=found.pop())
    except EXCEPTIONS as exc:
        result = unavailable(exc)
    return {"serverVersion": version, "pid": pid, **result}


def warm_run(server: Path, fixture: Fixture, *, default_warmup: bool) -> dict:
    directory = fixture.selection.parent
    command(["dotnet", "restore", str(fixture.selection), "-p:NuGetAudit=false"], directory)
    select = {"projectPath": str(fixture.selection), "restartLsp": False}
    find = {"query": "sample", "kind": "definition", "scope": "workspace"}
    with connection(server, directory) as (client, version):
        setup = observe(client, "set_project", select, lambda reply: selection_evidence(reply, fixture))
        if default_warmup and setup["status"] != "unavailable":
            check_fields(setup["errors"], "semanticWarmup", setup.get("semanticWarmup") or {},
                         dict(selected=10, warmed=8, complete=False))
            if setup["errors"]:
                setup["status"] = "failed"
        prime = observe(client, "find", find, lambda reply: find_evidence(reply, fixture, prime=True))
        controls = [observe(client, "find", find, lambda reply: find_evidence(reply, fixture))]
        samples = []
        for _ in range(SAMPLES):
            samples.append(observe(client, "set_project", select,
                                   lambda reply: selection_evidence(reply, fixture), timed=True))
            controls.append(observe(client, "find", find, lambda reply: find_evidence(reply, fixture)))
        runtime = runtime_observation(client, directory, version)
    summary = summarize(samples, 2)
    summary["status"] = combined_status([
        summary["status"], setup["status"], prime["status"], runtime["status"],
        *(control["status"] for control in controls),
    ])
    return {**summary, "setup": setup, "primingLookup": prime, "cacheControls": controls,
            "runtime": runtime}


def cold_run(server: Path, fixture: Fixture) -> dict:
    directory = fixture.selection.parent
    command(["dotnet", "build", str(fixture.selection), "-p:NuGetAudit=false"], directory)
    find = {"query": "Workload6.Row", "kind": "field", "field": "Count", "scope": "project",
            "projectPath": str(fixture.selection), "timeoutMs": 90000}
    samples = []
    for _ in range(SAMPLES):
        try:
            with connection(server, directory) as (client, version):
                sample = observe(client, "find", find, lambda reply: find_evidence(reply, fixture), timed=True)
                runtime = runtime_observation(client, directory, version)
                sample["runtime"] = runtime
                sample["status"] = combined_status([sample["status"], runtime["status"]])
        except WIRE_ERRORS as exc:
            sample = {**unavailable(exc), "elapsedSeconds": None}
        samples.append(sample)
    return summarize(samples, 5)


def run_phase(mode: str, limit: float, make_fixture, run) -> dict:
    try:
        with tempfile.TemporaryDirectory(prefix=f"fslangmcp_release_{mode}_") as temp:
            directory = Path(temp).resolve()
            sdk = command(["dotnet", "--version"], directory)
            if not sdk:
                raise ValueError("dotnet --version returned no SDK version")
            result = run(make_fixture(directory / mode))
            return {**result, "sdkVersion": sdk}
    except WIRE_ERRORS as exc:
        return {**unavailable(exc), **summarize(
            [{"status": "unavailable", "elapsedSeconds": None} for _ in range(SAMPLES)], limit,
        )}


def artifact(server: Path) -> dict:
    try:
        if not server.is_file():
            raise FileNotFoundError(server)
        runtime = strict_json_loads(server.with_suffix(".runtimeconfig.json").read_text(encoding="utf-8-sig"))
        deps = strict_json_loads(server.with_suffix(".deps.json").read_text(encoding="utf-8-sig"))
        libraries = [key for key in deps["libraries"] if key.split("/")[0] in {
            "FsLangMcp", "FSharp.Core", "FSharp.Compiler.Service", "Ionide.ProjInfo", "Ionide.ProjInfo.FCS",
            "ModelContextProtocol", "ModelContextProtocol.Core",
        }]
        return evidence([], runtimeOptions=runtime["runtimeOptions"], runtimeTarget=deps["runtimeTarget"],
                        keyLibraries=sorted(libraries))
    except EXCEPTIONS as exc:
        return unavailable(exc)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, required=True, help="path to a built or extracted FsLangMcp.dll")
    server = parser.parse_args().server.resolve()
    overrides = sorted(key for key in os.environ if key.upper().startswith(
        ("DOTNET_", "COMPLUS_", "FSLANGMCP_", "FSAC_", "COREHOST_")
    ))
    report = {
        "server": str(server),
        "os": {"platform": platform.platform(), "machine": platform.machine()},
        "runtimeMode": "environment_settings_present" if overrides else "no_overrides_detected",
        "inheritedSettingNames": overrides,
        "artifact": artifact(server),
        "warm": run_phase("warm", 2, make_warm_fixture,
                          lambda fixture: warm_run(server, fixture, default_warmup=not any(
                              key.upper().startswith("FSLANGMCP_SEMANTIC_WARMUP") for key in overrides))),
        "cold": run_phase("cold", 5, make_cold_fixture, lambda fixture: cold_run(server, fixture)),
    }
    report["status"] = combined_status(report[phase]["status"] for phase in ("artifact", "warm", "cold"))
    print(json.dumps(report, indent=2, allow_nan=False))
    return 0 if report["status"] == "passed" else 1


if __name__ == "__main__":
    raise SystemExit(main())
