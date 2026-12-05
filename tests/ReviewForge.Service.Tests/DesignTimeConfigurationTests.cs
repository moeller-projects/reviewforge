using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ReviewForge.Infrastructure.Persistence;
using Xunit;

namespace ReviewForge.Service.Tests;

[Collection("ReviewForge service host")]
public sealed class DesignTimeConfigurationTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "rf-design-config-" + Guid.NewGuid().ToString("N"));

    public DesignTimeConfigurationTests()
    {
        Directory.CreateDirectory(_Root);
        File.WriteAllText(Path.Combine(_Root, "config.toml"), "[Persistence]\nStoreConnectionString = \"Data Source=work/base.db;Pooling=False\"\nJournalMode = \"Wal\"\n");
        File.WriteAllText(Path.Combine(_Root, "config.Tooling.toml"), "[Persistence]\nStoreConnectionString = \"Data Source=work/environment.db;Pooling=False\"\nJournalMode = \"Delete\"\n");
    }

    [Fact]
    public void Factory_uses_environment_toml_and_anchors_relative_paths_without_creating_a_database()
    {
        using var db = new FindingStoreDesignTimeFactory().CreateDbContext(
            ["--contentRoot", _Root, "--environment", "Tooling"]);

        Assert.Equal(Path.Combine(_Root, "work", "environment.db"), db.Database.GetDbConnection().DataSource);
        Assert.False(Directory.Exists(Path.Combine(_Root, "work")));
    }

    [Fact]
    public void Factory_requires_an_explicit_application_root_instead_of_guessing_a_database()
    {
        var error = Assert.Throws<ArgumentException>(() => new FindingStoreDesignTimeFactory().CreateDbContext([]));
        Assert.Contains("contentRoot", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Factory_honors_environment_overrides_and_command_line_precedence()
    {
        var original = Environment.GetEnvironmentVariable("Persistence__StoreConnectionString");
        Environment.SetEnvironmentVariable("Persistence__StoreConnectionString", "Data Source=work/from-env.db");
        try
        {
            using var fromEnv = new FindingStoreDesignTimeFactory().CreateDbContext(
                ["--contentRoot", _Root, "--environment", "Tooling"]);
            using var fromArgs = new FindingStoreDesignTimeFactory().CreateDbContext(
                ["--contentRoot", _Root, "--environment", "Tooling", "--Persistence:StoreConnectionString", "Data Source=work/from-args.db"]);

            Assert.Equal(Path.Combine(_Root, "work", "from-env.db"), fromEnv.Database.GetDbConnection().DataSource);
            Assert.Equal(Path.Combine(_Root, "work", "from-args.db"), fromArgs.Database.GetDbConnection().DataSource);
        }
        finally { Environment.SetEnvironmentVariable("Persistence__StoreConnectionString", original); }
    }

    [Theory]
    [InlineData("Data Source=:memory:", ":memory:")]
    [InlineData("Data Source=file::memory:", "file::memory:")]
    [InlineData("Data Source=shared;Mode=Memory;Cache=Shared", "shared")]
    [InlineData("Data Source=file:shared;Mode=Memory;Cache=Shared", "file:shared")]
    public void Factory_preserves_in_memory_data_sources(string connectionString, string expected)
    {
        using var db = new FindingStoreDesignTimeFactory().CreateDbContext(
            ["--contentRoot", _Root, "--environment", "Tooling", "--Persistence:StoreConnectionString", connectionString]);
        Assert.Equal(expected, db.Database.GetDbConnection().DataSource);
    }

    [Fact]
    public void Relative_content_root_is_rejected_instead_of_depending_on_tool_working_directory()
        => Assert.Throws<ArgumentException>(() => new FindingStoreDesignTimeFactory().CreateDbContext(["--contentRoot", "relative-directory"]));

    [Fact]
    public void Runtime_and_factory_use_the_same_resolved_database_configuration()
    {
        string[] args = ["--contentRoot", _Root, "--environment", "Tooling"];
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = _Root });
        using var configuration = builder.Configuration;
        ServiceConfiguration.Apply(configuration, builder.Environment, args);
        var options = configuration.GetSection(PersistenceOptions.SectionName).Get<PersistenceOptions>()!;
        using var design = new FindingStoreDesignTimeFactory().CreateDbContext(args);
        Assert.Equal(options.StoreConnectionString, design.Database.GetDbConnection().ConnectionString);
    }

    [Theory]
    [InlineData("Wal", "wal")]
    [InlineData("Delete", "delete")]
    public void Factory_context_applies_the_configured_journal_mode(string configured, string expected)
    {
        Directory.CreateDirectory(Path.Combine(_Root, "work"));
        using var db = new FindingStoreDesignTimeFactory().CreateDbContext(
            ["--contentRoot", _Root, "--environment", "Tooling", "--Persistence:JournalMode", configured]);
        db.Database.OpenConnection();
        using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "PRAGMA journal_mode";
        Assert.Equal(expected, command.ExecuteScalar());
    }

    [Fact]
    public void Absolute_database_paths_and_command_timeout_are_preserved()
    {
        var path = Path.Combine(_Root, "explicit.db");
        using var db = new FindingStoreDesignTimeFactory().CreateDbContext(
            ["--contentRoot", _Root, "--environment", "Tooling", "--Persistence:StoreConnectionString", $"Data Source={path};Default Timeout=87"]);
        var connection = Assert.IsType<SqliteConnection>(db.Database.GetDbConnection());
        Assert.Equal(path, connection.DataSource);
        Assert.Equal(87, connection.DefaultTimeout);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Absolute_file_uris_are_not_rewritten_as_relative_filenames()
    {
        var uri = new Uri(Path.Combine(_Root, "uri.db")).AbsoluteUri;
        using var db = new FindingStoreDesignTimeFactory().CreateDbContext(
            ["--contentRoot", _Root, "--environment", "Tooling", "--Persistence:StoreConnectionString", $"Data Source={uri}"]);
        Assert.Equal(uri, db.Database.GetDbConnection().DataSource);
    }

    [Theory]
    [InlineData("file:/var/reviewforge/reviewforge.db")]
    [InlineData("file::memory:?cache=shared")]
    [InlineData("file:shared?mode=memory&cache=shared")]
    [InlineData("file:shared?cache=shared&%6dode=%6demory")]
    [InlineData("file:shared?mode=memory#ignored")]
    [InlineData("file:?cache=shared")]
    public void Absolute_and_memory_file_uris_are_preserved(string uri)
    {
        using var db = new FindingStoreDesignTimeFactory().CreateDbContext(
            ["--contentRoot", _Root, "--environment", "Tooling", "--Persistence:StoreConnectionString", $"Data Source={uri}"]);
        Assert.Equal(uri, db.Database.GetDbConnection().DataSource);
    }

    [Theory]
    [InlineData("file:relative.db")]
    [InlineData("file:relative.db?cache=shared")]
    [InlineData("file:relative.db?mode=rw&mode=memory")]
    public void Relative_file_uris_fail_instead_of_silently_selecting_a_different_database(string uri)
        => Assert.Throws<ArgumentException>(() => new FindingStoreDesignTimeFactory().CreateDbContext(
            ["--contentRoot", _Root, "--environment", "Tooling", "--Persistence:StoreConnectionString", $"Data Source={uri}"]));

    public void Dispose() => Directory.Delete(_Root, recursive: true);
}
