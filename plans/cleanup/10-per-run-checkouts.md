# Plan 10 — Measure checkout reuse, then switch reviews to per-run checkouts

| | |
|---|---|
| Branches | `cleanup/10a-checkout-reuse-metric` (standalone off `main`; merge early) → conditional `cleanup/10b-per-run-checkouts` (after 08b and 09c) |
| Commits | 10a `feat(telemetry): tag checkout acquisitions as reused or fresh` · 10b `refactor(workspaces): per-run checkouts for every pipeline` |
| Risk | 10a none · 10b medium (disk and latency profile changes) |
| Size | 10a S; 10b M with low estimate reliability until measurements and reaper design are recorded |

## Goal

Find out whether pooled per-head checkouts earn their roughly 1k lines. If they don't, give every run a private
checkout cloned from the local mirror and deleted at the end of the run.

## Why it might not pay off

The pool caches one working tree per (repo, head SHA). It needs `CheckoutLeaseStore` (process and OS file locks),
`CheckoutSizeCache`, `CheckoutEvictionPolicy` (age, per-repo count, total bytes), `CheckoutEvictionExecutor` (294) and
`CheckoutEvictionWorker`.

A pooled checkout is reused only when a second run needs the **same head**. The review gate skips unchanged heads,
so reuse happens on forced re-runs and a manual draft followed by a normal review of the same head.
Verification runs inside a review's existing checkout; it is not a separate acquisition. Plan 09 changes
review policy and workload, so collect representative post-change measurements before deciding.
Reuse may be rare, but today's metric cannot establish that: the reuse and clone paths record
identical tags (`kind=pooled`, `warmed=…`).

The private path already exists and is proven. `AcquirePrivateAsync` clones from the mirror into
`{root}/private/{runId}`, deletes on lease disposal, and orphans are reaped at startup
(`ReapOrphanedPrivateCheckouts`). Resolve runs and CommitOnHead reviews use it today.

## 10a — Make reuse visible

```diff
--- a/src/ReviewForge.Core/Telemetry/ReviewForgeTelemetry.cs
+++ b/src/ReviewForge.Core/Telemetry/ReviewForgeTelemetry.cs
     public const string TagWarmed = "warmed"; // true when a discovery mirror warmup prefetched this head
     public const string TagKind = "kind"; // pooled | private (checkout metrics)
+    public const string TagReused = "reused"; // pooled checkouts: true when an existing per-head tree was reused
```

```diff
--- a/src/ReviewForge.Core/Workspaces/RepoCheckoutPool.cs
+++ b/src/ReviewForge.Core/Workspaces/RepoCheckoutPool.cs
@@ reuse fast-path
                 _Fs.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                 CheckoutTelemetry.CheckoutAcquireMilliseconds.Record(
                     Stopwatch.GetElapsedTime(started).TotalMilliseconds,
-                    new TagList {{ReviewForgeTelemetry.TagKind, "pooled"}, {ReviewForgeTelemetry.TagWarmed, warmed}});
+                    new TagList {{ReviewForgeTelemetry.TagKind, "pooled"}, {ReviewForgeTelemetry.TagWarmed, warmed}, {ReviewForgeTelemetry.TagReused, true}, {ReviewForgeTelemetry.TagResult, "success"}});
                 return new RepoCheckout(path, new CheckoutLease(lockLease));
@@ clone path
                     _Sizes.RefreshCachedSize(repoPath);

                     CheckoutTelemetry.CheckoutAcquireMilliseconds.Record(
                         Stopwatch.GetElapsedTime(started).TotalMilliseconds,
-                        new TagList {{ReviewForgeTelemetry.TagKind, "pooled"}, {ReviewForgeTelemetry.TagWarmed, warmed}});
+                        new TagList {{ReviewForgeTelemetry.TagKind, "pooled"}, {ReviewForgeTelemetry.TagWarmed, warmed}, {ReviewForgeTelemetry.TagReused, false}, {ReviewForgeTelemetry.TagResult, "success"}});
                     return new RepoCheckout(repoPath, new CheckoutLease(lockLease));
```

- [x] Tag failed acquisitions `result=failure`; never classify them as successful fresh clones.
      Tag successful private acquisitions `result=success` too, and record failure separately.
- [x] Test reuse, fresh pooled, private and failed measurements with `MeterListener`. Verify the
      denominator excludes failed/unclassified acquisitions and the second same-head success is reused.
- [ ] Save the backend-specific query and identify a metrics sink that retains histogram
      counts/buckets through the observation window. A transient Aspire session or an absent OTLP
      exporter is not two weeks of retained evidence. Do not add an application-side checkout telemetry database.

**Implementation status:** Checkout acquisition samples now include bounded `kind`, `result`, `warmed`
and (pooled only) `reused` tags. Cancellation is a separate `result=cancelled`; only `result=success`
with an explicit pooled `reused` value belongs in the reuse denominator. The repository has no owned
metrics dashboard and production sink/retention have not been inspected or selected; this operator
gate remains open.

### Read the data (after about two weeks of normal traffic)

The histogram is `reviewforge.checkout.acquire_ms`. In the Aspire dashboard or Azure Monitor, compare:

| Question | Query idea |
|---|---|
| Reuse rate | successful `reused=true` count / (successful `reused=true` + successful `reused=false` counts), `kind=pooled` |
| Cost of a fresh pooled clone | successful `kind=pooled, reused=false` duration distribution |
| Cost of a private clone | successful `kind=private` duration distribution from comparable repositories and mirror/network conditions |

**Decision rule:** do 10b if reuse is under about 20% **and** private p95 is within about 2× pooled-fresh p95. Otherwise keep
the pool, close 10b, and record the numbers here. Record window, successful sample counts, repository
mix, warmup/cache conditions, failures and limitations. Do not average per-repository p95s into a
fleet p95 or compare unrelated workloads. An insufficient sample leaves 10b blocked; calendar time
alone is not evidence. Remeasure if plan 09 materially changes the acquisition pattern.

## 10b — Per-run checkouts (only if the data says so)

### Steps

- [ ] `PipelineDefinition`: set `CheckoutMode.Private` for the unified review pipeline from 09c (resolve already uses it).
      Then delete the `CheckoutMode` enum and the parameter in `PrepareRepositoryStage`, since every run is private.
- [ ] `RepoCheckoutPool`: delete the pooled `AcquireAsync` path (reuse fast-path, per-head directory layout,
      `CheckoutLease`). Rename `AcquirePrivateAsync` → `AcquireAsync`. The class can become `RepoCheckoutProvider`.
- [ ] `CheckoutLeaseStore`: remove pooled leasing, but retain protection for active private checkouts
      and same-run retries. A durable request can reuse a run ID after a crash; uniqueness is not a
      reason to delete the lease. Remove OS locking only after proving the documented single-instance
      startup/sweep contract still prevents deletion of a live checkout; retain necessary in-process ownership.
- [ ] Delete `CheckoutSizeCache`, the pooled parts of `CheckoutEvictionPolicy` and `CheckoutEvictionExecutor`
      (age, per-repo count, total bytes). `KeyedLockPool` stays: `LibGit2SharpGitOps` uses it for mirror locks.
- [ ] `CheckoutEvictionWorker`: either retain a private-orphan sweep that requires BOTH age and an
      unheld lease, or use startup-only reaping and remove the worker. Never delete merely by age.
      Test a long-running active checkout older than `PrivateMaxAgeMinutes`.
- [ ] Config: remove `Workspace:Checkout:MaxAge`, `MaxCheckoutsPerRepo`, `MaxTotalBytes` and `SweepInterval` (if the worker
      goes). Keep `Enabled` + `PrivateMaxAgeMinutes`, or drop the whole `[Workspace.Checkout]` table if the reaper is
      startup-only.
- [ ] Discovery warmup (`Discovery:Warmup*`) **stays**: it prefetches the *mirror*, which per-run clones still use.
      Update `DiscoveryService`'s `HasCheckout` fast-path when pooled checkout existence ceases to be
      meaningful; do not leave a deleted pool-layout API in the warmup caller.
- [ ] Mirrors are not evicted today, which is unchanged. Note it in the README as a known gap if disk is a concern.

### Tests (10b)

- [ ] Delete the pooled reuse, per-head layout and eviction policy/executor tests (age, count, bytes).
- [ ] Keep or port: private checkout created at head SHA, deleted on dispose, orphan reaped at startup, concurrent runs
      of the same PR get separate directories.
- [ ] `PrepareRepositoryStage` tests: every pipeline gets a private checkout. Cover repeated attempts
      of one run, active-over-age reaper protection, clone/disposal failures, and preserved mirror warmup.

## Verification

```bash
git grep -n "CheckoutMode\|CheckoutSizeCache\|MaxCheckoutsPerRepo\|MaxTotalBytes" -- src tests README.md   # → nothing after 10b
```

Manual: run three reviews in parallel on different PRs of one repo. Each gets its own `private/{runId}` directory,
and all three directories are gone afterwards.

## Acceptance criteria

- [x] 10a: the metric distinguishes reuse.
- [ ] 10a: a backend-specific dashboard or saved query exists and retains data through the observation window.
- [ ] 10b: run completion disposes its working tree. Crash or failed-cleanup leftovers are visible
      and reaped safely; cleanup failure never authorizes deleting a live lease.
- [ ] 10b: review p95 duration hasn't regressed by more than the measured private-clone delta.

## PR descriptions

> **10a.** Adds successful/failed acquisition classification and pooled `reused` tags to
> `reviewforge.checkout.acquire_ms`, with a retained query for representative reuse/latency measurement.
> No checkout-behaviour change; 10b remains conditional.

> **10b.** Measured pooled-checkout reuse was X% over N runs, and private clones cost Y ms p95. Every pipeline now
> uses a per-run private checkout deleted at the end of the run. Removes the pooled checkout cache, its size cache
> and its age/count/bytes eviction (≈ 500 lines) and the `Workspace:Checkout:{MaxAge,MaxCheckoutsPerRepo,MaxTotalBytes,SweepInterval}` keys.
