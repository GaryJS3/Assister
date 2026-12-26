using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Assister.Persistence.Migrations;

[DbContext(typeof(AssisterDbContext))]
[Migration("20261225000200_PendingAlerts")]
public sealed class PendingAlerts : Migration
{
    protected override void Up(MigrationBuilder Builder) => Builder.Sql("""
        CREATE TABLE PendingAlerts(
            Sequence INTEGER PRIMARY KEY,
            Occurrence TEXT NOT NULL,
            Satellite TEXT NOT NULL,
            Payload TEXT NOT NULL,
            NextTicks INTEGER NOT NULL,
            UNIQUE(Occurrence, Satellite));
        """);

    protected override void Down(MigrationBuilder Builder) => Builder.DropTable("PendingAlerts");
}
