# Plan 07 — Keep only the homoglyph deterministic fixer

| | |
|---|---|
| Branch | `cleanup/07-fixers` (standalone off `main`; no queue/claims dependency) |
| Commit | `refactor(autofix): remove bash, python and docker deterministic fixers` |
| Risk | low: the fixers are off unless listed in `AutoFix:AllowedRuleIds` or `AllowAllRules = true` |
| Size | ≈ −764 src, ≈ −450 test lines, +40 test-helper lines |

## Goal

Delete the four hand-written line parsers (`BashUnquotedVarsFixer`, `BashSetEMissingFixer`,
`PythonMutableDefaultArgFixer`, `DockerAddToCopyFixer`). Keep `HomoglyphIdentifierFixer`. The stage tests that used
bash/docker fixers as test vehicles switch to a tiny test fixer.

## Why

- They are regex/line parsers for shell, Python and Dockerfile syntax. They are fragile and need
  ongoing edge-case work.
- `AutoFix:AllowedRuleIds = []` by default, so they never run unless explicitly enabled.
- The rule packs (`bash.json`, `python.json`, `dockerfile.json`) still produce LLM findings, and the finding comment
  already carries a prose **Suggested fix** (`Review:IncludeSuggestedFix`, default true). The author or `/resolve`
  applies it.
- The homoglyph fixer stays. Its findings come from the deterministic `HomoglyphDiffAnalyzer`, not from the model,
  so there is no LLM fallback for it.

## Preconditions

- [ ] Check production config: if `AutoFix:AllowedRuleIds` lists `bash.unquoted-vars`, `bash.set-e-missing`,
      `py.mutable-default-arg` or `docker.add-vs-copy`, remove them in the same deployment. Otherwise
      `StageCatalog` logs "AutoFix:AllowedRuleIds entry '…' has no registered fixer" at startup, which is harmless.

## Steps

### 1. Delete the fixers and unregister them

- [ ] `src/ReviewForge.Core/AutoFix/Fixers/BashUnquotedVarsFixer.cs`
- [ ] `src/ReviewForge.Core/AutoFix/Fixers/BashSetEMissingFixer.cs`
- [ ] `src/ReviewForge.Core/AutoFix/Fixers/PythonMutableDefaultArgFixer.cs`
- [ ] `src/ReviewForge.Core/AutoFix/Fixers/DockerAddToCopyFixer.cs`

```diff
--- a/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Pipeline.cs
+++ b/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Pipeline.cs
         services.AddSingleton<IFindingFixer>(_ => new HomoglyphIdentifierFixer("homoglyph/mixed-script-identifier"));
         services.AddSingleton<IFindingFixer>(_ => new HomoglyphIdentifierFixer("homoglyph/confusable-keyword"));
-        services.AddSingleton<IFindingFixer, BashUnquotedVarsFixer>();
-        services.AddSingleton<IFindingFixer, BashSetEMissingFixer>();
-        services.AddSingleton<IFindingFixer, PythonMutableDefaultArgFixer>();
-        services.AddSingleton<IFindingFixer, DockerAddToCopyFixer>();
         services.AddSingleton<IFindingFixer[]>(sp => sp.GetServices<IFindingFixer>().ToArray());
```

### 2. Add a shared test fixer

`AutoFixStageTests` and `AutoFixStageCommitTests` need a fixer that really proposes an edit (`echo $name` →
`echo "$name"`, `ADD …` → `COPY …`) and declines when there's nothing to do (`echo "$name"`). Keep the rule ids
so the fixtures don't change.

```csharp
// tests/ReviewForge.Testing/LineRewriteFixer.cs
using System.Text.RegularExpressions;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;

namespace ReviewForge.Testing;

/// <summary>Deterministic single-line fixer for pipeline tests. Declines multi-line anchors,
/// out-of-range anchors and lines the rewrite leaves unchanged.</summary>
public sealed class LineRewriteFixer(string ruleId, Func<string, string?> rewrite) : IFindingFixer
{
    public string RuleId { get; } = ruleId;

    public FixProposal? TryPropose(FixContext context)
    {
        if (context.Finding.Anchor is not { } anchor || anchor.StartLine != anchor.EndLine) return null;
        var index = anchor.StartLine - 1;
        if (index < 0 || index >= context.FileLines.Length) return null;
        var original = context.FileLines[index];
        var replacement = rewrite(original);
        return replacement is null || replacement == original
            ? null
            : new FixProposal(context.FilePath, anchor.StartLine, anchor.EndLine, replacement, $"test rewrite ({RuleId})");
    }

    /// <summary>"echo $name" → "echo \"$name\""; leaves already-quoted variables alone.</summary>
    public static LineRewriteFixer QuoteShellVariables() =>
        new("bash.unquoted-vars", line => Regex.Replace(line, @"(?<![""\\])\$(\w+)(?!"")", "\"$$$1\""));

    /// <summary>"ADD a /b" → "COPY a /b".</summary>
    public static LineRewriteFixer AddToCopy() =>
        new("docker.add-vs-copy", line => line.TrimStart().StartsWith("ADD ", StringComparison.Ordinal)
            ? line.Replace("ADD ", "COPY ", StringComparison.Ordinal)
            : null);
}
```

Check the regex replacement string by running the stage tests. In .NET, `$$` emits a literal `$` and `$1` emits the group.
Adjust the `FixProposal` usings or namespace to where the type actually lives (`ReviewForge.Core.Domain`).

### 3. Switch the stage tests to the test fixer

```diff
--- a/tests/ReviewForge.Core.Tests/AutoFixStageTests.cs
+++ b/tests/ReviewForge.Core.Tests/AutoFixStageTests.cs
         var registry = new FindingFixerRegistry(
-            [new BashUnquotedVarsFixer(), new BashSetEMissingFixer(), new DockerAddToCopyFixer()]);
+            [LineRewriteFixer.QuoteShellVariables(), LineRewriteFixer.AddToCopy()]);
--- a/tests/ReviewForge.Core.Tests/AutoFixStageCommitTests.cs
+++ b/tests/ReviewForge.Core.Tests/AutoFixStageCommitTests.cs
-        var registry = new FindingFixerRegistry([new BashUnquotedVarsFixer()]);
+        var registry = new FindingFixerRegistry([LineRewriteFixer.QuoteShellVariables()]);
```

- [ ] Remove `using ReviewForge.Core.AutoFix.Fixers;` where it becomes unused, and add `using ReviewForge.Testing;`.
- [ ] Update `ReviewForgeFactory.WithAutoFix()` and the service integration case in
      `tests/ReviewForge.Service.Tests/ServiceTests.cs`. They currently enable Bash rule IDs and expect
      a Bash suggestion through production DI. Use a real homoglyph fixture to prove surviving
      production registration/authorization and suggestion output; do not re-register deleted
      production fixers merely to preserve the old fixture.
Keep existing single-use null stubs unless a shared double is actually needed; do not add another
helper abstraction merely to make this deletion larger.

### 4. Trim `AutoFixFixerTests.cs`

- [ ] Delete every `Bash_*`, `SetE_*`, `Py*` and `Docker_*` test, the `Bash()` helper (≈ line 89), and
      the "Additional edge coverage for BashUnquotedVarsFixer" section (≈ line 388 onwards, which continues into the
      other fixers' edge cases).
- [ ] Keep the `Homoglyph_*`, `Registry*`, `AppliedFix*` and `FixProposal*` tests.

### 5. Docs

```diff
--- a/README.md
+++ b/README.md
 - **Deterministic** — a validated finding whose rule has a registered, enabled fixer
-  (v1: `homoglyph/mixed-script-identifier`, `homoglyph/confusable-keyword`,
-  `bash.unquoted-vars`, `bash.set-e-missing`, `py.mutable-default-arg`,
-  `docker.add-vs-copy`) gets a pure-C# proposal. Suggestion mode performs **zero checkout
+  (`homoglyph/mixed-script-identifier`, `homoglyph/confusable-keyword`) gets a pure-C#
+  proposal. Suggestion mode performs **zero checkout
   writes**; CommitOnHead materializes accepted fixes in a run-scoped private checkout.
```

- [ ] Rule packs and `RulePolicyRegressionTests` stay unchanged: the rule ids still exist as LLM rules.

## Verification

```bash
git grep -n "BashUnquotedVarsFixer\|BashSetEMissingFixer\|PythonMutableDefaultArgFixer\|DockerAddToCopyFixer" -- src tests   # → nothing
ls src/ReviewForge.Core/AutoFix/Fixers/      # only HomoglyphIdentifierFixer.cs
```

## Acceptance criteria

- [ ] `AutoFixStageTests`, `AutoFixStageCommitTests` and `AutoFixPublishTests` pass with unchanged assertions (expected
      contents such as `echo "$name"` and `COPY app.txt /app/` stay the same).
- [ ] Startup with the shipped `config.toml` logs no "has no registered fixer" warning.
- [ ] The surviving-fixer service integration case and `WithAutoFix()` fixture pass without missing-fixer
      warnings. Finding publication and fix authorization remain separate; plan 09's `Verified` policy
      accepts validated deterministic findings but never bypasses fixer/author allowlists.
- [ ] The Core coverage gate passes at 95%. If it dips, add meaningful tests in this PR.

## PR description

> Removes the bash/python/docker deterministic fixers (hand-written line parsers, disabled by default). The rule
> packs still produce these findings through the model, with a prose suggested fix. The homoglyph fixer stays.
> Stage tests now use a small `LineRewriteFixer` test helper. **Ops:** remove those four rule ids from
> `AutoFix:AllowedRuleIds` if you listed them.
