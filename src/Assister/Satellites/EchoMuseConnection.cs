using System.Text.Json;
using System.Threading.Channels;
using Assister.Contracts;
using Assister.Diagnostics;

namespace Assister.Satellites;

public interface IProviderEndpointing { bool OwnsEndpointing { get; } }

// One logical endpoint on a multiplexed controller link. Each activation has its own audio queue.
public sealed class EchoMuseConnection(string DeviceId, string Id, string Label, string? Room,
    Func<object, CancellationToken, Task> Send, VoiceAudioStore Audio, IConfiguration Configuration,
    SatelliteManager Manager) : ISatelliteConnection, IAcknowledgementListener
{
    private VoiceAudioStore Store => Audio;
    private bool StreamingPlaybackEnabled => Configuration.GetValue("EchoMuse:StreamingPlaybackEnabled", false);
    private SatelliteManager StateManager => Manager;
    private string Device => DeviceId;
    private Task WriteAsync(object Message, CancellationToken Token) => Send(Message, Token);
    private readonly object Gate = new();
    private Playback? Announcement;
    private Turn? Voice;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<bool>> VolumeRequests = new();
    public string SatelliteId => Id;
    public string Name => Label;
    public string? Area => Room;
    public string ControllerDeviceId => DeviceId;
    public bool FeedbackPlaybackSupported { get; set; }
    public bool AdaptiveEndpointingSupported { get; set; }
    public bool SupportsAcknowledgementListening { get; set; }
    private sealed record ListeningRequest(string Id, TaskCompletionSource<bool> Started, TaskCompletionSource Finished)
    {
        public bool Stopping { get; set; }
    }
    private ListeningRequest? Listening;
    public async Task ListenForAcknowledgementAsync(TimeSpan Duration, CancellationToken Token)
    {
        if (!SupportsAcknowledgementListening) throw new InvalidOperationException("Acknowledgement listening is unsupported.");
        var Request = new ListeningRequest(Guid.NewGuid().ToString("N"), new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (Gate)
        {
            if (Listening is not null || Voice is not null || Announcement is not null) throw new IOException("Satellite is busy.");
            Listening = Request;
        }
        try
        {
            await Send(new { type = "listen_for_acknowledgement", deviceId = DeviceId, requestId = Request.Id,
                durationMs = Math.Clamp((int)Math.Ceiling(Duration.TotalMilliseconds), 1, 30000) }, Token);
            if (!await Request.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token)) throw new IOException("Controller rejected acknowledgement listening.");
            Manager.Record(Id, "Acknowledgement microphone opened");
        }
        catch
        {
            await TryStopAsync(new { type = "stop_acknowledgement_listen", deviceId = DeviceId, requestId = Request.Id });
            lock (Gate) { if (ReferenceEquals(Listening, Request)) Listening = null; }
            throw;
        }
    }
    public async Task StopAcknowledgementListeningAsync(CancellationToken Token)
    {
        ListeningRequest? Request;
        lock (Gate) { Request = Listening; if (Request is not null) Request.Stopping = true; }
        if (Request is not null)
        {
            await Send(new { type = "stop_acknowledgement_listen", deviceId = DeviceId, requestId = Request.Id }, Token);
            await Request.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        }
    }
    public Turn? Start(string SessionId, string? WakeWord, CancellationToken Token, string? AcknowledgementRequestId = null,
        VoiceTriggerDetails? Details = null)
    {
        lock (Gate)
        {
            if (AcknowledgementRequestId is not null && (Listening?.Id != AcknowledgementRequestId || Listening.Stopping)) return null;
            // Pipeline cleanup may finish just before the provider releases its old turn.
            if (Voice is { } Previous && (Previous.IsCancelled || Previous.PipelineFinished) && !Manager.IsBusy(SatelliteId)) { Voice = null; }
            if (Voice is not null || Announcement is not null || Manager.IsBusy(SatelliteId)) { return null; }
            return Voice = new(this, SessionId, WakeWord, Token, AcknowledgementRequestId, Details);
        }
    }
    public async Task<Turn?> StartAsync(string SessionId, string? WakeWord, CancellationToken Token, string? AcknowledgementRequestId = null,
        VoiceTriggerDetails? Details = null)
    {
        Task? PreviousRelease;
        lock (Gate)
        {
            PreviousRelease = Voice is { } Previous && (Previous.CanHandOff || Previous.IsCancelled || Previous.PipelineFinished)
                ? Previous.Released.Task : null;
        }
        if (PreviousRelease is not null)
        {
            // The controller can send its next turn immediately after play_finished/turn_finished.
            // Let the acknowledged turn finish conversation persistence and release Manager's session.
            // No further controller messages are needed by that turn, so the socket reader can wait here.
            Manager.Record(SatelliteId, "Waiting for completed turn cleanup");
            try { await PreviousRelease.WaitAsync(TimeSpan.FromSeconds(5), Token); }
            catch (TimeoutException) { return null; }
        }
        return Start(SessionId, WakeWord, Token, AcknowledgementRequestId, Details);
    }
    public void Release(Turn Turn)
    {
        lock (Gate)
        {
            if (ReferenceEquals(Voice, Turn)) { Voice = null; }
            Turn.Released.TrySetResult();
        }
    }
    public bool Handle(JsonElement Message)
    {
        if (Text(Message, "deviceId") != DeviceId) { return false; }
        if (Text(Message, "type") is "acknowledgement_listen_result" or "acknowledgement_listen_finished")
        {
            lock (Gate)
            {
                if (Listening is not { } Request || Request.Id != Text(Message, "requestId")) return false;
                if (Text(Message, "type") == "acknowledgement_listen_result")
                    Request.Started.TrySetResult(Text(Message, "status") == "started");
                else { Listening = null; Request.Finished.TrySetResult(); Manager.Record(Id, "Acknowledgement microphone closed"); }
                return true;
            }
        }
        if (Text(Message, "type") == "volume_result" && Text(Message, "requestId") is { } VolumeId
            && VolumeRequests.TryGetValue(VolumeId, out var Pending))
        {
            Pending.TrySetResult(Text(Message, "status") == "sent");
            return true;
        }
        lock (Gate)
        {
            if ((Text(Message, "requestId") is null || Text(Message, "type") == "input_end_result")
                && Text(Message, "sessionId") is { } Session && Voice?.SessionId == Session) { return Voice.Handle(Message); }
            if (Text(Message, "requestId") is { } Request && Announcement?.Id == Request && !Announcement.StopRequested)
            {
                if (Announcement.SessionId is { } Expected && Text(Message, "sessionId") != Expected) { return false; }
                var Kind = Text(Message, "type");
                if (Kind == "play_started")
                { Manager.Update(Id, State => State with { CurrentPlaybackState = "Playing announcement" }); Manager.Record(Id, "Announcement playback started", TraceId: Announcement.Trace); return true; }
                if (Kind is "play_finished" or "play_failed")
                {
                    Manager.Update(Id, State => State with { CurrentPlaybackState = "Assister output idle" });
                    return Announcement.Done.TrySetResult(Kind == "play_finished" && Text(Message, "reason") != "cancelled");
                }
            }
        }
        return false;
    }
    public void Disconnect()
    {
        lock (Gate) { Listening?.Started.TrySetResult(false); Listening?.Finished.TrySetResult(); Listening = null;
            Voice?.Cancel(); Announcement?.Done.TrySetException(new IOException("Controller disconnected.")); }
    }
    public IAsyncEnumerable<AudioChunk> ReceiveAudioAsync(CancellationToken Token) => throw new InvalidOperationException("An activation is required.");
    public Task SendAudioAsync(IAsyncEnumerable<AudioChunk> Chunks, CancellationToken Token) => PlayAsync(Chunks, Token);
    private async Task PlayAsync(IAsyncEnumerable<AudioChunk> Chunks, CancellationToken Token, Turn? CueTurn = null)
    {
        var Wave = await VoiceAudioStore.Wave48kAsync(Chunks, Token);
        var AudioId = Audio.Add(Wave);
        var Operation = new Playback(Guid.NewGuid().ToString(), RunTracing.RunId == Guid.Empty ? null : RunTracing.RunId, CueTurn?.SessionId);
        var Published = false;
        try
        {
            Task Sending;
            lock (Gate)
            {
                // Stop may win while rendering the cue. Recheck the exact turn
                // before queuing the send, in the same order as turn_cancel.
                Token.ThrowIfCancellationRequested();
                if (CueTurn != null && (!ReferenceEquals(Voice, CueTurn) || CueTurn.ControllerEnded || CueTurn.IsCancelled))
                    throw new OperationCanceledException(Token);
                if (Announcement is not null || (CueTurn == null && Voice is not null)) throw new IOException("Satellite is busy.");
                Announcement = Operation;
                Published = true;
                Sending = CueTurn != null
                    ? Send(new { type = "tone", requestId = Operation.Id, sessionId = CueTurn.SessionId, deviceId = DeviceId, audioUrl = Url(AudioId) }, Token)
                    : Send(new { type = "play", requestId = Operation.Id, deviceId = DeviceId, audioUrl = Url(AudioId), kind = "announcement" }, Token);
            }
            await Sending;
            if (!await Operation.Done.Task.WaitAsync(TimeSpan.FromSeconds(110), Token)) { throw new IOException("Announcement playback failed."); }
        }
        catch
        {
            if (Published && !Operation.StopRequested) { await TryStopAsync(new { type = "stop", requestId = Operation.Id, deviceId = DeviceId }); }
            throw;
        }
        finally { lock (Gate) { if (ReferenceEquals(Announcement, Operation)) { Announcement = null; } } Audio.Remove(AudioId); }
    }
    public async Task SendEventAsync(SatelliteEvent Event, CancellationToken Token)
    {
        if (Event.Type == "set-volume")
        {
            if (!double.TryParse(Event.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
                out var Volume) || !double.IsFinite(Volume) || Volume is < 0 or > 1)
                throw new ArgumentException("Volume must be between zero and one.");
            var RequestId = Guid.NewGuid().ToString("N");
            var Pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            VolumeRequests[RequestId] = Pending;
            try
            {
                await Send(new { type = "set_volume", deviceId = DeviceId, requestId = RequestId, volume = Volume }, Token);
                if (!await Pending.Task.WaitAsync(TimeSpan.FromSeconds(5), Token))
                    throw new IOException("Controller rejected volume command.");
                Manager.Record(Id, "Volume command sent");
            }
            catch (TimeoutException) { throw new IOException("Volume command acknowledgement timed out."); }
            finally { VolumeRequests.TryRemove(RequestId, out _); }
            return;
        }
        if (Event.Type != "stop-playback") { return; }
        object? Command;
        Turn? CancelledTurn = null;
        Playback? CancelledPlayback = null;
        lock (Gate)
        {
            Command = null;
            if (Voice is { ControllerEnded: false } Active)
            {
                Active.MarkStopped();
                CancelledTurn = Active;
                Command = new { type = "turn_cancel", sessionId = Active.SessionId, deviceId = DeviceId };
                if (Announcement is { StopRequested: false } Tone)
                {
                    Tone.StopRequested = true;
                    CancelledPlayback = Tone;
                }
            }
            else if (Announcement is { StopRequested: false } Current)
            {
                Current.StopRequested = true;
                CancelledPlayback = Current;
                Command = new { type = "stop", requestId = Current.Id, deviceId = DeviceId };
            }
        }
        try { if (Command is not null) { await Send(Command, Token); } }
        finally
        {
            CancelledTurn?.Cancel();
            CancelledPlayback?.Done.TrySetCanceled();
            if (Command is not null)
                Manager.Update(Id, State => State with { CurrentPlaybackState = "Assister output idle" });
        }
    }
    private async Task TryStopAsync(object Command)
    {
        using var Timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await Send(Command, Timeout.Token); } catch (Exception Error) when (Error is IOException or OperationCanceledException or System.Net.WebSockets.WebSocketException) { }
    }
    private string Url(Guid AudioId)
    {
        var Base = Configuration["Assister:PublicUrl"];
        if (!Uri.TryCreate(Base, UriKind.Absolute, out var Address) || Address.Scheme is not ("http" or "https") || Address.UserInfo.Length > 0)
            throw new InvalidOperationException("Device-reachable Assister public URL is required.");
        return Base!.TrimEnd('/') + "/api/voice/audio/" + AudioId + ".wav";
    }
    public static string? Text(JsonElement Message, string Key) => Message.TryGetProperty(Key, out var Value) && Value.ValueKind == JsonValueKind.String ? Value.GetString() : null;
    private sealed record Playback(string Id, Guid? Trace, string? SessionId = null)
    {
        public bool StopRequested { get; set; }
        public TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public sealed class Turn : ISatelliteConnection, IVoiceActivationContext, IProviderEndpointing, IStreamingAudioPlayback, Assister.Voice.IAdaptiveEndpointingControl, Assister.Voice.ITonePlayback, IDisposable
    {
        private readonly EchoMuseConnection Owner;
        private readonly Channel<AudioChunk> Input = Channel.CreateBounded<AudioChunk>(64);
        private readonly TaskCompletionSource<string> End = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> Playback = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool AcknowledgementWriteStarted;
        internal bool CanHandOff => ControllerEnded && !IsCancelled
            && (AcknowledgementWriteStarted || Playback.Task.IsCompletedSuccessfully && Playback.Task.Result);
        private readonly CancellationTokenSource Lifetime;
        private long Bytes;
        private string Response = "";
        private Guid? RunId;
        private Guid? VoiceSessionId;
        private bool PlaybackStarted;
        private TaskCompletionSource<bool>? InputEndRequest;
        private string? InputEndRequestId;
        public Turn(EchoMuseConnection Owner, string SessionId, string? WakeWord, CancellationToken Token, string? AcknowledgementRequestId = null,
            VoiceTriggerDetails? Details = null)
        {
            this.Owner = Owner; this.SessionId = SessionId;
            Lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
            Lifetime.CancelAfter(TimeSpan.FromSeconds(120));
            this.AcknowledgementRequestId = AcknowledgementRequestId;
            Activation = new(SessionId, WakeWord, DateTimeOffset.UtcNow, AcknowledgementRequestId is not null, Details);
            _ = InputDeadlineAsync();
        }
        public string SessionId { get; }
        public string? AcknowledgementRequestId { get; }
        public Task CompleteAcknowledgementAsync(bool Acknowledged, CancellationToken Token)
        {
            // Silent turns have no playback receipt. The controller can return
            // turn_finished and start a retry before this write resumes.
            AcknowledgementWriteStarted = AcknowledgementRequestId is not null;
            return Owner.WriteAsync(new
            {
                type = "turn_acknowledgement", deviceId = Owner.Device, sessionId = SessionId,
                requestId = AcknowledgementRequestId, acknowledged = Acknowledged
            }, Token);
        }
        public string SatelliteId => Owner.SatelliteId;
        public string Name => Owner.Name;
        public string? Area => Owner.Area;
        public VoiceActivation Activation { get; }
        public bool OwnsEndpointing => true;
        public bool SupportsAdaptiveEndpointing => Owner.AdaptiveEndpointingSupported;
        public Task ConfigureEndpointingAsync(int MaximumQuietMs, CancellationToken Token)
            => Owner.WriteAsync(new { type = "turn_input_policy", sessionId = SessionId, deviceId = Owner.Device, maximumQuietMs = MaximumQuietMs }, Token);
        public async Task<bool> RequestInputEndAsync(long ObservedAudioBytes, CancellationToken Token)
        {
            var Pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var RequestId = Guid.NewGuid().ToString("N");
            InputEndRequest = Pending;
            InputEndRequestId = RequestId;
            try
            {
                await Owner.WriteAsync(new { type = "turn_input_end", sessionId = SessionId, deviceId = Owner.Device, requestId = RequestId, audioBytes = ObservedAudioBytes }, Token);
                return await Pending.Task.WaitAsync(TimeSpan.FromSeconds(2), Token);
            }
            catch (TimeoutException) { return false; }
            finally { InputEndRequest = null; InputEndRequestId = null; }
        }
        public CancellationToken Token => Lifetime.Token;
        public bool IsCancelled => Lifetime.IsCancellationRequested;
        public bool PipelineFinished { get; private set; }
        public bool NoReply { get; private set; }
        public string? InputEndReason { get; private set; }
        public bool ControllerEnded { get; private set; }
        public Task<string> InputEnded => End.Task;
        public bool Handle(JsonElement Message)
        {
            if (Lifetime.IsCancellationRequested || ControllerEnded) { return false; }
            switch (Text(Message, "type"))
            {
                case "input_end_result":
                    if (Text(Message, "requestId") != InputEndRequestId) return false;
                    InputEndRequest?.TrySetResult(Message.TryGetProperty("accepted", out var Accepted) && Accepted.ValueKind == JsonValueKind.True);
                    return true;
                case "audio":
                    if (End.Task.IsCompleted || Lifetime.IsCancellationRequested) { return false; }
                    var Data = Text(Message, "data");
                    if (Data is null || Data.Length > 87384) { Cancel(); return false; }
                    byte[] Pcm;
                    try { Pcm = Convert.FromBase64String(Data); } catch (FormatException) { Cancel(); return false; }
                    Bytes += Pcm.Length;
                    if (Pcm.Length is < 2 or > 65536 || Pcm.Length % 2 != 0 || Bytes > 640000 || !Input.Writer.TryWrite(new(Pcm, 16000, 2, 1)))
                    { Cancel(); return false; }
                    return true;
                case "audio_end":
                    var Reason = Text(Message, "reason") ?? "unknown";
                    if (!End.TrySetResult(Reason)) { return false; }
                    InputEndReason = Reason;
                    Owner.StateManager.Record(SatelliteId, "Audio input ended", Reason, VoiceSessionId, RunId);
                    if (Reason != "speech_end") { NoReply = true; Cancel(); }
                    else { Input.Writer.TryComplete(); }
                    return true;
                case "turn_cancel":
                    ControllerEnded = true;
                    Owner.StateManager.Update(SatelliteId, State => State with { CurrentPlaybackState = "Assister output idle" });
                    Owner.StateManager.Record(SatelliteId, "Controller cancelled turn", Text(Message, "reason"), VoiceSessionId, RunId);
                    Cancel();
                    return true;
                case "turn_finished": ControllerEnded = true; return true;
                case "play_started":
                    if (!PlaybackStarted)
                    {
                        PlaybackStarted = true;
                        if (VoiceSessionId is { } Session) Owner.StateManager.Stage(SatelliteId, Session, VoiceSessionState.PlayingResponse);
                        Owner.StateManager.Update(SatelliteId, State => State with { CurrentPlaybackState = "Playing voice response" });
                        Owner.StateManager.Record(SatelliteId, "Playback started", SessionId: VoiceSessionId, TraceId: RunId);
                    }
                    return true;
                case "play_finished":
                case "play_failed":
                    var Success = Text(Message, "type") == "play_finished";
                    if (!Success) { ControllerEnded = true; }
                    if (!Playback.TrySetResult(Success)) { return false; }
                    Owner.StateManager.Update(SatelliteId, State => State with { CurrentPlaybackState = "Assister output idle" });
                    Owner.StateManager.Record(SatelliteId, Success ? "Playback finished" : "Playback failed", SessionId: VoiceSessionId, TraceId: RunId);
                    return true;
                default: return false;
            }
        }
        public void Cancel()
        {
            try { Lifetime.Cancel(); } catch (ObjectDisposedException) { }
            Input.Writer.TryComplete();
        }
        public void MarkStopped() { ControllerEnded = true; }
        public IAsyncEnumerable<AudioChunk> ReceiveAudioAsync(CancellationToken Token) => Input.Reader.ReadAllAsync(Token);
        public bool SupportsTonePlayback => Owner.FeedbackPlaybackSupported && !ControllerEnded;
        // Opt-in for audited controllers with incremental WAV fetching and device-stream playback.
        public bool SupportsStreamingPlayback => Owner.StreamingPlaybackEnabled;
        public Task PlayToneAsync(IAsyncEnumerable<AudioChunk> Chunks, CancellationToken Token) => Owner.PlayAsync(Chunks, Token, this);
        public async Task SendAudioAsync(IAsyncEnumerable<AudioChunk> Chunks, CancellationToken Token)
        {
            if (await End.Task.WaitAsync(Token) != "speech_end") { throw new OperationCanceledException(Token); }
            var Streaming = SupportsStreamingPlayback;
            var AudioId = Streaming ? Owner.Store.AddStream(Chunks, Token)
                : Owner.Store.Add(await VoiceAudioStore.Wave48kAsync(Chunks, Token));
            var Transfer = Streaming ? Owner.Store.GetStream(AudioId)! : null;
            RunId = RunTracing.RunId;
            try
            {
                using var Delivery = RunTracing.Start("Playback", "Satellite playback", "Serve opaque WAV audio and wait for the matching controller playback acknowledgment.");
                Delivery.Metadata(new { audioReadyAt = DateTimeOffset.UtcNow, streaming = Streaming, transportSessionId = SessionId, controllerDeviceId = Owner.Device });
                var Url = Streaming ? Owner.Url(AudioId).Replace("/voice/audio/", "/voice/stream/", StringComparison.Ordinal) : Owner.Url(AudioId);
                await Owner.WriteAsync(new { type = "turn_response", sessionId = SessionId, deviceId = Owner.Device, audioUrl = Url, text = Response,
                    continueConversation = Response.Contains('?') }, Token);
                if (Streaming)
                {
                    if (await Task.WhenAny(Transfer!.Completion, Playback.Task).WaitAsync(Token) == Playback.Task && !await Playback.Task)
                        throw new IOException("Satellite playback failed before audio transfer completed.");
                    await Transfer.Completion.WaitAsync(Token);
                }
                if (!await Playback.Task.WaitAsync(Token)) { throw new IOException("Satellite playback failed."); }
                Delivery.Output(new { playbackAcknowledgement = "succeeded", acknowledgedAt = DateTimeOffset.UtcNow,
                    firstPcmHttpWriteAt = Transfer?.FirstPcmWrittenAt, httpTransferCompletedAt = Transfer?.TransferCompletedAt,
                    firstDevicePlaybackAt = (DateTimeOffset?)null });
                Delivery.Complete();
            }
            catch
            {
                if (!ControllerEnded)
                {
                    await Owner.TryStopAsync(new { type = "turn_cancel", sessionId = SessionId, deviceId = Owner.Device });
                    ControllerEnded = true;
                }
                throw;
            }
            finally { Owner.Store.Remove(AudioId); }
        }
        public Task SendEventAsync(SatelliteEvent Event, CancellationToken Token)
        {
            VoiceSessionId ??= Event.SessionId;
            RunId = RunTracing.RunId;
            if (Event.Type == "response") { Response = Event.Text ?? ""; }
            if (Event.Type == "finished") { PipelineFinished = true; }
            return Task.CompletedTask;
        }
        public Task SendErrorAsync(CancellationToken Token) => Owner.WriteAsync(new { type = "turn_error", sessionId = SessionId, deviceId = Owner.Device, message = "Assister could not complete this request." }, Token);
        public Task SendCancelAsync(CancellationToken Token) => Owner.WriteAsync(new { type = "turn_cancel", sessionId = SessionId, deviceId = Owner.Device }, Token);
        private async Task InputDeadlineAsync()
        {
            try { await End.Task.WaitAsync(TimeSpan.FromSeconds(20), Lifetime.Token); }
            catch (TimeoutException) { try { Cancel(); } catch (ObjectDisposedException) { } }
            catch (OperationCanceledException) { }
        }
        public void Dispose() { Lifetime.Cancel(); Lifetime.Dispose(); }
    }
}
