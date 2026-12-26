using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Assister.Contracts;
using Assister.Intents;
using Assister.Speech.Wyoming;
using Assister.Voice;

// Only instantiate recognition and classification. An accepted command cannot
// reach the coordinator, model, device or any persistent application database.
internal static class CommandReplay
{
    private sealed record Trial(string Name, string Expected, string? Text = null, string? Wave = null,
        bool Overlap = false, string? Target = null, int? Percent = null, string? Area = null, string? Previous = null);
    private sealed record Row(string Name, string Route, bool Passed, double? RecognitionMs, double ClassificationMs);

    public static async Task<int> RunAsync(string[] Args)
    {
        if (Args.Length is not (2 or 3 or 5)) throw new ArgumentException("--commands manifest.json [samples [wyoming-host port]]");
        var PathName = Path.GetFullPath(Args[1]);
        var Trials = JsonSerializer.Deserialize<Trial[]>(await File.ReadAllTextAsync(PathName), JsonSerializerOptions.Web);
        var Count = Args.Length > 2 ? int.Parse(Args[2]) : 1;
        if (Trials is not { Length: > 0 and <= 500 } || Count is < 1 or > 100 ||
            Trials.Any(T => T == null || string.IsNullOrWhiteSpace(T.Name) || string.IsNullOrWhiteSpace(T.Expected)
                || (T.Text is null) == (T.Wave is null) || T.Wave != null && Args.Length != 5) ||
            Trials.DistinctBy(T => T.Name).Count() != Trials.Length)
            throw new ArgumentException("Supply uniquely named cases with text or a WAV. WAV cases require an explicit Wyoming server.");
        var Provider = Args.Length == 5 ? new WyomingSpeechToTextProvider(new(Args[3], int.Parse(Args[4]), 15)) : null;
        var Classifier = new IntentClassifier();
        var Sensors = new LiveHistorySettings(TimeZoneInfo.Utc, "sensor.outside", "sensor.solar", "sensor.room");
        var Rows = new List<Row>();
        for (var Sample = 0; Sample < Count; Sample++)
        foreach (var Trial in Trials)
        {
            string Transcript = Trial.Text ?? "";
            double? Recognition = null;
            if (Trial.Wave != null)
            {
                var Clip = Path.GetFullPath(Trial.Wave, Path.GetDirectoryName(PathName)!);
                if (new FileInfo(Clip).Length is < 45 or > 2000000) throw new InvalidDataException("Invalid clip size.");
                var Pcm = SttBenchmark.ReadPcm(await File.ReadAllBytesAsync(Clip));
                using var Limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var Started = Stopwatch.GetTimestamp();
                Transcript = (await Provider!.TranscribeAsync(Blocks(Pcm, Limit.Token), new("en"), Limit.Token)).Text;
                Recognition = Stopwatch.GetElapsedTime(Started).TotalMilliseconds;
            }
            var Begin = Stopwatch.GetTimestamp();
            var (Intent, Message) = LiveSessionRules.AssistantIntent(Transcript, Trial.Overlap);
            if (Trial.Area != null && Intent == LiveIntent.Request)
            {
                Message = LiveHistoryQuery.FollowUp(Trial.Previous, Message) ?? Message;
                if (Sensors.CurrentTemperature(new(Message, Area: Trial.Area)) is { } Read)
                    Message = $"What is the state of {Read.Sensor}?";
            }
            var Decision = Intent is LiveIntent.Request or LiveIntent.Correct ? await Classifier.MatchAsync(Message, default) : null;
            var Match = Decision?.Match;
            var Route = Match?.Definition.Id ?? Decision?.Status ?? Intent.ToString();
            var Passed = Route == Trial.Expected && (Trial.Target is null || Trial.Target == Match?.Intent?.Target)
                && (Trial.Percent is null || Trial.Percent == (Match?.Intent?.BrightnessPercent ?? Match?.Intent?.SpeedPercent));
            Rows.Add(new(Trial.Name, Route, Passed, Recognition, Stopwatch.GetElapsedTime(Begin).TotalMilliseconds));
        }
        static object Metrics(IEnumerable<double> Values)
        {
            var Times = Values.Order().ToArray();
            double? P(double Fraction) => Times.Length == 0 ? null : Math.Round(Times[(int)Math.Ceiling(Fraction * Times.Length) - 1], 3);
            return new { count = Times.Length, medianMs = P(.5), p95Ms = P(.95) };
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            scope = "Office admission and built-in intent matching only. Unpaced recognition includes network. Cold start included.",
            passed = Rows.Count(R => R.Passed), failed = Rows.Count(R => !R.Passed),
            recognition = Metrics(Rows.Where(R => R.RecognitionMs.HasValue).Select(R => R.RecognitionMs!.Value)),
            classification = Metrics(Rows.Select(R => R.ClassificationMs)),
            cases = Rows.GroupBy(R => R.Name).Select(G => new { name = G.Key, passed = G.All(R => R.Passed),
                routes = G.Select(R => R.Route).Distinct(), timing = Metrics(G.Select(R => R.ClassificationMs)) })
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return Rows.All(R => R.Passed) ? 0 : 1;
    }

    private static async IAsyncEnumerable<AudioChunk> Blocks(byte[] Pcm, [EnumeratorCancellation] CancellationToken Token)
    {
        await Task.CompletedTask;
        for (int Offset = 0; Offset < Pcm.Length; Offset += 3200)
        {
            Token.ThrowIfCancellationRequested();
            yield return new(Pcm.AsMemory(Offset, Math.Min(3200, Pcm.Length - Offset)), 16000, 2, 1);
        }
    }
}
