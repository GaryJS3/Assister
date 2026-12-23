using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Globalization;
using Assister.Contracts;
using Assister.Diagnostics;

namespace Assister.Voice;

// Only the dedicated device host opts into real actions. The controller on
// the same machine owns the database, model, tool policy and conversation IDs.
public interface ILiveAssistantCoordinator : IStreamingRequestCoordinator
{
    Task ReportListeningAsync(Guid Run, ListeningReport Report);
}

public sealed class LiveAssistantCoordinator(HttpClient Http, ILogger<LiveAssistantCoordinator> Log, LiveHistorySettings? Settings = null)
    : ILiveAssistantCoordinator
{
    public static void Register(IServiceCollection Services, IConfiguration Configuration)
    {
        var Port = Configuration.GetValue<int>("AssisterPort");
        if (Port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(Port));
        if (Configuration["TimeZone"] is { } TimeZone)
            Services.AddSingleton(new LiveHistorySettings(TimeZoneInfo.FindSystemTimeZoneById(TimeZone),
                Configuration["OutdoorTemperature"], Configuration["SolarGeneration"], Configuration["RoomTemperature"]));
        Services.AddHttpClient<ILiveAssistantCoordinator, LiveAssistantCoordinator>(Client =>
        {
            Client.BaseAddress = new($"http://127.0.0.1:{Port}/");
            Client.Timeout = TimeSpan.FromSeconds(45);
            Client.MaxResponseContentBufferSize = 256 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(2)
        });
    }

    public async Task ReportListeningAsync(Guid Run, ListeningReport Report)
    {
        using var Limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var Response = await Http.PostAsJsonAsync($"api/diagnostics/runs/{Run}/listening", Report, Limit.Token);
        Response.EnsureSuccessStatusCode();
    }

    public async Task<RequestResult> ProcessAsync(UserRequest Request, CancellationToken Token)
    {
        try
        {
            Token.ThrowIfCancellationRequested();
            var Measurement = Request.Documents == null ? Settings?.CurrentTemperature(Request) : null;
            var History = Settings == null || Request.Documents != null ? null :
                LiveHistoryQuery.Parse(Request.Message, Settings.Zone, DateTimeOffset.UtcNow)?.WithSensors(Settings, Request.Area);
            if (History != null) Request = Request with { Documents = [History.Metadata()] };
            if (Measurement is { } Read && Regex.IsMatch(Read.Sensor, @"^sensor\.[a-z0-9_]+$"))
                Request = Request with { Message = $"What is the state of {Read.Sensor}?" };
            // Existing text ingress runs the same coordinator as TurnBased.
            // Never retry a POST. A lost response may follow a committed action.
            using var Response = await Http.PostAsJsonAsync("api/test/message", Request, Token);
            Response.EnsureSuccessStatusCode();
            var Result = await Response.Content.ReadFromJsonAsync<RequestResult>(Token);
            if (Result == null || string.IsNullOrWhiteSpace(Result.SpokenResponse ?? Result.Response))
                throw new InvalidDataException("No spoken response.");
            Log.LogInformation("Assister run={Run} session={Session} reply={Reply} route={Route} outcome={Outcome} ms={Duration}",
                Result.RunId, Request.VoiceTrace?.Session, Request.VoiceTrace?.Reply, Result.HandledBy, Result.Outcome, Result.DurationMilliseconds);
            if (History != null && Result is { Outcome: "succeeded", HandledBy: "language-model" })
                return await FormatHistoryAsync(History, Request, Result, Token);
            if (Measurement is { } Selected && Result is { Outcome: "succeeded", HandledBy: "direct-intent", EntityIds: [var Id] }
                && Id == Selected.Sensor)
            {
                var Reading = Regex.Match(Result.SpokenResponse ?? Result.Response,
                    @"\bis (-?\d+(?:\.\d+)?) degrees (Fahrenheit|Celsius)\.?$", RegexOptions.NonBacktracking);
                if (Reading.Success && decimal.TryParse(Reading.Groups[1].Value, CultureInfo.InvariantCulture, out var Value))
                    return Result with { SpokenResponse = FormattableString.Invariant(
                        $"{Selected.Subject} temperature is {Value:0.#} degrees {Reading.Groups[2].Value}.") };
            }
            return Result;
        }
        catch (Exception Error) when (!Token.IsCancellationRequested &&
            Error is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidDataException)
        {
            Log.LogWarning("Assister result unavailable ({Kind}) session={Session} reply={Reply}. No retry.",
                Error.GetType().Name, Request.VoiceTrace?.Session, Request.VoiceTrace?.Reply);
            return new("I couldn't confirm the result. Please check before repeating that request.",
                null, "office", Guid.Empty, "unavailable", [], null, 0);
        }
    }

    private async Task<RequestResult> FormatHistoryAsync(LiveHistoryQuery History, UserRequest Request,
        RequestResult Result, CancellationToken Token)
    {
        // Read only the matching completed run. No second inference or HA call.
        using var Limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Limit.CancelAfter(TimeSpan.FromSeconds(2));
        string? Spoken = null;
        try
        {
            var Run = await Http.GetFromJsonAsync<DiagnosticRun>($"api/diagnostics/runs/{Result.RunId}", Limit.Token);
            if (Run != null) Spoken = History.Format(Run, Request, Result);
        }
        catch (Exception Error) when (!Token.IsCancellationRequested && Error is HttpRequestException or IOException
            or JsonException or OperationCanceledException or FormatException or InvalidOperationException)
        {
            Log.LogWarning("History verification unavailable ({Kind})", Error.GetType().Name);
        }
        Log.LogInformation("Office history run={Run} statistic={Statistic} verified={Verified}",
            Result.RunId, History.Statistic, Spoken != null);
        return Result with { SpokenResponse = Spoken ?? "I couldn't verify that measurement for yesterday." };
    }

    public async Task<RequestResult> ProcessStreamingAsync(UserRequest Request,
        Func<string, CancellationToken, Task> OnText, CancellationToken Token)
    {
        var Result = await ProcessAsync(Request, Token);
        Token.ThrowIfCancellationRequested();
        await OnText(Result.SpokenResponse ?? VoiceFormatter.Format(Result.Response), Token);
        return Result;
    }
}
