using System.Buffers.Binary;
using Assister.Voice;

namespace Assister.Tests;

// Audio time advances in 20 ms frames. Classifier callbacks can arrive after
// a later frame even when a provider ignores cancellation. No model or device.
public sealed class VoiceReplayTests
{
    private sealed record Score(int DelayMs, double Probability);
    private sealed record Observation(int AtMs, string Event);

    private static List<Observation> Replay(AdaptiveTurnOptions Options, Score[] Scores, params int[] Segments)
    {
        var Detector = new AdaptiveTurnState(Options);
        var Pending = new List<(int Due, long Revision, double Probability)>();
        var Events = new List<Observation>();
        var Silence = new byte[640];
        var Speech = new byte[640];
        for (var I = 0; I < 320; I++)
            BinaryPrimitives.WriteInt16LittleEndian(Speech.AsSpan(I * 2), (short)(I % 2 == 0 ? 1600 : -1600));

        // Positive durations represent speech, negative durations represent quiet.
        var Index = 0;
        foreach (var Segment in Segments)
        {
            Assert.Equal(0, Segment % 20);
            for (var Elapsed = 0; Elapsed < Math.Abs(Segment); Elapsed += 20)
            {
                Detector.Observe(Segment > 0 ? Speech : Silence);
                var Now = Detector.DurationMs;
                if (Detector.ShouldScore)
                {
                    var Snapshot = Detector.BeginScore();
                    Events.Add(new(Now, "candidate"));
                    if (Index < Scores.Length)
                    {
                        var Score = Scores[Index++];
                        Pending.Add((Now + Score.DelayMs, Snapshot.Revision, Score.Probability));
                    }
                }
                foreach (var Result in Pending.Where(Item => Item.Due <= Now).ToArray())
                {
                    Events.Add(new(Now, Detector.Apply(Result.Revision, Result.Probability) ? "accepted" : "stale"));
                    Pending.Remove(Result);
                }
                if (Detector.Decision is { } Decision)
                {
                    Events.Add(new(Now, Decision));
                    return Events;
                }
            }
        }
        return Events;
    }

    [Fact]
    public void ResumedSpeechInvalidatesDelayedCompletion()
    {
        var Events = Replay(new(), [new(400, .99), new(100, .01)], -200, 400, -500, 400, -2000);
        Assert.Equal(new Observation[] {
            new(900, "candidate"), new(1300, "stale"), new(1800, "candidate"),
            new(1900, "accepted"), new(3100, "incomplete-timeout")
        }, Events);
    }

    [Theory]
    [InlineData(900, 1500)]
    [InlineData(950, 1560)]
    public void MissingProviderUsesFirstCompleteFrameAtDeadline(int Quiet, int Expected)
    {
        var Events = Replay(new(FallbackQuietMs: Quiet), [], -200, 400, -1500);
        Assert.Equal(new Observation(Expected, "silence-fallback"), Events.Last());
    }

    [Fact]
    public void EarlyPositiveCanCutOffAContinuationUnderCurrentActivePolicy()
    {
        var Events = Replay(new(), [new(100, .99)], -200, 400, -500, 400, -1000);
        Assert.Equal(new Observation(1000, "semantic-complete"), Events.Last());
    }
}
