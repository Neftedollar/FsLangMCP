"""Test the release evidence gate without measuring time or launching .NET."""

import json
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch


class BaselineTest(unittest.TestCase):
    def setUp(self):
        # Report the missing CLI as a test failure in the initial red run.
        try:
            from scripts import release_baselines
        except ImportError as error:
            self.fail(f"release baseline harness is unavailable: {error}")
        self.baselines = release_baselines


class TimingGateTest(BaselineTest):
    def summarize(self, times, limit):
        return self.baselines.summarize([
            {"elapsedSeconds": elapsed, "status": "passed"} for elapsed in times
        ], limit)

    def test_exactly_five_samples_required(self):
        for times in ([1] * 4, [1] * 6):
            with self.subTest(times=times):
                self.assertNotEqual("passed", self.summarize(times, 2)["status"])

    def test_all_samples_at_the_limit_pass(self):
        for limit in (2, 5):
            with self.subTest(limit=limit):
                result = self.summarize([limit] * 5, limit)
                self.assertEqual("passed", result["status"])
                self.assertEqual(limit, result["medianSeconds"])
                self.assertEqual(limit, result["maximumSeconds"])

    def test_a_single_over_limit_sample_fails_even_with_passing_median(self):
        result = self.summarize([1, 1, 2, 2, 2.00000001], 2)
        self.assertEqual("failed", result["status"])
        self.assertEqual(2, result["medianSeconds"])
        self.assertEqual(2.00000001, result["maximumSeconds"])
        self.assertEqual([5], result["overLimitSamples"])

    def test_missing_timing_is_unavailable_not_passed_or_an_overrun(self):
        result = self.summarize([1, None, 1, 1, 1], 2)
        self.assertEqual("unavailable", result["status"])
        self.assertEqual([], result["overLimitSamples"])
        self.assertIsNone(result["medianSeconds"])

    def test_received_malformed_envelope_preserves_elapsed_and_overrun(self):
        class EmptyContentClient:
            def request(self, method, arguments):
                return {"result": {"content": []}}

        with patch.object(self.baselines.time, "perf_counter", side_effect=[13.0, 19.0]):
            malformed = self.baselines.observe(EmptyContentClient(), "find", {}, lambda reply: reply, timed=True)
        good = {"status": "passed", "elapsedSeconds": 1}
        result = self.baselines.summarize([good, good, malformed, good, good], 5)
        self.assertEqual([1, 1, 6, 1, 1], [row["elapsedSeconds"] for row in result["samples"]])
        self.assertEqual("failed", malformed["status"])
        self.assertEqual("failed", result["status"])
        self.assertEqual([3], result["overLimitSamples"])
        self.assertEqual(6, result["maximumSeconds"])

    def test_transport_failure_keeps_elapsed_lower_bound_but_not_complete_statistics(self):
        class DisconnectedClient:
            def request(self, method, arguments):
                raise BrokenPipeError("server disconnected")

        good = {"status": "passed", "elapsedSeconds": 1}
        for elapsed, expected_status, expected_overruns in [
            (1, "unavailable", []), (6, "failed", [3]),
        ]:
            with self.subTest(elapsed=elapsed):
                with patch.object(self.baselines.time, "perf_counter", side_effect=[13.0, 13.0 + elapsed]):
                    missing = self.baselines.observe(DisconnectedClient(), "find", {}, lambda reply: reply, timed=True)
                result = self.baselines.summarize([good, good, missing, good, good], 5)
                self.assertEqual("unavailable", missing["status"])
                self.assertEqual(elapsed, missing["elapsedSeconds"])
                self.assertEqual(expected_status, result["status"])
                self.assertEqual(expected_overruns, result["overLimitSamples"])
                self.assertFalse(result["completeTimings"])
                self.assertIsNone(result["medianSeconds"])
                self.assertIsNone(result["maximumSeconds"])


class FixtureEvidenceTest(BaselineTest):
    def setUp(self):
        super().setUp()
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.cold = self.baselines.make_cold_fixture(self.root / "cold")
        self.warm = self.baselines.make_warm_fixture(self.root / "warm")

    def cold_payload(self):
        return {
            "status": "succeeded", "outcome": "matched", "projectsSwept": 1,
            "resultSetComplete": True, "totalSites": 3, "returnedSiteCount": 3,
            "resolution": {"complete": True, "scopeResolved": "project",
                           "kindResolved": "field", "fcsSiteCount": 3},
            "coverage": self.coverage(1),
            "cacheState": self.cache(0, 1),
            "sites": [
                {
                    "file": str(self.root / "cold" / "M6.fs"), "kind": kind,
                    "symbolFullName": "Workload6.Row.Count",
                    "range": {"startLine": line, "startColumn": start,
                              "endLine": line, "endColumn": end},
                }
                for kind, line, start, end in (
                    ("field-set-literal", 3, 22, 27),
                    ("field-read", 4, 19, 26),
                    ("field-set-update", 5, 28, 33),
                )
            ],
        }

    @staticmethod
    def coverage(projects):
        return {
            "complete": True, "projectsRequested": projects, "projectsAnalyzed": projects,
            "projectsFailed": 0, "projectsMissing": 0, "projectsTimedOut": 0,
            "projectsBusy": 0, "projectsNotStarted": 0,
        }

    @staticmethod
    def cache(hits, misses):
        return {
            "projectOptions": {"hits": hits, "misses": misses, "incomplete": 0, "state": "observed"},
            "projectUses": {"hits": hits, "misses": misses, "incomplete": 0, "state": "observed"},
        }

    def test_exact_cold_sites_with_a_cache_miss_in_both_layers_pass(self):
        from scripts.release_baselines import find_evidence

        self.assertEqual([], find_evidence(self.cold_payload(), self.cold)["errors"])
        payload = self.cold_payload()
        payload.update(truncated=False, nextCursor=None, deliveryStatus="complete",
                       sitesTruncatedByBudget=False, paginationRestartRequired=False,
                       retrySameCursor=False, totalEstimateIsLowerBound=False,
                       paginationIncompleteReason=None)
        self.assertEqual([], find_evidence(payload, self.cold)["errors"])

    def test_rejects_wrong_locations_kinds_files_and_duplicate_sites(self):
        from scripts.release_baselines import find_evidence

        for field, wrong in [
            ("range", {"startLine": 3, "startColumn": 23, "endLine": 3, "endColumn": 27}),
            ("range", {"startLine": 2, "startColumn": 22, "endLine": 2, "endColumn": 27}),
            ("range", {"startLine": 3, "startColumn": 22, "endLine": 3, "endColumn": 28}),
            ("kind", "field-read"),
            ("file", str(self.root / "cold" / "M5.fs")),
        ]:
            with self.subTest(field=field, wrong=wrong):
                payload = self.cold_payload()
                payload["sites"][0][field] = wrong
                self.assertTrue(find_evidence(payload, self.cold)["errors"])
        payload = self.cold_payload()
        payload["sites"][2] = payload["sites"][0]
        self.assertTrue(find_evidence(payload, self.cold)["errors"])

    def test_malformed_site_is_failed_evidence_not_a_lost_timing(self):
        payload = self.cold_payload()
        payload["sites"][0] = ["not", "a", "site"]

        class MalformedSiteClient:
            def request(self, method, arguments):
                return {"result": {"content": [{"text": json.dumps(payload)}]}}

        result = self.baselines.observe(
            MalformedSiteClient(), "find", {},
            lambda reply: self.baselines.find_evidence(reply, self.cold), timed=True,
        )
        self.assertEqual("failed", result["status"])
        self.assertIsInstance(result["elapsedSeconds"], float)
        self.assertTrue(result["errors"])

    def test_nonfinite_received_numbers_fail_and_preserve_strict_report(self):
        class Client:
            def request(self, method, arguments):
                return response

        for token, marker in (("NaN", "nan"), ("Infinity", "inf"), ("-Infinity", "-inf"),
                              ("1e999", "inf"), ("-1e999", "-inf")):
            for location in ("site_range", "ignored_metadata", "envelope"):
                with self.subTest(token=token, location=location):
                    payload = self.cold_payload()
                    if location == "site_range":
                        payload["sites"][0]["range"]["startColumn"] = "__TOKEN__"
                    if location == "ignored_metadata":
                        payload["other"] = {"nested": ["__TOKEN__"]}
                    response = {"result": {"content": [{
                        "text": json.dumps(payload).replace('"__TOKEN__"', token),
                    }]}}
                    if location == "envelope":
                        response["extra"] = {"nested": [float(token)]}
                    with patch.object(self.baselines.time, "perf_counter", side_effect=[13.0, 19.0]):
                        sample = self.baselines.observe(
                            Client(), "find", {},
                            lambda reply: self.baselines.find_evidence(reply, self.cold), timed=True,
                        )
                    self.assertEqual("failed", sample["status"])
                    self.assertTrue(sample["errors"])
                    self.assertTrue(sample["timingComplete"])
                    good = {"status": "passed", "elapsedSeconds": 1}
                    summary = self.baselines.summarize([good, good, sample, good, good], 5)
                    emitted = json.loads(json.dumps(summary, allow_nan=False))
                    self.assertEqual([1, 1, 6, 1, 1],
                                     [row["elapsedSeconds"] for row in emitted["samples"]])
                    self.assertEqual([3], emitted["overLimitSamples"])
                    if location == "envelope":
                        self.assertEqual([marker], emitted["samples"][2]["response"]["extra"]["nested"])

    def test_rejects_contradictory_delivery_signals(self):
        from scripts.release_baselines import find_evidence

        for key, value in (
            ("truncated", True), ("nextCursor", "more"), ("deliveryStatus", "partial"),
            ("deliveryStatus", "blocked"), ("sitesTruncatedByBudget", True),
            ("paginationRestartRequired", True), ("retrySameCursor", True),
            ("totalEstimateIsLowerBound", True), ("paginationIncompleteReason", "deadline_incomplete"),
            ("truncated", 0),
        ):
            with self.subTest(key=key, value=value):
                payload = {**self.cold_payload(), key: value}
                report = find_evidence(payload, self.cold)
                self.assertEqual("failed", report["status"])
                self.assertTrue(any(f"find.{key}:" in error for error in report["errors"]))

    def test_rejects_incomplete_sweep_or_incomplete_delivery(self):
        from scripts.release_baselines import find_evidence

        for key, value in (
            ("complete", False), ("projectsAnalyzed", 0), ("projectsBusy", 1),
        ):
            with self.subTest(key=key):
                payload = self.cold_payload()
                payload["coverage"][key] = value
                self.assertTrue(find_evidence(payload, self.cold)["errors"])
        payload = self.cold_payload()
        payload["resultSetComplete"] = False
        self.assertTrue(find_evidence(payload, self.cold)["errors"])

    def test_rejects_hot_cold_sample_or_incomplete_cache_evidence(self):
        from scripts.release_baselines import find_evidence

        for cache in ("projectOptions", "projectUses"):
            with self.subTest(cache=cache):
                payload = self.cold_payload()
                payload["cacheState"][cache].update(hits=1, misses=0)
                self.assertTrue(find_evidence(payload, self.cold)["errors"])
                payload = self.cold_payload()
                payload["cacheState"][cache]["incomplete"] = 1
                self.assertTrue(find_evidence(payload, self.cold)["errors"])

    def test_warm_control_checks_both_cache_layers_and_ten_file_identities(self):
        from scripts.release_baselines import find_evidence

        payload = {
            "status": "succeeded", "outcome": "matched", "projectsSwept": 10,
            "resultSetComplete": True, "totalSites": 10, "returnedSiteCount": 10,
            "resolution": {"complete": True, "scopeResolved": "workspace",
                           "kindResolved": "definition", "fcsSiteCount": 10},
            "coverage": self.coverage(10),
            "cacheState": self.cache(10, 0),
            "sites": [
                {
                    "file": str(self.root / "warm" / f"P{i}" / "Values.fs"),
                    "symbolFullName": f"P{i}.Values.sample",
                    "kind": "definition",
                    "range": {"startLine": 2, "startColumn": 4, "endLine": 2, "endColumn": 10},
                }
                for i in range(1, 11)
            ],
        }
        self.assertEqual([], find_evidence(payload, self.warm)["errors"])
        for cache in ("projectOptions", "projectUses"):
            with self.subTest(cache=cache):
                payload["cacheState"][cache].update(hits=9, misses=1)
                self.assertTrue(find_evidence(payload, self.warm)["errors"])
                payload["cacheState"][cache].update(hits=10, misses=0)
        payload["sites"][0]["file"] = payload["sites"][1]["file"]
        self.assertTrue(find_evidence(payload, self.warm)["errors"])

    def test_warm_selection_rejects_a_different_project_with_the_same_count(self):
        from scripts.release_baselines import selection_evidence

        loaded = [str(self.root / "warm" / f"P{i}" / f"P{i}.fsproj") for i in range(1, 11)]
        reply = {"status": "ok", "result": {
            "projectPath": str(self.root / "warm" / "Warm.slnx"), "loadedProjects": loaded,
            "solutionMode": True, "readiness": {"projectOptions": True},
            "lspRestartRequested": False,
        }}
        self.assertEqual([], selection_evidence(reply, self.warm)["errors"])
        loaded[-1] = loaded[0]
        self.assertTrue(selection_evidence(reply, self.warm)["errors"])

    def test_cold_fixture_has_ten_ordered_compile_items_and_5000_nonblank_lines_each(self):
        from xml.etree import ElementTree

        project = ElementTree.parse(self.cold.selection)
        self.assertEqual("net10.0", project.findtext(".//TargetFramework"))
        items = [entry.attrib["Include"] for entry in project.findall(".//Compile")]
        self.assertEqual([f"M{i}.fs" for i in range(10)], items)
        for i, item in enumerate(items):
            with self.subTest(item=item):
                lines = (self.cold.selection.parent / item).read_text(encoding="utf-8").splitlines()
                self.assertEqual(5000, len(lines))
                self.assertTrue(all(line.strip() for line in lines))
                self.assertEqual(f"module Workload{i}", lines[0])
                self.assertEqual("    let vat = 8", lines[-14])
                self.assertIn("        if qty > 332 then 0", lines[-15:])


if __name__ == "__main__":
    unittest.main()
