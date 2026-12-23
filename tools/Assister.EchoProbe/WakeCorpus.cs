using Assister.Speech.Wyoming;
using System.Buffers.Binary;

internal static class WakeCorpus
{
    // Keep the Office Microsoft voices entirely outside training. Reserve the
    // last two Piper speakers for a second, voice-disjoint evaluation.
    private static readonly string[] Train = ["en_US-lessac-medium", "en_US-amy-medium", "en_US-ryan-medium",
        "en_GB-alan-medium", "en_GB-alba-medium", "en_US-joe-medium", "en_US-kristin-medium",
        "en_GB-jenny_dioco-medium", "en_US-hfc_male-medium", "en_US-ljspeech-medium"];
    private static readonly string[] HeldOut = ["en_US-bryce-medium", "en_GB-cori-medium"];
    private static readonly string[] Positive = ["Hey Jarvis", "Hey, Jarvis!", "Hey Jarvis turn on the light",
        "Hey Jarvis what time is it", "Hey Jarvis please stop", "Hey Jarvis."];
    private static readonly string[] Negative = ["Hey jar", "Hey, jar!", "Hey John", "Hey Charlie", "Hey Travis",
        "Hey harvest", "Hey judge", "Hey James", "Hey service", "Hey Java", "Hey Jordan", "Hey Javis",
        "A jar of jam", "Hey Alexa", "Turn on the light", "Where is it", "Hey", "Jar of ice"];

    public static async Task CreateAsync(string Host, string Root)
    {
        var Piper = new WyomingTextToSpeechProvider(new(Host, 10200, 30));
        foreach (var Voice in Train.Concat(HeldOut))
        {
            var Folder = Directory.CreateDirectory(Path.Combine(Root, HeldOut.Contains(Voice) ? "heldout" : "train"));
            foreach (var (Phrases, Label) in new[] { (Positive, "yes"), (Negative, "no") })
            for (var I = 0; I < Phrases.Length; I++)
            {
                var FileName = Path.Combine(Folder.FullName, $"{Label}-{Voice}-{I:D2}.pcm");
                if (File.Exists(FileName) && new FileInfo(FileName).Length == 51200) continue;
                using var Audio = new MemoryStream();
                var Rate = 0;
                await foreach (var Chunk in Piper.SynthesizeAsync(Phrases[I], new(Voice), default))
                {
                    if (Chunk.SampleWidth != 2 || Chunk.Channels != 1 || Rate != 0 && Rate != Chunk.SampleRate)
                        throw new InvalidDataException("Expected mono PCM16.");
                    Rate = Chunk.SampleRate;
                    Audio.Write(Chunk.Pcm.Span);
                }
                var Pcm = Resample(Audio.ToArray(), Rate / 16000.0);
                if (Pcm.All(B => B == 0)) throw new InvalidDataException("Empty Piper response.");
                File.WriteAllBytes(FileName, Pcm);
            }
            Console.WriteLine($"Completed {Voice}");
        }
    }

    public static byte[] Resample(byte[] Input, double Step, int Delay = 0, double Gain = 1)
    {
        var Result = new byte[51200];
        for (var I = Delay; I < Result.Length / 2; I++)
        {
            var Position = (I - Delay) * Step;
            var Index = (int)Position;
            if ((Index + 1) * 2 >= Input.Length) break;
            var A = BinaryPrimitives.ReadInt16LittleEndian(Input.AsSpan(Index * 2));
            var B = BinaryPrimitives.ReadInt16LittleEndian(Input.AsSpan(Index * 2 + 2));
            var Value = Gain * (A + (B - A) * (Position - Index));
            BinaryPrimitives.WriteInt16LittleEndian(Result.AsSpan(I * 2), (short)Math.Clamp(Value, short.MinValue, short.MaxValue));
        }
        return Result;
    }
}
