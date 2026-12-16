#!/usr/bin/env python3
"""Run one MCP tool against a locally built FsLangMcp.dll over stdio."""

from __future__ import annotations

import argparse
import json
import os
import queue
import subprocess
import sys
import threading
import time
from contextlib import contextmanager
from pathlib import Path

REPOSITORY_ROOT = Path(__file__).resolve().parents[1]
REQUEST_TIMEOUT_SECONDS = 120.0


def canonical_path(value: str | Path) -> str:
    r"""Compare paths, not spellings — apply to BOTH sides of any path equality.

    A Windows CI runner sets TEMP to the 8.3 short form, so `tempfile.mkdtemp()`
    handed this test `C:\Users\RUNNER~1\AppData\Local\Temp\...\global.json` while
    the server echoed the same file back expanded, as
    `C:\Users\runneradmin\...\global.json` — one file, two spellings, red job
    (PR #200). Which side does the expanding is not worth encoding here: run both
    through the same funnel and the question stops mattering.

    `realpath` resolves 8.3 short names on Windows (it goes through
    `nt._getfinalpathname`, i.e. `GetFinalPathNameByHandle`, which returns the
    canonical long form) and follows the macOS `/var` -> `/private/var` symlink;
    `normcase` absorbs Windows case and separator differences. Canonicalising only
    one side would just move the bug.
    """
    return os.path.normcase(os.path.realpath(str(value)))


def locate_server_dll() -> Path | None:
    override = os.environ.get("FSLANGMCP_SERVER_DLL")

    if override:
        # Resolve against the caller's cwd: the server is started inside a temp
        # directory, so a relative path would not survive the spawn.
        candidate = Path(override).resolve()

        if not candidate.is_file():
            # Setting the variable is an explicit "run this". Skipping here would let
            # path drift (a TFM bump the workflow env missed) silently turn the
            # dedicated CI step green while the acceptance guard evaporates. The skip
            # below exists only for the pre-build discovery run, which never sets it.
            raise FileNotFoundError(
                f"FSLANGMCP_SERVER_DLL is set to {override!r} (resolved to {candidate}) "
                "but no file is there — build the server or correct the path."
            )

        return candidate

    for configuration in ("Release", "Debug"):
        candidate = REPOSITORY_ROOT / "bin" / configuration / "net10.0" / "FsLangMcp.dll"

        if candidate.is_file():
            return candidate

    return None


class StdioClient:
    """Minimal MCP stdio client: newline-delimited JSON-RPC over the child's pipes."""

    def __init__(self, server_dll: Path, working_directory: Path) -> None:
        self._process = subprocess.Popen(
            ["dotnet", str(server_dll)],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            cwd=str(working_directory),
            text=True,
            encoding="utf-8",
            bufsize=1,
        )
        self._responses: "queue.Queue[str | None]" = queue.Queue()
        self._next_id = 0
        threading.Thread(target=self._pump_stdout, daemon=True).start()

    def _pump_stdout(self) -> None:
        assert self._process.stdout is not None

        for line in self._process.stdout:
            self._responses.put(line.rstrip("\n"))

        self._responses.put(None)

    def _write(self, payload: dict) -> None:
        assert self._process.stdin is not None
        self._process.stdin.write(json.dumps(payload, allow_nan=False) + "\n")
        self._process.stdin.flush()

    def notify(self, method: str, params: dict) -> None:
        self._write({"jsonrpc": "2.0", "method": method, "params": params})

    def request(self, method: str, params: dict) -> dict:
        self._next_id += 1
        request_id = self._next_id
        self._write({"jsonrpc": "2.0", "id": request_id, "method": method, "params": params})
        deadline = time.monotonic() + REQUEST_TIMEOUT_SECONDS

        while True:
            remaining = deadline - time.monotonic()

            if remaining <= 0:
                raise AssertionError(f"timed out waiting for a response to {method}")

            line = self._responses.get(timeout=remaining)

            if line is None:
                raise AssertionError(
                    f"the server closed stdout before answering {method} "
                    f"(exit code {self._process.poll()})"
                )

            try:
                message = json.loads(line)
            except json.JSONDecodeError as error:
                # Anything non-JSON on stdout is transport corruption — the exact
                # failure mode #192 was first suspected of. Surface it, never skip it.
                raise AssertionError(
                    f"non-JSON line on the server's stdout while awaiting {method}: {line!r}"
                ) from error

            if message.get("id") == request_id:
                return message

    def call_tool(self, name: str, arguments: dict) -> tuple[dict, bool]:
        """Returns (parsed tool payload, isError)."""
        message = self.request("tools/call", {"name": name, "arguments": arguments})
        result = message.get("result")

        if result is None:
            raise AssertionError(f"{name} returned no result: {message}")

        text = result["content"][0]["text"]

        try:
            payload = json.loads(text)
        except json.JSONDecodeError:
            # An `isError` result carries a non-JSON prefix; keep it visible.
            payload = {"raw": text}

        return payload, bool(result.get("isError", False))

    @property
    def alive(self) -> bool:
        return self._process.poll() is None

    def close(self) -> int | None:
        if self._process.stdin is not None:
            try:
                self._process.stdin.close()
            except OSError:
                pass

        try:
            exit_code = self._process.wait(timeout=30)
        except subprocess.TimeoutExpired:
            self._process.kill()
            self._process.wait()
            exit_code = None

        if self._process.stdout is not None:
            try:
                self._process.stdout.close()
            except OSError:
                pass

        return exit_code


@contextmanager
def connection(server: Path, directory: Path, *, client_name: str = "dogfood"):
    client = StdioClient(server, directory)
    try:
        response = client.request("initialize", {
            "protocolVersion": "2024-11-05", "capabilities": {},
            "clientInfo": {"name": client_name, "version": "1"},
        })
        version = response["result"]["serverInfo"]["version"]
        if not isinstance(version, str) or not version:
            raise ValueError("server version unavailable in initialize response")
        client.notify("notifications/initialized", {})
        yield client, version
    finally:
        exit_code = client.close()
    # Only check after a normal return: a failed handshake or RPC takes precedence.
    if exit_code is None:
        raise ChildProcessError("server killed after shutdown timeout")
    if exit_code != 0:
        raise ChildProcessError(f"server exited with code {exit_code}")


def invoke(client, tool: str, arguments: dict, project: Path | None):
    if project is not None and tool != "set_project":
        selection, failed = client.call_tool("set_project", {"projectPath": str(project)})
        if failed or not isinstance(selection, dict) or selection.get("status") != "ok":
            return selection, True

    payload, failed = client.call_tool(tool, arguments)
    status = payload.get("status") if isinstance(payload, dict) else None
    if tool == "set_project":
        failed = failed or status != "ok"
    elif isinstance(status, str):
        failed = failed or status.startswith("invalid_") or status in {
            "infrastructure_error", "not_ready", "context_mismatch", "error", "failed",
        }
    return payload, failed


def parse_args(argv):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("tool", help="MCP tool name, e.g. find, check, or fslangmcp_version")
    parser.add_argument("arguments", nargs="?", default="{}", help="one JSON object (default: {})")
    parser.add_argument("--project", type=Path, help="select this .fsproj, solution or directory first")
    parser.add_argument("--server", type=Path, help="path to FsLangMcp.dll (default: FSLANGMCP_SERVER_DLL or Release/Debug)")
    options = parser.parse_intermixed_args(argv)
    try:
        options.arguments = json.loads(options.arguments)
        # Python accepts NaN/Infinity, including overflow such as 1e999.
        # Reject these before spawning a server that cannot parse the request.
        json.dumps(options.arguments, allow_nan=False)
    except (ValueError, RecursionError):
        parser.error("arguments must be valid JSON")
    if not isinstance(options.arguments, dict):
        parser.error("arguments must be a JSON object")
    if options.project is not None:
        options.project = options.project.resolve()
        if not options.project.exists():
            parser.error("--project does not exist")
        if "projectPath" in options.arguments:
            parser.error("use --project or projectPath, not both")
        if options.tool == "set_project":
            options.arguments["projectPath"] = str(options.project)
    return options


def main(argv=None) -> int:
    options = parse_args(argv)
    try:
        server = options.server.resolve() if options.server else locate_server_dll()
        if server is None or not server.is_file():
            print("Build FsLangMcp.fsproj or pass --server /path/to/FsLangMcp.dll", file=sys.stderr)
            return 2
        project = options.project
        directory = Path.cwd() if project is None else (project if project.is_dir() else project.parent)
        with connection(server, directory) as (client, _):
            result, failed = invoke(client, options.tool, options.arguments, project)
            # Keep a valid tool response available even if shutdown then fails.
            print(json.dumps(result, allow_nan=False))
        return int(failed)
    except queue.Empty:
        print("Timed out waiting for the MCP server", file=sys.stderr)
    except (OSError, subprocess.SubprocessError) as exc:
        print(f"Cannot start or communicate with the MCP server: {exc}", file=sys.stderr)
    except (AssertionError, KeyError, TypeError, ValueError, AttributeError, IndexError):
        print("Invalid or missing MCP response; check the server and tool name", file=sys.stderr)
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
