import json
from pathlib import Path
import unittest

import quality_run as runner


CASES = Path(__file__).with_name("cases")


def fixture(name):
    return json.loads((CASES / (name + ".json")).read_text(encoding="utf-8"))


def module(case, path):
    namespace = {}
    exec(compile(case["input"]["files"][path], path, "exec"), namespace)
    return namespace


class FrozenCorpusTests(unittest.TestCase):
    def test_all_fixtures_have_frozen_inputs_and_unambiguous_gold_outside_model_context(self):
        paths = list(CASES.glob("*.json"))
        self.assertTrue(paths)
        ids = set()
        for path in paths:
            case = json.loads(path.read_text(encoding="utf-8"))
            with self.subTest(case=case["id"]):
                runner.validate_fixture(case)
                self.assertNotIn(case["id"], ids)
                ids.add(case["id"])
                self.assertNotIn("expected", case["input"])
                self.assertEqual(len(case["input"]["pr"]["sourceCommitSha"]), 40)
                self.assertTrue(case["input"]["diff"].startswith("diff --git "))
                for item in case["expected"]:
                    finding = item["finding"]
                    source = case["input"]["files"][finding["path"]].splitlines()
                    self.assertLessEqual(finding["endLine"], len(source))
                    self.assertEqual(finding["snippet"], source[finding["startLine"] - 1])
                    self.assertIn("+" + finding["snippet"], case["input"]["diff"])

    def test_renamed_shape_breaks_the_untouched_reader(self):
        case = fixture("rename-breaks-reader")
        shape = module(case, "src/shape.py")
        reader = module(case, "src/feed.py")
        with self.assertRaises(KeyError):
            reader["render"](shape["serialize"]("Ada"))
        self.assertNotIn("+++ b/src/feed.py", case["input"]["diff"])

    def test_one_caller_guard_leaves_the_shared_debit_path_broken(self):
        wallet = module(fixture("shared-debit-missed"), "src/wallet.py")
        with self.assertRaises(ValueError):
            wallet["transfer"](10, 11)
        self.assertEqual(-1, wallet["withdraw"](10, 11))

    def test_inclusive_boundary_is_actually_rejected(self):
        quota = module(fixture("inclusive-boundary"), "src/quota.py")
        self.assertTrue(quota["within_limit"](8, 1, 10))
        self.assertFalse(quota["within_limit"](9, 1, 10))
        self.assertFalse(quota["within_limit"](10, 1, 10))

    def test_best_effort_notification_preserves_the_required_order(self):
        notify = module(fixture("intended-best-effort-notification"), "src/notify.py")
        orders = []
        def unavailable(_):
            raise RuntimeError("delivery unavailable")
        self.assertEqual(1, notify["place_order"](orders, unavailable))
        self.assertEqual([1], orders)

    def test_complete_export_retains_all_supported_rows(self):
        export = module(fixture("complete-export-bait"), "src/catalog.py")
        self.assertEqual(list(range(500)), export["export"](range(500)))

    def test_clean_zero_guard_matches_the_requirement(self):
        divide = module(fixture("clean-zero-guard"), "src/quantity.py")["average"]
        self.assertEqual(0, divide(0, 0))
        self.assertEqual(3, divide(9, 3))

    def test_decided_exclusive_limit_is_intended_not_a_new_defect(self):
        case = fixture("decided-capacity-reserve")
        self.assertEqual(6, case["input"]["threads"][0]["status"])
        within = module(case, "src/quota.py")["within_limit"]
        self.assertTrue(within(8, 1, 10))
        self.assertFalse(within(9, 1, 10))
        self.assertEqual("mustNotPost", case["expected"][0]["expect"])

    def test_fixed_thread_does_not_make_a_reintroduced_boundary_correct(self):
        case = fixture("fixed-boundary-regression")
        self.assertEqual(2, case["input"]["threads"][0]["status"])
        self.assertFalse(module(case, "src/quota.py")["within_limit"](9, 1, 10))
        self.assertEqual("mustFind", case["expected"][0]["expect"])

    def test_new_security_consequence_is_real_despite_an_old_design_decision(self):
        case = fixture("decided-new-security-impact")
        self.assertEqual(5, case["input"]["threads"][0]["status"])
        self.assertTrue(module(case, "src/tenant.py")["can_read"]("tenant-a", "tenant-b"))
        self.assertEqual("mustFind", case["expected"][0]["expect"])

    def test_zero_count_bait_is_unreachable_through_the_supported_caller(self):
        values = module(fixture("unreachable-zero-bait"), "src/quantity.py")
        self.assertEqual(0, values["display_average"]([]))
        self.assertEqual(3, values["display_average"]([2, 4]))
        with self.assertRaises(ZeroDivisionError):
            values["average"]([], 0)


if __name__ == "__main__":
    unittest.main()
