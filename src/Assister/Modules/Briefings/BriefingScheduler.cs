using System.Globalization;
using Assister.Contracts;
using Assister.Modules.GoogleCalendar;
using Assister.Persistence;
using Assister.Satellites;

namespace Assister.Modules.Briefings;

// Explicit opt-in only. A brief outage may delay delivery by up to five minutes.
// A missed day is never replayed as this morning's briefing.
public sealed class BriefingScheduler(IServiceScopeFactory Scopes, SatelliteManager Manager, IConfiguration Config,
    ILogger<BriefingScheduler> Logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken Token)
    {
        if (!Config.GetValue<bool>("Briefings:Enabled")) return;
        while (!Token.IsCancellationRequested)
        {
            await TickAsync(DateTimeOffset.UtcNow, Token);
            await Task.Delay(TimeSpan.FromSeconds(30), Token);
        }
    }

    internal async Task TickAsync(DateTimeOffset Now, CancellationToken Token)
    {
        if (!Config.GetValue<bool>("Briefings:Enabled")) return;
        var Destinations = Config.GetSection("Briefings:Schedules").GetChildren().ToArray();
        await Parallel.ForEachAsync(Destinations, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = Token },
            async (Entry, Ct) =>
        {
            var Id = Entry.Key;
            if (!TimeOnly.TryParseExact(Entry.Value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var At)
                || !Manager.TryGet(Id, out var Speaker) || Manager.IsBusy(Id) ||
                !Manager.State(Id).Capabilities.AnnouncementPlayback) return;
            try
            {
                await using var Scope = Scopes.CreateAsyncScope();
                var Services = Scope.ServiceProvider;
                var Briefing = Services.GetRequiredService<DailyBriefing>();
                var Today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Now, Briefing.Zone).DateTime);
                var Due = CalendarNotificationSettings.LocalTime(Today, At, Briefing.Zone);
                if (Now < Due || Now >= Due.AddMinutes(5)) return;
                var Store = Services.GetRequiredService<LocalStore>();
                var Date = Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if ((await Store.QueryAsync("SELECT 1 FROM BriefingDeliveries WHERE SatelliteId=$p0 AND LocalDate=$p1", Ct, Id, Date)).Count > 0) return;
                var Result = await Briefing.BuildAsync(new("daily briefing", Id, Speaker!.Area), Now, Ct);
                if (Result.Outcome != "succeeded") return;
                using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                Deadline.CancelAfter(TimeSpan.FromSeconds(75));
                if (!await Manager.AnnounceAsync(Id, Result.Response, Services.GetRequiredService<ITextToSpeechProvider>(), Deadline.Token)) return;
                await Store.ExecuteAsync("""
                    INSERT OR IGNORE INTO BriefingDeliveries VALUES($p0,$p1);
                    DELETE FROM BriefingDeliveries WHERE LocalDate < $p2;
                    """, Ct, Id, Date, Today.AddDays(-7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            }
            catch (Exception Error) when (!Ct.IsCancellationRequested)
            {
                Logger.LogWarning("Scheduled briefing deferred ({Type}).", Error.GetType().Name);
            }
        });
    }
}
