# Prompt-policy remediation execution ledger

Plan: [review-prompt-policy-remediation.md](review-prompt-policy-remediation.md)
Workspace: existing D:/pvt/repos/reviewforge checkout on main, explicitly selected by user.
Execution mode: inline primary work with a separate, disjoint verifier implementation task.

## Baseline commits

- 6f2f276 fix(review): verify suggestion proportionality independently
- 5cd4267 feat(review): configure suggested-fix comment visibility
- 9240675 docs(review): document suggestion policy and prompt audit
- 474a0d9 docs(plan): add prompt-policy remediation plan

All pre-existing changes committed before implementation. The known plan was force-added
without altering the local /plans/ exclude. No history rewrite or push.
Baseline restore, solution build, focused Core/Service tests and diff checks passed.

## Authorization

User authorized current-branch work, Conventional Commits, restore, build and focused tests.
No full-suite/coverage run, live-model evaluation, push or publication is authorized.

## Preflight rulings

- Use existing Unverified persistence status for insufficient-context; do not change enum ordinals or schema.
- Keep missing/unknown suggestion verdict compatibility and the publication toggle unchanged.
- Missing verifier context must not produce claim-only model verdicts; strict drafts fail visibly.
- Prompt-only and semantic fixture tests do not establish live-model accuracy.
- Version-bump each changed JSON pack; preserve stable IDs and activation.
- Some legacy verifier observation tests construct no anchor; update their fixtures to supply real
  context where they intend to test a model verdict rather than retaining claim-only verification.
- Existing snippetless dedupe behavior remains; no credential retention or line-number identities.

## Tasks

| Task | State | Evidence/review |
| --- | --- | --- |
| T-01 | done | bd57112; policy/schema tests passed; per-task source review approved |
| T-02 | done | bd57112; safe snippet/diff/identity tests passed; per-task review approved |
| T-03 | done | bd57112 + 0f97e48; scoped instructions/snapshot and four scope cases; review approved |
| T-04 | done | bd57112; bounded specification/fix/triage tests passed; review approved |
| T-05 | done | 0f97e48; general/performance qualifiers and versions passed; review approved |
| T-06 | done | 0f97e48; C#/TypeScript/Python qualifiers, sources and counterexamples; review approved |
| T-07 | done | 0f97e48; Angular/web qualifiers, sources and counterexamples; review approved |
| T-08 | done | 0f97e48; MongoDB/SQL qualifiers, sources and counterexamples; review approved |
| T-09 | done | 0f97e48; Bash/PowerShell qualifiers, sources and counterexamples; review approved |
| T-10 | done | 0f97e48; dependency/container/pipeline qualifiers and sources; review approved |
| T-11 | done | 0f97e48; effective-control policy and qualifier tests passed; review approved |
| T-12 | done | 9db8203; observed verifier RED/GREEN; separate reviewer approved with no findings |
| T-13 | done | 5d830e7; worker/API/UI/publication guards and SQLite roundtrips passed; final review approved |
| T-14 | implementation reviewed; release gates pending | 8c951fe plus documentation; final review approved; full coverage/cross-platform/live-model checks unrun |

## Task evidence and execution rulings

- T-12 implementer observed focused RED for missing-context/abstention behavior, then GREEN;
  separate fresh review approved the scoped verifier changes. Commit: 9db8203.
- Parent observed policy RED before production edits, then focused Core GREEN after applying
  primary-prompt and all pack corrections. The intentionally changed prompt snapshot was updated;
  constrained fix anti-injection wording remains explicit.
- Focused Service tests pass for incomplete strict drafts (including decision/publication denial
  and visible UI evidence), ordinary abstention retention, existing draft APIs and prose toggles.
- Focused SQLite observation/reopen tests pass with insufficient-context, context-unavailable and
  prompt-budget stored as existing Unverified status/reason; no schema or enum changes.
- Ruling: T-01..T-11 share the policy regression suite, so their RED and source-review batch is
  combined with explicit per-task review verdicts; files remain split by concern. Cost if wrong:
  a cross-pack omission, addressed by the complete audit mapping and final fresh review.
- T-01..T-11 received individual source-review approvals in the fresh combined review, with
  no implementation findings. Follow-up test/corpus gaps were addressed: direct guards for
  ts.type-assertion, ng.logic-in-template and mongo.no-projection; four concrete scope input
  cases; individually audited-rule benign/harmful pairs checked against the qualifier list.
- Latest solution build passed with no warnings/errors; focused Core, Service and SQLite
  checks passed after those additions. No full-suite/coverage or live-model result is claimed.
- Live model cases are labeled synthetic scenario cards, not an executed blind benchmark. The
  evaluation guide requires expanding stipulated facts into readable fixtures before assessing
  repository investigation and forbids feeding labels/expected answers as review instructions.

## Implementation commits and final review

- 9db8203 fix(verifier): abstain when review evidence is insufficient
- bd57112 fix(prompts): require evidence and bounded review scope
- 0f97e48 fix(rules): qualify pattern checks with concrete consequences
- 5d830e7 test(verifier): cover durable abstention and draft publication guards
- 8c951fe test(review): add audited policy evaluation cases
- Documentation/progress are committed separately after this record is finalized.

Fresh final whole-change review approved with no introduced correctness, security or regression
findings. T-13 was approved at source-review level. T-14's corpus/documentation closes the
prior inventory gaps, but is not a measured live-model or full release-verification result.
All authorized local build/focused checks passed. Do not mark the external release gates complete.

## Approved rulebook-exposure follow-up

User approved the recommended selective-lookup setup after the original remediation.
This supersedes T-01's retained ID/title index: only active pack names and versions are
appended automatically. Full rule definitions remain behind `GetRulebook`.
A small per-pass retrieved-pack set now rejects unread-pack findings before collector or
redetection/regression mutation; unknown-rule errors expose pack navigation, not a rule index.
No universal first-tool requirement, general tool-call tracking framework, extra stage,
separate model pass or configuration was added. Lookups use the existing agent-turn budget.
Reading the repository first and clean reviews without full-pack retrieval remain supported.
Override prompts keep the manifest/guard.
Focused RED/GREEN established the new manifest, retrieval and agent-recovery behavior.
Solution build passed without warnings/errors; focused Core and Service regressions passed,
including pack isolation, disabled/custom rules, memoization, dedupe, publication and auto-fix.
Live-model quality remains unmeasured; the original external release gates remain open.

## Verification gaps

Full-suite coverage and live-model evaluation are not run; they require separate authorization.
Cross-platform execution and deployment override inventory are outside local verification.
