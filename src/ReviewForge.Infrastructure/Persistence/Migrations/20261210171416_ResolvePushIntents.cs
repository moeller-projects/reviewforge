using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReviewForge.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261210171416_ResolvePushIntents : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ResolvePushIntents",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                RunId = table.Column<Guid>(type: "TEXT", nullable: false),
                Org = table.Column<string>(type: "TEXT", nullable: false),
                Project = table.Column<string>(type: "TEXT", nullable: false),
                RepositoryId = table.Column<string>(type: "TEXT", nullable: false),
                PrId = table.Column<int>(type: "INTEGER", nullable: false),
                PinnedHeadSha = table.Column<string>(type: "TEXT", nullable: false),
                BranchName = table.Column<string>(type: "TEXT", nullable: false),
                CommitShasJson = table.Column<string>(type: "TEXT", nullable: false),
                ActionsJson = table.Column<string>(type: "TEXT", nullable: false),
                SummaryText = table.Column<string>(type: "TEXT", nullable: false),
                CloseSummary = table.Column<bool>(type: "INTEGER", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                ConfirmedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                RepliedThreadIdsJson = table.Column<string>(type: "TEXT", nullable: false),
                ActionCount = table.Column<int>(type: "INTEGER", nullable: false),
                ReplyCount = table.Column<int>(type: "INTEGER", nullable: false),
                SummaryPosted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ResolvePushIntents", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ResolvePushIntents_Pending",
            table: "ResolvePushIntents",
            columns: new[] { "Org", "Project", "RepositoryId", "PrId", "ConfirmedAt", "SummaryPosted", "ReplyCount", "ActionCount" });

        migrationBuilder.CreateIndex(
            name: "IX_ResolvePushIntents_Pr_Run",
            table: "ResolvePushIntents",
            columns: new[] { "Org", "Project", "RepositoryId", "PrId", "RunId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ResolvePushIntents");
    }
}
