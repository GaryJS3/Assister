# Office conversation simulator only. One wake attempt per scheduled request.
# The two-minute interval leaves a quiet window for detecting unwanted wakes.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$Microphone = 'Microphone (USB PnP Audio Device)',
    [ValidateRange(1,720)][int]$Trials = 30,
    [switch]$MonitorOnly
)

$ErrorActionPreference = 'Stop'
$controller = 'auto@10.44.0.33'
$epoch = ssh -o ConnectTimeout=5 $controller 'systemctl is-active --quiet assister-office && sudo -n systemctl cat assister-office | grep -q "NativeEcho__ConversationPilot=true" && sudo -n systemctl cat assister-office | grep -q "NativeEcho__DeviceId=G090LF1173730WP0" && date +%s'
if ($LASTEXITCODE -or $epoch -notmatch '^\d+$') { throw 'Office conversation pilot unavailable' }
$folder = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$epoch | Set-Content "$folder/start"
$watch = Start-Job -ArgumentList $folder,$controller,([long]$epoch + 120 * $Trials) -ScriptBlock {
    param($Folder,$Controller,$End)
    $ErrorActionPreference = 'Stop'
    $script = @'
end=__END__
while [ "$(date +%s)" -lt "$end" ]; do
    now=$(date +%s.%3N)
    ports=$(ss -ntH state established "( sport = :18772 )" | awk '$4 ~ /^10[.]44[.]65[.]177:/ {print $4}' | sort | xargs)
    latency=$(ping -n -c 1 -W 1 10.44.65.177 | awk -F'time=' '/time=/{print $2+0}')
    echo "$now,${latency:-miss},$ports"
    sleep 1
done
date +%s
'@
    $script.Replace('__END__', "$End").Replace("`r",'') |
        ssh -o ServerAliveInterval=10 -o ServerAliveCountMax=3 $Controller 'bash -s' |
        ForEach-Object { Add-Content "$Folder/network.csv" $_ }
    if ($LASTEXITCODE) { throw 'Office network sampler disconnected' }
}

try {
    if (!$MonitorOnly) {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        foreach ($i in 1..$Trials) {
            $delay = 45000 + 120000 * ($i - 1) - $clock.ElapsedMilliseconds
            if ($delay -gt 0) { Start-Sleep -Milliseconds $delay }
            if ($watch.State -ne 'Running') { throw 'Network sampler stopped before the next trial' }
            $log = Join-Path $folder ('trial-{0:d2}.log' -f $i)
            if ($delay -lt -15000) {
                'Error missed trial window' | Set-Content $log
                continue
            }
            try {
                & "$PSScriptRoot/Invoke-OfficeConversation.ps1" -Controller $controller -Microphone $Microphone -Trials Baseline -Attempts 1 -Verbose 4>&1 3>&1 |
                    Tee-Object -FilePath $log | Where-Object { "$_" -match 'attempt |closed after|Live reply=|Reply window|No verified wake' }
            } catch {
                "Error $($_.Exception.Message)" | Tee-Object -FilePath $log -Append
            }
        }
    }
    Receive-Job $watch -Wait
    if ($watch.State -ne 'Completed') { throw 'Incomplete monitoring window' }
} finally {
    if ($watch.State -eq 'Running') { Stop-Job $watch }
    Remove-Job $watch
}
