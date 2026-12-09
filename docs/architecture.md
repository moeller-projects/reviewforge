# Architecture and contract tests

For maintainers changing review, publication or recovery behavior. This is an explanation
of boundaries and a reference to executable contracts, not evidence of a test run.
Operator setup lives in [operations](operations.md); UI/API details live in the
[dashboard guide](dashboard.md).

The lifecycle follows the [publication design](publication-spike.md). Contract citations
below cover the current source-envelope graph, both fix output modes and dated presentation;
they do not establish live deployment or cross-platform verification.

## Modules and extension seams

| Module | Responsibility |
| --- | --- |
| `ReviewForge.Core` | Domain, analysis, reasoning loop, review/resolve stages, shared editing, publication and checkout leases |
| `ReviewForge.Infrastructure` | ADO, LibGit2Sharp, chat/Codex, filesystem and SQLite adapters |
| `ReviewForge.Service` | ASP.NET endpoints, dashboard, auth, options, queue workers, pipeline assembly and telemetry |
| `ReviewForge.AppHost` | Aspire development orchestration and OTLP injection |
| `ReviewForge.Cli` | Thin HTTP submit/status client |
| `ReviewForge.Testing` | Shared hand-written fakes and `ScriptedChatClient` |

New PR hosts implement `IPullRequestSource`; reasoning providers implement
`IChatClientFactory`; fail-safe enrichment implements `IContextEnricher`. Core has no
vendor SDK or host dependency. This is not a blanket claim of zero Core IO:
`Analysis/PathSafety.cs` resolves symlinks for containment, `Shared/Editing/HashLineEditor.cs`
performs guarded edits, and documented stage-local run artifacts are exceptions.
Other workspace IO uses `IWorkspaceFs` (see its scope remarks).

Contracts: [ArchitectureTests.cs](../tests/ReviewForge.Architecture.Tests/ArchitectureTests.cs),
`Core_does_not_depend_on_adapters_or_hosts`, `Core_does_not_depend_on_adapter_vendor_technology`,
`Review_stages_do_not_depend_on_adapters_or_vendor_sdks`,
`Shared_testing_doubles_depend_on_core_only`, `Draft_publication_has_one_core_writer_and_uses_existing_ports`.

## Review lifecycle and durable authority

`Review`, `ReviewDraft` and `Resolve` are immutable request kinds. Persisting draft data
for normal review does not reclassify it as an explicit draft or seed normal dedupe
history from explicit drafts. Gate-skipped reviews do not persist a review, envelope or
execution completion marker.

The normal lifecycle is:

1. Fetch and gate; create a run shell; prepare a read-only pooled checkout; classify,
   enrich, reason, validate, verify (including disabled annotation), compare and prepare
   possible fix inputs without editing.
2. Persist current finding payloads, immutable reviewed head, original start and observations
   as draft data/bootstrap **before** policy approval or host output.
3. Append initial `policy:auto` approval only for technically eligible findings without
   an existing decision. Freeze authorized publication allocation, source inputs, complete
   finite fix selection and accepted-fix budget before finding writes.
4. Pipeline triage/conservative vote and the shared publisher deliver pinned source output.
   Bind exact source targets, render the dated result summary and apply final vote.
5. The narrow `CompleteRunAsync` update completes source data without rebuilding payloads;
   source-envelope completion separately records fulfilled delivery. Data availability alone
   does not establish source completion.
6. Continue selected fixes in a private checkout under the **same worker PR claim and
   queue lease**, not a second queued execution. Fulfill source, fix and plain-reply obligations,
   then write the independent execution marker and acknowledge the queue.

Explicit drafts finish at their read-only boundary: no policy approvals, triage mutations
or automatic fix continuation. They require enabled verification and strict preflight/error
handling. Model abstention can remain Unverified in a completed draft; missing/malformed
verdicts, provider errors and strict context/budget failures are not successful verification.
Later explicit Human approval/publication is plain finding output only, never automatic edits.

New-format run-owned source envelopes are the source delivery authority, including zero-fix
runs; fix checkpoints reference that authority. Old-format `SourceReview` checkpoint readers
remain for drain, not a second writer for new operations. Resume pending source/checkpoint
work before completion-marker shortcuts. Use frozen payloads and receipts, not model replay
or replacement snapshots. A terminal preparation result does not prove reply delivery.

Contracts:
[NoFixSourceRuntimeTests.cs](../tests/ReviewForge.Service.Tests/NoFixSourceRuntimeTests.cs),
`Configured_no_fix_review_bootstraps_before_host_and_only_auto_approves_analyzer`,
`Configured_model_verdicts_gate_real_initial_policy_but_all_normal_runs_finish`,
`Worker_recovers_exact_old_source_before_marker_without_models_or_configured_fixes`,
`Configured_policy_disconnect_restart_uses_original_data_without_any_model_replay`,
`Optional_diagnostics_after_fulfilled_no_fix_source_do_not_withhold_marker_or_ack`;
[ReviewFixRoutingTests.cs](../tests/ReviewForge.Service.Tests/ReviewFixRoutingTests.cs),
`Manual_scope_is_exact_even_with_an_earlier_eligible_competitor`,
`Configured_automatic_homoglyph_fix_needs_no_command_and_never_uses_resolve_verification`,
`Configured_review_freezes_commands_before_source_publication_then_continues`;
[SourceRuntimeDataStoreTests.cs](../tests/ReviewForge.Infrastructure.Tests/SourceRuntimeDataStoreTests.cs),
`Fix_reference_requires_frozen_original_inputs_policy_and_exact_allocated_target`.

## Candidate trust and approval

Eligibility requires accepted validation, current-run payload/observation/head binding and
coherent server-owned evidence. `CandidateOrigin` is captured at ingestion; `DecisionOrigin`
is set at the authenticated Human boundary or internal Policy writer. Neither a rule name,
actor string, free-form provenance nor registered fixer is proof of trust.

| Evidence | Automatic normal approval | Explicit Human approval/publication |
| --- | --- | --- |
| Confirmed with bound server-verifier evidence | Eligible if no prior decision | Eligible |
| Deterministic with typed Analyzer origin and recognized analyzer identity | Eligible if no prior decision | Eligible |
| Coherent Unverified Model finding (including disabled verification/abstention) | Never | Plain publication only |
| Rejected, Failed, missing validation/payload/witness, unknown or contradictory origin | Never | Blocked; fresh valid evidence required |

A model-recorded `homoglyph/*` rule is **not** analyzer trust and cannot bypass verification.
A Human approval cannot repair technical rejection or missing validated witness. Human here
means the existing authenticated explicit approval boundary: a shared API key does not prove
physical human involvement. MCP publish is not approval. Current decision/head/version govern
unstarted output; automatic policy never overwrites Human rejection/deferral. Already attempted
output must reconcile even after a later decision changes.

Contracts: [FindingEligibilityTests.cs](../tests/ReviewForge.Core.Tests/FindingEligibilityTests.cs)
`Complete_status_candidate_decision_matrix_is_fail_closed_for_both_request_kinds`,
`Missing_unknown_contradictory_and_unbound_evidence_never_authorizes_new_output`,
`Policy_is_initial_eligible_approval_only_and_cannot_impersonate_human`;
[FindingPublisherTests.cs](../tests/ReviewForge.Core.Tests/FindingPublisherTests.cs),
`Public_module_rechecks_durable_authority_without_service_gates`;
[NoFixSourceRuntimeTests.cs](../tests/ReviewForge.Service.Tests/NoFixSourceRuntimeTests.cs),
`Configured_no_fix_review_bootstraps_before_host_and_only_auto_approves_analyzer`.

## Finding identity, comparison and one publisher

`DedupeKey` is rule ID + file + normalized snippet, not line number; host thread properties
carry it. It correlates findings, but does not prove that a discussion covers the same defect.
Comparison uses fresh Active/Pending discussions, a bounded fast-tier client and no repository
tools. Duplicate means the same underlying defect without materially new evidence/impact;
Uncertain is not duplicate. Closed/fixed discussions cannot suppress new findings.

Comparison is bounded to 100 findings, 64,000 prompt characters and 120 seconds overall;
invalid/oversized input and provider failure stop visibly rather than posting unchecked output.
Comparison metadata is separate from verification and approval and never advances the processed
human-comment watermark. A read-only compare action grants no approval or publication permission.

The Core `FindingPublisher` owns comparison-before-new-write, eligibility reread, frozen
ROOT/UPDATE intent, attempted-before-call fencing and receipts. UPDATE is bound to the exact
original current-bot target/root/body/anchor/key; it cannot silently become ROOT or choose another
same-key thread. New information updates an owned thread, never a human thread. Suggestions
use their fix range, not an inherited unrelated anchor.

Unknown external effects require positive exact current-bot evidence; an old matching key,
marker alone or later human comment is not proof of the attempted operation. Reconcile old-head
evidence read-only; never blindly repeat a disconnected write. Every new host mutation requires
final head and ownership checks after awaited metadata/intent reads. The final-read/write race
is a PR-host limitation, not a distributed atomic lock.

Contracts: [AnalysisTests.cs](../tests/ReviewForge.Core.Tests/AnalysisTests.cs),
`Key_is_stable_and_line_independent`;
[CompareFindingsStageTests.cs](../tests/ReviewForge.Core.Tests/CompareFindingsStageTests.cs),
`Uses_all_open_discussions_without_replacing_the_processed_snapshot`,
`Equal_keys_still_require_comparison_and_closed_threads_clear_old_suppression`,
`Budgets_and_cancellation_stop_comparison`;
[FindingPublisherTests.cs](../tests/ReviewForge.Core.Tests/FindingPublisherTests.cs),
`Final_metadata_awaits_cannot_authorize_a_stale_write`,
`Root_recovery_requires_literal_body_anchor_current_writer_and_root_operation`,
`Update_recovery_is_bound_to_original_target_root_and_exact_append`,
`Failed_cleanup_preserves_unknown_and_original_attempt_cannot_be_replayed`,
`Historical_attempts_reconcile_through_isolated_reader_and_never_create_new_intents`;
[SourceAttemptReservationTests.cs](../tests/ReviewForge.Infrastructure.Tests/SourceAttemptReservationTests.cs)
`Canonical_reservations_roundtrip_and_only_positive_no_call_can_rearm`,
`Real_stage_restarts_known_uncalled_reservation_after_read_fault` for durable source-attempt fencing.

## Dated summary and conservative vote

The summary is an **as-of source publication** snapshot with reviewed head, run identity and
service-relative dashboard path. An externally reachable absolute run URL is not configured;
the external clickable link was explicitly deferred beyond this cleanup. Separate ROOT, UPDATE, already-observed, duplicate-suppressed, pending Human,
rejected/failed/evidence-unavailable and planned continuation counts. Carried-forward identity
is not a new finding; an UPDATE is not a new thread; planned fixes are not already applied.

Pending/deferred/Human-rejected accepted findings, failed/missing evidence, unanswered threads,
uncertainty and unmet/unknown/missing acceptance-criteria verdicts remain attention-worthy:
WaitingForAuthor and an active summary. Verifier-rejected-only candidates can yield a clean
result if nothing else blocks it. Disabled verification alone does not block a zero-candidate run.
Before potentially clean output, reset to NoResponse when a configured clean vote will be used;
freeze and deliver the summary before final vote. `CleanRunVote=None` deliberately leaves the
prior vote untouched, even if stale. Unknown output or vote failure is not clean success.

Later REST/MCP plain publication changes neither this dated summary nor vote/status and starts
no edits. A new normal review is needed to refresh them. See the
[approved policy](publication-spike.md#5-proposed-summaryvote-policy-question-3-user-approval-required).

Contracts: [NoFixSourceStageTests.cs](../tests/ReviewForge.Core.Tests/NoFixSourceStageTests.cs),
`Original_source_policy_attention_summary_and_completion`,
`Human_judgment_never_auto_publishes_or_establishes_a_clean_run`,
`Clean_none_keeps_an_existing_waiting_vote_and_explains_the_dated_snapshot`;
[ReviewFixRoutingTests.cs](../tests/ReviewForge.Service.Tests/ReviewFixRoutingTests.cs),
`Suppressed_duplicate_has_no_automatic_edit_or_fabricated_source_binding`;
[RunDetailPageTests.cs](../tests/ReviewForge.Service.Tests/RunDetailPageTests.cs),
`Bulk_freezes_explicit_versions_including_hidden_selection_retains_unresolved_and_never_advances`.

## Authorized fixes and ordinary resolve

Automatic deterministic proposals require configured immutable creator/rule authorization
**and** eligible currently approved source findings. Only the registered homoglyph fixers
remain; other rule packs still drive model findings. A registered fixer cannot launder an
Unverified model finding. Denied edit eligibility grants no extra publication permission.

Creator `/fixit` is separate edit authorization for its exact active anchored thread and
command timestamp, not finding approval, not a PR-wide `/resolve`, and not “first thread”
selected by a count limit. Preserve unselected/deferred commands in the watermark. Freeze all
finite authorized candidates plus plain decline/budget obligations; spend budget on accepted
fixes, not declined/incomplete attempts. Source duplicates suppressed before any attempt skip
binding/edit rather than fabricate receipts.

Both Suggestion and CommitOnHead use private run checkouts. Suggestion restores temporary
bytes and publishes an ADO suggestion block; CommitOnHead retains accepted edits there for
commit. Recheck claim/lease immediately before push, require the remote source tip to match the
pinned head, and use fast-forward-only compare-and-swap. Never force-push, rebase or open a PR.
Persist canonical pushed outcomes before replies. Active `PushedFixes` storage/recovery remains;
started edits/output are recovery-only, never blind recommit/repush/repost. AI-drafted fixes are
labeled. AutoFix works with Resolve disabled and never runs `Resolve:VerifyCommand`.

Ordinary Resolve separately gates, acquires a private checkout, reconciles, collects, triages
read-only, plans bounded writes, edits/verifies, commits/pushes, replies and persists. Triage
has no edit/finding tools. Commenter authorization, changed-file anchors and writable manifests
bound edits. Human threads are not closed by default, and another person's thread is never
marked fixed. Operator verification has host privileges, unlike the agent (see operations).

Contracts: [FixContinuationTests.cs](../tests/ReviewForge.Core.Tests/FixContinuationTests.cs),
`Exact_command_scope_and_budgets_are_validated_without_expanding_writable_file`,
`Candidate_count_is_independent_of_budget_but_durable_acceptance_cannot_exceed_it`,
`Unreconciled_external_work_cannot_be_discarded`;
[ResolveStageBoundaryTests.cs](../tests/ReviewForge.Core.Tests/ResolveStageBoundaryTests.cs),
`Commit_push_rejects_claim_loss_and_remote_pin_mismatch_before_push`,
`Commit_push_rejects_claim_loss_at_the_push_boundary`,
`Triage_agent_registers_only_read_context_verdict_and_completion_capabilities`,
`Reply_never_marks_a_human_authored_thread_fixed`;
[ReviewFixRoutingTests.cs](../tests/ReviewForge.Core.Tests/ReviewFixRoutingTests.cs),
`Selected_source_is_plain_and_private_continuation_honors_both_origins_and_modes`,
`Selector_preserves_automatic_eligibility_without_checkout_writes`,
`Source_binding_never_uses_another_bots_thread_and_separates_old_target_from_current_edit_range`,
`Plain_decline_disconnect_remains_pending_until_exact_delivery_proof`;
[ReviewFixWorkerRecoveryTests.cs](../tests/ReviewForge.Service.Tests/ReviewFixWorkerRecoveryTests.cs),
`Original_claim_and_queue_lease_supervise_the_continuation_after_source_persistence`,
`Configured_commit_reclaim_is_ancestry_or_exact_reply_only_never_a_second_mutation`,
`Reclaimed_worker_checks_plain_output_before_marker_and_ack_without_rerunning_review`;
[LibGit2SharpGitOpsTests.cs](../tests/ReviewForge.Infrastructure.Tests/LibGit2SharpGitOpsTests.cs),
`Push_rejects_a_force_reset_to_an_ancestor_of_the_pinned_head`.

## Sandbox, prompts and verification

Agent tools have no shell or process execution. Reads are checkout-rooted, containment/symlink
checked and deny `.git`, `.env*`, `*.pem`, `*.key`, `secrets`. `HashLineEditor` shares guards and
requires hash anchors plus a per-run writable set (one anchored file for a commanded fix).
Initial pooled checkouts remain read-only; no edit may leave them dirty.

The independent Fast-tier verifier has read/search/diff/reference/context tools only, no edit,
finding recording or reused reviewer conversation. It preserves candidate observations;
confirmed/rejected/insufficient-context outcomes are not interchangeable. An explicitly rejected
suggestion removes only that field; unknown suggestion verdicts/abstention retain it. Ordinary
provider failure may complete as Failed/ineligible, not implicitly publishable; strict drafts fail.
Session budgets include retries, format repair, tool calls, time and input/output tokens (usage
or conservative UTF-8 estimates). One malformed response may be repaired within the same budget.
SDK hidden transient retries are disabled; the shared retry layer accounts for retries. Codex's
one-time credential refresh/resend after 401 remains distinct from repeating an authenticated generation.
Starting context character limits exclude fixed instructions/tool schemas; repository reads retain caps.
Only recognized analyzer-origin candidates and trivial runs skip model verification.

Embedded Scriban prompts/comments live under Core `Templates`; sanitization, budgets and guards
stay in C#. `Review:PromptOverridePath` is literal Markdown, never evaluated as Scriban, and
replaces only the PR review prompt, not fix/resolve triage/verifier policy. `RuleSetsPath` JSON
packs activate by extensions/paths/root markers; repeated overrides are filename-ordered, later
rules replace IDs and extension packs require unique IDs. The manifest lists packs/versions;
`get_rulebook` retrieves full rules. Findings require an active rule whose pack was retrieved;
`general.other` still requires its pack. Retrieval proves access, not correct model interpretation.

Default policy requires code-backed consequences, effective-control checks, impact-based severity,
factual descriptions, remediation in suggestions, secret suppression over verbatim snippets,
proportional fixes and evidence for performance claims/new infrastructure. Custom prompts own
that policy but retain manifest/retrieval guards. See [templates](../src/ReviewForge.Core/Templates/README.md),
[prompt audit](review-prompt-audit.md) and [evaluation guide](review-policy-evaluation.md).
Scripted tests do not establish live-model review quality.

Contracts: [RepoReadToolsTests.cs](../tests/ReviewForge.Core.Tests/RepoReadToolsTests.cs),
`Escape_outside_root_is_denied`, `ReadFile_denies_private_keys`,
`Grep_does_not_follow_symlinked_directory_outside_root`;
[HashLineEditorTests.cs](../tests/ReviewForge.Core.Tests/HashLineEditorTests.cs),
`EditFile_outside_writable_set_is_denied`, `WriteAllLines_reverts_byte_identically_with_cached_endings`;
[VerificationAgentTests.cs](../tests/ReviewForge.Core.Tests/VerificationAgentTests.cs),
`Verification_ignores_review_prompt_override_and_uses_staged_context_and_diff_read_tools`,
`Iteration_cap_allows_format_repair_then_preserves_draft_failure_policy`;
[RuleBookTests.cs](../tests/ReviewForge.Core.Tests/RuleBookTests.cs),
`RecordFinding_requires_successful_retrieval_of_its_own_pack`,
`Override_prompt_keeps_the_pack_manifest_and_requires_lookup`;
[PromptPolicyRegressionTests.cs](../tests/ReviewForge.Core.Tests/ReasoningTests/PromptPolicyRegressionTests.cs),
`Secret_suppression_has_explicit_precedence_over_verbatim_snippets`,
`Review_prompt_requires_evidence_and_selected_rule_exclusions`.

## Lease ownership and completion

In-process PR claims have no TTL; the owner releases in cleanup, restart clears them.
Durable queue leases are separate. Rejected **or throwing** renewal fences publication and
cancels the running execution as a failure. No silent engine/provider fallback is permitted.
Pooled checkout leases protect active heads; private OS-backed locks prevent another local
process's cleanup deleting a live private checkout.

Execution completion markers are independent of diagnostics, history expiry or payload
retention. No new agent conversation transcript store, endpoints or retention settings exist.
Pending output/checkpoints protect operational history from pruning; mere Human-waiting data
uses normal retention, not an indefinitely held worker claim. Drain pending old/new output,
scoped queue work and canonical pushed outcomes and back up before downgrade; never discard
obligations to make a DOWN migration succeed.

Contracts: [QueueLeaseHeartbeatTests.cs](../tests/ReviewForge.Service.Tests/QueueLeaseHeartbeatTests.cs),
`Rejected_or_throwing_renewal_marks_lost_before_fault_and_never_resets`;
[RepoCheckoutPoolTests.cs](../tests/ReviewForge.Core.Tests/RepoCheckoutPoolTests.cs),
`Startup_recovery_in_another_pool_cannot_delete_a_live_private_checkout`;
[NoFixSourceRuntimeTests.cs](../tests/ReviewForge.Service.Tests/NoFixSourceRuntimeTests.cs),
`Optional_diagnostics_after_fulfilled_no_fix_source_do_not_withhold_marker_or_ack`.
