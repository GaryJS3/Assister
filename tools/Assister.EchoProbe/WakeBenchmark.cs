using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Assister.Speech.Wyoming;
using Assister.Voice;
using Microsoft.ML.OnnxRuntime;

internal static class WakeBenchmark
{
    public static async Task RunAsync(string[] Args)
    {
        if (Args.Length is < 6 or > 9 || !int.TryParse(Args[5], out var Rounds) || Rounds is < 1 or > 20)
            throw new ArgumentException("benchmark <oww-directory> <pcm-directory> <whisper-host|-> <ctc.onnx|-> <rounds 1-20> [threads 1-4] [independent.onnx] [hybrid-accept]");
        var Accept = Args.Length == 9 ? float.Parse(Args[8], System.Globalization.CultureInfo.InvariantCulture) : WakeVerification.DefaultHybridAccept;
        WakeVerification.ValidateHybridAccept(Accept);
        var HybridOnly = Args[0] == "benchmark-hybrid";
        if (HybridOnly && (Args.Length < 8 || Args[3] == "-" || Args[4] != "-"))
            throw new ArgumentException("benchmark-hybrid requires Whisper, no CTC and an independent classifier.");
        var Threads = Args.Length >= 7 ? int.Parse(Args[6]) : 1;
        var Clips = Directory.GetFiles(Args[2], "*.pcm").Order(StringComparer.Ordinal)
            .Select(PathName => (Name: Path.GetFileNameWithoutExtension(PathName), Audio: File.ReadAllBytes(PathName))).ToArray();
        if (Clips.Length == 0) throw new InvalidDataException("Empty benchmark corpus.");
        foreach (var Clip in Clips)
        {
            if (!Clip.Name.StartsWith("yes-", StringComparison.Ordinal) && !Clip.Name.StartsWith("no-", StringComparison.Ordinal))
                throw new InvalidDataException("Prefix each fixture with yes- or no-.");
            OnnxWakeVerifier.Validate(Clip.Audio, default);
        }
        var Timer = Stopwatch.StartNew();
        using var Onnx = HybridOnly ? null : new OnnxWakeVerifier(Args[1], Threads);
        if (Onnx != null) Console.Error.WriteLine($"OpenWakeWord load {Timer.Elapsed.TotalMilliseconds:F1} ms");
        Timer.Restart();
        using var Independent = Args.Length >= 8 ? new OnnxWakeVerifier(Args[1], Threads, Args[7]) : null;
        if (Independent != null) Console.Error.WriteLine($"Independent load {Timer.Elapsed.TotalMilliseconds:F1} ms");
        using var Options = new Microsoft.ML.OnnxRuntime.SessionOptions { IntraOpNumThreads = 2, InterOpNumThreads = 1 };
        using var Ctc = Args[4] == "-" ? null : new InferenceSession(Args[4], Options);
        var Port = int.Parse(Environment.GetEnvironmentVariable("NativeEcho__VerifierPort") ?? "10300");
        var PauseMs = int.Parse(Environment.GetEnvironmentVariable("ASSISTER_BENCH_PAUSE_MS") ?? "0");
        ArgumentOutOfRangeException.ThrowIfNegative(PauseMs);
        var Whisper = Args[3] == "-" ? null : new WyomingSpeechToTextProvider(new(Args[3], Port, 2));
        // Round zero exercises all enabled backends once, outside the measured distribution.
        for (var Round = 0; Round <= Rounds; Round++)
        {
            foreach (var Clip in Clips.Take(Round == 0 ? 1 : Clips.Length))
            {
                // Model intermittent requests without charging idle time to the verifier.
                if (Round > 0 && PauseMs > 0) await Task.Delay(PauseMs);
                void Report(string Backend, string Outcome, float? Score = null, bool UsedWhisper = false, double? LocalMs = null)
                {
                    var Milliseconds = Timer.Elapsed.TotalMilliseconds;
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        Round, Clip.Name, Expected = Clip.Name.StartsWith("yes-", StringComparison.Ordinal),
                        Backend, Outcome, Score, Milliseconds, OnnxThreads = Threads, UsedWhisper,
                        HybridAccept = Backend == "Hybrid" ? Accept : (float?)null,
                        FallbackMs = UsedWhisper ? Milliseconds - LocalMs : null
                    }));
                }
                if (Onnx != null)
                {
                    Timer.Restart();
                    var Peak = Onnx.Score(Clip.Audio);
                    Report("OpenWakeWord", Onnx.Classify(Peak), Peak);
                }
                if (Independent != null)
                {
                    if (!HybridOnly)
                    {
                        Timer.Restart();
                        var Score = Independent.Score(Clip.Audio);
                        Report("Independent", Independent.Classify(Score), Score);
                    }
                    if (Whisper != null)
                    {
                        // Charge Hybrid for its own feature extraction and any real Wyoming call.
                        Timer.Restart();
                        var Fresh = Independent.Score(Clip.Audio);
                        var LocalMs = Timer.Elapsed.TotalMilliseconds;
                        var Result = await WakeVerification.VerifyHybridAsync(Fresh, Whisper, Clip.Audio, default, Accept);
                        Report("Hybrid", Result.Outcome, Fresh, Result.UsedWhisper, LocalMs);
                    }
                }
                if (Ctc != null)
                {
                    Timer.Restart();
                    Report("Wav2Vec2", VerifyCtc(Ctc, Clip.Audio) ? "match" : "reject");
                }
                if (!HybridOnly && Whisper != null)
                {
                    Timer.Restart();
                    Report("Whisper", await WakeVerification.VerifyWhisperAsync(Whisper, Clip.Audio, default), UsedWhisper: true);
                }
            }
        }
    }

    // Independent experimental control: Xenova/wav2vec2-base-960h, int8 export.
    // Greedy CTC, blank ID 0, word separator ID 4. Never log decoded speech.
    private static bool VerifyCtc(InferenceSession Model, byte[] Audio)
    {
        const string Vocabulary = ".... ETAONIHSRDLUMWCFGYPBVK'XJQZ";
        var Samples = new float[Audio.Length / 2];
        for (var I = 0; I < Samples.Length; I++)
            Samples[I] = BinaryPrimitives.ReadInt16LittleEndian(Audio.AsSpan(I * 2)) / 32768f;
        var Mean = Samples.Average();
        var Scale = MathF.Sqrt(Samples.Average(Value => (Value - Mean) * (Value - Mean)) + 1e-7f);
        for (var I = 0; I < Samples.Length; I++) Samples[I] = (Samples[I] - Mean) / Scale;
        using var Input = OrtValue.CreateTensorValueFromMemory(Samples, [1, Samples.Length]);
        using var Run = new RunOptions();
        using var Output = Model.Run(Run, Model.InputNames, new[] { Input }, Model.OutputNames);
        var Logits = Output.Single().GetTensorDataAsSpan<float>();
        var Text = new StringBuilder();
        var Previous = 0;
        for (var Offset = 0; Offset < Logits.Length; Offset += Vocabulary.Length)
        {
            var Row = Logits.Slice(Offset, Vocabulary.Length);
            var Best = 0;
            for (var I = 1; I < Row.Length; I++) if (Row[I] > Row[Best]) Best = I;
            if (Best != Previous && Best != 0) Text.Append(Vocabulary[Best]);
            Previous = Best;
        }
        // The device already proposed the wake phrase. Test the distinctive
        // word as an independent check, allowing a clipped leading "Hey".
        return Text.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries) is ["JARVIS", ..] or [_, "JARVIS", ..];
    }
}
