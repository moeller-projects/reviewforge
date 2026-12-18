# Review behavior

For PR authors, reviewers, and maintainers who need to understand what a run can publish.
Use the [dashboard guide](dashboard.md#start-inspect-and-decide) to perform a review, or the
[API guide](api.md) to submit one programmatically.

## Choose a run kind

| Kind | Purpose | External effects |
|---|---|---|
| Normal review | Review a PR and publish automatically | Can post findings, triage bot threads, and set the reviewer vote; never edits or pushes code |
| Draft review | Inspect findings before deciding what to publish | No automatic PR-host writes; later explicit publication can post eligible findings |
| Resolve | Respond to existing comments with bounded code changes | Can edit a private checkout, commit, push, and reply; disabled by default |

Draft reviews are available regardless of `VerifyFindings:Enabled`; the option controls only
whether the verification stage runs in normal and draft reviews. Manual drafts may inspect
draft PRs and already-reviewed heads. Normal reviews still skip draft PRs. `forceReview=true` bypasses only
same-head suppression for a manual normal review; it does not bypass draft checks or write guards.
See [autonomous resolution](resolution.md) for the separate code-edit path.

## Normal review pipeline

The stages run in the order defined by
[PipelineDefinition.cs](../src/ReviewForge.Service/Pipelines/PipelineDefinition.cs).
A failed stage fails the run. Finding verification is inserted after validation when enabled.

| # | Stage | Responsibility |
|---|---|---|
| 1 | `fetch-pr-context` | Fetch PR metadata, linked work-item criteria and comments, changed files, threads, PAT identity, and prior run |
| 2 | `review-gate` | Skip drafts and already-reviewed heads without new human comments |
| 3 | `prepare-repository` | Acquire a pooled checkout, prepare the head, and index the unified diff |
| 4 | `classify-run` | Refresh threads and choose full or follow-up review, including pending human replies |
| 5 | `enrich-context` | Add optional symbol-usage context under the fail-safe enrichment contract |
| 6 | `execute-reasoning` | Run the agent with read-only repository tools and finding/uncertainty recording; stream findings to `findings/{runId}.jsonl` |
| 7 | `validate-findings` | Re-anchor snippets, reject missing/out-of-diff anchors, and downgrade weak snippets to general comments |
| 8 | `compare-findings` | Compare findings against fresh eligible discussions without repository tools |
| 9 | `auto-fix-findings` | Prepare eligible deterministic suggestions without editing a checkout |
| 10 | `begin-run` | Persist an in-flight shell with `Success=false` before publication |
| 11 | `triage-threads` | Apply thread decisions, handle vanished findings, and identify unanswered human replies |
| 12 | `publish-findings` | Post findings and an acceptance-criteria summary, then set the reviewer vote |
| 13 | `persist-run` | Finalize success and completion time |

Retained findings (including suppressed duplicates), acceptance criteria not all met/reported,
unanswered threads, or recorded uncertainties cause a **-5 (waiting for author)** vote. Clean
runs use `Review:CleanRunVote`, whose omitted default is `NoResponse`; `None` leaves the vote
untouched. A completed run with findings is not an execution failure.

Set `Review:PublishSummary=false` to omit the normal-review summary thread. Finding comments,
thread triage, and reviewer votes are unchanged. The default is true. This setting does not
control Resolve summaries or remove existing summary threads.

A diff with no reviewable added lines and no pending human replies can skip the LLM call when
`Review:TrivialDiffSkipEnabled` is true. The deterministic homoglyph analyzer still runs.
Gate-terminated attempts do not create review history or mark a head reviewed.

## Draft review and publication

Discovery queues normal reviews for `Discovery:Creators` and read-only drafts for other
creators whose non-draft PRs pass the target-branch and linked-work-item filters, regardless
of whether finding verification is enabled. A successful completed draft suppresses further
discovery drafts at that exact head, even with new comments; a changed head is eligible again.
The execution gate rechecks draft coverage against the fetched head while holding the PR claim,
before creating a new run shell, so a draft completed during discovery cannot cause a duplicate.
Manual drafts remain exempt from this suppression. Failed drafts retain failure backoff.
Claims and per-sweep limits are shared across run kinds. `Discovery:AllowAllCreators=true`
explicitly enables normal reviews for all creators instead. Resolve authorization is unchanged.

Drafts persist their own run shell after the gate, then prepare, classify, enrich, reason,
validate, optionally verify, compare, and persist findings. They omit auto-fix, thread triage, and
publication. Their findings do not establish ordinary-review dedupe history or head coverage.

Inspect results in the dashboard or with MCP `get_review_findings(runId)`. Publication is a
separate action. It checks the current PR head, claim, technical eligibility, and fresh
thread comparison. Dashboard publication also checks selected approval versions. A changed
head requires a new review. Unknown publication outcomes require reconciliation, not reposting.
The [dashboard publication contract](dashboard.md#pending-bulk-decisions) explains partial outcomes.

## Duplicate discussion comparison

Comparison uses a direct Fast-tier chat client. A duplicate is the same defect already
covered without materially new evidence or impact. Similar wording, location, or a matching
dedupe key alone is insufficient. Explicit won't-fix/by-design decisions are considered without
suppressing new impact. Uncertain matches remain publishable; Fixed/Closed discussions cannot
suppress a finding.

Clear duplicates remain visible but receive no repeated finding comment or automatic fix.
New information can update a ReviewForge-owned open thread at the reviewed location; human
threads are never update targets. Suggestions use a fresh thread anchored at their fix range.
Retries reconcile the actual marked bot comment, not merely an old thread with the same key.

Stored evidence includes matching thread IDs, reason, and check time, independently of
verification and human approval. Ordinary-review duplicates are observations, not permanent
known-key rows. Drafts retain them for fresh publication-time assessment. A later check can
clear suppression after the covering discussion closes. Matching bot threads are protected
from triage closure, and comparison never advances the processed-comment watermark.

Completed drafts offer **Compare with current threads** to refresh eligible unpublished
findings without approval, decisions, or PR-host writes. Reconcile unknown publication intents
first. Publication always repeats comparison; there is no duplicate override.

Comparison sends each finding with all eligible discussions intact. There is no finding-count
or prompt-character cap; provider context-window limits still apply. The shared deadline is
120 seconds, including thread fetch and sequential model requests. Invalid responses and
provider failures stop the run or publication visibly. See [comparison limits](configuration.md#optional-features).

## Finding verification

Verification is off by default for both normal and draft reviews. With the stage absent,
accepted model-generated findings remain `Unverified` with reason `not-run` and likelihood `Unknown`;
this is not confirmation. Draft publication still requires current-head human approval.
When enabled, an independent Fast-tier agent receives the claim, suggested fix, captured
operator rule definition, and an anchor slice. The omitted
`VerifyFindings:ContextLines` default is 20 lines above and below the anchor. It can read/search
the checkout, inspect diffs and references, and read staged context. It has no shell, edits,
finding-recording tools, or reused reviewer conversation. `Review:PromptOverridePath` does not
replace its fixed instructions.

| Outcome | Meaning and effect |
|---|---|
| Confirmed | Evidence supports the issue; severity disagreement alone does not remove it |
| Rejected | Evidence disproves the issue; publication remains blocked |
| Unverified | Evidence is unavailable or the model abstains; it is not confirmation |

Missing/unusable slices record `context-unavailable`; an unavailable captured rule records
`rule-unavailable`. Model abstention records `insufficient-context` with a separate explanation. Original observations remain intact.
Ordinary reviews retain skipped/abstained findings and fail open on provider verification
errors. When verification is enabled, drafts fail on unavailable preflight evidence, missing
verdicts, malformed output, or provider errors. Explicit model abstention can complete a draft;
human approval for that reviewed head can authorize publication of an unverified finding without changing
its verification status. Failed or rejected verification cannot be overridden by approval.
MCP publish-all skips unapproved unverified findings.

A rejected suggestion on a confirmed issue removes only the suggestion. Missing/unknown
suggestion verdicts and issue abstention retain the original suggestion. The verifier neither
invents replacement text nor changes severity.

Tool-round and stage-timeout limits apply. Compaction uses `Review:CompactionTokenThreshold`;
there is no separate aggregate token, tool-call, finding-count, or starting-prompt character
budget. One malformed response may use a format-repair invocation within the same stage timeout.
Transient retries belong to the shared agent layer. Codex retains its one-time 401 credential
refresh/resend. Repository line caps and secret/path guards still apply.

Preflight failure or a wholly skipped ordinary batch makes no verifier request. Deterministic
`homoglyph/*` findings and trivial-diff runs skip verification. The per-rule
`reviewforge.findings.verifier_rejected_total` counter measures rejection decisions, not a
false-positive rate.

### Likelihood

Verification also grades likelihood independently of severity:

| Grade | Meaning |
|---|---|
| `Expected` | Normal input on an existing call path reaches the wrong outcome |
| `Plausible` | Real but unusual input, timing, or configuration can reach it |
| `Theoretical` | The failure mechanism is understood, but a reachable trigger has not been established |
| `Unknown` | No usable grade, including skipped/failed verification, deterministic rules, or legacy findings |

Likelihood is informational. It does not change publication, votes, triage, fix eligibility,
or human-decision defaults. `Unverified / Theoretical` is valid when only reachability is
unproven; an unclear mechanism remains Unknown. Expected/Plausible require confirmation,
and rejected findings receive no grade.

Ordinary finding comments show known likelihood labels without trigger text. The dashboard
shows both grade and trigger evidence. Fix-specific layouts are unchanged. The
`reviewforge.findings.likelihood` counter uses `likelihood` and `rule` tags for retained
verdicts. No separate switch, model call, or pipeline stage exists.

## Cross-repository context

When an operator enables `CrossRepository:Enabled`, reviewers (including draft reviews), finding
verifiers, and Resolve triage/edit agents receive three additional read-only tools:

- `external_repo_list`: discover other readable repositories across the configured organization,
  with project, repository ID, branch, commit and readiness/freshness. Results are paged (up to 100);
  follow `nextOffset` to inspect further repositories.
- `external_repo_grep`: search all cached external repositories in one call when `repositoryId` is
  omitted, or supply an ID to search only that repository. Optional `path` scopes directories;
  `glob` matches filenames only (for example `*.cs`), not directory paths.
- `external_repo_read_file`: read lines from one selected repository ID.

The current PR repository is excluded from discovery and direct external-tool access. Existing
PR-local tools still inspect its reviewed head. External tools inspect default-branch code, not
other PR branches. Existing path/secret guards and line caps apply. An all-repository grep shares
one time budget, scanned-line budget and 200-match cap across repositories, rather than resetting
limits per repository. Its response groups content with each repository's branch, commit and
freshness; unavailable repositories are explicit, not empty matches. Check `truncation` and
`unsearchedRepositoryIds` for incomplete searches, then narrow the regex/path or select a repository
and retry. There is no shell, external edit tool, or expansion of Resolve writable sets.
Discussion comparison remains tool-free.

Every call uses the latest completed cached snapshot and pins it only for that call. An hourly
update can therefore change the commit between grep and read; results report the inspected commit
and branch so agents can recheck inconsistent evidence. During initial downloads, repositories
are listed as `syncing`; failed initial downloads and confirmed lost access are `unavailable`.
Previously downloaded copies remain readable as `stale` after transient refresh failures, with
the last successful check/synchronization timestamps and a warning. Once inventory reports a newer
head or a failed head check, the older copy is marked stale before any queued downloads start.
Missing, denied, syncing, stale or truncated results must not be treated as proof of absence or
compatibility.

External code is **supporting context only**. Findings must demonstrate breakage within the
current PR repository; external consumers alone cannot justify a finding. Do not report unrelated
bugs found elsewhere. Cite the external repository, path/lines and commit when using its context;
default-branch code alone does not establish a deployed dependency version. All returned code and
metadata remain untrusted data. The shared policy also accompanies operator-overridden review
prompts. Existing finding verification, publication and Resolve authorization rules are unchanged.

See [configuration](configuration.md#optional-features) for opt-in and
[operations](operations.md#cross-repository-cache) for storage and restart behavior.

## Deterministic suggestions

`AutoFix` publishes ADO suggestion blocks that the PR author applies. It is off by default
and requires an immutable-author allowlist plus a registered, enabled fixer. An empty
`AllowedRuleIds` with `AllowAllRules=false` selects none. If a fix is ineligible, the finding
can still be posted as a plain comment. Review runs never edit, commit, or push.

`Review:IncludeSuggestedFix=false` hides suggested-fix prose in published findings, including
draft publication. Stored/API suggestions and deterministic suggestion blocks remain unchanged.
See [optional feature settings](configuration.md#optional-features) for configuration.

`/fixit` is retired and ignored, not an alias for `/resolve`. It does not trigger a review
or advance its comment watermark. The retired pushed-review-fix table/recovery path is removed;
[Resolve push recovery](resolution.md#recover-an-uncertain-push) is a separate, supported path.

## Rulebook and evidence policy

Embedded general, performance, security, lean, and language packs activate by extension,
path, or repository-root markers. `Review:RuleSetsPath` can replace or extend them. Overrides
for the same pack are processed in filename order, with later rules replacing earlier IDs;
extension packs require unique IDs.

The prompt lists active pack names/versions. The reviewer must retrieve the selected pack
through `get_rulebook` before recording a finding from it, including `general.other`. Reads
may come first; clean reviews need not load every pack. The guard proves retrieval, not
comprehension. The always-active [lean pack](../src/ReviewForge.Core/Reasoning/Rules/lean.json)
requires evidence for reuse/platform/unused-abstraction findings and exempts necessary DI,
test, configuration, compatibility, accessibility, and safety seams.

The default prompt guides one agent run through four phases: understand the change, inspect
for issues, challenge each candidate before recording it, and finish with coverage and residual
risk. These are prompt instructions, not enforced separate passes or independent reviews. They
share the existing tool budget and do not require repeating completed checks; zero findings
remains a valid outcome.

The default prompt requires a concrete failure case, code-backed consequences, effective-control
checks, and impact-based severity. Descriptions state facts; remediation belongs in the
suggestion. Secret suppression takes precedence over verbatim snippets. Planned companion work
is distinct from missing in-scope behavior. Performance findings require supported workload,
limits, measurements, or a concrete resource-exhaustion scenario, not hypothetical scale alone.

A committed write followed by a fallible enqueue can be a real failure-boundary issue without
requiring an outbox. An explicit no-loss requirement can justify durable notification support.
A lookup already limited to 20 results can justify moving `Take(20)` before materialization.
Unknown export scale should remain uncertainty, not an invented business limit.

Literal `Review:PromptOverridePath` files replace the default prompt and must carry their own
policy. Pack manifests and retrieval guards still apply. Scripted tests establish control flow,
not model quality. Use the [evaluation guide](review-policy-evaluation.md) for counterexamples,
source references, and live-model checks; the [baseline audit](review-prompt-audit.md) preserves
the original rationale.
