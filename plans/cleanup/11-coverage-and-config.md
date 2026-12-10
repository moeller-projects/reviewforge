# Plan 11 — Keep the coverage rule and prune redundant rollout switches

| | |
|---|---|
| Branches | `cleanup/11a-coverage-rule` · `cleanup/11b-config-prune` (standalone off `main`; coordinate shared-file edits, no Stack A dependency) |
| Commits | 11a `docs(agents): coverage rule for deletions` · 11b `refactor(config)!: remove redundant rollout switches` |
| Risk | 11a none · 11b low, but breaking configuration for removed keys |
| Size | 11a S / high estimate reliability; 11b S / medium estimate reliability after caller inventory |

Confirmed decisions: keep the **95%** coverage gate, remove redundant feature/rollout switches only,
**defer broad operational/tuning pruning**, and **do not split the README**. Mandatory verification
and optional review summaries are explicit product decisions in plan 09, not speculative config growth.

---

## 11a — Coverage rule (gate stays at 95%)

No threshold change: `tests/ReviewForge.{Core,Service,Infrastructure}.Tests/*.csproj` keep `<Threshold>95</Threshold>`.

The gate once caused unused members to be kept "with dedicated tests" (old `cleanup-follow-ups.md`, finding 4).
Write down how deletions interact with the gate, so that doesn't happen again:

```diff
--- a/AGENTS.md
+++ b/AGENTS.md
@@ rule 5
 5. **Coverage gate.** Every production-code test project enforces ≥95% line coverage
    (coverlet `Threshold=95`) on its own SUT assembly across all operating systems.
+   Delete tests together with the code they cover. Never keep unused production members to
+   hold coverage, and never add assertion-free tests to reach the gate. If a deletion drops a project
+   below 95%, add meaningful tests for remaining uncovered behaviour in the same PR.
```

- [ ] Same sentence in README "Tests and coverage gate" (≈ 641).

---

## 11b — Remove only redundant rollout switches

The old proposal to hard-code every untuned option is out of this cleanup. Repository defaults alone
do not prove that no deployment uses an operational escape hatch. Remove the two rollout controls below;
keep tuning/operational controls unchanged until a separate, evidence-backed follow-up is approved.
Plans 03/05/08/09 own their retired subsystem keys; plan 10b owns checkout keys ONLY if its data gate passes.

### Method

For each in-scope removal, grep every consumer/fixture, remove the binding/property/obsolete branch,
and update TOML, environment-override documentation, validation and tests in the same commit. Record
its fixed behaviour and breaking-config effect. Inspect deployment overrides through an authorized,
redacted configuration inventory; never dump credentials or assume unknown settings were unused.
This inventory informs migration notes, not an expansion into the deferred tuning list.

### In-scope removals and ownership

| Key | Confirmed result | Owner |
|---|---|---|
| `Git:TargetedFetchEnabled` | Always on, matching shipped configuration; remove the obsolete rollout-off path without weakening required fetch validation/recovery | 11b |
| `Review:TrivialDiffSkipEnabled` | Always on; retain deterministic analysis and honest no-model-work diagnostics | 11b |
| `ModelProfiling:*` | Subsystem removed, not silently retained as options | 03 |
| `Persistence:QueueMode` | Production queue is SQLite only | 05 |
| AutoFix command/CommitOnHead keys | Removed; commit identity moves to Resolve, not deleted | 08a/08b |
| `VerifyFindings:Enabled` | Removed because verification is mandatory, including Manual and All | 09c |
| Pooled checkout eviction keys | Remove ONLY if 10b's measured decision passes | Conditional 10b |

### Deferred: keep these controls unchanged

- `Persistence:JournalMode`, including the existing `Wal` / `Delete` choice.
- `Review:GrepMaxMs`, `GrepMaxLines`, `MaxDiffChars`, `MaxDiffCharsPerFile`, `MaxDiffBytes`,
  `MaxDiffBytesPerFile`. Byte limits bound diff/IO work and character limits bound prompt content;
  they are not interchangeable safeguards.
- `Discovery:WarmupConcurrency`, `WarmupMaxPerSweep`, `FailureBackoffBase`, `FailureBackoffMax`,
  `MaxDegreeOfParallelism`; keep `WarmupEnabled` too.
- `Resolve:TriageBatchSize`, `Host:StaleShellMinutes`, `Reasoning:GovernorAcquireTimeoutSeconds`.
- Remaining verification budgets, checkout controls while the pool remains, credentials/paths,
  provider/model choices, `Review:CleanRunVote`, prompt/rule overrides, discovery scope, worker/rate
  limits and explicit feature opt-ins including `Resolve:Enabled` / `AutoFix:Enabled`.

Plan 09 adds the deliberately selected `Review:PublishPolicy` (default `Verified`) and
`Review:PublishSummary` (default `false`). Keep both. There is NO dashboard URL setting, comment-edit
feature, unverified automatic-publication bypass or new tuning knob in this cleanup.

### Steps

- [ ] Apply only the two rollout removals owned by 11b; record the fixed values in the PR description.
      Confirm the deferred keys still bind and their existing validation/behaviour tests remain.
- [ ] Per removed key: options property, `Validate(...)` line in `ServiceCollectionExtensions.Options.cs`, `config.toml`,
      README bullet, `OptionsValidationTests` cases.
- [ ] Document that removed keys no longer control behaviour and migrate known overrides. Add no
      per-key compatibility shims or speculative generic unknown-key checker in this pass; plan 02
      already removes obsolete warning machinery. Authorization and retained-key validation stay intact.

---

## Verification

```bash
git grep -n "TargetedFetchEnabled\|TrivialDiffSkipEnabled" -- src tests docs README.md AGENTS.md
# Review explicit removal/migration assertions separately. No live option, off-branch or stale key remains.
# Retained tuning keys must still bind; this search is not permission to delete their tests.
```

## Acceptance criteria

- [ ] 11a: the deletion rule is in AGENTS.md rule 5 and README; thresholds unchanged at 95%.
- [ ] 11b: the PR description lists exactly its two removed rollout keys and always-on behaviour.
- [ ] Existing targeted-fetch/trivial-diff invariants still pass, deferred operational controls remain
      configurable, and subsystem-owned removals are not prematurely duplicated in this PR.

## PR descriptions

> **11a.** Docs only. Records how deletions interact with the 95% coverage gate: delete tests with their code, and no
> dead code or filler tests to hold coverage.

> **11b. Breaking config.** Makes targeted fetching and trivial-diff skipping always on and removes
> their obsolete rollout switches. Operational/tuning controls remain configurable; broader pruning
> is deferred. Subsystem-specific keys are retired in their owning plans, not bundled into this PR.
