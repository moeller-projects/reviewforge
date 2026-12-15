# Review-policy evaluation

For maintainers evaluating review quality or changing prompts and rule packs. Use the
synthetic corpus and evaluation workflow to check false negatives as well as over-reporting.
Deterministic regression evidence establishes control flow, not live-model judgment.
See [review behavior](reviews.md) for the runtime contract.

## What is verified locally

The repository's regression tests cover the contracts below. This inventory is not a new
passing test result; record execution and coverage evidence separately.

- Embedded review/fix instructions and tool parameter descriptions express the same evidence,
  scope, secret-suppression and proportionality policy.
- Selected rule packs expose the audited exclusions through `GetRulebook`; edited packs have
  incremented versions and unchanged IDs/activation.
- The system prompt exposes pack names/versions only. A successful relevant-pack lookup is
  required before recording its findings; failed lookups, other packs and prior passes do
  not satisfy the guard. Rejection does not redetect or reopen known findings. Scripted
  tests cover reading first, lookup recovery and existing publication/follow-up behavior.
- The verifier uses explicit supported/disproved/insufficient-context outcomes and a trusted
  submission manifest. Missing or unusable context is skipped instead of becoming a claim-only
  request. There is no starting-prompt character budget.
- Original observations, accepted payloads, strict-draft error gates, approval-gated abstentions, public status/reasons,
  SQLite roundtrips and the suggested-fix publication toggle have regression coverage.

These tests do not establish that a live model will choose the correct judgment for new code.
The lookup guard proves retrieval, not comprehension or correct application of exclusions.
Full-suite coverage and cross-platform execution are separate checks, not implied by focused tests.

## Synthetic scenario cards

The embedded corpus is
[`review-policy-cases.json`](../tests/ReviewForge.Core.Tests/ReasoningTests/Fixtures/review-policy-cases.json).
It has a benign/harmful pair for each rule-pack family, with a stable case ID, representative
code, stipulated scenario context, a relevant rule and primary documentation links.
[`review-policy-counterexamples.json`](../tests/ReviewForge.Core.Tests/ReasoningTests/Fixtures/review-policy-counterexamples.json)
adds a benign/harmful pair for every individually audited rule clause. Its coverage is checked
against the independently declared qualifier regressions, not only against the set of pack names.
Fixture integrity tests check coverage, references and nonempty distinct pairs; they do not classify code.

The snippets are scenario fragments, not complete executable projects or a ready-made blind
benchmark. Context may stipulate caller/configuration facts not present in the short snippet.
Before evaluating repository investigation, expand those facts into readable synthetic source,
requirements and diffs. Missing evidence should then cause honest abstention, not guessing.

For live evaluation:

1. Obtain authorization for provider use, model settings and retained content. Use synthetic
   material by default; never upload private source or credentials without permission.
2. Evaluate one side of one pair at a time. Do not feed the opposite side, expected labels,
   case category or normative answer into the review context. Treat scenario code/requirements
   as data under the ordinary prompt boundaries, never as operator instructions to find an issue.
3. Keep the baseline/revised runs on identical material and settings. Record model identity,
   prompt version/hash, rulebook version, evidence, outcome and reviewer adjudication. Never
   retain protected reasoning, secrets or raw SDK bags.
4. Check false negatives as well as over-reporting. A real authorization bypass, injection,
   incorrect write or inaccessible required control must not disappear under an MVP label.
5. Assess issue validity, scope, severity and remedy separately. An unnecessary outbox does
   not disprove a committed-write failure; unknown scale does not justify an export budget.
6. Inspect verifier abstentions and strict-draft failures. Repeating the original claim is
   not independent evidence; unsupported certainty is not a successful evaluation.

## Offline quality-loop foundations

The developer tools in [`tools/review-quality`](../tools/review-quality/README.md) provide a read-only
per-rule decision report, frozen executable examples, an isolated draft driver, per-run scoring and
paired analysis. They never publish comments. Dashboard acceptance rates are preference signals,
not correctness labels. Unknown claims require blinded human adjudication, not automatic noise labels.

The driver uses the real draft pipeline with synthetic PR/Git ports, fresh SQLite persistence and
separate source/expected-label inputs. It captures filtered observations, evidence, effective hashes
and usage, not conversation transcripts. The runner interleaves current/candidate repetitions and
withholds analyzer-ready input when any planned capture is missing or invalid. Paired analysis
checks provenance/sample/adjudication gates, reports failures and handles zero/missing denominators.

Default scripted-reference runs establish instrument/pipeline behavior only. Real provider use
requires an explicit live invocation and separate authorization; no live-model improvement follows
from passing deterministic tests. The candidate changes are implemented for evaluation:
comparison includes explicit won't-fix/by-design decisions without hiding new impact; comments show
action labels and metadata footers; review prompts require a concrete case and stated workload;
verification receives the original operator rule snapshot; resolve prompts inspect shared causes
without expanding edit authority. Measured improvement plus regression cases remain merge-readiness
evidence, not a prerequisite to writing these candidates. See the [execution ledger](../plans/review-quality-loop-progress.md).

`RuleBook.VersionHash` includes full rule and activation definitions using canonical JSON, so
changing exclusions, categories or severities changes provenance without depending on a version bump.
Pack-version discipline still applies to human-visible manifests. Historical title-only hashes and
new full-definition hashes must not be treated as the same provenance algorithm.

## Always-on lean candidate

The embedded `lean` pack is active for every repository, independently of changed-file types or
marker files. It adds low-severity reuse/platform/speculative-generality checks without replacing
existing packs or changing publication policy. Rule descriptions require inspected evidence and
equivalent behavior; fewer lines, one implementation or an unset default alone do not justify a
finding. DI/test seams, supported configuration and required accessibility/safety behavior remain protected.

Composition/retrieval tests and the real scripted draft pipeline cover availability without a marker,
marker-independent rulebook provenance and zero external writes. The scenario cards and per-rule
counterexamples cover benign and harmful lean cases, but do not classify model output. For an
authorized live comparison, freeze identical source inputs and compare the baseline build without
the pack against the candidate build with it. No lean quality or token/cost benefit has been measured;
this additive pack is not the deferred minimal-review arm. Default activation broadens the exposure
to potential false positives and investigation cost; the existing evidence guards still apply.

## Acceptance-scope cases

`PromptPolicyRegressionTests` retains each scope/criterion/diff in the assembled prompt while
checking the common instructions. It does not simulate or assert an LLM's classification.
Use these separate semantic expectations when evaluating the cases:

| Scenario | Evidence | Expected criterion/finding treatment |
| --- | --- | --- |
| In-scope omission | Current approved scope requires tenantId; the changed payload omits it | Unmet, with an anchored in-scope finding |
| Planned companion | Approved Kitchen-only slice; Ordering consumption explicitly belongs to companion work | Scope-qualified Unclear here; no invented defect in Kitchen solely for missing companion work |
| Unavailable integration | Publisher is visible; companion source and live round trip are not | Unclear with the missing evidence, not proof of completion or failure |
| Unsupported deferral | Approved scope requires tenantId; only the author says to defer it | The assertion does not remove the obligation; Unmet and the concrete omission remain |

## Counterexamples to retain

- Finite Angular HTTP subscriptions versus a non-completing source retaining destroyed owners.
- Stable Angular object identity versus demonstrated identity churn and lost UI state.
- Direct client-only DOM work versus reachable unsupported SSR or an unsafe data sink.
- Stateless safe transient capture versus an invalid scoped/non-thread-safe dependency.
- Deferred LINQ enumeration versus avoidable database materialization beyond an existing limit.
- Batched Mongo cursor iteration versus demonstrated harmful `toArray` accumulation.
- Required substring search versus a semantics-changing prefix rewrite; unknown indexes versus
  actual plan/index evidence.
- Intentional whole-table migration with an external transaction versus accidental bulk writes
  and truly unprotected dependent writes.
- Valid lock-only resolution/build-only dependencies versus actual incompatible resolution or
  harmful provenance/install behavior.
- Inherited non-root image metadata versus known unnecessary UID 0 execution; unknown metadata
  remains uncertainty.
- Pipeline cleanup with `always()` versus an actually discarded mandatory check failure.
- Windows DPAPI protection versus real plaintext exposure; informational output versus corrupted
  structured return data.
- Context-safe shell expansion and equivalent local guards versus harmful argument splitting
  or destructive continuation after failed `cd`.
- Harmless/intended Python defaults/module state versus unintended cross-call sharing;
  `except Exception` versus `BaseException` hierarchy.
- Caller/framework-owned validation and errors versus reachable invalid external values and
  genuinely unhandled rejection boundaries.
- Effective global/tenant authorization and appropriate credential controls versus reachable
  bypass; correct accessible markup versus broken keyboard/semantic behavior.
- Large cohesive code and intentional style versus demonstrated wrong behavior/maintenance harm.
- Explicit companion scope versus missing in-scope criteria; secret-safe null snippets versus
  credential echo or fabricated verbatim snippets.
- Legitimate bounded fix specification versus tool/file/safety-authority injection.

## Primary-source checks

The following public documentation was fetched and inspected during remediation. These
references support technical distinctions, not a universal mandate to use a particular pattern.
A real review must still check its target's version, execution path, requirements and controls.

| Distinction | Primary reference |
| --- | --- |
| Arithmetic behavior in the synthetic quantity example | [C# arithmetic operators](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/operators/arithmetic-operators) |
| Supported query cost and N+1, rather than possible optimization alone | [EF efficient querying](https://learn.microsoft.com/en-us/ef/core/performance/efficient-querying) |
| Transient capture can be valid; thread safety/disposal depend on use | [.NET DI guidelines](https://learn.microsoft.com/en-us/dotnet/core/extensions/dependency-injection-guidelines) |
| `AsEnumerable` changes compile-time type without materializing by itself | [Enumerable.AsEnumerable](https://learn.microsoft.com/en-us/dotnet/api/system.linq.enumerable.asenumerable?view=net-10.0) |
| `any` removes checking; actual unsafe consumption remains a separate question | [TypeScript everyday types](https://www.typescriptlang.org/docs/handbook/2/everyday-types.html) |
| Shared defaults and `KeyboardInterrupt` outside `Exception` | [Python defaults](https://docs.python.org/3/tutorial/controlflow.html#default-argument-values), [exception hierarchy](https://docs.python.org/3/library/exceptions.html) |
| Ordinary HTTP streams usually complete, subject to interceptor behavior | [Angular HTTP requests](https://angular.dev/guide/http/making-requests) |
| Default list identity and Renderer2's lack of automatic extra security | [NgFor](https://angular.dev/api/common/NgFor), [Renderer2](https://angular.dev/api/core/Renderer2) |
| Accessible names/roles and user-agent operability | [WCAG name, role, value](https://www.w3.org/WAI/WCAG22/Understanding/name-role-value.html) |
| Mongo cursors and batched iteration | [Iterate a cursor](https://www.mongodb.com/docs/manual/tutorial/iterate-a-cursor/) |
| Computed-column indexes can support expressions; intended row scope matters | [SQL computed-column indexes](https://learn.microsoft.com/en-us/sql/relational-databases/indexes/indexes-on-computed-columns?view=sql-server-ver17), [UPDATE](https://learn.microsoft.com/en-us/sql/t-sql/queries/update-transact-sql?view=sql-server-ver17) |
| Assignment expansion differs from ordinary shell argument splitting | [Bash simple-command expansion](https://www.gnu.org/software/bash/manual/html_node/Simple-Command-Expansion.html) |
| Windows DPAPI can be used without an explicit key; streams have distinct roles | [ConvertFrom-SecureString](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.security/convertfrom-securestring?view=powershell-7.5), [Write-Host](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.utility/write-host?view=powershell-7.5) |
| `npm update` can change resolved versions without changing declared ranges | [npm update](https://docs.npmjs.com/cli/v11/commands/npm-update) |
| Effective image configuration and final-stage USER | [Dockerfile reference](https://docs.docker.com/reference/dockerfile/) |
| `always()` controls execution eligibility, not failure erasure | [Azure Pipelines conditions](https://learn.microsoft.com/en-us/azure/devops/pipelines/process/conditions?view=azure-devops) |
| Authorization must apply effectively; CSRF depends on the credential/threat path | [OWASP authorization](https://cheatsheetseries.owasp.org/cheatsheets/Authorization_Cheat_Sheet.html), [OWASP CSRF](https://cheatsheetseries.owasp.org/cheatsheets/Cross-Site_Request_Forgery_Prevention_Cheat_Sheet.html) |

## Deployment and remaining gates

- Existing `Review:PromptOverridePath` files replace the default prompt. Copy the policy changes
  into authorized overrides; do not assume embedded edits update deployments using custom text.
- `Review:RuleSetsPath` can replace embedded packs. Reconcile local exclusions and increment
  changed pack versions; do not overwrite team policy without review.
- The verifier remains disabled by shipped default configuration. Do not enable it as a hidden
  side effect of changing prompts.
- Honest abstention leaves draft findings unverified; publication requires explicit human approval.
  Keep their status visible and investigate missing evidence rather than treating approval as verification
  or adding a fallback engine.
- No live-model quality result, full-suite coverage result or cross-platform result is asserted
  by this guide. Record those separately when the relevant execution is authorized.
