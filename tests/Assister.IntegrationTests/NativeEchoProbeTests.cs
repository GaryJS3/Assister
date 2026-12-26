using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Assister.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Assister.Speech.Wyoming;
using Assister.Voice;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Assister.IntegrationTests;

public sealed class NativeEchoProbeTests
{
    private const string Secret = "test-only-office-probe-link-token";

    [Fact]
    public async Task HybridKeepsConfidentDecisionsLocalAndFailsClosedIfWhisperDisconnects()
    {
        using var Timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var Listener = new TcpListener(IPAddress.Loopback, 0);
        Listener.Start();
        var Whisper = new WyomingSpeechToTextProvider(new("127.0.0.1", ((IPEndPoint)Listener.LocalEndpoint).Port, 2));
        var Pcm = new byte[OnnxWakeVerifier.SampleBytes];
        Task<(string, bool)> Verify(float Score) => WakeVerification.VerifyHybridAsync(Score, Whisper, Pcm, Timeout.Token);
        Assert.Equal(("reject", false), await Verify(0.1f));
        Assert.Equal(("match", false), await Verify(0.99f));
        Assert.False(Listener.Pending());
        var Pending = Verify(0.8f);
        using (var Peer = await Listener.AcceptTcpClientAsync(Timeout.Token))
        {
            var Reader = new WyomingEventReader(Peer.GetStream());
            Assert.Equal("describe", (await Reader.ReadAsync(Timeout.Token))!.Type);
        }
        Assert.Equal(("unavailable", true), await Pending);
        Timeout.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Verify(1));
    }

    [Theory]
    [InlineData("Hey Jarvis", "match", 0.2f)]
    [InlineData("Hey judge", "reject", 0.8f)]
    public async Task HybridUsesWhisperVerdictForAmbiguousScores(string Transcript, string Outcome, float Score)
    {
        using var Timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var Token = Timeout.Token;
        using var Listener = new TcpListener(IPAddress.Loopback, 0);
        Listener.Start();
        var Whisper = new WyomingSpeechToTextProvider(new("127.0.0.1", ((IPEndPoint)Listener.LocalEndpoint).Port, 2));
        var Pcm = new byte[OnnxWakeVerifier.SampleBytes];
        Pcm[^1] = 23;
        var Pending = WakeVerification.VerifyHybridAsync(Score, Whisper, Pcm, Token);
        using var Peer = await Listener.AcceptTcpClientAsync(Token);
        var Reader = new WyomingEventReader(Peer.GetStream());
        var Writer = new WyomingEventWriter(Peer.GetStream());
        Assert.Equal("describe", (await Reader.ReadAsync(Token))!.Type);
        await Writer.WriteAsync(WyomingEvent.Create("info", new { asr = new[] { new { name = "probe" } } }), Token);
        foreach (var Type in new[] { "transcribe", "audio-start", "audio-chunk", "audio-stop" })
        {
            var Message = await Reader.ReadAsync(Token);
            Assert.Equal(Type, Message!.Type);
            if (Type == "audio-chunk") Assert.Equal(Pcm, Message.Payload.ToArray());
        }
        await Writer.WriteAsync(WyomingEvent.Create("transcript", new { text = Transcript }), Token);
        Assert.Equal((Outcome, true), await Pending);
        Assert.False(Listener.Pending());
    }

    [Theory]
    [InlineData("Hey, Jarvis! Turn on", "match")]
    [InlineData("They harvest apples", "reject")]
    [InlineData("Hey Jarvison", "reject")]
    public async Task PrivateCandidateUsesOnlyVerifier(string Transcript, string Expected)
    {
        using var Timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var Token = Timeout.Token;
        using var Listener = new TcpListener(IPAddress.Loopback, 0);
        Listener.Start();
        await using var Host = new Application(((IPEndPoint)Listener.LocalEndpoint).Port, "0.85");
        var Client = Host.Server.CreateWebSocketClient();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Client.ConnectAsync(new("wss://localhost/control"), Token));
        Client.ConfigureRequest = Request => Request.Headers["X-EM-Token"] = Secret;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Client.ConnectAsync(new("ws://localhost/control"), Token));
        using var Control = await Client.ConnectAsync(new("wss://localhost/control"), Token);
        await Send(Control, new { type = "register", device_id = "office", capabilities = new[] { "mic", "oww_local_only", "assister_wake_probe_v1" } });
        Assert.Equal("ack", (await Read()).GetProperty("type").GetString());
        var Configuration = await Read();
        Assert.Equal("on", Configuration.GetProperty("owwOnDevice").GetString());
        Assert.Equal(0.85f, Configuration.GetProperty("owwThreshold").GetSingle());
        Assert.False(Configuration.GetProperty("wakeSound").GetBoolean());
        using var Data = await Client.ConnectAsync(new("wss://localhost/data"), Token);
        await Send(Data, new { type = "identify", device_id = "office" });
        await Send(Control, new { type = "mute_state", muted = false });
        await Send(Control, new { type = "listen_state", state = "local" });
        Assert.Equal("mic_start", (await Read()).GetProperty("type").GetString());

        await Send(Control, new { type = "wake_probe_stats", frames = 25, notReady = 0, peak = 0.82,
            threshold = 0.975, crossings = 0, drops = 0, errors = 0, sent = 0, missing = 0, blocked = 0, failed = 0 });
        Assert.False(Listener.Pending());
        var Pcm = new byte[51200];
        Pcm[0] = 3;
        Pcm[^1] = 9;
        var Candidate = new { type = "wake_candidate", id = 37, score = 0.85, pcm = Pcm };
        await Send(Control, Candidate);
        using var Peer = await Listener.AcceptTcpClientAsync(Token);
        var Reader = new WyomingEventReader(Peer.GetStream());
        var Writer = new WyomingEventWriter(Peer.GetStream());
        Assert.Equal("describe", (await Reader.ReadAsync(Token))!.Type);
        await Writer.WriteAsync(WyomingEvent.Create("info", new { asr = new[] { new { name = "probe" } } }), Token);
        foreach (var Type in new[] { "transcribe", "audio-start", "audio-chunk", "audio-stop" })
        {
            var Message = await Reader.ReadAsync(Token);
            Assert.Equal(Type, Message!.Type);
            if (Type == "audio-chunk") Assert.Equal(Pcm, Message.Payload.ToArray());
        }
        await Writer.WriteAsync(WyomingEvent.Create("transcript", new { text = Transcript }), Token);
        var Result = await Read();
        Assert.Equal("wake_probe_result", Result.GetProperty("type").GetString());
        Assert.Equal(Expected, Result.GetProperty("outcome").GetString());
        Assert.Equal(37, Result.GetProperty("id").GetInt64());
        await Send(Control, Candidate);
        await Assert.ThrowsAsync<IOException>(async () => await Read());
        Assert.False(Timeout.IsCancellationRequested);
        Assert.False(Listener.Pending());

        async Task Send(WebSocket Socket, object Value)
        {
            var Bytes = JsonSerializer.SerializeToUtf8Bytes(Value);
            await Socket.SendAsync(Bytes.AsMemory(0, 5), WebSocketMessageType.Text, false, Token);
            await Socket.SendAsync(Bytes.AsMemory(5), WebSocketMessageType.Text, true, Token);
        }
        async Task<JsonElement> Read()
        {
            var Bytes = new byte[4096];
            var Reply = await Control.ReceiveAsync(Bytes.AsMemory(), Token);
            return JsonSerializer.Deserialize<JsonElement>(Bytes.AsSpan(0, Reply.Count));
        }
    }

    [Theory]
    [InlineData("kitchen", "local", false, 51200)]
    [InlineData("office", "stream", false, 51200)]
    [InlineData("office", "local", true, 51200)]
    [InlineData("office", "local", false, 51199)]
    [InlineData("office", "local", false, 60000)]
    public async Task RejectsBeforeTranscription(string Device, string State, bool Muted, int Size)
    {
        using var Timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var Token = Timeout.Token;
        using var Listener = new TcpListener(IPAddress.Loopback, 0);
        Listener.Start();
        await using var Host = new Application(((IPEndPoint)Listener.LocalEndpoint).Port);
        var Client = Host.Server.CreateWebSocketClient();
        Client.ConfigureRequest = Request => Request.Headers["X-EM-Token"] = Secret;
        using var Control = await Client.ConnectAsync(new("wss://localhost/control"), Token);
        await Send(new { type = "register", device_id = Device, capabilities = new[] { "mic", "oww_local_only", "assister_wake_probe_v1" } });
        var Bytes = new byte[4096];
        if (Device == "office")
        {
            await Control.ReceiveAsync(Bytes.AsMemory(), Token);
            await Control.ReceiveAsync(Bytes.AsMemory(), Token);
            await Send(new { type = "mute_state", muted = Muted });
            await Send(new { type = "listen_state", state = State });
            if (!Muted && State == "local") await Control.ReceiveAsync(Bytes.AsMemory(), Token);
            await Send(new { type = "wake_candidate", id = 1, score = 0.99, pcm = new byte[Size] });
        }
        await Assert.ThrowsAsync<IOException>(async () => await Control.ReceiveAsync(Bytes.AsMemory(), Token));
        Assert.False(Listener.Pending());
        async Task Send(object Value) => await Control.SendAsync(JsonSerializer.SerializeToUtf8Bytes(Value).AsMemory(), WebSocketMessageType.Text, true, Token);
    }

    [Theory]
    [InlineData("feedback")]
    [InlineData("retry")]
    [InlineData("question")]
    [InlineData("silence")]
    [InlineData("mute")]
    [InlineData("gap")]
    [InlineData("stale")]
    [InlineData("duplex")]
    [InlineData("duplicate")]
    [InlineData("wrong")]
    [InlineData("lost")]
    [InlineData("expired")]
    [InlineData("muted")]
    [InlineData("tagged")]
    [InlineData("stalled")]
    [InlineData("pilot")]
    [InlineData("pilot-louder")]
    [InlineData("pilot-window")]
    [InlineData("office-error")]
    [InlineData("office-success")]
    public async Task ConfirmedAudioIsBoundToOneSession(string Scenario)
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var Token = Deadline.Token;
        using var Listener = new TcpListener(IPAddress.Loopback, 0);
        Listener.Start();
        var History = Path.GetTempFileName();
        var Office = Scenario is "office-error" or "office-success";
        var Pilot = Office || Scenario is "pilot" or "pilot-louder" or "pilot-window";
        int? Divisor = Scenario == "pilot-louder" ? 4 : null;
        using var Second = new TcpListener(IPAddress.Loopback, 0);
        if (Pilot) Second.Start();
        var Tagged = Pilot || Scenario is "tagged" or "stalled";
        var Bench = Tagged || Scenario is "duplex" or "duplicate" or "wrong" or "lost" or "expired" or "muted";
        var Fixture = Bench && !Pilot ? Path.GetTempFileName() : null;
        if (Fixture != null) File.WriteAllBytes(Fixture, Enumerable.Repeat((byte)4, Tagged ? 96000 : 40000).ToArray());
        await using var Host = new Application(((IPEndPoint)Listener.LocalEndpoint).Port, "0.85", History, Fixture,
            Pilot ? ((IPEndPoint)Second.LocalEndpoint).Port : null, Divisor, Office);
        var Client = Host.Server.CreateWebSocketClient();
        Client.ConfigureRequest = Request => Request.Headers["X-EM-Token"] = Secret;
        using var Control = await Client.ConnectAsync(new("wss://localhost/control"), Token);
        await Send(Control, new { type = "register", device_id = "office",
            capabilities = new[] { "mic", "oww_local_only", "assister_wake_probe_v1", "assister_confirm_v1", "output_chain",
                Tagged ? "assister_duplex_v1" : "legacy", Office || Scenario == "pilot-window" ? "leds" : "no-ring" } });
        var Ack = await Read();
        var Epoch = Ack.GetProperty("epoch").GetString();
        Assert.False(string.IsNullOrEmpty(Epoch));
        await Read();
        var Ready = new DataLinkReady();
        Host.Services.GetRequiredService<ILoggerFactory>().AddProvider(Ready);
        using var Data = await Client.ConnectAsync(new("wss://localhost/data"), Token);
        await Send(Data, new { type = "identify", device_id = "office", epoch = Scenario == "stale" ? "old" : Epoch });
        // The two sockets are independent. Completing the client write does
        // not guarantee the server has attached the data channel to this epoch.
        if (Scenario != "stale") await Ready.Attached.Task.WaitAsync(Token);
        await Send(Control, new { type = "mute_state", muted = false });
        await Send(Control, new { type = "listen_state", state = "local" });
        await Read();
        await Send(Control, new { type = "wake_candidate", id = 100, score = 0.90, pcm = new byte[51200] });
        await Answer("Hey Jarvis");
        var Result = await Read();
        if (Scenario == "stale")
        {
            Assert.Equal(JsonValueKind.Null, Result.GetProperty("session").ValueKind);
            File.Delete(History);
            return;
        }
        var Session = Result.GetProperty("session").GetUInt32();
        Assert.NotEqual(0u, Session);
        if (Bench)
        {
            Assert.Contains("output_chain", Ack.GetProperty("features").EnumerateArray().Select(Item => Item.GetString()));
            var Frame = new byte[2567];
            Frame[0] = 7;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(Frame.AsSpan(1), Scenario == "wrong" ? Session + 1 : Session);
            async Task Mic(byte Sequence)
            {
                Frame[6] = Sequence;
                await Data.SendAsync(Frame.AsMemory(), WebSocketMessageType.Binary, true, Token);
            }
            if (Scenario != "expired") await Mic(0);
            if (Scenario == "duplicate") await Mic(0);
            if (Scenario == "muted") await Send(Control, new { type = "mute_state", muted = true });
            if (Scenario == "lost") await Data.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", Token);
            if (Pilot)
            {
                Assert.Equal(18000, Result.GetProperty("limit_ms").GetInt32());
                if (Office)
                {
                    Assert.All((await Read()).GetProperty("leds").EnumerateArray(),
                        Pixel => Assert.Equal(160, Pixel.GetProperty("b").GetInt32()));
                    Assert.Equal(17, (await Read()).GetProperty("reply").GetInt32());
                    await Drain(17, "awake");
                    Assert.InRange((await Read()).GetProperty("limit_ms").GetInt32(), 1, 18000);
                }
                for (byte I = 1; I < 19; I++)
                {
                    Frame.AsSpan(7).Fill(I is >= 4 and < 8 ? (byte)6 : (byte)0);
                    await Mic(I);
                }
                await Answer(Scenario == "office-success" ? "Temperature" : "Forecast");
                var Start = await Read();
                Assert.Equal("reply_start", Start.GetProperty("type").GetString());
                if (Office)
                {
                    Assert.Equal(18, Start.GetProperty("reply").GetInt32());
                    var Failed = Scenario == "office-error";
                    await Drain(18, Failed ? "error" : "confirmed");
                    var Reds = new HashSet<int>();
                    var Greens = new HashSet<int>();
                    while (true)
                    {
                        var Event = await Read();
                        if (Event.GetProperty("type").GetString() == "reply_start")
                        {
                            Assert.Equal(19, Event.GetProperty("reply").GetInt32());
                            break;
                        }
                        var Pixels = Event.GetProperty("leds");
                        if (Pixels.EnumerateArray().All(P => P.GetProperty("g").GetInt32() > 0 && P.GetProperty("b").GetInt32() == 0))
                            Greens.Add(Pixels[0].GetProperty("g").GetInt32());
                        if (Pixels.EnumerateArray().All(P => P.GetProperty("r").GetInt32() > 0))
                            Reds.Add(Pixels[0].GetProperty("r").GetInt32());
                    }
                    Assert.True((Failed ? Reds : Greens).Count >= 2);
                    Assert.Empty(Failed ? Greens : Reds);
                    await Drain(19, "awake");
                    Assert.InRange((await Read()).GetProperty("limit_ms").GetInt32(), 1, 5000);
                    for (var Count = 11; Count >= (Failed ? 10 : 1); Count--)
                        Assert.Equal(Count, (await Read()).GetProperty("leds").EnumerateArray()
                            .Count(P => P.GetProperty("b").GetInt32() == 160));
                    if (Failed) await Send(Control, new { type = "mute_state", muted = true });
                    else
                    {
                        Assert.Equal(20, (await Read()).GetProperty("reply").GetInt32());
                        await Drain(20, "goodbye");
                        Assert.InRange((await Read()).GetProperty("limit_ms").GetInt32(), 1, 250);
                        JsonElement Last;
                        do { Last = await Read(); } while (Last.GetProperty("type").GetString() == "leds");
                        Assert.Equal("listen_close", Last.GetProperty("type").GetString());
                    }
                    File.Delete(History);
                    return;
                }
                Assert.Equal(17, Start.GetProperty("reply").GetInt32());
                Task Status(string State, int Taken) => Send(Control, new { type = "reply_status", session = Session,
                    reply = 17, state = State, taken = Taken, played = 0, gaps = 0 });
                var Window = Scenario == "pilot-window" ? 12 : 6;
                if (Scenario == "pilot-window")
                {
                    for (var I = 0; I < 2; I++)
                        await Send(Control, new { type = "reply_status", session = Session,
                            reply = 17, state = "ready", taken = 0, played = 0, capacity = Window });
                }
                else await Status("ready", 0);
                if (Scenario == "pilot-window")
                {
                    var Processing = await Read();
                    Assert.Equal("leds", Processing.GetProperty("type").GetString());
                    var Pixels = Processing.GetProperty("leds");
                    Assert.Equal(12, Pixels.GetArrayLength());
                    for (var Index = 0; Index < 12; Index++)
                    {
                        Assert.Equal(Index, Pixels[Index].GetProperty("id").GetInt32());
                        Assert.Equal(Index % 2 == 0 ? 160 : 0, Pixels[Index].GetProperty("b").GetInt32());
                        Assert.Equal(Index % 2 == 0 ? 0 : 160, Pixels[Index].GetProperty("g").GetInt32());
                        Assert.Equal(0, Pixels[Index].GetProperty("r").GetInt32());
                    }
                }
                await Synthesize();
                if (Scenario == "pilot-window")
                {
                    JsonElement Pixels;
                    do { Pixels = (await Read()).GetProperty("leds"); }
                    while (Pixels.EnumerateArray().Any(P => P.GetProperty("b").GetInt32() != 0));
                    Assert.All(Pixels.EnumerateArray(), Pixel => Assert.Equal(160, Pixel.GetProperty("g").GetInt32()));
                }
                var Packet = new byte[4115];
                var Output = new byte[4096 * Window];
                for (int I = 0; I < Window; I++)
                {
                    var Part = await Data.ReceiveAsync(Packet.AsMemory(), Token);
                    Assert.Equal(4115, Part.Count);
                    Assert.Equal(8, Packet[0]);
                    Packet.AsSpan(19).CopyTo(Output.AsSpan(I * 4096));
                }
                Assert.Equal(20000 / (Divisor ?? 10), BinaryPrimitives.ReadInt16LittleEndian(Output));
                // Repeating ready must not mint more credits. Cancellation
                // below must still work after the window fills again.
                var Next = Data.ReceiveAsync(Packet.AsMemory(), Token).AsTask();
                await Task.Delay(100, Token);
                Assert.False(Next.IsCompleted);
                await Status("playing", 3);
                Assert.Equal(4115, (await Next).Count);
                Assert.Equal((uint)Window, BinaryPrimitives.ReadUInt32BigEndian(Packet.AsSpan(9)));
                // Replay three loud frames from actual outgoing packets. Only
                // the later two independent frames should reach recognition.
                for (byte I = 0; I < 14; I++)
                {
                    Frame.AsSpan(7).Clear();
                    if (I < 3)
                        for (var J = 0; J < 1280; J++)
                            Output.AsSpan((I * 1280 + J) * 6, 2).CopyTo(Frame.AsSpan(7 + 2 * J));
                    await Mic((byte)(19 + I));
                }
                for (byte I = 33; I < 46; I++)
                {
                    Frame.AsSpan(7).Fill(I < 35 ? (byte)8 : (byte)0);
                    await Mic(I);
                }
                JsonElement Volume;
                do { Volume = await Read(); } while (Volume.GetProperty("type").GetString() == "leds");
                Assert.True(Volume.GetProperty("duck").GetBoolean());
                if (Scenario == "pilot-window")
                {
                    var Mixed = (await Read()).GetProperty("leds").EnumerateArray().ToArray();
                    Assert.Equal(6, Mixed.Count(Pixel => Pixel.GetProperty("g").GetInt32() == 160));
                    Assert.Equal(6, Mixed.Count(Pixel => Pixel.GetProperty("b").GetInt32() == 160));
                }
                await Answer("So", Listener, 17);
                await Answer("Stop", Second, 17);
                if (Scenario == "pilot-window")
                    Assert.All((await Read()).GetProperty("leds").EnumerateArray(),
                        Pixel => Assert.Equal(0, Pixel.GetProperty("g").GetInt32() + Pixel.GetProperty("b").GetInt32()));
                Assert.Equal("listen_close", (await Read()).GetProperty("type").GetString());
                Assert.Equal("reply_cancel", (await Read()).GetProperty("type").GetString());
                if (Scenario == "pilot-window")
                    await Send(Control, new { type = "reply_status", session = Session, reply = 17,
                        state = "cancelled", taken = 3, played = 0, gaps = 0,
                        queue = new { peak = 12, low = 9, ring_frames = 4096 } });
                else await Status("cancelled", 3);
                Assert.Empty(File.ReadAllBytes(History));
                File.Delete(History);
                return;
            }
            if (Tagged)
            {
                Assert.Equal(8000, Result.GetProperty("limit_ms").GetInt32());
                var Start = await Read();
                Assert.Equal(17, Start.GetProperty("reply").GetInt32());
                Task Report(int Reply, string State, int Taken = 0, int Played = 0) =>
                    Send(Control, new { type = "reply_status", session = Session, reply = Reply, state = State, taken = Taken, played = Played, gaps = 0 });
                await Report(17, "ready");
                await Mic(1);
                Assert.True((await Read()).GetProperty("duck").GetBoolean());
                await Mic(2);
                Assert.False((await Read()).GetProperty("duck").GetBoolean());
                if (Scenario == "stalled")
                    await Assert.ThrowsAsync<IOException>(async () => await Read());
                else
                {
                    var Packet = new byte[4115];
                    for (int I = 1; I <= 10; I++)
                    {
                        await Data.ReceiveAsync(Packet.AsMemory(), Token);
                        Assert.Equal(8, Packet[0]);
                        await Report(17, "playing", I);
                        await Task.Delay(60, Token);
                    }
                    Assert.Equal("reply_cancel", (await Read()).GetProperty("type").GetString());
                    await Report(17, "cancelled");
                    Assert.Equal(18, (await Read()).GetProperty("reply").GetInt32());
                    await Report(18, "ready");
                    Assert.Equal(17, (await Read()).GetProperty("reply").GetInt32());
                    await Report(17, "finished", 99, 200000);
                    int Count = 0, Offset = 0;
                    while (true)
                    {
                        var Part = await Data.ReceiveAsync(Packet.AsMemory(), Token);
                        if (BinaryPrimitives.ReadUInt32BigEndian(Packet.AsSpan(5)) == 17) continue;
                        Assert.Equal(Session, BinaryPrimitives.ReadUInt32BigEndian(Packet.AsSpan(1)));
                        Assert.Equal(Count, BinaryPrimitives.ReadInt32BigEndian(Packet.AsSpan(9)));
                        Assert.Equal(Offset, BinaryPrimitives.ReadInt32BigEndian(Packet.AsSpan(13)));
                        Assert.Equal(Part.Count - 19, BinaryPrimitives.ReadUInt16BigEndian(Packet.AsSpan(17)));
                        if (Packet[0] == 9) { Assert.Equal(19, Part.Count); break; }
                        Assert.Equal(8, Packet[0]);
                        Offset += (Part.Count - 19) / 2;
                        await Report(18, "playing", ++Count);
                    }
                    Assert.Equal(72000, Offset);
                    await Report(18, "finished", Count, Offset);
                    await Mic(3);
                    Assert.Equal("listen_close", (await Read()).GetProperty("type").GetString());
                    await Answer("Actually, tomorrow.");
                }
            }
            else if (Scenario == "duplex")
            {
                var Bytes = new byte[4097];
                int Total = 0;
                byte Sequence = 1;
                while (true)
                {
                    var Part = await Data.ReceiveAsync(Bytes.AsMemory(), Token);
                    Assert.True(Part.EndOfMessage);
                    if (Bytes[0] == 3) { Assert.Equal(1, Part.Count); break; }
                    Assert.Equal(2, Bytes[0]);
                    Assert.Equal(Math.Min(4096, 120000 - Total), Part.Count - 1);
                    Assert.True(Bytes.AsSpan(1, Part.Count - 1).IndexOfAnyExcept((byte)4) == -1);
                    Total += Part.Count - 1;
                    await Mic(Sequence++);
                }
                Assert.Equal(120000, Total);
                await Send(Control, new { type = "playback_stats", periods = 30, underruns = 0 });
                await Mic(Sequence);
                Assert.Equal("listen_close", (await Read()).GetProperty("type").GetString());
                await Answer("Actually, tomorrow.");
            }
            else await Assert.ThrowsAsync<IOException>(async () => await Read());
            Assert.Empty(File.ReadAllBytes(History));
            File.Delete(Fixture!);
            File.Delete(History);
            return;
        }
        if (Scenario == "mute")
            await Send(Control, new { type = "mute_state", muted = true });
        else
        {
            var Frame = new byte[2567];
            Frame[0] = 7;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(Frame.AsSpan(1), Session);
            for (byte I = 0; I < (Scenario == "silence" ? 54 : 17); I++)
            {
                Frame[6] = Scenario == "gap" ? (byte)1 : I;
                Frame.AsSpan(7).Fill(I < 6 && Scenario != "silence" ? (byte)4 : (byte)0);
                await Data.SendAsync(Frame.AsMemory(), WebSocketMessageType.Binary, true, Token);
                if (Scenario == "gap") break;
            }
            if (Scenario != "gap")
            {
                var Close = await Read();
                Assert.Equal("listen_close", Close.GetProperty("type").GetString());
                Assert.Equal(Session, Close.GetProperty("session").GetUInt32());
                if (Scenario == "feedback") await Answer("I'm not talking to you.");
                if (Scenario == "question") await Answer("What is a false positive?");
                if (Scenario == "retry")
                {
                    await Answer("Is false positive");
                    await Answer("False positive.");
                }
            }
        }
        while (new FileInfo(History).Length == 0) await Task.Delay(10, Token);
        var Row = await File.ReadAllTextAsync(History, Token);
        Assert.DoesNotContain("talking", Row);
        Assert.Single(Row.Trim().Split('\n'));
        Assert.Equal(Scenario switch
            {
                "feedback" or "retry" => "false_positive",
                "question" => "speech",
                "silence" => "no_speech",
                _ => "revoked"
            },
            JsonSerializer.Deserialize<JsonElement>(Row).GetProperty("Outcome").GetString());
        Assert.False(Listener.Pending());
        File.Delete(History);

        async Task Drain(int Id, string Name)
        {
            var Catalog = Host.Services.GetRequiredService<ToneCatalog>();
            var Cue = Name == "goodbye" ? Catalog.RenderFor(Name, new(ReadOnlyMemory<byte>.Empty, 60000, 2, 1))
                : ToneCatalog.Render(Catalog.Read(Name));
            var Buffer = new byte[4115];
            var Taken = 0;
            var Samples = 0;
            Task Report(string State) => Send(Control, new { type = "reply_status", session = Session,
                reply = Id, state = State, taken = Taken, played = Samples, gaps = 0 });
            await Report("ready");
            if (Id == 18) await Synthesize();
            while (true)
            {
                var Part = await Data.ReceiveAsync(Buffer.AsMemory(), Token);
                if (Buffer[0] == 9) break;
                Assert.Equal(8, Buffer[0]);
                var Count = (Part.Count - 19) / 2;
                for (int I = 0; I < Count && Samples + I < Cue.Pcm.Length / 2; I++)
                {
                    var Offset = (Samples + I) * 2;
                    var Expected = BinaryPrimitives.ReadInt16LittleEndian(Cue.Pcm.Span[Offset..]);
                    if (Name == "goodbye") Expected = (short)(Expected * (0.8 * (1 - (double)Offset / Cue.Pcm.Length)));
                    Assert.Equal(Expected / 10, BinaryPrimitives.ReadInt16LittleEndian(Buffer.AsSpan(19 + 2 * I)));
                }
                Samples += Count;
                Taken++;
                await Report("playing");
            }
            Assert.Equal(Cue.Pcm.Length / 2 + (Id == 18 ? 2048 * 18 : 0), Samples);
            if (Id == 18) await Task.Delay(160, Token);
            await Report("finished");
        }

        async Task Synthesize()
        {
            for (var I = 0; I < 2; I++)
            {
                using var Peer = await Listener.AcceptTcpClientAsync(Token);
                var Reader = new WyomingEventReader(Peer.GetStream());
                var Writer = new WyomingEventWriter(Peer.GetStream());
                Assert.Equal("describe", (await Reader.ReadAsync(Token))!.Type);
                await Writer.WriteAsync(WyomingEvent.Create("info", new { tts = new[] { new { name = "sim" } } }), Token);
                if (I == 0) continue; // streaming capability probe
                Assert.Equal("synthesize", (await Reader.ReadAsync(Token))!.Type);
                var Pcm = new byte[4096 * 18];
                new Random(77).NextBytes(Pcm);
                BinaryPrimitives.WriteInt16LittleEndian(Pcm, 20000);
                await Writer.WriteAsync(WyomingEvent.Create("audio-start", new { rate = 48000, width = 2, channels = 1 }), Token);
                await Writer.WriteAsync(WyomingEvent.Create("audio-chunk", Payload: Pcm), Token);
                await Writer.WriteAsync(WyomingEvent.Create("audio-stop"), Token);
            }
        }
        async Task Answer(string Text, TcpListener? Provider = null, int? ExpectedChunks = null)
        {
            using var Peer = await (Provider ?? Listener).AcceptTcpClientAsync(Token);
            var Reader = new WyomingEventReader(Peer.GetStream());
            var Writer = new WyomingEventWriter(Peer.GetStream());
            Assert.Equal("describe", (await Reader.ReadAsync(Token))!.Type);
            await Writer.WriteAsync(WyomingEvent.Create("info", new { asr = new[] { new { name = "probe" } } }), Token);
            int Count = 0;
            while ((await Reader.ReadAsync(Token))!.Type is { } Type && Type != "audio-stop")
                if (Type == "audio-chunk") Count++;
            if (ExpectedChunks != null) Assert.Equal(ExpectedChunks.Value, Count);
            await Writer.WriteAsync(WyomingEvent.Create("transcript", new { text = Text }), Token);
        }
        async Task Send(WebSocket Socket, object Value) =>
            await Socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(Value).AsMemory(), WebSocketMessageType.Text, true, Token);
        async Task<JsonElement> Read()
        {
            var Bytes = new byte[4096];
            var Reply = await Control.ReceiveAsync(Bytes.AsMemory(), Token);
            return JsonSerializer.Deserialize<JsonElement>(Bytes.AsSpan(0, Reply.Count));
        }
    }

    private sealed class DataLinkReady : ILoggerProvider, ILogger
    {
        public TaskCompletionSource Attached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ILogger CreateLogger(string CategoryName) => this;
        public void Dispose() { }
        public bool IsEnabled(LogLevel Level) => Level == LogLevel.Information;
        public IDisposable? BeginScope<TState>(TState State) where TState : notnull => null;
        public void Log<TState>(LogLevel Level, EventId Id, TState State, Exception? Error, Func<TState, Exception?, string> Format)
        {
            if (Format(State, Error) == "Confirmed wake data link ready") Attached.TrySetResult();
        }
    }

    private sealed class TestAssistant : Simulator, ILiveAssistantCoordinator
    {
        public override Task<RequestResult> ProcessAsync(UserRequest Request, CancellationToken Token) =>
            Task.FromResult(Request.Message.Equals("Temperature", StringComparison.OrdinalIgnoreCase)
                ? new RequestResult("Seventy degrees.", null, "test", Guid.Empty, "succeeded", [], null, 0)
                : new RequestResult("Operation failed.", null, "test", Guid.Empty, "failed", [], null, 0));
        public Task ReportListeningAsync(Guid Run, Assister.Diagnostics.ListeningReport Report) => Task.CompletedTask;
    }

    private class Simulator : ILivePilotCoordinator
    {
        public virtual Task<RequestResult> ProcessAsync(UserRequest Request, CancellationToken Token) => throw new NotSupportedException();
        public async Task<RequestResult> ProcessStreamingAsync(UserRequest Request, Func<string, CancellationToken, Task> OnText,
            CancellationToken Token)
        {
            await OnText("Sunny today.", Token);
            return new("Sunny today.", Request.ConversationId, "test", Guid.NewGuid(), "succeeded", [], null, 0);
        }
    }

    private sealed class Application(int Port, string? DeviceThreshold = null, string? History = null, string? Fixture = null,
        int? StopPort = null, int? Divisor = null, bool Office = false) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder Builder)
        {
            if (Office) Builder.ConfigureServices(Services => Services.AddScoped<ILiveAssistantCoordinator, TestAssistant>());
            else if (StopPort != null) Builder.ConfigureServices(Services => Services.AddScoped<ILivePilotCoordinator, Simulator>());
            Builder.ConfigureAppConfiguration((_, Config) =>
            Config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Assister:DataPath"] = Path.Combine(Path.GetTempPath(), "assister-tests", Guid.NewGuid().ToString()),
                ["NativeEcho:Enabled"] = "true", ["NativeEcho:DeviceId"] = "office", ["NativeEcho:Token"] = Secret,
                ["NativeEcho:VerifierHost"] = "127.0.0.1", ["NativeEcho:VerifierPort"] = Port.ToString(),
                ["NativeEcho:DeviceThreshold"] = DeviceThreshold,
                ["NativeEcho:DuplexFixture"] = Fixture,
                ["NativeEcho:ConversationPilot"] = (!Office && StopPort != null).ToString(),
                ["NativeEcho:Assistant"] = Office.ToString(), ["NativeEcho:Area"] = "office",
                ["NativeEcho:PilotVoiceDivisor"] = Divisor?.ToString(),
                ["NativeEcho:SessionSeconds"] = "18", ["NativeEcho:PiperPort"] = Port.ToString(),
                ["NativeEcho:VerifyStop"] = (StopPort != null).ToString(),
                ["NativeEcho:StopVerifierPort"] = StopPort?.ToString(),
                ["NativeEcho:ConfirmedActivation"] = (History != null).ToString(),
                ["NativeEcho:WakeHistory"] = History, ["NativeEcho:FeedbackPort"] = Port.ToString()
            }));
        }
    }
}
