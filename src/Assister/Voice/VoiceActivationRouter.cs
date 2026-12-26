using Assister.Contracts;
using Assister.Interactions;
using Assister.Persistence;
using Assister.Satellites;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Assister.Voice;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<VoicePipelineMode>))]
public enum VoicePipelineMode { TurnBased, RealTime }

public sealed record FollowUpPreference(string Id, string WindowsJson);

public sealed class PipelinePreference
{
    public string Id { get; set; } = "";
    public string? SatelliteId { get; set; }
    public string Mode { get; set; } = "";
    public bool ForceTurnBased { get; set; }
}

public sealed record PipelineSelection(VoicePipelineMode DefaultMode, VoicePipelineMode? OverrideMode, bool ForceTurnBased,
    VoicePipelineMode Requested, VoicePipelineMode Effective, string? Reason);

public interface ILiveVoiceSatellite : ISatelliteConnection
{
    ILiveVoiceEndpoint Endpoint { get; }
    Task<VoiceResult> RunLiveAsync(Guid? ConversationId, CancellationToken Token);
}

public sealed class VoicePipelinePolicy(AssisterDbContext Database, IConfiguration Configuration, SatelliteManager Manager)
{
    // No production transport has negotiated duplex capture and independent flush yet.
    public const string Compatibility = "RealTime unavailable. Current transports only support TurnBased.";

    public object Readiness(string Id)
    {
        var State = Manager.State(Id);
        Manager.TryGet(Id, out var Connection);
        var Dedicated = Connection is OfficeOutput;
        var Evidence = (Connection as ILiveVoiceSatellite)?.Endpoint.Capabilities;
        var Reason = Connection is null ? "Device offline." :
            Dedicated ? "Dedicated host owns voice. This link is for announcements." :
            Evidence is null ? "No negotiated duplex transport on this connection." : Evidence.GetIncompatibility();
        return new
        {
            State.ConnectionState, State.FirmwareVersion, State.Capabilities.StreamingVoicePlayback,
            Dedicated, ManagedTransportReady = Reason is null, Reason,
            Evidence?.SessionProtocolNegotiated, Evidence?.IndependentAudio, Evidence?.PlaybackGenerationFencing,
            Evidence?.PrivateMicrophoneActive, HasGrant = Evidence?.RemainingDeviceGrant > TimeSpan.Zero
        };
    }

    public async Task<FollowUpWindows> WindowsAsync(string Id, CancellationToken Token)
    {
        var Json = await Database.FollowUpPreferences.Where(Row => Row.Id == Id)
            .Select(Row => Row.WindowsJson).SingleOrDefaultAsync(Token);
        if (Json is not null)
        {
            try
            {
                if (JsonSerializer.Deserialize<FollowUpWindows>(Json) is { } Saved && Saved.Valid()) return Saved;
            }
            catch (JsonException) { }
        }
        return new();
    }

    public async Task<IResult> SaveWindowsAsync(string Id, FollowUpWindows Windows, CancellationToken Token)
    {
        if (!Windows.Valid()) return Results.BadRequest(new { Error = "Use 1 to 30 seconds for every window." });
        var Json = JsonSerializer.Serialize(Windows);
        var Count = await Database.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO FollowUpPreferences (Id, WindowsJson)
            SELECT Id, {Json} FROM Satellites WHERE Id = {Id}
            ON CONFLICT(Id) DO UPDATE SET WindowsJson = excluded.WindowsJson
            """, Token);
        return Count == 1 ? Results.NoContent() : Results.NotFound();
    }

    public async Task<PipelineSelection> ReadAsync(string? Id, CancellationToken Token)
    {
        var Rows = await Database.PipelinePreferences.AsNoTracking()
            .Where(Row => Row.Id == "*" || Row.Id == Id).ToListAsync(Token);
        var Global = Rows.SingleOrDefault(Row => Row.SatelliteId is null);
        var Local = Rows.SingleOrDefault(Row => Row.SatelliteId is not null);
        return Resolve(Global?.Mode ?? Configuration["Voice:DefaultPipeline"], Local?.Mode, Global?.ForceTurnBased == true);
    }

    public static PipelineSelection Resolve(string? Default, string? Local, bool Force)
    {
        static VoicePipelineMode Parse(string? Value) => Value == "RealTime"
            ? VoicePipelineMode.RealTime : VoicePipelineMode.TurnBased;
        var Global = Parse(Default);
        VoicePipelineMode? Override = Local is null ? null : Parse(Local);
        var Requested = Override ?? Global;
        var Invalid = Default is not (null or "TurnBased" or "RealTime") || Local is not (null or "TurnBased" or "RealTime");
        return new(Global, Override, Force, Requested, VoicePipelineMode.TurnBased,
            Force ? "TurnBased rollback is active." :
            Invalid ? "Invalid pipeline configuration. Using TurnBased." :
            Requested == VoicePipelineMode.RealTime ? Compatibility : null);
    }

    public async Task<IResult> SaveAsync(string? Id, PipelineChange Change, CancellationToken Token)
    {
        if (Id is not null && !await Database.Satellites.AnyAsync(Row => Row.Id == Id, Token))
            return Results.NotFound();
        if (Id is not null && Change.ForceTurnBased) return Results.BadRequest();
        if (Id is not null && Change.Mode == "Inherit")
        {
            await Database.PipelinePreferences.Where(Row => Row.SatelliteId == Id).ExecuteDeleteAsync(Token);
            return Results.NoContent();
        }
        if (Change.Mode is not ("TurnBased" or "RealTime")) return Results.BadRequest();
        if (Id is not null && Change.Mode == "RealTime" &&
            (!Manager.TryGet(Id, out var Current) || Current is not ILiveVoiceSatellite Live ||
             Live.Endpoint.Capabilities.GetIncompatibility() != null))
            return Results.Conflict(new { Error = Compatibility });

        await Database.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO PipelinePreferences (Id, SatelliteId, Mode, ForceTurnBased)
            VALUES ({Id ?? "*"}, {Id}, {Change.Mode}, {Change.ForceTurnBased})
            ON CONFLICT(Id) DO UPDATE SET Mode = excluded.Mode, ForceTurnBased = excluded.ForceTurnBased
            """, Token);
        return Results.NoContent();
    }
}

public sealed record PipelineChange(string Mode, bool ForceTurnBased);

public static class PipelineSettingsEndpoints
{
    public static void MapPipelineSettings(this WebApplication App)
    {
        var Group = App.MapGroup("/api/settings/voice-pipeline");
        Group.MapGet("/readiness", (VoicePipelinePolicy Policy, string satelliteId) => Policy.Readiness(satelliteId));
        Group.MapGet("/follow-up", (VoicePipelinePolicy Policy, string satelliteId, CancellationToken Token) =>
            Policy.WindowsAsync(satelliteId, Token));
        Group.MapPut("/follow-up", (HttpContext Http, VoicePipelinePolicy Policy, FollowUpWindows Windows,
            string satelliteId, CancellationToken Token) =>
            ClientCredentialEndpoints.CheckDeviceAdmin(Http, App.Configuration) is { } Denied
                ? Task.FromResult(Denied) : Policy.SaveWindowsAsync(satelliteId, Windows, Token));
        Group.MapGet("/", async (VoicePipelinePolicy Policy, string? satelliteId, CancellationToken Token) =>
            new { Selection = await Policy.ReadAsync(satelliteId, Token), VoicePipelinePolicy.Compatibility });
        Group.MapPut("/", (HttpContext Http, VoicePipelinePolicy Policy, PipelineChange Change,
            string? satelliteId, CancellationToken Token) =>
            ClientCredentialEndpoints.CheckDeviceAdmin(Http, App.Configuration) is { } Denied
                ? Task.FromResult(Denied) : Policy.SaveAsync(satelliteId, Change, Token));
    }
}

public sealed class VoiceActivationRouter(VoicePipelinePolicy Policy, VoicePipeline TurnBased, SatelliteManager Manager)
{
    public static PipelineSelection Select(PipelineSelection Selection, RealTimeTransportCapabilities? Evidence)
    {
        if (Selection.ForceTurnBased || Selection.OverrideMode != VoicePipelineMode.RealTime ||
            Selection.Reason != VoicePipelinePolicy.Compatibility || Evidence == null) return Selection;
        return Evidence.GetIncompatibility() is { } Reason ? Selection with { Reason = Reason }
            : Selection with { Effective = VoicePipelineMode.RealTime, Reason = null };
    }

    public async Task<VoiceResult> RunAsync(ISatelliteConnection Satellite, Guid? ConversationId, CancellationToken Token)
    {
        var Selection = await Policy.ReadAsync(Satellite.SatelliteId, Token);
        if (Satellite is ILiveVoiceSatellite Live && Manager.TryGet(Satellite.SatelliteId, out var Current)
            && ReferenceEquals(Current, Live))
            Selection = Select(Selection, Live.Endpoint.Capabilities);
        if (Selection.Reason is not null) Manager.Record(Satellite.SatelliteId, "Voice pipeline", Selection.Reason);
        return Selection.Effective switch
        {
            VoicePipelineMode.TurnBased => await TurnBased.RunAsync(Satellite, ConversationId, Token),
            VoicePipelineMode.RealTime => await ((ILiveVoiceSatellite)Satellite).RunLiveAsync(ConversationId, Token),
            _ => throw new InvalidOperationException("No negotiated pipeline runner.")
        };
    }
}
