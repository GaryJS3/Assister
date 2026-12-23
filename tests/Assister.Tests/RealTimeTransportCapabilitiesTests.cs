using Assister.Voice;

namespace Assister.Tests;

public sealed class RealTimeTransportCapabilitiesTests
{
    private static readonly RealTimeTransportCapabilities Capabilities = new(true, true, true, true, TimeSpan.FromSeconds(12));

    [Fact]
    public void BoundsLifetimeByTheRemainingFirmwareGrant()
    {
        Assert.Null(Capabilities.GetIncompatibility());
        Assert.Equal(TimeSpan.FromSeconds(12), Capabilities.BoundLifetime(TimeSpan.FromSeconds(30)));
        Assert.Equal(TimeSpan.FromSeconds(5), Capabilities.BoundLifetime(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void RequiresEveryCapabilityIncludingAValidPrivateGrant()
    {
        RealTimeTransportCapabilities[] Rejected =
        [
            Capabilities with { SessionProtocolNegotiated = false },
            Capabilities with { IndependentAudio = false },
            Capabilities with { PlaybackGenerationFencing = false },
            Capabilities with { PrivateMicrophoneActive = false },
            Capabilities with { RemainingDeviceGrant = null },
            Capabilities with { RemainingDeviceGrant = TimeSpan.Zero }
        ];
        Assert.All(Rejected, Candidate =>
        {
            Assert.NotNull(Candidate.GetIncompatibility());
            Assert.Throws<InvalidOperationException>(() => Candidate.BoundLifetime(TimeSpan.FromSeconds(30)));
        });
    }
}
