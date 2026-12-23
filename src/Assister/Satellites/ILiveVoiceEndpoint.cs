using Assister.Contracts;
using Assister.Voice;

namespace Assister.Satellites;

public readonly record struct LiveReply(uint Session, uint Id);
public sealed record PlaybackReceipt(LiveReply Reply, bool Cancelled, long PlayedSamples, uint Gaps);
public readonly record struct LiveFrame(uint Session, ushort Sequence, AudioChunk Audio);

internal interface ILiveFeedback
{
    Task ListeningAsync(uint Session, Func<uint> NextId, TimeSpan Window, bool PlayCue, CancellationToken Token, bool FollowUp = false);
    Task GoodbyeAsync(uint Session, Func<uint> NextId, TimeSpan Remaining, CancellationToken Token);
    AudioChunk? ResponseCue(LiveReply Reply, RequestResult Result);
}

// An instance belongs to one authenticated connection. Playback positions are
// conservative mono sample offsets at OutputRate, never packet counts.
public interface ILiveVoiceEndpoint
{
    RealTimeTransportCapabilities Capabilities { get; }
    int OutputRate { get; }
    LiveEchoReference? EchoReference => null;
    bool HasStarted(LiveReply Reply);
    Task StartAsync(LiveReply Reply, CancellationToken Token);
    Task WriteAsync(LiveReply Reply, AudioChunk Audio, CancellationToken Token);
    Task<PlaybackReceipt> FinishAsync(LiveReply Reply, CancellationToken Token);
    Task<PlaybackReceipt> CancelAsync(LiveReply Reply, CancellationToken Token);
    Task DuckAsync(LiveReply Reply, bool Lower, CancellationToken Token);
    Task CloseCaptureAsync(uint Session);
    Task FollowUpAsync(uint Session, TimeSpan Duration);
    Task ChangeCaptureAsync(uint Previous, uint Fresh, TimeSpan Duration, bool Confirmation);
    Task StartPromptAsync(LiveReply Reply, CancellationToken Token);
}
