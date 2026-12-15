from __future__ import annotations

import unittest
from pathlib import Path

from scripts.tests.test_smoke_contracts import runtime_toolchain


class RenameBufferContractTests(unittest.TestCase):
    path = Path(__file__).resolve().parent / "fixture with space.fs"
    source = 'let plus = 42\r\nlet answer = ("😀", plus)\r\n'
    expected = 'let renamed = 42\r\nlet answer = ("😀", renamed)\r\n'
    spans = [(0, 4, 8), (1, 20, 24)]

    def response(self, *, preview: bool, stale: bool = False) -> dict:
        edits = []
        for line, start, end in self.spans:
            edit = {
                "range": {
                    "start": {"line": line, "character": start},
                    "end": {"line": line, "character": end - int(stale)},
                },
            }
            if preview:
                edit["originalLineText"] = self.source.splitlines()[line]
                rendered = self.expected.splitlines()[line]
                edit["previewLineText"] = (
                    rendered.replace("renamed", "renameds") if stale else rendered
                )
            else:
                edit["newText"] = "renamed"
            edits.append(edit)
        # WorkspaceEdit ordering is not part of the contract.
        edits.reverse()
        if preview:
            return {"status": "ok", "files": [{"file": str(self.path), "edits": edits}]}
        return {"status": "ok", "result": {"changes": {self.path.as_uri(): edits}}}

    def validate(self, response: dict, *, preview: bool) -> None:
        runtime_toolchain.require_buffer_rename(
            response,
            path=self.path,
            source=self.source,
            expected_source=self.expected,
            expected_spans=self.spans,
            new_name="renamed",
            preview=preview,
        )

    def test_stale_ranges_with_correct_new_name_do_not_pass(self) -> None:
        for preview in (False, True):
            with self.subTest(preview=preview):
                with self.assertRaisesRegex(RuntimeError, "range"):
                    self.validate(self.response(preview=preview, stale=True), preview=preview)

    def test_valid_ranges_apply_to_crlf_buffer_using_utf16(self) -> None:
        for preview in (False, True):
            with self.subTest(preview=preview):
                self.validate(self.response(preview=preview), preview=preview)

    def test_preview_must_show_the_exact_modified_buffer_lines(self) -> None:
        response = self.response(preview=True)
        response["files"][0]["edits"][0]["previewLineText"] += "s"
        with self.assertRaisesRegex(RuntimeError, "previewLineText"):
            self.validate(response, preview=True)

    def test_rename_rejects_extra_file(self) -> None:
        response = self.response(preview=False)
        response["result"]["changes"][self.path.with_name("unrelated.fs").as_uri()] = []
        with self.assertRaisesRegex(RuntimeError, "file"):
            self.validate(response, preview=False)
