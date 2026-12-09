using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReviewForge.Infrastructure.Persistence.Migrations;

public partial class AddSourcePublication : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "PublicationRetiredReason", table: "Findings", type: "TEXT", nullable: true);
        migrationBuilder.Sql("""
            CREATE TABLE SourcePublications (
                RunId TEXT COLLATE NOCASE NOT NULL PRIMARY KEY,
                EnvelopeJson TEXT NOT NULL,
                Revision INTEGER NOT NULL CHECK (Revision >= 0),
                Completed INTEGER NOT NULL CHECK (Completed IN (0,1))
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP TABLE SourcePublications;");
        migrationBuilder.DropColumn(name: "PublicationRetiredReason", table: "Findings");
    }
}
