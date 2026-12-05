using LukasMoeller.Configuration.Toml;
using Microsoft.Data.Sqlite;

namespace ReviewForge.Service;

/// <summary>Configuration precedence and database-path rules shared by runtime and EF tooling.</summary>
internal static class ServiceConfiguration
{
    public static void Apply(ConfigurationManager configuration, IHostEnvironment environment, string[] args)
    {
        configuration.AddTomlFile(Path.Combine(environment.ContentRootPath, "config.toml"), optional: true, reloadOnChange: true);
        configuration.AddTomlFile(Path.Combine(environment.ContentRootPath, $"config.{environment.EnvironmentName}.toml"),
            optional: true, reloadOnChange: true);
        // Reapply higher-precedence providers after TOML, as the host registered them earlier.
        configuration.AddEnvironmentVariables();
        configuration.AddCommandLine(args);
        var connection = new SqliteConnectionStringBuilder(
            configuration[$"{PersistenceOptions.SectionName}:StoreConnectionString"] ?? new PersistenceOptions().StoreConnectionString);
        var isFileUri = connection.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
        if (isFileUri && connection.Mode != SqliteOpenMode.Memory && !IsAbsoluteOrMemoryFileUri(connection.DataSource))
            throw new ArgumentException("Use an absolute SQLite file URI or a filesystem path; relative file URIs depend on the working directory.");
        if (!isFileUri && connection.Mode != SqliteOpenMode.Memory && connection.DataSource is not ("" or ":memory:")
            && !Path.IsPathFullyQualified(connection.DataSource))
            connection.DataSource = Path.GetFullPath(connection.DataSource, environment.ContentRootPath);
        configuration[$"{PersistenceOptions.SectionName}:StoreConnectionString"] = connection.ToString();
    }

    private static bool IsAbsoluteOrMemoryFileUri(string source)
    {
        var fragment = source.IndexOf('#');
        if (fragment >= 0) source = source[..fragment];
        var query = source.IndexOf('?');
        var path = Uri.UnescapeDataString(source[5..(query < 0 ? source.Length : query)]);
        if (path is "" or ":memory:" || path.StartsWith('/') || Path.IsPathFullyQualified(path)) return true;
        if (query < 0) return false;
        foreach (var parameter in source[(query + 1)..].Split('&'))
        {
            var pair = parameter.Split('=', 2);
            // SQLite uses the first occurrence of a URI parameter.
            if (Uri.UnescapeDataString(pair[0]) == "mode")
                return pair.Length == 2 && Uri.UnescapeDataString(pair[1]) == "memory";
        }
        return false;
    }
}
