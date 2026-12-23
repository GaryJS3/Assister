param([Parameter(Mandatory)][string]$OutputDirectory, [string]$OfficeScores, [switch]$Challenge)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Speech
$directory = New-Item -ItemType Directory -Path $OutputDirectory -ErrorAction Stop
$phrases = [ordered]@{
    'yes-jarvis' = 'Hey Jarvis'
    'yes-command' = 'Hey Jarvis, lights on'
    'no-travis' = 'Hey Travis'
    'no-harvest' = 'Hey harvest'
    'no-jar' = 'Hey jar'
    'no-alexa' = 'Hey Alexa'
    'no-lights' = 'Turn on the lights'
}
if ($Challenge) {
    $phrases = [ordered]@{
        'yes-timer' = 'Hey Jarvis, set a timer'
        'yes-music' = 'Hey Jarvis play music'
        'yes-wait' = 'Hey, Jarvis, wait'
        'no-jars' = 'Hey, jars of honey'
        'no-jared' = 'Hey Jared, come here'
        'no-javier' = 'Hey Javier'
        'no-service' = 'Great service'
        'no-marvin' = 'Hey Marvin, stop'
        'no-jarred' = 'They jarred this'
        'no-name' = 'I asked Jarvis'
    }
}
foreach ($voice in 'Microsoft David Desktop','Microsoft Zira Desktop','Microsoft Mark') {
    $speaker = $voice.Split(' ')[1]
    $synth = [System.Speech.Synthesis.SpeechSynthesizer]::new()
    try {
        $synth.SelectVoice($voice)
        foreach ($key in $phrases.Keys) {
            $base = Join-Path $directory.FullName "$key-$speaker"
            $synth.SetOutputToWaveFile("$base.wav")
            $synth.Speak($phrases[$key])
            $synth.SetOutputToNull()
            ffmpeg -v error -nostdin -i "$base.wav" -af apad -t 1.6 -ac 1 -ar 16000 -f s16le "$base.pcm"
            if ($LASTEXITCODE -ne 0) { throw "Cannot convert $base.wav" }
        }
    } finally { $synth.Dispose() }
}
if (!$Challenge) {
    [IO.File]::WriteAllBytes((Join-Path $directory 'no-silence.pcm'), [byte[]]::new(51200))
    # Office crossed at 960 ms for this Zira sample. Reconstruct the 20 frames ending there.
    $window = [byte[]]::new(51200)
    [Array]::Copy([IO.File]::ReadAllBytes((Join-Path $directory 'yes-jarvis-Zira.pcm')), 0, $window, 20480, 30720)
    [IO.File]::WriteAllBytes((Join-Path $directory 'yes-crossing-Zira.pcm'), $window)
}

if ($OfficeScores) {
    & "$PSScriptRoot/New-WakeCandidates.ps1" -FixtureDirectory $directory.FullName -OfficeScores $OfficeScores
}
