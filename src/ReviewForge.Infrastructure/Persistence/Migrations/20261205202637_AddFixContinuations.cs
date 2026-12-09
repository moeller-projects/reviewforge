using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReviewForge.Infrastructure.Persistence.Migrations;

public partial class AddFixContinuations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE FixContinuations (
            RunId TEXT NOT NULL PRIMARY KEY COLLATE NOCASE,
            SelectionJson TEXT NOT NULL,
            ProgressJson TEXT NOT NULL,
            Revision INTEGER NOT NULL CHECK (Revision >= 0),
            Completed INTEGER NOT NULL CHECK (Completed IN (0,1)));
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP TABLE FixContinuations;");
}
