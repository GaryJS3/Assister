using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Assister.Voice;
using Assister.Speech.Wyoming;

namespace Assister.Satellites;

// Diagnostic by default. Real requests require a separate explicit opt-in.
public static class NativeEchoProbe
{
    private const string Feature = "assister_wake_probe_v1";

    public static void MapNativeEchoProbe(this WebApplication App)
    {
        var Settings = App.Configuration.GetSection("NativeEcho");
        if (!Settings.GetValue<bool>("Enabled")) return;
        var Device = Settings["DeviceId"];
        var Secret = Settings["Token"];
        var Host = Settings["VerifierHost"];
        if (string.IsNullOrWhiteSpace(Device) || string.IsNullOrWhiteSpace(Secret) || Secret.Length < 32)
            throw new InvalidOperationException("NativeEcho needs a device ID and dedicated link token.");
        var Mode = Settings["Verifier"] ?? "Whisper";
        var Confirm = Settings.GetValue("ConfirmedActivation", false);
        var Fixture = Settings["DuplexFixture"];
        var Assistant = Settings.GetValue("Assistant", false);
        var Simulator = Settings.GetValue("ConversationPilot", false);
        var Pilot = Simulator || Assistant;
        var Seconds = Settings.GetValue("SessionSeconds", 300);
        var ClockOnly = Settings.GetValue("DeadlineOnly", false);
        var VerifyStop = Settings.GetValue("VerifyStop", false);
        var VoiceDivisor = Settings.GetValue("PilotVoiceDivisor", 10);
        if (Pilot && VoiceDivisor is < 2 or > 24)
            throw new InvalidOperationException("PilotVoiceDivisor must be between 2 and 24.");
        if (VerifyStop && (!Pilot || ClockOnly))
            throw new InvalidOperationException("VerifyStop requires the isolated conversation pilot with speech enabled.");
        if (ClockOnly && !Pilot) throw new InvalidOperationException("DeadlineOnly requires the isolated conversation pilot.");
        var Area = Assistant ? Settings["Area"]?.Trim() : null;
        if (Assistant && Settings["OutputToken"] == Secret)
            throw new InvalidOperationException("Use a separate output token for the controller connection.");
        if (Assistant && !string.Equals(Area, "office", StringComparison.OrdinalIgnoreCase) &&
            (!NativeRoomSettings.Accepted(Settings) || Settings["OutputToken"] is not { Length: >= 32 }))
            throw new InvalidOperationException("Verify private capture, mute/disconnect, interruption and playback in pilot mode before enabling this room.");
        if (Assistant && (Simulator || ClockOnly || string.IsNullOrEmpty(Area) || Area.Length > 128 || Device.Length > 119))
            throw new InvalidOperationException("Assistant mode needs an area, a valid device ID and no simulator or counter.");
        if (Pilot && (!Confirm || Fixture != null || Seconds is < 1 or > 300 ||
            App.Services.GetService<IServiceProviderIsService>()?.IsService(Assistant
                ? typeof(ILiveAssistantCoordinator) : typeof(ILivePilotCoordinator)) != true))
            throw new InvalidOperationException("Live speech requires its selected coordinator, confirmed activation and a 1–300 second session.");
        byte[]? Reply = null;
        if (Fixture != null)
        {
            if (!Confirm || !Path.IsPathFullyQualified(Fixture) || new FileInfo(Fixture).Length is < 2 or > 128000)
                throw new InvalidOperationException("Duplex requires confirmed activation and an absolute path to at most 4s of mono PCM16 at 16 kHz.");
            Reply = File.ReadAllBytes(Fixture);
            if (Reply.Length % 2 != 0) throw new InvalidDataException("Incomplete PCM sample.");
        }
        var History = Settings["WakeHistory"];
        if (Confirm && (!Path.IsPathFullyQualified(History ?? "") || string.IsNullOrWhiteSpace(Host)))
            throw new InvalidOperationException("Confirmed activation requires an absolute WakeHistory path and VerifierHost.");
        if (Confirm && Reply == null && !Pilot)
        {
            using var Check = File.Open(History!, FileMode.Append, FileAccess.Write, FileShare.Read);
        }
        var DeviceThreshold = Settings.GetValue("DeviceThreshold", 0.975f);
        if (DeviceThreshold is not (> 0 and <= 1))
            throw new InvalidOperationException("NativeEcho:DeviceThreshold must be greater than zero and at most one.");
        OnnxWakeVerifier? Onnx = null;
        WyomingSpeechToTextProvider? Whisper = null;
        var Hybrid = Mode.Equals("Hybrid", StringComparison.OrdinalIgnoreCase);
        var Accept = Hybrid ? Settings.GetValue("HybridAcceptScore", WakeVerification.DefaultHybridAccept) : WakeVerification.DefaultHybridAccept;
        if (Hybrid) WakeVerification.ValidateHybridAccept(Accept);
        var Independent = Hybrid || Mode.Equals("Independent", StringComparison.OrdinalIgnoreCase);
        if (Hybrid || Mode.Equals("Whisper", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(Host)) throw new InvalidOperationException("NativeEcho:VerifierHost is required.");
            Whisper = new(new(Host, Settings.GetValue("VerifierPort", 10300), 2));
        }
        if (Independent || Mode.Equals("Onnx", StringComparison.OrdinalIgnoreCase))
        {
            Onnx = new(Settings["ModelDirectory"] ?? throw new InvalidOperationException("NativeEcho:ModelDirectory is required."),
                Settings.GetValue("OnnxThreads", 1),
                Independent ? Settings["IndependentModel"] ?? OnnxWakeVerifier.BundledModel : null);
            App.Lifetime.ApplicationStopped.Register(Onnx.Dispose);
        }
        else if (Whisper is null) throw new InvalidOperationException("Select Hybrid, Independent, Onnx or Whisper.");
        var Key = Encoding.UTF8.GetBytes(Secret);
        var Ownership = new SemaphoreSlim(1, 1);
        CancellationTokenSource? Owner = null;
        ConfirmedWakeLink? Link = null;
        var Sync = new object();
        App.MapGet("/control", (HttpContext Context) => Connect(Context, true));
        App.MapGet("/data", (HttpContext Context) => Connect(Context, false));

        async Task Connect(HttpContext Context, bool Control)
        {
            var Headers = Context.Request.Headers;
            if (!Context.Request.IsHttps || Headers.ContainsKey("Origin") || !Context.WebSockets.IsWebSocketRequest ||
                !CryptographicOperations.FixedTimeEquals(Key, Encoding.UTF8.GetBytes(Headers["X-EM-Token"].ToString())))
            {
                Context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            using var Lifetime = CancellationTokenSource.CreateLinkedTokenSource(Context.RequestAborted, App.Lifetime.ApplicationStopping);
            var Token = Lifetime.Token;
            using var Socket = await Context.WebSockets.AcceptWebSocketAsync();
            var Writer = new SemaphoreSlim(1, 1);
            using var Abort = Token.Register(Socket.Abort);
            var Acquired = false;
            try
            {
                Lifetime.CancelAfter(TimeSpan.FromSeconds(5));
                using var Hello = await Read(Socket, Token);
                var Registration = Hello.RootElement;
                if (Field(Registration, "device_id") != Device ||
                    Field(Registration, "type") != (Control ? "register" : "identify")) return;
                if (!Control)
                {
                    CancellationTokenRegistration Linked;
                    ConfirmedWakeLink? Data;
                    lock (Sync)
                    {
                        if (Owner is null) return;
                        Linked = Owner.Token.Register(Lifetime.Cancel);
                        Data = Link;
                    }
                    using (Linked)
                    {
                        App.Logger.LogInformation("Native probe data socket identified");
                        Lifetime.CancelAfter(Timeout.Infinite);
                        if (Data == null) await Socket.ReceiveAsync(new Memory<byte>(new byte[1]), Token);
                        else if (Registration.TryGetProperty("epoch", out var Epoch))
                            await Data.ReceiveAsync(Socket, Epoch.GetString(), Token);
                    }
                    return;
                }
                var Caps = Registration.GetProperty("capabilities").EnumerateArray().Select(Item => Item.GetString()).ToHashSet();
                if ((Reply != null || Pilot) && !Caps.IsSupersetOf([ConfirmedWakeLink.Feature, "output_chain"])) return;
                if (Pilot && !Caps.Contains(OfficePlayback.Feature)) return;
                if (!Caps.IsSupersetOf(["mic", "oww_local_only", Feature]) || !Ownership.Wait(0)) return;
                Acquired = true;
                var Tagged = Pilot || Reply != null && Caps.Contains(OfficePlayback.Feature);
                var Active = Confirm && Caps.Contains(ConfirmedWakeLink.Feature)
                    ? new ConfirmedWakeLink(Device, History!, new(new(Host!, Settings.GetValue("FeedbackPort", 10301), 3)),
                        Send, App.Logger, Lifetime, Reply, Tagged, Pilot ? App.Services.GetRequiredService<IServiceScopeFactory>() : null,
                        Seconds, Pilot ? new(new(Settings["PiperHost"] ?? Host!, Settings.GetValue("PiperPort", 10200), 5)) : null,
                        ClockOnly, VerifyStop ? new(new(Host!, Settings.GetValue("StopVerifierPort", 10300), 2)) : null,
                        VoiceDivisor, Settings.GetValue("EarlyRestore", false), Settings.GetValue("EarlyStop", false), Area,
                        Caps.Contains("leds"), Assistant ? new ToneCatalog(App.Environment, App.Configuration) : null,
                        Assistant && Caps.Contains(OfficeOutput.Feature) ? Settings["OutputToken"] : null, Settings.GetValue("AssisterPort", 8081),
                        Caps.Contains(OfficeOutput.ListenFeature) && Caps.Contains("leds"))
                    : null;
                lock (Sync) { Owner = Lifetime; Link = Active; }
                App.Logger.LogInformation("Native probe control registered");
                Lifetime.CancelAfter(Timeout.Infinite);
                var Features = new List<string> { "listen_session", Feature };
                if (Active != null) Features.Add(ConfirmedWakeLink.Feature);
                if (Reply != null || Pilot) Features.Add("output_chain");
                if (Tagged) Features.Add(OfficePlayback.Feature);
                await Send(new { type = "ack", device_id = Device, features = Features, epoch = Active?.Epoch });
                await Send(new { type = "config", owwOnDevice = "on", owwModel = "hey_jarvis_v0.1",
                    owwThreshold = DeviceThreshold, owwMinFrames = 1, wakeSound = false });

                bool Local = false, Unmuted = false, Started = false;
                long LastId = -1;
                while (!Token.IsCancellationRequested)
                {
                    using var Message = await Read(Socket, Token);
                    var Body = Message.RootElement;
                    switch (Field(Body, "type"))
                    {
                        case "reply_status" when Tagged:
                            Active?.Report(Body);
                            break;
                        case "playback_stats" when Reply != null:
                            Active?.PlaybackStats(Body.GetProperty("periods").GetUInt64(), Body.GetProperty("underruns").GetUInt64());
                            break;
                        case "mute_state":
                            Unmuted = Body.GetProperty("muted").GetBoolean() == false;
                            if (!Unmuted) Active?.Revoke();
                            App.Logger.LogInformation("Native probe unmuted {Unmuted}", Unmuted);
                            break;
                        case "listen_state":
                            Local = Field(Body, "state") == "local";
                            if (!Local) Active?.Revoke();
                            App.Logger.LogInformation("Native probe local listening {Local}", Local);
                            break;
                        case "listen_end":
                            if (Pilot && Field(Body, "reason") == "max_open") break;
                            Active?.Revoke(Body.GetProperty("session").GetUInt32());
                            break;
                        case "wake_probe_stats":
                            if (Started && Local && Unmuted) LogWindow(App.Logger, Body);
                            break;
                        case "wake_candidate":
                            var Id = Body.GetProperty("id").GetInt64();
                            var Score = Body.GetProperty("score").GetSingle();
                            if (!Started || !Local || !Unmuted || Id <= LastId || !float.IsFinite(Score) || Score < DeviceThreshold || Score > 1)
                                return;
                            LastId = Id;
                            var Pcm = Body.GetProperty("pcm").GetBytesFromBase64();
                            try
                            {
                                if (Pcm.Length != OnnxWakeVerifier.SampleBytes) return;
                                var Start = System.Diagnostics.Stopwatch.GetTimestamp();
                                float? Peak = Onnx?.Score(Pcm, Token);
                                string Outcome;
                                var UsedWhisper = Onnx is null;
                                if (Hybrid)
                                    (Outcome, UsedWhisper) = await WakeVerification.VerifyHybridAsync(Peak!.Value, Whisper!, Pcm, Token, Accept);
                                else if (Peak.HasValue)
                                    Outcome = Onnx!.Classify(Peak.Value);
                                else
                                    Outcome = await WakeVerification.VerifyWhisperAsync(Whisper!, Pcm, Token);
                                var Elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(Start).TotalMilliseconds;
                                App.Logger.LogInformation("Native wake probe {Id} device {Score} verifier {Mode} score {Peak} whisper {UsedWhisper} {Outcome} in {Elapsed} ms",
                                    Id, Score, Mode, Peak, UsedWhisper, Outcome, Elapsed);
                                var Session = Outcome == "match" ? Active?.Grant(Id, Score, Peak, UsedWhisper, Elapsed, Pcm) : null;
                                await Send(new { type = "wake_probe_result", id = Id, outcome = Outcome, session = Session,
                                    limit_ms = Pilot ? Seconds * 1000 : Tagged ? 8000 : 0 });
                            }
                            finally { CryptographicOperations.ZeroMemory(Pcm); }
                            break;
                    }
                    Active?.SetAlertReady(Local && Unmuted);
                    if (Local && Unmuted && !Started)
                    {
                        await Send(new { type = "mic_start", lock_mic = false });
                        App.Logger.LogInformation("Native probe requested local wake loop");
                        Started = true;
                    }
                }
                async Task Send(object Value)
                {
                    using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
                    Deadline.CancelAfter(TimeSpan.FromSeconds(2));
                    await Writer.WaitAsync(Deadline.Token);
                    try
                    {
                        await Socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(Value).AsMemory(),
                            WebSocketMessageType.Text, true, Deadline.Token);
                    }
                    finally { Writer.Release(); }
                }
            }
            catch (Exception Error) when (Error is WebSocketException or OperationCanceledException or JsonException
                or InvalidOperationException or KeyNotFoundException or FormatException or IOException or InvalidDataException)
            {
                App.Logger.LogDebug("Native probe closed ({Kind})", Error.GetType().Name);
            }
            finally
            {
                if (Acquired)
                {
                    lock (Sync) { Owner = null; Link = null; }
                    Lifetime.Cancel();
                    Ownership.Release();
                }
            }
        }
    }

    private static string? Field(JsonElement Item, string Name) => Item.GetProperty(Name).GetString();

    private static void LogWindow(ILogger Logger, JsonElement Body)
    {
        var Peak = Body.GetProperty("peak").GetDouble();
        var Threshold = Body.GetProperty("threshold").GetDouble();
        if (!double.IsFinite(Peak) || !double.IsFinite(Threshold) || Peak is < 0 or > 1 || Threshold is < 0 or > 1)
            throw new InvalidDataException();
        ulong Count(string Key) => Body.GetProperty(Key).GetUInt64();
        // Never log the raw message. Only aggregate diagnostics cross this boundary.
        Logger.LogInformation(
            "Wake window {Time:HH:mm:ss} UTC frames={Frames} warmup={Warmup} peak={Peak:F5} threshold={Threshold:F3} crossings={Crossings} drops={Drops} errors={Errors} sent={Sent} missing={Missing} blocked={Blocked} failed={Failed}",
            DateTimeOffset.UtcNow, Count("frames"), Count("notReady"), Peak, Threshold, Count("crossings"),
            Count("drops"), Count("errors"), Count("sent"), Count("missing"), Count("blocked"), Count("failed"));
    }

    private static async Task<JsonDocument> Read(WebSocket Socket, CancellationToken Token)
    {
        using var Buffer = new MemoryStream();
        var Block = new byte[8192];
        while (true)
        {
            var Result = await Socket.ReceiveAsync(Block.AsMemory(), Token);
            if (Result.MessageType != WebSocketMessageType.Text || Buffer.Length + Result.Count > 73728)
                throw new InvalidDataException();
            Buffer.Write(Block, 0, Result.Count);
            if (Result.EndOfMessage) return JsonDocument.Parse(Buffer.GetBuffer().AsMemory(0, (int)Buffer.Length));
        }
    }
}
