using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Assister.Contracts;

namespace Assister.Satellites;

// Dedicated host dials its local controller. One bounded PCM message per
// announcement, one receipt after physical playback. An optional window
// carries only acknowledgement candidates bound to the playback session.
internal sealed class OfficeOutput(string Device, WebSocket Socket, bool CanListen = false,
    string DisplayName = "Office", string AreaId = "office")
    : ISatelliteConnection
{
    internal const string Path = "/api/office/output";
    internal const string Feature = "assister_alert_v1";
    internal const string ListenFeature = "assister_alert_listen_v1";
    internal const int MaxBytes = 48_000 * 2 * 55;
    public string SatelliteId => "echomuse-" + Device;
    public string Name => DisplayName;
    public string Area => AreaId;
    private TaskCompletionSource<bool>? Pending;
    public volatile bool Busy = true;
    internal const byte Unavailable = 2, Available = 3;

    public static void Map(WebApplication App)
    {
        var Rooms = NativeRoomSettings.All(App.Configuration);
        if (Rooms.Count == 0) return;
        App.MapGet(Path, async (HttpContext Context, SatelliteManager Manager) =>
        {
            var Device = Context.Request.Headers.TryGetValue("X-Native-Device", out var Header)
                ? Header.ToString() : App.Configuration["OfficeOutput:DeviceId"];
            var Room = Rooms.SingleOrDefault(R => R.DeviceId == Device);
            if (Room is null || !Context.WebSockets.IsWebSocketRequest || Context.Request.Headers.ContainsKey("Origin") ||
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Room.Token),
                    Encoding.UTF8.GetBytes(Context.Request.Headers["X-Office-Token"].ToString())))
            {
                Context.Response.StatusCode = 403;
                return;
            }
            using var Socket = await Context.WebSockets.AcceptWebSocketAsync();
            await new OfficeOutput(Room.DeviceId, Socket, Context.Request.Headers["X-Office-Listen"] == ListenFeature,
                Room.Name, Room.Area).RunAsync(Manager, Context.RequestAborted);
        });
    }

    internal async Task RunAsync(SatelliteManager Manager, CancellationToken Token)
    {
        if (!Manager.Register(this)) return;
        try
        {
            Manager.Update(SatelliteId, State => State with { Capabilities = new() { AnnouncementPlayback = true } });
            var Buffer = new byte[2048];
            while (true)
            {
                var Part = await Socket.ReceiveAsync(Buffer.AsMemory(), Token);
                if (!Part.EndOfMessage || Part.MessageType != WebSocketMessageType.Binary) break;
                if (CanListen && Part.Count > 16)
                {
                    var Window = new Guid(Buffer.AsSpan(0, 16));
                    var Words = Encoding.UTF8.GetString(Buffer, 16, Part.Count - 16);
                    await Manager.HandleAlertWindowAsync(SatelliteId, Words, Token, Window);
                    continue;
                }
                if (Part.Count != 1) break;
                if (Buffer[0] is Available or Unavailable)
                {
                    Busy = Buffer[0] == Unavailable;
                    continue;
                }
                if (Interlocked.Exchange(ref Pending, null) is not { } Waiter) break;
                Waiter.TrySetResult(Buffer[0] == 1);
            }
        }
        catch (WebSocketException) { }
        finally
        {
            Manager.Disconnect(this);
            Interlocked.Exchange(ref Pending, null)?.TrySetResult(false);
        }
    }

    public async Task SendAudioAsync(IAsyncEnumerable<AudioChunk> Audio, CancellationToken Token)
    {
        using var Pcm = new MemoryStream();
        await foreach (var Block in StreamingWave.Pcm48kAsync(Audio, Token))
        {
            if (Pcm.Length + Block.Length > MaxBytes) throw new IOException("Office alert too long.");
            Pcm.Write(Block.Span);
        }
        if (Pcm.Length == 0) throw new IOException("Empty Office alert.");
        var Waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref Pending, Waiter, null) != null) throw new IOException("Office busy.");
        try
        {
            await SendAsync(Pcm.GetBuffer().AsMemory(0, (int)Pcm.Length), WebSocketMessageType.Binary, Token);
            if (!await Waiter.Task.WaitAsync(Token)) throw new IOException("Office playback deferred.");
        }
        catch (WebSocketException Error) { throw new IOException("Office disconnected.", Error); }
        finally
        {
            if (Interlocked.CompareExchange(ref Pending, null, Waiter) == Waiter) Socket.Abort();
        }
    }

    public bool SupportsAcknowledgementListening => CanListen;
    public Task SendEventAsync(SatelliteEvent Event, CancellationToken Token) => Task.CompletedTask;

    private Guid Listening;
    public async Task SetWindowAsync(Guid Session, bool Open, CancellationToken Token)
    {
        if (!CanListen) return;
        await Writer.WaitAsync(Token);
        try
        {
            if (!Open && Listening != Session) return;
            Listening = Open ? Session : Guid.Empty;
            var Command = Encoding.ASCII.GetBytes(Listening.ToString("N"));
            await Socket.SendAsync(Command.AsMemory(), WebSocketMessageType.Text, true, Token);
        }
        catch (WebSocketException) { Socket.Abort(); }
        finally { Writer.Release(); }
    }

    private readonly SemaphoreSlim Writer = new(1, 1);
    private async Task SendAsync(ReadOnlyMemory<byte> Data, WebSocketMessageType Type, CancellationToken Token)
    {
        await Writer.WaitAsync(Token);
        try
        {
            Listening = Guid.Empty;
            await Socket.SendAsync(Data, Type, true, Token);
        }
        finally { Writer.Release(); }
    }
    public IAsyncEnumerable<AudioChunk> ReceiveAudioAsync(CancellationToken Token) => throw new NotSupportedException();
}
