"""End-to-end guard for the #192 acceptance criterion.

Drives the built server over raw stdio JSON-RPC (the MCP newline framing) against a
throwaway project whose `global.json` pins an SDK version no machine can have, and
asserts the whole acceptance sentence: the poisoned `set_project` returns the typed
`sdk_not_found` envelope, the server stays alive, and it still answers on the same
connection afterwards.

This is the only check that exercises the real transport. The in-process xUnit tests
(`tests/FsLangMcp.Tests/SdkPreflightTests.fs`) cover the verdict logic and the
pre-flight call sites; they cannot observe what an MCP client actually receives.

Needs a built server assembly. With `FSLANGMCP_SERVER_DLL` unset it looks for
`bin/{Release,Debug}/net10.0/FsLangMcp.dll` and *skips* when neither exists, so
`python -m unittest discover -s scripts/tests` stays runnable before a build. Setting
`FSLANGMCP_SERVER_DLL` is an explicit "run this": a missing file then raises rather
than skipping, so path drift cannot turn the dedicated CI step green while the
acceptance guard silently evaporates.
"""

from __future__ import annotations

import json
import shutil
import sys
import tempfile
import unittest
from pathlib import Path

if __name__ == "__main__" and not __package__:
    # Direct execution puts only scripts/tests on the import path.
    sys.path.insert(0, str(Path(__file__).resolve().parents[2]))

from scripts.dogfood import StdioClient, canonical_path, locate_server_dll


# No machine can have this installed, so the poisoned side of the assertion holds
# regardless of which SDKs the host actually has.
ABSENT_SDK_VERSION = "999.999.999"

GLOBAL_JSON = json.dumps(
    {"sdk": {"version": ABSENT_SDK_VERSION, "rollForward": "disable"}}, indent=2
)

FSPROJ = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Library.fs" />
  </ItemGroup>
</Project>
"""

LIBRARY_FS = "module Poison.Library\n\nlet answer = 42\n"


@unittest.skipUnless(shutil.which("dotnet"), "dotnet is not on PATH")
@unittest.skipUnless(
    locate_server_dll() is not None,
    "no built FsLangMcp.dll found (build first, or set FSLANGMCP_SERVER_DLL)",
)
class SdkPinPreflightEndToEnd(unittest.TestCase):
    def setUp(self) -> None:
        self._root = Path(tempfile.mkdtemp(prefix="fslangmcp_sdk_pin_e2e_"))
        (self._root / "global.json").write_text(GLOBAL_JSON, encoding="utf-8")
        (self._root / "Poison.fsproj").write_text(FSPROJ, encoding="utf-8")
        (self._root / "Library.fs").write_text(LIBRARY_FS, encoding="utf-8")
        self._client = StdioClient(locate_server_dll(), self._root)
        self.addCleanup(shutil.rmtree, self._root, True)
        self.addCleanup(self._client.close)

        self._client.request(
            "initialize",
            {
                "protocolVersion": "2024-11-05",
                "capabilities": {},
                "clientInfo": {"name": "sdk-pin-e2e", "version": "0"},
            },
        )
        self._client.notify("notifications/initialized", {})

    def test_poisoned_set_project_is_typed_and_the_server_keeps_serving(self) -> None:
        project = str(self._root / "Poison.fsproj")

        # Twice, matching the field report in #100: the second call must behave like
        # the first rather than hitting a wedged gate or a poisoned cache.
        for attempt in (1, 2):
            with self.subTest(attempt=attempt):
                payload, is_error = self._client.call_tool("set_project", {"projectPath": project})

                self.assertFalse(is_error, f"expected a typed envelope, not a tool error: {payload}")
                self.assertEqual("infrastructure_error", payload.get("status"))
                self.assertEqual("sdk_not_found", payload.get("errorKind"))
                self.assertEqual(ABSENT_SDK_VERSION, payload.get("requestedSdkVersion"))
                reported_global_json = payload.get("globalJsonPath")
                self.assertIsNotNone(reported_global_json, f"no globalJsonPath in {payload}")
                self.assertEqual(
                    canonical_path(self._root / "global.json"),
                    canonical_path(reported_global_json),
                )
                self.assertIsInstance(payload.get("installedSdks"), list)
                self.assertEqual(2, len(payload.get("remedies", [])))
                self.assertIn(ABSENT_SDK_VERSION, payload.get("message", ""))
                self.assertTrue(self._client.alive, "the server must survive the poisoned call")

        # The acceptance criterion's second half: still serving on the same connection.
        version_payload, is_error = self._client.call_tool("fslangmcp_version", {})
        self.assertFalse(is_error)
        self.assertEqual("ok", version_payload.get("status"))
        self.assertTrue(self._client.alive)

    def test_project_health_reports_the_sdk_pin_as_the_blocking_reason(self) -> None:
        project = str(self._root / "Poison.fsproj")
        payload, is_error = self._client.call_tool("project_health", {"projectPath": project})

        self.assertFalse(is_error)
        reason = payload["toolingReadiness"]["fcs"]["reason"]
        # Substring checks on prose, deliberately NOT routed through canonical_path:
        # the haystack is a sentence containing a path, so canonicalising the needle
        # while the haystack keeps the server's spelling would reintroduce the same
        # mismatch in reverse. A version number and a bare filename are spelling-stable
        # on every host; the exact path is asserted in the test above.
        self.assertIn(ABSENT_SDK_VERSION, reason)
        self.assertIn("global.json", reason)
        self.assertTrue(self._client.alive)


if __name__ == "__main__":
    unittest.main()
