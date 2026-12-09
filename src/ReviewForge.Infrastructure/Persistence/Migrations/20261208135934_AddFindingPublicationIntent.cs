using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReviewForge.Infrastructure.Persistence.Migrations;

public partial class AddFindingPublicationIntent : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.AddColumn<string>(name: "PublicationIntentJson", table: "Findings", type: "TEXT", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.DropColumn(name: "PublicationIntentJson", table: "Findings");
}
