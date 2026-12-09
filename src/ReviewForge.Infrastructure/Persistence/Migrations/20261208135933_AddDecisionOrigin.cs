using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReviewForge.Infrastructure.Persistence.Migrations;

public partial class AddDecisionOrigin : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "Origin", table: "FindingDecisions", type: "TEXT", nullable: false, defaultValue: "Unknown");
        // Approved compatibility assumption: only these historical server labels established explicit approval.
        migrationBuilder.Sql("UPDATE FindingDecisions SET Origin='Human' WHERE Actor IN ('header-key','dashboard-session');");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("ALTER TABLE FindingDecisions DROP COLUMN Origin;");
}
