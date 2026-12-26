using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Globalization;
using System.Text;
using System.Buffers;
using Assister.Contracts;
using Assister.Diagnostics;

namespace Assister.Voice;

// Only the dedicated device host opts into real actions. The controller on
// the same machine owns the database, model, tool policy and conversation IDs.
public interface ILiveAssistantCoordinator : IStreamingRequestCoordinator
{
    Task ReportListeningAsync(Guid Run, ListeningReport Report);
    Task ReportPlaybackAsync(Guid Conversation, Guid Run, string SatelliteId) => Task.CompletedTask;
    Task<RequestResult> ProcessLiveAsync(UserRequest Request, Func<string, CancellationToken, Task> OnEarlyText, CancellationToken Token)
        => ProcessAsync(Request, Token);
}

public sealed class LiveVoiceOptions(string Token, bool Stream = true)
{
    internal string Key => Token;
    internal bool Streaming => Stream;
}

public sealed class LiveAssistantCoordinator(HttpClient Http, ILogger<LiveAssistantCoordinator> Log, LiveHistorySettings? Settings = null,
    LiveVoiceOptions? Options = null)
    : ILiveAssistantCoordinator
{
    public static void Register(IServiceCollection Services, IConfiguration Configuration)
    {
        var Port = Configuration.GetValue<int>("AssisterPort");
        if (Port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(Port));
        if (Configuration["OutputToken"] is { Length: >= 32 } Key)
            Services.AddSingleton(new LiveVoiceOptions(Key, Configuration.GetValue("StreamReplies", true)));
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

    public async Task ReportPlaybackAsync(Guid Conversation, Guid Run, string SatelliteId)
    {
        if (Options is null) return;
        using var Limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var Message = new HttpRequestMessage(HttpMethod.Post, LiveVoiceEndpoints.PlaybackPath)
        {
            Content = JsonContent.Create(new LivePlaybackConfirmation(Conversation, Run, SatelliteId))
        };
        Message.Headers.Add(LiveVoiceEndpoints.TokenHeader, Options.Key);
        using var Response = await Http.SendAsync(Message, Limit.Token);
        Response.EnsureSuccessStatusCode();
    }

    public Task<RequestResult> ProcessAsync(UserRequest Request, CancellationToken Token) => ProcessCoreAsync(Request, null, Token);

    public Task<RequestResult> ProcessLiveAsync(UserRequest Request, Func<string, CancellationToken, Task> OnEarlyText, CancellationToken Token)
        => ProcessCoreAsync(Request, OnEarlyText, Token);

    private async Task<RequestResult> ProcessCoreAsync(UserRequest Request, Func<string, CancellationToken, Task>? OnEarlyText, CancellationToken Token)
    {
        var Streamed = false;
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
            var Live = Options != null && Request.VoiceTrace != null;
            // Older controllers ignore custom headers on the debug route. New rooms
            // require a dedicated authenticated route and must never fall back to it.
            var Native = Request.Area != null && !Request.Area.Equals("office", StringComparison.OrdinalIgnoreCase);
            if (Native && !Live) throw new InvalidDataException("Missing room identity.");
            using var Message = new HttpRequestMessage(HttpMethod.Post, Native ? LiveVoiceEndpoints.NativePath : "api/test/message")
                { Content = JsonContent.Create(Request) };
            if (Live) Message.Headers.Add(LiveVoiceEndpoints.TokenHeader, Options!.Key);
            // Sensor-specific replies must be verified and formatted before any text reaches TTS.
            var Progressive = Live && Options!.Streaming && OnEarlyText != null && Measurement == null && History == null;
            if (Progressive) Message.Headers.Accept.ParseAdd(LiveVoiceEndpoints.MediaType);
            using var Limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
            Limit.CancelAfter(TimeSpan.FromSeconds(45));
            using var Response = await Http.SendAsync(Message, HttpCompletionOption.ResponseHeadersRead, Limit.Token);
            if (Response.StatusCode != System.Net.HttpStatusCode.BadRequest) Response.EnsureSuccessStatusCode();
            RequestResult? Result;
            if (Progressive && Response.IsSuccessStatusCode && Response.Content.Headers.ContentType?.MediaType == LiveVoiceEndpoints.MediaType)
            {
                Result = await ReadReplyAsync(Response.Content, (Text, Cancellation) =>
                {
                    Streamed = true;
                    return OnEarlyText!(Text, Cancellation);
                }, Limit.Token);
            }
            else
            {
                // A legacy controller may return one JSON response even when streaming was requested.
                await Response.Content.LoadIntoBufferAsync(256 * 1024, Limit.Token);
                Result = await Response.Content.ReadFromJsonAsync<RequestResult>(Limit.Token);
            }
            if (Result is null || Result.EntityIds == null || string.IsNullOrWhiteSpace(Result.Outcome) ||
                string.IsNullOrWhiteSpace(Result.SpokenResponse ?? Result.Response) ||
                !Response.IsSuccessStatusCode && Result.Outcome != "invalid-request")
                throw new InvalidDataException("Invalid controller response.");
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
        catch (Exception Error) when (!Streamed && !Token.IsCancellationRequested &&
            Error is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidDataException)
        {
            Log.LogWarning("Assister result unavailable ({Kind}) session={Session} reply={Reply}. No retry.",
                Error.GetType().Name, Request.VoiceTrace?.Session, Request.VoiceTrace?.Reply);
            return new("I couldn't confirm the result. Please check before repeating that request.",
                null, "office", Guid.Empty, "unavailable", [], null, 0);
        }
    }

    private static async Task<RequestResult> ReadReplyAsync(HttpContent Content,
        Func<string, CancellationToken, Task> OnText, CancellationToken Token)
    {
        // ResponseHeadersRead bypasses HttpClient's response buffer limit. Bound the full
        // exchange, including unterminated frames. A receipt is valid only after clean EOF.
        const int MaxBytes = 512 * 1024;
        await using var Source = await Content.ReadAsStreamAsync(Token);
        var Buffer = ArrayPool<byte>.Shared.Rent(MaxBytes);
        try
        {
            var Text = new StringBuilder();
            RequestResult? Result = null;
            int Start = 0, End = 0;
            while (true)
            {
                if (End == MaxBytes) throw new InvalidDataException("Office response too large.");
                var Read = await Source.ReadAsync(Buffer.AsMemory(End, MaxBytes - End), Token);
                if (Read == 0) break;
                var Scan = End;
                End += Read;
                while (Array.IndexOf(Buffer, (byte)'\n', Scan, End - Scan) is var Newline && Newline >= 0)
                {
                    if (Result != null) throw new InvalidDataException("Unexpected data after final response.");
                    var Frame = JsonSerializer.Deserialize<LiveVoiceFrame>(Buffer.AsSpan(Start, Newline - Start), JsonSerializerOptions.Web);
                    Start = Scan = Newline + 1;
                    if (Frame is { Result: not null, Text: null }) Result = Frame.Result;
                    else if (Frame is { Text.Length: > 0, Result: null })
                    {
                        if (Text.Length + Frame.Text.Length > 16000) throw new InvalidDataException("Office reply too long.");
                        Text.Append(Frame.Text);
                        await OnText(Frame.Text, Token);
                    }
                    else throw new InvalidDataException("Invalid Office response frame.");
                }
            }
            if (Result == null || Start != End || Text.Length > 0 &&
                (Result.Outcome != "succeeded" || !Text.Equals(Result.Response.AsSpan())))
                throw new InvalidDataException("Incomplete or replaced Office reply.");
            return Result;
        }
        finally { ArrayPool<byte>.Shared.Return(Buffer, clearArray: true); }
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
        const string Missing = "I couldn't verify that measurement for yesterday.";
        return Spoken == null ? Result with { Outcome = "unavailable", Response = Missing, SpokenResponse = Missing }
            : Result with { SpokenResponse = Spoken };
    }

    public async Task<RequestResult> ProcessStreamingAsync(UserRequest Request,
        Func<string, CancellationToken, Task> OnText, CancellationToken Token)
    {
        var Early = false;
        var Result = await ProcessLiveAsync(Request, (Text, Cancellation) =>
        {
            Early = true;
            return OnText(Text, Cancellation);
        }, Token);
        Token.ThrowIfCancellationRequested();
        if (!Early) await OnText(Result.SpokenResponse ?? VoiceFormatter.Format(Result.Response), Token);
        return Result;
    }
}
