using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using Assister.Contracts;
using Assister.Speech.Wyoming;
using Assister.Voice;

namespace Assister.Satellites;

// One authenticated control connection owns at most one data connection and grant.
internal sealed partial class ConfirmedWakeLink(
    string Device, string History, WyomingSpeechToTextProvider Asr,
    Func<object, Task> Send, ILogger Log, CancellationTokenSource Owner, byte[]? Fixture = null, bool Tagged = false,
    IServiceScopeFactory? Pilot = null, int Seconds = 300, WyomingTextToSpeechProvider? Piper = null, bool ClockOnly = false,
    WyomingSpeechToTextProvider? StopVerifier = null, int VoiceDivisor = 10, bool EarlyRestore = false, bool EarlyStop = false,
    string? AssistantArea = null, bool Ring = false, ToneCatalog? Tones = null, string? OutputToken = null, int ControllerPort = 8081, bool ListenAfterAlert = false)
{
    public const string Feature = "assister_confirm_v1";
    public string Epoch { get; } = Guid.NewGuid().ToString("N");
    private const int FrameBytes = 2560;
    private readonly object Sync = new();
    private WebSocket? Attached;
    private Capture? Current;
    private uint Retired;
    private uint NextReply = 16;
    private OfficePlayback? Player;
    private LiveVoiceSession? Live;

    public void Report(JsonElement Message)
    {
        lock (Sync) Player?.Report(Message);
    }

    private static double Rms(ReadOnlySpan<byte> Pcm)
    {
        double Energy = 0;
        for (int I = 0; I < Pcm.Length; I += 2)
        {
            double Sample = BinaryPrimitives.ReadInt16LittleEndian(Pcm[I..]);
            Energy += Sample * Sample;
        }
        return Math.Sqrt(Energy / (Pcm.Length / 2));
    }

    private sealed class Capture(ReadOnlySpan<byte> Candidate, bool Duplex)
    {
        // Estimate background from the quietest early portion of the verification
        // window. Retain only the scalar threshold, never the verifier PCM.
        private static double Threshold(ReadOnlySpan<byte> Window)
        {
            Span<double> Levels = stackalloc double[10];
            for (int I = 0; I < Levels.Length; I++)
                Levels[I] = Rms(Window.Slice(I * FrameBytes, FrameBytes));
            Levels.Sort();
            return Math.Clamp(Levels[2] * 2.5, 180, 1800);
        }

        public readonly double Floor = Threshold(Candidate);
        private double Peak;
        public readonly uint Session = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        public readonly byte[] Audio = new byte[(Duplex ? 120 : 80) * FrameBytes];
        public readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        public int PlaybackEnd = -1;
        public int PlaybackStart = -1;
        public long LastArrival, MaxGap;
        public readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly CancellationTokenSource Cancel = new();
        public int Frames, LastSpeech, Voiced;

        public void Append(ReadOnlySpan<byte> Frame)
        {
            if (Finished.Task.IsCompleted || Cancel.IsCancellationRequested) return;
            if (Duplex && (Clock.ElapsedMilliseconds >= 7400 || Frames >= 120))
                throw new InvalidDataException("Expired private capture.");
            if (BinaryPrimitives.ReadUInt16BigEndian(Frame[5..]) != Frames)
                throw new InvalidDataException("Private audio sequence gap.");
            var Pcm = Frame[7..];
            Pcm.CopyTo(Audio.AsSpan(Frames++ * FrameBytes));
            if (Duplex)
            {
                var Now = Clock.ElapsedMilliseconds;
                if (Frames > 1) MaxGap = Math.Max(MaxGap, Now - LastArrival);
                LastArrival = Now;
                return;
            }
            // Skip the four lead frames for endpoint detection but retain them for ASR.
            var Level = Rms(Pcm);
            if (Frames > 4) Peak = Math.Max(Peak, Level);
            if (Frames > 4 && Level > Math.Max(Floor, Peak * 0.12))
            {
                LastSpeech = Frames;
                Voiced++;
            }
            if (Frames == 80 || (Voiced >= 2 ? Frames >= 16 && Frames - LastSpeech >= 11 : Frames >= 54))
                Finished.TrySetResult();
        }
    }

    public async Task ReceiveAsync(WebSocket Socket, string? Nonce, CancellationToken Token)
    {
        lock (Sync)
        {
            if (Attached != null || Nonce != Epoch) return;
            Attached = Socket;
        }
        Log.LogInformation("Confirmed wake data link ready");
        if (OutputToken is { Length: >= 32 }) _ = ConnectOutputAsync(OutputToken, Token);
        var Frame = new byte[7 + FrameBytes];
        try
        {
            while (true)
            {
                int Size = 0;
                ValueWebSocketReceiveResult Part;
                do
                {
                    Part = await Socket.ReceiveAsync(Frame.AsMemory(Size), Token);
                    if (Part.MessageType != WebSocketMessageType.Binary) return;
                    Size += Part.Count;
                    if (Size == Frame.Length && !Part.EndOfMessage) return;
                } while (!Part.EndOfMessage);
                if (Size != Frame.Length || Frame[0] != 7) return;
                var Session = BinaryPrimitives.ReadUInt32BigEndian(Frame.AsSpan(1));
                lock (Sync)
                {
                    if (Session != 0 && Session == Retired) continue;
                    if (Acknowledgement is { } Window && Window.Session == Session)
                    {
                        Window.Append(Frame);
                        continue;
                    }
                    if (Live != null)
                    {
                        if (!Live.Accept(new(Session, BinaryPrimitives.ReadUInt16BigEndian(Frame.AsSpan(5)), new(Frame.AsMemory(7), 16000, 2, 1)))) return;
                        continue;
                    }
                    if (Current == null || Session != Current.Session) return;
                    Current.Append(Frame);
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(Frame);
            lock (Sync)
            {
                Attached = null;
                Current?.Cancel.Cancel();
            }
            // Re-negotiate both planes with a new epoch after data loss.
            if (!Token.IsCancellationRequested) AbortLink();
        }
    }

    public void Revoke(uint? Session = null)
    {
        lock (Sync)
        {
            if (Session == null || Current?.Session == Session || Live?.CurrentGrant == Session) Current?.Cancel.Cancel();
            if (Session == null || Acknowledgement?.Session == Session) Acknowledgement?.Cancel.Cancel();
        }
    }

    private void AbortLink()
    {
        try { Owner.Cancel(); }
        catch (ObjectDisposedException) { } // Control already disconnected.
    }

    public uint? Grant(long Id, float Score, float? Independent, bool Fallback, double Elapsed, ReadOnlySpan<byte> Candidate)
    {
        lock (Sync)
        {
            if (Attached == null || Current != null || Player != null || Acknowledgement != null || Elapsed >= 1500 || Owner.IsCancellationRequested) return null;
            Current = new Capture(Candidate, Fixture != null);
            if (Pilot != null)
            {
                ReportAvailability();
                var Duration = TimeSpan.FromSeconds(Seconds);
                var Turn = Current;
                Player = new(Attached, Send, () => Live?.Remaining ?? Duration - Turn.Clock.Elapsed, AbortLink, VoiceDivisor, Log,
                    Ring ? new OfficeRing(Send, Log) : null, Tones);
                Log.LogInformation("Live session {Session} granted for {Seconds}s divisor={Divisor} verifyStop={Check}",
                    Turn.Session, Seconds, VoiceDivisor, StopVerifier != null);
                Live = new(Player, Asr, Piper!, Pilot, Device, Turn.Session, () => ++NextReply, Duration, Turn.Floor, Log,
                    ClockOnly, StopVerifier, EarlyRestore, EarlyStop, AssistantArea);
                _ = RunLiveAsync(Turn, Live);
            }
            else if (Fixture != null) _ = TrialAsync(Current, Attached, Fixture);
            else _ = FinishAsync(Current, Id, Score, Independent, Fallback, Elapsed);
            return Current.Session;
        }
    }

    private async Task RunLiveAsync(Capture Turn, LiveVoiceSession Session)
    {
        using var Life = CancellationTokenSource.CreateLinkedTokenSource(Owner.Token, Turn.Cancel.Token);
        try { await Session.RunAsync(Life.Token); }
        catch (Exception Error)
        {
            Log.LogWarning("Live session closed ({Kind})", Error.GetType().Name);
            AbortLink();
        }
        finally
        {
            lock (Sync)
            {
                Retired = Session.CurrentGrant;
                Player?.StopRing();
                Current = null;
                Player = null;
                Live = null;
                ReportAvailability();
            }
            Turn.Cancel.Dispose();
        }
    }

    public void PlaybackStats(ulong Periods, ulong Underruns)
    {
        lock (Sync)
        {
            if (Current is not { PlaybackStart: >= 0, PlaybackEnd: -1 } Turn) return;
            Turn.PlaybackEnd = Turn.Frames;
            Log.LogInformation("Duplex playback drain after {Ms} ms periods={Periods} underruns={Underruns}",
                Turn.Clock.ElapsedMilliseconds, Periods, Underruns);
        }
    }

    // Slot B v3 gets one paced reply. The temporary tagged build additionally
    // tests interrupt, delayed cancel and a different, shorter second reply.
    private async Task TrialAsync(Capture Turn, WebSocket Data, byte[] Reply)
    {
        using var Lifetime = CancellationTokenSource.CreateLinkedTokenSource(Owner.Token, Turn.Cancel.Token);
        var Token = Lifetime.Token;
        try
        {
            await Task.Delay(1700, Token);
            lock (Sync)
            {
                if (Turn.Frames == 0) throw new InvalidDataException("No private frames.");
                Turn.PlaybackStart = Turn.Frames;
            }
            Log.LogInformation("Duplex sending session={Session} before={Before}", Turn.Session, Turn.PlaybackStart);
            using (var Budget = CancellationTokenSource.CreateLinkedTokenSource(Token))
            {
                Budget.CancelAfter(4700);
                if (Tagged) await ScriptAsync(Turn, Data, Reply, Budget.Token);
                else await PlayAsync(Data, Reply, Budget.Token);
            }
            await Task.Delay((int)Math.Max(0, 7350 - Turn.Clock.ElapsedMilliseconds), Token);
            lock (Sync) Turn.Finished.TrySetResult();
            await Send(new { type = "listen_close", session = Turn.Session });
            var Skip = Math.Max(0, Turn.PlaybackStart - 2);
            var Result = await Asr.TranscribeAsync(Sample(Turn.Audio.AsMemory(Skip * FrameBytes,
                (Turn.Frames - Skip) * FrameBytes)), new("en"), Token);
            var Words = Result.Text.ToLowerInvariant().Split([' ', '.', ',', '!', '?'], StringSplitOptions.RemoveEmptyEntries);
            Log.LogInformation("Duplex session={Session} total={Total} before={Before} during={During} after={After} maxGapMs={Gap} actually={Actually} tomorrow={Tomorrow}",
                Turn.Session, Turn.Frames, Turn.PlaybackStart, Turn.PlaybackEnd < 0 ? -1 : Turn.PlaybackEnd - Turn.PlaybackStart,
                Turn.PlaybackEnd < 0 ? -1 : Turn.Frames - Turn.PlaybackEnd, Turn.MaxGap, Words.Contains("actually"), Words.Contains("tomorrow"));
        }
        catch (Exception Error)
        {
            Log.LogWarning("Duplex trial ended session={Session} frames={Frames} kind={Kind}", Turn.Session, Turn.Frames, Error.GetType().Name);
            if (!Turn.Finished.Task.IsCompleted) AbortLink();
        }
        finally
        {
            lock (Sync)
            {
                Retired = Turn.Session;
                Player = null;
                Current = null;
                CryptographicOperations.ZeroMemory(Turn.Audio);
            }
            Turn.Cancel.Dispose();
        }
    }

    private async Task ScriptAsync(Capture Turn, WebSocket Data, byte[] Reply, CancellationToken Token)
    {
        var Output = new OfficePlayback(Data, Send, () => TimeSpan.FromMilliseconds(7400) - Turn.Clock.Elapsed, AbortLink);
        lock (Sync) Player = Output;
        var First = new LiveReply(Turn.Session, ++NextReply);
        var Second = new LiveReply(Turn.Session, ++NextReply);
        await Output.StartAsync(First, Token);
        using var Speech = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var Playing = Speak(First, Reply, Speech.Token);
        await Task.Delay(600, Token);
        await Output.DuckAsync(First, true, Token);
        await Task.Delay(320, Token);
        await Output.DuckAsync(First, false, Token);
        await Task.Delay(520, Token);
        var Stop = Turn.Clock.ElapsedMilliseconds;
        Speech.Cancel();
        var Stopped = await Output.CancelAsync(First, Token);
        try { await Playing; } catch (OperationCanceledException) when (!Token.IsCancellationRequested) { }
        Log.LogInformation("Duplex stop at={At} reply={Id} cancelled={Cancelled} played={Played} receiptMs={Elapsed}",
            Stop, First.Id, Stopped.Cancelled, Stopped.PlayedSamples, Turn.Clock.ElapsedMilliseconds - Stop);
        await Task.Delay(550, Token);
        await Output.StartAsync(Second, Token);
        await Send(new { type = "reply_cancel", session = First.Session, reply = First.Id });
        var Tail = Reply.AsMemory(Math.Max(0, Reply.Length - 48000));
        var Done = await Speak(Second, Tail, Token);
        if (Done.Cancelled || Done.PlayedSamples != Tail.Length * 3 / 2)
            throw new InvalidDataException("Incomplete replacement.");
        lock (Sync) Turn.PlaybackEnd = Turn.Frames;
        Log.LogInformation("Duplex replacement reply={Id} played={Played} gaps={Gaps}", Second.Id, Done.PlayedSamples, Done.Gaps);

        async Task<PlaybackReceipt> Speak(LiveReply Key, ReadOnlyMemory<byte> Pcm, CancellationToken Cancel)
        {
            await foreach (var Block in StreamingWave.Pcm48kAsync(Sample(Pcm), Cancel))
                await Output.WriteAsync(Key, new(Block, 48000, 2, 1), Cancel);
            return await Output.FinishAsync(Key, Cancel);
        }
    }

    private static async IAsyncEnumerable<AudioChunk> Sample(ReadOnlyMemory<byte> Pcm)
    {
        await Task.CompletedTask;
        yield return new(Pcm, 16000, 2, 1);
    }

    private static async Task PlayAsync(WebSocket Socket, byte[] Reply, CancellationToken Token)
    {
        var Packet = new byte[4097];
        Packet[0] = 2;
        int Used = 0, Sent = 0;
        var Clock = System.Diagnostics.Stopwatch.StartNew();
        await foreach (var Block in StreamingWave.Pcm48kAsync(Sample(Reply), Token))
        {
            var Remaining = Block;
            while (!Remaining.IsEmpty)
            {
                var Count = Math.Min(4096 - Used, Remaining.Length);
                Remaining[..Count].CopyTo(Packet.AsMemory(Used + 1));
                Used += Count;
                Remaining = Remaining[Count..];
                if (Used == 4096) await Flush();
            }
        }
        if (Used > 0) await Flush();
        await Socket.SendAsync(new byte[] { 3 }.AsMemory(), WebSocketMessageType.Binary, true, Token);

        async Task Flush()
        {
            // Prime 24 periods on v3, then pace to the speaker clock.
            var Wait = (Sent - 24) * 2048L / 48 - Clock.ElapsedMilliseconds;
            if (Wait > 0) await Task.Delay((int)Wait, Token);
            await Socket.SendAsync(Packet.AsMemory(0, Used + 1), WebSocketMessageType.Binary, true, Token);
            Sent++;
            Used = 0;
        }
    }

    private async Task FinishAsync(Capture Turn, long Id, float Score, float? Independent, bool Fallback, double Elapsed)
    {
        var Started = DateTimeOffset.UtcNow;
        using var Lifetime = CancellationTokenSource.CreateLinkedTokenSource(Owner.Token, Turn.Cancel.Token);
        var Token = Lifetime.Token;
        var Outcome = "unavailable";
        try
        {
            await Turn.Finished.Task.WaitAsync(TimeSpan.FromSeconds(7), Token);
            await Send(new { type = "listen_close", session = Turn.Session });
            Token.ThrowIfCancellationRequested();
            if (Turn.Voiced < 2) Outcome = "no_speech";
            else
            {
                var Result = await Asr.TranscribeAsync(Sample(0), new("en"), Token);
                Token.ThrowIfCancellationRequested();
                Outcome = WakeFeedback.Classify(Result.Text);
                // The 260 ms command lead can include the end of Jarvis. For a short
                // ambiguous correction only, try again starting after the crossing.
                if (Outcome == "speech" && WakeFeedback.MayBeCorrection(Result.Text))
                {
                    var Retry = await Asr.TranscribeAsync(Sample(4), new("en"), Token);
                    Token.ThrowIfCancellationRequested();
                    if (WakeFeedback.Classify(Retry.Text) == "false_positive") Outcome = "false_positive";
                }
            }
        }
        catch (OperationCanceledException) { Outcome = "revoked"; }
        catch (Exception Error)
        {
            Log.LogWarning("Private session failed ({Kind})", Error.GetType().Name);
            if (!Turn.Finished.Task.IsCompleted && !Owner.IsCancellationRequested)
                AbortLink();
        }
        finally
        {
            lock (Sync)
            {
                Retired = Turn.Session;
                Current = null;
                CryptographicOperations.ZeroMemory(Turn.Audio);
            }
            Turn.Cancel.Dispose();
        }
        Log.LogInformation("Confirmed wake {Id} session {Session} frames {Frames} outcome {Outcome}",
            Id, Turn.Session, Turn.Frames, Outcome);
        try
        {
            // Never persist PCM, transcripts, authentication tokens or connection nonces.
            var Row = JsonSerializer.Serialize(new
            {
                Started, Device, Id, Turn.Session, Score, Independent, Fallback,
                VerificationMs = Math.Round(Elapsed, 1), Turn.Frames, Outcome
            });
            File.AppendAllText(History, Row + "\n");
        }
        catch (Exception Error)
        {
            Log.LogError("Failed to record wake outcome ({Kind})", Error.GetType().Name);
        }

        async IAsyncEnumerable<AudioChunk> Sample(int Skip)
        {
            await Task.CompletedTask;
            yield return new(Turn.Audio.AsMemory(Skip * FrameBytes, (Turn.Frames - Skip) * FrameBytes), 16000, 2, 1);
        }
    }
}
