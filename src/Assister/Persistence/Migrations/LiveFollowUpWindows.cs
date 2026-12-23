using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Assister.Persistence.Migrations;

[DbContext(typeof(AssisterDbContext))]
[Migration("202612230001_LiveFollowUpWindows")]
public sealed class LiveFollowUpWindows : Migration
{
    protected override void Up(MigrationBuilder Builder) => Builder.Sql("""
        CREATE TABLE FollowUpPreferences (
            Id TEXT NOT NULL PRIMARY KEY REFERENCES Satellites(Id) ON DELETE CASCADE,
            WindowsJson TEXT NOT NULL);
        """);

    protected override void Down(MigrationBuilder Builder) =>
        Builder.DropTable("FollowUpPreferences");
}
