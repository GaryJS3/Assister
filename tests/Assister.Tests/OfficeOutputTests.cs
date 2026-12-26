using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Assister.Contracts;
using Assister.Satellites;
using Microsoft.Extensions.Logging.Abstractions;

namespace Assister.Tests;

public sealed class OfficeOutputTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlertRequiresLocalUnmutedDeviceAndCompleteReceiptBeforeOptionalListening(bool Listen)
    {
        using var Timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var Token = Timeout.Token;
        using var Listener = new TcpListener(IPAddress.Loopback, 0);
        Listener.Start();
        async Task<(WebSocket, WebSocket)> Pair()
        {
            var Client = new TcpClient();
            await Client.ConnectAsync((IPEndPoint)Listener.LocalEndpoint, Token);
            var Server = await Listener.AcceptTcpClientAsync(Token);
            return (WebSocket.CreateFromStream(Server.GetStream(), true, null, TimeSpan.Zero),
                WebSocket.CreateFromStream(Client.GetStream(), false, null, TimeSpan.Zero));
        }
        var (Controller, Host) = await Pair();
        var (Data, Device) = await Pair();
        using var A = Controller;
        using var B = Host;
        using var C = Data;
        using var D = Device;
        var Manager = new SatelliteManager();
        var Output = new OfficeOutput("unit", Controller, Listen);
        var Serving = Output.RunAsync(Manager, Token);
        var Commands = new System.Collections.Concurrent.ConcurrentQueue<JsonElement>();
        ConfirmedWakeLink? Link = null;
        Link = new("unit", "", new(new("localhost", 1, 1)), Command =>
        {
            var Message = JsonSerializer.SerializeToElement(Command);
            Commands.Enqueue(Message);
            if (Message.GetProperty("type").GetString() is not ("alert_start" or "reply_cancel")) return Task.CompletedTask;
            Link!.Report(JsonSerializer.SerializeToElement(new { session = uint.MaxValue,
                reply = Message.GetProperty("reply").GetUInt32(), state = Message.GetProperty("type").GetString() == "reply_cancel" ? "cancelled" : "ready",
                taken = 0, played = 0, gaps = 0 }));
            return Task.CompletedTask;
        }, NullLogger.Instance, Timeout, ListenAfterAlert: Listen);
        var Listening = Link.ReceiveAsync(Data, Link.Epoch, Token);
        var Alerts = Link.ReceiveAlertsAsync(Host, Token);
        Assert.True(Manager.State(Output.SatelliteId).Capabilities.AnnouncementPlayback);
        Assert.False(Manager.State(Output.SatelliteId).Capabilities.Microphone);
        Task<bool> Announce() => Manager.AnnounceAsync(Output.SatelliteId, "Reminder: test.", new Speech(), Token,
            RequireVolume: true, Importance: AnnouncementImportance.Alarm);
        Assert.False(await Announce());
        Assert.Empty(Commands);
        Link.SetAlertReady(true);
        while (Manager.IsBusy(Output.SatelliteId)) await Task.Delay(5, Token);
        var Delivery = Announce();
        var Packet = new byte[4200];
        var Frame = await Device.ReceiveAsync(Packet.AsMemory(), Token);
        Assert.Equal(19 + 960, Frame.Count);
        Assert.Equal(8, Packet[0]);
        var Start = Assert.Single(Commands);
        Assert.Equal("alert_start", Start.GetProperty("type").GetString());
        Assert.Equal(uint.MaxValue, Start.GetProperty("session").GetUInt32());
        var Reply = BinaryPrimitives.ReadUInt32BigEndian(Packet.AsSpan(5));
        Assert.Equal(Start.GetProperty("reply").GetUInt32(), Reply);
        await Device.ReceiveAsync(Packet.AsMemory(), Token);
        Assert.Equal(9, Packet[0]);
        Assert.False(Delivery.IsCompleted);
        Assert.Null(Link.Grant(1, 1, null, false, 0, []));
        Link.Report(JsonSerializer.SerializeToElement(new { session = uint.MaxValue, reply = Reply,
            state = "finished", taken = 1, played = 480, gaps = 0 }));
        Assert.True(await Delivery);
        if (Listen)
        {
            int Lit(JsonElement Command) => Command.GetProperty("type").GetString() == "leds"
                ? Command.GetProperty("leds").EnumerateArray().Count(Led => Led.GetProperty("b").GetInt32() > 0) : -1;
            while (!Commands.Any(Command => Lit(Command) == 11)) await Task.Delay(10, Token);
            Assert.Contains(Commands, Command => Lit(Command) == 12);
            var Open = Assert.Single(Commands, Command => Command.GetProperty("type").GetString() == "alert_listen");
            Assert.Equal(Reply, Open.GetProperty("reply").GetUInt32());
            var Playback = Manager.Events(Output.SatelliteId).Last(Event => Event.Type == "Announcement completed").SessionId!.Value;
            async Task Respond(string Words)
            {
                byte[] Response = [.. Playback.ToByteArray(), .. System.Text.Encoding.UTF8.GetBytes(Words)];
                await Host.SendAsync(Response.AsMemory(), WebSocketMessageType.Binary, true, Token);
            }
            await Respond("turn on the lights");
            await Respond("dismiss the missing timer");
            await Respond("thank you");
            while (!Commands.Any(Command => Command.GetProperty("type").GetString() == "listen_close")) await Task.Delay(10, Token);
            Assert.Contains(Commands, Command => Lit(Command) == 0);
        }
        else Assert.True(await Manager.AcknowledgeAsync(Output.SatelliteId, "dismiss alert", Token));
        Assert.Empty(Manager.PendingAnnouncementIds);

        // A lost output link must not mark the next timer as delivered.
        var Interrupted = Announce();
        await Device.ReceiveAsync(Packet.AsMemory(), Token);
        Assert.Equal(8, Packet[0]);
        await Device.ReceiveAsync(Packet.AsMemory(), Token);
        Assert.Equal(9, Packet[0]);
        await Host.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", Token);
        await Serving;
        await Assert.ThrowsAsync<IOException>(() => Interrupted);
        Assert.Empty(Manager.PendingAnnouncementIds);
        Assert.Empty(Manager.ConnectedIds);
        await Controller.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Alerts);
        Assert.Equal("reply_cancel", Commands.Last().GetProperty("type").GetString());
        await Device.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", Token);
        await Listening;
    }

    private sealed class Speech : ITextToSpeechProvider
    {
        public async IAsyncEnumerable<AudioChunk> SynthesizeAsync(string Text, TextToSpeechOptions Options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken Token)
        {
            await Task.Yield();
            yield return new(new byte[320], 16000, 2, 1);
        }
    }
}
