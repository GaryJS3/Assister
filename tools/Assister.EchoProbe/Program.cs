using Assister.Satellites;
using System.Text.Json;

if (args is ["stop-report", ..])
{
    if (args.Length < 4 || !int.TryParse(args[1], out var OffsetMs))
        throw new ArgumentException("Usage: stop-report <controller-minus-PC-ms> <short-unix-journal> <verbose-trial-log> [...]");
    Console.WriteLine("Session,Outcome,RingFrames,RoomDbfs,RoomAboveThreshold,PromptToDecisionMs,DecisionToCloseMs,DecisionToQuietMs");
    foreach (var Row in OfficeStopReport.Measure(OffsetMs, File.ReadLines(args[2]), args.Skip(3).Select(File.ReadAllText)))
        Console.WriteLine(Row);
    return;
}

if (args is ["wake-report", var History])
{
    var Counts = new SortedDictionary<string, int>();
    var Recent = new Queue<string>();
    int Skipped = 0;
    foreach (var Line in File.ReadLines(History))
    {
        try
        {
            using var Document = JsonDocument.Parse(Line);
            var Row = Document.RootElement;
            var Outcome = Row.GetProperty("Outcome").GetString() ?? "unknown";
            if (Outcome == "false_positive")
            {
                Recent.Enqueue($"{Row.GetProperty("Started").GetDateTimeOffset():u} " +
                    $"session={Row.GetProperty("Session")} score={Row.GetProperty("Score")} " +
                    $"independent={Row.GetProperty("Independent")} fallback={Row.GetProperty("Fallback")}");
                if (Recent.Count > 10) Recent.Dequeue();
            }
            Counts[Outcome] = Counts.GetValueOrDefault(Outcome) + 1;
        }
        catch (Exception Error) when (Error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            Skipped++;
        }
    }
    Console.WriteLine($"Completed sessions={Counts.Values.Sum()} reported false positives={Counts.GetValueOrDefault("false_positive")} skipped rows={Skipped}");
    foreach (var Pair in Counts) Console.WriteLine($"{Pair.Key} {Pair.Value}");
    foreach (var Entry in Recent) Console.WriteLine(Entry);
    return;
}

if (args is ["train", var Models, var Corpus, var Destination])
{
    WakeTraining.Train(Models, Corpus, Destination);
    return;
}

if (args is ["duplex-replay", var Server])
{
    await DuplexReplay.RunAsync(Server);
    return;
}

if (args is ["synthesize", var Host, var Output])
{
    await WakeCorpus.CreateAsync(Host, Output);
    return;
}

if (args is ["benchmark" or "benchmark-hybrid", ..])
{
    await WakeBenchmark.RunAsync(args);
    return;
}

// No local database, legacy controller or admin UI. Only the explicit
// Assistant mode can forward a verified turn to the local Assister service.
var Builder = WebApplication.CreateBuilder(args);
if (!Builder.Configuration.GetValue<bool>("NativeEcho:Enabled"))
    throw new InvalidOperationException("Explicitly enable NativeEcho before starting the bench.");
if (Builder.Configuration.GetValue<bool>("NativeEcho:Assistant"))
    Assister.Voice.LiveAssistantCoordinator.Register(Builder.Services, Builder.Configuration.GetSection("NativeEcho"));
else if (Builder.Configuration.GetValue<bool>("NativeEcho:ConversationPilot"))
    Builder.Services.AddScoped<Assister.Voice.ILivePilotCoordinator, OfficeSimulator>();
var App = Builder.Build();
if (Builder.Configuration["NativeEcho:DuplexFixture"] != null)
    App.Logger.LogInformation("Scripted duplex bench enabled. Household feedback is disabled.");
// Release the single control owner promptly after an abrupt device reboot.
App.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(10),
    KeepAliveTimeout = TimeSpan.FromSeconds(10)
});
App.MapNativeEchoProbe();
await App.RunAsync();
