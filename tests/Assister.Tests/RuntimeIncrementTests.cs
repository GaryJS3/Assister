using Assister.Intents;
using Assister.Interactions;
using Assister.Persistence;
using Assister.Satellites;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Assister.Tests;

public sealed class RuntimeIncrementTests
{
    [Fact]
    public async Task PublishedCatalogIsSharedUntilCommittedEditAndCannotBePoisonedByReaders()
    {
        await using var Db = new AssisterDbContext(new DbContextOptionsBuilder<AssisterDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await Db.Database.OpenConnectionAsync();
        await Db.Database.MigrateAsync();
        var Cache = new IntentCatalogCache();
        var Registry = IntentActionRegistry.Default;
        var Store = new IntentStore(Db, Registry, Cache);
        var Engine = new IntentEngine(Store, new(), Registry);
        var First = await Store.SnapshotAsync(default);
        var Other = new IntentStore(Db, Registry, Cache);
        Assert.Same(First, await Other.SnapshotAsync(default));
        var Definition = new IntentDefinition("lights", "Lights", "home-assistant.turn-on", true, ["enable {target:light}"]);
        await Other.SaveAsync(Definition, default);
        var Second = await Store.SnapshotAsync(default);
        Assert.NotSame(First, Second);
        var Match = (await Engine.MatchAsync("enable lamp", default)).Match!;
        Match.Definition.Patterns[0] = "changed";
        Assert.Equal("lamp", (await Engine.MatchAsync("enable lamp", default)).Match!.Intent!.Target);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => Store.SaveAsync(Definition, default));
        Assert.Same(Second, await Other.SnapshotAsync(default));
        await Store.SaveAsync(Definition with { Version = 1, Enabled = false }, default);
        Assert.Null((await Engine.MatchAsync("enable lamp", default)).Match);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Engine.MatchAsync("enable lamp", new(true)));
    }

    [Fact]
    public async Task OnlyCommittedSubmissionsWakeRunnerAndTimeoutReconcilesOutstandingWork()
    {
        var Path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var Store = new InteractionStore(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Assister:DataPath"] = Path }).Build());
            var Id = Store.CreateConversation("tester").Id;
            var Wait = Store.WaitForWorkAsync(TimeSpan.FromMinutes(1), default);
            Assert.Throws<InvalidOperationException>(() => Store.Submit(Id, "wrong-owner", new("one", "1")));
            Assert.False(Wait.IsCompleted);
            var First = Store.Submit(Id, "tester", new("one", "1"));
            await Wait.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(First.Id, Assert.Single(Store.Pending()));
            Store.Submit(Id, "tester", new("two", "2"));
            Store.Submit(Id, "tester", new("three", "3"));
            await Store.WaitForWorkAsync(TimeSpan.FromMinutes(1), default).WaitAsync(TimeSpan.FromSeconds(1));
            Store.Submit(Id, "tester", new("one", "1"));
            using var Stop = new CancellationTokenSource();
            var Idle = Store.WaitForWorkAsync(TimeSpan.FromMinutes(1), Stop.Token);
            Assert.False(Idle.IsCompleted);
            Stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Idle);
            await Store.WaitForWorkAsync(TimeSpan.FromMilliseconds(10), default);
            Assert.Equal(3, Store.Pending().Length);
        }
        finally
        {
            using var Db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={System.IO.Path.Combine(Path, "interactions.db")}");
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(Db);
            Directory.Delete(Path, true);
        }
    }

    [Fact]
    public void NativeRoomsRequireSeparateKeysAndPhysicalChecks()
    {
        var Config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        Config["OfficeOutput:DeviceId"] = "office-unit";
        Config["OfficeOutput:Token"] = new string('a', 32);
        var Room = Config.GetSection("NativeRooms:Kitchen");
        Room["DeviceId"] = "kitchen-unit";
        Room["Token"] = new string('b', 32);
        Room["Name"] = "Kitchen";
        Room["Area"] = "kitchen";
        Room["Enabled"] = Room["PrivateCaptureVerified"] = Room["MuteAndDisconnectVerified"] = Room["PlaybackVerified"] = "true";
        Assert.Equal("Office", Assert.Single(NativeRoomSettings.All(Config)).Name);
        Room["InterruptionVerified"] = "true";
        Assert.Equal("kitchen", NativeRoomSettings.Find(Config, "kitchen-unit")!.Area);
        Assert.Null(NativeRoomSettings.Find(Config, "unknown"));
        Room["Token"] = Config["OfficeOutput:Token"];
        Assert.Throws<InvalidOperationException>(() => NativeRoomSettings.All(Config));
    }
}
