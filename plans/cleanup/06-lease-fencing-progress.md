# Lease fencing execution ledger

## Workspace and authorization

- User requested implementation of `06-lease-fencing-implementation.md` after explicitly authorizing restore/build/tests.
- Reusing the existing harness-owned linked worktree (creation time unknown); preserving it.
- Started on `cleanup/sqlite-queue` at `cbf0d74c`; switched to existing `cleanup/ttl-free-claims` at `584f439c` to reuse its implementation. The only pre-existing untracked file was this session's requested implementation plan; preserved unchanged except later execution-status updates.
- No commits, pushes, merges, deployment, production migration, or live Azure DevOps/provider calls authorized by this request.

## Preflight rulings

- Ruling: candidate already implements the queue port, token-in-ClaimedBy storage, TTL-free PR ownership and heartbeat — retain/review it instead of duplicating implementation — missing race evidence must still be added.
- Ruling: existing TEXT ClaimedBy stores per-attempt tokens without DDL; do not rewrite baseline schema or add an unnecessary migration. Mixed old/new writers remain prohibited.
- Ruling: execute worker/heartbeat/SQL corrections inline with independent read-only review gates. T05 Core write-boundary work can run concurrently in a strictly disjoint scope because it consumes the existing unchanged PublishGuard delegate contract; no Service/Infrastructure edits are delegated.
- Ruling: immutable resolve push recovery is owned by Plan 08r. Here, use an explicit PushUnconfirmed action intent before pushing and fail closed on replay/collection until operator reconciliation. This is a conservative safety stop, not automatic remote-evidence recovery; mutable action rows and mixed-version deployments remain limitations.
- Ruling: pruning an unresolved action would erase the new replay fence. Exempt its run from retention until explicit disposition; keep ordinary pruning unchanged. Real SQLite and the shared fake both failed the new regression before the corresponding fixes and now pass.

## Baseline verification

At `584f439c`, Windows/.NET 11.0.101:

- Release solution build (`--no-restore -warnaserror`) passed without warnings/errors.
- Core, Infrastructure, Service and Architecture tests passed with `--no-build --no-restore -p:CollectCoverage=true -p:CoverletOutputFormat=cobertura`.
- Line coverage: Core 96.04%, Infrastructure 95.88%, Service 97.56%; Architecture exempt.
- Candidate baseline logs: `/tmp/lease-candidate-{core,infrastructure,service,architecture}.log`; build log `/tmp/reviewforge-lease-candidate-build.log`.

- Ruling: a post-marker-commit gate exposed a stale-finalizer overwrite race. Once the independent completion marker and terminal run are committed, preserve that authoritative outcome even if lease loss or an exception is observed afterward. Emit a warning and leave stale acknowledgement fenced; never downgrade the durable result. Pre-marker loss still stops execution. This refines the earlier review's demand to mark finalization-time loss Failed: doing so after the marker is visible would corrupt successor-observed success.

## Task status

- T01 candidate audit: independent review found delayed-renewal, preflight cancellation, disposal-release, finalization and actual-write-boundary defects. Retain the sound queue-token and PR-attempt ownership design; do not treat the original candidate's checked acceptance prose as proof.
- T02 durable queue fencing: added same/separate-instance successor renewal/ack; separate renewal, acknowledgement and reclaim just-before/at/after deadline matrices; wrong-token checks. Full Infrastructure suite passed; no production queue SQL change needed.
- T03 PR attempt ownership: added competing atomic-transfer and enqueue-rollback assertions; real same-run two-worker SQLite scenario proves retiring A prevents B execution, neither stale A nor conflicting B consumes recoverable work, and later finalized recovery does not reexecute.
- T04 heartbeat/lifetime: observed regression failures before fixes for late-renewal validity, missing preflight cancellation and disposal-stranded PR ownership. Added an independent expiry watch so blocked renewal cannot suppress cancellation; its regression failed before implementation. Corrected worker tokens, owner-release finally, serialized latest-handle ack, and sticky-loss no-ack. Independent review caught the post-marker terminal-overwrite race; both normal-return and throw-after-commit gated regressions failed before preserving the authoritative result. Failure-persistence and blocked-ack tests now cover the remaining lifecycle boundaries. Renewal-success and cancellation-entry test races were corrected to synchronize on actual installation/cancellation. Integrated Service suite passed.
- T05 external write boundaries: real-stage regressions failed before fixes, then passed. Independent Core review approved; accepted optional bot-status reconciliation limitation is documented. Retention was additionally hardened so unconfirmed evidence cannot disappear merely by age. No new schema or distributed-lock service.
- T06 integration/docs/verification: README, dashboard and migration guidance updated; local integrated verification passed. Fresh final whole-branch review approved with no findings after the fix pass; Ubuntu CI/live deployment gates remain open.

## Claim/release and write audit

- Submission and discovery release their enqueue reservation on exceptions/rejection; accepted work transfers the reservation atomically to the dequeue token. A late reservation rollback cannot release that token.
- Worker cleanup releases its exact attempt token inside a finally around context disposal, even if acknowledgement or disposal throws. Failed preflight releases only its original reservation, not another active attempt.
- Draft compare/publish/reconcile, single/batch finding decisions and pushed-fix recovery retain final ownership checks and their own matching finally releases; none starts an in-process claim-renewal timer.
- Production queue renew/ack callers accept QueueLease only. Searches found no old ClaimHeartbeat, claims.Renew or retired in-process expiry/renewal instrument references in src/tests.
- Triage replies recheck after dedupe reads; status writes retain their own final check. Findings recheck after fix/suggestion/command dedupe reads and retain individual post/update/summary/status/vote checks.
- Resolve replies recheck after saved reply text and before each optional bot-thread status write. Confirmed replies use independent bookkeeping before that optional status operation.
- Review push retains its pre-send intent, head pin/CAS, post-intent guard and independent confirmation. Resolve adds a pre-send unconfirmed action plus post-intent guard and independent confirmed/rejected outcome persistence. Ambiguous sends are not blindly retried.
- An already-started remote operation may finish after loss. Confirmed finding/update/reply announcements retain bounded independent bookkeeping. This does not make unkeyed review summaries exactly-once.

## Integrated verification

All commands ran locally on Windows after the production-code changes:

- `dotnet build ReviewForge.slnx --no-restore --configuration Release -warnaserror`: passed, no warnings/errors (`/tmp/lease-final-build.log`).
- Separate Core, Infrastructure, Service and Architecture test projects with Release `--no-build --no-restore -p:CollectCoverage=true -p:CoverletOutputFormat=cobertura`: all passed (`/tmp/lease-final-{core,infrastructure,service,architecture}.log`).
- Line coverage: Core 96.10%, Infrastructure 95.88%, Service 97.57%; Architecture exempt. No thresholds/exclusions weakened.
- fnm-managed Node 24.21.0 `node --test tests/ReviewForge.Service.Tests/dashboard-*.test.mjs`: passed (`/tmp/lease-final-dashboard.log`). No dependency installation was required.
- Focused Service ownership/heartbeat/worker race suite repeated three times with Release `--no-build --no-restore -p:CollectCoverage=false`: all passed (`/tmp/lease-races-repeat-{1,2,3}.log`).
- `git diff --check`: passed. Test/log/build artifacts remain ignored; only intended source/tests/docs and the requested plan/ledger are changed.
- Fresh final whole-branch static review of `cbf0d74c..HEAD` plus tracked/untracked edits: approve, no findings. It independently inspected code/assertions but did not rerun tests. Prior scoped review findings received regression-tested fixes; optional status reconciliation is the documented accepted minor limitation.

## Verification limits and accepted minor findings

- Ubuntu CI, live crash/disk behavior, cross-host safety and Azure DevOps in-flight ambiguity were not exercised. Single-instance deployment remains required.
- Optional bot-thread fixed status may remain active after a recorded reply if ownership is lost; do not repost that reply to complete a cosmetic status operation. This conservative limitation is accepted/documented.
- Unkeyed review summaries can duplicate on replay; no blanket exactly-once claim is made.
- Unconfirmed resolve actions are now protected from age-based pruning, but still are not immutable PR/ref/pinned-head recovery records. Plan 08r automatic reconciliation remains deferred. Operator-reviewed disposition is required; no new public disposition endpoint is added.
- Older binaries cannot parse PushUnconfirmed and do not enforce the new ownership rules. Stop all writers and assess evidence/binary compatibility before rollback; no production operation was performed.
- User subsequently authorized committing and pushing these reviewed changes on `cleanup/ttl-free-claims`. No merge or deployment was requested; the harness-owned worktree is preserved.
