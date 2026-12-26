using System.Text.Json;
using Assister.Interactions;
using Assister.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Assister.Satellites;

// Only confirmed repeats are recoverable. Initial retries remain with their scheduler.
// No audio, transport session, listening grant or credential is stored here.
public sealed class AlertLedger(IServiceScopeFactory Scopes)
{
    internal sealed record Payload(string Text, AlertTarget? Target, AnnouncementImportance Importance,
        Guid? Notification, bool Broadcast);

    internal IEnumerable<(Guid Occurrence, string Satellite, Payload Alert, long NextTicks)> Load()
    {
        using var Scope = Scopes.CreateScope();
        var Database = Scope.ServiceProvider.GetRequiredService<AssisterDbContext>();
        Database.Database.OpenConnection();
        using var Query = Database.Database.GetDbConnection().CreateCommand();
        // A cancellation or a new broadcast can commit just before process shutdown,
        // before the scheduler has retired the old in-memory occurrence.
        Query.CommandText = """
            DELETE FROM PendingAlerts
            WHERE json_extract(Payload,'$.Target.Kind')='reminder'
              AND json_extract(Payload,'$.Target.ScheduleId') IS NOT NULL
              AND NOT EXISTS (
                SELECT 1 FROM Reminders r
                WHERE r.Id=json_extract(Payload,'$.Target.ScheduleId')
                  AND r.Status IN ('active','completed')
                  AND (NOT json_extract(Payload,'$.Broadcast') OR EXISTS (
                    SELECT 1 FROM ReminderBroadcastDeliveries d
                    WHERE d.ReminderId=r.Id AND d.DueAt=json_extract(Payload,'$.Target.DueAt')
                      AND d.SatelliteId=PendingAlerts.Satellite)));
            """;
        Query.ExecuteNonQuery();
        var Stale = new List<string>();
        Query.CommandText = "SELECT Occurrence,Satellite,Payload,NextTicks FROM PendingAlerts ORDER BY Sequence";
        using (var Rows = Query.ExecuteReader())
        {
            while (Rows.Read())
            {
                var Alert = JsonSerializer.Deserialize<Payload>(Rows.GetString(2))!;
                var Satellite = Rows.GetString(1);
                if (Alert.Notification is { } Id &&
                    Scope.ServiceProvider.GetService<NotificationStore>()?.RestoreSatelliteDelivery(Id, Satellite) == false)
                {
                    Stale.Add(Rows.GetString(0));
                    continue;
                }
                yield return (Guid.Parse(Rows.GetString(0)), Satellite, Alert, Rows.GetInt64(3));
            }
        }
        foreach (var Occurrence in Stale)
            Database.Database.ExecuteSqlInterpolated($"DELETE FROM PendingAlerts WHERE Occurrence={Occurrence}");
    }

    // The manager serializes alert mutations. Commit before publishing a new deadline or
    // dropping an occurrence. A separate short-lived scope never shares a scheduler reader.
    internal bool Write(Guid Occurrence, string Satellite, Payload Alert, long? NextTicks, bool Initial, bool Snooze)
    {
        using var Scope = Scopes.CreateScope();
        var Database = Scope.ServiceProvider.GetRequiredService<AssisterDbContext>();
        Database.Database.OpenConnection();
        var Connection = (SqliteConnection)Database.Database.GetDbConnection();
        Connection.DefaultTimeout = 1;
        using var Transaction = Connection.BeginTransaction();
        using var Command = Connection.CreateCommand();
        Command.Transaction = Transaction;
        Command.Parameters.AddWithValue("$id", Occurrence.ToString());
        Command.Parameters.AddWithValue("$speaker", Satellite);
        if (NextTicks.HasValue)
        {
            // Snoozing an older alert never changes which alert played most recently.
            Command.CommandText = Snooze && !Initial
                ? "UPDATE PendingAlerts SET NextTicks=$next WHERE Occurrence=$id AND Satellite=$speaker"
                : """
                INSERT OR REPLACE INTO PendingAlerts(Occurrence, Satellite, Payload, NextTicks)
                VALUES($id, $speaker, $payload, $next);
                """;
            Command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(Alert));
            Command.Parameters.AddWithValue("$next", NextTicks.Value);
        }
        else Command.CommandText = "DELETE FROM PendingAlerts WHERE Occurrence=$id";
        Command.ExecuteNonQuery();

        // Close the first-delivery crash window, including Stop during playback.
        // Inline scheduler updates are also conditional, so retries are harmless.
        if (Alert.Target is { ScheduleId: { } Source, DueAt: { } Due } Target &&
            (Initial || Alert.Broadcast && !NextTicks.HasValue))
        {
            Command.Parameters.AddWithValue("$source", Source);
            Command.Parameters.AddWithValue("$due", Due);
            if (Alert.Broadcast)
            {
                Command.CommandText = """
                    UPDATE ReminderBroadcastDeliveries SET Delivered=1
                    WHERE ReminderId=$source AND DueAt=$due AND ($all OR SatelliteId=$speaker)
                    """;
                Command.Parameters.AddWithValue("$all", !NextTicks.HasValue);
            }
            else if (Target.Kind == "timer")
                Command.CommandText = """
                    UPDATE Timers SET Status='completed'
                    WHERE Id=$source AND Status='notification-pending' AND DueAt=$due
                    """;
            else
            {
                Command.CommandText = """
                    UPDATE Reminders SET NextDueAt=$following,
                        Status=CASE WHEN COALESCE((SELECT OneTime FROM ReminderPolicies WHERE ReminderId=Reminders.Id),0)=1
                            THEN 'completed' ELSE 'active' END
                    WHERE Id=$source AND Status='active' AND NextDueAt=$due
                    """;
                Command.Parameters.AddWithValue("$following", Target.NextDueAt!.Value);
            }
            // A cancellation or edit won the race with first playback. Drop the
            // tentative pending record rather than repeating the obsolete alert.
            if (Command.ExecuteNonQuery() == 0 && NextTicks.HasValue) return false;
        }
        Transaction.Commit();
        return true;
    }
}
