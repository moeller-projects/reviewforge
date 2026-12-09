using Microsoft.EntityFrameworkCore.Migrations;

namespace ReviewForge.Infrastructure.Persistence.Migrations;

public partial class DropModelProfiling : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Zero ticks preserve completion with unknown time; existing execution timestamps always win.
        migrationBuilder.Sql("""
            INSERT OR IGNORE INTO RunExecutions (RunId,CompletedTicks)
                SELECT RunId,COALESCE(CompletedTicks,0) FROM ModelProfiles WHERE Finalized=1;
            DROP INDEX IF EXISTS IX_ModelProfiles_Expiry;
            DROP TABLE IF EXISTS ExecutionActivities;
            DROP TABLE IF EXISTS ModelCalls;
            DROP TABLE IF EXISTS ModelProfiles;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Recreate empty diagnostics only; completion markers survive and deleted payloads cannot be restored.
        migrationBuilder.Sql("""
            CREATE TABLE ModelProfiles (
                RunId TEXT NOT NULL PRIMARY KEY, ProfileId TEXT NOT NULL,
                ObservedCalls INTEGER NOT NULL, Truncated INTEGER NOT NULL,
                Incomplete INTEGER NOT NULL, Finalized INTEGER NOT NULL,
                CompletedTicks INTEGER NULL, ExpiresTicks INTEGER NULL, Expired INTEGER NOT NULL DEFAULT 0,
                SchemaVersion INTEGER NOT NULL, SummaryJson TEXT NULL);
            CREATE TABLE ModelCalls (
                RunId TEXT NOT NULL, Sequence INTEGER NOT NULL, CallId TEXT NOT NULL, MetadataJson TEXT NOT NULL,
                PRIMARY KEY (RunId, Sequence), UNIQUE (CallId));
            CREATE TABLE ExecutionActivities (
                RunId TEXT NOT NULL, Sequence INTEGER NOT NULL, ActivityId TEXT NOT NULL, MetadataJson TEXT NOT NULL,
                PRIMARY KEY (RunId, Sequence), UNIQUE (ActivityId));
            CREATE INDEX IX_ModelProfiles_Expiry ON ModelProfiles (Expired, ExpiresTicks);
            """);
    }
}
