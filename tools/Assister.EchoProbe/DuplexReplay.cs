using Assister.Contracts;
using Assister.Satellites;
using Assister.Speech.Wyoming;
using Assister.Voice;
using System.Buffers.Binary;
using System.Diagnostics;

// Synthetic input only. No wake, real microphone, playback or action handlers.
internal static class DuplexReplay
{
    private const int Frame = 1280;
    private const int Delay = 4 * Frame + 29;
    private const int Start = 16 * Frame;

    public static async Task RunAsync(string Host)
    {
        var Piper = new WyomingTextToSpeechProvider(new(Host, 10200, 30));
        var Asr = new WyomingSpeechToTextProvider(new(Host, 10301, 10));
        var Second = new WyomingSpeechToTextProvider(new(Host, 10300, 2));
        var Reply = await Render("Today's forecast is mostly sunny, with light winds this afternoon.", null);
        Console.WriteLine("voice,phrase,level,filter,matches,duck,utterances,recognized,firstPass,retry,retryMs,pass,p95FrameMs");
        foreach (var Voice in new[] { "en_US-amy-medium", "en_US-ryan-medium" })
        foreach (var Phrase in new[] { "", "Stop", "Please stop", "Stop talking", "Cancel that",
            "Actually tomorrow", "Stop the tea timer", "Mm hmm", "Shop", "Top", "Stock", "So",
            "Start", "Don't stop", "Stop the kitchen fan" })
        {
            if (Phrase == "" && Voice != "en_US-amy-medium") continue;
            var Speech = Phrase == "" ? [] : await Render(Phrase, Voice);
            foreach (var Level in new[] { 0.0, 0.35, 0.85 })
            foreach (var Filter in new[] { false, true })
            {
                if (Level == 0 && (Filter || Phrase == "")) continue;
                var Reference = Filter ? new LiveEchoReference() : null;
                var Detector = new LiveSpeechDetector(180, Reference);
                var Results = new List<string>();
                var Retry = "";
                double RetryMs = 0;
                var Duck = false;
                var Times = new List<double>();
                var Noise = new Random(11);
                var Sent = 0;
                var End = Delay + Reply.Length / 6;
                for (var At = 0; At < Math.Max(End, Start + Speech.Length / 6) + Frame * 13; At += Frame)
                {
                    while (Sent < Reply.Length && Sent < (At + Frame) * 6)
                    {
                        var Count = Math.Min(4096, Reply.Length - Sent);
                        Reference?.Append48k(Reply.AsSpan(Sent, Count), Sent == 0);
                        Sent += Count;
                    }
                    var Pcm = new byte[Frame * 2];
                    for (var I = 0; I < Frame; I++)
                    {
                        var T = At + I - Delay;
                        var Echo = Sample(Reply, T) + 0.12 * Sample(Reply, T - 181);
                        var Mixed = Level * Echo + Sample(Speech, At + I - Start) + Noise.Next(-35, 36);
                        BinaryPrimitives.WriteInt16LittleEndian(Pcm.AsSpan(I * 2),
                            (short)Math.Clamp(Mixed, short.MinValue, short.MaxValue));
                    }
                    var Before = Stopwatch.GetTimestamp();
                    var Chunks = Detector.Append(Pcm, true, false, false);
                    Times.Add(Stopwatch.GetElapsedTime(Before).TotalMilliseconds);
                    Duck |= Detector.LikelySpeech;
                    if (Chunks == null) continue;
                    var Text = (await Asr.TranscribeAsync(Stream(Chunks), new(), default)).Text;
                    Results.Add(LiveSessionRules.Normalize(Text));
                    if (LiveSessionRules.MayRetryStop(Text))
                    {
                        var Started = Stopwatch.GetTimestamp();
                        try { Retry = LiveSessionRules.Normalize((await Second.TranscribeAsync(Stream(Chunks), new(), default)).Text); }
                        catch (OperationCanceledException) { Retry = "[timeout]"; }
                        RetryMs = Stopwatch.GetElapsedTime(Started).TotalMilliseconds;
                    }
                }
                var First = Results.FirstOrDefault() ?? "";
                var Final = LiveSessionRules.ResolveStop(First, Retry);
                bool Pass(string Heard) => Phrase == "" ? !Duck && Results.Count == 0 :
                    Results.Count == 1 && Expected(Phrase, Heard);
                Times.Sort();
                var P95 = Times[(int)Math.Ceiling(Times.Count * .95) - 1];
                Console.WriteLine(FormattableString.Invariant(
                    $"{Voice},{Phrase},{Level},{Filter},{Detector.MatchedFrames},{Duck},{Results.Count},{string.Join('|', Results)},{Pass(First)},{Retry},{RetryMs:F1},{Pass(Final)},{P95:F3}"));
            }
        }

        async Task<byte[]> Render(string Text, string? Voice)
        {
            using var Buffer = new MemoryStream();
            await foreach (var Block in StreamingWave.Pcm48kAsync(Piper.SynthesizeAsync(Text, new(Voice), default), default))
                Buffer.Write(Block.Span);
            return Buffer.ToArray();
        }
    }

    private static bool Expected(string Phrase, string Heard)
    {
        var Intent = LiveSessionRules.PilotIntent(Heard, DuringOutput: true);
        return Phrase switch
        {
            "Stop" or "Please stop" => Intent == LiveIntent.Stop,
            "Stop talking" => Intent == LiveIntent.Silence,
            "Cancel that" => Intent == LiveIntent.Cancel,
            "Actually tomorrow" => Intent == LiveIntent.Correct && LiveSessionRules.PilotTopic(Heard) == "tomorrow",
            "Stop the tea timer" or "Stop the kitchen fan" => Intent == LiveIntent.Request
                && LiveSessionRules.PilotTopic(Heard) == "named-stop"
                && PilotStopTargets.Resolve(Heard) == PilotStopTargets.Resolve(Phrase),
            _ => Intent == LiveIntent.Ignore
        };
    }

    private static int Sample(byte[] Audio, int Index) => Index < 0 || Index >= Audio.Length / 6
        ? 0 : BinaryPrimitives.ReadInt16LittleEndian(Audio.AsSpan(Index * 6));

    private static async IAsyncEnumerable<AudioChunk> Stream(byte[][] Chunks)
    {
        await Task.CompletedTask;
        foreach (var Chunk in Chunks) yield return new(Chunk, 16000, 2, 1);
    }
}
