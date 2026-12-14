import contextlib
import io
import json
from pathlib import Path
import sqlite3
import tempfile
import unittest
from unittest.mock import patch

import decision_report


SCHEMA = (Path(__file__).resolve().parents[2] / "src/ReviewForge.Infrastructure/Persistence/Migrations/InitialSqliteSchema.sql").read_text(encoding="utf-8")


class DecisionReportTests(unittest.TestCase):
    def setUp(self):
        self.db = sqlite3.connect(":memory:")
        self.db.executescript(SCHEMA)
        self.addCleanup(self.db.close)

    def run_row(self, run_id="run", observations=None, pipeline="ReviewDraft", success=1, completed="now"):
        self.db.execute("""
            INSERT INTO Runs (Id,Org,Project,RepositoryId,PrId,HeadSha,Kind,Pipeline,
                StartedAt,StartedAtUtcTicks,CompletedAt,Success,FindingObservationsJson)
            VALUES (?, 'org','project','repo',1,'head','Full',?,'then',1,?,?,?)
        """, (run_id, pipeline, completed, success,
              None if observations is None else json.dumps(observations)))

    @staticmethod
    def observation(finding_id, rule="general.other"):
        return {"id": finding_id, "findingJson": json.dumps({"ruleId": rule})}

    def finding(self, run_id="run", key="legacy", payload="{}"):
        self.db.execute("""
            INSERT INTO Findings (RunId,DedupeKey,RuleId,Severity,Title,Published,PublicationAttempted,FindingJson)
            VALUES (?,?,'general.other','low','title',0,0,?)
        """, (run_id, key, payload))

    def decision(self, finding_id, state, version=1, run_id="run", head="head"):
        self.db.execute("""
            INSERT INTO FindingDecisions VALUES (?,?,?,?,'private reason','private actor','now',?)
        """, (run_id, finding_id, head, state, version))

    def test_latest_decisions_and_missing_pending_are_counted_once(self):
        self.run_row(observations=[self.observation(x) for x in ["a-b", "c", "d", "e"]])
        self.finding()  # Observations are authoritative, not an additional sample.
        self.decision("ab", "Approved")
        self.decision("ab", "Rejected", 2)
        self.decision("c", "Approved")
        self.decision("d", "Deferred")
        row, = decision_report.summarize(self.db)
        self.assertEqual(row, {"ruleId": "general.other", "candidates": 4, "runs": 1,
                               "approved": 1, "rejected": 1, "pending": 1, "deferred": 1,
                               "acceptanceRate": 0.5})
        self.assertNotIn("private", json.dumps(row))

    def test_pending_override_and_revision_mismatch_do_not_reuse_old_rejections(self):
        self.run_row(observations=[self.observation("a"), self.observation("b")])
        self.decision("a", "Rejected")
        self.decision("a", "Pending", 2)
        self.decision("b", "Approved", head="other")
        row, = decision_report.summarize(self.db)
        self.assertEqual(2, row["pending"])
        self.assertEqual(0, row["rejected"])
        self.assertIsNone(row["acceptanceRate"])

    def test_same_rule_across_runs_keeps_decision_versions_scoped_to_each_run(self):
        self.run_row(observations=[self.observation("a")])
        self.run_row("next", [self.observation("a")], pipeline="Review")
        self.decision("a", "Approved")
        self.decision("a", "Rejected", run_id="next")
        self.decision("a", "Deferred", 2, run_id="next")
        row, = decision_report.summarize(self.db)
        self.assertEqual((2, 2), (row["candidates"], row["runs"]))
        self.assertEqual((1, 0, 1), (row["approved"], row["rejected"], row["deferred"]))
        self.assertEqual(1.0, row["acceptanceRate"])

    def test_malformed_observation_payload_fails_instead_of_losing_the_candidate(self):
        self.run_row(observations=[{"id": "a", "findingJson": "not JSON"}])
        with self.assertRaises(sqlite3.OperationalError):
            decision_report.summarize(self.db)

    def test_legacy_rows_use_dedupe_identity_and_require_a_payload(self):
        self.run_row()
        self.finding()
        self.finding(key="not-reviewable", payload=None)
        self.decision("legacy", "Approved")
        row, = decision_report.summarize(self.db)
        self.assertEqual(1, row["candidates"])
        self.assertEqual(1.0, row["acceptanceRate"])

    def test_unsupported_states_fail_instead_of_silently_disappearing(self):
        self.run_row(observations=[self.observation("a")])
        self.decision("a", "Unexpected")
        with self.assertRaisesRegex(ValueError, "unsupported decision state"):
            decision_report.summarize(self.db)

    def test_empty_observations_do_not_fall_back_to_carried_findings(self):
        self.run_row(observations=[])
        self.finding()
        self.assertEqual([], decision_report.summarize(self.db))

    def test_rules_and_runs_are_separate_and_failed_incomplete_resolve_runs_are_excluded(self):
        self.run_row(observations=[self.observation("a", "z.rule")])
        self.run_row("next", [self.observation("a", "a.rule")], pipeline="Review")
        self.decision("a", "Approved", run_id="next")
        self.run_row("failed", [self.observation("a")], success=0)
        self.run_row("incomplete", [self.observation("a")], completed=None)
        self.run_row("resolve", [self.observation("a")], pipeline="Resolve")
        rows = decision_report.summarize(self.db)
        self.assertEqual(["a.rule", "z.rule"], [r["ruleId"] for r in rows])
        self.assertEqual([1, 0], [r["approved"] for r in rows])

    def test_missing_database_is_not_created_and_existing_database_is_opened_read_only(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "data #%.db"
            with self.assertRaises(sqlite3.OperationalError):
                decision_report.read_report(path)
            self.assertFalse(path.exists())
            with contextlib.closing(sqlite3.connect(path)) as target:
                self.db.backup(target)
            before = path.read_bytes()
            with patch.object(decision_report.sqlite3, "connect", wraps=sqlite3.connect) as connect:
                self.assertEqual([], decision_report.read_report(path))
                self.assertTrue(connect.call_args.kwargs["uri"])
                self.assertTrue(connect.call_args.args[0].endswith("?mode=ro"))
            self.assertEqual(before, path.read_bytes())

    def test_cli_prints_only_aggregate_json(self):
        self.run_row(observations=[self.observation("a")])
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "data.db"
            with contextlib.closing(sqlite3.connect(path)) as target:
                self.db.commit()
                self.db.backup(target)
            output = io.StringIO()
            with contextlib.redirect_stdout(output):
                decision_report.main([str(path)])
            self.assertEqual(1, json.loads(output.getvalue())[0]["pending"])


if __name__ == "__main__":
    unittest.main()
