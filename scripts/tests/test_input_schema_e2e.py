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
        client = StdioClient(locate_server_dll(), Path(directory.name))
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

    def test_tools_keep_the_released_names_and_input_shapes(self):
        self.assertEqual(len(self.tools), len(self.schemas), "duplicate tool names")
        baseline = json.loads(BASELINE.read_text(encoding="utf-8"))
        self.assertEqual(baseline, without_property_descriptions(self.schemas))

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
