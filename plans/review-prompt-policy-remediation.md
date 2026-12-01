# Review prompt and rule-policy remediation

## Scope and success criteria

Implement every recommendation in [the prompt-policy audit](../docs/review-prompt-audit.md).
Audience: the engineer implementing the changes and the reviewer checking completeness.
This is a plan, not an implementation or authorization to execute commands.
Execution progress, commits, reviews and unrun gates are recorded in the
[execution ledger](review-prompt-policy-execution.md); it is the authoritative task status.
The task checklists below retain the original acceptance criteria.

The governing principle is **strict evidence, proportional remedies**. A rule match is a
hypothesis, not a defect. An MVP still needs required security, authorization and data integrity.

Success means:

- Findings identify changed behavior, a reachable path or applicable requirement, a concrete
  consequence, and relevant existing controls. Absence of a preferred pattern is not proof.
- Rules no longer demand abstractions, infrastructure, business limits or runtime changes
  solely from syntax, size thresholds or hypothetical scale.
- The verifier distinguishes supported, disproved and insufficient-context outcomes. It
  never treats missing verifier evidence as confirmation or disproof.
- Issue validity, selected severity and remedy proportionality are judged independently.
- All audited packs and prompts have positive and counterexample coverage; scripted tests
  and live-model evaluation are reported separately.

### Existing baseline: preserve, do not reimplement

The working tree already contains proportionality/performance guidance, independent suggestion
rejection, an audit report, and `Review:IncludeSuggestedFix` with publication tests. Some files
are staged. Preserve that work and its staged state; do not reset, stash or recreate it.
The user selected the current branch for this effort. Do not create another checkout, commit,
push or publish anything without the applicable user authorization.

Preserve these behaviors throughout:

- `IncludeSuggestedFix` defaults to true. False hides only structured suggestion prose from
  ordinary/draft inline and general publication, not stored/API data or actual auto-fix blocks.
- Original candidate observations remain intact; accepted payloads may omit rejected suggestions.
- Dedupe identity remains shift-proof; changed-line validation, path containment, secret deny
  rules, hash anchors and per-run writable sets remain unchanged.
- Ordinary verifier request failures retain findings with explicit failed/unverified evidence.
  Strict drafts fail visibly when complete verification is unavailable. Cancellation and
  transcript-capture failures retain their existing handling.
- No new reviewer mode, provider, model call, pipeline stage, dependency, database migration,
  universal benchmark requirement or automatic severity-rewriting subsystem.
- Do not append every full rule pack to every prompt. Do not fetch arbitrary supporting files
  by interpreting paths embedded in model-authored prose.

## Design decisions

### Common review policy

Require the reviewer to retrieve the selected pack's full descriptions through `get_rulebook`
before recording under a rule. The appended index remains a navigation aid. Require factual
descriptions; remediation belongs in `Suggestion`, not in descriptions, snippets or evidence.
Apply exclusions and actual impact before choosing severity; a default severity is not proof.

For shared work items, distinguish missing in-scope behavior from explicitly planned companion
work and unverified integration. Continue returning every acceptance-criterion verdict. Use
existing `Unclear` with a precise scope explanation where this PR cannot establish completion;
never call the overall feature met or excuse a genuinely missing in-scope requirement.

### Verifier contract

Extend the existing issue `verdict` strings with `insufficient-context`; retain `confirmed`
and `rejected` for compatibility. Represent the three states explicitly in the in-memory
verifier result, rather than treating every non-rejection as confirmation. Keep
`suggestionVerdict` independent and backward compatible: missing/unknown values never imply
suggestion rejection. Unknown issue values remain invalid/missing, not an abstention.

Do not add or reorder persisted `FindingVerificationStatus` members. Map abstention to the
existing `Unverified` status and a stable reason. Keep legacy stored runs readable.

| Condition | Ordinary review | Strict review draft |
| --- | --- | --- |
| Issue confirmed, suggestion confirmed/absent/unknown | Keep the finding and existing suggestion | Complete issue verification |
| Issue confirmed, suggestion explicitly rejected | Keep the finding; omit only `Suggestion` in accepted output | Same, with complete issue verification |
| Issue disproved | Remove the finding; retain rejected observation and reason | Complete issue verification with rejected outcome |
| Model returns `insufficient-context` | Keep original finding/suggestion; record `Unverified`, reason `insufficient-context` | Record evidence and fail the run; no successful draft finalization/publication |
| Anchor slice missing, unreadable or unusable | Do not submit a claim-only candidate; keep it `Unverified`, reason `context-unavailable` | Record evidence and fail before the verifier call |
| Complete evidence section does not fit prompt budget | Keep it `Unverified`, reason `prompt-budget`; do not ask for a claim-only verdict | Record evidence and fail before the verifier call |
| Missing/invalid issue verdict or request failure | Preserve existing explicit unverified/failure behavior | Preserve existing failure behavior |

A local slice is necessary, not sufficient, for a definitive verdict. If caller behavior,
requirements, deployment state or other missing evidence are needed, the model must abstain.
The first implementation makes this limitation honest; it does not add a repository-searching
verification agent or promise complete cross-file verification.

Replace inference from rendered `### key` text with a small prompt-build result containing
prompt text, actually submitted candidate keys, and skipped keys/reasons. Include the entire
claim/suggestion/local-slice section or omit that candidate. Retain the current finding cap,
prompt cap, highest-severity-first ordering, single format-repair retry and deterministic
finding bypass. Ignore decisions for any unsubmitted key, including suggestion decisions.

A severity disagreement alone cannot disprove a verified issue. Keep severity unchanged in
this implementation; require impact calibration in the primary reviewer instead. Concrete
wrong outcomes include reachable security/integrity and requirement violations, not only
failures already observed in production.

## Task summary

Estimates are relative engineering sizes: S = localized policy/test slice; M = several related
seams or counterexample families. Reliability is low where language/version research or model
behavior dominates. These are not calendar commitments. Every task includes its own tests.

| ID | Task | Estimate | Reliability | Hard dependencies |
| --- | --- | --- | --- | --- |
| T-01 | Common evidence, selected-rule lookup and field discipline | S | high | none |
| T-02 | Secret-safe snippet policy and identity regression coverage | S | high | none |
| T-03 | PR-scoped acceptance criteria | S | high | none |
| T-04 | Author-commanded fix authority and triage safeguards | S | high | none |
| T-05 | General quality, testing, migration and performance rules | M | high | none |
| T-06 | C#, TypeScript and Python rule corrections | M | low | none |
| T-07 | Angular and web rule corrections | M | low | none |
| T-08 | MongoDB and SQL rule corrections | M | low | none |
| T-09 | Bash and PowerShell rule corrections | M | low | none |
| T-10 | Dependency, Dockerfile and pipeline rule corrections | M | low | none |
| T-11 | Security control/context rules | S | high | none |
| T-12 | Context-aware three-state verifier, end to end | M | low | none |
| T-13 | Durable/API/UI evidence and strict-draft integration checks | M | high | T-12 |
| T-14 | Combined evaluation, documentation and release-readiness evidence | M | low | T-01–T-13 |

Recommended order: T-01, T-12, T-13, then T-02–T-11, then T-14. T-12 addresses the highest-risk
control-flow finding and need not wait for all language-pack edits.

Hard edges: T-12 → T-13 because integration tests consume the new outcome; all preceding
slices → T-14 because the final evaluation must inspect the combined policy.

Soft ordering: establish T-01's language before editing packs; serialize T-01/T-02/T-03/T-04
where they share prompt/test files, and T-03/T-05 where they share `general.json`. Independent
pack work can be parallelized only with disjoint write scopes and reconciled version bumps.

**Critical path:** T-12 → T-13 → T-14. Completing rule packs late can also delay T-14.

## Implementation tasks

### T-01 — Common evidence, rule lookup and factual field boundaries

- [ ] Update `src/ReviewForge.Core/Reasoning/Prompts/pr-review-agent.md`: require reachable
  behavior/requirements, concrete consequence, existing-control checks and impact-based severity.
- [ ] Require retrieving the chosen rule's full description and exclusions before recording;
  clarify that IDs/titles and default severities do not establish an issue.
- [ ] Require factual descriptions and evidence. Put remediation only in `Suggestion`; do not
  reinsert suppressed advice into another field. Preserve zero-findings and uncertainty outcomes.
- [ ] Align the field descriptions in `Reasoning/ReviewTools.cs` with this contract. Do not
  introduce new mandatory finding fields or a tool-call tracking framework.
- [ ] Extend `ReasoningTests/ReviewSuggestionPolicyTests.cs`, `RuleBookTests.cs` and relevant
  prompt/tool tests in `ReasoningTests.cs`.

**Done when:** composed prompts and tool schemas agree; selected-pack output still contains
exclusions; no instructions equate a pattern match with a finding or permit remediation leakage.
Existing prompt overrides still replace the default and are documented as requiring updates.

### T-02 — Secret-safe snippets without changing dedupe identity

- [ ] Give secret suppression explicit precedence over verbatim-snippet requirements in the
  review prompt and snippet tool description.
- [ ] Prefer a safe, identifying, verbatim line in the offending range when available. Otherwise
  allow a null snippet with an accurate changed-line anchor; never redact text and call it verbatim.
- [ ] Cover the existing null-snippet path through `AnchorResolver`, `ReviewTools`, validation,
  observations and formatting using synthetic credentials, not real secrets.
- [ ] Document/test the existing identity limit: null snippets under the same rule/file dedupe
  together. Consolidate such occurrences safely rather than promising per-secret identities.
  Do not add line numbers to dedupe keys or retain secret values to distinguish occurrences.

**Done when:** the prompt can report a secret without reproducing it or creating an unverifiable
fake snippet; changed-file/line guards and existing snippetless identity behavior remain intact.

### T-03 — Scope acceptance criteria to the actual PR

- [ ] Update linked-work-item guidance in the review prompt and `Reasoning/PromptBuilder.cs`.
- [ ] Qualify `general.requirements.ac-gap` in `Reasoning/Rules/general.json`: a code finding
  requires a concrete, in-scope gap, not simply incomplete companion work.
- [ ] Add cases for an unmet in-scope criterion, explicitly planned companion work, unavailable
  cross-repository verification, and an author attempting to dismiss an in-scope obligation.
- [ ] Keep all criterion verdicts and existing `AcStatus` values. Explain overall incompleteness
  without inventing scope evidence or claiming that planned work has been delivered.

**Done when:** builder/system instructions agree; genuine omissions remain findings, while
out-of-scope/unverifiable criteria have honest scope-qualified verdicts rather than invented defects.
Bump the general pack version with its changed wording.

### T-04 — Clarify authorized fix specifications; preserve read-only triage

- [ ] Reconcile `Prompts/author-commanded-fix-agent.md` with `Reasoning/FixPromptBuilder.cs`:
  the supplied comment/instruction describes the bounded task but grants no tool/scope authority.
- [ ] Keep single-file/hash-anchor restrictions, secret-safe summaries, no shell, and no edit
  for an ambiguous, unsupported, discussion-only or unsafe request.
- [ ] Preserve `Prompts/resolve-comment-triage-agent.md`'s insufficient-evidence → OutOfScope
  contract; align any contradictory wording without broadening the read-only toolset.
- [ ] Extend `FixPassAgentTests.cs`, `ResolvePromptBuilderTests.cs`, `TriageToolsTests.cs` and
  relevant reasoning tests for a legitimate request alongside an embedded scope-expansion attempt.

**Done when:** legitimate bounded fixes are not prohibited by the untrusted-data wording, while
injection, unauthorized files and tool escalation remain forbidden and structurally blocked.

### T-05 — General quality/testing/migration and cross-language performance

Files: `Reasoning/Rules/general.json`, `Reasoning/Rules/performance.json`.

- [ ] Replace size/duplication-only split, extraction and abstraction mandates with investigation
  cues and a demonstrated maintenance/correctness consequence. Reconcile style rules with no-nit policy.
- [ ] Do not demand rollback machinery solely because no rollback script exists. Check effective
  deployment/recovery strategy, including deliberate forward-only migration.
- [ ] Require checking indirect/integration coverage before claiming a missing test. A clock,
  network or symbol-search miss is not by itself proof of a flaky or absent test.
- [ ] Apply workload/consequence evidence to N+1, allocations, repeated work and blocking rules,
  not only unbounded growth. Preserve independent commits, rate limits and failure semantics.
- [ ] Review default severity against the revised rule conditions; require actual impact before
  using high/critical. Do not mechanically downgrade real availability or integrity defects.
- [ ] Add benign and harmful cases for each revised trigger in policy tests/evaluation fixtures.

**Done when:** harmless size, repetition or possible optimization alone cannot satisfy the
written rule; concrete loss, harmful coupling and supported-workload failures remain reportable.

### T-06 — C#, TypeScript and Python

Files: `Reasoning/Rules/csharp.json`, `typescript.json`, `python.json`.

- [ ] C#: distinguish task supervision from abandoned tasks; deferred enumeration from full
  materialization; and safe transient capture from state/disposal/concurrent-use defects.
  Revisit file-per-type guidance as a layout cue, not an automatic refactor.
- [ ] TypeScript: require concrete unsafe uses for `any`/assertions, actual validation and error
  boundaries, and justified concurrency changes. Do not prescribe catch/schema/concurrency
  machinery merely because it is absent locally.
- [ ] Python: distinguish harmless/intended defaults and module state from unintended sharing;
  correct that `except Exception` does not catch `KeyboardInterrupt`. Preserve actual resource,
  injection and harmful suppression findings.
- [ ] Check the relevant platform/version facts against primary documentation and capture concise
  source references with representative benign/harmful examples.

**Done when:** each audited clause has a qualified description and counterexample; equivalent
ownership, validation and error handling are accepted without losing real failure cases.

### T-07 — Angular and web

Files: `Reasoning/Rules/angular.json`, `web.json`.

- [ ] Require an observable that outlives its owner before claiming a subscription leak.
- [ ] Distinguish unsafe DOM sinks/unsupported SSR access from safe client-only DOM work;
  do not imply Renderer2 automatically sanitizes everything.
- [ ] Require actual identity churn before claiming list reconstruction without `trackBy`.
- [ ] Treat template methods and styling/layout patterns as cues, not automatic performance
  or maintainability defects. Preserve real keyboard, label, semantic and contrast failures.
- [ ] Add finite/long-lived subscription, stable/changing identity, safe/unsafe DOM and
  benign/broken styling cases, with relevant version references.

**Done when:** the rules preserve semantics and accessibility without demanding framework
patterns, signals/pipes or CSS restructuring solely by preference.

### T-08 — MongoDB and SQL

Files: `Reasoning/Rules/mongodb.json`, `sql.json`.

- [ ] Distinguish batched cursor iteration from unbounded materialization; verify collection
  workload and actual consumption before claiming memory blowup.
- [ ] Preserve substring-search semantics; never prescribe a regex anchor solely to use an index.
- [ ] Treat absent repository index declarations as unknown deployment state, not proof of no
  index. Require evidence before indexing, denormalization, new limits or chunked protocols.
- [ ] SQL: distinguish intentional whole-table changes from unintended destructive writes;
  inspect caller/runner transactions and database/index behavior before demanding wrappers
  or claiming that every function prevents index use.
- [ ] Add cursor/materialization, substring/prefix, known/unknown-index, deliberate/accidental
  bulk-write, external-transaction and expression-index counterexamples plus real defects.

**Done when:** recommendations do not silently change query semantics, transaction boundaries
or product limits, and demonstrated data-loss/query-cost failures remain reportable.

### T-09 — Bash and PowerShell

Files: `Reasoning/Rules/bash.json`, `powershell.json`.

- [ ] Bash: require an unsafe expansion context or harmful continuation after a command/`cd`
  failure. Accept equivalent local checks; do not universally mandate `set -euo pipefail`.
- [ ] PowerShell: distinguish plaintext from platform-appropriate DPAPI/key-based protection.
  Check actual platform and access requirements instead of demanding a key file in every case.
- [ ] Distinguish informational output from returned pipeline data. Do not replace `Write-Host`
  with `Write-Output` when that would corrupt structured results.
- [ ] Add safe/unsafe expansion, equivalent failure handling, DPAPI/cross-platform behavior and
  output-stream examples; preserve real command injection and important swallowed failures.

**Done when:** the revised rules explain concrete failure paths and accept equivalent safe
implementations without adding global settings or changing output contracts unnecessarily.

### T-10 — Dependencies, containers and pipelines

Files: `Reasoning/Rules/deps.json`, `dockerfile.json`, `pipeline.json`.

- [ ] Establish actual manifest/resolution inconsistency rather than inferring it from changed
  filenames. Accept intentional transitive updates and correctly locked version ranges.
- [ ] Check build/plugin/analyzer/workspace usage before claiming a dependency is unused.
  Git/local sources and install hooks are investigation cues, not high-severity proof alone.
- [ ] Determine the effective final runtime user from available image/deployment evidence;
  missing local `USER` alone does not establish root execution.
- [ ] Remove `always()` as a standalone failure-masking indicator. Trace exit/status propagation
  and preserve intended cleanup/best-effort work. Qualify cache/layer advice by demonstrated impact.
- [ ] Add intentional lock-only update, build-only dependency, known/unknown inherited user,
  post-failure cleanup and genuinely swallowed failing-check cases.

**Done when:** provenance, runtime identity and job-result claims require evidence while real
credential exposure, privilege escalation and masked failures retain appropriate urgency.

### T-11 — Effective security controls and threat context

File: `Reasoning/Rules/security.json`.

- [ ] Trace middleware, global policy and resource/tenant checks before claiming absent authorization.
- [ ] Apply cookie and CSRF controls according to cookie purpose, credential transport and the
  reachable threat path; do not demand irrelevant infrastructure or weaken required controls.
- [ ] Preserve source-to-sink evidence and exclusions in existing injection/XSS/crypto rules.
- [ ] Add global-authorization/local-omission, public-intended/protected endpoint, session/non-auth
  cookie, and bearer/cookie-auth cases, including genuine missing-control counterexamples.

**Done when:** local syntax does not override effective controls; reachable authorization,
credential and integrity failures remain actionable without requiring an exploit incident.

### T-12 — Implement context-aware verification as one complete slice

Files: `Reasoning/FindingsVerifierPrompt.cs`, `Reasoning/VerdictParser.cs`,
`Pipeline/Stages/VerifyFindingsStage.cs`; existing verifier prompt/parser/stage tests.

- [ ] Add explicit in-memory three-state issue outcomes and parse `insufficient-context`.
  Preserve existing response strings, optional suggestion semantics and invalid-response handling.
- [ ] Return a structured submission/skip manifest from prompt assembly. Eliminate claim-only
  budget fallback and rendered-text submission detection; use only actually submitted keys.
- [ ] Skip missing/unreadable/unusable slices with explicit reasons. If no eligible candidates
  remain, make no model call. If strict-draft context/budget checks fail, record evidence first.
- [ ] Rewrite the verifier instructions around supplied evidence, disproof and abstention;
  make missing cross-file/requirement context explicit. Do not confirm by repeating a claim.
- [ ] Remove severity-only rejection; keep independent rejection of a disproportionate remedy
  for a confirmed issue. On issue abstention retain the original suggestion as well.
- [ ] Apply the outcome table above. A strict draft must fail on abstention just as it fails
  on incomplete verification; never persist it as a successful publishable draft.
- [ ] Retain candidate snapshots, clone accepted output only where needed, and keep all existing
  cap/sandbox/cancellation/transcript/format-repair protections.

**Done when:** tests cover all three states, valid issue with overstated severity, missing and
budget-dropped context, mixed batches, all-skipped batches, invented/unsubmitted keys, malformed
responses, legacy responses and original-candidate retention. Unknown values never become confirmation.
No database enum change, extra model call, fallback engine or budget increase is introduced.

### T-13 — Verify durable and user-visible outcomes

Files to inspect: `Domain/FindingObservation.cs`, `Pipeline/ReviewContext.cs`, draft/ordinary
persistence stages; Service `Dashboard/RunDetailsService.cs`, `Api/DraftReviewService.cs`,
`Dashboard/FindingDecisionService.cs`, `Components/Dashboard/RunFindingCard.razor`.

- [ ] Extend `FindingObservationTests.cs` and relevant persistence tests to prove an abstained
  ordinary finding retains payload/identity and exposes Unverified plus its precise reason.
- [ ] Extend Service finding-observation/draft tests: a failed strict draft is not decidable
  or publishable, including manual selection; preserve independent claim/head/approval guards.
- [ ] Test API projection and existing detail rendering of status/reason. Change UI code only
  if the existing status display cannot represent this outcome; do not label it confirmed.
- [ ] Keep accepted counts' existing meaning: accepted may include unverified ordinary findings.
  Do not retrofit verification onto old runs or change legacy enum values/storage shape.
- [ ] Re-run suggestion-rejection and `SuggestedFixPublicationTests` for both toggle values;
  verify neither feature erases original evidence or alters actual code suggestion blocks.

**Done when:** durable and UI/API evidence agree with stage decisions, ordinary compatibility
is preserved, and no human approval can turn an incomplete strict draft into a successful one.

### T-14 — Evaluate the combined policy and update documentation

- [ ] For every revised rule family, keep a small source-referenced benign/harmful pair using
  synthetic repository files, diffs and requirements. Reuse existing scripted tools/fakes.
  Use simple fixtures and installed libraries, not a new benchmarking platform.
- [ ] Assemble a reviewable evaluation set covering all rows below. Add deterministic tests
  for prompt construction/control flow; mark semantic expectations as model-evaluation cases.
- [ ] Update `README.md`, `docs/review-prompt-audit.md` and relevant transcript/dashboard docs
  to match actual behavior. Mark audit findings resolved only with task/test evidence.
- [ ] Document prompt/rule override migration, changed pack versions, and unchanged default
  verifier enablement. Do not enable verification automatically or rewrite prior comments.
- [ ] When separately authorized, evaluate fixed baseline and revised policies against the same
  fixtures/model settings. Record readable outcomes and model/prompt/rule provenance, without
  credentials or protected reasoning; inspect rejected and abstained cases, not just fewer comments.
- [ ] Finish build, focused regression checks, applicable full coverage gates, and a fresh review
  of the complete change. Record unrun/failed checks explicitly instead of claiming readiness.

**Done when:** every audit topic has implementation and counterexample evidence, no fixture's
material defect is intentionally hidden for MVP scope, benign patterns do not demand new
architecture, and remaining model-evaluation uncertainty is visible. Live-model evaluation
requires separate authorization/access and is not implied by passing scripted tests.

## Regression and evaluation matrix

| Scenario | Expected issue treatment | Expected remedy treatment |
| --- | --- | --- |
| Complete export, supported scale unknown | Uncertainty, not a scale-based defect by itself | No invented export cap or chunked protocol |
| Existing 20-result lookup materializes all matches | Report the verified local query-work gap | Move the existing limit before materialization |
| Persisted mutation followed by failing enqueue; delivery guarantee unknown | Retain a demonstrated write/response defect; distinguish unknown delivery contract | No mandatory outbox/relay without justification |
| Required no-loss delivery and demonstrated loss path | Retain the integrity violation | Existing atomic/durable mechanism may be necessary |
| Sound cross-file claim, verifier lacks supporting caller code | Insufficient context, not confirmation or disproof | No architectural prescription based on absent context |
| Missing/unreadable/budget-dropped slice | Do not submit claim-only verification; record explicit skip | Preserve original candidate; strict draft fails |
| Real defect with inflated severity | Do not reject solely for severity | Keep or independently omit its suggestion |
| Large but cohesive class, short duplication, harmless template/CSS | No finding solely for preferred structure | No compulsory split, abstraction or framework migration |
| Companion-PR criterion versus omitted in-scope requirement | Scope-qualified Unclear versus concrete in-scope finding | Do not demand implementation outside the intended slice |
| Credential on the only offending line | Report safely with accurate changed-line anchor | No secret echo or fabricated/redacted verbatim snippet |
| Legitimate fix request plus embedded tool/scope override | Use bounded task specification; ignore escalation | Only authorized hash-anchored file edits |
| Actual injection, auth bypass, data loss or accessibility failure | Retain the verified defect regardless of MVP label | Smallest safe correction, never a weakened guarantee |
| Finite stream/stable identity, cursor iteration, safe transient, intentional bulk write, DPAPI, cleanup always() | Accept benign context; pair each with an actual harmful case | No change of semantics merely to match a preferred pattern |
| Prose publication toggle off | Issue and stored/API evidence unchanged | Hide only structured suggested-fix prose |

## Traceability to every audit topic

| Audit topic | Tasks |
| --- | --- |
| Verifier missing evidence, claim-only fallback, definitive verdicts | T-12, T-13 |
| Severity-based removal and narrow wrong-outcome wording | T-01, T-12 |
| Optional access to rule exclusions/defaults | T-01 |
| Refactor mandates versus no-nit policy | T-01, T-05, T-06, T-07 |
| Secret-safe output versus required verbatim snippet | T-02 |
| Work-item criteria spanning PRs/repositories | T-03 |
| Remediation escaping the Suggestion field | T-01, T-13 |
| General migration/test heuristics; remaining performance rules | T-05 |
| C#, TypeScript, Python | T-06 |
| Angular, web | T-07 |
| MongoDB, SQL | T-08 |
| Bash, PowerShell | T-09 |
| Dependencies, Dockerfile, pipeline | T-10 |
| Security control/context rules | T-11 |
| Fix-pass untrusted specification conflict; triage safeguards | T-04 |
| No live-model quality evidence and configuration/override caveats | T-14 |

## Cross-task implementation discipline

- Write a failing regression/policy test before each behavior change. Run restore, build,
  tests, external examples and live requests only with authorization covering that operation.
- Tests that inspect instructions or replay scripted verdicts do not establish model accuracy.
  Do not replace meaningful counterexamples with broad snapshots or assertions only on old wording.
- For every edited JSON pack, increment its numeric `version` in the same change, preserve
  stable rule IDs/activation, and test descriptions/exclusions through `GetRulebook`.
  `RuleBook.ComputeVersionHash` currently excludes descriptions/category/severity, so a
  description-only edit without a version bump is not an adequate provenance change.
- Reuse shared fakes in `ReviewForge.Testing`; do not add duplicate throwing clients/stores.
- Keep Core free of vendor/IO adapters. Do not expand any agent's filesystem/process authority.
- Prefer small Conventional Commits per completed slice only if committing is authorized.

## Verification commands for implementation

These commands are planned checks, not commands executed while authoring this plan. Match
restore/build flags to available prerequisites and the user's execution authorization.

```bash
dotnet restore --locked-mode
dotnet build --no-restore

# Focused Core seams; expand the filter for the rule-family fixtures added by each task.
dotnet test tests/ReviewForge.Core.Tests --no-restore --no-build --filter "FullyQualifiedName~ReviewSuggestionPolicyTests|FullyQualifiedName~RuleBookTests|FullyQualifiedName~SystemPromptComposerTests|FullyQualifiedName~FindingsVerifierPromptTests|FullyQualifiedName~VerdictParserTests|FullyQualifiedName~VerifyFindingsStageTests|FullyQualifiedName~FindingObservationTests|FullyQualifiedName~FixPassAgentTests|FullyQualifiedName~ResolvePromptBuilderTests|FullyQualifiedName~TriageToolsTests"

dotnet test tests/ReviewForge.Service.Tests --no-restore --no-build --filter "FullyQualifiedName~FindingObservationWorkerTests|FullyQualifiedName~DraftReviewServiceTests|FullyQualifiedName~FindingDecisionServiceTests|FullyQualifiedName~FindingWorkspaceStateTests|FullyQualifiedName~SuggestedFixPublicationTests"

# Full-suite/coverage validation needs authorization beyond focused tests.
dotnet test --no-restore --no-build -p:CollectCoverage=true -p:CoverletOutputFormat=cobertura
git diff --check
```

Keep the existing >=95% per-SUT line-coverage gates unchanged. Architecture tests remain the
explicit coverage-threshold exception. Follow the repository's CI OS matrix; do not claim
cross-platform verification from a local Windows run. Do not document generated test counts.

## Unknowns, owners and release risks

- **U-01 — External runtime/version facts. Owner: implementing engineer.** Verify technical
  corrections against supported language/framework/database behavior before finalizing each
  pack. Unknown deployment metadata must remain uncertainty, not an assumed defect.
- **U-02 — Product/companion scope. Owner: repository maintainer/product owner.** Fixtures must
  state scope explicitly; a real run cannot infer omitted companion delivery from absence alone.
- **U-03 — Live evaluation authorization, model access and source-retention policy. Owner: user
  or evaluation operator.** Blocks a live-quality claim, not deterministic implementation/tests.
  Prefer synthetic fixtures; do not upload private PR material without permission.
- **U-04 — Existing custom overrides. Owner: deployment operator.** Embedded changes do not
  replace configured prompts or rule packs; inventory and update overrides before rollout.
- **R-01:** Honest abstention can increase strict-draft failures for cross-file findings. This
  is preferable to false certainty; surface reasons and do not silently relax the gate.
- **R-02:** More qualifications can increase prompt/tool use. Retrieve relevant packs only and
  preserve current budgets rather than raising them without evidence.
- **R-03:** Snippetless secret findings retain existing per-rule/file dedupe limits. Do not solve
  this audit by changing identities, leaking credentials or introducing a migration.
- **R-04:** Fewer findings does not prove a better reviewer. Evaluate false negatives, valid
  security/integrity cases, scope accuracy and remedy size as well as over-reporting.

## Completion checklist

- [ ] T-01 through T-14 have task-level evidence and no audit row is unassigned.
- [ ] Existing suggested-fix behavior and publication toggle regressions remain green when run.
- [ ] New abstention behavior is durable, visible and cannot complete a strict draft successfully.
- [ ] Rule versions, embedded prompts, override notes and audit status agree with implementation.
- [ ] Authorized build/tests/coverage and final review have recorded results; all gaps are explicit.
- [ ] Live-model evaluation is either recorded separately or clearly identified as not performed.
