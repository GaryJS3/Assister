using System.Text.Json;
using Assister.Contracts;
using Assister.Speech.Wyoming;

namespace Assister.Voice;

public static class WakeVerification
{
    // Operating points for independent v1. Scores are not calibrated probabilities.
    public const float DefaultHybridAccept = 0.99f;

    public static void ValidateHybridAccept(float Accept)
    {
        if (Accept is not (>= 0.5f and <= 1))
            throw new ArgumentOutOfRangeException(nameof(Accept), "Hybrid acceptance must be between 0.5 and 1.");
    }

    public static string HybridRoute(float Score, float Accept = DefaultHybridAccept)
    {
        ValidateHybridAccept(Accept);
        if (Score is not (>= 0 and <= 1)) throw new InvalidDataException("Invalid independent score.");
        return Score <= 0.1f ? "reject" : Score >= Accept ? "match" : "whisper";
    }

    public static async Task<(string Outcome, bool UsedWhisper)> VerifyHybridAsync(
        float IndependentScore, WyomingSpeechToTextProvider Whisper, byte[] Pcm, CancellationToken Token,
        float Accept = DefaultHybridAccept)
    {
        OnnxWakeVerifier.Validate(Pcm, Token);
        var Route = HybridRoute(IndependentScore, Accept);
        if (Route != "whisper") return (Route, false);
        return (await VerifyWhisperAsync(Whisper, Pcm, Token), true);
    }

    public static async Task<string> VerifyWhisperAsync(WyomingSpeechToTextProvider Verifier, byte[] Pcm, CancellationToken Token)
    {
        OnnxWakeVerifier.Validate(Pcm, Token);
        async IAsyncEnumerable<AudioChunk> Sample()
        {
            await Task.CompletedTask;
            yield return new(Pcm, 16000, 2, 1);
        }
        try
        {
            var Result = await Verifier.TranscribeAsync(Sample(), new("en"), Token);
            var Words = System.Text.RegularExpressions.Regex.Split(Result.Text.Trim().ToLowerInvariant(), @"[^a-z]+");
            return Words is ["hey", "jarvis", ..] ? "match" : "reject";
        }
        catch (Exception Error) when (!Token.IsCancellationRequested && Error is OperationCanceledException
            or IOException or System.Net.Sockets.SocketException or InvalidOperationException or JsonException or InvalidDataException)
        { return "unavailable"; }
    }
}
