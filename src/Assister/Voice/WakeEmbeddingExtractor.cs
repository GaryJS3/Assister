using System.Buffers.Binary;
using Microsoft.ML.OnnxRuntime;

namespace Assister.Voice;

/// <summary>The shared acoustic front end. This class never loads a keyword classifier.</summary>
public sealed class WakeEmbeddingExtractor : IDisposable
{
    private const int Hop = 1280, Bins = 32, Rows = 76, Features = 96;
    public const int PooledSize = 3 * Features;
    private readonly InferenceSession Mel, Embedding;

    internal static Microsoft.ML.OnnxRuntime.SessionOptions Options(int Threads)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(Threads, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Threads, 4);
        var Settings = new Microsoft.ML.OnnxRuntime.SessionOptions { IntraOpNumThreads = Threads, InterOpNumThreads = 1 };
        Settings.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return Settings;
    }

    public WakeEmbeddingExtractor(string Directory, int Threads = 1)
    {
        using var Settings = Options(Threads);
        Mel = new(Path.Combine(Directory, "melspectrogram.onnx"), Settings);
        try { Embedding = new(Path.Combine(Directory, "embedding_model.onnx"), Settings); }
        catch { Mel.Dispose(); throw; }
    }

    public float[] ExtractPooled(ReadOnlySpan<byte> Pcm, CancellationToken Token = default)
    {
        OnnxWakeVerifier.Validate(Pcm, Token);
        using var Run = new RunOptions();
        using var Abort = Token.Register(() => Run.Terminate = true);
        return Pool(Extract(Pcm, Run));
    }

    internal static float[] Pool(float[] Vectors)
    {
        // Exclude the initial silence vector. Pooling across 20 steps tolerates
        // a phrase moving within the window as the device crossing time varies.
        var Output = new float[PooledSize];
        for (var I = 0; I < Features; I++)
        {
            float Min = float.PositiveInfinity, Max = float.NegativeInfinity, Sum = 0;
            for (var Frame = 1; Frame <= 20; Frame++)
            {
                var Value = Vectors[Frame * Features + I];
                Min = Math.Min(Min, Value);
                Max = Math.Max(Max, Value);
                Sum += Value;
            }
            Output[I] = Min;
            Output[Features + I] = Max;
            Output[2 * Features + I] = Sum / 20;
        }
        return Output;
    }

    internal float[] Extract(ReadOnlySpan<byte> Pcm, RunOptions Run)
    {
        // Rebuild the feature history with silence. The mel export consumes raw
        // signed sample magnitudes and needs 480 samples of left context.
        const int Chunks = OnnxWakeVerifier.SampleBytes / 2 / Hop;
        const int Step = 8 * Bins, Window = Rows * Bins;
        var Audio = new float[Hop + 480];
        var Silence = OnnxWakeVerifier.Infer(Mel, Audio, [1, Audio.Length], Step, Run);
        // A single silence embedding supplies the missing history for every
        // classifier window. Keep 80 ms mel boundaries even when batching embeddings.
        var WindowsInput = new float[(Chunks + 1) * Window];
        for (var I = 0; I < Window; I++) WindowsInput[I] = Silence[I % Step] / 10 + 2;
        for (var Chunk = 0; Chunk < Chunks; Chunk++)
        {
            Audio.AsSpan(Hop, 480).CopyTo(Audio);
            for (var I = 0; I < Hop; I++)
                Audio[480 + I] = BinaryPrimitives.ReadInt16LittleEndian(Pcm[(2 * (Chunk * Hop + I))..]);
            var MelStep = OnnxWakeVerifier.Infer(Mel, Audio, [1, Audio.Length], Step, Run);
            var Next = WindowsInput.AsSpan((Chunk + 1) * Window, Window);
            WindowsInput.AsSpan(Chunk * Window + Step, Window - Step).CopyTo(Next);
            for (var I = 0; I < Step; I++) Next[Window - Step + I] = MelStep[I] / 10 + 2;
        }
        return OnnxWakeVerifier.Infer(Embedding, WindowsInput, [Chunks + 1, Rows, Bins, 1], (Chunks + 1) * Features, Run);
    }

    public void Dispose()
    {
        Embedding.Dispose();
        Mel.Dispose();
    }
}
