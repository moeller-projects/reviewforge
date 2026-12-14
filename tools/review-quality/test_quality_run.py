import copy
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import quality_run as runner
import quality_score as scorer


class QualityRunTests(unittest.TestCase):
    def fixture(self):
        finding = scorer.instrument_references()[1]["findings"][0]
        return {"id": "example", "input": {"pr": {}, "user": {}, "workItems": [], "threads": [],
                "files": {"src/A.cs": "return 1;\n"}, "diff": "frozen diff", "changedFiles": [], "context": {}},
                "expected": [{"id": "real-a", "expect": "mustFind", "finding": finding}]}

    def fake_driver(self, command, **kwargs):
        request = json.loads(Path(kwargs["env"]["REVIEWFORGE_QUALITY_REQUEST"]).read_text())
        self.assertIn("--no-build", command)
        self.assertIn("--no-restore", command)
        self.assertFalse(kwargs.get("shell", False))
        self.assertEqual(subprocess.DEVNULL, kwargs["stdout"])
        self.assertEqual(subprocess.DEVNULL, kwargs["stderr"])
        self.assertNotIn("expected", json.loads(Path(request["snapshotPath"]).read_text()))
        self.assertTrue(request["provider"] == "scripted" and not request["allowLive"])
        _, result, _ = scorer.instrument_references()
        result.update(caseId=request["caseId"], arm=request["arm"], repetition=request["repetition"],
                      snapshotHash=runner.hash_bytes(Path(request["snapshotPath"]).read_bytes()),
                      models={stage: "scripted-reference" for stage in scorer.STAGES})
        result["findings"] = []
        Path(request["outputPath"]).write_text(json.dumps(result), encoding="utf-8")
        return subprocess.CompletedProcess(command, 0)

    def test_interleaves_arms_and_isolates_every_invocation_and_keeps_real_provenance(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            result = runner.run([self.fixture()], root / "current.csproj", root / "candidate.csproj",
                                root / "results", execute=self.fake_driver)
            runs = json.loads((root / "results/runs.json").read_text())
            cases = json.loads((root / "results/cases.json").read_text())
            self.assertEqual(12, len(runs))
            self.assertEqual(["current", "candidate"] * 6, [r["arm"] for r in runs])
            self.assertTrue(result["captureComplete"])
            manifest = json.loads((root / "results/invocations.json").read_text())
            self.assertEqual(12, len({r["workDir"] for r in manifest}))
            self.assertEqual(12, len({r["outputPath"] for r in manifest}))
            self.assertEqual({"completed"}, {r["capture"] for r in manifest})
            for run in runs:
                scorer.validate(cases[0], run)

    def test_incomplete_capture_is_recorded_not_forged_into_a_clean_run(self):
        def fail(command, **kwargs):
            return subprocess.CompletedProcess(command, 1)
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "results"
            result = runner.run([self.fixture()], Path("a.csproj"), Path("b.csproj"), output, execute=fail)
            self.assertFalse(result["captureComplete"])
            self.assertFalse((output / "runs.json").exists())
            self.assertEqual([], json.loads((output / "captured-runs.json").read_text()))
            self.assertEqual({"runner-error"}, {r["capture"] for r in json.loads((output / "invocations.json").read_text())})

    def test_nonzero_driver_exit_prevents_matrix_input_even_if_it_wrote_a_result(self):
        def failed_after_export(command, **kwargs):
            self.fake_driver(command, **kwargs)
            return subprocess.CompletedProcess(command, 1)
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "results"
            result = runner.run([self.fixture()], Path("a.csproj"), Path("b.csproj"), output, execute=failed_after_export)
            self.assertFalse(result["captureComplete"])
            self.assertFalse((output / "runs.json").exists())
            self.assertEqual(12, len(json.loads((output / "captured-runs.json").read_text())))

    def test_timeout_and_bad_output_are_preserved_without_raw_logs(self):
        def timeout(command, **kwargs):
            raise subprocess.TimeoutExpired(command, 300, output="private model output")
        def malformed(command, **kwargs):
            request = json.loads(Path(kwargs["env"]["REVIEWFORGE_QUALITY_REQUEST"]).read_text())
            Path(request["outputPath"]).write_text('{"transcript":"private model output"}')
            return subprocess.CompletedProcess(command, 0)
        for execute, expected in [(timeout, "timeout"), (malformed, "invalid-output")]:
            with tempfile.TemporaryDirectory() as directory:
                output = Path(directory) / "results"
                result = runner.run([self.fixture()], Path("a.csproj"), Path("b.csproj"), output, execute=execute)
                self.assertFalse(result["captureComplete"])
                text = (output / "invocations.json").read_text()
                self.assertNotIn("private", text)
                self.assertEqual({expected}, {r["capture"] for r in json.loads(text)})
                self.assertFalse((output / "runs.json").exists())
                if expected == "invalid-output":
                    for invocation in json.loads(text):
                        self.assertFalse(Path(invocation["outputPath"]).exists())

    def test_live_requires_explicit_opt_in_and_does_not_send_gold(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "results"
            with self.assertRaises(ValueError):
                runner.run([self.fixture()], Path("a.csproj"), Path("b.csproj"), output,
                           provider="openai", model="pinned-model", execute=self.fake_driver)
            self.assertFalse(output.exists())

    def test_live_request_omits_reference_path_and_pins_requested_models(self):
        seen = []
        def live_driver(command, **kwargs):
            request = json.loads(Path(kwargs["env"]["REVIEWFORGE_QUALITY_REQUEST"]).read_text())
            seen.append(request)
            self.assertEqual("strong", request["model"])
            self.assertEqual("fast", request["fastModel"])
            self.assertTrue(request["allowLive"])
            self.assertIsNone(request["referencePath"])
            _, result, _ = scorer.instrument_references()
            result.update(caseId=request["caseId"], arm=request["arm"], repetition=request["repetition"],
                          snapshotHash=runner.hash_bytes(Path(request["snapshotPath"]).read_bytes()),
                          models={"review": "openai:strong", "verification": "openai:fast", "comparison": "openai:fast"})
            result["findings"] = []
            Path(request["outputPath"]).write_text(json.dumps(result))
            return subprocess.CompletedProcess(command, 0)
        with tempfile.TemporaryDirectory() as directory:
            result = runner.run([self.fixture()], Path("a.csproj"), Path("b.csproj"), Path(directory) / "results",
                                provider="openai", model="openai:strong", fast_model="openai:fast", allow_live=True, execute=live_driver)
            self.assertTrue(result["captureComplete"])
            self.assertEqual(12, len(seen))

    def test_wrong_or_nested_model_routing_prefixes_fail_before_execution_or_output(self):
        for model, fast in [("openai-codex:strong", "fast"), ("strong", "openai-codex:fast"),
                            ("openai:openai:strong", "fast"), ("strong", "openai:")]:
            with tempfile.TemporaryDirectory() as directory:
                output = Path(directory) / "results"
                with self.subTest(model=model, fast=fast), self.assertRaises(ValueError):
                    runner.run([self.fixture()], Path("a.csproj"), Path("b.csproj"), output,
                               provider="openai", model=model, fast_model=fast, allow_live=True,
                               execute=lambda *a, **k: self.fail("must reject before any driver/model call"))
                self.assertFalse(output.exists())

    def test_existing_output_duplicate_cases_low_run_count_and_path_escape_fail_before_commands(self):
        with tempfile.TemporaryDirectory() as directory:
            base = Path(directory)
            execute = lambda *a, **k: self.fail("must not execute")
            for fixtures, count in [([self.fixture(), self.fixture()], 6), ([self.fixture()], 5)]:
                with self.assertRaises(ValueError):
                    runner.run(fixtures, base / "a.csproj", base / "b.csproj", base / "results", repetitions=count, execute=execute)
            for path in ("../escape.cs", "/absolute.cs", "C:/outside.cs", ".git/config", "src/.env", "src/secrets.txt"):
                fixture = copy.deepcopy(self.fixture())
                fixture["input"]["files"] = {path: "not allowed"}
                with self.subTest(path=path), self.assertRaises(ValueError):
                    runner.run([fixture], base / "a.csproj", base / "b.csproj", base / "results", execute=execute)
            with self.assertRaises(FileExistsError):
                runner.run([self.fixture()], base / "a.csproj", base / "b.csproj", base, execute=execute)

    def test_selftest_gate_precedes_filesystem_and_execution(self):
        with patch.object(scorer, "selftest", side_effect=ValueError("bad instrument")):
            with self.assertRaisesRegex(ValueError, "bad instrument"):
                runner.run([], Path("a.csproj"), Path("b.csproj"), Path("unused-output"))


if __name__ == "__main__":
    unittest.main()
