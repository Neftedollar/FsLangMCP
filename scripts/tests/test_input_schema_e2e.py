"""Guard the published 0.21.0 input shapes and new argument help over MCP stdio."""

import copy
import json
import re
import shutil
import tempfile
import unittest
from pathlib import Path

from scripts.tests.test_sdk_pin_preflight_e2e import StdioClient, locate_server_dll


# Captured from the released 0.21.0 .nupkg with initialize -> tools/list.
BASELINE = Path(__file__).with_name("input-schema-0.21.0.json")
ZERO_BASED = re.compile(r"\b(?:0|zero)[- ]based\b", re.IGNORECASE)


def without_property_descriptions(schemas):
    shapes = copy.deepcopy(schemas)
    for schema in shapes.values():
        for field in schema["properties"].values():
            field.pop("description", None)
    return shapes


@unittest.skipUnless(shutil.which("dotnet"), "dotnet is not on PATH")
@unittest.skipUnless(locate_server_dll() is not None, "build the MCP server first")
class InputSchemaEndToEnd(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        # Start outside the repository and outside the assembly's directory.
        directory = tempfile.TemporaryDirectory(prefix="fslangmcp_input_schema_")
        cls.addClassCleanup(directory.cleanup)
        client = cls.client = StdioClient(locate_server_dll(), Path(directory.name))
        cls.addClassCleanup(client.close)
        initialized = client.request("initialize", {
            "protocolVersion": "2024-11-05", "capabilities": {},
            "clientInfo": {"name": "input-schema-e2e", "version": "1"},
        })
        if "result" not in initialized:
            raise AssertionError(f"initialize failed: {initialized}")
        client.notify("notifications/initialized", {})
        listed = client.request("tools/list", {})["result"]
        if listed.get("nextCursor"):
            raise AssertionError("tools/list unexpectedly paginated")
        cls.tools = listed["tools"]
        cls.schemas = {tool["name"]: tool["inputSchema"] for tool in cls.tools}
        cls.baseline = json.loads(BASELINE.read_text(encoding="utf-8"))

    def test_tools_keep_the_released_names_and_input_shapes(self):
        self.assertEqual(len(self.tools), len(self.schemas), "duplicate tool names")
        self.assertEqual(self.baseline, without_property_descriptions(self.schemas))

    def test_every_tool_rejects_a_released_schema_binding_error(self):
        for tool, schema in self.baseline.items():
            with self.subTest(tool=tool):
                # Leave required fields out, or give an optional field a JSON object
                # where the released schema accepts only a scalar or an array.
                arguments = {} if schema.get("required") else {next(iter(schema["properties"])): {}}
                response = self.client.request("tools/call", {"name": tool, "arguments": arguments})
                result = response["result"]
                self.assertIs(result.get("isError"), True)
                self.assertTrue(result["content"][0]["text"].startswith("Invalid tool arguments"), result)

    def description(self, tool, field):
        return self.schemas[tool]["properties"][field].get("description", "")

    def test_every_direct_property_has_nonblank_normalized_help(self):
        missing = []
        for tool, schema in self.schemas.items():
            for field in schema["properties"]:
                description = self.description(tool, field)
                if not isinstance(description, str) or not description.strip():
                    missing.append(f"{tool}.{field}")
                else:
                    self.assertEqual(" ".join(description.split()), description, f"{tool}.{field}")
        if missing:
            self.fail(f"missing argument help ({len(missing)}): {', '.join(sorted(missing)[:8])}")

    def test_positions_are_documented_as_zero_based(self):
        for tool, schema in self.schemas.items():
            for field in ("line", "character", "occurrence"):
                if field in schema["properties"]:
                    with self.subTest(tool=tool, field=field):
                        self.assertRegex(self.description(tool, field), ZERO_BASED)

    def test_timeouts_are_in_milliseconds_and_keep_the_tool_specific_default(self):
        for tool, default in {"find": 120000, "fcs_tests_for_symbol": 120000,
                              "check": 60000, "fcs_project_outline": 60000}.items():
            with self.subTest(tool=tool):
                description = self.description(tool, "timeoutMs")
                self.assertRegex(description, r"\b(?:ms|milliseconds)\b")
                self.assertRegex(description, rf"\b{default}\b")

    def test_find_help_explains_the_exclusive_inventory_shapes_and_limits(self):
        query = self.description("find", "query")
        self.assertIn("queries", query)
        self.assertIn("never both", query)
        queries = self.description("find", "queries")
        self.assertIn("1..50", queries)
        self.assertIn("distinct non-blank", queries)
        self.assertIn("countsOnly=true", queries)
        max_results = self.description("find", "maxResults")
        self.assertIn("1..1000", max_results)
        self.assertIn("default 80", max_results)
        self.assertIn("no pagination", max_results)

    def test_same_named_occurrence_has_record_specific_meaning(self):
        # Both are 0-based, but their omitted/negative defaults are different.
        self.assertIn("first match", self.description("find", "occurrence"))
        word_lookup = self.description("fcs_symbol_at_word", "occurrence")
        self.assertIn("exactly one candidate", word_lookup)
        self.assertNotIn("first match", word_lookup)

    def test_find_kind_help_distinguishes_symbol_lookup_from_definitions_only(self):
        description = self.description("find", "kind").lower()
        self.assertRegex(description, r"\bsymbol\b[^.;]*\bdefinitions and references\b")

    def test_find_position_help_describes_required_and_optional_selectors(self):
        self.assertRegex(self.description("find", "query"), r"kind=position requires query")
        self.assertIn("required for kind=position", self.description("find", "path").lower())
        self.assertIn("required for kind=position", self.description("find", "line").lower())
        self.assertIn("even when character is supplied", self.description("find", "word"))
        occurrence = self.description("find", "occurrence")
        for statement in ("Omit or pass -1 for the first match", "below -1 are rejected", "selects the last match"):
            self.assertIn(statement, occurrence)
        self.assertIn("falls back to the first match", self.description("find", "character"))

    def test_analyzer_severity_help_describes_aliases_and_sarif_levels(self):
        description = self.description("fcs_analyzer_diagnostics", "severity")
        for statement in ("warn is an alias for warning", "information is an alias for info",
                          "SARIF note and none normalize to info", "hint"):
            self.assertIn(statement, description)

    def test_make_internal_visible_tool_help_does_not_offer_column_selection(self):
        tool = next(tool for tool in self.tools if tool["name"] == "fcs_make_internal_visible")
        description = tool["description"].lower()
        self.assertIn("by line", description)
        self.assertRegex(description, r"\bcharacter\b[^.;]*\bignored\b")

    def test_suggest_open_help_requires_project_context_and_identifies_ignored_fields(self):
        tool = "fcs_suggest_open"
        with self.subTest(field="projectPath"):
            project = self.description(tool, "projectPath")
            self.assertIn("required", project)
            self.assertIn("set_project", project)
        for field in ("path", "text", "projectOptions"):
            with self.subTest(field=field):
                self.assertIn("ignored", self.description(tool, field).lower())

    def test_tests_for_symbol_help_marks_unsaved_source_ignored(self):
        self.assertIn("ignored", self.description("fcs_tests_for_symbol", "text").lower())

    def test_make_internal_visible_help_marks_the_required_column_ignored(self):
        description = self.description("fcs_make_internal_visible", "character").lower()
        self.assertIn("required", description)
        self.assertIn("ignored", description)
