using System.Runtime.CompilerServices;
using System.Text.Json;
using Assister.Contracts;
using Assister.Llm;
using Assister.Modules.GoogleCalendar;
using Assister.Tools;
using Microsoft.Extensions.Configuration;

namespace Assister.Tests;

public sealed class CalendarReadEvidenceTests
{
    private const string Agenda = "What's on my calendar tomorrow?";
    private const string List = """[{"account":"home","Name":"Home","calendars":[{"Id":"family","Name":"Family"}]}]""";
    private const string Page = """{"items":[{"id":"appt","summary":"Dentist","start":{"dateTime":"2026-12-26T09:00:00-05:00"}}]}""";

    [Theory]
    [InlineData("What calendar events do I have?", false)]
    [InlineData(Agenda, false)]
    [InlineData(Agenda, true)]
    public async Task UnconfiguredCalendarStopsBeforeModelOrNetwork(string Text, bool Disabled)
    {
        var Folder = Directory.CreateTempSubdirectory("assister-calendar-test-");
        try
        {
            var Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["Assister:DataPath"] = Folder.FullName }).Build();
            if (Disabled)
            {
                var Account = new CalendarAccount("home", "Home", "test@example.invalid", "", [new("family", "Family", false)]);
                File.WriteAllText(Path.Combine(Folder.FullName, "google-calendars.json"), JsonSerializer.Serialize(new[] { Account }));
            }
            var Store = new CalendarStore(Config);
            var App = new Fixture(new GoogleCalendarTool("calendar_list", Store, null!, new()),
                new GoogleCalendarTool("calendar_events", Store, null!, new()));
            var Result = await App.Ask(Text);
            Assert.Equal("unavailable", Result.Outcome);
            Assert.Contains(Disabled ? "enabled" : "connected", Result.Response);
            Assert.Empty(App.Requests);
        }
        finally { Folder.Delete(true); }
    }

    [Theory]
    [InlineData(Agenda)]
    [InlineData("What calendar events do I have?")]
    [InlineData("Do I have any meetings today?")]
    [InlineData("Show me my agenda.")]
    [InlineData("List my calendars.")]
    public async Task MissingProviderDoesNotMeanAnEmptySchedule(string Question)
    {
        var App = new Fixture();
        var Result = await App.Ask(Question);
        Assert.Equal("unavailable", Result.Outcome);
        Assert.Empty(App.Requests);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"account":"home","calendars":[]}]""")]
    [InlineData("""{"error":"provider unavailable"}""")]
    [InlineData(List)]
    public async Task CalendarListingAloneCannotVerifyAppointments(string Data)
    {
        var App = new Fixture(new Tool("calendar_list", Data), new Tool("calendar_events", Page));
        App.Call("calendar_list");
        App.Answer("You have a dentist appointment at 9. Want me to move it?");
        var Result = await App.Ask(Agenda);
        Assert.Equal("unavailable", Result.Outcome);
        Assert.DoesNotContain("dentist", Result.Response);
    }

    [Theory]
    [InlineData("""{"error":"Google timed out"}""")]
    [InlineData("{}")]
    [InlineData("""{"items":null}""")]
    [InlineData("""{"items":[{}]}""")]
    [InlineData("""{"items":[],"nextPageToken":"page-2"}""")]
    [InlineData("""{"items":[{"id":"appt"}],"nextPageToken":"page-2"}""")]
    [InlineData("""{"items":[],"nextPageToken":false}""")]
    public async Task MissingFailedOrIncompleteEventDataCannotConfirmAnEmptySchedule(string Data)
    {
        var App = new Fixture(new Tool("calendar_events", Data));
        App.Call("calendar_events");
        App.Answer("You have no meetings.");
        var Result = await App.Ask(Agenda);
        Assert.Equal("unavailable", Result.Outcome);
        Assert.DoesNotContain("no meetings", Result.Response);
    }

    [Theory]
    [InlineData("family", "succeeded")]
    [InlineData("work", "unavailable")]
    public async Task OneCalendarCannotCompleteAnotherCalendarsEventPages(string Calendar, string Outcome)
    {
        var App = new Fixture(new Tool("calendar_events", """{"items":[],"nextPageToken":"page-2"}""", Page));
        App.Call("calendar_events", """{"calendar":"family"}""");
        App.Call("calendar_events", JsonSerializer.Serialize(new { calendar = Calendar, page = "page-2" }));
        App.Answer("Dentist at nine.");
        var Result = await App.Ask(Agenda);
        Assert.Equal(Outcome, Result.Outcome);
    }

    [Fact]
    public async Task ConfirmedEmptyPageDoesNotPermitInventingAnEvent()
    {
        var App = new Fixture(new Tool("calendar_events", """{"items":[],"nextPageToken":null}"""));
        App.Call("calendar_events");
        App.Answer("The dentist is at nine.");
        var Result = await App.Ask(Agenda);
        Assert.Equal("succeeded", Result.Outcome);
        Assert.Contains("no events", Result.Response);
        Assert.DoesNotContain("dentist", Result.Response);
    }

    [Fact]
    public async Task AFollowUpNeedsFreshEventsAndNeverReliesOnEarlierProse()
    {
        var App = new Fixture(new Tool("calendar_events", Page));
        App.Answer("Your calendar is empty.");
        var Result = await App.Ask("What about tomorrow?", [new("user", "Read my calendar today."), new("assistant", "You are free.")]);
        Assert.Equal("unavailable", Result.Outcome);
        Assert.DoesNotContain("empty", Result.Response);
    }

    [Fact]
    public async Task ReadCanAskForMissingDetailsWithoutAnEventList()
    {
        var App = new Fixture(new Tool("calendar_events", Page));
        App.Answer("Which date should I check?");
        var Result = await App.Ask("What calendar events do I have?");
        Assert.Equal("ambiguous", Result.Outcome);
        Assert.Contains("Which date", Result.Response);
    }

    [Theory]
    [InlineData("You have one calendar on the Home account. What time range would you like to see events for — today, this week, or next week?")]
    [InlineData("You have no appointments. Which date should I check?")]
    public async Task CalendarIntroductionDoesNotHideADateQuestionOrVerifyEvents(string Reply)
    {
        var App = new Fixture(new Tool("calendar_list", List), new Tool("calendar_events", Page));
        App.Call("calendar_list");
        App.Answer(Reply);
        var Result = await App.Ask("What calendar events do I have?");
        Assert.Equal(("Which date or time range should I check?", "ambiguous"), Result);
    }

    [Fact]
    public async Task EventListingCanUseAccountAndEventResultsButOffersNoWrites()
    {
        var App = new Fixture(new Tool("calendar_list", List), new Tool("calendar_events", Page), new Tool("calendar_delete", "{}"));
        App.Call("calendar_list");
        App.Call("calendar_events");
        App.Answer("Dentist at nine.");
        var Result = await App.Ask(Agenda);
        Assert.Equal(("Dentist at nine.", "succeeded"), Result);
        Assert.All(App.Requests, Request => Assert.DoesNotContain(Request.Tools!, Tool => Tool.Function.Name == "calendar_delete"));
    }

    [Fact]
    public async Task CalendarInventoryNeedsOnlyTheAccountListing()
    {
        var App = new Fixture(new Tool("calendar_list", List));
        App.Call("calendar_list");
        App.Answer("You have the Family calendar.");
        Assert.Equal("succeeded", (await App.Ask("List my calendars.")).Outcome);
    }

    [Theory]
    [InlineData("How do I connect my Google Calendar?")]
    [InlineData("Can you explain my Google Calendar settings?")]
    [InlineData("What is a calendar event?")]
    [InlineData("Who invented the calendar?")]
    [InlineData("What historical events happened today?")]
    [InlineData("Tell me a joke.")]
    public async Task GeneralQuestionsDoNotRequirePersonalCalendarData(string Text)
    {
        var App = new Fixture();
        App.Answer("A general answer.");
        Assert.Equal("succeeded", (await App.Ask(Text, [new("user", Agenda)])).Outcome);
        Assert.Single(App.Requests);
    }

    [Fact]
    public async Task SupplyingADateForAProposedChangeDoesNotListEvents()
    {
        var App = new Fixture();
        App.Answer("What time should I use?");
        var Result = await App.Ask("Tomorrow.", [new("user", "Add a meeting on my calendar."), new("assistant", "Which day?")]);
        Assert.Equal("ambiguous", Result.Outcome);
        Assert.Single(App.Requests);
    }

    [Theory]
    [InlineData("Add a calendar event tomorrow.", "calendar_create", """{"id":"created"}""", "succeeded")]
    [InlineData("Delete my dentist appointment.", "calendar_delete", """{"status":"confirmation_required","summary":"Dentist"}""", "ambiguous")]
    public async Task ExplicitWritesRetainTheirOwnConfirmationFlow(string Text, string Action, string Receipt, string Outcome)
    {
        var App = new Fixture(new Tool(Action, Receipt));
        App.Call(Action);
        App.Answer("Done.");
        var Result = await App.Ask(Text, Streaming: false);
        Assert.Equal(Outcome, Result.Outcome);
        if (Action == "calendar_delete") Assert.Contains("confirm delete", Result.Response);
    }

    private sealed class Tool(string Name, string Result, string? Next = null) : IAssisterTool
    {
        public bool StateChanging => Name is "calendar_delete" or "calendar_create";
        public LlmTool Definition => new(new(Name, "Offline calendar fixture",
            JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"calendar":{"type":"string"},"page":{"type":"string"}}}""")));
        public Task<string> ExecuteAsync(JsonElement Arguments, ToolExecutionContext Context, CancellationToken Token) =>
            Task.FromResult(Arguments.TryGetProperty("page", out _) && Next != null ? Next : Result);
    }

    private sealed class Fixture(params IAssisterTool[] Tools) : ILanguageModel
    {
        private readonly Queue<LlmResponse> Responses = [];
        public readonly List<LlmRequest> Requests = [];
        public void Call(string Name, string Arguments = "{}") => Responses.Enqueue(new(null, [new(Name + Responses.Count, new(Name, Arguments))], "tool_calls"));
        public void Answer(string Text) => Responses.Enqueue(new(Text, [], "stop"));
        public async Task<(string Response, string Outcome)> Ask(string Text, LlmMessage[]? History = null, bool Streaming = true)
        {
            var Registry = new ToolRegistry(Tools);
            var Loop = new ToolLoop(this, Registry, new(Registry), new ConfigurationBuilder().Build());
            var Spoken = new List<string>();
            var Result = await Loop.RespondWithOutcomeAsync(new(Text), History ?? [], default,
                OnText: Streaming ? (Chunk, _) => { Spoken.Add(Chunk); return Task.CompletedTask; } : null);
            if (Streaming) Assert.Equal(Result.Response, string.Concat(Spoken));
            return Result;
        }
        public Task<LlmResponse> CompleteAsync(LlmRequest Request, CancellationToken Token)
        {
            Requests.Add(Request);
            return Task.FromResult(Responses.Dequeue());
        }
        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest Request, [EnumeratorCancellation] CancellationToken Token)
        {
            var Response = await CompleteAsync(Request, Token);
            if (Response.Content != null) yield return new(TextDelta: Response.Content);
            yield return new(Completed: Response);
        }
    }
}
