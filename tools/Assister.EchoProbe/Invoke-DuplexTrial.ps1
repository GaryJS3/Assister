# Use only with the isolated fixture service and a known reference device.
param([Parameter(Mandatory)][string]$Fixture, [string]$Microphone,
    [switch]$Continuous, [switch]$EchoOnly, [int]$CorrectionMs = 3650)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Speech
$voice = [System.Speech.Synthesis.SpeechSynthesizer]::new()
$voice.SelectVoice('Microsoft Zira Desktop')
$reader = $null
$memory = [IO.MemoryStream]::new()
try {
    if ($Microphone) {
        if (!(Test-Path -LiteralPath $Fixture)) { throw 'Supply the same 16 kHz forecast PCM as the probe.' }
        $info = [Diagnostics.ProcessStartInfo]::new('ffmpeg', "-nostdin -v error -f dshow -audio_buffer_size 50 -i audio=""$Microphone"" -ac 1 -ar 16000 -t 10 -f s16le pipe:1")
        $info.UseShellExecute = $false
        $info.RedirectStandardOutput = $true
        $reader = [Diagnostics.Process]::Start($info)
        $capture = $reader.StandardOutput.BaseStream.CopyToAsync($memory)
        Start-Sleep -Milliseconds 600
        if ($reader.HasExited) { throw 'Reference microphone unavailable' }
    }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    if ($Continuous) { $voice.Speak("Hey Jarvis, what's the forecast?") }
    else {
        $voice.Speak('Hey Jarvis')
        Start-Sleep -Milliseconds 400
        $voice.Speak("What's the forecast?")
    }
    if (!$EchoOnly) {
        Start-Sleep -Milliseconds ([Math]::Max(0L, $CorrectionMs - $clock.ElapsedMilliseconds))
        "Correction requested at $($clock.ElapsedMilliseconds) ms"
        $voice.Speak("Actually, tomorrow.")
    }
    if ($reader) {
        if (!$reader.WaitForExit(14000)) { throw 'Reference timed out' }
        $capture.GetAwaiter().GetResult() | Out-Null
        if ($reader.ExitCode -ne 0 -or $memory.Length -lt 300000) { throw 'Short reference' }
        if (!('OfficeMatch' -as [type])) { Add-Type -CompilerOptions '/optimize' -Path (Join-Path $PSScriptRoot 'OfficeMatch.cs') }
        [OfficeMatch]::Measure($memory.GetBuffer(), [int]$memory.Length, [IO.File]::ReadAllBytes((Resolve-Path $Fixture)))
    }
} finally {
    $voice.Dispose()
    if ($reader) {
        if (!$reader.HasExited) { $reader.Kill() }
        $reader.Dispose()
    }
    [Array]::Clear($memory.GetBuffer())
    $memory.Dispose()
}
