using System.Buffers.Binary;

namespace Assister.Voice;

// One detector per listening grant. The caller transfers ownership of
// each frame. A preview owns a separate copy of the pending utterance.
public sealed class LiveSpeechDetector(double Floor, LiveEchoReference? Reference, int EndQuietFrames = 11)
{
    private readonly Queue<byte[]> Lead = new();
    private readonly List<byte[]> Utterance = [];
    private int Voiced, Quiet, Consecutive, Strong, LowFrames;
    private int BeforePause;
    internal bool Paused => BeforePause >= 2 && Voiced - BeforePause >= 2;
    public bool Active => Utterance.Count != 0;
    public int QuietFrames => Quiet;
    private bool Previewed;

    // One optional check after 320 ms of quiet for a short interruption.
    // A resumed phrase still has all of its original frames.
    internal byte[][]? Preview()
    {
        if (Previewed || Quiet != 4 || !LikelySpeech || Voiced > 12) return null;
        Previewed = true;
        return Utterance.Select(Part => Part.ToArray()).ToArray();
    }

    // First-difference energy is small in low-frequency, vowel-like frames.
    // This is weak evidence for a hum, usable only for reversible gain changes.
    internal bool PossibleHum => Voiced is >= 5 and <= 11 && LowFrames >= 2;

    internal void RearmDuck() => LikelySpeech = false;

    public bool LikelySpeech { get; private set; }
    public int MatchedFrames { get; private set; }

    public byte[][]? Append(byte[] Pcm, bool DuringOutput, bool SkipStart, bool Transcribing)
    {
        if (DuringOutput && Reference?.Subtract16k(Pcm) == true) MatchedFrames++;
        double Power = 0, Difference = 0, Previous = 0;
        for (int I = 0; I < Pcm.Length; I += 2)
        {
            double Sample = BinaryPrimitives.ReadInt16LittleEndian(Pcm.AsSpan(I));
            Power += Sample * Sample;
            Difference += (Sample - Previous) * (Sample - Previous);
            Previous = Sample;
        }
        var Level = Math.Sqrt(Power / 1280);
        var Threshold = DuringOutput ? Math.Max(1050, Floor * 2) : Floor;
        var Loud = Level >= Threshold;
        if (!Active)
        {
            Lead.Enqueue(Pcm);
            if (Lead.Count > 5) Array.Clear(Lead.Dequeue());
            if (!Loud || SkipStart) return null;
            while (Lead.TryDequeue(out var Part)) Utterance.Add(Part);
        }
        else Utterance.Add(Pcm);
        if (Loud)
        {
            // Count only an interior pause with speech on both sides. Keep
            // every frame, including the softer syllables below threshold.
            if (Quiet >= 3 && Voiced >= 2 && BeforePause == 0) BeforePause = Voiced;
            // Duck on 160 ms of strong residual speech, or 320 ms of
            // sustained quieter speech. Keep short words for ASR either way.
            Consecutive++;
            Strong = Level >= Threshold * 1.5 ? Strong + 1 : 0;
            if (Strong >= 2 || Consecutive >= 4 || !DuringOutput && Voiced > 0) LikelySpeech = true;
            Quiet = 0;
            Voiced++;
            if (Difference < Power * 0.06) LowFrames++;
        }
        else
        {
            Quiet++;
            Strong = Consecutive = 0;
        }
        if (Utterance.Count > 200) throw new InvalidDataException("Incomplete utterance.");
        if (Quiet < EndQuietFrames || Transcribing) return null;
        var Complete = Voiced >= 2 ? Utterance.ToArray() : null;
        if (Complete != null) Utterance.Clear();
        Clear();
        return Complete;
    }

    public void Clear()
    {
        foreach (var Part in Utterance) Array.Clear(Part);
        while (Lead.TryDequeue(out var Part)) Array.Clear(Part);
        Utterance.Clear();
        Quiet = Voiced = Strong = Consecutive = LowFrames = BeforePause = 0;
        LikelySpeech = false;
        Previewed = false;
    }
}
