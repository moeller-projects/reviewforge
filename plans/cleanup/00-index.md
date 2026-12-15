# ReviewForge cleanup plans — index

Implementation guides for maintainers and coding agents. Each concern states its preconditions,
steps, verification and done conditions; plans 08–10 explicitly split dependent or gated PRs.

The original recipes came from a 2026-12-07 snapshot. The confirmed clarification below supersedes
those choices and incorporates source inspection at `e2948e0d`. Diff hunks and old size estimates are
illustrative, not patches or proof of current compatibility; refresh callers against the implementation base.

**Status:** planning decisions confirmed; implementation is tracked in
[implementation-ledger.md](implementation-ledger.md). Plans 01, 02, 05, 06 and 07 are present in
`origin/main`; Plan 08a is implemented on `cleanup/08a-retire-fixit`. Plan 11a's coverage guidance
is implemented. Historical evidence in the ledger is scoped to its recorded base; the latest
lease-fencing verification is in [06-lease-fencing-progress.md](06-lease-fencing-progress.md).
Plan 04's upstream replacement is implemented on `feat/04-upstream-responses-client`; local locked
restore, Release build and all test/coverage gates pass. Live-provider adoption gates remain open
(see its execution snapshot in the ledger).
Live worker-crash recovery, lease timing and external dashboard/alert inventory remain
unverified. Conflict resolution itself is not fresh build/test evidence. Each unchecked task
requires its relevant execution authorization.

## Confirmed decisions

Context: duplicate editing/publication systems and obsolete controls obscure ownership and recovery.
Decision: retain one editing command and one review/publication flow, rather than move `/fixit` into
resolve or keep separate normal/draft engines. Reasoning: reduce duplication without trading away
intent, authorization or crash safety. Tradeoffs: mandatory verification adds cost/latency; defaults
and some config/API semantics change. Reuse scope: all ReviewForge REST, MCP, discovery and dashboard
review executions; resolve remains a separate opt-in bounded editing pipeline.

| Plan / interview | Decision | Required consequence |
|---|---|---|
| 03 | Fresh-empty-database baseline accepted for every deployment target | Initial schema editing is allowed for this rollout; if any target may reuse an old database, stop and re-evaluate. |
| 08 / Q1 | **Remove `/fixit` outright** | No alias, retirement reply or suggestion-only resolve mode. Keep explicit exclusion from ordinary-comment collection. |
| 08 | **Drop review CommitOnHead; retain opt-in `/resolve`** | 08a stops new review writes/push intents and moves commit identity to Resolve. 08r adds resolve-owned push intent/recovery before 08b drops legacy recovery/table. |
| 09 / Q2 | **Draft-first is in scope** | One review investigation/capture pipeline and one finding writer; 09c is required, not deferred to a spike. |
| 09 / Q3 | **Verified = confirmed AND realistic likelihood** | Model findings need Confirmed + Expected/Plausible. Theoretical/Unknown likelihood stays in the dashboard under Verified, regardless of severity. |
| 09 / Q4 | **Normal-review default is Verified** | REST, `enqueue_review` and discovery use configured policy; never hard-code All. Explicit draft entry points stay Manual. |
| 09 / Q5 | **Validated deterministic findings qualify** | Their evidence does not require another model pass. Fix suggestions still need author/rule authorization. |
| 09 / Q6 | **Verification is mandatory** | Remove `VerifyFindings:Enabled`. All bypasses likelihood filtering, not the verifier. Keep verification budgets. |
| 09 / Q7 | **Keep partial verification results** | Check up to the cap, keep unchecked findings Unverified and unpublished under every automatic policy. Actual stage failures still fail visibly. |
| 09 / Q8 | **Withheld drafts alone → NoResponse** | No approval or WaitingForAuthor solely for internal drafts; published issues and other existing blockers still affect votes. |
| 09 / Q9, Q14 | **Summary counts only; no dashboard links** | Do not expose withheld titles/details or raw model narrative. No dashboard base-URL setting. |
| 09 / Q10 | **`Review:PublishSummary` defaults false** | Findings, replies and votes remain independent. Resolve summaries are unchanged. |
| 09 / Q11 | **Manual publication updates votes** | After confirmed writes, use the common aggregate voting rules. Human approval alone does nothing externally. |
| 09 / Q12 | **One timestamped summary snapshot per run** | When enabled, first publication freezes counts/body; later batches do not edit/repost it. Disabling deletes no old comments. |
| 11 / Q13 | **Prune redundant switches only** | Make targeted fetch/trivial-diff skipping always on; subsystem plans remove their own retired keys. Defer operational/tuning pruning. |
| 10 | **Data decides pool removal** | Successful, representative measurements must show reuse below ~20% AND private p95 within ~2× pooled-fresh p95. Insufficient data blocks 10b. |
| 11a | **Keep 95% coverage; do not split README** | Delete tests with removed code; add meaningful remaining-behaviour coverage, never filler or dead engines. |
| Workflow | **Use `gh stack` for dependent PRs** | Do not make independent work wait on provider parity, legacy drain or checkout observation time. |

Human decisions remain authenticated, revision-scoped events; automatic publication is separate
provenance, not invented human approval. Capture/policy migration must preserve queued Manual work,
old history, gate skips, processed-comment watermarks and independent `RunExecutions` completion.

## Stacks

Independent work uses separate branches/stacks. Stack placement below is an ordering convenience
unless the hard-dependency column says otherwise. Do not execute later plans against an assumed
schema/package version just because a branch happens to sit above another branch.

| Unit | Layers (bottom → top) | Hard dependency / merge gate | Estimate reliability |
|---|---|---|---|
| **Stack A: docs/deletion** | 01 docs → 02 config shims → 03 profiling | Soft order for shared docs only; 01 Aspire startup check remains required; 03 uses the accepted fresh-database baseline | S/M; medium |
| **Standalone: 04** | Upstream Responses replacement | Exact package/wire parity + authorized smoke evidence; fallback is the bounded unused-member cleanup | M; low until compatibility is demonstrated |
| **Queue stack** | `cleanup/sqlite-queue` (05) → `cleanup/ttl-free-claims` (06) | 06 requires 05; lease ownership/expiry/stale-ack tests gate 06 | M/L; high fencing risk, no schema migration |
| **Standalone: 07** | Homoglyph-only fixers | No queue/provider dependency; migrate the service fixture too | M; medium |
| **Behaviour stack** | 08a retire `/fixit`/review pushes → 08r resolve push recovery → 08b drop legacy recovery → 09b shared writer → 09c draft-first | Starts after 06 + 07; 08b is safe only when every deployment target uses a fresh database; 09c is required | L; low until recovery/policy migrations are designed |
| **Standalone: 10a** | Successful/failure-classified checkout reuse telemetry | Merge early; identify retained queries/metrics before beginning the observation window | S; high |
| **Conditional: 10b** | Per-run checkouts | After 08b + 09c and representative 10a success-only measurements; no deletion by elapsed time alone | M; low until data/reaper design |
| **Standalone: 11** | 11a coverage rule · 11b two rollout-switch removals | No other hard dependency; coordinate shared option/pipeline edits | S; high/medium |

Critical path: **05 → 06**, plus **07**, then **08a → 08r → fresh-database-gated 08b → 09b → 09c**.
Only checkout removal continues through the post-change measurement gate to 10b. Plan 04, docs and
rollout cleanup cannot block that path merely because they used to share Stack A.

### Execution gates, not settled facts

- **03:** use the accepted fresh-empty-database baseline for every target. Do not claim compatibility
  with a reused database; if any target changes, re-evaluate the migration path before merge.
- **04:** implementer records exact package constraints and real factory/provider parity. Current
  source uses M.E.AI 11.1.0; general documentation is not version-specific wire evidence.
- **06:** implementer proves attempt-fenced renewal/acknowledgement and fail-closed false/exception/expiry.
- **08:** the accepted fresh-database baseline replaces the legacy-record drain/export gate for 08b.
  Every target must use a new database; Resolve intent/action records and `RunExecutions` stay intact.
- **10b:** deployment owner supplies retained, representative successful acquisition distributions,
  sample counts and observation conditions. Without them keep the pool and its operational controls.

Unknown compatibility/data outcomes remain explicit gates with the bounded paths above. Updating this
plan is not operational or PR authorization; current test/build authorization is recorded in the ledger.

| # | Plan | Branch | Risk |
|---|---|---|---|
| 01 | [01-docs.md](01-docs.md) | `cleanup/01-docs` | low (Aspire configuration) |
| 02 | [02-config-shims.md](02-config-shims.md) | `cleanup/02-config-shims` | none |
| 03 | [03-remove-model-profiling.md](03-remove-model-profiling.md) | `cleanup/03-profiling` | low |
| 04 | [04-upstream-responses-client.md](04-upstream-responses-client.md) | `feat/04-upstream-responses-client` | medium |
| 05 | [05-sqlite-only-queue.md](05-sqlite-only-queue.md) | `cleanup/sqlite-queue` | low–medium (durable default) |
| 06 | [06-ttl-free-claims.md](06-ttl-free-claims.md) | `cleanup/ttl-free-claims` | high (lease fencing) |
| 07 | [07-homoglyph-only-fixers.md](07-homoglyph-only-fixers.md) | `cleanup/07-fixers` | low |
| 08 | [08-fixit-via-resolve.md](08-fixit-via-resolve.md) | `cleanup/08a-retire-fixit` → `cleanup/08r-resolve-push-recovery` → `cleanup/08b-remove-commit-on-head` | high |
| 09 | [09-single-publication-path.md](09-single-publication-path.md) | `cleanup/09b-shared-finding-writer` → `cleanup/09c-draft-first` (required) | high |
| 10 | [10-per-run-checkouts.md](10-per-run-checkouts.md) | `cleanup/10a-checkout-reuse-metric`, `cleanup/10b-per-run-checkouts` | none / medium |
| 11 | [11-coverage-and-config.md](11-coverage-and-config.md) | `cleanup/11a-coverage-rule`, `cleanup/11b-config-prune` | none / low (breaking config) |

Branch names are suggested implementation slices, not branches created by this update. Stack A's
base hints are soft ordering; use separate PRs if useful. Preserve hard dependencies and operational
gates when choosing stack boundaries. With `gh stack`, bases follow the chosen ordered layers.

## Workflow with `gh stack`

For later, separately authorized Git/PR work only. Use Git 2.36+, authenticated GitHub CLI and the
installed extension's help. Official reference: <https://github.com/github/gh-stack>.

Confirm the intended remote; preserve `remote.pushDefault`. The examples assume it is already set
to that confirmed remote. Otherwise pass `--remote` on supported commands; checkout/trunk require
resolving the configuration explicitly with user consent. Do not assume `origin`, change config,
steal a branch checked out in another worktree, install tools, push or merge merely from this guide.

```bash
gh extension install github/gh-stack   # only if missing and installation is authorized
```

### Build Stack A

```bash
git switch main && git pull
gh stack init cleanup/01-docs          # creates the first layer (trunk = default branch)
# implement plan 01, commit
gh stack add cleanup/02-config-shims   # must be on the top layer
# implement plan 02, commit; add cleanup/03-profiling if using the soft docs/deletion stack
gh stack submit --auto                 # pushes the chosen layers and opens draft PRs
gh stack view --json                   # non-interactive order, PR links and state
```

Use each plan's PR-description template, replacing future-tense or assumed results with actual
behaviour changes and evidence. Keep independent 04/07/10a/11 out of this chain. Start the queue
stack separately with `cleanup/sqlite-queue`, followed by `cleanup/ttl-free-claims`.

### Fix review comments on a lower layer

```bash
gh stack checkout cleanup/03-profiling   # or: gh stack down / gh stack bottom
# fix, commit
gh stack rebase --upstack                # rebases every layer above onto the fix
gh stack push                            # force-with-lease per branch; PRs update
```

On conflict, resolve, stage, and run `gh stack rebase --continue`. `--abort` restores all branches.

### When `main` moves

```bash
gh stack sync     # fetches, reconciles, rebases/pushes and refreshes PR state
```

A zero exit from sync can still say `Sync aborted`; treat that marker as an aborted operation.
Inspect explicit state, do not prune or rewrite worktrees unasked.

### Merge

```bash
gh stack merge <pr-number> --yes --squash   # explicit target; merges it and eligible layers below
```

- Merge independent approved units without waiting on unrelated compatibility or observation gates.
- The behaviour stack can land 08a and 08r before 08b. Never merge 08b unless every deployment
  target is confirmed to use a fresh database, regardless of CI state; 09b/09c follow that base.
- Direct stack merges are all-or-nothing for the eligible target set. A configured merge queue can
  enqueue layers separately and selects its own method; do not promise atomic production deployment.

### Restructure

Keep independently gated work in separate stacks from the outset. `gh stack modify` is human TUI-only,
not an unattended agent command. If restructuring is needed, obtain approval and follow extension
recovery guidance; do not delete/reorder branches to bypass a hard dependency.

### Behaviour stack setup (current Plan 08a uses a local integration branch)

```bash
git switch main && git pull
gh stack init cleanup/08a-retire-fixit
# implement 08a, commit: retired command, no new review pushes, Resolve identity migration
gh stack add cleanup/08r-resolve-push-recovery
# implement 08r, commit: pre-push durable intent and ambiguous-outcome recovery
gh stack submit --auto
# Only after deployment, quiescence and the verified legacy drain:
gh stack add cleanup/08b-remove-commit-on-head
# implement 08b, commit; then add 09b and required 09c in order
gh stack submit --auto
```

### Standalone PRs (04, 07, 10a, 11a, 11b; conditional 10b)

Use the normal authorized PR workflow off `main`; no synthetic dependency on a docs/provider layer.
10b is standalone only after its explicit behaviour/data prerequisites pass.

### CI note

Every implementation layer runs the repository's actual CI matrix: **Ubuntu and Windows** at the
inspected baseline. Do not claim a third OS or unverified stack-event metadata. CI optimization is
out of scope. Use `.github/workflows/ci.yml` as the command/coverage source of truth.

## Definition of done (every plan)

The following commands are implementation verification, not operations performed by editing these
plans. Run them only when authorized; report exact unrun provider/OS/browser/deployment gaps.

```bash
# Core gates from .github/workflows/ci.yml; also retain its vulnerability audit and result checks
dotnet restore ReviewForge.slnx --locked-mode     # fails if packages.lock.json is stale
dotnet build ReviewForge.slnx --no-restore --configuration Release -warnaserror
for proj in tests/*/; do dotnet test "$proj" --no-build -c Release -p:CollectCoverage=true || exit 1; done
node --test tests/ReviewForge.Service.Tests/dashboard-*.test.mjs   # dashboard JS
# Search the removed symbols in the relevant live callers. Classify historical migrations,
# explicit absence/retirement assertions and these planning documents instead of demanding zero text matches.
```

When a plan adds or removes a package, refresh the lock files with
`dotnet restore ReviewForge.slnx --force-evaluate` and commit every changed `packages.lock.json`.

- [ ] Each test project still meets the **95%** line-coverage gate. If deleting well-covered code makes a project dip,
      add meaningful tests for the remaining uncovered code in the same layer. Never add assertion-free tests, and
      never keep dead code to hold coverage.
- [ ] README, AGENTS.md and live `docs/` contain no stale instructions; accurate retirement/release
      notes and historical migrations may name removed options/types. Fix every inbound deleted-file link.
- [ ] `config.toml` contains no removed key. Keep all deferred operational/tuning controls and feature
      authorization; do not remove checkout eviction keys before conditional 10b passes.
- [ ] Schema changes cover fresh creation, populated forward upgrades, repeated startup and the
      appropriate disposable migration/recovery cases. Never rewrite an applied baseline or use
      destructive down migrations as the production rollback procedure.
- [ ] New capture/policy defaults do not auto-publish old queued drafts, invent human approvals,
      suppress same-head normal review after Manual capture, or couple completion to diagnostics.
- [ ] Claim/lease/head-pin/fast-forward and no-transcript guarantees remain intact. Intent ambiguity
      is visible and reconciled, not automatically retried or hidden behind a fallback.
- [ ] Commit messages follow Conventional Commits (repo rule); the PR's first line names behaviour changes.
- [ ] No test/build/provider/sandbox/deployment success is claimed without its actual authorized evidence.

## Analysis findings — disposition

| Finding | Disposition in these plans |
|---|---|
| F1: baseline teardown after raw-table removal | 03 changes creation/Down together and adds absence/down/reinitialize coverage. |
| F2: lease exceptions, stale renewal/ack and same-run attempts | 06 requires fail-closed deadline checks and attempt-fenced ownership across port/store/worker. |
| F3: Resolve still depends on AutoFix identity | 08a moves identity, DI, validation, fixtures and deployment keys together. |
| F4: durable fix outcomes | `/fixit` suggestion state is unnecessary; 08r must add resolve-owned pre-push intent/recovery. |
| F5: legacy drain can stall or race new writers | 08a stops new writes; 08b is allowed only under the accepted fresh-database premise for every target and intentionally drops legacy rows. |
| F6: suggestion coordinate/mixed-edit hazards | No new path: `/fixit` is removed, not implemented in resolve. |
| F7: shared writer loses Unknown/original-attempt semantics | 09b preserves owned updates, frozen provenance, independent audit IO and conservative reconciliation. |
| F8: draft-first is a behaviour redesign | Required 09c includes the confirmed policy, migration, verifier, vote, summary and caller matrix. |
| Additional fixture/docs/measurement gaps | 01/04/05/07 correct inventories; 10 classifies successful samples and preserves live checkout protection. |
| Broad tuning-option pruning / summary links | Explicitly deferred/excluded by confirmation; no hidden follow-up implementation in this cleanup. |
