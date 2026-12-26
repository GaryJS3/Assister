using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Assister.Persistence.Migrations;

[DbContext(typeof(AssisterDbContext))]
[Migration("20261225010000_ReminderPauses")]
public sealed class ReminderPauses : Migration
{
    protected override void Up(MigrationBuilder Builder) => Builder.Sql("""
        CREATE TABLE ReminderPauses(ReminderId TEXT PRIMARY KEY REFERENCES Reminders(Id) ON DELETE CASCADE, ResumeAt INTEGER);
        CREATE INDEX IX_ReminderPauses_ResumeAt ON ReminderPauses(ResumeAt);
        CREATE TRIGGER ReminderPauseCleanup AFTER UPDATE OF Status ON Reminders WHEN NEW.Status <> 'active'
        BEGIN DELETE FROM ReminderPauses WHERE ReminderId=NEW.Id; END;
        """);

    protected override void Down(MigrationBuilder Builder) =>
        Builder.Sql("DROP TRIGGER ReminderPauseCleanup; DROP TABLE ReminderPauses;");
}
