"""Offline paired current/candidate analysis (Python 3.9+, standard library only).

CLI: quality_matrix.py analyze cases.json runs.json [--adjudications labels.json]
Cases/runs are arrays using quality_score's exact schemas. Adjudications map case IDs
to fingerprint/label maps. Repetitions must be contiguous from 1, with both arms;
missing executions must be supplied as explicit failed/timeout/budget-exhausted rows.
Recall/publication counts use completed runs; verification coverage and resource
medians retain failed runs too. Only quality-ready cases enter comparisons, equally weighted.
Readiness is a data gate, never evidence of improvement or merge approval. This tool
cannot authenticate provenance, detect an omitted final pair, or establish that
separately named cases are genuinely independent. Keep provenance in original inputs.
"""

import argparse
import copy
import json
import math

import quality_score as scorer


ARMS = ("current", "candidate")
OUTCOMES = ("completed", "failed", "timeout", "budget-exhausted")
VERIFICATIONS = ("unverified", "confirmed", "rejected", "deterministic", "failed")
QUALITY = ("recall", "publishRecall", "projectedNoise", "repeatedReports", "wouldPublish")
RESOURCES = ("inputTokens", "outputTokens", "costUsd", "durationMs")
MIN_PAIRS = 6


def sign_test(differences):
    """Exact two-sided binomial sign test; positive means candidate improvement."""
    wins = sum(d > 0 for d in differences)
    losses = sum(d < 0 for d in differences)
    ties = sum(d == 0 for d in differences)
    n = wins + losses
    p = min(1.0, 2 * sum(math.comb(n, k) for k in range(min(wins, losses) + 1)) / 2 ** n) if n else None
    return {"wins": wins, "losses": losses, "ties": ties, "n": n, "pTwoSided": p}


def verification_counts(findings):
    statuses = {status: sum(f["verification"] == status for f in findings) for status in VERIFICATIONS}
    total = len(findings)
    return {"findings": total, "statuses": statuses,
            "attemptedCoverage": (total - statuses["unverified"]) / total if total else None,
            "decidedCoverage": sum(statuses[s] for s in ("confirmed", "rejected", "deterministic")) / total if total else None}


def metric_summary(rows, metric):
    values = sorted(row["metrics"][metric] for row in rows if row["metrics"][metric] is not None)
    count = len(values)
    # Average without overflowing when both finite middle values are very large.
    median = (values[count // 2] if count % 2 else
              values[count // 2 - 1] + (values[count // 2] - values[count // 2 - 1]) / 2) if count else None
    return {"median": median, "available": count, "missing": len(rows) - count}


def summarize(rows, findings):
    completed = [row for row in rows if row["outcome"] == "completed"]
    summary = {"runs": len(rows), "completedRuns": len(completed),
               "missingQualityRuns": len(rows) - len(completed),
               "outcomes": {outcome: sum(row["outcome"] == outcome for row in rows) for outcome in OUTCOMES},
               "unresolvedRuns": sum(bool(row["unmatched"]) for row in rows),
               "unresolvedFingerprints": len({key for row in rows for key in row["unmatched"]}),
               "verification": verification_counts(findings),
               "metrics": {metric: metric_summary(rows, metric) for metric in RESOURCES}}
    for metric in QUALITY:
        values = [row[metric] for row in completed if row[metric] is not None]
        summary[metric] = (sum(values) / len(values) if metric in ("recall", "publishRecall") else sum(values)) if values else None
    return summary


def comparisons(cases):
    result = {}
    for metric in QUALITY + RESOURCES:
        differences, log_ratios = [], []
        exclusions = {"notQualityReady": 0, "missing": 0, "nonpositive": 0}
        excluded = 0
        for case in cases:
            if not case["qualityReady"]:
                excluded += 1
                exclusions["notQualityReady"] += 1
                continue
            current, candidate = (case["arms"][arm] for arm in ARMS)
            if metric in RESOURCES:
                before, after = (arm["metrics"][metric]["median"] for arm in (current, candidate))
            else:
                before, after = current[metric], candidate[metric]
            if before is None or after is None:
                excluded += 1
                exclusions["missing"] += 1
                continue
            direction = 1 if metric in ("recall", "publishRecall") else -1
            differences.append(direction * (after - before))
            if metric in RESOURCES:
                if before > 0 and after > 0:
                    log_ratios.append(math.log(after) - math.log(before))
                else:
                    exclusions["nonpositive"] += 1
        comparison = {"includedCases": len(differences), "excludedCases": excluded,
                      "signTest": sign_test(differences)}
        if metric in RESOURCES:
            try:
                ratio = math.exp(sum(log_ratios) / len(log_ratios)) if log_ratios else None
            except OverflowError as error:
                raise ValueError("Resource ratio exceeds finite range") from error
            scorer.require(ratio is None or ratio > 0, "Resource ratio below finite range")
            comparison.update(geometricMeanRatio=ratio, ratioIncludedCases=len(log_ratios),
                              ratioExcludedCases=len(cases) - len(log_ratios), ratioExclusions=exclusions)
        result[metric] = comparison
    return result


def analyze(cases, runs, adjudications=None):
    """Validate complete paired cells and return only aggregate/scored, claim-free data."""
    scorer.require(isinstance(cases, list) and bool(cases), "Cases must be a nonempty JSON array")
    scorer.require(isinstance(runs, list), "Runs must be a JSON array")
    by_id = {}
    for case in cases:
        scorer.require(isinstance(case, dict) and set(case) == {
            "id", "snapshotHash", "models", "settingsHash", "mustFind", "mustNotPost"}, "Invalid case fields")
        scorer.require(scorer.text(case["id"]) and case["id"] not in by_id, "Invalid/duplicate case identity")
        scorer.gold_labels(case)
        by_id[case["id"]] = case
    adjudications = {} if adjudications is None else adjudications
    scorer.require(isinstance(adjudications, dict) and set(adjudications) <= set(by_id), "Invalid per-case adjudications")
    cells, provenance, scored = {}, {}, []
    for run in runs:
        scorer.require(isinstance(run, dict) and scorer.text(run.get("caseId"))
                       and run["caseId"] in by_id, "Unknown run case")
        case = by_id[run["caseId"]]
        row = scorer.score(case, run, adjudications.get(case["id"]))
        key = (case["id"], run["arm"], run["repetition"])
        scorer.require(key not in cells, "Duplicate (caseId, arm, repetition)")
        cells[key] = run
        arm_key = (case["id"], run["arm"])
        identity = (run["rulebookHash"], run["templateHashes"])
        scorer.require(arm_key not in provenance or provenance[arm_key] == identity,
                       "Stale/mismatched within-arm rulebook/template provenance")
        provenance[arm_key] = identity
        row["verification"] = verification_counts(run["findings"])
        scored.append(row)
    summaries = []
    for case in cases:
        case_id = case["id"]
        repetitions = {key[2] for key in cells if key[0] == case_id}
        # Counting cells plus contiguity catches holes without allocating a huge range.
        paired = bool(repetitions) and len(repetitions) == max(repetitions)
        paired = paired and all((case_id, arm, rep) in cells for rep in repetitions for arm in ARMS)
        scorer.require(paired, "Missing paired run; supply an explicit failed outcome, never drop a cell")
        arms = {}
        for arm in ARMS:
            rows = [row for row in scored if row["caseId"] == case_id and row["arm"] == arm]
            findings = [finding for rep in repetitions for finding in cells[(case_id, arm, rep)]["findings"]]
            arms[arm] = summarize(rows, findings)
        reasons = []
        if len(repetitions) < MIN_PAIRS:
            reasons.append("fewer-than-six-pairs")
        if any(arm["missingQualityRuns"] for arm in arms.values()):
            reasons.append("failed-runs")
        if any(arm["unresolvedRuns"] for arm in arms.values()):
            reasons.append("unresolved-adjudication")
        differences = {}
        for metric in QUALITY + RESOURCES:
            if metric in RESOURCES:
                before, after = (arms[arm]["metrics"][metric]["median"] for arm in ARMS)
            else:
                before, after = (arms[arm][metric] for arm in ARMS)
            differences[metric] = after - before if before is not None and after is not None else None
        summaries.append({"caseId": case_id, "pairs": len(repetitions), "qualityReady": not reasons,
                          "readinessBlockers": reasons, "arms": arms, "differences": differences})
    return {"qualityReady": all(case["qualityReady"] for case in summaries),
            "mergeDecision": "not-assessed",
            "interpretation": "Readiness is not proof quality improved. Differences are candidate minus current; "
                              "sign-test wins favor higher recall or lower counts/resources. Cases, not runs, "
                              "are the independent units; p-values are unadjusted descriptive tests, not merge gates.",
            "cases": summaries, "runs": scored, "comparisons": comparisons(summaries)}


def selftest():
    """Synthetic good/bad references check the instrument, not model quality."""
    scorer.selftest()
    case, good, bad = copy.deepcopy(scorer.instrument_references())
    runs = []
    for repetition in range(1, MIN_PAIRS + 1):
        for arm, reference in (("current", bad), ("candidate", good)):
            run = copy.deepcopy(reference)
            run.update(arm=arm, repetition=repetition)
            runs.append(run)
    report = analyze([case], runs)
    scorer.require(report.get("qualityReady") is True, "Matrix selftest failed; refusing to score")
    summary = report["cases"][0]
    scorer.require(summary["differences"]["recall"] == 0.5
                   and summary["differences"]["projectedNoise"] == -MIN_PAIRS
                   and report["comparisons"]["recall"]["signTest"]["n"] == 1,
                   "Matrix selftest failed; refusing to score")
    runs[-1]["outcome"] = "failed"
    scorer.require(not analyze([case], runs)["qualityReady"], "Matrix selftest failed; refusing to score")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("selftest")
    command = commands.add_parser("analyze")
    command.add_argument("cases")
    command.add_argument("runs")
    command.add_argument("--adjudications")
    args = parser.parse_args(argv)
    selftest()
    if args.command == "selftest":
        result = {"selftest": "passed", "liveModelCalls": 0}
    else:
        result = analyze(scorer.load(args.cases), scorer.load(args.runs),
                         scorer.load(args.adjudications) if args.adjudications else None)
    print(json.dumps(result, indent=2, allow_nan=False))


if __name__ == "__main__":
    main()
