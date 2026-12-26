using System.Text.Json;
using System.Text.RegularExpressions;
using Assister;
using Assister.Contracts;
using Assister.Intents;
using Assister.Modules.HomeAssistant;
using Assister.Persistence;
using Assister.Satellites;
using Assister.Voice;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

if (args is ["--review", var HistoryPath, var ReplyPath, var ReviewPath])
    return ReplyAudit.Run(HistoryPath, ReplyPath, ReviewPath);

if (args.Length != 3 || args[0] == "--review")
{
    Console.Error.WriteLine("Usage: Assister.RequestAudit history.jsonl snapshot.json new-results.jsonl");
    Console.Error.WriteLine("       Assister.RequestAudit --review history.jsonl replies.jsonl new-findings.jsonl");
    return 2;
}

var Options = JsonSerializerOptions.Web;
var Snapshot = JsonSerializer.Deserialize<Fixture>(await File.ReadAllTextAsync(args[1]), Options)!;
var Inputs = File.ReadLines(args[0]).Where(L => !string.IsNullOrWhiteSpace(L))
    .Select(L => JsonSerializer.Deserialize<Recorded>(L, Options)!).ToArray();
if (Inputs.Any(R => string.IsNullOrWhiteSpace(R.Id)) || Inputs.DistinctBy(R => R.Id, StringComparer.OrdinalIgnoreCase).Count() != Inputs.Length)
    throw new InvalidDataException("Export each distinct run once and retain repeated utterances with different IDs.");
await using var Writer = new StreamWriter(File.Open(args[2], FileMode.CreateNew, FileAccess.Write, FileShare.Read));
var Temp = Directory.CreateTempSubdirectory("assister-request-audit-");
try
{
    // Never load deployment configuration, start hosted services, connect to a
    // satellite, or issue real model, HA, calendar or synthesis requests.
    var Builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Temp.FullName, EnvironmentName = "Production", Args = [] });
    Builder.Configuration.Sources.Clear();
    Builder.Configuration.AddInMemoryCollection();
    Builder.Configuration["Assister:DataPath"] = Temp.FullName;
    Builder.Configuration["Diagnostics:PersistHistory"] = "false";
    Builder.Configuration["Assister:TimeZone"] = Snapshot.TimeZone;
    if (Snapshot.Rooms != null)
        foreach (var Room in Snapshot.Rooms)
            Builder.Configuration["Briefings:Rooms:" + Room.Key] = Room.Value;
    foreach (var (Name, Values) in new[] { ("ReadOnlyAreas", Snapshot.ReadOnlyAreas), ("ReadOnlyEntities", Snapshot.ReadOnlyEntities) })
        for (var Index = 0; Index < (Values?.Length ?? 0); Index++)
            Builder.Configuration[$"HomeAssistant:{Name}:{Index}"] = Values![Index];
    Builder.Configuration["HomeAssistant:Url"] = "http://snapshot.invalid/";
    Builder.Configuration["HomeAssistant:Token"] = "offline";
    Builder.Logging.ClearProviders();
    Builder.Services.AddAssisterServices();
    var Sandbox = new OfflineProviders(Snapshot.History);
    Builder.Services.RemoveAll<IHomeAssistantClient>();
    Builder.Services.RemoveAll<ILanguageModel>();
    Builder.Services.RemoveAll<IHttpClientFactory>();
    Builder.Services.AddSingleton<IHomeAssistantClient>(Sandbox);
    Builder.Services.AddSingleton<ILanguageModel>(Sandbox);
    Builder.Services.AddSingleton<IHttpClientFactory>(Sandbox);
    await using var App = Builder.Build();
    await using (var Scope = App.Services.CreateAsyncScope())
    {
        var Database = Scope.ServiceProvider.GetRequiredService<AssisterDbContext>();
        await Database.Database.MigrateAsync();
        var Store = Scope.ServiceProvider.GetRequiredService<IntentStore>();
        await Store.InitializeAsync(default);
        foreach (var Rule in Snapshot.Overrides ?? []) await Store.SaveAsync(Rule, default);
    }
    var Cache = App.Services.GetRequiredService<HomeAssistantStateCache>();
    Cache.Load(Snapshot.States, JsonSerializer.SerializeToElement(new { }), Snapshot.Entities, Snapshot.Devices, Snapshot.Areas);
    Cache.SetStale(false);
    var Settings = new LiveHistorySettings(TimeZoneInfo.FindSystemTimeZoneById(Snapshot.TimeZone),
        Snapshot.OutdoorTemperature, Snapshot.SolarGeneration, Snapshot.RoomTemperature);
    var Sessions = new Dictionary<string, Guid>();
    var Previous = new Dictionary<string, LiveFollowUp>();
    var Errors = 0;

    foreach (var Row in Inputs)
    {
        try
        {
            await Writer.WriteLineAsync(JsonSerializer.Serialize(await Replay(Row), Options));
        }
        catch (RegexMatchTimeoutException Error)
        {
            // Never include the input, pattern or exception message in a report.
            // A replay can already have advanced conversation state. Do not retry it.
            Errors++;
            var Site = new System.Diagnostics.StackTrace(Error).GetFrames()
                .Select(Frame => Frame.GetMethod())
                .FirstOrDefault(Method => Method?.DeclaringType?.Assembly == typeof(RequestCoordinator).Assembly);
            await Writer.WriteLineAsync(JsonSerializer.Serialize(new
            {
                Row.Id, Row.Turn, category = "error", error = nameof(RegexMatchTimeoutException),
                stage = Site is null ? null : $"{Site.DeclaringType?.Name}.{Site.Name}",
                timeoutMs = Error.MatchTimeout.TotalMilliseconds, inputLength = Error.Input.Length
            }, Options));
        }
        catch (Exception Error)
        {
            Errors++;
            await Writer.WriteLineAsync(JsonSerializer.Serialize(new { Row.Id, Row.Turn, category = "error", error = Error.GetType().Name }, Options));
        }
    }
    Console.WriteLine($"Reviewed {Inputs.Length} runs, {Errors} errors.");
    return Errors == 0 ? 0 : 1;

    async Task<object> Replay(Recorded Row)
    {
        if (string.IsNullOrWhiteSpace(Row.Message))
            return new { Row.Id, category = "no-text", Row.Outcome };
        if (Row.Outcome is "ignored" or "acknowledged")
        {
            // The acknowledgement-only channel must never route ambient
            // transcripts into a general request or language model.
            var Accepted = AnnouncementLevels.IsAcknowledgement(Row.Message);
            return new { Row.Id, category = "acknowledgement", Row.Outcome, recognized = Accepted };
        }

        var Key = (Row.Device ?? "unknown") + "/" + (Row.Conv ?? Row.Id);
        Guid? Conversation = Sessions.TryGetValue(Key, out var Saved) ? Saved : null;
        Previous.TryGetValue(Key, out var Prior);
        var Office = Row.Verified == null ? null :
            OfficeReview.Review(Row.Verified, Settings, Prior, Row.Area ?? "office", At: Row.AtUtc);
        var Message = Office?.ControllerText ?? Row.Message;
        if (Office?.NewConversation == true) Conversation = null;
        var Request = new UserRequest(Message, Row.Device ?? "replay", Row.Area, Conversation, Conversation == null,
            Office?.History is { } History ? [History.Metadata()] : null);
        await using var Scope = App.Services.CreateAsyncScope();
        using var Limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Sandbox.Reset();
        var Result = await Scope.ServiceProvider.GetRequiredService<IRequestCoordinator>().ProcessAsync(Request, Limit.Token);
        if (Result.ConversationId is Guid Fresh && Row.Conv != null) Sessions[Key] = Fresh;
        if (Office != null)
        {
            // Use the preceding recorded utterance and reply for wake-free
            // eligibility. The synthetic model has no answer to contribute.
            var Last = Result with { Response = Row.Answer ?? Result.Response, SpokenResponse = Row.Answer,
                HandledBy = Row.Handler ?? Result.HandledBy, Outcome = Row.Outcome };
            Previous[Key] = LiveFollowUp.From(Row.Routed ?? Message, Last, Conversation != null, Prior?.DeviceTopic ?? false);
        }

        return new
        {
            Row.Id, Row.Turn, Row.Source, original = Row.Outcome, wasHandledBy = Row.Handler,
            category = Sandbox.Model ? "model-required" : Sandbox.Recovery ? "name-recovery-required" :
                Sandbox.Blocked ? "external-data-required" : "coordinator",
            Result.HandledBy, outcome = Sandbox.Model ? null : Result.Outcome, Result.EntityIds,
            controls = Sandbox.Controls, availableTools = Sandbox.Tools, snapshotHistory = Sandbox.Served,
            office = Office == null ? null : new { Office.Decision, Office.Dropped, Office.Rewrite,
                sameRequest = Office.ControllerText == Row.Message, sameRouting = Office.RoutedText == Row.Routed }
        };
    }
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    Temp.Delete(true);
}

internal sealed record Recorded(string Id, long? Turn, string? Conv, string? Device, string? Area, string? Message,
    string? Answer, string Outcome, string? Source, string? Handler, string? Verified, string? Routed, DateTimeOffset? AtUtc);
internal sealed record Fixture(JsonElement States, JsonElement Entities, JsonElement Devices, JsonElement Areas,
    string TimeZone = "America/New_York", string? OutdoorTemperature = null, string? SolarGeneration = null,
    string? RoomTemperature = null, IntentDefinition[]? Overrides = null, JsonElement History = default,
    Dictionary<string, string>? Rooms = null, string[]? ReadOnlyAreas = null, string[]? ReadOnlyEntities = null);

// The only outgoing operations supported by this process are writes into the
// disposable store and the specified output file. A model handoff is evidence
// of routing only, never an assertion of successful execution.
internal sealed class OfflineProviders(JsonElement History) : HttpMessageHandler, IHttpClientFactory, IHomeAssistantClient, ILanguageModel
{
    public List<HomeAssistantControl> Controls { get; } = [];
    public HashSet<string> Tools { get; } = new();
    public bool Blocked { get; private set; }
    public bool Served { get; private set; }
    public bool Model { get; private set; }
    public bool Recovery { get; private set; }
    public void Reset()
    {
        Controls.Clear();
        Tools.Clear();
        Served = Blocked = Model = Recovery = false;
    }
    public HttpClient CreateClient(string Name) => new(this, false);
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage Request, CancellationToken Token)
    {
        if (Request.Method == HttpMethod.Get && Request.RequestUri is { } Uri &&
            Uri.AbsolutePath.StartsWith("/api/history/period/", StringComparison.Ordinal) && History.ValueKind == JsonValueKind.Array)
        {
            var Query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(Uri.Query);
            var Ids = Query["filter_entity_id"].ToString().Split(',');
            var Series = History.EnumerateArray().Where(S => S.GetArrayLength() > 0 &&
                Ids.Contains(S[0].GetProperty("entity_id").GetString())).ToArray();
            if (Series.Length == Ids.Length && DateTimeOffset.TryParse(System.Uri.UnescapeDataString(Uri.Segments.Last()), out var Start)
                && DateTimeOffset.TryParse(Query["end_time"], out var End))
            {
                static DateTimeOffset At(JsonElement Point) =>
                    (Point.TryGetProperty("last_updated", out var Time) ? Time : Point.GetProperty("last_changed")).GetDateTimeOffset();
                var Ranges = Series.Select(S =>
                {
                    var Points = S.EnumerateArray().Where(P => At(P) <= End).OrderBy(At).ToArray();
                    var First = Array.FindLastIndex(Points, P => At(P) <= Start);
                    var Id = S[0].GetProperty("entity_id").GetString();
                    return Points.Skip(Math.Max(0, First)).Select(P => new { entity_id = Id, state = P.GetProperty("state"), last_changed = At(P) });
                });
                Served = true;
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(Ranges))
                });
            }
        }
        Blocked = true;
        throw new HttpRequestException("Offline replay");
    }
    public Task ControlAsync(HomeAssistantControl Control, CancellationToken Token)
    {
        Controls.Add(Control);
        return Task.CompletedTask;
    }
    public Task<LlmResponse> CompleteAsync(LlmRequest Request, CancellationToken Token)
    {
        if (Request.ToolChoice == "none" && Request.Messages[0].Content?.Contains("deterministic device intent") == true)
        {
            Recovery = true;
            return Task.FromResult(new LlmResponse("{\"target\":null}", [], "stop"));
        }
        Model = true;
        foreach (var Tool in Request.Tools ?? []) Tools.Add(Tool.Function.Name);
        return Task.FromResult(new LlmResponse("Offline model boundary.", [], "stop"));
    }
    public IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest Request, CancellationToken Token)
        => throw new NotSupportedException();
}
