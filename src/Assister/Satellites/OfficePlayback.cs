using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text.Json;
using Assister.Contracts;
using Assister.Voice;

namespace Assister.Satellites;

// One writer per reply. The next reply cannot start until a terminal device
// report and the previous writer's exit. Control never waits for queue space.
internal sealed class OfficePlayback(WebSocket Socket, Func<object, Task> Send, Func<TimeSpan> Remaining,
    Action Abort, int VoiceDivisor = 1, ILogger? Log = null, bool Ring = false) : ILiveVoiceEndpoint
{
    public const string Feature = "assister_duplex_v1";
    public RealTimeTransportCapabilities Capabilities => new(true, true, true, Remaining() > TimeSpan.Zero, Remaining());
    public int OutputRate => 48000;
    public LiveEchoReference EchoReference { get; } = new();
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);
    private const int LegacyCapacity = 6;
    private const int MaxCapacity = 12;
    private readonly object Sync = new();
    private readonly SemaphoreSlim Writer = new(1, 1);
    private Transmission? Current;
    private uint High;

    public bool HasStarted(LiveReply Reply)
    {
        lock (Sync) return Current?.Reply == Reply && Current.Taken > 0;
    }

    private sealed class Transmission(LiveReply Key)
    {
        public readonly LiveReply Reply = Key;
        public readonly SemaphoreSlim Credit = new(0, MaxCapacity);
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<PlaybackReceipt> Terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly byte[] Packet = new byte[4115];
        public int Count;
        public uint Sequence, Samples, Taken, Played;
        public volatile bool Ending, Cancelled;
        public bool Lowered;
    }

    public void Report(JsonElement Message)
    {
        var Reply = new LiveReply(Message.GetProperty("session").GetUInt32(), Message.GetProperty("reply").GetUInt32());
        lock (Sync)
        {
            if (Current is not { } Tx || Tx.Reply != Reply || Tx.Terminal.Task.IsCompleted) return;
            var Status = Message.GetProperty("state").GetString();
            var Played = Message.GetProperty("played").GetUInt32();
            var Taken = Message.GetProperty("taken").GetUInt32();
            if (Played > Tx.Samples || Played < Tx.Played) throw new InvalidDataException("Invalid playback position.");
            Tx.Played = Played;
            if (Status == "cancelled" && Tx.Cancelled || Status == "finished" && Tx.Ending && Played == Tx.Samples)
            {
                var Gaps = Message.GetProperty("gaps").GetUInt32();
                if (Message.TryGetProperty("queue", out var Queue))
                    Log?.LogInformation("Office queue reply={Reply} state={State} peak={Peak} low={Low} gaps={Gaps} ringFrames={RingFrames} session={Session}",
                        Reply.Id, Status, Queue.GetProperty("peak").GetInt32(), Queue.GetProperty("low").GetInt32(), Gaps,
                        Queue.TryGetProperty("ring_frames", out var Ring) && Ring.ValueKind == JsonValueKind.Number &&
                        Ring.TryGetInt32(out var Frames) ? Frames : null, Reply.Session);
                Tx.Terminal.TrySetResult(new(Reply, Status == "cancelled", Played, Gaps));
                return;
            }
            if (Status == "ready" && Taken == 0)
            {
                // A volume change can repeat ready before the first mixer read.
                // Grant the advertised window exactly once per reply.
                if (Tx.Ready.Task.IsCompleted) return;
                var Capacity = Message.TryGetProperty("capacity", out var Value) ? Value.GetInt32() : LegacyCapacity;
                if (Capacity < 1) throw new InvalidDataException("Invalid playback capacity.");
                Tx.Credit.Release(Math.Min(Capacity, MaxCapacity));
                Tx.Ready.SetResult();
            }
            else if (Status == "playing" && Taken >= Tx.Taken && Taken <= Tx.Sequence)
            {
                if (Message.TryGetProperty("duck", out var Duck) && Tx.Lowered != Duck.GetBoolean())
                {
                    Tx.Lowered = Duck.GetBoolean();
                    Log?.LogInformation("Office volume reply={Reply} lowered={Lowered} taken={Taken}", Reply.Id, Tx.Lowered, Taken);
                }
                if (Taken > Tx.Taken) Tx.Credit.Release((int)(Taken - Tx.Taken));
                Tx.Taken = Taken;
            }
            else throw new InvalidDataException("Unexpected playback status.");
        }
    }

    public Task StartAsync(LiveReply Reply, CancellationToken Token) => StartAsync(Reply, false, Token);
    public Task StartPromptAsync(LiveReply Reply, CancellationToken Token) => StartAsync(Reply, true, Token);

    private async Task StartAsync(LiveReply Reply, bool Prompt, CancellationToken Token)
    {
        var Tx = new Transmission(Reply);
        lock (Sync)
        {
            if (Current is { } Previous && !Previous.Terminal.Task.IsCompleted || Reply.Id <= High || Reply.Session == 0)
                throw new InvalidOperationException("Invalid reply start.");
            High = Reply.Id;
            Current = Tx;
        }
        await Send(new { type = "reply_start", session = Reply.Session, reply = Reply.Id, rate = OutputRate, prompt = Prompt });
        await Acknowledge(Tx.Ready.Task, Token);
        await PaintAsync(80, 20, 140, 3);
    }

    // Static frames let the firmware clear the ring locally on grant expiry.
    // Always replace all twelve pixels, including the dark ones.
    private Task PaintAsync(int Red, int Green, int Blue, int Stride) =>
        Ring ? Send(new
        {
            type = "leds", listening = false,
            leds = Enumerable.Range(0, 12).Select(id => id % Stride == 0
                ? new { id, r = Red, g = Green, b = Blue }
                : new { id, r = 0, g = 0, b = 0 })
        }) : Task.CompletedTask;

    private Transmission Find(LiveReply Reply)
    {
        lock (Sync) return Current?.Reply == Reply ? Current : throw new OperationCanceledException("Retired reply.");
    }

    public async Task WriteAsync(LiveReply Reply, AudioChunk Audio, CancellationToken Token)
    {
        if (Audio.SampleRate != OutputRate || Audio.Channels != 1 || Audio.SampleWidth != 2 || Audio.Pcm.Length % 2 != 0)
            throw new InvalidDataException("Expected mono PCM16 at 48 kHz.");
        await Writer.WaitAsync(Token);
        try
        {
            var Tx = Find(Reply);
            var Block = Audio.Pcm;
            while (!Block.IsEmpty)
            {
                if (Tx.Cancelled || Tx.Ending) throw new OperationCanceledException();
                var Count = Math.Min(4096 - Tx.Count, Block.Length);
                Block[..Count].CopyTo(Tx.Packet.AsMemory(19 + Tx.Count));
                Tx.Count += Count;
                Block = Block[Count..];
                if (Tx.Count == 4096) await PacketAsync(Tx, false, Token);
            }
        }
        finally { Writer.Release(); }
    }

    private async Task PacketAsync(Transmission Tx, bool End, CancellationToken Token)
    {
        if (!End && !await Tx.Credit.WaitAsync(Timeout, Token))
        {
            Abort();
            throw new TimeoutException("Office queue stalled.");
        }
        Token.ThrowIfCancellationRequested();
        lock (Sync)
        {
            if (Current != Tx || Tx.Cancelled || Tx.Ending) throw new OperationCanceledException();
            var Packet = Tx.Packet;
            Packet[0] = End ? (byte)9 : (byte)8;
            BinaryPrimitives.WriteUInt32BigEndian(Packet.AsSpan(1), Tx.Reply.Session);
            BinaryPrimitives.WriteUInt32BigEndian(Packet.AsSpan(5), Tx.Reply.Id);
            BinaryPrimitives.WriteUInt32BigEndian(Packet.AsSpan(9), Tx.Sequence);
            BinaryPrimitives.WriteUInt32BigEndian(Packet.AsSpan(13), Tx.Samples);
            BinaryPrimitives.WriteUInt16BigEndian(Packet.AsSpan(17), (ushort)Tx.Count);
            if (VoiceDivisor > 1)
                for (int I = 19; I < Tx.Count + 19; I += 2)
                    BinaryPrimitives.WriteInt16LittleEndian(Packet.AsSpan(I),
                        (short)(BinaryPrimitives.ReadInt16LittleEndian(Packet.AsSpan(I)) / VoiceDivisor));
            if (End) Tx.Ending = true;
            else { Tx.Sequence++; Tx.Samples += (uint)Tx.Count / 2; }
        }
        if (!End && Tx.Sequence == 1) await PaintAsync(0, 125, 115, 1);
        // Let an in-flight binary message finish intact across a speech cancel.
        using var Limit = new CancellationTokenSource(Timeout);
        try { await Socket.SendAsync(Tx.Packet.AsMemory(0, 19 + Tx.Count), WebSocketMessageType.Binary, true, Limit.Token); }
        catch { Abort(); throw; }
        if (!End) EchoReference.Append48k(Tx.Packet.AsSpan(19, Tx.Count), Tx.Sequence == 1);
        Tx.Count = 0;
    }

    public async Task<PlaybackReceipt> FinishAsync(LiveReply Reply, CancellationToken Token)
    {
        var Tx = Find(Reply);
        await Writer.WaitAsync(Token);
        try
        {
            if (Tx.Count > 0) await PacketAsync(Tx, false, Token);
            await PacketAsync(Tx, true, Token);
        }
        finally { Writer.Release(); }
        await Acknowledge(Tx.Terminal.Task, Token);
        return await Tx.Terminal.Task;
    }

    public async Task<PlaybackReceipt> CancelAsync(LiveReply Reply, CancellationToken Token)
    {
        var Tx = Find(Reply);
        Tx.Cancelled = true;
        await Send(new { type = "reply_cancel", session = Reply.Session, reply = Reply.Id });
        await Acknowledge(Tx.Terminal.Task, Token);
        return await Tx.Terminal.Task;
    }

    public Task DuckAsync(LiveReply Reply, bool Lower, CancellationToken Token)
    {
        Token.ThrowIfCancellationRequested();
        return Send(new { type = "reply_volume", session = Reply.Session, reply = Reply.Id, duck = Lower });
    }

    public Task CloseCaptureAsync(uint Session) => Send(new { type = "listen_close", session = Session });

    public async Task FollowUpAsync(uint Session, TimeSpan Duration)
    {
        await Send(new { type = "listen_idle", session = Session, limit_ms = (int)Duration.TotalMilliseconds });
        await PaintAsync(0, 35, 75, 2);
    }

    public Task ChangeCaptureAsync(uint Previous, uint Fresh, TimeSpan Duration, bool Confirmation) =>
        Send(new { type = "listen_change", previous = Previous, session = Fresh,
            limit_ms = (int)Duration.TotalMilliseconds, confirmation = Confirmation });

    private async Task Acknowledge(Task Receipt, CancellationToken Token)
    {
        try { await Receipt.WaitAsync(Timeout, Token); }
        catch (TimeoutException) { Abort(); throw; }
    }
}
