using System;
using System.Runtime.InteropServices;

// Match distinct portions of the known forecast in a short, volatile room
// reference. Report the inferred origin for each section. Agreement matters:
// a best match alone cannot distinguish speech from an unrelated recording.
public static class OfficeMatch
{
    public static string[] Measure(byte[] Room, int Length, byte[] Forecast)
    {
        var Input = MemoryMarshal.Cast<byte, short>(Room.AsSpan(0, Length));
        var Reference = MemoryMarshal.Cast<byte, short>(Forecast.AsSpan());
        var Parts = Reference.Length / 8000;
        var Lines = new string[Parts + 1];
        int Start = -1;
        for (var Part = 0; Part < Parts; Part++)
        {
            var Segment = Reference.Slice(Part * 8000, 8000);
            double Best = 0;
            var Offset = -1;
            for (var At = 0; At <= Input.Length - Segment.Length; At++)
            {
                double Dot = 0, A = 0, B = 0;
                for (var I = 0; I < Segment.Length; I += 8)
                {
                    double X = Input[At + I], Y = Segment[I];
                    Dot += X * Y;
                    A += X * X;
                    B += Y * Y;
                }
                var Score = Math.Abs(Dot) / Math.Sqrt(A * B);
                if (Score > Best) { Best = Score; Offset = At; }
            }
            Lines[Part] = $"forecast {Part * 500}ms origin={Offset / 16.0 - Part * 500:F1}ms correlation={Best:F3}";
            if (Part == 0 && Best > 0.25) Start = Offset;
        }
        Lines[Parts] = "No reliable first-section match";
        if (Start >= 0 && Input.Length >= Start + 2400 * 16)
        {
            var Levels = new int[28];
            for (var I = 0; I < Levels.Length; I++)
            {
                double Energy = 0;
                foreach (double Value in Input.Slice(Start + 16000 + I * 800, 800)) Energy += Value * Value;
                Levels[I] = (int)Math.Sqrt(Energy / 800);
            }
            Lines[Parts] = "Room RMS from +1000 ms in 50 ms windows " + string.Join(" ", Levels);
        }
        return Lines;
    }
}
