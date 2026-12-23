namespace Assister.Voice;

/// <summary>Evidence for one authenticated device on the current controller connection.</summary>
public sealed record RealTimeTransportCapabilities(
    bool SessionProtocolNegotiated,
    bool IndependentAudio,
    bool PlaybackGenerationFencing,
    bool PrivateMicrophoneActive,
    TimeSpan? RemainingDeviceGrant)
{
    public string? GetIncompatibility()
    {
        if (!SessionProtocolNegotiated) return "The controller has not negotiated the session protocol.";
        if (!IndependentAudio) return "The device cannot capture and play audio independently.";
        if (!PlaybackGenerationFencing) return "The transport cannot fence interrupted playback.";
        if (!PrivateMicrophoneActive) return "The device has not confirmed private listening.";
        if (RemainingDeviceGrant is not { } Remaining || Remaining <= TimeSpan.Zero)
            return "There is no active device microphone grant.";
        return null;
    }

    public TimeSpan BoundLifetime(TimeSpan ConfiguredLimit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ConfiguredLimit, TimeSpan.Zero);
        if (GetIncompatibility() is { } Reason) throw new InvalidOperationException(Reason);
        return RemainingDeviceGrant!.Value < ConfiguredLimit ? RemainingDeviceGrant.Value : ConfiguredLimit;
    }
}
