using System.Net.WebSockets;
using System.Text.Json;
using Assister.Satellites;

namespace Assister.Tests;

public sealed class OfficePlaybackTests
{
    [Fact]
    public async Task CancellationCanStopImmediatelyButNextReplyWaitsForOldBinaryWriter()
    {
        using var Timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var Token = Timeout.Token;
        using var Audio = new BlockedSocket();
        OfficePlayback? Player = null;
        Player = new OfficePlayback(Audio, Command =>
        {
            var Message = JsonSerializer.SerializeToElement(Command);
            var Id = Message.GetProperty("reply").GetUInt32();
            var Cancelled = Message.GetProperty("type").GetString() == "reply_cancel";
            Player!.Report(JsonSerializer.SerializeToElement(new { session = 1u, reply = Id,
                state = Cancelled ? "cancelled" : "ready", taken = 0, played = 0, gaps = 0 }));
            return Task.CompletedTask;
        }, () => TimeSpan.FromMinutes(1), () => Assert.Fail("Unexpected link abort."));
        var First = new LiveReply(1, 1);
        await Player.StartAsync(First, Token);
        var Writing = Player.WriteAsync(First, new(new byte[8192], 48000, 2, 1), Token);
        await Audio.Started.Task.WaitAsync(Token);
        var Cancel = Player.CancelAsync(First, Token);
        Assert.False(Cancel.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Player.StartAsync(new(1, 2), Token));
        Audio.Release.TrySetResult();
        Assert.True((await Cancel).Cancelled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Writing);
        await Player.StartAsync(new(1, 2), Token);
        Assert.Equal(1, Audio.Packets);
    }

    private sealed class BlockedSocket : WebSocket
    {
        public int Packets;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task SendAsync(ArraySegment<byte> Buffer, WebSocketMessageType Type, bool End, CancellationToken Token)
        {
            Packets++;
            Started.TrySetResult();
            return Release.Task.WaitAsync(Token);
        }
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Dispose() { }
        public override void Abort() => throw new NotSupportedException();
        public override Task CloseAsync(WebSocketCloseStatus Code, string? Reason, CancellationToken Token) => throw new NotSupportedException();
        public override Task CloseOutputAsync(WebSocketCloseStatus Code, string? Reason, CancellationToken Token) => throw new NotSupportedException();
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> Buffer, CancellationToken Token) => throw new NotSupportedException();
    }
}
