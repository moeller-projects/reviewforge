# Autonomous comment resolution

For operators enabling code changes and PR authors requesting them. Resolve is the only
ReviewForge path that edits a checkout, creates commits, and pushes. Normal reviews can
publish deterministic suggestions but cannot apply them.

## Enable a triage-first rollout

Resolve is disabled by default. Before enabling it:

1. Configure `Resolve:AllowedAuthors` with immutable ADO PR-creator IDs, plus a nonblank
   `Resolve:CommitAuthorName` and `Resolve:CommitAuthorEmail`. Startup rejects an enabled
   pipeline without them.
2. Choose who may drive edits. An empty `Resolve:AllowedCommenters` allows only the PR creator;
   an explicit list restricts authorized commenters. Do not copy discovery's broader creator
   policy into this list without reviewing it.
3. Set `Resolve:MaxWritableFiles=0` for triage-only operation. No fix can enter the writable set.
   Review triage and evidence-downgrade metrics before increasing it.
4. Decide whether to require `/resolve` commands and enable discovery. These are separate
   choices: `RequireCommand` filters collected comments; `DiscoveryEnabled` permits automatic
   resolution discovery and deferred retries.
5. Keep `SetFixedStatus=false` unless the intended bot-thread status behavior is approved.
   Human threads remain open; the bot must not resolve another person's thread.
6. Restart after changing options. Authorize a designated test PR separately before enabling
   writes; an ordinary smoke test can otherwise push code.

This TOML fragment starts a triage-only rollout after replacing the placeholders. Merge it
into the deployment's private configuration, not the public repository config:

```toml
[Resolve]
Enabled = true
AllowedAuthors = ["<immutable ADO creator ID>"]
CommitAuthorName = "Review[bot]"
CommitAuthorEmail = "<bot email>"
MaxWritableFiles = 0
RequireCommand = true
DiscoveryEnabled = false
SetFixedStatus = false
```

Defaults and advanced limits are in the [configuration reference](configuration.md#optional-features).
Authorization arrays merge by indexed key across configuration providers; inspect the full merged
list before changing who can cause edits.

## Request a resolution

For new requests with `RequireCommand=true`, only active threads whose latest human comment
is a creator-authored `/resolve` command enter collection and triage. Text after the command
is the request. Previously deferred active threads are an exception: they may be collected
again without a new command, including when their latest human comment is plain text.
With `RequireCommand=false`, other eligible human comments can be triaged and answered;
edit authority remains restricted.

Discovery and command-triggered runs require the immutable creator allowlist and comment
watermark. Automatic deferred retries require `Resolve:DiscoveryEnabled=true`; their watermark
is cleared so the active thread can be collected again. Manual submissions can collect deferred
threads without enabling discovery; authorization and edit/push guards still apply.

An authenticated manual `POST /resolutions` bypasses the creator allowlist and watermark,
but still rejects drafts, respects command filtering, and shares the PR claim with reviews.
It does not bypass an existing pending push intent or other edit/push guards. Discovery and
resolution submission are API-key-only; a dashboard session cannot submit them.

## Pipeline and edit boundaries

The [pipeline definition](../src/ReviewForge.Service/Pipelines/PipelineDefinition.cs) selects
these stages in order:

| Phase | Behavior |
|---|---|
| Fetch / gate | Fetch context; check draft, author, watermark, requested head, and pending push evidence |
| Prepare / collect | Acquire a private run checkout and refresh eligible human comments |
| Triage / plan | Read-only evidence review; enforce commenter authorization, anchors, changed files, manifest, and run budgets |
| Apply / verify | Use hash-anchored edits only within planned writable files; optionally run operator-configured verification |
| Begin / commit / push | Persist a run shell; commit by configured granularity; require the PR claim, pinned head, and fast-forward compare-and-swap |
| Reply / persist | Persist outcomes before replies, reconcile prior announcements, and finalize the run |

When [cross-repository context](reviews.md#cross-repository-context) is enabled, triage and edit
passes can list, grep and read other organization repositories' cached default branches. These
repositories remain read-only supporting context: they never enter the writable set, build inputs,
commit paths or push targets. Freshness/commit metadata must be checked across tool calls.

Resolve triage has no edit or finding-recording tools. The edit pass uses `HashLineEditor`
with the same checkout containment and deny rules as agent reads. The agent has no shell
and never invokes external processes. AI-drafted commits/replies are labeled.

`Resolve:VerifyCommand` is an optional argv array executed by the host, never through a
shell. It runs PR-controlled checkout content with the service account's permissions and
inherited environment. **It is not a sandbox.** Isolate the service identity and keep secrets
out of that execution environment. Its timeout does not limit those privileges.

## Recover an uncertain push

A run persists an immutable, bounded `ResolvePushIntent` before the external push. It captures
the pinned head, branch, commit IDs, per-thread actions/reply text, and summary. Successful
confirmation records the remote outcome before replies. An ambiguous transport/cancellation
failure leaves the intent intact; no success reply is posted on that assumption alone.

Pending unconfirmed or unreplied intents block further Resolve work, including manual runs.
Retention preserves their run/evidence until confirmation and announcements are complete.
Do not delete an intent, rerun edits, or retry a push to discover whether it succeeded.

Discovery performs recovery independently of eligibility for new review/Resolve work:

1. Acquire the PR claim and a private checkout.
2. Check whether every captured commit is reachable on the recorded remote branch.
3. Confirm only proven reachable intents. Missing ancestry can result from a later force-push;
   it is not proof that the original push failed.
4. Reconcile or post the captured thread replies and summary with publication markers.
   Recovery does not call an agent, edit files, create commits, or push.

`POST /reviews/discover` reports recovery separately in `resolvePushRecoveries`, with
`completed`, `unresolved`, `busy`, or `failed` status and partial progress counts. It can post
captured announcements; it is not a read-only diagnostic operation. The dashboard shows the
latest completed sweep's process-local snapshot without itself running recovery.

If recovery remains unresolved, stop writers and preserve/export the evidence before an
operator-reviewed disposition. Do not convert an unreachable commit into a rejected push
without evidence. Legacy `PushUnconfirmed` action rows also remain fail-closed and require
operator disposition; they do not have the immutable intent needed for this recovery path.
Older binaries may not understand those outcomes. Mixed-version writers and blind binary
rollback are unsupported. After a confirmed reply, lease loss can leave its optional bot-thread
status update unapplied without reposting the reply.

Implementation: [ResolvePushRecovery](../src/ReviewForge.Core/Resolve/ResolvePushRecovery.cs),
[recovery service](../src/ReviewForge.Service/Discovery/ResolvePushRecoveryService.cs), and
[push stage](../src/ReviewForge.Core/Resolve/Stages/ResolveCommitPushStage.cs).
