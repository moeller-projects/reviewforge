# Review quality loop — execution ledger

## Agreed scope

Source: the plan confirmed in the current conversation. Preserve cleanup plan 09c's publication policy. Add measurement/provenance foundations before changing prompts; remember `wontFix`/`byDesign` thread decisions with a materially-new-evidence exception. Keep style-rule evidence guards and ordinary treatment of `shortcut:` comments. Initial evaluation has two arms (current/candidate), with blinded human adjudication, not an LLM judge. Dashboard-rejection suppression and lean/minimal-review experiments are deferred.

## Workspace and integration

- Branch: `feat/review-quality-loop` in the existing harness-owned linked worktree.
- Original head: `18ed5c2f`; fetched `origin/main` and fast-forwarded to `7c94ea53f564313bdb707c03bb011b36d41934c9` without creating a commit.
- Upstream removes drained legacy pushed-fix recovery. No change invalidates the agreed publication, comparison or evaluation design.
- Implementation was initially kept uncommitted. The follow-ups authorized final restore/build/all tests, then small Conventional Commits, branch publication and a PR. Live provider experiments and production database queries still require separate authorization.

## Tasks

| Task | State | Evidence / remaining gate |
| --- | --- | --- |
| Reassess after origin/main integration | Source-reviewed | Agreed plan remains applicable; 09b/09c remain separate work |
| Read-only per-rule decision report | Implemented; tests passed | Latest effective decisions; missing decisions mean Pending; aggregate-only output |
| Full-definition rulebook identity | Implemented; tests passed | Full definitions/activation in canonical JSON; field/order/delimiter regressions |
| Offline scorer and paired analysis | Implemented; tests/selftests passed | Exact matches/blinded adjudication; paired provenance, failures, coverage, medians, positive ratios and case-level sign tests |
| Frozen executable corpus and draft runner | Implemented; tests passed | Python source oracles and real draft-pipeline integration; fake PR/Git ports, fresh SQLite/checkouts, filtered exports; no live calls |
| Decision-status plumbing | Implemented; tests passed | ADO/domain statuses; protected triage, resolve commands/collection/discovery and reply/recovery status writes |
| Decision-aware semantic comparison | Candidate implemented; tests passed | Open and decision discussions with symbolic statuses; repeated claims suppressed, new impact/uncertainty preserved; known decision keys reach comparison while Fixed/Closed regressions retain their established path |
| Finding presentation | Candidate implemented; tests passed | Case-insensitive action labels and metadata footers on ordinary and deterministic-suggestion comments |
| Evidence/workload and root-cause prompts | Candidate implemented; tests passed | Concrete case, impact and evidenced load; triage caller inspection and single-file fix bounds |
| Verifier rule context | Candidate implemented; tests passed | Original RuleBook snapshot, trusted rule text outside claim data, complete-section budget and explicit missing-rule reason; performance rule exclusions remain intact |

## Rulings

- Start with a dependency-free offline developer tool, outside the service and Core: it can analyze an explicitly supplied SQLite copy and structured benchmark outputs without provider credentials or production writes. This is scorer/report scaffolding, not a claim that the live harness exists.
- Exact matching includes the complete claim and location, not only path/rule/range. New wording remains unmatched until human adjudication; expected labels are never supplied to a model by this tool.
- No deployment database was supplied. Implement the report and synthetic tests; do not infer acceptance rates or discover local credential/database paths.
- Corrected the earlier over-broad gate after the user's explicit instruction to implement candidates immediately: write candidate code/templates now, uncommitted. Empirical comparison remains merge-readiness evidence, not a prerequisite to creating the candidate needed for that comparison. Publication policy and the clarified exclusions remain unchanged.
- The existing service test project hosts the driver instead of adding a production endpoint/engine or a new executable assembly. Only the draft pipeline is allowed, and fake external ports reject evidence of any attempted PR/Git writes.
- A runner request file lives outside the otherwise empty per-run work directory; inner pipeline timeout is bounded below the outer process timeout. Invalid/missing captures withhold analyzer-ready runs.json instead of fabricating provenance or silently shrinking the matrix.
- Newly authoritative decision statuses must also survive pending Resolve reply/recovery reconciliation. Preserve later human decisions while recording observed historical replies. Legacy suggestion replies select an actual live thread, not an earlier decided thread with the same key.
- Fresh source review found that provider-prefixed model names could be double-prefixed in Python provenance after actual paid calls. Normalize matching prefixes for both model tiers and reject mismatched/nested prefixes before any execution or output creation; offline regressions pass.
- Same-key claims tied to a decision must reach normal validation/verification/comparison; exclude decision-only keys from prior suppression, but retain keys also belonging to Fixed/Closed threads so their established regression path still operates. Fresh source review caught the mixed-history edge case; full execute/validate/verify/compare/triage/publish tests now cover both reopening and duplicate suppression without touching decisions. Intra-run dedupe remains intact.
- Capture the original composed rulebook once rather than re-reading operator override files during verification. Rule text counts against the complete candidate budget; missing captured rules are explicit Unverified skips (and retain existing strict-draft failure behavior).
- Keep the existing generic finding-tool schema description: the candidate's three-part/impact guidance lives in the review prompt, so fixed-settings provenance is not unintentionally changed. Verification template provenance now includes all embedded verifier fragments, not just its system text.
- No JSON rule-pack exclusions were removed: the clarified plan retained those guards and deferred lean/boundary experiments. The concrete-case, workload and root-cause candidates are system-prompt changes plus full rule-context plumbing.

## Verification

Git fetch/fast-forward and source inspection performed. A fresh read-only reviewer approved this foundation slice with no concrete correctness, security or data-integrity findings. The reviewer also ran no tests, builds, tools/selftests, deployment queries or live evaluations.

Tests were written before the corresponding implementation, with execution deliberately deferred until the end as requested. Final verification on this Windows checkout passed:

- `dotnet restore` — exit 0.
- `dotnet build --no-restore` — exit 0, no warnings/errors.
- `dotnet test --no-build --no-restore -p:CollectCoverage=true` — exit 0 across the full solution; all production line-coverage gates remain at or above 95%.
- `python -m unittest discover -s tools/review-quality -p 'test_*.py'` — exit 0.
- `python tools/review-quality/quality_score.py selftest` and `python tools/review-quality/quality_matrix.py selftest` — exit 0, no live model calls.
- `eval "$(fnm env --shell bash)"; fnm use default; node --test tests/ReviewForge.Service.Tests/*.test.mjs` — exit 0 under the installed default Node v26.13.1. No Yarn dependencies/manifest exist in this repository; no package installation was needed.

Logs are under ignored `artifacts/review-quality/`. Initial verification exposed a missing test namespace import (fixed), Git Bash conversion of `/p:` (use `-p:`), and an unsourced fnm Node environment (initialized). The final commands above ran after the code fixes.

No live model or deployment-data result is claimed. The driver captures effective settings/tool schemas, rulebook/template hashes and usage; provider serving-version guarantees, cross-platform runs and empirical quality still need separate evidence.

## Final candidate verification

After the candidate changes and the mixed decision/Fixed-history fix, restore and build passed with no warnings/errors. The entire .NET coverage suite, Python suite and scorer/matrix selftests, and JavaScript suite under fnm-managed Node all passed again. Production line-coverage gates remain at or above 95% on this Windows run. Latest logs are `artifacts/review-quality/candidate-*.log`. No live provider calls or deployment queries were made.

## Resume point

Retained candidates are implemented and tested against integration base `7c94ea53f564313bdb707c03bb011b36d41934c9`, ready for publication as focused Conventional Commits on `feat/review-quality-loop`. Keep the PR in draft pending separately authorized live current/candidate comparison and blinded adjudication. Writing the candidates is complete; empirical review-quality improvement is not established by scripted tests. Publication policy, rule-pack evidence guards, sandbox restrictions and clarified exclusions remain unchanged.
