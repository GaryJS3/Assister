using System.Diagnostics;

namespace Assister.Satellites;

internal enum OfficeLight { Off, Listening, Thinking, Speaking, Interrupted, FollowUp, Error }

// One owner per capture grant. A state change invalidates the old timer before
// queuing a frame on the control socket, including when a reply is cancelled.
internal sealed class OfficeRing(Func<object, Task> Send, ILogger? Log)
{
    private readonly object Sync = new();
    private CancellationTokenSource? Animation;
    private bool Closed;

    // A renewal prompt can begin after the original microphone grant closed.
    public void Renew()
    {
        lock (Sync) Closed = false;
    }

    public void Show(OfficeLight State, TimeSpan Window = default)
    {
        lock (Sync)
        {
            if (Closed) return;
            Stop();
            Animation = new();
            _ = RenderAsync(State, Window, Animation.Token);
        }
    }

    public void Close()
    {
        lock (Sync)
        {
            if (Closed) return;
            Closed = true;
            Stop();
            _ = RenderAsync(OfficeLight.Off, default, CancellationToken.None);
        }
    }

    private void Stop()
    {
        Animation?.Cancel();
        Animation?.Dispose();
        Animation = null;
    }

    private async Task RenderAsync(OfficeLight State, TimeSpan Window, CancellationToken Token)
    {
        var Clock = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                var Elapsed = Clock.Elapsed;
                var Remaining = State == OfficeLight.FollowUp && Window > TimeSpan.Zero
                    ? Math.Clamp((int)Math.Ceiling(12 * (1 - Elapsed / Window)), 0, 12) : 12;
                var Frame = FrameAt(State, Elapsed, Remaining);
                Task Pending;
                lock (Sync)
                {
                    Token.ThrowIfCancellationRequested();
                    Pending = Send(Frame);
                }
                await Pending;
                if (State == OfficeLight.FollowUp && Remaining > 0 && Window > TimeSpan.Zero)
                {
                    var Next = Window * ((13 - Remaining) / 12d);
                    // A timer can resume just before the boundary. Wait for the
                    // clock to cross it rather than sending the same LED count twice.
                    while (Clock.Elapsed < Next)
                    {
                        var Delay = Math.Ceiling((Next - Clock.Elapsed).TotalMilliseconds);
                        await Task.Delay(Math.Max(1, (int)Delay), Token);
                    }
                }
                else if (State is OfficeLight.Thinking or OfficeLight.Speaking or OfficeLight.Error)
                    await Task.Delay(40, Token);
                else return;
            }
        }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { }
        catch (Exception Error) { Log?.LogWarning("Office ring unavailable ({Kind})", Error.GetType().Name); }
    }

    internal static object FrameAt(OfficeLight State, TimeSpan Elapsed, int Remaining)
    {
        const int Level = 160;
        var Phase = Math.Cos(Math.Tau * Elapsed.TotalMilliseconds / (State == OfficeLight.Thinking ? 640 : 900));
        var Fade = (int)Math.Round(Level * (1 + Phase) / 2);
        return new
        {
            type = "leds", listening = false,
            leds = Enumerable.Range(0, 12).Select(id =>
            {
                var Blue = id % 2 == 0 ? Fade : Level - Fade;
                var (r, g, b) = State switch
                {
                    OfficeLight.Listening => (0, 0, Level),
                    OfficeLight.Thinking => (0, Level - Blue, Blue),
                    OfficeLight.Speaking => (0, 32 + Fade * 4 / 5, 0),
                    OfficeLight.Interrupted => id % 2 == 0 ? (0, Level, 0) : (0, 0, Level),
                    OfficeLight.FollowUp when id < Remaining => (0, 0, Level),
                    OfficeLight.Error => (24 + Fade, 0, 0),
                    _ => (0, 0, 0)
                };
                return new { id, r, g, b };
            }).ToArray()
        };
    }
}
