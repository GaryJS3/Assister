# Read-only report for Invoke-OfficeSoak. Missing measurements remain blank.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Directory, [string]$TrialCsv)

$ErrorActionPreference = 'Stop'
$start = [long](Get-Content -LiteralPath (Join-Path $Directory 'start'))
$network = Get-Content -LiteralPath (Join-Path $Directory 'network.csv')
$samples = @($network -match '^\d+\.\d+,' | ConvertFrom-Csv -Header Epoch,Latency,Peers)
if (!$samples.Count) { throw 'No socket or ping samples' }
$previous = $null
$first = $null
$maxInterval = 0.0
$missing = $changes = 0
$pings = @(foreach ($sample in $samples) {
    if ($sample.Latency -ne 'miss') { [double]$sample.Latency }
    if ($previous) { $maxInterval = [math]::Max($maxInterval, [double]$sample.Epoch - [double]$previous.Epoch) }
    $previous = $sample
    if ($sample.Peers -notmatch '^10\.44\.65\.177:\d+ 10\.44\.65\.177:\d+$') { $missing++; continue }
    if ($first -and $first -ne $sample.Peers) { $changes++ }
    $first = $sample.Peers
})
$pings = @($pings | Sort-Object)

function Get-OfficeValue([string]$Text, [string]$Pattern) {
    if ($Text -match $Pattern) { $Matches[1] }
}
$rows = @(foreach ($file in Get-ChildItem -LiteralPath $Directory -Filter 'trial-*.log') {
    $text = Get-Content -LiteralPath $file.FullName -Raw
    if (!$text) { $text = '' }
    $stamp = Get-OfficeValue $text '^(\d+) Baseline attempt'
    $window = Get-OfficeValue $text 'Reply window RMS=(-?[\d.]+)'
    $quiet = $run = $bins = 0
    $quietEnd = $null
    foreach ($bin in [regex]::Matches($text, ' (\d+):(-?\d+)')) {
        $at = [int]$bin.Groups[1].Value
        if ($at -lt 5700 -or $at -gt 10200) { continue }
        $bins++
        if ([int]$bin.Groups[2].Value -le -42) { $run++ } else { $run = 0 }
        if ($run -gt $quiet) { $quiet = $run; $quietEnd = $at }
    }
    $session = Get-OfficeValue $text 'Live session (\d+) granted'
    $verification = Get-OfficeValue $text 'Native wake probe .*? (match|reject) in '
    $closed = $session -and $text -match "Live session $session closed after"
    $gaps = Get-OfficeValue $text 'played=\d+ gaps=(\d+)'
    [pscustomobject]@{
        Trial = [int]($file.BaseName.Split('-')[1])
        Utc = if ($stamp) { [DateTimeOffset]::FromUnixTimeSeconds($stamp).UtcDateTime.ToString('yyyy-MM-ddTHH:mm:ssZ') }
        Verification = $verification
        Session = $session
        Closed = $closed
        Forecasts = [regex]::Matches($text, 'Simulator selected forecast').Count
        Turns = Get-OfficeValue $text 'closed after \d+ ms turns=(\d+)'
        PlayedSamples = Get-OfficeValue $text 'Live reply=\d+ played=(\d+)'
        SoftwareGaps = $gaps
        QueuePeak = Get-OfficeValue $text 'Office queue reply=\d+ state=finished peak=(\d+)'
        QueueLow = Get-OfficeValue $text 'Office queue reply=\d+ state=finished peak=\d+ low=(-?\d+)'
        RoomDbfs = Get-OfficeValue $text 'Room RMS=(-?[\d.]+)'
        ReplyWindowDbfs = $window
        LongestQuietBins = if ($bins) { $quiet }
        QuietEndMs = $quietEnd
        Error = $text -match '(?m)^Error |No verified wake'
    }
})
$rows = @($rows | Sort-Object Trial)
if ($TrialCsv -and $rows.Count) { $rows | Export-Csv -LiteralPath $TrialCsv -UseQuotes AsNeeded -NoClobber }
[pscustomobject]@{
    Finished = $network[-1] -match '^\d+$'
    ObservedSeconds = [math]::Round([double]$samples[-1].Epoch - $start, 1)
    Samples = $samples.Count
    MaxSampleIntervalSeconds = [math]::Round($maxInterval, 3)
    PingMisses = $samples.Count - $pings.Count
    PingP95Ms = if ($pings.Count) { $pings[[math]::Ceiling($pings.Count * 0.95) - 1] }
    IncompleteSocketPairs = $missing
    SocketPairChanges = $changes
    Trials = $rows.Count
    RejectedWakes = @($rows | Where-Object Verification -eq reject).Count
    Closed = @($rows | Where-Object Closed).Count
    SingleGapFreeForecasts = @($rows | Where-Object { $_.Closed -and $_.Forecasts -eq 1 -and $_.Turns -eq '1' -and $_.SoftwareGaps -eq '0' }).Count
    LowestStreamingDepth = ($rows | Where-Object { $null -ne $_.QueueLow -and [int]$_.QueueLow -ge 0 } |
        ForEach-Object { [int]$_.QueueLow } | Measure-Object -Minimum).Minimum
    MeasuredReplies = @($rows | Where-Object ReplyWindowDbfs).Count
    QuietWindowsToReview = @($rows | Where-Object { $_.LongestQuietBins -ge 6 }).Count
    Errors = @($rows | Where-Object Error).Count
}
