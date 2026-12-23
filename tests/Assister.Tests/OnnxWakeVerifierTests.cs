using Assister.Voice;
using Microsoft.ML.OnnxRuntime;

namespace Assister.Tests;

public sealed class OnnxWakeVerifierTests
{
    [Fact]
    public void HybridOnlyDefersScoresStrictlyBetweenTheCutoffs()
    {
        Assert.Equal("reject", WakeVerification.HybridRoute(0));
        Assert.Equal("reject", WakeVerification.HybridRoute(0.1f));
        Assert.Equal("whisper", WakeVerification.HybridRoute(MathF.BitIncrement(0.1f)));
        Assert.Equal("whisper", WakeVerification.HybridRoute(MathF.BitDecrement(0.99f)));
        Assert.Equal("match", WakeVerification.HybridRoute(0.99f));
        Assert.Equal("match", WakeVerification.HybridRoute(0.9f, 0.9f));
        Assert.Equal("whisper", WakeVerification.HybridRoute(0.9f));
        foreach (var Invalid in new[] { float.NaN, 0.4f, 1.1f })
            Assert.Throws<ArgumentOutOfRangeException>(() => WakeVerification.HybridRoute(1, Invalid));
        Assert.Equal("match", WakeVerification.HybridRoute(1));
        foreach (var Score in new[] { float.NaN, float.PositiveInfinity, -0.01f, 1.01f })
            Assert.Throws<InvalidDataException>(() => WakeVerification.HybridRoute(Score));
    }

    [Fact]
    public void BundledIndependentClassifierAcceptsPooledFeaturesAndReturnsOneProbability()
    {
        using var Model = new InferenceSession(OnnxWakeVerifier.BundledModel);
        using var Input = OrtValue.CreateTensorValueFromMemory(new float[WakeEmbeddingExtractor.PooledSize], [1, 288]);
        using var Run = new RunOptions();
        using var Output = Model.Run(Run, Model.InputNames, new[] { Input }, Model.OutputNames);
        var Score = Assert.Single(Output.Single().GetTensorDataAsSpan<float>().ToArray());
        Assert.True(float.IsFinite(Score));
        Assert.InRange(Score, 0f, 1f);
        Assert.Equal("match", OnnxWakeVerifier.Decide(0.5f, OnnxWakeVerifier.IndependentThreshold));
        Assert.Equal("reject", OnnxWakeVerifier.Decide(MathF.BitDecrement(0.5f), OnnxWakeVerifier.IndependentThreshold));
        Assert.Equal("reject", OnnxWakeVerifier.Decide(0.5f));
    }

    [Fact]
    public void OnlyCompleteCandidateWindowsAreAccepted()
    {
        OnnxWakeVerifier.Validate(new byte[51200], default);
        foreach (var Size in new[] { 0, 51199, 51201, 102400 })
            Assert.Throws<InvalidDataException>(() => OnnxWakeVerifier.Validate(new byte[Size], default));
        Assert.Throws<OperationCanceledException>(() => OnnxWakeVerifier.Validate(new byte[51200], new(true)));
    }

    [Fact]
    public void ScoresUseInclusiveOfficeThresholdAndFailClosedOnInvalidOutput()
    {
        Assert.Equal("reject", OnnxWakeVerifier.Decide(MathF.BitDecrement(0.975f)));
        Assert.Equal("match", OnnxWakeVerifier.Decide(0.975f));
        Assert.Equal("match", OnnxWakeVerifier.Decide(1));
        foreach (var Value in new[] { float.NaN, float.PositiveInfinity, -0.1f, 1.01f })
            Assert.Throws<InvalidDataException>(() => OnnxWakeVerifier.Decide(Value));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void InvalidWorkerCountsFailBeforeLoadingModels(int Threads)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new OnnxWakeVerifier("unused", Threads));
    }
}
