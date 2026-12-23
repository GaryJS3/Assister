param([Parameter(Mandatory)][string]$FixtureDirectory, [Parameter(Mandatory)][string]$OfficeScores,
      [switch]$Sweep)
$ErrorActionPreference = 'Stop'
$candidates = New-Item -ItemType Directory -Path (Join-Path $FixtureDirectory 'candidates')
foreach ($row in Import-Csv -LiteralPath $OfficeScores) {
    if ($row.Clip -notmatch '^(yes|no)-[a-z0-9_-]+$') {
        throw 'Unexpected Office replay measurement.'
    }
    $times = if ($Sweep) {
        $row.PSObject.Properties | Where-Object Name -Match '^Ms[0-9]{3}$' |
            ForEach-Object { [int]$_.Value } | Where-Object { $_ -ne 0 } | Sort-Object -Unique
    } elseif ($row.CrossingMs) { [int]$row.CrossingMs }
    if (!$times) { continue }
    $file = "$($row.Clip).pcm"
    if ($row.SourceSHA256 -and (Get-FileHash (Join-Path $FixtureDirectory $file)).Hash -ne $row.SourceSHA256) {
        throw "Office timing does not match the fixture hash for $file"
    }
    $source = [IO.File]::ReadAllBytes((Join-Path $FixtureDirectory $file))
    if ($source.Length -ne 51200) { throw "Invalid PCM size for $file" }
    # The device replay pads both ends. A delayed crossing can occur after the fixture ends.
    foreach ($ms in $times) {
        if ($ms -lt 80 -or $ms -gt 2800 -or $ms % 80 -ne 0) { throw "Invalid crossing for $file" }
        $window = [byte[]]::new(51200)
        $offset = 32 * ($ms - 1600)
        [Array]::Copy($source, [Math]::Max(0, $offset), $window, [Math]::Max(0, -$offset), 51200 - [Math]::Abs($offset))
        $name = if ($Sweep) { "$($row.Clip)-$ms.pcm" } else { $file }
        [IO.File]::WriteAllBytes((Join-Path $candidates $name), $window)
    }
}
