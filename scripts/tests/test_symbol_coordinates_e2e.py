"""Test FCS symbol and call-site coordinates over real MCP stdio.

Pre-build discovery skips without a server; CI explicitly sets FSLANGMCP_SERVER_DLL
in its post-build step so a missing binary fails instead of silently skipping.
"""

import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path
from xml.sax.saxutils import quoteattr

from scripts.tests.test_sdk_pin_preflight_e2e import (
    FSPROJ,
    StdioClient,
    canonical_path,
    locate_server_dll,
)

SOURCE = "module Coordinates\nlet target = 10\nlet repeated = target + target\n"
INT32 = "Microsoft.FSharp.Core.int"
INT64 = "Microsoft.FSharp.Core.int64"
STRING = "Microsoft.FSharp.Core.string"
OBJECT = "Microsoft.FSharp.Core.obj"


@unittest.skipUnless(shutil.which("dotnet"), "dotnet is not on PATH")
@unittest.skipUnless(locate_server_dll() is not None, "build the MCP server first")
class SymbolCoordinatesEndToEnd(unittest.TestCase):
    def setUp(self):
        self.root = Path(tempfile.mkdtemp(prefix="fslangmcp_coordinates_"))
        self.addCleanup(shutil.rmtree, self.root, True)
        self.project = self.root / "Coordinates.fsproj"
        self.source = self.root / "Library.fs"
        self.project.write_text(FSPROJ, encoding="utf-8")
        self.source.write_text(SOURCE, encoding="utf-8")
        self.restore(self.project)
        self.client = StdioClient(locate_server_dll(), self.root)
        self.addCleanup(self.client.close)
        self.client.request("initialize", {
            "protocolVersion": "2024-11-05", "capabilities": {},
            "clientInfo": {"name": "symbol-coordinates-e2e", "version": "1"},
        })
        self.client.notify("notifications/initialized", {})

    def restore(self, project):
        restored = subprocess.run(
            ["dotnet", "restore", str(project), "--ignore-failed-sources", "-p:NuGetAudit=false"],
            capture_output=True, text=True, timeout=120,
        )
        self.assertEqual(0, restored.returncode, restored.stdout + restored.stderr)

    def lookup(self, line, word, **extra):
        payload, is_error = self.client.call_tool("fcs_symbol_at_word", {
            "path": str(self.source), "projectPath": str(self.project),
            "line": line, "word": word, **extra,
        })
        self.assertFalse(is_error, payload)
        return payload

    def signature_help(self, line, character, **extra):
        payload, is_error = self.client.call_tool("fcs_signature_help", {
            "path": str(self.source), "line": line, "character": character, **extra,
        })
        self.assertFalse(is_error, payload)
        return payload

    def assert_overloads(self, result, name, expected_parameter_types):
        self.assertEqual("ok", result["status"], result)
        self.assertEqual(canonical_path(self.source), canonical_path(result["file"]))
        self.assertEqual("ionide-proj-info", result["optionsSource"])
        signatures = {row["signature"] for row in result["overloads"]}
        self.assertTrue(all(signature.startswith(f"{name}(") for signature in signatures), signatures)
        self.assertGreater(len(signatures), 1)
        parameter_types = {
            tuple(parameter["type"] for parameter in row["parameters"])
            for row in result["overloads"]
        }
        self.assertLessEqual(expected_parameter_types, parameter_types)

    def test_registered_description_states_each_coordinate_system(self):
        tools = self.client.request("tools/list", {})["result"]["tools"]
        tool = next(tool for tool in tools if tool["name"] == "fcs_symbol_at_word")
        description = tool["description"]
        for statement in (
            "line and occurrence are 0-based",
            "candidate line/columns are 0-based",
            "definitionRange lines are 1-based, columns 0-based",
            "omitted/negative occurrence requires a unique candidate",
        ):
            self.assertIn(statement, description)
        self.assertEqual("integer", tool["inputSchema"]["properties"]["line"]["type"])
        self.assertIn("line", tool["inputSchema"]["required"])

    def test_wire_lookup_preserves_zero_based_selection_and_fcs_definition_ranges(self):
        # Input zero really selects the first physical source line, not its neighbour.
        first = self.lookup(0, "Coordinates")
        self.assertEqual("ok", first["status"])
        self.assertEqual(0, first["candidate"]["line"])
        self.assertEqual(1, first["definitionRange"]["startLine"])

        line = SOURCE.splitlines()[2]
        starts = [line.index("target"), line.rindex("target")]
        for occurrence, start in enumerate(starts):
            with self.subTest(occurrence=occurrence):
                result = self.lookup(2, "target", occurrence=occurrence)
                self.assertEqual("ok", result["status"])
                self.assertEqual("Coordinates.target", result["fullName"])
                self.assertEqual(line, result["lineText"])
                self.assertEqual(2, result["line"])
                self.assertEqual({"occurrence": occurrence, "line": 2,
                                  "startColumn": start, "endColumn": start + len("target"),
                                  "text": "target"}, result["candidate"])
                definition = result["definitionRange"]
                self.assertEqual(canonical_path(self.source), canonical_path(definition.pop("file")))
                self.assertEqual({"startLine": 2, "startColumn": 4,
                                  "endLine": 2, "endColumn": 10}, definition)

        for options in ({}, {"occurrence": -1}, {"occurrence": -7}):
            with self.subTest(options=options):
                ambiguous = self.lookup(2, "target", **options)
                self.assertEqual("ambiguous_word", ambiguous["status"])
                self.assertEqual([0, 1], [c["occurrence"] for c in ambiguous["candidates"]])
                self.assertEqual(starts, [c["startColumn"] for c in ambiguous["candidates"]])
                # The same default/negative value is valid for one candidate.
                unique = self.lookup(1, "target", **options)
                self.assertEqual("ok", unique["status"])
                self.assertEqual(0, unique["candidate"]["occurrence"])

        unique_invalid = self.lookup(1, "target", occurrence=1)
        self.assertEqual("invalid_occurrence", unique_invalid["status"])
        self.assertEqual(1, unique_invalid["candidateCount"])

        invalid = self.lookup(2, "target", occurrence=2)
        self.assertEqual("invalid_occurrence", invalid["status"])
        self.assertEqual(2, invalid["candidateCount"])
        self.assertEqual("invalid_line", self.lookup(-1, "target")["status"])
        self.assertEqual("no_candidate", self.lookup(0, "target")["status"])

    def test_wire_lookup_omits_unavailable_metadata_definition_but_preserves_identity(self):
        line = "let a = List.map id [1; 2]"
        self.source.write_text(f"module Coordinates\n{line}\n", encoding="utf-8")

        result = self.lookup(1, "map")

        self.assertEqual("ok", result["status"], result)
        self.assertEqual("Microsoft.FSharp.Collections.List.map", result["fullName"])
        self.assertEqual(line, result["lineText"])
        self.assertEqual(1, result["candidate"]["line"])
        self.assertEqual(line.index("map id"), result["candidate"]["startColumn"])
        self.assertIsNone(result["definitionRange"], result)

    def test_wire_lookup_preserves_local_definition_in_unsaved_buffers(self):
        new_path = self.root / "NewBuffer.fs"
        self.project.write_text(FSPROJ.replace(
            '<Compile Include="Library.fs" />',
            '<Compile Include="Library.fs" />\n    <Compile Include="NewBuffer.fs" />',
        ), encoding="utf-8")
        for path, module in ((self.source, "Coordinates"), (new_path, "NewBuffer")):
            with self.subTest(path=path):
                text = f"\n\nmodule {module}\nlet bufferOnly = 10\nlet useLocal = bufferOnly\n"
                result = self.lookup(4, "bufferOnly", path=str(path), text=text)

                self.assertEqual("ok", result["status"], result)
                self.assertEqual(f"{module}.bufferOnly", result["fullName"])
                self.assertEqual(4, result["candidate"]["line"])
                definition = result["definitionRange"]
                self.assertIsNotNone(definition, result)
                self.assertEqual(canonical_path(path), canonical_path(definition.pop("file")))
                self.assertEqual({"startLine": 4, "startColumn": 4,
                                  "endLine": 4, "endColumn": 14}, definition)
        self.assertFalse(new_path.exists())

    def test_wire_lookup_preserves_definition_in_linked_file(self):
        with tempfile.TemporaryDirectory(prefix="fslangmcp_linked_definition_") as scratch:
            linked = Path(scratch) / "Shared.fs"
            linked.write_text("module Shared\nlet linkedValue = 10\n", encoding="utf-8")
            self.project.write_text(FSPROJ.replace(
                '<Compile Include="Library.fs" />',
                f'<Compile Include={quoteattr(str(linked))} Link="Shared.fs" />'
                '<Compile Include="Library.fs" />',
            ), encoding="utf-8")
            self.source.write_text("module Coordinates\nlet useLinked = Shared.linkedValue\n",
                                   encoding="utf-8")
            self.restore(self.project)

            result = self.lookup(1, "linkedValue")

            self.assertEqual("ok", result["status"], result)
            self.assertEqual("Shared.linkedValue", result["fullName"])
            definition = result["definitionRange"]
            self.assertIsNotNone(definition, result)
            self.assertEqual(canonical_path(linked), canonical_path(definition.pop("file")))
            self.assertEqual({"startLine": 2, "startColumn": 4,
                              "endLine": 2, "endColumn": 15}, definition)

    def test_signature_help_resolves_overloads_with_explicit_and_selected_project(self):
        lines = ["module Coordinates", 'let concat = System.String.Concat("A","B")',
                 "let abs = System.Math.Abs(-2)"]
        self.source.write_text("\n".join(lines) + "\n", encoding="utf-8")
        cases = [
            (1, "Concat", {(STRING, STRING), (OBJECT, OBJECT)}),
            (2, "Abs", {(INT32,), (INT64,)}),
        ]
        for project_args in ({"projectPath": str(self.project)}, {}):
            if not project_args:
                selected, is_error = self.client.call_tool("set_project", {"projectPath": str(self.project)})
                self.assertFalse(is_error, selected)
                self.assertEqual("ok", selected["status"], selected)
            for line, name, parameter_types in cases:
                opening_paren = lines[line].index("(")
                for character in (opening_paren, opening_paren + 1):
                    with self.subTest(explicit=bool(project_args), name=name, character=character):
                        result = self.signature_help(line, character, **project_args)
                        self.assert_overloads(result, name, parameter_types)
                        self.assertEqual((line, character), (result["line"], result["character"]))

    def test_signature_help_follows_inner_multiline_call_after_unsaved_edits(self):
        source = ("module Coordinates\r\n"
                  "let value =\r\n"
                  "    System.Math.Max(\r\n"
                  "        System.Math.Abs(\r\n"
                  "            -2),\r\n"
                  "        3)\r\n")
        argument = source.splitlines()[4].index("-2")
        opening_paren = source.splitlines()[3].index("(")
        for name, text, parameter_types in (
            ("Abs", source, {(INT32,), (INT64,)}),
            ("Min", source.replace("Math.Abs(", "Math.Min(").replace("-2)", "-2, -3)"),
             {(INT32, INT32), (INT64, INT64)}),
        ):
            for line, character in ((3, opening_paren), (3, opening_paren + 1), (4, argument)):
                with self.subTest(name=name, line=line, character=character):
                    self.assert_overloads(
                        self.signature_help(line, character, text=text, projectPath=str(self.project)),
                        name,
                        parameter_types,
                    )

    def test_signature_help_distinguishes_no_call_from_invalid_coordinates(self):
        project = {"projectPath": str(self.project)}
        negative = self.signature_help(1, SOURCE.splitlines()[1].index("10"), **project)
        self.assertEqual("no_overloads", negative["status"], negative)

        for line, character in ((-1, 0), (0, -1), (4, 0), (0, 500)):
            with self.subTest(line=line, character=character):
                result = self.signature_help(line, character, **project)
                self.assertEqual("invalid_args", result["status"], result)

    def test_signature_help_uses_selected_project_for_linked_source(self):
        # No ancestor project covers the source. Only the selected project's compiler
        # define activates the integer overload; the explicit project has no define.
        scratch = tempfile.TemporaryDirectory(prefix="fslangmcp_linked_signature_")
        self.addCleanup(scratch.cleanup)
        self.source = Path(scratch.name) / "Library.fs"
        call = "let value = Api.Pick(Unchecked.defaultof<_>)"
        self.source.write_text("\n".join([
            "module Coordinates", "type Api =", "#if SIGNATURE_CONTEXT",
            "    static member Pick(value: int) = value", "#else",
            "    static member Pick(value: string) = value", "#endif", call, "",
        ]), encoding="utf-8")
        project_text = FSPROJ.replace('Include="Library.fs"',
                                      f'Include={quoteattr(str(self.source))} Link="Library.fs"')
        self.project.write_text(project_text.replace(
            "</TargetFramework>",
            "</TargetFramework><DefineConstants>SIGNATURE_CONTEXT</DefineConstants>",
        ), encoding="utf-8")
        explicit = self.root / "explicit" / "Explicit.fsproj"
        explicit.parent.mkdir()
        explicit.write_text(project_text, encoding="utf-8")
        self.restore(self.project)
        self.restore(explicit)

        selected, is_error = self.client.call_tool("set_project", {"projectPath": str(self.project)})
        self.assertFalse(is_error, selected)
        self.assertEqual("ok", selected["status"], selected)

        for project_args, parameter_type in (({}, INT32), ({"projectPath": str(explicit)}, STRING)):
            with self.subTest(project_args=project_args):
                result = self.signature_help(7, call.index("("), **project_args)
                self.assertEqual("ok", result["status"], result)
                self.assertEqual("ionide-proj-info", result["optionsSource"], result)
                overload, = result["overloads"]
                self.assertTrue(overload["signature"].startswith("Pick("), overload)
                parameter, = overload["parameters"]
                self.assertEqual(parameter_type, parameter["type"])

        script_call = "let value = System.Math.Abs(-2)"
        script = self.source.with_suffix(".fsx")
        script.write_text(script_call + "\n", encoding="utf-8")
        result = self.signature_help(0, script_call.index("("), path=str(script))
        self.assertEqual("ok", result["status"], result)
        self.assertEqual("scriptInference", result["optionsSource"], result)


if __name__ == "__main__":
    unittest.main()
