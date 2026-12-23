# Windows bench only. Use the Office serial console so the measurement
# does not depend on the network path being tested.
[CmdletBinding()]
param(
    [ValidateSet('Idle','Read','Hash','LowHash')][string]$Load = 'Idle',
    [string]$Port = 'COM15',
    [switch]$ThreeCores
)

$ErrorActionPreference = 'Stop'
$serial = [System.IO.Ports.SerialPort]::new($Port, 115200)
$serial.ReadTimeout = 10000
$serial.NewLine = "`n"

function Invoke-OfficeShell([string]$Command) {
    $serial.Write(($Command.Trim() -replace '\r?\n', "`r") + "`r")
    $deadline = [DateTime]::UtcNow.AddSeconds(12)
    while ([DateTime]::UtcNow -lt $deadline) {
        $line = $serial.ReadLine().TrimEnd("`r")
        if ($line -eq 'END_OFFICE_SAMPLE') { return }
        if ($line -match '^OFFICE ') { $line.Substring(7) }
    }
    throw 'Office serial measurement timed out'
}

try {
    $serial.Open()
    $serial.DiscardInBuffer()
    $serial.Write("`r")
    $identity = Invoke-OfficeShell 'echo OFFICE $(cat /sys/class/android_usb/android0/iSerial); echo END_OFFICE_SAMPLE'
    if (@($identity).Count -ne 1 -or $identity -ne 'G090LF1173730WP0') { throw 'Office USB identity not verified' }
    # The same finite input at each priority. Never alter the server's nice
    # value, drop page caches or run an unlimited CPU or storage workload.
    $work = switch ($Load) {
        Idle    { 'sleep 4' }
        Read    { 'busybox timeout -t 6 busybox cat "$@" >/dev/null' }
        Hash    { 'busybox timeout -t 6 busybox sha256sum "$@" >/dev/null' }
        LowHash { 'busybox timeout -t 6 busybox nice -n 10 busybox sha256sum "$@" >/dev/null' }
    }
    $script = @'
(
pcm=/proc/asound/card0/pcm23p/sub0/hw_params
temp=/sys/class/thermal/thermal_zone1/temp
floor=/proc/hps/num_base_perf_serv
daemon=$(busybox pidof server)
links() { busybox netstat -nt | busybox awk '/10[.]44[.]0[.]33:18772 +ESTABLISHED/{print $4}' | busybox sort | busybox xargs; }
peer=$(links)
ready() {
case "$daemon" in ''|*[!0-9]*) return 1;; esac
[ -n "$daemon" ] && [ "$daemon" = "$(busybox pidof server)" ] &&
[ "$(cat /sys/class/thermal/thermal_zone1/type)" = mtktscpu ] && [ "$(cat "$temp")" -lt 60000 ] &&
[ "$(echo "$peer" | busybox wc -w)" -eq 2 ] && [ "$(links)" = "$peer" ] && grep -q INTERLEAVED "$pcm"
}
sample() {
echo OFFICE state "$daemon" "$peer" $(cat "$temp") $(cat /sys/devices/system/cpu/online)
echo OFFICE threads /proc/$daemon/task/*
busybox awk '/ mmcblk0 /{print "OFFICE sectors",$6,$10}' /proc/diskstats
echo OFFICE uptime $(cat /proc/uptime)
busybox awk '{a+=$1;b+=$2;c+=$3}END{print "OFFICE sched",a,b,c,NR}' /proc/$daemon/task/*/schedstat
busybox awk '/wait_max/{if($3>m)m=$3}END{print "OFFICE maxWait",m}' /proc/$daemon/task/*/sched
# Reading live PCM status can itself trigger the MediaTek pointer underflow.
# Only compare kernel event timestamps. Old events can age out of the ring.
dmesg | busybox awk -F '[][]' '/underflow/{u=$2} /[+]mtk_pcm_I2S0dl1_start/{s=$2} END{print "OFFICE kernel",u?u:"none",s?s:"none"}'
}
f=/data/local/bin/server_b
set -- "$f" "$f" "$f" "$f" "$f" "$f" "$f" "$f" "$f" "$f"
if ready; then
__FLOOR__
sample
__WORK__
echo OFFICE exit $?
sample
if ready; then echo OFFICE ready; fi
fi
)
echo OFFICE floor $(cat /proc/hps/num_base_perf_serv)
echo END_OFFICE_SAMPLE
'@
    # The shell on Office owns restoration even if the PC disconnects.
    # Keep HPS in control of hotplug and all thermal ceilings.
    $setup = if ($ThreeCores) {
        @'
[ "$(cat "$floor")" = 2 ] || exit 1
trap 'if [ "$(cat "$floor")" = 3 ]; then echo 2 > "$floor"; fi' 0
echo 3 > "$floor" || exit 1
busybox usleep 300000
[ "$(cat "$floor")" = 3 ] || exit 1
'@
    } else { '' }
    $lines = @(Invoke-OfficeShell ($script.Replace('__WORK__', $work).Replace('__FLOOR__', $setup)))
    $lines | ForEach-Object { Write-Verbose "$Load $_" }
    if ($ThreeCores -and $lines -notcontains 'floor 2') { throw 'Verify Office HPS floor restoration' }
    if ($lines -notcontains 'exit 0' -or $lines -notcontains 'ready') {
        throw 'Check Office sockets, temperature, playback and load exit status'
    }
    $values = @{}
    foreach ($key in 'state','uptime','sectors','sched','maxWait','kernel','threads') {
        $pair = @($lines -match "^$key ")
        if ($pair.Count -ne 2) { throw "Incomplete $key samples" }
        $values[$key] = $pair
    }
    $before = $values.kernel[0].Split(' ', [StringSplitOptions]::RemoveEmptyEntries)
    $after = $values.kernel[1].Split(' ', [StringSplitOptions]::RemoveEmptyEntries)
    $first = $values.sched[0].Split(' ')
    $last = $values.sched[1].Split(' ')
    $start = [double]$values.uptime[0].Split(' ')[1]
    $seconds = [double]$values.uptime[1].Split(' ')[1] - $start
    $wait = [long]$last[2] - [long]$first[2]
    $stable = $values.threads[0] -eq $values.threads[1] -and $first[4] -eq $last[4] -and $wait -ge 0 -and $seconds -gt 0
    [pscustomobject]@{
        Load = $Load
        ThreeCores = $ThreeCores.IsPresent
        OnlineStart = $values.state[0].Split(' ')[5]
        OnlineEnd = $values.state[1].Split(' ')[5]
        ServerPid = [int]$values.state[0].Split(' ')[1]
        Connections = $values.state[0].Split(' ')[2..3]
        StartUptime = $start
        Seconds = [math]::Round($seconds, 3)
        ServerWaitMsPerSecond = if ($stable) { [math]::Round($wait / 1e6 / $seconds, 1) }
        PeakThreadWaitMsSinceStart = [double]$values.maxWait[1].Split(' ')[1]
        SectorsRead = [long]$values.sectors[1].Split(' ')[1] - [long]$values.sectors[0].Split(' ')[1]
        EndCpuC = [int]$values.state[1].Split(' ')[4] / 1000
        LastPlaybackStartUptime = $after[2]
        LastUnderflowUptime = $after[1]
        PlaybackStarted = $after[2] -ne 'none' -and $before[2] -ne $after[2]
        UnderflowChanged = $after[1] -ne 'none' -and $before[1] -ne $after[1]
    }
} finally {
    $serial.Dispose()
}
