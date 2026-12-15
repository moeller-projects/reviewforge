# Review quality loop — execution ledger

## Agreed scope

Source: the plan confirmed in the current conversation. Preserve cleanup plan 09c's publication policy. Add measurement/provenance foundations before changing prompts; remember `wontFix`/`byDesign` thread decisions with a materially-new-evidence exception. Keep style-rule evidence guards and ordinary treatment of `shortcut:` comments. Initial evaluation has two arms (current/candidate), with blinded human adjudication, not an LLM judge. Dashboard-rejection suppression and minimal-review experiments remain deferred. The lean pack was initially deferred, then brought into scope explicitly. The user subsequently selected always-on activation rather than a repository marker.

## Workspace and integration

- Initial branch: `feat/review-quality-loop` in the existing harness-owned linked worktree. Lean publication uses the new `feat/always-on-lean-rules` branch, based on freshly fetched `origin/main` at `f2dd8aa8`.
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
| Always-on lean pack | Implemented; tests passed | Additive embedded pack without a marker requirement; low-severity evidence-based reuse/platform/generality rules; DI/test/configuration and accessibility/safety exemptions |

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
- The initial implementation removed no JSON rule-pack exclusions: clarification retained those guards and deferred section 5 experiments. The current follow-up adds the requested lean pack with the user's always-on activation choice; existing packs and their guards remain unchanged, and boundary/minimal-review experiments remain deferred.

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

## Remaining scope after adding lean

Cross-checked against the original proposal and the confirmed clarification decisions:

| Item | Disposition |
| --- | --- |
| Dashboard-rejection memory/suppression (§3.3) | Deferred; initial memory covers PR-thread decisions only |
| LLM judge (§4) | Deferred; unmatched findings use blinded human adjudication |
| Minimal-review/third arm (§5.2) | Deferred; this lean pack is additive and does not replace the rulebook or relax lookup/ID guards |
| Extra boundary-probing wording (§5.3) | Deferred; existing logic-defect evidence requirements stay intact |
| Style-rule retain/rewrite/disable comparison (§3.6), further independent-prompt caveat removal (§3.5) | Measurement outstanding; no existing guard was removed |
| Separate structured impact field (§3.4), `Intended` Resolve verdict (§3.8) | Optional proposals not included in the confirmed implementation scope |
| Live provider runs, production decision statistics and historical-PR gold cases (§§3.1/4) | Evidence outstanding; needs separate provider/data/content authorization and curation |
| Severity floor, public withheld-finding/Nice-to-have summary lists (§3.2) | Excluded, not merely delayed; preserve 09c |
| Deleting style evidence guards (§3.6), special `shortcut:` immunity or marker/debt reporting (§3.7) | Excluded by the clarified choices |

## Lean follow-up verification

The original marker-gated candidate had observed RED/GREEN composition and real draft-pipeline tests. The user then changed activation to always-on. Tests and documentation now reflect default availability, unchanged pack-retrieval guards and marker-independent provenance. The pack uses the existing embedded-resource/Always path; no production C# logic, option or pipeline stage is added. Fresh restore and full build passed without warnings/errors. The entire .NET suite and its production line-coverage gates at or above 95%, Python suite and scorer/matrix selftests, and JavaScript suite under fnm-managed Node all passed on this Windows checkout. Logs: `artifacts/review-quality/lean-publication-*.log`. No live provider or production database access was performed; model-quality benefit remains unmeasured.

## Resume point

The original retained candidates were implemented against integration base `7c94ea53f564313bdb707c03bb011b36d41934c9` and published as focused Conventional Commits. This lean follow-up is on `feat/always-on-lean-rules`, branched from `origin/main` at `f2dd8aa8`; small Conventional Commits, branch publication and a new PR are explicitly authorized. Empirical review-quality improvement is not established by scripted tests. Obtain separate authorization for live comparison and blinded adjudication before claiming an improvement; publication policy, existing rule guards and sandbox restrictions remain unchanged.
