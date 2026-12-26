using System.Threading.Channels;
using Assister.Contracts;
using Assister.Satellites;

namespace Assister.Voice;

// Per attempt. Only approved coordinator callbacks enter the speech queue.
// The ledger survives cancellation, but never holds audio or dispatch delegates.
public sealed class LiveAnswer(LiveReply Reply, ILiveVoiceEndpoint Output, ITextToSpeechProvider Tts,
    bool EarlyPhrases = true)
{
    private readonly object Sync = new();
    private readonly List<string> Phrases = [];
    private readonly List<long> Ends = [];
    private readonly Channel<string> Queue = Channel.CreateBounded<string>(new BoundedChannelOptions(6)
        { SingleReader = true, SingleWriter = true });
    private int Characters;
    private long Samples;
    private AudioChunk? Cue;

    public string[] Unfinished(PlaybackReceipt Receipt)
    {
        lock (Sync)
        {
            if (Receipt.Reply != Reply) throw new ArgumentException("Mismatched receipt.");
            return Phrases.Skip(Ends.TakeWhile(End => End <= Receipt.PlayedSamples).Count()).ToArray();
        }
    }

    public bool IsEcho(string Words)
    {
        var Heard = LiveSessionRules.Normalize(Words);
        if (Heard.Length == 0) return false;
        string Spoken;
        lock (Sync) Spoken = LiveSessionRules.Normalize(string.Join(' ', Phrases));
        if ((" " + Spoken + " ").Contains(" " + Heard + " ", StringComparison.Ordinal)) return true;
        // A recognizer often drops the first/last word or joins two phrases.
        // Allow a few substitutions while preserving word order.
        var Expected = Spoken.Split(' ');
        var Actual = Heard.Split(' ');
        if (AcknowledgmentWithEcho(Actual, Spoken)) return true;
        if (Actual.Length < 3) return false;
        int Next = 0, Matches = 0;
        foreach (var Word in Actual)
        {
            var At = Array.IndexOf(Expected, Word, Next);
            if (At < 0) continue;
            Next = At + 1;
            Matches++;
        }
        return Matches * 4 >= Actual.Length * 3;
    }

    internal bool IsAcknowledgment(string Normalized)
    {
        if (LiveSessionRules.IsAcknowledgment(Normalized)) return true;
        string Spoken;
        lock (Sync) Spoken = LiveSessionRules.Normalize(string.Join(' ', Phrases));
        return AcknowledgmentWithEcho(Normalized.Split(' '), Spoken);
    }

    private static bool AcknowledgmentWithEcho(string[] Actual, string Spoken)
    {
        // A short acknowledgment can be joined to a fragment of playback.
        // Only discard the combination when the rest is an exact echo.
        for (var Split = 1; Split < Actual.Length && Split <= 3; Split++)
        {
            if (LiveSessionRules.IsAcknowledgment(string.Join(' ', Actual[..Split])) &&
                (" " + Spoken + " ").Contains(" " + string.Join(' ', Actual[Split..]) + " ", StringComparison.Ordinal))
                return true;
            if (LiveSessionRules.IsAcknowledgment(string.Join(' ', Actual[^Split..])) &&
                (" " + Spoken + " ").Contains(" " + string.Join(' ', Actual[..^Split]) + " ", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public async Task<RequestResult> GenerateAsync(IStreamingRequestCoordinator Coordinator, UserRequest Request,
        CancellationToken Work, CancellationToken Speech)
    {
        var Buffer = new SentenceBuffer(EarlyPhrases);
        try
        {
            async Task AppendAsync(string Delta, CancellationToken Token)
            {
                Token.ThrowIfCancellationRequested();
                if (Speech.IsCancellationRequested) return;
                foreach (var Text in Buffer.Append(Delta))
                    await EnqueueAsync(Text, Speech);
            }
            RequestResult Result;
            if (Coordinator is ILiveAssistantCoordinator Assistant)
            {
                // A success tone requires a final outcome. Never prefix early prose
                // with a speculative confirmation or repeat it when the result arrives.
                var Early = false;
                Result = await Assistant.ProcessLiveAsync(Request, (Text, Token) =>
                {
                    Early = true;
                    return AppendAsync(Text, Token);
                }, Work);
                if (!Early && !Speech.IsCancellationRequested)
                {
                    if (Output is ILiveFeedback Feedback) Cue = Feedback.ResponseCue(Reply, Result);
                    await AppendAsync(Result.SpokenResponse ?? VoiceFormatter.Format(Result.Response), Work);
                }
            }
            else Result = await Coordinator.ProcessStreamingAsync(Request, AppendAsync, Work);
            if (!Speech.IsCancellationRequested)
                foreach (var Text in Buffer.Append("", Final: true)) await EnqueueAsync(Text, Speech);
            Queue.Writer.TryComplete();
            return Result;
        }
        catch (Exception Error) { Queue.Writer.TryComplete(Error); throw; }
    }

    public async Task ReplayAsync(IEnumerable<string> Text, CancellationToken Speech)
    {
        try
        {
            foreach (var Phrase in Text) await EnqueueAsync(Phrase, Speech);
            Queue.Writer.TryComplete();
        }
        catch (Exception Error) { Queue.Writer.TryComplete(Error); throw; }
    }

    private async Task EnqueueAsync(string Phrase, CancellationToken Speech)
    {
        if (Speech.IsCancellationRequested || string.IsNullOrWhiteSpace(Phrase)) return;
        if ((Characters += Phrase.Length) > 16000) throw new InvalidDataException("Reply too long.");
        lock (Sync) Phrases.Add(Phrase);
        try { await Queue.Writer.WriteAsync(Phrase, Speech); }
        catch (OperationCanceledException) when (Speech.IsCancellationRequested) { } // stop talking keeps work alive
    }

    public async Task<PlaybackReceipt> SpeakAsync(CancellationToken Synthesis, CancellationToken Playback)
    {
        // Prefetch across phrase boundaries without feeding unbounded audio
        // into the socket. Resampled blocks are at most 8192 bytes apiece.
        var Blocks = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(6)
            { SingleReader = true, SingleWriter = true });
        using var Linked = CancellationTokenSource.CreateLinkedTokenSource(Synthesis, Playback);
        var Producer = FillAsync();
        try
        {
            await foreach (var Block in Blocks.Reader.ReadAllAsync(Linked.Token))
            {
                Linked.Token.ThrowIfCancellationRequested();
                await Output.WriteAsync(Reply, new(Block, 48000, 2, 1), Linked.Token);
            }
            if (Samples == 0) throw new InvalidDataException("Empty reply.");
            return await Output.FinishAsync(Reply, Playback);
        }
        finally
        {
            Linked.Cancel();
            await Producer;
        }

        async Task FillAsync()
        {
            try
            {
                await SynthesizeAsync(Blocks.Writer, Linked.Token);
                Blocks.Writer.TryComplete();
            }
            catch (Exception Error) { Blocks.Writer.TryComplete(Error); }
        }
    }

    private async Task SynthesizeAsync(ChannelWriter<ReadOnlyMemory<byte>> Blocks, CancellationToken Synthesis)
    {
        // A separate synthesis stream per phrase gives us an unambiguous end
        // sample even when the provider does not expose alignment metadata.
        await foreach (var Phrase in Queue.Reader.ReadAllAsync(Synthesis))
        {
            var Text = VoiceFormatter.Format(Phrase);
            if (string.IsNullOrWhiteSpace(Text)) throw new InvalidDataException("Empty approved phrase.");
            var Audio = Tts is IStreamingTextToSpeechProvider Streaming
                ? Streaming.SynthesizeStreamAsync(One(Text), new(), Synthesis)
                : Tts.SynthesizeAsync(Text, new(), Synthesis);
            await foreach (var Block in StreamingWave.Pcm48kAsync(Audio, Synthesis))
            {
                Synthesis.ThrowIfCancellationRequested();
                if (Cue != null)
                {
                    // Wait for speech before starting playback. Count the prefix
                    // in receipt offsets so resume never skips a phrase.
                    await Blocks.WriteAsync(Cue.Pcm, Synthesis);
                    Samples += Cue.Pcm.Length / 2;
                    Cue = null;
                }
                await Blocks.WriteAsync(Block, Synthesis);
                Samples += Block.Length / 2;
            }
            lock (Sync) Ends.Add(Samples);
        }
    }

    private static async IAsyncEnumerable<string> One(string Text)
    {
        await Task.CompletedTask;
        yield return Text;
    }
}
