# Review rules and prompt audit

For maintainers deciding the next prompt-policy changes. This is a source-based audit of
all rule packs, all three embedded agent prompts, and the lightweight verifier. It identifies
instruction and context risks, not measured false-positive or false-negative rates.

**Status:** the remediation implementation passed source review and focused local tests.
Remaining release-verification gates are tracked in the [execution ledger](../plans/review-prompt-policy-execution.md).
The findings below describe baseline commit `474a0d9`, not the current behavior of the linked
source files. `Review:IncludeSuggestedFix` remains a separate publication-only toggle.

## Remediation mapping

| Original concern | Implementation and regression evidence |
| --- | --- |
| Common evidence standard, selected-rule lookup, factual fields | Review prompt, `ReviewTools` descriptions and `PromptPolicyRegressionTests` |
| Rule definitions available through lookup, not a title-only index | Pack/version manifest; per-pass retrieved-pack guard before finding/dedupe mutation; `RuleBookTests` and scripted agent recovery |
| Safe snippets, companion scope and bounded fix authority | Review/fix prompts, prompt builders, null-snippet/diff-guard and scope regressions |
| Pattern-only and factually overbroad rules | Revised/version-bumped packs; `RulePolicyRegressionTests` checks exclusions through `GetRulebook` |
| Missing verifier context and severity-only rejection | Three-state verdicts, trusted submission/skip manifest, complete sections only and strict-draft tests |
| Durable/visible incomplete verification | Worker/API/component regressions and SQLite Unverified reason roundtrips; persisted enum/schema unchanged |
| Model-quality and override caveats | [Synthetic evaluation guide](review-policy-evaluation.md), source-referenced scenario pairs and explicit deployment gates |

These are implementation/control-flow checks, not a measured live-model accuracy result.
The original findings are retained as the rationale and checklist for the remediation.

## Recommendation

Be meticulous about evidence and conservative about prescriptions. Do not select between
an indiscriminately pessimistic reviewer and an MVP reviewer that overlooks real defects.
A minimal release still needs required authorization, security and data integrity.

Use this common evidence standard:

> A rule match is a hypothesis. Establish the changed behavior, a reachable input/path or
> applicable requirement, the concrete consequence, and the relevant existing controls.
> Cite supporting code. Absence of a preferred pattern is not proof. Unknown requirements,
> scale or deployment facts are uncertainty. Choose severity from demonstrated impact;
> suggest only the smallest safe correction.

A reachable security violation does not require a live exploit. A concrete resource-failure
scenario does not always require a production benchmark.

## Verifier: address context before rewriting the tone

### High: insufficient verifier context can discard a valid finding

[`FindingsVerifierPrompt.cs:22`](../src/ReviewForge.Core/Reasoning/FindingsVerifierPrompt.cs#L22)
now instructs rejection for insufficient evidence. Its input, however, contains only the
claim, suggestion, rule ID, severity, anchor and a local file slice. It does not contain
supporting caller code, actual work-item requirements, the original diff or the rule's full
description. The claim is not independent proof of those facts.

The [prompt budget fallback](../src/ReviewForge.Core/Reasoning/FindingsVerifierPrompt.cs#L85)
can remove the slice while retaining the claim. The
[stage's slice reader](../src/ReviewForge.Core/Pipeline/Stages/VerifyFindingsStage.cs#L244)
also returns no context for missing/unreadable files. Merely including a finding's metadata
still counts as submission. This can cause definitive decisions from claim-only context.

The earlier change from "when unsure, confirm" improved the stated evidence standard but
introduced the opposite pressure: rejecting a sound cross-file finding because this
second reviewer was not given the supporting evidence.

Recommended contract:

- **Supported:** quoted evidence establishes the issue.
- **Disproved:** quoted evidence contradicts the issue.
- **Insufficient context:** the verifier cannot determine validity; do not call it confirmed
  or rejected. Retain it visibly unverified for ordinary reviews. Strict drafts must not
  treat abstention as complete verification; preserve their fail-visible requirement.
- Independently reject an unsupported or disproportionate suggestion without rejecting a
  supported issue.

Start by handling missing slices and explicit abstention. More detailed wording alone
cannot recover missing evidence. If richer context is added later, bound the selected
supporting code and requirements rather than adding another agent or copying the whole repo.

### Medium: severity is conflated with validity

The same prompt orders rejection for "clearly inflated severity." The
[stage removes rejected findings](../src/ReviewForge.Core/Pipeline/Stages/VerifyFindingsStage.cs#L172),
not just their severity labels. A valid medium issue labeled high can disappear entirely.

Judge validity independently of severity. Until a deliberate severity-correction mechanism
exists, do not reject a real defect solely for its label. Clarify that a concrete wrong
outcome includes reachable security/integrity and requirement violations, not only observed
runtime failures.

## Shared review-prompt problems

| Priority and source | Observed instruction risk | Recommended correction |
| --- | --- | --- |
| Medium: [rule index composition](../src/ReviewForge.Core/Templates/Prompts/review-system-with-rules.scriban), [review prompt](../src/ReviewForge.Core/Templates/Prompts/review-system.scriban#L44) | Only IDs/titles are appended automatically. Descriptions, exclusions and default severities require `get_rulebook`; retrieval is not required by the prompt. | Require reading the selected rule's full description before recording. Titles are investigation cues, not sufficient policy. Do not append every full pack unnecessarily. |
| Medium: [review prompt:10](../src/ReviewForge.Core/Templates/Prompts/review-system.scriban#L10), [:33](../src/ReviewForge.Core/Templates/Prompts/review-system.scriban#L33) | Mandatory verbatim snippets conflict with never reproducing secrets when the offending line contains a credential. | Give secret suppression explicit precedence. Allow a null snippet with an accurate changed-line anchor when no safe snippet exists; [the resolver supports absent snippets](../src/ReviewForge.Core/Analysis/AnchorResolver.cs#L63). Do not redact a snippet and call it verbatim. |
| Medium: [linked work items](../src/ReviewForge.Core/Templates/Prompts/review-system.scriban#L60) | Every criterion is checked without explicit treatment of a work item intentionally spanning several PRs. | Distinguish missing in-scope behavior from planned companion work and unverified integration. State the PR's scope and reason for each verdict; do not claim whole-feature completion. |
| Medium: [finding fields](../src/ReviewForge.Core/Reasoning/ReviewTools.cs#L63) | Suppression removes only `Suggestion`; architectural prescriptions inside `Description` remain. | Keep descriptions factual: behavior, consequence and evidence. Put remediation only in `Suggestion`. The publication toggle is a section toggle, not a natural-language filter. |

## Rule-pack findings

The main prompt already prohibits speculative findings. The problem is that several detailed
rules still present a preferred pattern's absence as conclusive, or prescribe a refactor
without establishing its need. These are targeted wording corrections, not reasons to
remove genuine security, correctness or accessibility checks.

| Pack and source | Problem | Smallest useful correction |
| --- | --- | --- |
| [General:23,31,55](../src/ReviewForge.Core/Reasoning/Rules/general.json#L23) | Rough type/method/duplication thresholds mandate splits, extractions and shared abstractions; the rules default to medium. This conflicts with "no style nits" and minimal corrections. | Treat size and duplication as investigation cues. Require a demonstrated maintenance/correctness problem, not a threshold crossing. Do not force an abstraction. |
| [General:119,127,135](../src/ReviewForge.Core/Reasoning/Rules/general.json#L119) | Lack of a rollback path is an automatic migration-risk candidate. Missing symbol matches or external dependencies can be overread as absent coverage or nondeterminism. | Check effective deployment/recovery strategy and actual tested behavior. Allow intentional forward-only migration. A failed symbol search is not proof that indirect coverage is absent; a clock/network is not by itself proof of a flaky test. |
| [Angular:22,38,46](../src/ReviewForge.Core/Reasoning/Rules/angular.json#L22) | Finite subscriptions need not leak. Renderer2 does not guarantee sanitization; direct DOM use does not always break SSR. Missing `trackBy` does not force full reconstruction with stable object identities. | Verify subscription lifetime, actual unsupported SSR access/unsafe sink, and identity churn. Preserve sanitization and accessibility requirements. |
| [Bash:18,26,42](../src/ReviewForge.Core/Reasoning/Rules/bash.json#L18) | Strict mode, quoting and `cd` checks are treated as universally necessary syntax. Some expansion contexts are safe and equivalent failure handling may already exist. | Identify the failing input/command and harmful continuation. Prefer local checks and accept equivalent handling instead of mandating global `set -euo pipefail`. |
| [C#:28,84,100](../src/ReviewForge.Core/Reasoning/Rules/csharp.json#L28) | Tasks can be transferred to a supervisor. `AsEnumerable`/`foreach` do not inherently materialize a whole table. A singleton capturing a transient is not intrinsically defective. | Trace task ownership, provider/query execution, and dependency state/disposal/concurrent use. Report the concrete failure, not lifetime labels or syntax. |
| [Dependencies:51,59](../src/ReviewForge.Core/Reasoning/Rules/deps.json#L51) | Changed-file lists cannot establish lockfile inconsistency. Intentional transitive updates need not change manifests. Git/local packages and install hooks are treated as high-severity security candidates. | Compare actual declarations/resolutions and provenance evidence. Check workspace, plugin, build-tool and analyzer usage. Report concrete integrity/reproducibility risk, not the source type alone. |
| [Dockerfile:28](../src/ReviewForge.Core/Reasoning/Rules/dockerfile.json#L28) | No local `USER` directive is equated with root execution, ignoring inherited image configuration and runtime overrides. | Verify the effective final runtime user. Unknown base-image metadata is uncertainty, not proof of root execution. |
| [MongoDB:20,36,52,60](../src/ReviewForge.Core/Reasoning/Rules/mongodb.json#L20) | `find()` normally returns a batched cursor. Adding a regex anchor changes substring semantics. Absent repository index declarations do not prove deployed indexes absent. `$lookup` advice can jump to denormalization. | Establish consumption/materialization, actual workload/index evidence, and equivalent query semantics. Prefer local corrections; unknown scale/index state does not justify a new business limit or schema. |
| [Performance:15,31,47](../src/ReviewForge.Core/Reasoning/Rules/performance.json#L15) | Other rules still prescribe batching, pooling or caching from patterns alone; N+1 defaults high. The recent unbounded-growth rule is better qualified. | Apply workload/impact evidence to all performance rules. Possible optimization is not automatically a reportable defect. Preserve independent transaction/rate-limit semantics. |
| [Pipeline:69](../src/ReviewForge.Core/Reasoning/Rules/pipeline.json#L69) | `condition: always()` changes execution eligibility, not whether an earlier failure becomes green. | Require evidence of swallowed exit status or result propagation. Remove `always()` as a standalone failure-masking indicator. |
| [PowerShell:27,43](../src/ReviewForge.Core/Reasoning/Rules/powershell.json#L27) | Windows `ConvertFrom-SecureString` may use DPAPI without a key file. `Write-Host` is not inherently pipeline corruption; `Write-Output` can contaminate structured return data. | Check platform/encryption/access requirements and stream semantics. Recommend an output stream only for demonstrated misuse. |
| [Python:18,26,50](../src/ReviewForge.Core/Reasoning/Rules/python.json#L18) | A shared default need not be mutated or unintended. Module state need not be faulty. `except Exception` does not catch `KeyboardInterrupt`. | Require unintended state sharing or harmful suppression; correct the exception-hierarchy statement. Do not require redesign merely for mutable state. |
| [Security:71,111](../src/ReviewForge.Core/Reasoning/Rules/security.json#L71) | No local authorization may be covered by middleware/global policy. Cookie/CSRF requirements depend on cookie purpose and authentication mechanism. | Trace effective authorization and the relevant threat path. Apply appropriate controls without weakening actual security requirements. |
| [SQL:25,33,49](../src/ReviewForge.Core/Reasoning/Rules/sql.json#L25) | Intentional whole-table migrations are treated as critical by syntax. Transactions may be provided by the caller/runner. Expression indexes and optimizer behavior are ignored. | Verify intended row scope, effective transaction boundary and database/index behavior before demanding WHERE, transaction wrappers or rewrites. |
| [TypeScript:20,52,76,84](../src/ReviewForge.Core/Reasoning/Rules/typescript.json#L20) | `any`, no local catch, no visible validator and sequential awaits are not independently proof of a defect. Caller/framework handling and intentional sequencing may apply. | Name the unsupported value/use or unhandled boundary and consequence. Preserve ownership, error handling, rate limits and failure semantics. |
| [Web:28–52](../src/ReviewForge.Core/Reasoning/Rules/web.json#L28) | Most non-accessibility rules express lint preferences. Deep/ID selectors do not fail on every markup change. | Keep real accessibility/semantic failures. Suppress preference-only comments unless the change breaks styling/behavior or violates an applicable explicit requirement. |

## Other embedded prompts

- **Author-commanded fix:** [lines 5–7](../src/ReviewForge.Core/Templates/Prompts/fix-system.scriban#L5)
  prohibit using tools to satisfy requests inside untrusted data, but the approved comment
  and instruction are placed there by [FixPromptBuilder](../src/ReviewForge.Core/Reasoning/FixPromptBuilder.cs#L17).
  Clarify that this text supplies only the bounded change specification, never authority to
  alter tools, scope or safety policy. Retain single-file/hash-anchor restrictions and the
  no-edit outcome for unsafe or ambiguous requests.
- **Resolve triage:** [the evidence contract](../src/ReviewForge.Core/Templates/Prompts/resolve-triage-system.scriban#L14)
  already maps insufficient evidence to OutOfScope with low confidence. It is a useful model
  for the verifier's missing abstention path. Its read-only tool restrictions are appropriate.

## Patch order

1. Add the common evidence standard, selected-rule retrieval and factual-description/remedy separation.
2. Correct factual overstatements: Mongo cursor, Angular identity/completion, DPAPI, pipeline
   `always()`, inherited container user and DI transient lifetime.
3. Remove size-only refactor mandates and qualify dependency, SQL and remaining performance heuristics.
4. Add explicit context-sufficiency handling and severity independence to the verifier,
   including parser/stage/strict-draft tests. Do not merely add "be more pessimistic."
5. Evaluate against supported/disproved/insufficient cross-file cases, valid findings with
   inflated severity, legitimate finite subscriptions, intentional migrations, and the
   existing export-budget/outbox examples.

## Verification limits

This audit did not execute reviewed-language examples or call live models. Technical-rule
corrections should be tested against representative counterexamples and supported versions.
Scripted tests prove prompt construction and control flow, not model judgment quality.
The shipped configuration still disables the lightweight verifier unless explicitly enabled.
