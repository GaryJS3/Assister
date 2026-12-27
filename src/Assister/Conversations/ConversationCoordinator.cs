using Assister.Contracts;
using Assister.Persistence;
using Assister.Voice;
using Assister.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Assister.Tools;
using System.Text.Json;

namespace Assister.Conversations;

// Fixed stripes bound lock memory while serializing same-satellite requests, including concurrent follow-ups.
public sealed class ConversationLocks
{
    private readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1)).ToArray();
    public SemaphoreSlim For(string Satellite) => Gates[(uint)StringComparer.Ordinal.GetHashCode(Satellite) % (uint)Gates.Length];
}

public sealed class ConversationCoordinator(AssisterDbContext Database, RequestCoordinator Coordinator,
    ConversationLocks Locks, RunStore? Diagnostics = null, TimeProvider? Clock = null, IConfiguration? Configuration = null) : IStreamingRequestCoordinator
{
    private DateTimeOffset UtcNow => (Clock ?? TimeProvider.System).GetUtcNow();
    public Task<RequestResult> ProcessAsync(UserRequest Request, CancellationToken CancellationToken)
        => ProcessCoreAsync(Request, null, CancellationToken);

    public Task<RequestResult> ProcessStreamingAsync(UserRequest Request, Func<string, CancellationToken, Task> OnText, CancellationToken CancellationToken)
        => ProcessCoreAsync(Request, OnText, CancellationToken);

    public Task<RequestResult> ProcessClientStreamingAsync(UserRequest Request, Func<string, CancellationToken, Task> OnText, CancellationToken CancellationToken)
        => ProcessCoreAsync(Request, OnText, CancellationToken, AuthoritativeText: true);

    internal Task<RequestResult> ProcessOfficeAsync(UserRequest Request, Func<string, CancellationToken, Task>? OnText, CancellationToken Token)
        => ProcessCoreAsync(Request, OnText, Token, Office: true);

    private async Task<RequestResult> ProcessCoreAsync(UserRequest Request, Func<string, CancellationToken, Task>? OnText,
        CancellationToken CancellationToken, bool AuthoritativeText = false, bool Office = false)
    {
        var ContinuationTime = UtcNow;
        var SourceDevice = Request.DeviceId ?? Request.SatelliteId;
        var Lifetime = Request.DeviceId is not null && Request.SatelliteId.StartsWith("client-conversation-", StringComparison.Ordinal)
            ? Math.Clamp(Configuration?.GetValue<int?>("Conversations:RichClientLifetimeSeconds") ?? 1800, 30, 86400) : 30;
        bool CanContinue(Conversation Candidate)
        {
            try
            {
                var Context = JsonSerializer.Deserialize<DeviceConversationContext>(Candidate.DeviceContextJson);
                var Finished = Context?.ResponseFinishedAt ?? DateTimeOffset.FromUnixTimeSeconds(Candidate.UpdatedAt);
                return (Context?.SourceDeviceId ?? Candidate.SatelliteId) == SourceDevice
                    && ContinuationTime >= Finished && ContinuationTime - Finished <= TimeSpan.FromSeconds(Lifetime);
            }
            catch (JsonException) { return false; }
        }
        using var Run = RunTracing.EnsureRun(Diagnostics, "text", Request.SatelliteId, Request.Area, Request.ConversationId, Request.Message);
        if (string.IsNullOrWhiteSpace(Request.Message) || Request.Message.Length > 1000 || string.IsNullOrWhiteSpace(Request.SatelliteId)
            || Request.SatelliteId.Length > 128 || Request.Area?.Length > 128 || !RequestInputLimits.ValidDocuments(Request))
        { return await Coordinator.ProcessAsync(Request, CancellationToken); }
        var Gate = Locks.For(Request.SatelliteId);
        if (StopCommands.IsStop(Request.Message))
        {
            // Stop playback immediately. If the conversation is idle, discard unanswered choices.
            var Stopped = await Coordinator.ProcessAsync(Request, CancellationToken);
            if (!Gate.Wait(0)) return Stopped;
            try
            {
                var Since = ContinuationTime.ToUnixTimeSeconds() - Lifetime - 1;
                var Recent = Database.Conversations.Where(Row => Row.SatelliteId == Request.SatelliteId && Row.UpdatedAt >= Since);
                if (Request.ConversationId is { } Requested) Recent = Recent.Where(Row => Row.Id == Requested);
                var Candidates = await Recent
                    .OrderByDescending(Row => Row.UpdatedAt).Take(32).ToListAsync(CancellationToken);
                if (Candidates.FirstOrDefault(CanContinue) is { } Current &&
                    JsonSerializer.Deserialize<DeviceConversationContext>(Current.DeviceContextJson) is { } Context &&
                    (Context.Announcement != null || Context.ReminderTime != null || Context.TimerChoices != null || Context.References.Length != 0 ||
                     Context.Phone != null || Context.Pending != null || Context.CanCorrectLevel))
                {
                    Context.Announcement = null;
                    Context.ReminderTime = null;
                    Context.TimerChoices = null;
                    Context.ClearDevicePrompt();
                    Current.DeviceContextJson = JsonSerializer.Serialize(Context);
                    await Database.SaveChangesAsync(CancellationToken);
                }
            }
            finally { Gate.Release(); }
            return Stopped;
        }
        await Gate.WaitAsync(CancellationToken);
        try
        {
            ContinuationTime = UtcNow;
            var Now = ContinuationTime.ToUnixTimeSeconds();
            Conversation? Conversation;
            if (Request.ConversationId is { } Id)
            {
                Conversation = await Database.Conversations.SingleOrDefaultAsync(Row => Row.Id == Id && Row.SatelliteId == Request.SatelliteId, CancellationToken);
                if (Conversation is null)
                {
                    const string Response = "That conversation does not belong to this satellite or no longer exists.";
                    RunTracing.Response(Response, Response, "invalid-request", "validation", null);
                    return new(Response, null, "validation", RunTracing.RunId, "invalid-request", [], null, 0, Response);
                }
                if (Request.NewConversation || !CanContinue(Conversation))
                {
                    using var Expiry = RunTracing.Start("Conversation context", "Start fresh after explicit reset, expiry or device mismatch.");
                    Expiry.Metadata(new { previousConversationId = Conversation.Id, lifetimeSeconds = Lifetime, reason = Request.NewConversation ? "explicit-reset" : "expired-or-device-mismatch" });
                    Expiry.Complete();
                    Conversation = null;
                }
            }
            else
            {
                Conversation = null;
            }
            if (Conversation is null && !Request.NewConversation)
            {
                var Candidates = await Database.Conversations.Where(Row => Row.SatelliteId == Request.SatelliteId && Row.UpdatedAt >= Now - Lifetime - 1)
                    .OrderByDescending(Row => Row.UpdatedAt).Take(32).ToListAsync(CancellationToken);
                Conversation = Candidates.FirstOrDefault(CanContinue);
            }
            Conversation ??= new() { Id = Guid.NewGuid(), SatelliteId = Request.SatelliteId };
            if (Database.Entry(Conversation).State == EntityState.Detached) { Database.Conversations.Add(Conversation); }
            var Turns = await Database.ConversationTurns.Where(Row => Row.ConversationId == Conversation.Id)
                .OrderByDescending(Row => Row.Id).Take(12).ToListAsync(CancellationToken);
            var History = new List<LlmMessage>();
            var Budget = 12000;
            foreach (var Turn in Turns)
            {
                var Size = Turn.UserText.Length + Turn.AssistantText.Length;
                if (Size > Budget) break;
                Budget -= Size;
                History.Insert(0, new("assistant", Turn.AssistantText));
                History.Insert(0, new("user", Turn.UserText));
            }
            var Emitted = false;
            DeviceConversationContext DeviceContext;
            try { DeviceContext = JsonSerializer.Deserialize<DeviceConversationContext>(Conversation.DeviceContextJson) ?? new(); }
            catch (JsonException) { DeviceContext = new(); }
            DeviceContext.Expire();
            DeviceContext.SourceDeviceId = SourceDevice;
            using (var Step = RunTracing.Start("ConversationContext", "Conversation context",
                "Check which conversation, recent turns and confirmed device action reached this request."))
            {
                Step.Metadata(new { requestedConversationId = Request.ConversationId, Request.NewConversation,
                    conversationId = Conversation.Id, previousRunId = DeviceContext.LastResponseRunId,
                    lifetimeSeconds = Lifetime, historyTurns = History.Count / 2,
                    lastAttemptOutcome = DeviceContext.LastAttempted?.Outcome, hasRecentControl = DeviceContext.RecentControl() != null });
                Step.Output(new { DeviceContext.References, DeviceContext.Pending, lastConfirmedControl = DeviceContext.RecentControl() });
                Step.Complete();
            }
            async Task Deliver(string Text, CancellationToken Token)
            {
                Emitted = true;
                await OnText!(Text, Token);
            }
            if (DeviceContext.BeforeDispatch() is { } Consumed)
            {
                Conversation.DeviceContextJson = JsonSerializer.Serialize(Consumed);
                await Database.SaveChangesAsync(CancellationToken);
            }
            var Result = await Coordinator.ProcessWithHistoryAsync(Request with { ConversationId = Conversation.Id }, History, CancellationToken,
                OnText is null ? null : Deliver, DeviceContext);
            if (OnText is not null && !Emitted && !Office) { await OnText(AuthoritativeText ? Result.Response : Result.SpokenResponse ?? VoiceFormatter.Format(Result.Response), CancellationToken); }
            DeviceContext.LastResponseRunId = Result.TraceId;
            DeviceContext.OfficePlaybackPending = Office;
            DeviceContext.ResponseFinishedAt = UtcNow;
            Conversation.UpdatedAt = DeviceContext.ResponseFinishedAt.Value.ToUnixTimeSeconds();
            Conversation.DeviceContextJson = JsonSerializer.Serialize(DeviceContext);
            Database.ConversationTurns.Add(new() { ConversationId = Conversation.Id, UserText = Request.Message,
                AssistantText = Result.Response[..Math.Min(Result.Response.Length, 4000)], Outcome = Result.Outcome, TraceId = Result.TraceId });
            await Database.SaveChangesAsync(CancellationToken);
            return Result;
        }
        finally { Gate.Release(); }
    }

    public Task MarkResponseFinishedAsync(Guid ConversationId, CancellationToken Token, string? ExpectedDeviceId = null,
        Guid? ExpectedRunId = null)
        => FinishAsync(ConversationId, Token, ExpectedDeviceId, ExpectedRunId, false);

    internal Task<bool> MarkOfficeFinishedAsync(Guid ConversationId, string Device, Guid Run, CancellationToken Token)
        => FinishAsync(ConversationId, Token, Device, Run, true);

    private async Task<bool> FinishAsync(Guid ConversationId, CancellationToken Token, string? ExpectedDeviceId,
        Guid? ExpectedRunId, bool Office)
    {
        var Satellite = await Database.Conversations.AsNoTracking().Where(Row => Row.Id == ConversationId)
            .Select(Row => Row.SatelliteId).SingleOrDefaultAsync(Token);
        if (Satellite is null || Office && Satellite != ExpectedDeviceId) return false;
        var Gate = Locks.For(Satellite);
        await Gate.WaitAsync(Token);
        try
        {
            var Conversation = await Database.Conversations.FindAsync([ConversationId], Token);
            if (Conversation is null) return false;
            await Database.Entry(Conversation).ReloadAsync(Token);
            if (Database.Entry(Conversation).State == EntityState.Detached) return false;
            DeviceConversationContext Context;
            try { Context = JsonSerializer.Deserialize<DeviceConversationContext>(Conversation.DeviceContextJson) ?? new(); }
            catch (JsonException) { return false; }
            if (ExpectedDeviceId is not null && Context.SourceDeviceId != ExpectedDeviceId) return false;
            if (Context.LastResponseRunId is not null && Context.LastResponseRunId != ExpectedRunId) return false;
            if (Office && (!Context.OfficePlaybackPending || Context.LastResponseRunId != ExpectedRunId ||
                Context.ResponseFinishedAt is not { } Sent || UtcNow - Sent > TimeSpan.FromMinutes(5))) return false;
            Context.OfficePlaybackPending = false;
            Context.ResponseFinishedAt = UtcNow;
            Conversation.UpdatedAt = Context.ResponseFinishedAt.Value.ToUnixTimeSeconds();
            Conversation.DeviceContextJson = JsonSerializer.Serialize(Context);
            await Database.SaveChangesAsync(Token);
            return true;
        }
        finally { Gate.Release(); }
    }
}
