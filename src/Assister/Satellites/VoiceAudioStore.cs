using System.Collections.Concurrent;
using Assister.Contracts;

namespace Assister.Satellites;

public sealed class VoiceAudioStore : IDisposable
{
    private readonly ConcurrentDictionary<Guid, (byte[] Data, DateTimeOffset Expires)> Audio = new();
    private readonly ConcurrentDictionary<Guid, StreamingAudio> Streams = new();
    private readonly object Gate = new();
    private readonly Timer Cleanup;
    public VoiceAudioStore() => Cleanup = new Timer(_ => RemoveExpired(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    private void RemoveExpired()
    {
        foreach (var Item in Audio.Where(Item => Item.Value.Expires <= DateTimeOffset.UtcNow)) { Audio.TryRemove(Item.Key, out _); }
        foreach (var Item in Streams.Where(Item => Item.Value.Expires <= DateTimeOffset.UtcNow)) Remove(Item.Key);
    }
    public Guid Add(byte[] Wave)
    {
        if (Wave.Length is < 1 or > 8 * 1024 * 1024) { throw new InvalidDataException("Audio object size is invalid."); }
        lock (Gate)
        {
            RemoveExpired();
            if (Audio.Count + Streams.Count >= 16) { throw new InvalidOperationException("Audio storage is full."); }
            var Id = Guid.NewGuid();
            Audio[Id] = (Wave, DateTimeOffset.UtcNow.AddMinutes(2));
            return Id;
        }
    }
    public byte[]? Get(Guid Id) => Audio.TryGetValue(Id, out var Item) && Item.Expires > DateTimeOffset.UtcNow ? Item.Data : null;
    public Guid AddStream(IAsyncEnumerable<AudioChunk> Chunks, CancellationToken Token)
    {
        lock (Gate)
        {
            RemoveExpired();
            if (Audio.Count + Streams.Count >= 16) throw new InvalidOperationException("Audio storage is full.");
            var Id = Guid.NewGuid();
            Streams[Id] = new(Chunks, Token);
            return Id;
        }
    }
    public StreamingAudio? GetStream(Guid Id) => Streams.TryGetValue(Id, out var Item) && Item.Expires > DateTimeOffset.UtcNow ? Item : null;
    public void Remove(Guid Id)
    {
        Audio.TryRemove(Id, out _);
        if (Streams.TryRemove(Id, out var Stream)) Stream.Cancel();
    }
    public void Dispose()
    {
        Cleanup.Dispose();
        foreach (var Id in Streams.Keys) Remove(Id);
    }

    public sealed class StreamingAudio
    {
        private readonly IAsyncEnumerable<AudioChunk> Chunks;
        private readonly CancellationTokenSource Lifetime;
        private readonly ExecutionContext? ProducerContext = ExecutionContext.Capture();
        private readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int Claimed;
        public DateTimeOffset Expires { get; } = DateTimeOffset.UtcNow.AddMinutes(2);
        public DateTimeOffset? FirstPcmWrittenAt { get; private set; }
        public DateTimeOffset? TransferCompletedAt { get; private set; }
        public Task Completion => Done.Task;
        internal StreamingAudio(IAsyncEnumerable<AudioChunk> Chunks, CancellationToken Token)
        {
            this.Chunks = Chunks;
            Lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
            Lifetime.CancelAfter(TimeSpan.FromMinutes(2));
            // The pump can dispose Lifetime while cancellation callbacks run.
            var StreamToken = Lifetime.Token;
            StreamToken.Register(() => Done.TrySetCanceled(StreamToken));
            // Observe failures even when cancellation wins the turn's wait.
            _ = Done.Task.ContinueWith(Task => _ = Task.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        public void Cancel()
        {
            try { Lifetime.Cancel(); } catch (ObjectDisposedException) { }
            if (Interlocked.CompareExchange(ref Claimed, -1, 0) == 0) Lifetime.Dispose();
        }
        public async Task<bool> WriteAsync(Stream Destination, CancellationToken RequestAborted)
        {
            if (Interlocked.CompareExchange(ref Claimed, 1, 0) != 0) return false;
            Task? Transfer = null;
            // Synthesis belongs to the voice run, not to the controller's separate HTTP request.
            if (ProducerContext is not null) ExecutionContext.Run(ProducerContext.CreateCopy(), _ => Transfer = PumpAsync(), null);
            else Transfer = PumpAsync();
            await Transfer!;
            return true;
            async Task PumpAsync()
            {
                using var Abort = RequestAborted.Register(Cancel);
                try
                {
                    var Header = true;
                    await foreach (var Bytes in StreamingWave.Encode48kAsync(Chunks, Lifetime.Token))
                    {
                        await Destination.WriteAsync(Bytes, Lifetime.Token);
                        await Destination.FlushAsync(Lifetime.Token);
                        if (!Header) FirstPcmWrittenAt ??= DateTimeOffset.UtcNow;
                        Header = false;
                    }
                    TransferCompletedAt = DateTimeOffset.UtcNow;
                    Done.TrySetResult();
                }
                catch (Exception Error) { Done.TrySetException(Error); Cancel(); throw; }
                finally { Lifetime.Dispose(); }
            }
        }
    }

    public static async Task<byte[]> WaveAsync(IAsyncEnumerable<AudioChunk> Chunks, CancellationToken Token)
    {
        AudioChunk? Format = null;
        using var Pcm = new MemoryStream();
        await foreach (var Chunk in Chunks.WithCancellation(Token))
        {
            Format ??= Chunk;
            if (Chunk.SampleWidth != 2 || Chunk.SampleRate is < 8000 or > 96000 || Chunk.Channels is < 1 or > 2
                || Chunk.SampleRate != Format.SampleRate || Chunk.Channels != Format.Channels || Chunk.Pcm.Length % (2 * Chunk.Channels) != 0
                || Pcm.Length + Chunk.Pcm.Length > 4 * 1024 * 1024) { throw new InvalidDataException(); }
            Pcm.Write(Chunk.Pcm.Span);
        }
        if (Format is null || Pcm.Length == 0) { throw new InvalidDataException(); }
        using var Wave = new MemoryStream();
        using var Writer = new BinaryWriter(Wave);
        Writer.Write("RIFF"u8); Writer.Write((int)Pcm.Length + 36); Writer.Write("WAVEfmt "u8); Writer.Write(16);
        Writer.Write((short)1); Writer.Write((short)Format.Channels); Writer.Write(Format.SampleRate);
        Writer.Write(Format.SampleRate * Format.Channels * 2); Writer.Write((short)(Format.Channels * 2)); Writer.Write((short)16);
        Writer.Write("data"u8); Writer.Write((int)Pcm.Length); Writer.Write(Pcm.ToArray());
        return Wave.ToArray();
    }

    public static async Task<byte[]> Wave48kAsync(IAsyncEnumerable<AudioChunk> Chunks, CancellationToken Token)
    {
        var Source = await WaveAsync(Chunks, Token);
        var Channels = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(Source.AsSpan(22));
        var Rate = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(Source.AsSpan(24));
        if (Rate == 48000 && Channels == 1) { return Source; }
        var Frames = (Source.Length - 44) / (Channels * 2);
        var Count = checked((int)Math.Ceiling(Frames * 48000.0 / Rate));
        if (Count > (8 * 1024 * 1024 - 44) / 2) { throw new InvalidDataException("Response audio is too large."); }
        var Pcm = new byte[Count * 2];
        double Sample(int Index)
        {
            double Sum = 0;
            for (var Channel = 0; Channel < Channels; Channel++)
                Sum += System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(Source.AsSpan(44 + (Index * Channels + Channel) * 2));
            return Sum / Channels;
        }
        for (var Index = 0; Index < Count; Index++)
        {
            if (Index % 4096 == 0) { Token.ThrowIfCancellationRequested(); }
            var Position = Index * (double)Rate / 48000.0;
            var Left = Math.Min((int)Position, Frames - 1);
            var Right = Math.Min(Left + 1, Frames - 1);
            var Value = Sample(Left) + (Sample(Right) - Sample(Left)) * (Position - Left);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(Pcm.AsSpan(Index * 2), (short)Math.Clamp(Math.Round(Value), short.MinValue, short.MaxValue));
        }
        return await WaveAsync(Output(), Token);
        async IAsyncEnumerable<AudioChunk> Output() { yield return new(Pcm, 48000, 2, 1); await Task.CompletedTask; }
    }
}
