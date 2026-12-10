using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReviewForge.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261210203428_DropPushedFixes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "PushedFixes");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "PushedFixes",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                AiDrafted = table.Column<bool>(type: "INTEGER", nullable: false),
                CommitSha = table.Column<string>(type: "TEXT", nullable: false),
                CommitSubject = table.Column<string>(type: "TEXT", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                DedupeKey = table.Column<string>(type: "TEXT", nullable: false),
                Org = table.Column<string>(type: "TEXT", nullable: false),
                PrId = table.Column<int>(type: "INTEGER", nullable: false),
                Project = table.Column<string>(type: "TEXT", nullable: false),
                Pushed = table.Column<bool>(type: "INTEGER", nullable: false),
                ReplyPosted = table.Column<bool>(type: "INTEGER", nullable: false),
                RepositoryId = table.Column<string>(type: "TEXT", nullable: false),
                RunId = table.Column<Guid>(type: "TEXT", nullable: false),
                ThreadId = table.Column<int>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PushedFixes", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_PushedFixes_Org_Project_RepositoryId_PrId",
            table: "PushedFixes",
            columns: new[] { "Org", "Project", "RepositoryId", "PrId" });
    }
}
