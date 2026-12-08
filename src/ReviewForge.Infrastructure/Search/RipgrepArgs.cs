using System.Globalization;
using ReviewForge.Core.OrgContext;
using ReviewForge.Core.Ports;

namespace ReviewForge.Infrastructure.Search;

/// <summary>Fixed host-owned argv: agents supply data arguments, never switches or roots.</summary>
public static class RipgrepArgs
{
    private static readonly string[] DenyGlobs =
    [
        "!**/*.git", "!**/*.git/**", "!**/*.env", "!**/*.env.*", "!**/*.envrc",
        "!*.pem", "!*.key", "!*.pfx", "!*.p12", "!*.snk",
        "!**/id_{rsa,dsa,ecdsa,ed25519}", "!**/.kube/config", "!**/*kubeconfig",
        "!**/.aws/**", "!**/.npmrc", "!**/.pypirc", "!**/appsettings.*.{json,toml}",
        "!**/*secrets*", "!**/*secrets*/**", "!**/*credentials*", "!**/*credentials*/**"
    ];

    public static IReadOnlyList<string> Build(OrgSearchQuery query, IEnumerable<string> roots, OrgContextPolicy policy)
    {
        List<string> argv =
        [
            policy.RipgrepPath, "--no-config", "--no-follow", "--hidden", "--json",
            "--max-filesize", policy.MaxFileBytes.ToString(CultureInfo.InvariantCulture),
            "--max-columns", "300", "--max-columns-preview", "--max-count", "5",
            "--glob-case-insensitive"
        ];
        if (query.FixedString) argv.Add("--fixed-strings");
        if (query.Glob is not null) argv.AddRange(["--glob", query.Glob]);
        foreach (var excluded in policy.ExcludeGlobs)
        {
            var value = excluded.TrimStart('!');
            if (value.EndsWith('/')) value += "**";
            argv.AddRange(["--glob", "!" + value]);
        }
        // Last glob wins, so caller globs cannot re-include credentials.
        foreach (var denied in DenyGlobs) argv.AddRange(["--glob", denied]);
        argv.AddRange(["--regexp", query.Pattern, "--"]);
        argv.AddRange(roots);
        return argv;
    }
}
