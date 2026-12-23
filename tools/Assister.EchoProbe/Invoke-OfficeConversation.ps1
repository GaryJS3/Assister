# Windows PC speaker exercise for the isolated Office conversation simulator.
# The optional DirectShow meter emits levels only. No room audio is saved.
[CmdletBinding()]
param(
    [string]$Controller = 'auto@10.44.0.33',
    [string]$Microphone,
    [ValidateSet('Idle','Read','Hash','LowHash')][string]$ForecastLoad,
    [string]$SerialPort = 'COM15',
    [switch]$ThreeCores,
    [string[]]$Trials = @('Baseline', 'Mm-hmm.', 'What time is it?', 'Mm-hmm.', 'Baseline', 'Actually, tomorrow.', 'Stop.'),
    [ValidateRange(0, 4000)][int]$DelayMs = 1250,
    [ValidateRange(0, 2000)][int]$PauseMs = 400,
    [ValidateRange(1, 5)][int]$Attempts = 3
)

$ErrorActionPreference = 'Stop'
if ($ThreeCores -and !$ForecastLoad) { throw 'Specify a forecast load for the core comparison' }
if ($ForecastLoad -and ($Trials | Where-Object { $_ -ne 'Baseline' })) {
    throw 'Scheduling measurements need uninterrupted Baseline trials'
}
Add-Type -AssemblyName System.Speech
function Start-OfficeMeter([string]$Device) {
    $info = [Diagnostics.ProcessStartInfo]::new('ffmpeg')
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $filter = 'aresample=16000,asetnsamples=n=800:p=0,astats=metadata=1:reset=1:measure_perchannel=none:measure_overall=RMS_level+Peak_level,ametadata=mode=print:file=-'
    foreach ($arg in @('-nostdin','-loglevel','error','-copyts','-use_wallclock_as_timestamps','1',
        '-f','dshow','-audio_buffer_size','40','-i',"audio=$Device",'-ac','1','-ar','16000',
        '-frames:a','300','-af',$filter,'-f','null','NUL')) { $info.ArgumentList.Add($arg) }
    return [Diagnostics.Process]::Start($info)
}

function Show-OfficeLevels([string]$Report, [long]$Origin) {
    $frames = foreach ($line in $Report.Split("`n")) {
        if ($line -match 'pts:(\d+)') { $ms = [math]::Round([long]$Matches[1] / 16 - $Origin) }
        if ($line -match 'Peak_level=(.+)') { $peak = $Matches[1].Trim() }
        if ($line -match 'RMS_level=(.+)') {
            $rms = $Matches[1].Trim()
            [pscustomobject]@{ Ms = $ms; Peak = [double]($peak -replace '^-inf$', '-120')
                Rms = [double]($rms -replace '^-inf$', '-120') }
        }
    }
    if ($frames.Count -lt 290) { throw 'Short microphone measurement' }
    foreach ($window in @(@('Room',-500,-50),@('PC',0,3900),@('Reply window',5700,10200))) {
        $samples = @($frames | Where-Object { $_.Ms -ge $window[1] -and $_.Ms -lt $window[2] })
        if (!$samples.Count) { continue }
        $power = ($samples | ForEach-Object { [Math]::Pow(10, $_.Rms / 10) } | Measure-Object -Average).Average
        '{0} RMS={1:F1} peak={2:F1} dBFS frames={3}' -f $window[0], (10 * [math]::Log10($power)),
            ($samples.Peak | Measure-Object -Maximum).Maximum, $samples.Count
    }
    Write-Verbose ('Mic ms:RMS dBFS ' + (($frames | ForEach-Object { '{0}:{1:F0}' -f $_.Ms,$_.Rms }) -join ' '))
}

$meter = $null
$voice = [System.Speech.Synthesis.SpeechSynthesizer]::new()
try {
    $voice.SelectVoice('Microsoft Zira Desktop')
    $voice.SetOutputToDefaultAudioDevice()
    foreach ($trial in $Trials) {
        for ($attempt = 1; $attempt -le $Attempts; $attempt++) {
            $start = ssh -o ConnectTimeout=4 $Controller 'systemctl is-active --quiet assister-office && sudo -n systemctl cat assister-office | grep -q "NativeEcho__ConversationPilot=true" && date +%s'
            if ($LASTEXITCODE -ne 0 -or $start -notmatch '^\d+$') { throw 'Office conversation pilot unavailable' }
            $journal = "sudo -n journalctl -u assister-office --since @$start -o cat --no-pager"
            "$start $trial attempt $attempt"
            if ($Microphone) {
                $meter = Start-OfficeMeter $Microphone
                $reading = $meter.StandardOutput.ReadToEndAsync()
                Start-Sleep -Milliseconds 1100
                if ($meter.HasExited) { throw 'Reference microphone unavailable' }
            }
            $origin = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
            if ($Microphone) { Write-Verbose "PC origin $origin ms UTC" }
            $clock = [Diagnostics.Stopwatch]::StartNew()
            $voice.Rate = -1
            $voice.Speak('Hey Jarvis')
            $voice.Rate = 0
            Start-Sleep -Milliseconds 400
            $voice.Speak("What's the forecast?")
            $events = ssh $Controller "$journal | grep -E 'Live session .* granted for|Native wake probe'"
            $events
            if (!($events -match 'granted for')) {
                if ($meter) {
                    if (!$meter.HasExited) { $meter.Kill() }
                    $meter.Dispose()
                    $meter = $null
                }
                Start-Sleep -Milliseconds 1800
                continue
            }
            if ($trial -ne 'Baseline' -or $ForecastLoad) {
                do {
                    $started = ssh $Controller "$journal | grep 'Simulator selected forecast'"
                    if ($started) { break }
                    Start-Sleep -Milliseconds 175
                } while ($clock.ElapsedMilliseconds -lt 10000)
                if (!$started) { throw 'No forecast. Stopping before the next wake.' }
                "Forecast confirmed at $($clock.ElapsedMilliseconds) ms"
            }
            if ($ForecastLoad) {
                $sample = & "$PSScriptRoot/Measure-OfficeScheduling.ps1" -Load $ForecastLoad -Port $SerialPort -ThreeCores:$ThreeCores
                "Scheduling $($sample | ConvertTo-Json -Compress)"
            } elseif ($trial -ne 'Baseline') {
                Start-Sleep -Milliseconds $DelayMs
                "Speaking $trial at $($clock.ElapsedMilliseconds) ms"
                if ($trial -match '^Stop \.\.\. (.+)$') {
                    $tail = $Matches[1]
                    $phrase = [System.Speech.Synthesis.PromptBuilder]::new()
                    $phrase.AppendText('Stop')
                    if ($PauseMs) { $phrase.AppendBreak([TimeSpan]::FromMilliseconds($PauseMs)) }
                    $phrase.AppendText($tail)
                    "Requested pause $PauseMs ms"
                    $voice.Speak($phrase)
                } else { $voice.Speak($trial) }
            }
            Start-Sleep -Milliseconds ([Math]::Max(0L, 12000 - $clock.ElapsedMilliseconds))
            do {
                $notes = ssh $Controller "$journal | grep -E 'Live |Office volume|Office queue|Simulator selected|link ready'"
                if ($notes -match 'closed after') { break }
                Start-Sleep -Milliseconds 1500
            } while ($clock.ElapsedMilliseconds -lt 26500)
            $notes
            $expected = $null
            if ($trial -match '^Stop (?:\.\.\. )?(?:the |my )?([a-z]+) (timer|fan|alert)\.?$') {
                $expected = "$($Matches[1])-$($Matches[2])".ToLowerInvariant()
            } elseif ($trial -match '^Stop (?:\.\.\. )?(?:the |my )?(timer|fan|alert) in (?:the )?([a-z]+)\.?$') {
                $expected = "$($Matches[2])-$($Matches[1])".ToLowerInvariant()
            }
            if ($expected) {
                $choices = @($notes | Where-Object { $_ -match 'Simulator selected named-stop target=' })
                $result = if ($notes -match 'intent=Stop ') { 'closed' }
                    elseif ($choices.Count -eq 0) { 'missed' }
                    elseif ($choices.Count -gt 1) { 'multiple' }
                    else { ($choices[0] -split 'target=')[-1].Trim() }
                "Target expected=$expected actual=$result exact=$($expected -eq $result)"
            }
            if ($meter) {
                if (!$meter.WaitForExit(5000) -or $meter.ExitCode -ne 0) { throw 'Microphone measurement failed' }
                Show-OfficeLevels $reading.GetAwaiter().GetResult() $origin
                $meter.Dispose()
                $meter = $null
            }
            if (!($notes -match 'closed after')) { throw 'No clean session close' }
            Start-Sleep -Milliseconds 1350
            break
        }
        if ($attempt -gt $Attempts) { Write-Warning "No verified wake for $trial" }
    }
} finally {
    if ($meter) {
        if (!$meter.HasExited) { $meter.Kill() }
        $meter.Dispose()
    }
    $voice.Dispose()
}
