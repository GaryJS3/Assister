using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading.Channels;
using Assister.Contracts;
using Assister.Diagnostics;
using Assister.Satellites;

namespace Assister.Voice;

// Only the isolated host registers this contract. A production coordinator
// may have real effects and must never be implicitly substituted here.
public interface ILivePilotCoordinator : IStreamingRequestCoordinator { }
public interface ISimulatedLights
{
    Task<bool> TurnOnAsync(string Room);
}

public sealed class LiveVoiceSession
{
    private readonly ILiveVoiceEndpoint Output;
    private readonly ISpeechToTextProvider Asr;
    private readonly ISpeechToTextProvider? StopVerifier;
    private readonly ITextToSpeechProvider Tts;
    private readonly IServiceScopeFactory Scopes;
    private readonly string Device;
    private readonly string? AssistantArea;
    private readonly Func<uint> NextId;
    private readonly LiveSessionRules Rules;
    private readonly ILogger Log;
    private readonly bool DeadlineOnly;
    private readonly bool EarlyRestore;
    private readonly bool EarlyStop;
    private readonly Stopwatch Clock = Stopwatch.StartNew();
    private readonly Channel<Signal> Inbox = Channel.CreateBounded<Signal>(new BoundedChannelOptions(40)
        { SingleReader = true, AllowSynchronousContinuations = false });
    private abstract record Signal;
    private sealed record Frame(ushort Sequence, byte[] Pcm, uint Session) : Signal;
    private readonly Guid VoiceSessionId = Guid.NewGuid();
    private sealed record Words(uint Session, string Text, TranscriptionResult Recognition, long RecognitionMilliseconds) : Signal;
    private sealed record Routed(LiveReply Key, UserRequest Request, RequestResult Result) : Signal;
    private enum PreviewKind { Wait, Acknowledgment, PossibleHum, Stop }
    private sealed record PreviewCheck(LiveReply Key, LiveAnswer Answer, bool PossibleHum);
    private sealed record PreviewResult(PreviewCheck Check, PreviewKind Kind) : Signal;
    private PreviewCheck? PendingPreview;
    private PreviewKind Candidate;
    private sealed record Ended(LiveReply Key, PlaybackReceipt? Receipt, RequestResult? Result) : Signal;
    private sealed record Failure(uint Session) : Signal;
    private sealed record Attempt(LiveReply Key, LiveAnswer Answer, CancellationTokenSource Work,
        CancellationTokenSource Synthesis, CancellationTokenSource Playback);

    private readonly object GrantLock = new();
    private uint Grant;
    private uint PreviousGrant;
    private TimeSpan Cutoff;
    private ushort Expected;
    private readonly LiveSpeechDetector Detector;
    private int Turns;
    private bool Transcribing, Ducked;
    private Attempt? Speaking;
    private LiveAnswer? Recent;
    private LiveAnswer? Overlap;
    private LiveAnswer? TranscribingOverlap;
    private TimeSpan EchoUntil;
    private string[]? Saved;
    private Guid? Context;
    private Task PendingPlayback = Task.CompletedTask;
    private LiveFollowUp? LastReply;
    private bool AwaitingRequest = true;
    private Guid ListeningRun;
    private readonly List<ListeningEvent> ListeningEvents = [];
    private TimeSpan PlaybackTail;
    private bool Overlapping, TranscribingPlayback;
    private readonly PilotLightActions Lights = new();
    public uint CurrentGrant { get { lock (GrantLock) return Grant; } }
    public TimeSpan Remaining { get { lock (GrantLock) return Cutoff - Clock.Elapsed; } }

    public LiveVoiceSession(ILiveVoiceEndpoint Output, ISpeechToTextProvider Asr, ITextToSpeechProvider Tts,
        IServiceScopeFactory Scopes, string Device, uint Session, Func<uint> NextId, TimeSpan Limit,
        double Floor, ILogger Log, bool DeadlineOnly = false, ISpeechToTextProvider? StopVerifier = null,
        bool EarlyRestore = false, bool EarlyStop = false, string? AssistantArea = null)
    {
        this.Output = Output;
        this.Asr = Asr;
        this.StopVerifier = StopVerifier;
        this.Tts = Tts;
        this.Scopes = Scopes;
        this.Device = Device;
        this.AssistantArea = AssistantArea;
        if (AssistantArea == null) Context = Guid.NewGuid();
        this.NextId = NextId;
        this.Log = Log;
        this.DeadlineOnly = DeadlineOnly;
        this.EarlyRestore = EarlyRestore;
        this.EarlyStop = EarlyStop;
        Detector = new(Floor, Output.EchoReference);
        var Duration = Output.Capabilities.BoundLifetime(Limit);
        Rules = new(Session, Duration, AssistantArea == null ? null : TimeSpan.FromSeconds(18));
        Grant = Session;
        Cutoff = Rules.Until;
    }

    // The WebSocket reader never awaits synthesis, recognition or playback.
    // Copy only after checking the current grant. Overflow fails closed.
    public bool Accept(LiveFrame Input)
    {
        lock (GrantLock)
        {
            if (Input.Session != Grant) return Input.Session != 0 && Input.Session == PreviousGrant;
            if (Clock.Elapsed >= Cutoff) return true; // in flight
            if (Input.Audio is not { SampleRate: 16000, Channels: 1, SampleWidth: 2, Pcm.Length: 2560 }) return false;
            if (DeadlineOnly) return Input.Sequence == Expected++;
            var Copy = Input.Audio.Pcm.ToArray();
            if (Inbox.Writer.TryWrite(new Frame(Input.Sequence, Copy, Input.Session))) return true;
            Array.Clear(Copy);
            return false;
        }
    }

    public async Task RunAsync(CancellationToken Token)
    {
        using var Life = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var Running = Life.Token;
        var FirstFrame = true;
        TimeSpan? AnnouncedEnd = null;
        var FadeLead = TimeSpan.FromMilliseconds(250);
        try
        {
            while (Rules.Phase != ListeningPhase.Closed)
            {
                Running.ThrowIfCancellationRequested();
                var Previous = Rules.Phase;
                var Phase = Rules.Tick(Clock.Elapsed);
                if (Phase == ListeningPhase.Closed) break;
                if (Previous != Phase && Phase == ListeningPhase.Finishing)
                {
                    if (Speaking == null || !Output.HasStarted(Speaking.Key))
                    {
                        Rules.Close();
                        break;
                    }
                    lock (GrantLock) Cutoff = TimeSpan.Zero;
                    ClearInput();
                    await Output.CloseCaptureAsync(Rules.Session);
                }
                var Listening = Phase is ListeningPhase.Ordinary or ListeningPhase.Confirmation;
                if (!Inbox.Reader.TryRead(out var Item))
                {
                    using var Timer = CancellationTokenSource.CreateLinkedTokenSource(Running);
                    var Left = Rules.Until - Clock.Elapsed;
                    if (Listening && Left <= TimeSpan.Zero) continue;
                    // The device only accepts a new playback while the grant is
                    // open. Start the fade once, just before a quiet timeout.
                    if (!FirstFrame && AssistantArea != null && Phase == ListeningPhase.Ordinary &&
                        Speaking == null && AnnouncedEnd != Rules.Until && Output is ILiveFeedback Closing)
                    {
                        if (Left > FadeLead) Left -= FadeLead;
                        else
                        {
                            AnnouncedEnd = Rules.Until;
                            if (!Detector.Active && !Detector.LikelySpeech && !Transcribing)
                                await Closing.GoodbyeAsync(Rules.Session, NextId, Left, Running);
                            continue;
                        }
                    }
                    Timer.CancelAfter(Listening ? Left : TimeSpan.FromSeconds(45));
                    try { await Inbox.Reader.WaitToReadAsync(Timer.Token); }
                    catch (OperationCanceledException) when (!Running.IsCancellationRequested && Listening) { }
                    continue;
                }
                switch (Item)
                {
                    case Frame Audio:
                        if (Audio.Session == Rules.Session && Listening && Clock.Elapsed < Rules.Until)
                        {
                            await AppendAsync(Audio, Running);
                            // Wait for proof the device accepted the grant. The socket
                            // reader keeps queuing microphone frames during the cue.
                            if (FirstFrame && AssistantArea != null && Output is ILiveFeedback Feedback)
                                await Feedback.ListeningAsync(Rules.Session, NextId, Rules.Until - Clock.Elapsed, true, Running);
                            FirstFrame = false;
                        }
                        else Array.Clear(Audio.Pcm);
                        break;
                    case PreviewResult Preview when ReferenceEquals(PendingPreview, Preview.Check):
                        Candidate = Preview.Kind;
                        Log.LogInformation("Live preview reply={Reply} kind={Kind} quiet={Quiet} elapsedMs={Ms}",
                            Preview.Check.Key.Id, Candidate, Detector.QuietFrames, Clock.ElapsedMilliseconds);
                        await ApplyPreviewAsync(Running);
                        break;
                    case Words Result when Listening && Result.Session == Rules.Session:
                        Transcribing = false;
                        if (Clock.Elapsed < Rules.Until) await InterpretAsync(Result, Running);
                        TranscribingOverlap = null;
                        break;
                    case Routed Result when Speaking?.Key == Result.Key:
                        ListeningRun = Result.Result.RunId;
                        Context = Result.Result.ConversationId;
                        LastReply = LiveFollowUp.From(Result.Request.Message, Result.Result,
                            !Result.Request.NewConversation, LastReply?.DeviceTopic == true);
                        break;
                    case Ended Done when Speaking?.Key == Done.Key:
                        await FinishedAsync(Done, Running);
                        break;
                    case Failure Error when Error.Session == Rules.Session && Listening:
                        Rules.Close();
                        break;
                }
            }
        }
        finally
        {
            FlushListening();
            lock (GrantLock) Cutoff = TimeSpan.Zero;
            Life.Cancel();
            Lights.ForgetPermission();
            Inbox.Writer.TryComplete();
            ClearInput();
            while (Inbox.Reader.TryRead(out var Pending)) if (Pending is Frame Audio) Array.Clear(Audio.Pcm);
            if (!Token.IsCancellationRequested)
            {
                await Output.CloseCaptureAsync(Rules.Session);
                if (Speaking != null) await Output.CancelAsync(Speaking.Key, Token);
            }
            Log.LogInformation("Live session {Session} closed after {Ms} ms turns={Turns} frames={Frames} matchedEcho={Echo}", Rules.Session, Clock.ElapsedMilliseconds, Turns, Expected, Detector.MatchedFrames);
        }
    }

    private async Task AppendAsync(Frame Input, CancellationToken Token)
    {
        if (Input.Sequence != Expected++)
        {
            Array.Clear(Input.Pcm);
            throw new InvalidDataException("Missing live frame.");
        }
        var Active = Detector.Active;
        var Paused = Detector.Paused;
        var DuringOutput = Speaking != null || Clock.Elapsed < EchoUntil;
        var Chunks = Detector.Append(Input.Pcm, DuringOutput, Turns == 0 && Expected <= 4, Transcribing);
        if (!Active && Detector.Active)
        {
            // Keep the reply that was audible at onset even if recognition
            // arrives after playback and the echo tail have both ended.
            Overlap = Speaking?.Answer ?? (DuringOutput ? Recent : null);
            Overlapping = Speaking != null || Clock.Elapsed < PlaybackTail;
            Lights.Pause();
        }
        // Resumed speech or a completed utterance invalidates an in-flight preview.
        if (Detector.QuietFrames == 0) PendingPreview = null;
        else if (PendingPreview != null) await ApplyPreviewAsync(Token);
        if (Detector.LikelySpeech && Detector.QuietFrames == 0 && Speaking != null && !Ducked)
        {
            Ducked = true;
            await Output.DuckAsync(Speaking.Key, true, Token);
            Log.LogInformation("Live duck reply={Reply} started={Started} elapsedMs={Ms} matchedEcho={Matched}",
                Speaking.Key.Id, Output.HasStarted(Speaking.Key), Clock.ElapsedMilliseconds, Detector.MatchedFrames);
        }
        if ((EarlyRestore || EarlyStop) && Ducked && !Transcribing && Speaking != null && Rules.Phase == ListeningPhase.Ordinary &&
            Detector.Preview() is { } Preview)
        {
            Candidate = PreviewKind.Wait;
            var Check = PendingPreview = new PreviewCheck(Speaking.Key, Speaking.Answer, Detector.PossibleHum);
            _ = Task.Run(() => PreviewAsync(Check, Preview, Token));
        }
        if (Chunks != null)
        {
            Transcribing = true;
            TranscribingOverlap = Overlap;
            TranscribingPlayback = Overlapping;
            var Verify = Turns > 0 && Rules.Phase == ListeningPhase.Ordinary && StopVerifier != null;
            var PausedOverlap = Paused && TranscribingOverlap != null;
            _ = Task.Run(() => TranscribeAsync(Input.Session, Chunks, Verify, PausedOverlap, Token));
        }
        else if (Active && !Detector.Active) Lights.Release();
        if (!Detector.Active) Overlap = null;
    }

    private async Task ApplyPreviewAsync(CancellationToken Token)
    {
        if (PendingPreview == null || Speaking?.Key != PendingPreview.Key ||
            !Ducked || Rules.Phase != ListeningPhase.Ordinary || Clock.Elapsed >= Rules.Until) return;
        // Reuse only a literal standalone stop after nine uninterrupted quiet
        // frames. Any continuation discards it and preserves the entire phrase.
        if (Candidate == PreviewKind.Stop && Detector.QuietFrames >= 9)
        {
            Log.LogInformation("Live session={Session} intent=Stop elapsedMs={Ms} reused=True", Rules.Session, Clock.ElapsedMilliseconds);
            Rules.Close();
        }
        else if (Candidate == PreviewKind.Acknowledgment ||
                 Candidate == PreviewKind.PossibleHum && Detector.QuietFrames >= 6)
        {
            Detector.RearmDuck();
            await RestoreAsync(PendingPreview.Key, true, Token);
        }
    }

    private async Task PreviewAsync(PreviewCheck Check, byte[][] Chunks, CancellationToken Token)
    {
        try
        {
            using var Limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
            Limit.CancelAfter(TimeSpan.FromMilliseconds(500));
            var Result = await Asr.TranscribeAsync(Stream(Chunks), new("en"), Limit.Token);
            var Words = LiveSessionRules.Normalize(Result.Text);
            var Kind = EarlyStop && Words == "stop" ? PreviewKind.Stop :
                EarlyRestore && Check.Answer.IsAcknowledgment(Words) ? PreviewKind.Acknowledgment :
                EarlyRestore && Check.PossibleHum && LiveSessionRules.CanReleaseHum(Words) ? PreviewKind.PossibleHum :
                PreviewKind.Wait;
            await NotifyAsync(new PreviewResult(Check, Kind), Limit.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception Error) { Log.LogDebug("Live preview unavailable ({Kind})", Error.GetType().Name); }
        finally { foreach (var Part in Chunks) Array.Clear(Part); }
    }

    private static async IAsyncEnumerable<AudioChunk> Stream(byte[][] Chunks)
    {
        await Task.CompletedTask;
        foreach (var Part in Chunks) yield return new(Part, 16000, 2, 1);
    }

    private async Task TranscribeAsync(uint Session, byte[][] Chunks, bool Verify, bool Paused, CancellationToken Token)
    {
        try
        {
            var Timer = Stopwatch.StartNew();
            var Result = await Asr.TranscribeAsync(Stream(Chunks), new("en"), Token);
            Timer.Stop();
            var Text = Result.Text;
            if (Paused) Log.LogInformation("Live paused session={Session} topic={Topic} retry={Retry}", Session,
                LiveSessionRules.PilotTopic(Text) ?? "unknown", Verify && LiveSessionRules.MayRetryStop(Text, true));
            if (Verify && LiveSessionRules.MayRetryStop(Text, Paused) && Session == CurrentGrant && Remaining > TimeSpan.Zero)
            {
                using var Limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
                Limit.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(Remaining.TotalMilliseconds, 0, 2000)));
                try
                {
                    var Second = await StopVerifier!.TranscribeAsync(Stream(Chunks), new("en"), Limit.Token);
                    Text = LiveSessionRules.ResolveStop(Text, Second.Text, Paused);
                    Log.LogInformation("Live stop check session={Session} accepted={Accepted}", Session, Text != Result.Text);
                }
                catch (Exception Error) when (!Token.IsCancellationRequested)
                {
                    Log.LogWarning("Live stop check unavailable ({Kind})", Error.GetType().Name);
                }
            }
            await Inbox.Writer.WriteAsync(new Words(Session, Text, Result, Timer.ElapsedMilliseconds), Token);
        }
        catch (Exception) when (Token.IsCancellationRequested) { }
        catch (Exception Error)
        {
            Log.LogWarning("Live transcription failed session={Session} kind={Kind}", Session, Error.GetType().Name);
            await NotifyAsync(new Failure(Session), Token);
        }
        finally { foreach (var Part in Chunks) Array.Clear(Part); }
    }

    private async Task RestoreAsync(LiveReply Key, bool Early, CancellationToken Token)
    {
        PendingPreview = null;
        await Output.DuckAsync(Key, false, Token);
        Ducked = false;
        Log.LogInformation("Live restore reply={Reply} elapsedMs={Ms} early={Early}", Key.Id, Clock.ElapsedMilliseconds, Early);
    }

    private async Task NotifyAsync(Signal Item, CancellationToken Token)
    {
        try { await Inbox.Writer.WriteAsync(Item, Token); }
        catch (Exception Error) when (Error is OperationCanceledException or ChannelClosedException) { }
    }

    private async Task InterpretAsync(Words Words, CancellationToken Token)
    {
        var Text = Words.Text;
        var Now = Clock.Elapsed;
        if (Rules.Phase == ListeningPhase.Confirmation)
        {
            var Previous = Rules.Session;
            if (!Rules.Confirm(Previous, NewSession(), Text, Now,
                LastReply == null ? null : TimeSpan.FromSeconds(LastReply.Seconds))) return;
            Lights.ForgetPermission();
            await ChangeAsync(Previous, false);
            Log.LogInformation("Live confirmation accepted once, session={Session}", Rules.Session);
            await FollowUpAsync();
            return;
        }
        LiveIntent Intent;
        var Fresh = false;
        var WakeOnly = false;
        string? Decision = null;
        if (AssistantArea != null)
        {
            var WithoutWake = LiveSessionRules.WithoutWake(Text);
            var Addressed = WithoutWake != Text.Trim();
            WakeOnly = Addressed && WithoutWake.Length == 0;
            var FollowUp = Addressed || LastReply?.Kind == ReplyKind.Clarification ? null :
                LiveHistoryQuery.FollowUp(LastReply?.Question, Text);
            (Intent, Text) = LiveSessionRules.AssistantIntent(FollowUp ?? Text,
                FollowUp == null && (TranscribingPlayback || Speaking != null));
            if (WakeOnly) Intent = LiveIntent.Request;
            if (Intent is LiveIntent.Request or LiveIntent.Correct)
            {
                Fresh = Addressed && !AwaitingRequest;
                Decision = Fresh ? "repeated-wake" : AwaitingRequest ? "initial-request" :
                    FollowUp != null ? "history-comparison" : LastReply?.Relevant(Text);
                if (Decision is null)
                {
                    Decision = "unrelated";
                    Intent = LiveIntent.Ignore;
                }
            }
            else Decision = Intent == LiveIntent.Ignore ? "noise-acknowledgment-or-overlap" : "session-control";
        }
        else
            Intent = LiveSessionRules.PilotIntent(Text, TranscribingOverlap != null || Speaking != null || Now < EchoUntil);
        // An answer like "Yellow Light" can exactly repeat a spoken option.
        // Only exempt a choice after playback and the measured tail have ended.
        var Option = !TranscribingPlayback && Speaking == null && Decision is "clarification-choice" or "clarification-option";
        if (!WakeOnly && !Option && Intent is LiveIntent.Request or LiveIntent.Correct &&
            (TranscribingOverlap?.IsEcho(Text) == true || Speaking?.Answer.IsEcho(Text) == true ||
             Clock.Elapsed < EchoUntil && Recent?.IsEcho(Text) == true))
        {
            Intent = LiveIntent.Ignore;
            Decision = "playback-echo";
        }
        Log.LogInformation("Live session={Session} intent={Intent} decision={Decision} elapsedMs={Time}",
            Rules.Session, Intent, Decision ?? "pilot", Clock.ElapsedMilliseconds);
        if (Decision != null && (Intent is LiveIntent.Ignore or LiveIntent.Stop or LiveIntent.Cancel or LiveIntent.Silence || Fresh))
            RecordListening(Decision);
        if (Intent == LiveIntent.Stop || AssistantArea != null && Intent == LiveIntent.Cancel)
        {
            if (AssistantArea != null && Speaking == null && Output is ILiveFeedback Closing &&
                Rules.Until - Clock.Elapsed > TimeSpan.FromMilliseconds(250))
            {
                lock (GrantLock) Cutoff = TimeSpan.Zero;
                await Closing.GoodbyeAsync(Rules.Session, NextId, TimeSpan.Zero, Token);
            }
            Rules.Close();
            return;
        }
        if (Intent == LiveIntent.Ignore || Intent == LiveIntent.Resume && Saved is not { Length: > 0 })
        {
            if (!Detector.Active) Lights.Release();
            if (Detector.LikelySpeech) return;
            if (Speaking != null && Ducked) await RestoreAsync(Speaking.Key, false, Token);
            return;
        }
        if (Speaking is { } Old)
        {
            Old.Playback.Cancel();
            Old.Synthesis.Cancel();
            if (Intent != LiveIntent.Silence) Old.Work.Cancel();
            var Stopped = await Output.CancelAsync(Old.Key, Token);
            Recent = Old.Answer;
            PlaybackTail = Clock.Elapsed + TimeSpan.FromMilliseconds(320);
            EchoUntil = Clock.Elapsed + TimeSpan.FromSeconds(3);
            Rules.Complete(Stopped, Clock.Elapsed);
            if (Intent == LiveIntent.Request && Stopped.Cancelled)
                Saved = Old.Answer.Unfinished(Stopped);
            Speaking = null;
            Ducked = false;
        }
        if (Intent is LiveIntent.Cancel or LiveIntent.Correct) Saved = null;
        if (Intent == LiveIntent.Cancel) Lights.ForgetPermission();
        else if (!Detector.Active) Lights.Release();
        if (Intent is LiveIntent.Cancel or LiveIntent.Silence)
        {
            // A deliberately silenced reply has no normal completion callback.
            Rules.Silent(Clock.Elapsed);
            await FollowUpAsync();
            return;
        }
        if (Rules.Tick(Clock.Elapsed) != ListeningPhase.Ordinary) return;
        if (Fresh || WakeOnly)
        {
            FlushListening();
            Context = null;
            LastReply = null;
            Saved = null;
            AwaitingRequest = true;
            if (WakeOnly)
            {
                Rules.AwaitFreshRequest(Clock.Elapsed);
                if (Output is ILiveFeedback Feedback)
                {
                    lock (GrantLock) Cutoff = Rules.Until;
                    await Feedback.ListeningAsync(Rules.Session, NextId, Rules.Until - Clock.Elapsed, Fresh, Token);
                }
                else await FollowUpAsync();
                return;
            }
        }
        if (Intent == LiveIntent.Resume)
        {
            if (Saved is not { Length: > 0 }) return;
            var Remainder = Saved;
            Saved = null;
            await BeginAsync(null, Remainder, Exchange.Conversation, Token);
            return;
        }
        var Kind = ++Turns > 1 ? Exchange.Conversation : AssistantArea != null ? Exchange.Question :
            LiveSessionRules.PilotTopic(Text) is "lights" or "named-stop" ? Exchange.Command : Exchange.Question;
        AwaitingRequest = false;
        FlushListening();
        await BeginAsync(Text, null, Kind, Token, Words, Decision);
    }

    private async Task BeginAsync(string? Request, string[]? Replay, Exchange Kind, CancellationToken Token, Words? Source = null,
        string? Decision = null)
    {
        var Key = new LiveReply(Rules.Session, NextId());
        var Prompt = Rules.Phase == ListeningPhase.Prompt;
        Rules.Start(Key, Kind);
        if (Prompt) await Output.StartPromptAsync(Key, Token);
        else await Output.StartAsync(Key, Token);
        lock (GrantLock) Cutoff = Prompt ? TimeSpan.Zero : Rules.Deadline;
        var Answer = new LiveAnswer(Key, Output, Tts);
        var Attempt = new Attempt(Key, Answer, NewToken(), NewToken(), NewToken());
        Speaking = Attempt;
        var Input = Request == null ? null : AssistantArea == null
            ? new UserRequest(Request, Device, ConversationId: Context)
            : new UserRequest(Request, "echomuse-" + Device, AssistantArea, Context, NewConversation: Context == null)
            {
                VoiceTrace = Source == null ? null : new(VoiceSessionId, Key.Session, Key.Id, Source.Recognition.Text,
                    Source.Text, Request, Source.Recognition.Language, Source.RecognitionMilliseconds, Decision)
            };
        var PreviousPlayback = PendingPlayback;
        _ = Task.Run(() => ProcessAsync(Attempt, Input, Replay, PreviousPlayback, Token));

        CancellationTokenSource NewToken() => CancellationTokenSource.CreateLinkedTokenSource(Token);
    }

    private async Task ProcessAsync(Attempt Attempt, UserRequest? Request, string[]? Replay, Task PreviousPlayback, CancellationToken Life)
    {
        PlaybackReceipt? Receipt = null;
        RequestResult? Result = null;
        try
        {
            var Speech = Attempt.Synthesis.Token;
            var Producer = ProduceAsync();
            try
            {
                var Reader = Attempt.Answer.SpeakAsync(Speech, Attempt.Playback.Token);
                if (await Task.WhenAny(Reader, Producer) == Producer && !Producer.IsCompletedSuccessfully)
                    Attempt.Synthesis.Cancel();
                Receipt = await Reader;
            }
            finally
            {
                // A broken speaker must not wait on a stalled HTTP response before
                // releasing the device. Deliberate "stop talking" leaves work alive.
                if (Receipt == null && !Attempt.Playback.IsCancellationRequested) Attempt.Work.Cancel();
                Attempt.Synthesis.Cancel();
                await Producer;
            }

            async Task ProduceAsync()
            {
                if (Replay != null) { await Attempt.Answer.ReplayAsync(Replay, Speech); return; }
                await using var Scope = Scopes.CreateAsyncScope();
                if (AssistantArea != null)
                {
                    var Assistant = Scope.ServiceProvider.GetRequiredService<ILiveAssistantCoordinator>();
                    if (Request!.ConversationId != null) await PreviousPlayback.WaitAsync(Attempt.Work.Token);
                    Result = await Attempt.Answer.GenerateAsync(Assistant, Request, Attempt.Work.Token, Speech);
                    await NotifyAsync(new Routed(Attempt.Key, Request!, Result), Life);
                    return;
                }
                var Coordinator = Scope.ServiceProvider.GetRequiredService<ILivePilotCoordinator>();
                if (Coordinator is ISimulatedLights Simulator &&
                    Lights.TryPlan(Guid.NewGuid(), Request!.Message, Simulator.TurnOnAsync, Attempt.Work.Token) is { } Action)
                {
                    await Attempt.Answer.ReplayAsync([await Action], Speech);
                    return;
                }
                await Attempt.Answer.GenerateAsync(Coordinator, Request!, Attempt.Work.Token, Speech);
            }
        }
        catch (Exception Error)
        {
            if (!Life.IsCancellationRequested && !Attempt.Playback.IsCancellationRequested)
                Log.LogWarning("Live reply {Id} failed ({Kind})", Attempt.Key.Id, Error.GetType().Name);
        }
        finally
        {
            if (!Life.IsCancellationRequested)
                await NotifyAsync(new Ended(Attempt.Key, Receipt, Result), Life);
        }
    }

    private async Task FinishedAsync(Ended Done, CancellationToken Token)
    {
        if (Done.Receipt == null) { Rules.Close(); return; }
        Recent = Speaking!.Answer;
        PlaybackTail = Clock.Elapsed + TimeSpan.FromMilliseconds(320);
        EchoUntil = Clock.Elapsed + TimeSpan.FromSeconds(3);
        Speaking = null;
        Ducked = false;
        var Previous = Rules.Session;
        TimeSpan? Window = LastReply is null ? null : TimeSpan.FromSeconds(LastReply.Seconds);
        if (!Rules.Complete(Done.Receipt, Clock.Elapsed, NewSession(), Window)) { Rules.Close(); return; }
        // Rules accepted the terminal receipt for the active generation. Replay,
        // prompts, cues and cancelled work never carry an originating controller result.
        if (Done.Result is { ConversationId: { } Conversation, RunId: var Run } && Run != Guid.Empty &&
            Done.Receipt.PlayedSamples > 0)
            PendingPlayback = ReportPlaybackAsync(Conversation, Run);
        Log.LogInformation("Live reply={Reply} played={Samples} gaps={Gaps} phase={Phase}",
            Done.Key.Id, Done.Receipt.PlayedSamples, Done.Receipt.Gaps, Rules.Phase);
        switch (Rules.Phase)
        {
            case ListeningPhase.Prompt:
                await BeginAsync(null, [LiveSessionRules.Renewal], Exchange.Clarification, Token);
                break;
            case ListeningPhase.Confirmation:
                await ChangeAsync(Previous, true);
                break;
            case ListeningPhase.Ordinary:
                await FollowUpAsync(Token);
                break;
        }
    }

    private Task FollowUpAsync(CancellationToken? AfterPlayback = null)
    {
        lock (GrantLock) Cutoff = Rules.Until;
        var Duration = Rules.Until - Clock.Elapsed;
        if (Duration <= TimeSpan.Zero) { Rules.Close(); return Task.CompletedTask; }
        if (LastReply != null) RecordListening(LastReply.Kind.ToString());
        Log.LogInformation("Live session={Session} followUp={Kind} remainingMs={Milliseconds}",
            Rules.Session, AwaitingRequest ? "initial" : LastReply?.Kind.ToString() ?? "pilot", (int)Duration.TotalMilliseconds);
        return AfterPlayback is { } Token && AssistantArea != null && Output is ILiveFeedback Feedback
            ? Feedback.ListeningAsync(Rules.Session, NextId, Duration, true, Token, FollowUp: true)
            : Output.FollowUpAsync(Rules.Session, Duration);
    }

    private void RecordListening(string Reason)
    {
        if (ListeningRun != Guid.Empty && ListeningEvents.Count < 32)
            ListeningEvents.Add(new((int)Clock.ElapsedMilliseconds, Reason, Math.Max(0, (int)Remaining.TotalMilliseconds)));
    }

    private void FlushListening()
    {
        if (ListeningEvents.Count > 0)
            _ = ReportAsync(ListeningRun, new(VoiceSessionId, ListeningEvents.ToArray()));
        ListeningRun = Guid.Empty;
        ListeningEvents.Clear();
    }

    private async Task ReportPlaybackAsync(Guid Conversation, Guid Run)
    {
        try
        {
            await using var Scope = Scopes.CreateAsyncScope();
            await Scope.ServiceProvider.GetRequiredService<ILiveAssistantCoordinator>()
                .ReportPlaybackAsync(Conversation, Run, "echomuse-" + Device);
        }
        catch (Exception Error)
        {
            Log.LogWarning("Live playback receipt unavailable run={Run} kind={Kind}", Run, Error.GetType().Name);
        }
    }

    private async Task ReportAsync(Guid Run, ListeningReport Report)
    {
        try
        {
            await using var Scope = Scopes.CreateAsyncScope();
            await Scope.ServiceProvider.GetRequiredService<ILiveAssistantCoordinator>().ReportListeningAsync(Run, Report);
        }
        catch (Exception Error)
        {
            Log.LogWarning("Listening diagnostics unavailable run={Run} kind={Kind}", Run, Error.GetType().Name);
        }
    }

    private Task ChangeAsync(uint Previous, bool Confirmation)
    {
        ClearInput();
        Expected = 0;
        lock (GrantLock) { PreviousGrant = Grant; Grant = Rules.Session; Cutoff = Rules.Until; }
        return Output.ChangeCaptureAsync(Previous, Grant, Rules.Deadline - Clock.Elapsed, Confirmation);
    }

    private static uint NewSession() => (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);

    private void ClearInput()
    {
        Detector.Clear();
        PendingPreview = null;
        Overlap = TranscribingOverlap = null;
        Transcribing = Ducked = false;
    }
}
