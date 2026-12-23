using Assister.Voice;
using System.Buffers.Binary;

namespace Assister.Tests;

public sealed class LiveSpeechDetectorTests
{
    private const int Frame = 1280;

    [Theory]
    [InlineData(1200, 4)]
    [InlineData(2000, 2)]
    public void DuckNeedsSustainedResidualSpeech(int Level, int Frames)
    {
        var Detector = new LiveSpeechDetector(180, null);
        for (var I = 1; I <= Frames; I++)
        {
            Detector.Append(Microphone(_ => Level), true, false, false);
            Assert.Equal(I == Frames, Detector.LikelySpeech);
        }
        Detector.Clear();
        Assert.False(Detector.LikelySpeech);
    }

    [Fact]
    public void SeparatedPeaksDoNotDuckButRecognitionStillGetsTheWholeWord()
    {
        var Detector = new LiveSpeechDetector(180, null);
        byte[][]? Audio = null;
        for (int I = 0; I < 16; I++)
        {
            Audio = Detector.Append(Microphone(_ => I is 0 or 4 ? 2100 : 0), true, false, false);
            Assert.False(Detector.LikelySpeech);
        }
        Assert.NotNull(Audio);
        Assert.Equal(16, Audio.Length);
    }

    [Fact]
    public void MultipleEarlyReflectionsDoNotTriggerSpeech()
    {
        var Reference = new LiveEchoReference();
        var Detector = new LiveSpeechDetector(180, Reference);
        var Reply = Noise(Frame * 8, 42);
        Reference.Append48k(Reply, true);
        for (var N = 0; N < 8; N++)
        {
            var Start = N * Frame;
            var Pcm = Microphone(I => Read(Reply, Start + I) + Read(Reply, Start + I - 68) / 2
                - Read(Reply, Start + I - 147) / 3 + Read(Reply, Start + I - 245) / 4);
            Assert.Null(Detector.Append(Pcm, true, false, false));
            Assert.False(Detector.Active);
        }
    }

    [Theory]
    [InlineData(1, 4711)]
    [InlineData(-1, 237)]
    public void DelayedEchoDoesNotDuckOrStartRecognitionAcrossPacketAndRingBoundaries(int Sign, int Delay)
    {
        var Reference = new LiveEchoReference();
        var Detector = new LiveSpeechDetector(180, Reference);
        var Reply = Noise(31 * Frame + 601, 41);
        var Sent = 0;
        for (int At = 0; At < Reply.Length / 6 + Delay + Frame * 12; At += Frame)
        {
            while (Sent < Reply.Length && Sent < (At + Frame) * 6)
            {
                var Count = Math.Min(4096, Reply.Length - Sent);
                Reference.Append48k(Reply.AsSpan(Sent, Count), Sent == 0);
                Sent += Count;
            }
            var Pcm = Microphone(I => Sign * (Read(Reply, At + I - Delay) / 2 + Read(Reply, At + I - Delay - 91) / 12));
            Assert.Null(Detector.Append(Pcm, true, false, false));
            Assert.False(Detector.LikelySpeech);
        }
        Assert.InRange(Detector.MatchedFrames, 31, 33);
        Assert.False(Detector.Active);
    }

    [Fact]
    public void OverlapRetainsOpeningAndBothSidesOfAPauseInOneUtterance()
    {
        var Reference = new LiveEchoReference();
        var Detector = new LiveSpeechDetector(180, Reference);
        var Reply = Noise(Frame * 30, 5);
        var Speaker = Noise(Frame * 30, 73);
        byte[][]? Result = null;
        for (int N = 0; N < 28; N++)
        {
            var Start = N * Frame;
            Reference.Append48k(Reply.AsSpan(Start * 6, Frame * 6), N == 0);
            var Talking = N is 4 or 5 or 14 or 15 or 16;
            var Pcm = Microphone(I => Read(Reply, Start + I) + (Talking ? Read(Speaker, Start + I) / 2 : 0));
            Result = Detector.Append(Pcm, true, false, false);
            if (N < 27) Assert.Null(Result);
            if (N is >= 5 and <= 16) Assert.True(Detector.LikelySpeech);
        }
        Assert.NotNull(Result);
        Assert.Equal(28, Result.Length);
        foreach (var N in new[] { 4, 5, 14, 15, 16 })
        {
            double Error = 0;
            for (var I = 0; I < Frame; I++)
            {
                var Difference = BinaryPrimitives.ReadInt16LittleEndian(Result[N].AsSpan(2 * I))
                    - Read(Speaker, N * Frame + I) / 2;
                Error += (double)Difference * Difference;
            }
            Assert.True(Math.Sqrt(Error / Frame) < 350);
        }
    }

    [Fact]
    public void IndependentSpeechIsUnchangedAndRetiredAudioCannotMatch()
    {
        var First = Noise(Frame, 7);
        var Echo = Microphone(I => Read(First, I));
        var Reference = new LiveEchoReference();
        Reference.Append48k(First, true);
        var Copy = Echo.ToArray();
        Assert.True(Reference.Subtract16k(Copy));
        Assert.All(Copy, Value => Assert.Equal(0, Value));
        Reference.Append48k(Noise(18000, 19), true);
        Assert.False(Reference.Subtract16k(Copy = Echo.ToArray()));
        Assert.Equal(Echo, Copy);
    }

    [Fact]
    public void ClearingCaptureErasesLeadAndPendingSpeech()
    {
        var Detector = new LiveSpeechDetector(180, null);
        var Lead = Microphone(_ => 10);
        var Speech = Microphone(_ => 1600);
        Detector.Append(Lead, false, false, false);
        Detector.Append(Speech, false, false, false);
        Detector.Clear();
        Assert.False(Detector.Active);
        Assert.All(Lead.Concat(Speech), Value => Assert.Equal(0, Value));
    }

    private static byte[] Noise(int Samples, int Seed)
    {
        var Random = new Random(Seed);
        var Bytes = new byte[Samples * 6];
        for (var I = 0; I < Bytes.Length; I += 2)
            BinaryPrimitives.WriteInt16LittleEndian(Bytes.AsSpan(I), (short)Random.Next(-11000, 11000));
        return Bytes;
    }

    private static int Read(byte[] Output, int I) => I < 0 || I * 6 >= Output.Length
        ? 0 : BinaryPrimitives.ReadInt16LittleEndian(Output.AsSpan(I * 6));

    private static byte[] Microphone(Func<int, int> Sample)
    {
        var Pcm = new byte[Frame * 2];
        for (var I = 0; I < Frame; I++)
            BinaryPrimitives.WriteInt16LittleEndian(Pcm.AsSpan(I * 2), (short)Sample(I));
        return Pcm;
    }
}
