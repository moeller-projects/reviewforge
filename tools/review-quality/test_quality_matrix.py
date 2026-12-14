"""Offline matrix contracts; synthetic references are not model-quality evidence."""

import copy
import io
import json
import unittest
from contextlib import redirect_stdout
from unittest.mock import patch

import quality_matrix as matrix
import quality_score as scorer


def fixture(pairs=6):
    case, good, bad = copy.deepcopy(scorer.instrument_references())
    runs = []
    for repetition in range(1, pairs + 1):
        for arm, reference in (("current", bad), ("candidate", good)):
            run = copy.deepcopy(reference)
            run.update(arm=arm, repetition=repetition)
            run["metrics"] = {"inputTokens": 100, "outputTokens": 20,
                              "costUsd": 2 if arm == "current" else 1,
                              "durationMs": 20 if arm == "current" else 10}
            runs.append(run)
    return [case], runs


class MatrixTests(unittest.TestCase):
    def test_good_bad_and_no_automatic_merge_decision(self):
        cases, runs = fixture()
        report = matrix.analyze(cases, runs)
        case = report["cases"][0]
        self.assertTrue(report["qualityReady"])
        self.assertEqual("not-assessed", report["mergeDecision"])
        self.assertEqual(6, case["pairs"])
        self.assertEqual(0.5, case["arms"]["current"]["recall"])
        self.assertEqual(1, case["arms"]["candidate"]["publishRecall"])
        self.assertEqual(6, case["arms"]["current"]["projectedNoise"])
        self.assertEqual(-6, case["differences"]["projectedNoise"])
        self.assertEqual(12, len(report["runs"]))
        ratio = report["comparisons"]["costUsd"]
        self.assertAlmostEqual(0.5, ratio["geometricMeanRatio"])
        self.assertEqual(1, ratio["ratioIncludedCases"])
        self.assertEqual(0, ratio["ratioExcludedCases"])
        self.assertEqual(1, report["comparisons"]["recall"]["signTest"]["wins"])

    def test_bad_candidate_is_not_an_improvement_even_when_ready(self):
        cases, runs = fixture()
        for run in runs:
            run["arm"] = "candidate" if run["arm"] == "current" else "current"
        report = matrix.analyze(cases, runs)
        self.assertTrue(report["qualityReady"])
        self.assertEqual(-0.5, report["cases"][0]["differences"]["recall"])
        self.assertEqual(6, report["cases"][0]["differences"]["projectedNoise"])
        self.assertEqual(1, report["comparisons"]["recall"]["signTest"]["losses"])
        self.assertEqual("not-assessed", report["mergeDecision"])

    def test_duplicate_or_missing_cell_rejected(self):
        cases, runs = fixture()
        with self.assertRaisesRegex(ValueError, "Duplicate"):
            matrix.analyze(cases, runs + [copy.deepcopy(runs[0])])
        with self.assertRaisesRegex(ValueError, "Missing.*explicit"):
            matrix.analyze(cases, runs[:-1])
        with self.assertRaisesRegex(ValueError, "Missing.*explicit"):
            matrix.analyze(cases, [r for r in runs if r["repetition"] != 3])
        with self.assertRaisesRegex(ValueError, "Missing.*explicit"):
            matrix.analyze(cases, [])

    def test_unknown_cases_arms_and_case_duplicates_rejected(self):
        cases, runs = fixture()
        for key, value in (("caseId", "unknown"), ("arm", "third"), ("repetition", True)):
            changed = copy.deepcopy(runs)
            changed[0][key] = value
            with self.subTest(key=key), self.assertRaises(ValueError):
                matrix.analyze(cases, changed)
        with self.assertRaises(ValueError):
            matrix.analyze(cases + cases, runs)
        for cases_value, runs_value in (({}, runs), (cases, {}), ([], [])):
            with self.assertRaises(ValueError):
                matrix.analyze(cases_value, runs_value)

    def test_frozen_metadata_and_within_arm_provenance(self):
        cases, runs = fixture()
        for key, value in (("snapshotHash", "a" * 64), ("settingsHash", "b" * 64),
                           ("models", {s: "different" for s in scorer.STAGES}),
                           ("rulebookHash", "c" * 64),
                           ("templateHashes", {s: "d" * 64 for s in scorer.STAGES})):
            changed = copy.deepcopy(runs)
            changed[-1][key] = value
            with self.subTest(key=key), self.assertRaises(ValueError):
                matrix.analyze(cases, changed)
        # Different effective instructions across arms are the intended treatment.
        for run in runs:
            if run["arm"] == "candidate":
                run["rulebookHash"] = "e" * 12
                run["templateHashes"] = {s: "f" * 64 for s in scorer.STAGES}
        self.assertTrue(matrix.analyze(cases, runs)["qualityReady"])

    def test_failed_outcomes_retained_and_not_zero_noise_wins(self):
        for outcome in ("failed", "timeout", "budget-exhausted"):
            cases, runs = fixture()
            runs[-1]["outcome"] = outcome
            result = matrix.analyze(cases, runs)
            arm = result["cases"][0]["arms"]["candidate"]
            with self.subTest(outcome=outcome):
                self.assertFalse(result["qualityReady"])
                self.assertEqual(1, arm["outcomes"][outcome])
                self.assertEqual(5, arm["completedRuns"])
                self.assertEqual(1, arm["missingQualityRuns"])
                self.assertIsNone(result["runs"][-1]["projectedNoise"])
                self.assertEqual(12, len(result["runs"]))
                self.assertEqual(1, result["comparisons"]["recall"]["excludedCases"])
                self.assertEqual(0, result["comparisons"]["costUsd"]["ratioIncludedCases"])
        for run in runs:
            run["outcome"] = "failed"
        result = matrix.analyze(cases, runs)
        self.assertIsNone(result["cases"][0]["arms"]["current"]["projectedNoise"])

    def test_unresolved_labels_and_per_case_adjudications(self):
        cases, runs = fixture()
        finding = runs[-1]["findings"][0]
        finding["description"] = "A human must examine this new claim."
        key = scorer.fingerprint(finding)
        self.assertFalse(matrix.analyze(cases, runs)["qualityReady"])
        labels = {cases[0]["id"]: {key: "uncertain"}}
        self.assertFalse(matrix.analyze(cases, runs, labels)["qualityReady"])
        labels[cases[0]["id"]][key] = "valid"
        self.assertTrue(matrix.analyze(cases, runs, labels)["qualityReady"])
        labels[cases[0]["id"]][key] = "invalid-label"
        with self.assertRaises(ValueError):
            matrix.analyze(cases, runs, labels)
        with self.assertRaises(ValueError):
            matrix.analyze(cases, runs, {"unknown": {}})
        with self.assertRaises(ValueError):
            matrix.analyze(cases, runs, {cases[0]["id"]: {scorer.fingerprint(runs[0]["findings"][0]): "noise"}})

    def test_clean_zero_baselines_and_no_quality_ratios(self):
        cases, runs = fixture()
        cases[0]["mustFind"] = []
        cases[0]["mustNotPost"] = []
        for run in runs:
            run["findings"] = []
            run["metrics"] = {k: 0 for k in run["metrics"]}
        result = matrix.analyze(cases, runs)
        case = result["cases"][0]
        self.assertTrue(result["qualityReady"])
        self.assertIsNone(case["arms"]["current"]["recall"])
        self.assertIsNone(case["differences"]["recall"])
        self.assertEqual(0, case["differences"]["projectedNoise"])
        self.assertNotIn("geometricMeanRatio", result["comparisons"]["projectedNoise"])
        self.assertIsNone(result["comparisons"]["costUsd"]["geometricMeanRatio"])
        self.assertEqual(1, result["comparisons"]["costUsd"]["ratioExclusions"]["nonpositive"])
        self.assertIsNone(case["arms"]["current"]["verification"]["attemptedCoverage"])

    def test_missing_metrics_are_not_zero_and_use_medians(self):
        cases, runs = fixture()
        values = [None, 0, 3, 10, 100, None]
        for run in runs:
            if run["arm"] == "current":
                run["metrics"]["costUsd"] = values[run["repetition"] - 1]
            else:
                run["metrics"]["durationMs"] = None
        result = matrix.analyze(cases, runs)
        summary = result["cases"][0]["arms"]["current"]["metrics"]["costUsd"]
        self.assertEqual({"median": 6.5, "available": 4, "missing": 2}, summary)
        self.assertIsNone(result["cases"][0]["differences"]["durationMs"])
        comparison = result["comparisons"]["durationMs"]
        self.assertIsNone(comparison["geometricMeanRatio"])
        self.assertEqual(1, comparison["ratioExclusions"]["missing"])

    def test_invalid_metrics_and_raw_payloads_rejected(self):
        cases, runs = fixture()
        for value in (-1, float("nan"), float("inf"), True, "1"):
            changed = copy.deepcopy(runs)
            changed[0]["metrics"]["costUsd"] = value
            with self.subTest(value=value), self.assertRaises(ValueError):
                matrix.analyze(cases, changed)
        changed = copy.deepcopy(runs)
        changed[0]["transcript"] = "unsupported payload"
        with self.assertRaises(ValueError):
            matrix.analyze(cases, changed)
        for run in runs:
            run["metrics"] = {key: None for key in run["metrics"]}
        result = matrix.analyze(cases, runs)
        self.assertTrue(result["qualityReady"])
        self.assertEqual({"median": None, "available": 0, "missing": 6},
                         result["cases"][0]["arms"]["current"]["metrics"]["costUsd"])

    def test_verification_and_repeated_report_counts(self):
        cases, runs = fixture()
        for run in runs:
            original = run["findings"][0]
            for index, status in enumerate(("confirmed", "unverified", "failed", "rejected", "deterministic")):
                extra = copy.deepcopy(original)
                extra.update(id="extra-" + str(index), verification=status)
                run["findings"].append(extra)
        result = matrix.analyze(cases, runs)
        arm = result["cases"][0]["arms"]["candidate"]
        self.assertEqual(12, arm["repeatedReports"])
        self.assertEqual(24, arm["wouldPublish"])
        self.assertEqual(42, arm["verification"]["findings"])
        self.assertEqual(6, arm["verification"]["statuses"]["failed"])
        self.assertAlmostEqual(6 / 7, arm["verification"]["attemptedCoverage"])
        self.assertAlmostEqual(5 / 7, arm["verification"]["decidedCoverage"])

    def test_six_pair_gate_is_per_case(self):
        for count, ready in ((1, False), (5, False), (6, True), (7, True)):
            cases, runs = fixture(count)
            with self.subTest(count=count):
                self.assertEqual(ready, matrix.analyze(cases, runs)["qualityReady"])

    def test_sign_test_drops_ties_and_uses_cases_not_repetitions(self):
        self.assertEqual({"wins": 2, "losses": 0, "ties": 1, "n": 2,
                          "pTwoSided": 0.5}, matrix.sign_test([1, 2, 0]))
        self.assertEqual(1, matrix.sign_test([1, -1])["pTwoSided"])
        self.assertIsNone(matrix.sign_test([0])["pTwoSided"])
        self.assertEqual(0.03125, matrix.sign_test([1] * 6)["pTwoSided"])
        cases, runs = fixture(12)
        result = matrix.analyze(cases, runs)
        self.assertEqual(1, result["comparisons"]["recall"]["signTest"]["n"])
        self.assertEqual(1, result["comparisons"]["recall"]["signTest"]["pTwoSided"])

    def test_case_weighting_and_positive_only_geometric_ratios(self):
        cases, runs = fixture()
        other_cases, other_runs = fixture(12)
        other_cases[0]["id"] = "second"
        for run in other_runs:
            run["caseId"] = "second"
            run["metrics"]["costUsd"] = 1 if run["arm"] == "current" else 2
        result = matrix.analyze(cases + other_cases, runs + other_runs)
        self.assertAlmostEqual(1, result["comparisons"]["costUsd"]["geometricMeanRatio"])
        self.assertEqual(2, result["comparisons"]["recall"]["signTest"]["n"])
        self.assertEqual(2, result["comparisons"]["costUsd"]["ratioIncludedCases"])

    def test_incomplete_case_excluded_not_silently_counted_as_a_win(self):
        cases, runs = fixture()
        other_cases, other_runs = fixture(5)
        other_cases[0]["id"] = "too-few"
        for run in other_runs:
            run["caseId"] = "too-few"
        result = matrix.analyze(cases + other_cases, runs + other_runs)
        self.assertFalse(result["qualityReady"])
        comparison = result["comparisons"]["recall"]
        self.assertEqual(1, comparison["includedCases"])
        self.assertEqual(1, comparison["excludedCases"])
        self.assertEqual(1, comparison["signTest"]["n"])
        self.assertEqual(1, result["comparisons"]["costUsd"]["ratioExclusions"]["notQualityReady"])

    def test_output_does_not_export_claims_or_provenance_payloads(self):
        cases, runs = fixture()
        result = json.dumps(matrix.analyze(cases, runs))
        for run in runs:
            self.assertNotIn(run["rulebookHash"], result)
            for finding in run["findings"]:
                self.assertNotIn(finding["description"], result)
                self.assertNotIn(finding["path"], result)
        self.assertNotIn("templateHashes", result)
        self.assertNotIn("models", result)

    def test_reference_instrument_is_deep_copied(self):
        references = scorer.instrument_references()
        before = copy.deepcopy(references)
        with patch.object(scorer, "instrument_references", return_value=references):
            matrix.selftest()
        self.assertEqual(before, references)

    def test_cli_selftest_before_opening_real_inputs(self):
        with patch.object(matrix, "selftest", side_effect=ValueError("blocked")), \
                patch.object(scorer, "load") as load:
            with self.assertRaisesRegex(ValueError, "blocked"):
                matrix.main(["analyze", "cases.json", "runs.json"])
            load.assert_not_called()
        with patch.object(scorer, "selftest", side_effect=ValueError("scorer gate")), \
                patch.object(scorer, "load") as load:
            with self.assertRaisesRegex(ValueError, "scorer gate"):
                matrix.main(["analyze", "cases.json", "runs.json"])
            load.assert_not_called()
        with patch.object(matrix, "analyze", return_value={"qualityReady": False}), \
                patch.object(scorer, "load") as load:
            with self.assertRaisesRegex(ValueError, "Matrix selftest"):
                matrix.main(["analyze", "cases.json", "runs.json"])
            load.assert_not_called()

    def test_cli_success_and_selftest_command(self):
        cases, runs = fixture()
        with patch.object(scorer, "load", side_effect=[cases, runs, {}]) as load, \
                redirect_stdout(io.StringIO()) as output:
            matrix.main(["analyze", "cases.json", "runs.json", "--adjudications", "labels.json"])
        self.assertEqual(3, load.call_count)
        self.assertTrue(json.loads(output.getvalue())["qualityReady"])
        with redirect_stdout(io.StringIO()) as output:
            matrix.main(["selftest"])
        self.assertEqual({"selftest": "passed", "liveModelCalls": 0}, json.loads(output.getvalue()))


if __name__ == "__main__":
    unittest.main()
