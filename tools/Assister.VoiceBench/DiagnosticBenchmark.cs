using System.Diagnostics;
using System.Text.Json;
using Assister.Diagnostics;
using Microsoft.Extensions.Configuration;

internal static class DiagnosticBenchmark
{
    public static async Task RunAsync()
    {
        var DirectoryName = Directory.CreateTempSubdirectory("assister-profile-");
        try
        {
            using var Runs = new RunStore(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Assister:DataPath"] = DirectoryName.FullName }).Build());
            double Turn()
            {
                var Started = Stopwatch.GetTimestamp();
                using (var Run = RunTracing.BeginRun(Runs, "profile", Text: "Simulated request"))
                {
                    using var Stage = RunTracing.Start("TTS", "Simulated synthesis");
                    Stage.Complete();
                    Run.Complete("succeeded");
                }
                return Stopwatch.GetElapsedTime(Started).TotalMilliseconds;
            }
            for (var Index = 0; Index < 1000; Index++) Turn();
            var Quiet = Enumerable.Range(0, 100).Select(_ => Turn()).ToArray();
            using var Barrier = new Barrier(3);
            var Readers = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
            {
                Barrier.SignalAndWait();
                var Times = new List<double>();
                for (var Index = 0; Index < 40; Index++)
                {
                    var Start = Stopwatch.GetTimestamp();
                    if (Runs.Snapshot().Count != 1000) throw new InvalidDataException();
                    Times.Add(Stopwatch.GetElapsedTime(Start).TotalMilliseconds);
                    await Task.Delay(5);
                }
                return Times;
            })).ToArray();
            Barrier.SignalAndWait();
            var Busy = new List<double>();
            while (Readers.Any(R => !R.IsCompleted) || Busy.Count < 100)
            {
                Busy.Add(Turn());
                await Task.Delay(2);
            }
            static object Summary(IEnumerable<double> Values)
            {
                var Sorted = Values.Order().ToArray();
                double P(double F) => Math.Round(Sorted[(int)Math.Ceiling(Sorted.Length * F) - 1], 3);
                return new { count = Sorted.Length, medianMs = P(.5), p95Ms = P(.95), maxMs = P(1) };
            }
            Console.WriteLine(JsonSerializer.Serialize(new { scope = "Synthetic SQLite trace calls including lock waits, 1000 retained summaries, two polling readers",
                idleTurn = Summary(Quiet), loadedTurn = Summary(Busy), dashboard = Summary((await Task.WhenAll(Readers)).SelectMany(T => T)) }));
        }
        finally
        {
            var DbPath = Path.Combine(DirectoryName.FullName, "diagnostics.db");
            using var Db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = DbPath }.ToString());
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(Db);
            DirectoryName.Delete(true);
        }
    }
}
