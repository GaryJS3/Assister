using Microsoft.ML.OnnxRuntime;

namespace Assister.Voice;

/// <summary>Scores a single Office wake candidate. No audio history is shared between requests.</summary>
public sealed class OnnxWakeVerifier : IDisposable
{
    public const int SampleBytes = 51200;
    public const float DefaultThreshold = 0.975f;
    private const int Features = 96, Context = 16, Chunks = 20;
    private readonly WakeEmbeddingExtractor Extractor;
    private readonly InferenceSession Classifier;
    private readonly bool Independent;
    public const float IndependentThreshold = 0.5f;
    public static string BundledModel => Path.Combine(AppContext.BaseDirectory, "models", "hey-jarvis-independent-v1.onnx");
    public string Classify(float Score) => Decide(Score, Independent ? IndependentThreshold : DefaultThreshold);

    public OnnxWakeVerifier(string Directory, int Threads = 1, string? IndependentModel = null)
    {
        using var Options = WakeEmbeddingExtractor.Options(Threads);
        Independent = IndependentModel is not null;
        Extractor = new(Directory, Threads);
        try { Classifier = new(IndependentModel ?? Path.Combine(Directory, "hey_jarvis_v0.1.onnx"), Options); }
        catch { Extractor.Dispose(); throw; }
    }

    public float Score(ReadOnlySpan<byte> Pcm, CancellationToken Token = default)
    {
        Validate(Pcm, Token);
        using var Run = new RunOptions();
        using var Abort = Token.Register(() => Run.Terminate = true);
        var Vectors = Extractor.Extract(Pcm, Run);
        if (Independent)
        {
            var Input = WakeEmbeddingExtractor.Pool(Vectors);
            var Result = Infer(Classifier, Input, [1, Input.Length], 1, Run)[0];
            Token.ThrowIfCancellationRequested();
            if (!float.IsFinite(Result) || Result is < 0 or > 1) throw new InvalidDataException("Invalid independent score.");
            return Result;
        }
        // The shipped classifier has a fixed batch dimension of one.
        var ScoresInput = new float[Context * Features];
        for (var I = 0; I < Context; I++) Vectors.AsSpan(0, Features).CopyTo(ScoresInput.AsSpan(I * Features));
        float Peak = 0;
        for (var I = 0; I < Chunks; I++)
        {
            ScoresInput.AsSpan(Features).CopyTo(ScoresInput);
            Vectors.AsSpan((I + 1) * Features, Features).CopyTo(ScoresInput.AsSpan((Context - 1) * Features));
            var Score = Infer(Classifier, ScoresInput, [1, Context, Features], 1, Run)[0];
            if (!float.IsFinite(Score) || Score is < 0 or > 1) throw new InvalidDataException("Invalid keyword score.");
            Peak = Math.Max(Peak, Score);
        }
        Token.ThrowIfCancellationRequested();
        return Peak;
    }

    public static string Decide(float Score, float Threshold = DefaultThreshold) => Score switch
    {
        >= 0 and <= 1 when Score >= Threshold => "match",
        >= 0 and <= 1 => "reject",
        _ => throw new InvalidDataException("Invalid keyword score.")
    };

    public static void Validate(ReadOnlySpan<byte> Pcm, CancellationToken Token)
    {
        Token.ThrowIfCancellationRequested();
        if (Pcm.Length != SampleBytes) throw new InvalidDataException("Expected 1.6 s of 16 kHz mono PCM16LE.");
    }

    internal static float[] Infer(InferenceSession Model, float[] Data, long[] Shape, int Expected, RunOptions Run)
    {
        using var Input = OrtValue.CreateTensorValueFromMemory(Data, Shape);
        using var Output = Model.Run(Run, Model.InputNames, new[] { Input }, Model.OutputNames);
        var Values = Output.Single().GetTensorDataAsSpan<float>();
        if (Values.Length != Expected) throw new InvalidDataException($"Expected {Expected} values, received {Values.Length}.");
        return Values.ToArray();
    }

    public void Dispose()
    {
        Classifier.Dispose();
        Extractor.Dispose();
    }
}
