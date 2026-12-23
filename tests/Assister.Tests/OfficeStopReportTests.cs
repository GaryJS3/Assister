namespace Assister.Tests;

public sealed class OfficeStopReportTests
{
    private const string Stamp = "1001.287000 host probe: Live session=7 intent=Stop elapsedMs=800";
    private const string Trial = """
        999 Stop. attempt 1
        PC origin 1000000 ms UTC
        Live session 7 granted for 18s
        Speaking Stop. at 500 ms
        Live session 7 granted for 18s
        Live session=7 intent=Stop elapsedMs=800
        Office queue reply=17 state=cancelled peak=12 low=6 gaps=0 ringFrames=4096 session=7
        Live session 7 closed after 835 ms turns=1
        Room RMS=-38.0 peak=-34.0 dBFS frames=9
        Mic ms:RMS dBFS
        """;

    [Fact]
    public void SeparatesProtocolAndAcousticTimesAndRetainsNoisyTrials()
    {
        var Levels = "950:-33 1000:-42 1050:-42 1100:-42 1150:-42 1200:-30 1250:-42 1300:-43 1350:-44 1400:-48 1450:-48 1500:-48";
        var Logs = Trial.Replace("Stop.", "Stop ... the tea timer.") + "\n" + Trial + " " + Levels;
        var Row = Assert.Single(OfficeStopReport.Measure(287, [Stamp, Stamp.Replace("session=7", "session=77")], [Logs]));
        Assert.Equal("7,within-250ms,4096,-38.0,True,500,35,250", Row);
    }

    [Theory]
    [InlineData("950:-33 1000:-42 1050:-42 1100:-42 1150:-42 1200:-42")]
    [InlineData("950:-33 1000:-42 1050:-42 1200:-42 1250:-42 1300:-42 1350:-42 1400:-42 1450:-42")]
    [InlineData("950:-48 1000:-48 1050:-48 1100:-48 1150:-48 1200:-48 1250:-48")]
    public void MissingBinsOrSilenceAloneCannotShowFastCancellation(string Levels)
    {
        Assert.Equal("7,no-quiet-evidence,4096,-38.0,True,500,35,",
            Assert.Single(OfficeStopReport.Measure(287, [Stamp], [Trial + " " + Levels])));
    }

    [Fact]
    public void KeepsFailedAttemptsAndRejectsAmbiguousMatches()
    {
        var Rows = OfficeStopReport.Measure(287, [Stamp, Stamp],
            ["998 Stop. attempt 1\n" + Trial, Trial.Replace("intent=Stop", "intent=Ignore")]).ToArray();
        Assert.Equal(3, Rows.Length);
        Assert.StartsWith(",no-grant,", Rows[0]);
        Assert.StartsWith("7,missing-or-ambiguous-time,", Rows[1]);
        Assert.StartsWith("7,no-stop,", Rows[2]);
    }
}
