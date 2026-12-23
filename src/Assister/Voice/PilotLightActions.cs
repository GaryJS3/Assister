namespace Assister.Voice;

// A per-conversation simulator. Only the three named simulated rooms exist.
// The receipt is recorded before invocation, and an issued command's observer
// outlives both the user's request and its spoken confirmation.
public sealed class PilotLightActions
{
    private readonly object Sync = new();
    private readonly Dictionary<Guid, Task<string>> Receipts = [];
    private TaskCompletionSource? Hold;
    private string? Pending, Issued;
    private bool? Confirmed;

    public void Pause()
    {
        lock (Sync) Hold ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Release()
    {
        lock (Sync)
        {
            Hold?.TrySetResult();
            Hold = null;
        }
    }

    public void ForgetPermission()
    {
        lock (Sync) Pending = null;
        Release();
    }

    public Task<string>? TryPlan(Guid Request, string Text, Func<string, Task<bool>> Send, CancellationToken Work)
    {
        lock (Sync)
        {
            if (Receipts.TryGetValue(Request, out var Known)) return Known;
            var Words = LiveSessionRules.Normalize(Text);
            var Correction = Words.LastIndexOf("actually ", StringComparison.Ordinal);
            var Command = Words.StartsWith("turn on ", StringComparison.Ordinal) && Words.Contains("light", StringComparison.Ordinal);
            if (!Command && (Correction < 0 || Pending == null && Issued == null)) return null;
            if (Correction >= 0) Words = Words[(Correction + 9)..];
            else Words = Words[8..];
            var Room = Words switch
            {
                "kitchen lights" or "the kitchen lights" or "the kitchen instead" or "kitchen instead" => "kitchen",
                "office lights" or "the office lights" or "the office instead" or "office instead" => "office",
                "living room lights" or "the living room lights" or "the living room instead" or "living room instead" => "living room",
                _ => null
            };
            if (Room == null) return Task.FromResult("Which simulated lights do you mean?");
            if (Issued != null && (Correction >= 0 || Confirmed != true))
                return Task.FromResult(Confirmed == true
                    ? $"The simulated {Issued} lights are already on. Should they stay on?"
                    : $"I cannot confirm the simulated {Issued} lights. Please check them first.");
            Pending = Room;
            var Completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Receipts.Add(Request, Completion.Task);
            _ = DispatchAsync(Room, Send, Completion, Work);
            return Completion.Task;
        }
    }

    private async Task DispatchAsync(string Room, Func<string, Task<bool>> Send,
        TaskCompletionSource<string> Receipt, CancellationToken Work)
    {
        try
        {
            // Allow the leading frames of a correction to arrive before commit.
            await Task.Delay(400, Work);
            while (true)
            {
                Task Wait;
                lock (Sync)
                {
                    if (Work.IsCancellationRequested || Pending != Room)
                    {
                        Receipt.TrySetCanceled();
                        return;
                    }
                    if (Hold == null)
                    {
                        Pending = null;
                        Issued = Room;
                        Confirmed = null;
                        break;
                    }
                    Wait = Hold.Task;
                }
                await Wait.WaitAsync(Work);
            }
        }
        catch (OperationCanceledException) { Receipt.TrySetCanceled(); return; }

        bool Applied;
        try { Applied = await Send(Room).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception) { Applied = false; }
        lock (Sync) Confirmed = Applied;
        Receipt.TrySetResult(Applied ? $"The simulated {Room} lights are on."
            : $"I cannot confirm the simulated {Room} lights.");
    }
}
