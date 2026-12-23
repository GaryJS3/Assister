using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Assister.Voice;
using Assister.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace Assister.IntegrationTests;

public sealed class PipelineSettingsTests
{
    private const string Global = "/api/settings/voice-pipeline";
    private const string Local = Global + "?satelliteId=office";

    [Fact]
    public async Task LiveWindowsAreProtectedBoundedAndIndependentOfPipelineMode()
    {
        var Data = Path.Combine(Path.GetTempPath(), "assister-tests", Guid.NewGuid().ToString());
        var PathName = Global + "/follow-up?satelliteId=office";
        var Custom = new FollowUpWindows(2, 3, 6, 12, 9);
        await using (var Host = new Application(Data))
        {
            using var Client = Host.CreateClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await Client.PutAsJsonAsync(PathName, Custom)).StatusCode);
            Client.DefaultRequestHeaders.Authorization = new("Bearer", "device-admin");
            Assert.Equal(HttpStatusCode.NotFound, (await Client.PutAsJsonAsync(PathName, Custom)).StatusCode);
            (await Client.PostAsJsonAsync("/api/satellites", new { id = "office", name = "Office", endpoint = "", providerType = "ESPHome" })).EnsureSuccessStatusCode();
            Assert.Equal(new FollowUpWindows(), await Client.GetFromJsonAsync<FollowUpWindows>(PathName));
            Assert.Equal(HttpStatusCode.BadRequest, (await Client.PutAsJsonAsync(PathName, Custom with { Command = 0 })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Client.PutAsJsonAsync(PathName, Custom with { Conversation = 31 })).StatusCode);
            (await Client.PutAsJsonAsync(PathName, Custom)).EnsureSuccessStatusCode();
            (await Client.PutAsJsonAsync(Local, new PipelineChange("Inherit", false))).EnsureSuccessStatusCode();
        }
        await using (var Host = new Application(Data))
        {
            using var Client = Host.CreateClient();
            Assert.Equal(Custom, await Client.GetFromJsonAsync<FollowUpWindows>(PathName));
            var Request = new UserRequest("Stop", "office") { VoiceTrace = new(Guid.NewGuid(), 1, 2, "Stop", "Stop", "Stop", "en", 2) };
            var Reply = await (await Client.PostAsJsonAsync("/api/test/message", Request)).Content.ReadFromJsonAsync<RequestResult>();
            Assert.Equal(Custom, Reply!.FollowUp);
            Assert.Equal(new FollowUpWindows(), await Client.GetFromJsonAsync<FollowUpWindows>(PathName + "-other"));
            Client.DefaultRequestHeaders.Authorization = new("Bearer", "device-admin");
            (await Client.DeleteAsync("/api/satellites/office")).EnsureSuccessStatusCode();
            Assert.Equal(new FollowUpWindows(), await Client.GetFromJsonAsync<FollowUpWindows>(PathName));
        }
    }

    [Fact]
    public async Task PreferencesAreProtectedPersistedAndBoundToRegistration()
    {
        var Data = Path.Combine(Path.GetTempPath(), "assister-tests", Guid.NewGuid().ToString());
        await using (var Host = new Application(Data))
        {
            using var Client = Host.CreateClient();
            var Original = await Read(Client, Global);
            Assert.Equal(VoicePipelineMode.TurnBased, Original.DefaultMode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await Client.PutAsJsonAsync(Global, new PipelineChange("RealTime", false))).StatusCode);
            Client.DefaultRequestHeaders.Authorization = new("Bearer", "device-admin");
            Client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "cross-site");
            Assert.Equal(HttpStatusCode.Forbidden, (await Client.PutAsJsonAsync(Global, new PipelineChange("RealTime", false))).StatusCode);
            Client.DefaultRequestHeaders.Remove("Sec-Fetch-Site");
            Assert.Equal(HttpStatusCode.BadRequest, (await Client.PutAsJsonAsync(Global, new PipelineChange("1", false))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Client.PutAsJsonAsync(Local, new PipelineChange("TurnBased", false))).StatusCode);
            (await Client.PostAsJsonAsync("/api/satellites", new { id = "office", name = "Office", endpoint = "", providerType = "ESPHome" })).EnsureSuccessStatusCode();
            (await Client.PutAsJsonAsync(Global, new PipelineChange("RealTime", false))).EnsureSuccessStatusCode();
            var Inherited = await Read(Client, Local);
            Assert.Null(Inherited.OverrideMode);
            Assert.Equal(VoicePipelineMode.RealTime, Inherited.Requested);
            Assert.Equal(VoicePipelineMode.TurnBased, Inherited.Effective);
            Assert.NotNull(Inherited.Reason);
            Assert.Equal(HttpStatusCode.Conflict, (await Client.PutAsJsonAsync(Local, new PipelineChange("RealTime", false))).StatusCode);
            (await Client.PutAsJsonAsync(Local, new PipelineChange("TurnBased", false))).EnsureSuccessStatusCode();
            (await Client.PutAsJsonAsync(Global, new PipelineChange("RealTime", true))).EnsureSuccessStatusCode();
        }
        await using (var Host = new Application(Data))
        {
            using var Client = Host.CreateClient();
            Client.DefaultRequestHeaders.Authorization = new("Bearer", "device-admin");
            var Saved = await Read(Client, Local);
            Assert.True(Saved.ForceTurnBased);
            Assert.Equal(VoicePipelineMode.TurnBased, Saved.OverrideMode);
            Assert.Equal(VoicePipelineMode.RealTime, Saved.DefaultMode);
            (await Client.PutAsJsonAsync(Local, new PipelineChange("Inherit", false))).EnsureSuccessStatusCode();
            Assert.Null((await Read(Client, Local)).OverrideMode);
            (await Client.PutAsJsonAsync(Local, new PipelineChange("TurnBased", false))).EnsureSuccessStatusCode();
            (await Client.DeleteAsync("/api/satellites/office")).EnsureSuccessStatusCode();
            Assert.Null((await Read(Client, Local)).OverrideMode);
        }
    }

    private static async Task<PipelineSelection> Read(HttpClient Client, string Path) =>
        (await Client.GetFromJsonAsync<JsonElement>(Path)).GetProperty("selection").Deserialize<PipelineSelection>(JsonSerializerOptions.Web)!;

    private sealed class Application(string Data) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder Builder) => Builder.ConfigureAppConfiguration((_, Config) =>
            Config.AddInMemoryCollection(new Dictionary<string, string?> { ["Assister:DataPath"] = Data, ["ClientManagement:AdminToken"] = "device-admin" }));
    }
}
