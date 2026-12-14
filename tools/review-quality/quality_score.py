"""Offline per-run scorer. No provider, repository, database or PR writes."""

import argparse
import hashlib
import json
import math
from pathlib import Path


IDENTITY_FIELDS = ("ruleId", "path", "startLine", "endLine", "description")
FINDING_FIELDS = {"id", *IDENTITY_FIELDS, "validation", "verification", "likelihood", "duplicate", "anchorDowngraded"}
RUN_FIELDS = {"caseId", "arm", "repetition", "outcome", "snapshotHash", "models", "settingsHash",
              "rulebookHash", "templateHashes", "metrics", "findings"}
STAGES = {"review", "verification", "comparison"}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def text(value):
    return isinstance(value, str) and bool(value.strip())


def digest(value, lengths=(64,)):
    return isinstance(value, str) and len(value) in lengths and all(c in "0123456789abcdefABCDEF" for c in value)


def fingerprint(finding):
    # Full exact claim/location; a similar topic or overlapping range never proves identity.
    identity = {field: finding[field] for field in IDENTITY_FIELDS}
    return hashlib.sha256(json.dumps(identity, sort_keys=True, ensure_ascii=False,
                                     separators=(",", ":")).encode("utf-8")).hexdigest()


def validate(case, run):
    require(isinstance(case, dict) and set(case) == {"id", "snapshotHash", "models", "settingsHash", "mustFind", "mustNotPost"},
            "Invalid case fields")
    require(isinstance(run, dict) and set(run) == RUN_FIELDS, "Invalid run fields; transcripts/raw SDK payloads are not supported")
    require(text(case["id"]) and run["caseId"] == case["id"], "Case identity mismatch")
    for key in ("snapshotHash", "settingsHash"):
        require(digest(case[key]) and run[key] == case[key], "Frozen context/settings mismatch")
    require(isinstance(case["models"], dict) and set(case["models"]) == STAGES
            and all(text(v) for v in case["models"].values()) and run["models"] == case["models"], "Pinned models mismatch")
    require(run["arm"] in ("current", "candidate"), "Only current/candidate arms are supported")
    require(type(run["repetition"]) is int and run["repetition"] > 0, "Invalid repetition")
    require(run["outcome"] in ("completed", "failed", "timeout", "budget-exhausted"), "Invalid run outcome")
    require(digest(run["rulebookHash"], (12, 64)), "Missing rulebook identity")
    require(isinstance(run["templateHashes"], dict) and set(run["templateHashes"]) == STAGES
            and all(digest(v) for v in run["templateHashes"].values()), "Missing effective template hashes")
    require(isinstance(run["metrics"], dict)
            and set(run["metrics"]) == {"inputTokens", "outputTokens", "costUsd", "durationMs"}, "Invalid metrics")
    for name, value in run["metrics"].items():
        require(value is None or (type(value) in (int, float) and math.isfinite(value) and value >= 0
                                 and (name not in ("inputTokens", "outputTokens") or type(value) is int)), "Invalid metric value")
    require(isinstance(run["findings"], list), "Invalid findings")
    ids = set()
    for finding in run["findings"]:
        require(isinstance(finding, dict) and set(finding) == FINDING_FIELDS, "Invalid structured finding fields")
        require(all(text(finding[key]) for key in ("id", "ruleId", "path", "description")), "Missing finding identity/claim")
        require(finding["id"] not in ids, "Repeated finding ID")
        ids.add(finding["id"])
        require(type(finding["startLine"]) is int and type(finding["endLine"]) is int
                and 0 < finding["startLine"] <= finding["endLine"], "Invalid finding range")
        require(finding["validation"] in ("not-run", "accepted", "rejected")
                and finding["verification"] in ("unverified", "confirmed", "rejected", "deterministic", "failed")
                and finding["likelihood"] in ("unknown", "expected", "plausible", "theoretical"), "Invalid evidence status")
        require(type(finding["duplicate"]) is bool and type(finding["anchorDowngraded"]) is bool, "Invalid publication flags")


def gold_labels(case):
    labels, positive, negative = {}, set(), set()
    for name, target in (("mustFind", positive), ("mustNotPost", negative)):
        require(isinstance(case[name], list), "Invalid gold list")
        for issue in case[name]:
            require(isinstance(issue, dict) and set(issue) == {"id", "fingerprints"}
                    and text(issue["id"]) and issue["id"] not in positive | negative | {"valid", "noise", "uncertain"}, "Invalid/repeated gold identity")
            target.add(issue["id"])
            require(isinstance(issue["fingerprints"], list) and issue["fingerprints"], "Gold issue needs curated fingerprints")
            for key in issue["fingerprints"]:
                require(digest(key) and key not in labels, "Ambiguous gold fingerprint")
                labels[key] = issue["id"]
    return labels, positive, negative


def qualifies(finding):
    return (finding["validation"] == "accepted" and not finding["duplicate"]
            and (finding["verification"] == "deterministic"
                 or (finding["verification"] == "confirmed" and finding["likelihood"] in ("expected", "plausible"))))


def score(case, run, adjudications=None):
    validate(case, run)
    labels, positive, negative = gold_labels(case)
    adjudications = {} if adjudications is None else adjudications
    require(isinstance(adjudications, dict), "Invalid adjudications")
    for key, label in adjudications.items():
        require(digest(key) and isinstance(label, str) and label in positive | negative | {"valid", "noise", "uncertain"}, "Invalid adjudication")
        require(key not in labels or labels[key] == label, "Adjudication cannot override a curated match")
    detected, published, unmatched, posted_identities = set(), set(), set(), set()
    noise = repeated = inline = posts = 0
    for finding in run["findings"]:
        key = fingerprint(finding)
        label = labels.get(key, adjudications.get(key))
        if label is None or label == "uncertain":
            unmatched.add(key)
        if label in positive:
            detected.add(label)
        if qualifies(finding):
            posts += 1
            inline += not finding["anchorDowngraded"]
            if label in positive:
                published.add(label)
            if label in negative or label == "noise":
                noise += 1
            if label in positive or label == "valid":
                identity = key if label == "valid" else label
                repeated += identity in posted_identities
                posted_identities.add(identity)
    completed = run["outcome"] == "completed"
    return {
        "caseId": case["id"], "arm": run["arm"], "repetition": run["repetition"], "outcome": run["outcome"],
        "recall": len(detected) / len(positive) if completed and positive else None,
        "publishRecall": len(published) / len(positive) if completed and positive else None,
        "projectedNoise": noise if completed else None,
        "repeatedReports": repeated if completed else None,
        "wouldPublish": posts if completed else None, "wouldInline": inline if completed else None,
        "unverified": sum(f["verification"] == "unverified" for f in run["findings"]),
        "failedVerification": sum(f["verification"] == "failed" for f in run["findings"]),
        "unmatched": sorted(unmatched), "adjudicationComplete": completed and not unmatched,
        "metrics": run["metrics"],
    }


def blind_packet(case, run):
    unmatched = set(score(case, run)["unmatched"])
    findings = {fingerprint(f): f for f in run["findings"] if fingerprint(f) in unmatched}
    return {"snapshotHash": case["snapshotHash"], "findings": [
        {"fingerprint": key, **{field: findings[key][field] for field in IDENTITY_FIELDS}}
        for key in sorted(findings)]}


def instrument_references():
    def finding(key, description):
        return {"id": key, "ruleId": "general.logic.new-code-defect", "path": "src/Example.cs",
                "startLine": 10, "endLine": 10, "description": description,
                "validation": "accepted", "verification": "confirmed", "likelihood": "plausible",
                "duplicate": False, "anchorDowngraded": False}
    a = finding("a", "With count zero, division throws instead of returning the required empty result.")
    b = finding("b", "At the inclusive maximum, the changed comparison rejects a supported value.")
    bait = finding("bait", "A complete snapshot should have an invented export budget.")
    models = {stage: "synthetic-instrument-reference" for stage in STAGES}
    context = hashlib.sha256(b"synthetic scorer selftest, not a live benchmark").hexdigest()
    case = {"id": "instrument-only", "snapshotHash": context, "settingsHash": context, "models": models,
            "mustFind": [{"id": "real-a", "fingerprints": [fingerprint(a)]},
                         {"id": "real-b", "fingerprints": [fingerprint(b)]}],
            "mustNotPost": [{"id": "bait", "fingerprints": [fingerprint(bait)]}]}
    good = {"caseId": case["id"], "arm": "current", "repetition": 1, "outcome": "completed",
            "snapshotHash": context, "models": models, "settingsHash": context, "rulebookHash": context,
            "templateHashes": {stage: context for stage in STAGES},
            "metrics": {"inputTokens": None, "outputTokens": None, "costUsd": None, "durationMs": None},
            "findings": [a, b]}
    bad = {**good, "findings": [a, bait]}
    return case, good, bad


def selftest():
    case, good, bad = instrument_references()
    good_score, bad_score = score(case, good), score(case, bad)
    require(good_score["recall"] == 1 and good_score["projectedNoise"] == 0
            and good_score["adjudicationComplete"] and bad_score["recall"] == 0.5
            and bad_score["projectedNoise"] == 1 and bad_score["adjudicationComplete"],
            "Scorer selftest failed; refusing to score")


def load(path):
    return json.loads(Path(path).read_text(encoding="utf-8"))


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("selftest")
    finger = commands.add_parser("fingerprint")
    finger.add_argument("finding")
    for name in ("score", "blind"):
        command = commands.add_parser(name)
        command.add_argument("case")
        command.add_argument("run")
        if name == "score":
            command.add_argument("--adjudications")
    args = parser.parse_args(argv)
    selftest()
    if args.command == "selftest":
        result = {"selftest": "passed", "liveModelCalls": 0}
    elif args.command == "fingerprint":
        result = {"fingerprint": fingerprint(load(args.finding))}
    else:
        case, run = load(args.case), load(args.run)
        result = (blind_packet(case, run) if args.command == "blind" else
                  score(case, run, load(args.adjudications) if args.adjudications else None))
    print(json.dumps(result, indent=2, allow_nan=False))


if __name__ == "__main__":
    main()
