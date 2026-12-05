using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReviewForge.Infrastructure.Persistence.Migrations;

/// <summary>Frozen baseline, idempotent only to support validated pre-migration databases.</summary>
public partial class InitialSqliteSchema : Migration
{
    internal static string CreateSql
    {
        get
        {
            using var stream = typeof(InitialSqliteSchema).Assembly.GetManifestResourceStream(
                "ReviewForge.Infrastructure.Persistence.Migrations.InitialSqliteSchema.sql")!;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(CreateSql);

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        foreach (var table in new[] { "Findings", "PushedFixes", "ResolveActions", "FindingDecisions",
                     "ModelCalls", "ExecutionActivities", "ModelProfiles", "RunExecutions", "QueuedRuns", "Runs" })
            migrationBuilder.DropTable(table);
    }
}
