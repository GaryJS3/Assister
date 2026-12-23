using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Assister.Persistence.Migrations;

[DbContext(typeof(AssisterDbContext))]
[Migration("202612120001_VoicePipelinePreferences")]
public sealed class VoicePipelinePreferences : Migration
{
    protected override void Up(MigrationBuilder Builder) => Builder.Sql("""
        CREATE TABLE PipelinePreferences (
            Id TEXT NOT NULL PRIMARY KEY,
            SatelliteId TEXT NULL REFERENCES Satellites(Id) ON DELETE CASCADE,
            Mode TEXT NOT NULL,
            ForceTurnBased INTEGER NOT NULL,
            CHECK ((SatelliteId IS NULL AND Id = '*') OR
                   (SatelliteId IS NOT NULL AND Id = SatelliteId AND ForceTurnBased = 0)));
        CREATE INDEX IX_PipelinePreferences_SatelliteId ON PipelinePreferences(SatelliteId);
        """);

    protected override void Down(MigrationBuilder Builder) => Builder.DropTable("PipelinePreferences");
}
