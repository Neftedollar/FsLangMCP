"""Local CLI and stdio lifecycle checks, including pre-build discovery."""

import contextlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import Mock, call, patch

from scripts import dogfood


class DogfoodTests(unittest.TestCase):
    def test_one_session_selects_project_before_one_call(self):
        client = Mock()
        client.close.return_value = 0
        client.request.return_value = {"result": {"serverInfo": {"version": "1"}}}
        client.call_tool.side_effect = [
            ({"status": "ok"}, False),
            ({"status": "partial", "nextCursor": "cursor"}, False),
        ]
        with patch.object(dogfood, "StdioClient", return_value=client):
            with dogfood.connection(Path("a.dll"), Path.cwd()) as (session, version):
                payload, failed = dogfood.invoke(session, "find", {"query": "Row"}, Path("A.fsproj"))
        self.assertFalse(failed)
        self.assertEqual("cursor", payload["nextCursor"])
        self.assertEqual("1", version)
        self.assertEqual(["request", "notify", "call_tool", "call_tool", "close"],
                         [item[0] for item in client.method_calls])
        self.assertEqual("initialize", client.request.call_args.args[0])
        client.notify.assert_called_once_with("notifications/initialized", {})
        self.assertEqual([call("set_project", {"projectPath": "A.fsproj"}), call("find", {"query": "Row"})],
                         client.call_tool.call_args_list)

    def test_failed_selection_does_not_run_the_query(self):
        client = Mock()
        error = {"status": "infrastructure_error", "errorKind": "sdk_not_found"}
        client.call_tool.return_value = error, False
        self.assertEqual((error, True), dogfood.invoke(client, "check", {}, Path("A.fsproj")))
        client.call_tool.assert_called_once_with("set_project", {"projectPath": "A.fsproj"})

    def test_set_project_itself_is_not_preceded_by_a_second_selection(self):
        args = dogfood.parse_args(["set_project", "--project", ".", "{}"])
        client = Mock()
        client.call_tool.return_value = {"status": "ok"}, False
        dogfood.invoke(client, args.tool, args.arguments, args.project)
        client.call_tool.assert_called_once_with("set_project", {"projectPath": str(Path.cwd().resolve())})

    def test_refused_requests_fail(self):
        client = Mock()
        for name, status in (("set_project", "restart_required"), ("fcs_symbol_at_word", "invalid_line"),
                             ("fcs_rename_preview", "context_mismatch")):
            client.call_tool.return_value = {"status": status}, False
            self.assertEqual(({"status": status}, True), dogfood.invoke(client, name, {}, None))

    def test_diagnostics_are_not_transport_failures(self):
        client = Mock()
        for verdict in ("errors", "unknown"):
            reply = {"verdict": verdict}
            client.call_tool.return_value = reply, False
            self.assertEqual((reply, False), dogfood.invoke(client, "check", {}, None))

    def test_failed_or_forced_shutdown_preserves_payload_but_exits_nonzero(self):
        for code in (17, None):
            client = Mock()
            client.request.return_value = {"result": {"serverInfo": {"version": "1"}}}
            client.call_tool.return_value = {"status": "ok"}, False
            client.close.return_value = code
            with self.subTest(code=code), patch.object(dogfood, "StdioClient", return_value=client), \
                    contextlib.redirect_stdout(io.StringIO()) as out, contextlib.redirect_stderr(io.StringIO()) as err:
                self.assertEqual(1, dogfood.main(["find", "--server", __file__]))
                self.assertEqual({"status": "ok"}, json.loads(out.getvalue()))
                self.assertIn("17" if code else "timeout", err.getvalue())
                client.close.assert_called_once()

    def test_sdk_pin_test_is_still_directly_runnable(self):
        script = Path(__file__).with_name("test_sdk_pin_preflight_e2e.py").resolve()
        with tempfile.TemporaryDirectory() as root:
            result = subprocess.run([sys.executable, "-I", "-B", str(script), "--help"],
                                    cwd=root, capture_output=True, text=True, timeout=30)
        self.assertEqual(0, result.returncode, result.stderr)

    def test_invalid_input_never_starts_server(self):
        with patch.object(dogfood, "StdioClient") as factory, contextlib.redirect_stderr(io.StringIO()):
            for args in (
                ["check", "[]"], ["check", "{"], ["check", '{"projectPath":"a"}', "--project", "."],
                ["check", '{"a":[NaN]}'], ["check", '{"a":Infinity}'], ["check", '{"a":1e999}'],
            ):
                with self.subTest(args=args), self.assertRaises(SystemExit) as error:
                    dogfood.main(args)
                self.assertEqual(2, error.exception.code)
            self.assertEqual(2, dogfood.main(["find", "--server", "nonexistent-server.dll"]))
            factory.assert_not_called()

    def test_structured_failure_and_raw_mcp_errors_exit_nonzero(self):
        client = Mock()
        client.close.return_value = 0
        client.request.return_value = {"result": {"serverInfo": {"version": "1"}}}
        for payload, is_error in (({"status": "invalid_args"}, False), ({"raw": "bad input"}, True)):
            client.call_tool.return_value = payload, is_error
            with patch.object(dogfood, "StdioClient", return_value=client), contextlib.redirect_stdout(io.StringIO()) as stdout:
                self.assertEqual(1, dogfood.main(["check", "--server", __file__]))
            self.assertEqual(payload, json.loads(stdout.getvalue()))

    def test_failed_handshake_closes_child(self):
        client = Mock()
        client.close.return_value = 17
        client.request.return_value = {"error": {"message": "unsupported"}}
        with patch.object(dogfood, "StdioClient", return_value=client), self.assertRaises(KeyError):
            with dogfood.connection(Path("a.dll"), Path.cwd()):
                self.fail("an invalid handshake must not start a session")
        client.close.assert_called_once()

    @unittest.skipUnless(shutil.which("dotnet") and dogfood.locate_server_dll(), "build the server first")
    def test_cli_from_outside_repository(self):
        server = dogfood.locate_server_dll()
        with tempfile.TemporaryDirectory() as root:
            result = subprocess.run(
                [sys.executable, str(Path(dogfood.__file__).resolve()), "fslangmcp_version"],
                env={**os.environ, "FSLANGMCP_SERVER_DLL": str(server)},
                cwd=root, capture_output=True, text=True, timeout=60,
            )
        self.assertEqual(0, result.returncode, result.stderr)
        data = json.loads(result.stdout)
        self.assertEqual("ok", data["status"])
        self.assertTrue(data["fslangmcpVersion"])
