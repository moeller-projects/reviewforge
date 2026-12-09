using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReviewForge.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddResolveReplyAttempt : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "ReplyAttempted",
            table: "ResolveActions",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ReplyAttempted",
            table: "ResolveActions");
    }
}
