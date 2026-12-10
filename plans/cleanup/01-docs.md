# Plan 01 — Fix stale docs and remove finished execution plans

| | |
|---|---|
| Branch | `cleanup/01-docs` (base `main`) |
| Commit | `docs: fix stale facts and remove finished execution plans` |
| Risk | low: docs plus an Aspire startup-configuration change |
| Size | ≈ −610 lines |

## Goal

The docs should describe the code as it is now. Remove task logs from finished work, and fix the
facts in README/AGENTS.md that have drifted from the code.

## Steps

### 1. Rescue the open items, then delete the finished plans

- [ ] Copy the "Open verification / risks" bullets from `docs/dashboard-refactoring-progress.md`
      (browser/assistive-technology and live Azure DevOps gaps, plus the calculator's mixed-model,
      cache, tier and historical-price limitations) into `docs/dashboard.md`. Merge with existing
      release-verification sections instead of duplicating them. Drop the evidence/command log and
      local `D:/pvt/...` path. Preserve the limits, not the superseded backend-pricing proposal.
      Do not copy the ledger's historical-profiling preservation mandate as an open verification
      item; plan 03 explicitly retires that compatibility contract after its schema preflight.
- [ ] Delete:
  - `docs/dashboard-refactoring-plan.md`
  - `docs/dashboard-refactoring-progress.md`
  - `docs/dashboard-costs-and-shortcuts.md`
  - `docs/cleanup-follow-ups.md` (superseded by these plans; item "finding 4" is handled in plan 04)
- [ ] Keep `docs/review-prompt-audit.md` and `docs/review-policy-evaluation.md`: the README links to them.
- [ ] Fix the one inbound link:

```diff
--- a/src/ReviewForge.Service/Dashboard/README.md
+++ b/src/ReviewForge.Service/Dashboard/README.md
-See the [dashboard guide](../../../docs/dashboard.md) and [implementation ledger](../../../docs/dashboard-refactoring-progress.md).
+See the [dashboard guide](../../../docs/dashboard.md), including its open verification items.
```

### 2. Fix stale facts in README.md

Stage numbers shift when `VerifyFindings` or commit-fixes is toggled, so refer to stages by name.

```diff
--- a/README.md
+++ b/README.md
@@ -12,4 +12,5 @@
     Domain/                   models, ReviewGate, RunClassifier, ThreadTriage, FailureBackoff
     Analysis/                 DedupeKey (shift-proof), DiffIndex, AnchorResolver, DiffBlockSplit,
-                              homoglyph analyzer, LineEditEngine, PathSafety
+                              homoglyph analyzer, PathSafety
+    Shared/Editing/           LineEditEngine, HashLineEditor (hash-anchored edits for fix passes)
     Reasoning/                NativeReviewAgent, RepoReadTools, prompt preparation, RuleBook
@@ -26,2 +27,2 @@
   ReviewForge.Service/        ASP.NET host: Endpoints, Queue/ (ReviewQueue+RunTracker, InFlightClaims),
-                              Security/ (API-key filter), Logging/ (per-run JSONL), hosted workers
+                              Security/ (API keys, dashboard sessions), Dashboard/ + Components/ (Blazor UI), hosted workers
@@ -357,3 +358,3 @@
 - `Host:StaleShellMinutes` — 10 by default. At startup, in-flight run shells
-  (persisted by begin-run, never finalized — a crash between stages 9 and 13) older than
+  (persisted by begin-run, never finalized — a crash between begin-run and persist-run) older than
   this are reaped and finalized as failures so a crashed head can be re-reviewed after a
@@ -663,3 +664,6 @@
   `.git`, `.env*`, `*.pem`, `*.key`, `secrets`. No shell tool exists.
-- ADO writes happen only in stages 8–10. PAT is never logged.
+- Azure DevOps writes happen only in `commit-fixes` (push), `triage-threads` and
+  `publish-findings` (review pipeline), `resolve-commit-push` and `reply-comments` (resolve
+  pipeline), and outside pipelines in explicit draft publication and pushed-fix recovery.
+  The PAT is never logged.
 - Codex auth file is rewritten atomically (temp + move) on token rotation.
```

- [ ] In the README's MCP paragraph, add `enqueue_resolution` to the tool list. The registered tools
      (`src/ReviewForge.Service/Api/ReviewForgeMcpTools.cs`) are `enqueue_review`, `enqueue_review_draft`,
      `get_review_findings`, `publish_review_findings`, `enqueue_resolution`, `get_review_status` and
      `list_open_prs`.

### 3. Fix stale facts in AGENTS.md

```diff
--- a/AGENTS.md
+++ b/AGENTS.md
@@ -18,3 +18,4 @@
     Domain/                    models, ReviewGate, RunClassifier, ThreadTriage, FailureBackoff
     Analysis/                  DedupeKey (shift-proof), DiffIndex, AnchorResolver, DiffBlockSplit,
-                               homoglyph analyzer, LineEditEngine, PathSafety
+                               homoglyph analyzer, PathSafety
+    Shared/Editing/            LineEditEngine, HashLineEditor
@@ -62,3 +63,3 @@
    can be swapped for a port if Core is ever hosted out-of-process.
-   `Reasoning/HashLineEditor.cs` (author-commanded fix passes)
+   `Shared/Editing/HashLineEditor.cs` (author-commanded fix passes and resolve edits)
    is under the same direct-IO exception; see rule 6 for the writable-set discipline. All
@@ -129,4 +130,4 @@
 - Options are typed records/classes with DataAnnotations, validated fail-fast at startup.
-  Config sections: `Ado`, `Reasoning`, `Review`, `Workspace`, `Persistence`, `Git`, `Host`, `Api`,
-  `ApiDocs`, `AutoFix`, `Resolve`, `VerifyFindings`, `Enrichment`, `Discovery`, `RepoReadTools`.
+  Config sections: `Ado`, `Api`, `ApiDocs`, `AutoFix`, `Discovery`, `Git`, `Host`, `ModelProfiling`,
+  `Persistence`, `Reasoning`, `Resolve`, `Review` (incl. `Review:Enrichment`), `VerifyFindings`, `Workspace`.
   Environment overrides use double underscore, e.g. `Review__MaxIterations=50`.
@@ -155,3 +156,5 @@
 `POST /mcp` (MCP server, Streamable HTTP via ModelContextProtocol.AspNetCore) exposing
-`enqueue_review` / `get_review_status` / `list_open_prs` for agent-chat clients; submission
+`enqueue_review` / `enqueue_review_draft` / `get_review_findings` / `publish_review_findings` /
+`enqueue_resolution` / `get_review_status` / `list_open_prs` for agent-chat clients; submission
 and status delegate to `Api/RunSubmissionService.cs`, the single path shared with the REST
```

`ModelProfiling` stays in the list for now. Plan 03 removes it.

### 4. Merge the two `aspire.config.json` files

The repo root has `{ appHost: { language, path } }`, and `src/ReviewForge.AppHost/` has
`{ appHost: { path }, sdk: { version: "17.0.1" } }`. The README runs `aspire run` from the repo root.

- [ ] Merge everything into the root file and delete the AppHost copy:

```json
{
  "appHost": {
    "language": "csharp",
    "path": "src/ReviewForge.AppHost/ReviewForge.AppHost.csproj"
  },
  "sdk": {
    "version": "17.0.1"
  }
}
```

- [ ] With separate startup-verification authorization, check that `aspire run` still starts from the
      repo root. If the CLI rejects `sdk` there, keep only the AppHost file, correct documented invocation
      paths and record which file won. Without that verification, leave the merge gated; do not claim
      the configuration change is docs-only or verified.

## Verification

```bash
git grep -n "refactoring-plan\|refactoring-progress\|costs-and-shortcuts\|cleanup-follow-ups" -- README.md AGENTS.md docs src
git grep -n "stages 8–10\|stages 9 and 13\|Logging/ (per-run JSONL)\|Reasoning/HashLineEditor" -- README.md AGENTS.md docs src
# No stale live references; these cleanup plans describe the deletion and are not an error.
```

## Acceptance criteria

- [ ] No link in the repo points at a deleted file.
- [ ] Browser/live-verification gaps and calculator limitations survive in `docs/dashboard.md`.
- [ ] The README and AGENTS.md structure trees match `src/` (spot-check `Shared/Editing`, `Security/`).
- [ ] There is a single `aspire.config.json`, and `aspire run` works.

## PR description

> Documentation and Aspire configuration cleanup. Removes four finished execution-plan documents
> while preserving open verification and calculator limitations in `docs/dashboard.md`; fixes stale
> stage numbers, paths, MCP tools and config sections. Consolidates Aspire configuration only after
> startup verification. State the actual verification evidence, not an assumed successful launch.
