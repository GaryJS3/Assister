using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Assister.Persistence.Migrations;

[DbContext(typeof(AssisterDbContext))]
[Migration("20261225040000_DailyBriefings")]
public sealed class DailyBriefings : Migration
{
    protected override void Up(MigrationBuilder Builder) => Builder.Sql("""
        CREATE TABLE BriefingPreferences(SatelliteId TEXT PRIMARY KEY, Short INTEGER, Unit TEXT);
        CREATE TABLE BriefingDeliveries(SatelliteId TEXT NOT NULL, LocalDate TEXT NOT NULL,
            PRIMARY KEY(SatelliteId,LocalDate));
        """);

    protected override void Down(MigrationBuilder Builder)
    {
        Builder.DropTable("BriefingDeliveries");
        Builder.DropTable("BriefingPreferences");
    }
}
