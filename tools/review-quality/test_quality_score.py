import copy
import contextlib
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import quality_score as scorer


class QualityScoreTests(unittest.TestCase):
    def setUp(self):
        self.case, self.good, self.bad = scorer.instrument_references()

    def test_instrument_references_separate_good_and_bad(self):
        scorer.selftest()
        good = scorer.score(self.case, self.good)
        bad = scorer.score(self.case, self.bad)
        self.assertEqual((1.0, 0), (good["recall"], good["projectedNoise"]))
        self.assertEqual((0.5, 1), (bad["recall"], bad["projectedNoise"]))

    def test_location_overlap_or_same_rule_is_not_a_defect_match(self):
        finding = self.good["findings"][0]
        finding["description"] = "Different allegation at exactly the same location"
        result = scorer.score(self.case, self.good)
        self.assertEqual(0.5, result["recall"])
        self.assertEqual([scorer.fingerprint(finding)], result["unmatched"])
        self.assertFalse(result["adjudicationComplete"])

    def test_fingerprint_preserves_claim_contents_and_location_but_not_model_metadata(self):
        finding = self.good["findings"][0]
        expected = scorer.fingerprint(finding)
        finding["verification"] = "rejected"
        self.assertEqual(expected, scorer.fingerprint(finding))
        for field, value in [("startLine", 99), ("path", "src/B.cs"), ("ruleId", "different"),
                             ("description", 'The value "a  b" differs from "a b"')]:
            changed = dict(finding, **{field: value})
            self.assertNotEqual(expected, scorer.fingerprint(changed))

    def test_human_can_match_a_paraphrase_or_classify_a_new_valid_issue_without_raising_recall(self):
        finding = self.good["findings"][0]
        finding["description"] = "A paraphrase requiring adjudication"
        key = scorer.fingerprint(finding)
        matched = scorer.score(self.case, self.good, {key: "real-a"})
        self.assertEqual(1.0, matched["recall"])
        self.assertTrue(matched["adjudicationComplete"])
        valid = scorer.score(self.case, self.good, {key: "valid"})
        self.assertEqual(0.5, valid["recall"])
        self.assertEqual(0, valid["projectedNoise"])
        self.assertTrue(valid["adjudicationComplete"])
        uncertain = scorer.score(self.case, self.good, {key: "uncertain"})
        self.assertFalse(uncertain["adjudicationComplete"])
        with self.assertRaises(ValueError):
            scorer.score(self.case, self.good, {key: "invented-issue"})

    def test_multiple_reports_of_the_same_defect_do_not_inflate_recall(self):
        self.good["findings"].append(dict(self.good["findings"][0], id="repeat"))
        result = scorer.score(self.case, self.good)
        self.assertEqual(1.0, result["recall"])
        self.assertEqual(1, result["repeatedReports"])

    def test_verified_projection_keeps_severity_out_and_handles_deterministic_evidence(self):
        finding = self.good["findings"][0]
        for status in ("unverified", "rejected", "failed"):
            finding["verification"] = status
            result = scorer.score(self.case, self.good)
            self.assertEqual(1, result["wouldPublish"])
            self.assertEqual(0.5, result["publishRecall"])
            self.assertEqual(1.0, result["recall"])
        finding["verification"] = "confirmed"
        finding["likelihood"] = "theoretical"
        self.assertEqual(1, scorer.score(self.case, self.good)["wouldPublish"])
        finding["verification"] = "deterministic"
        finding["likelihood"] = "unknown"
        self.assertEqual(2, scorer.score(self.case, self.good)["wouldPublish"])
        finding["anchorDowngraded"] = True
        self.assertEqual(1, scorer.score(self.case, self.good)["wouldInline"])
        finding["duplicate"] = True
        self.assertEqual(1, scorer.score(self.case, self.good)["wouldPublish"])
        finding["duplicate"] = False
        finding["validation"] = "rejected"
        self.assertEqual(1, scorer.score(self.case, self.good)["wouldPublish"])

    def test_failures_are_not_clean_reviews_or_zero_noise_wins(self):
        for outcome in ("failed", "timeout", "budget-exhausted"):
            self.good["outcome"] = outcome
            result = scorer.score(self.case, self.good)
            self.assertIsNone(result["recall"])
            self.assertIsNone(result["projectedNoise"])
            self.assertFalse(result["adjudicationComplete"])
            self.assertEqual(outcome, result["outcome"])

    def test_clean_cases_have_no_recall_denominator_and_need_adjudication_for_unexpected_findings(self):
        self.case["mustFind"] = []
        self.case["mustNotPost"] = []
        self.good["findings"] = []
        result = scorer.score(self.case, self.good)
        self.assertIsNone(result["recall"])
        self.assertEqual(0, result["projectedNoise"])
        self.good["findings"] = self.bad["findings"]
        labels = {scorer.fingerprint(f): "noise" for f in self.good["findings"]}
        self.assertEqual(2, scorer.score(self.case, self.good, labels)["projectedNoise"])

    def test_provenance_schema_and_metrics_fail_closed(self):
        for field, value in [("snapshotHash", "0" * 64), ("settingsHash", "0" * 64),
                             ("models", dict(self.good["models"], review="other")),
                             ("arm", "minimal"), ("repetition", True), ("repetition", 0),
                             ("transcript", "must not be accepted")]:
            with self.subTest(field=field), self.assertRaises(ValueError):
                scorer.score(self.case, dict(self.good, **{field: value}))
        for value in (float("nan"), float("inf"), -1, True):
            bad = copy.deepcopy(self.good)
            bad["metrics"]["costUsd"] = value
            with self.assertRaises(ValueError):
                scorer.score(self.case, bad)
        bad = copy.deepcopy(self.good)
        bad["findings"][0]["duplicate"] = "false"
        with self.assertRaises(ValueError):
            scorer.score(self.case, bad)
        bad = copy.deepcopy(self.good)
        bad["findings"][1]["id"] = bad["findings"][0]["id"]
        with self.assertRaises(ValueError):
            scorer.score(self.case, bad)

    def test_ambiguous_gold_labels_and_overriding_known_matches_are_rejected(self):
        self.case["mustNotPost"][0]["fingerprints"] = self.case["mustFind"][0]["fingerprints"]
        with self.assertRaises(ValueError):
            scorer.score(self.case, self.good)
        self.setUp()
        key = scorer.fingerprint(self.good["findings"][0])
        with self.assertRaises(ValueError):
            scorer.score(self.case, self.good, {key: "noise"})

    def test_blind_packet_omits_arm_model_rulebook_and_gold_labels(self):
        self.good["findings"][0]["description"] = "Unknown claim"
        packet = scorer.blind_packet(self.case, self.good)
        self.assertEqual({"snapshotHash", "findings"}, set(packet))
        finding, = packet["findings"]
        self.assertEqual("Unknown claim", finding["description"])
        self.assertEqual({"fingerprint", *scorer.IDENTITY_FIELDS}, set(finding))
        self.assertNotIn("real-a", json.dumps(packet))

    def test_cli_selftest_gates_scoring_before_inputs_are_opened(self):
        with patch.object(scorer, "selftest", side_effect=ValueError("instrument failed")):
            with self.assertRaisesRegex(ValueError, "instrument failed"):
                scorer.main(["score", "missing-case.json", "missing-run.json"])
        with tempfile.TemporaryDirectory() as directory:
            case_path, run_path = [Path(directory) / p for p in ("case.json", "run.json")]
            case_path.write_text(json.dumps(self.case), encoding="utf-8")
            run_path.write_text(json.dumps(self.good), encoding="utf-8")
            output = io.StringIO()
            with contextlib.redirect_stdout(output):
                scorer.main(["score", str(case_path), str(run_path)])
            self.assertEqual(1.0, json.loads(output.getvalue())["recall"])


if __name__ == "__main__":
    unittest.main()
