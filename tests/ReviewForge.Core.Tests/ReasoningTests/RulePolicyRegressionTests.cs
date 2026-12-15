using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Reasoning.Rules;
using Xunit;

namespace ReviewForge.Core.Tests.ReasoningTests;

public sealed class RulePolicyRegressionTests
{
    private static RuleBook AllPacks() => new RuleBookComposer().Compose(
        ["a.cs", "app.component.ts", "a.py", "a.sql", "a.sh", "a.ps1", "a.css", "Dockerfile", "package.json",
         "mongodb/query.js", ".github/workflows/test.yml"], ["angular.json"]);

    [Theory]
    [InlineData("general.complexity.god-class", "size alone")]
    [InlineData("general.complexity.long-method", "length alone")]
    [InlineData("general.clean-code.duplication", "do not require an abstraction")]
    [InlineData("general.requirements.ac-gap", "companion")]
    [InlineData("general.data.migration-risk", "forward-only")]
    [InlineData("general.tests.missing-coverage", "indirect")]
    [InlineData("general.tests.weak-assertion", "real clock")]
    [InlineData("perf.n-plus-one", "supported workload")]
    [InlineData("perf.blocking-async", "reachable")]
    [InlineData("perf.allocation.hot-loop", "measured or demonstrated")]
    [InlineData("perf.expensive-repeated", "cache invalidation")]
    [InlineData("csharp.async-fire-forget", "supervised")]
    [InlineData("csharp.ef-early-materialization", "AsEnumerable does not materialize")]
    [InlineData("csharp.di-lifetime", "transient lifetime alone")]
    [InlineData("csharp.file-per-type", "layout alone")]
    [InlineData("ts.any-type", "concrete unsafe use")]
    [InlineData("ts.type-assertion", "reachable")]
    [InlineData("ts.unhandled-rejection", "caller or framework")]
    [InlineData("ts.unvalidated-external-data", "existing validation")]
    [InlineData("ts.await-in-loop", "failure semantics")]
    [InlineData("py.mutable-default-arg", "unintended mutation")]
    [InlineData("py.bare-except", "does not catch KeyboardInterrupt")]
    [InlineData("py.global-state", "intentional module state")]
    [InlineData("ng.subscription-leak", "complete on their own")]
    [InlineData("ng.dom-direct", "Renderer2 does not")]
    [InlineData("ng.trackby-missing", "stable object identities")]
    [InlineData("ng.template-heavy-binding", "demonstrated")]
    [InlineData("ng.logic-in-template", "maintenance")]
    [InlineData("web.inline-styles", "preference alone")]
    [InlineData("web.important-overuse", "intentional overrides")]
    [InlineData("web.specificity-hack", "actual")]
    [InlineData("web.html-semantics", "broken semantics")]
    [InlineData("mongo.unbounded-find", "batched cursor")]
    [InlineData("mongo.regex-unanchored", "substring")]
    [InlineData("mongo.no-projection", "supported workload")]
    [InlineData("mongo.missing-index", "deployed")]
    [InlineData("mongo.unbounded-lookup", "denormalization")]
    [InlineData("sql.missing-where", "intentional whole-table")]
    [InlineData("sql.no-transaction", "caller or migration runner")]
    [InlineData("sql.index-ignoring-function", "expression index")]
    [InlineData("bash.unquoted-vars", "shell context")]
    [InlineData("bash.set-e-missing", "equivalent error handling")]
    [InlineData("bash.cd-unchecked", "effective failure")]
    [InlineData("ps.plaintext-credential", "DPAPI")]
    [InlineData("ps.write-host", "information stream")]
    [InlineData("deps.lockfile-mismatch", "resolved")]
    [InlineData("deps.suspicious-package", "provenance")]
    [InlineData("deps.unused-or-duplicate", "build tools")]
    [InlineData("docker.root-user", "inherited")]
    [InlineData("docker.layer-bloat", "demonstrated")]
    [InlineData("pipe.failure-masked", "always() alone")]
    [InlineData("sec.missing-authz", "global")]
    [InlineData("sec.insecure-config", "cookie purpose")]
    [InlineData("lean.reuse-existing", "does not fit")]
    [InlineData("lean.platform-instead-of-custom", "equivalent behavior")]
    [InlineData("lean.speculative-generality", "DI and test seams")]
    public void Full_rule_descriptions_include_the_audited_counterexample(string ruleId, string qualifier)
    {
        var book = AllPacks();
        var pack = Assert.Single(book.Packs, p => p.Rules.Any(r => r.Id == ruleId));
        var rule = book.Rules[ruleId];
        var tools = new ReviewTools(new ReviewCollector(), new ContextStore(), book);

        Assert.Contains(qualifier, rule.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(rule.Description, tools.GetRulebook(pack.Id));
    }

    [Theory]
    [InlineData("general", 2)]
    [InlineData("performance", 2)]
    [InlineData("csharp", 2)]
    [InlineData("typescript", 2)]
    [InlineData("python", 1)]
    [InlineData("angular", 1)]
    [InlineData("web", 1)]
    [InlineData("mongodb", 2)]
    [InlineData("sql", 1)]
    [InlineData("bash", 1)]
    [InlineData("powershell", 1)]
    [InlineData("deps", 1)]
    [InlineData("dockerfile", 1)]
    [InlineData("pipeline", 1)]
    [InlineData("security", 2)]
    public void Every_revised_pack_has_a_new_provenance_version(string packId, int baselineVersion)
        => Assert.True(Assert.Single(AllPacks().Packs, p => p.Id == packId).Version > baselineVersion);
}
