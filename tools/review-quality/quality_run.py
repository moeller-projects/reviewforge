"""Run frozen, draft-only cases through prebuilt ReviewForge service-test drivers."""

import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath, PureWindowsPath
import subprocess

import quality_score as scorer
import quality_matrix as matrix


DRIVER = "FullyQualifiedName=ReviewForge.Service.Tests.QualityBenchmarkTests.Run_requested_frozen_draft"


def canonical(value):
    return json.dumps(value, sort_keys=True, ensure_ascii=True, separators=(",", ":"), allow_nan=False).encode("utf-8")


def hash_bytes(value):
    return hashlib.sha256(value).hexdigest()


def save(path, value):
    temporary = path.with_suffix(path.suffix + ".tmp")
    temporary.write_bytes(canonical(value))
    temporary.replace(path)


def validate_fixture(fixture):
    scorer.require(isinstance(fixture, dict) and set(fixture) == {"id", "input", "expected"}
                   and scorer.text(fixture["id"]) and isinstance(fixture["expected"], list), "Invalid fixture")
    value = fixture["input"]
    scorer.require(isinstance(value, dict) and set(value) == {"pr", "user", "workItems", "threads", "files", "diff", "changedFiles", "context"},
                   "Invalid frozen input")
    scorer.require(isinstance(value["files"], dict) and isinstance(value["diff"], str), "Invalid frozen files/diff")
    for name, content in value["files"].items():
        scorer.require(isinstance(name, str) and isinstance(content, str), "Invalid frozen file")
        path = PurePosixPath(name.replace("\\", "/"))
        scorer.require(not path.is_absolute() and not PureWindowsPath(name).drive and ":" not in name and ".." not in path.parts
                       and path.parts and all(part.casefold() != ".git" and not part.casefold().startswith(".env")
                                              and "secrets" not in part.casefold()
                                              and not part.casefold().endswith((".pem", ".key")) for part in path.parts),
                       "Frozen path violates containment/credential policy")
    labels = {"mustFind": [], "mustNotPost": []}
    for item in fixture["expected"]:
        scorer.require(isinstance(item, dict) and set(item) <= {"id", "expect", "finding", "emit"}
                       and {"id", "expect", "finding"} <= set(item)
                       and item["expect"] in labels and isinstance(item["finding"], dict), "Invalid expected issue")
        labels[item["expect"]].append({"id": item["id"], "fingerprints": [scorer.fingerprint(item["finding"])]})
    scorer.gold_labels(labels)
    return labels


def run(fixtures, current_project, candidate_project, output, repetitions=6, provider="scripted",
        model="scripted-reference", fast_model=None, allow_live=False, current_prompt=None,
        candidate_prompt=None, execute=subprocess.run):
    scorer.selftest()
    matrix.selftest()
    scorer.require(type(repetitions) is int and repetitions >= 6, "At least six repetitions per case/arm are required")
    scorer.require(provider in ("scripted", "openai", "openai-codex"), "Unsupported provider")
    scorer.require(provider == "scripted" or (allow_live and model != "scripted-reference"),
                   "Live model use requires explicit --live authorization and a pinned model")
    scorer.require(scorer.text(model) and (fast_model is None or scorer.text(fast_model)), "Pinned model is required")
    def normalize_model(value):
        if ":" in value:
            prefix, value = value.split(":", 1)
            scorer.require(prefix == provider and scorer.text(value) and ":" not in value,
                           "Model routing prefix must match the provider exactly once")
        return value
    model = normalize_model(model)
    fast_model = normalize_model(fast_model) if fast_model is not None else model
    scorer.require(isinstance(fixtures, list) and fixtures, "Fixtures must be a nonempty array")
    labels = [validate_fixture(f) for f in fixtures]
    scorer.require(len({f["id"] for f in fixtures}) == len(fixtures), "Duplicate cases")
    models = ({stage: "scripted-reference" for stage in scorer.STAGES} if provider == "scripted" else
              {"review": provider + ":" + model, "verification": provider + ":" + fast_model,
               "comparison": provider + ":" + fast_model})
    output = Path(output).resolve()
    output.mkdir(parents=True, exist_ok=False)
    projects = {"current": Path(current_project).resolve(), "candidate": Path(candidate_project).resolve()}
    prompts = {"current": current_prompt, "candidate": candidate_prompt}
    cases, invocations, captured = [], [], []
    for index, fixture in enumerate(fixtures):
        folder = output / ("case-%03d" % index)
        folder.mkdir()
        snapshot = folder / "snapshot.json"
        snapshot.write_bytes(canonical(fixture["input"]))
        reference = folder / "references.json"
        if provider == "scripted":
            save(reference, fixture["expected"])
        case = {"id": fixture["id"], "snapshotHash": hash_bytes(snapshot.read_bytes()), "models": models,
                "settingsHash": None, **labels[index]}
        cases.append(case)
        for repetition in range(1, repetitions + 1):
            for arm in ("current", "candidate"):
                work = folder / (arm + "-%03d" % repetition)
                work.mkdir()
                invocations.append({"caseId": case["id"], "arm": arm, "repetition": repetition,
                                    "workDir": str(work), "outputPath": str(work / "result.json"),
                                    "snapshotPath": str(snapshot), "referencePath": str(reference) if provider == "scripted" else None,
                                    "capture": "pending"})
    save(output / "cases.json", cases)
    save(output / "invocations.json", invocations)
    save(output / "captured-runs.json", captured)
    for invocation in invocations:
        case = next(c for c in cases if c["id"] == invocation["caseId"])
        arm = invocation["arm"]
        request = {key: invocation[key] for key in ("caseId", "arm", "repetition", "workDir", "outputPath", "snapshotPath", "referencePath")}
        request.update(provider=provider, model=model, fastModel=fast_model, allowLive=allow_live,
                       reviewPromptPath=str(Path(prompts[arm]).resolve()) if prompts[arm] else None)
        request_path = Path(invocation["workDir"]).with_suffix(".request.json")
        save(request_path, request)
        invocation["capture"] = "running"
        save(output / "invocations.json", invocations)
        environment = dict(os.environ, REVIEWFORGE_QUALITY_REQUEST=str(request_path))
        command = ["dotnet", "test", str(projects[arm]), "--no-build", "--no-restore", "--filter", DRIVER,
                   "--logger", "console;verbosity=quiet"]
        result_path = Path(invocation["outputPath"])
        try:
            completed = execute(command, cwd=str(projects[arm].parent), env=environment,
                                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=360, check=False)
            if not result_path.exists():
                invocation["capture"] = "runner-error"
            else:
                result = scorer.load(result_path)
                scorer.require(isinstance(result, dict), "Invalid structured driver result")
                proposed_case = dict(case, settingsHash=result.get("settingsHash") if case["settingsHash"] is None else case["settingsHash"])
                scorer.validate(proposed_case, result)
                scorer.require(result["arm"] == arm and result["repetition"] == invocation["repetition"], "Run identity mismatch")
                case.update(proposed_case)
                captured.append(result)
                invocation["capture"] = "completed" if completed.returncode == 0 else "runner-error"
            invocation["exitCode"] = completed.returncode
        except subprocess.TimeoutExpired:
            invocation["capture"] = "timeout"
        except OSError:
            invocation["capture"] = "runner-error"
        except (ValueError, KeyError, TypeError):
            invocation["capture"] = "invalid-output"
            result_path.unlink(missing_ok=True)
        save(output / "cases.json", cases)
        save(output / "captured-runs.json", captured)
        save(output / "invocations.json", invocations)
    complete = all(item["capture"] == "completed" for item in invocations)
    if complete:
        save(output / "runs.json", captured)
    summary = {"captureComplete": complete, "invocations": len(invocations), "captured": len(captured),
               "mode": "scripted" if provider == "scripted" else "live"}
    save(output / "capture.json", summary)
    return summary


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cases", type=Path, default=Path(__file__).with_name("cases"))
    parser.add_argument("--current-project", type=Path, required=True)
    parser.add_argument("--candidate-project", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--runs", type=int, default=6)
    parser.add_argument("--provider", choices=("scripted", "openai", "openai-codex"), default="scripted")
    parser.add_argument("--model", default="scripted-reference")
    parser.add_argument("--fast-model")
    parser.add_argument("--live", action="store_true", help="Explicit authorization for paid/live provider calls on these fixtures")
    parser.add_argument("--current-prompt", type=Path)
    parser.add_argument("--candidate-prompt", type=Path)
    args = parser.parse_args(argv)
    scorer.selftest()
    fixtures = [scorer.load(path) for path in sorted(args.cases.glob("*.json"))]
    result = run(fixtures, args.current_project, args.candidate_project, args.output, args.runs,
                 args.provider, args.model, args.fast_model, args.live, args.current_prompt, args.candidate_prompt)
    print(json.dumps(result, indent=2, allow_nan=False))
    return 0 if result["captureComplete"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
