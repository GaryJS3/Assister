using System.Buffers.Binary;
using System.Numerics;

namespace Assister.Voice;

// Residual echo after device AEC. Only the sender's PCM goes into history.
// An offset here describes correlation, never proof of rendered playback.
public sealed class LiveEchoReference
{
    private const int Frame = 1280; // 80 ms at 16 kHz
    private readonly float[] History = new float[16000];
    private readonly float[] Snapshot = new float[16000 + Frame];
    private int Next;
    private int Phase;
    private long Written;
    private long? Predicted;

    // Follow the packet writer, including partial final periods. Preserve
    // decimation phase across packets (2048 isn't divisible by three).
    public void Append48k(ReadOnlySpan<byte> Pcm, bool First)
    {
        lock (History)
        {
            if (First) Phase = 0;
            for (var I = 0; I < Pcm.Length; I += 2)
            {
                if (Phase == 0)
                {
                    History[Next] = BinaryPrimitives.ReadInt16LittleEndian(Pcm[I..]);
                    Next = (Next + 1) % History.Length;
                    Written++;
                }
                Phase = (Phase + 1) % 3;
            }
        }
    }

    // Single microphone consumer. Search outside the writer lock. The
    // zero tail covers the last packet ending part way through a frame.
    public bool Subtract16k(Span<byte> Pcm)
    {
        if (Pcm.Length != Frame * 2) throw new ArgumentException("Expected 80 ms mono PCM16.");
        long Origin;
        lock (History)
        {
            Origin = Written - History.Length;
            History.AsSpan(Next).CopyTo(Snapshot);
            History.AsSpan(0, Next).CopyTo(Snapshot.AsSpan(History.Length - Next));
        }
        Span<float> Input = stackalloc float[Frame];
        for (var I = 0; I < Frame; I++)
            Input[I] = BinaryPrimitives.ReadInt16LittleEndian(Pcm[(2 * I)..]);
        // During double talk the louder voice can mask the echo. At the
        // previously established delay, allow a weaker correlation. If the
        // delay slips, require stronger evidence to acquire it again.
        var Position = Predicted - Origin;
        // Allow two samples of drift between the microphone and speaker
        // clocks without weakening the full-window acquisition threshold.
        var Offset = Position is >= 0 and < 16000
            ? SubtractMatch(Input, Math.Max(0, (int)Position - 2), Math.Min(History.Length, (int)Position + 3), 0.04) : -1;
        if (Offset < 0) Offset = SubtractMatch(Input, 0, History.Length, 0.25);
        Predicted = Offset < 0 ? null : Origin + Offset + Frame;
        if (Offset < 0) return false;
        // Fit a bounded set of early reflections. Each must explain at
        // least a quarter of the remaining signal within the same 20 ms.
        for (int Path = 0; Path < 3; Path++)
            if (SubtractMatch(Input, Math.Max(0, Offset - 320), Math.Min(History.Length, Offset + 321), 0.25) < 0)
                break;
        for (var I = 0; I < Frame; I++)
            BinaryPrimitives.WriteInt16LittleEndian(Pcm[(2 * I)..],
                (short)Math.Clamp(MathF.Round(Input[I]), short.MinValue, short.MaxValue));
        return true;
    }

    private int SubtractMatch(Span<float> Input, int Start, int End, double Fraction)
    {
        // Least squares fit with either polarity. Keep the residual for
        // both speech detection and recognition during overlap.
        double Best = Dot(Input, Input) * Fraction;
        if (Best == 0) return -1;
        double Power = 0;
        for (var I = 0; I < Frame; I++) Power += Square(Snapshot[Start + I]);
        var Offset = -1;
        float Gain = 0;
        for (var At = Start; At < End; At++)
        {
            if (Power >= Frame * 4)
            {
                double Product = Dot(Input, Snapshot.AsSpan(At, Frame));
                var Explained = Product * Product / Power;
                if (Explained > Best)
                {
                    Best = Explained;
                    Gain = (float)(Product / Power);
                    Offset = At;
                }
            }
            Power += Square(Snapshot[At + Frame]) - Square(Snapshot[At]);
        }
        if (Offset < 0) return -1;
        for (var I = 0; I < Frame; I++) Input[I] -= Gain * Snapshot[Offset + I];
        return Offset;

        static double Square(double Value) => Value * Value;
    }

    private static float Dot(ReadOnlySpan<float> X, ReadOnlySpan<float> Y)
    {
        var Sum = Vector<float>.Zero;
        for (var I = 0; I < Frame; I += Vector<float>.Count)
            Sum += new Vector<float>(X[I..]) * new Vector<float>(Y[I..]);
        return Vector.Sum(Sum);
    }
}
