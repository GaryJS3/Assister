using Assister.Modules.HomeAssistant;
using Assister.Persistence;
using Microsoft.EntityFrameworkCore;
using Assister.Satellites;

namespace Assister.Diagnostics;

public static class DashboardEndpoints
{
    public static void MapDashboard(this WebApplication App)
    {
        App.Services.GetRequiredService<RunStore>();
        App.MapRunAudio();
        App.MapGet("/api/diagnostics/runs", (RunStore Store) => Results.Ok(Store.Snapshot()));
        App.MapPost("/api/diagnostics/runs/{id:guid}/listening", (Guid Id, ListeningReport Report, RunStore Store) =>
            Store.RecordListening(Id, Report) ? Results.NoContent() : Results.BadRequest());
        App.MapGet("/api/diagnostics/runs/{id}", (string Id, RunStore Store) =>
            Guid.TryParse(Id, out var RunId) && Store.Get(RunId) is { } Run ? Results.Ok(Run) : Results.NotFound());
        App.MapGet("/api/diagnostics/health", async (AssisterDbContext Database, HomeAssistantClient HomeAssistant,
            HomeAssistantStateCache Cache, ComponentHealth Health, SatelliteManager Satellites, CancellationToken Token) =>
        {
            var DatabaseHealthy = false;
            try { DatabaseHealthy = await Database.Database.CanConnectAsync(Token); }
            catch (Exception Error) when (Error is not OperationCanceledException) { }
            return Results.Ok(new
            {
                CheckedAt = DateTimeOffset.UtcNow,
                Components = new[]
                {
                    new ComponentStatus("Database", DatabaseHealthy ? "Healthy" : "Unavailable", "Live SQLite connectivity check"),
                    new ComponentStatus("Home Assistant", HomeAssistant.Status, Cache.Snapshot().IsStale ? "Entity cache is stale" : "Entity cache is current"),
                    new ComponentStatus("Satellites", Satellites.Count > 0 ? "Connected" : "Unavailable", $"{Satellites.Count} connected; {Satellites.ActiveSessionCount} active sessions")
                }.Concat(Health.Snapshot())
            });
        });
    }
}
