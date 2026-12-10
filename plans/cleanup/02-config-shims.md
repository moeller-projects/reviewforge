# Plan 02 — Drop one-release config warnings and audit ticket ids

| | |
|---|---|
| Branch | `cleanup/02-config-shims` (base `cleanup/01-docs`) |
| Commit | `chore: drop one-release config warnings and audit ticket ids` |
| Risk | none: old keys were already ignored, and only the warning goes away |
| Size | ≈ −40 lines |

## Goal

The breaking TOML migration has shipped, so the one-release startup warnings for old keys have done
their job. Comment references to an audit that no longer exists (`P2-28`, `OBS-2`, …) also go.

## Steps

### 1. Remove the startup warnings

```diff
--- a/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Options.cs
+++ b/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Options.cs
@@ -64,16 +64,6 @@
         services.AddOptions<ReviewOptions>()
             .Bind(configuration.GetSection(ReviewOptions.SectionName))
-            .PostConfigure<ILoggerFactory>((_, loggerFactory) =>
-            {
-                var logger = loggerFactory.CreateLogger<ReviewOptions>();
-                if (configuration["RepoReadTools:GrepMaxMs"] is not null
-                    || configuration["RepoReadTools:GrepMaxLines"] is not null)
-                    logger.LogWarning(
-                        "Legacy RepoReadTools grep settings are ignored; configure Review:GrepMaxMs and Review:GrepMaxLines.");
-                if (configuration.GetSection("Review:Sharding").Exists())
-                    logger.LogWarning(
-                        "Review:Sharding configuration is obsolete and ignored; large diffs use Review:MaxDiffChars truncation.");
-            })
             .ValidateDataAnnotations()
```

The file has no explicit logging `using` (implicit usings), so nothing else changes there.

### 2. Update the test

`tests/ReviewForge.Service.Tests/OptionsValidationTests.cs`,
`Legacy_review_configuration_warns_and_does_not_override_new_defaults`: keep the "old keys don't
override new defaults" guarantee and drop the warning assertions.

```diff
--- a/tests/ReviewForge.Service.Tests/OptionsValidationTests.cs
+++ b/tests/ReviewForge.Service.Tests/OptionsValidationTests.cs
     [Fact]
-    public void Legacy_review_configuration_warns_and_does_not_override_new_defaults()
+    public void Legacy_review_keys_do_not_override_new_defaults()
     {
-        var messages = new List<string>();
         var services = new ServiceCollection();
-        services.AddLogging(logging => logging.AddProvider(new CollectingLoggerProvider(messages)));
+        services.AddLogging();
@@
         Assert.Equal(10_000, options.GrepMaxMs);
         Assert.Equal(200_000, options.GrepMaxLines);
-        Assert.Contains(messages, message => message.Contains("RepoReadTools grep settings are ignored", StringComparison.Ordinal));
-        Assert.Contains(messages, message => message.Contains("Review:Sharding configuration is obsolete", StringComparison.Ordinal));
     }
```

- [ ] If `CollectingLoggerProvider` has no other users afterwards (`git grep -n CollectingLoggerProvider tests`),
      delete it.

### 3. Update the README

```diff
--- a/README.md
+++ b/README.md
-- `Review:Sharding` was removed (unused); large diffs use the `MaxDiffChars` truncation path.
@@
   line (default 200k) budgets for one agent Grep call; the call aborts with a truncation
   marker when either is hit.
-  Legacy `RepoReadTools:GrepMaxMs` / `GrepMaxLines` keys are ignored and trigger a
-  one-release startup warning; migrate them to the `Review` keys.
-- `Review:Enrichment:SymbolUsageEnabled` — enables symbol-usage context enrichment
-  (default false); move the former `Enrichment:SymbolUsageEnabled` key here.
-  `VerifyFindings` remains a separate option.
-- Legacy `Review:Sharding` keys are ignored and trigger a one-release startup warning.
+- `Review:Enrichment:SymbolUsageEnabled` — enables symbol-usage context enrichment
+  (default false). `VerifyFindings` remains a separate option.
```

### 4. Strip audit ticket ids from comments

There are 41 occurrences in 23 files under `src/`. The ones with the most hits are
`Reasoning/RepoReadTools.cs` (5), `Discovery/DiscoveryService.cs` (4), `Analysis/HomoglyphDetector.cs` (4) and
`Domain/ThreadTriage.cs` (3).

```bash
git grep -nE "P[0-9]-[0-9]+|OBS-[0-9]+" -- src README.md AGENTS.md docs
```

Rule: remove the id and its surrounding punctuation, and keep the sentence. Rewrite the sentence only
when it no longer reads without the id. Example:

```diff
--- a/src/ReviewForge.Core/Reasoning/NativeReviewAgent.cs
+++ b/src/ReviewForge.Core/Reasoning/NativeReviewAgent.cs
-    /// <summary>Aggregate wall-clock budget (ms) for one Grep tool call (P2-28).</summary>
+    /// <summary>Aggregate wall-clock budget (ms) for one Grep tool call.</summary>
     public int GrepMaxMs { get; init; } = RepoReadTools.DefaultGrepMaxMs;

-    /// <summary>Aggregate line budget for one Grep tool call (P2-28).</summary>
+    /// <summary>Aggregate line budget for one Grep tool call.</summary>
```

```diff
--- a/src/ReviewForge.Service/Discovery/DiscoveryService.cs
+++ b/src/ReviewForge.Service/Discovery/DiscoveryService.cs
-                // Track-then-enqueue (P2-25): Queued is recorded before the channel write so a
+                // Track-then-enqueue: Queued is recorded before the channel write so a
                 // fast worker can never resurrect a finished run with a stale write.
```

The README has one: `` `RepositoryId`/`HeadSha`/`Stage` (OBS-2) `` → drop ` (OBS-2)`.

Leave test names alone if they carry ids: renaming tests is churn without value.

## Verification

```bash
git grep -nE "P[0-9]-[0-9]+|OBS-[0-9]+" -- src README.md AGENTS.md docs   # → nothing
git grep -n "Sharding\|RepoReadTools:Grep" -- src README.md               # → nothing
```

## Acceptance criteria

- [ ] Starting the service with `RepoReadTools:GrepMaxMs` set logs no warning, and the value is still ignored.
- [ ] The test suite is green and the coverage gate still passes.
- [ ] Comment-only changes don't alter any code line (`git diff --stat` shows only comment and doc lines in step 4).

## PR description

> Removes the one-release startup warnings for `RepoReadTools:Grep*` and `Review:Sharding` (the keys
> stay ignored) and strips 41 references to retired audit ticket ids from comments. No behaviour change.
