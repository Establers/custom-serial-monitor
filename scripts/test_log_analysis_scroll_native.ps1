#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [string]$PagedAppPath,
    [ValidateRange(1024,10000000)][int]$Pairs = 2500000,
    [ValidateRange(1025,16384)][int]$WideRows = 6144,
    [ValidateRange(1,10)][int]$Rounds = 1,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../artifacts/log-scroll')
)
$ErrorActionPreference = 'Stop'
$hook = Join-Path $PSScriptRoot 'native-tabs-smoke'
dotnet build "$hook/NativeTabsHook.csproj" -c Release --nologo
if ($LASTEXITCODE) { throw 'Hook build failed.' }
if (!('HexScrollFixture' -as [type])) { Add-Type -Path "$hook/HexScrollFixture.cs" }
$directory = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) ([guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $directory | Out-Null
Write-Host "Results in $directory"

function Measure-LogScroll([string]$exe, [string]$sample, [string]$name) {
    $exe=(Resolve-Path -LiteralPath $exe).Path
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.UseShellExecute = $false
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $start.WorkingDirectory = Split-Path -Parent $exe
    $start.Environment['DOTNET_STARTUP_HOOKS'] = Join-Path $hook 'bin/Release/net11.0-windows10.0.19041.0/NativeTabsHook.dll'
    $start.Environment['SERIAL_TABS_TEST_RESULT'] = "$directory\$name.json"
    $start.Environment['SERIAL_TABS_HEX_SCROLL'] = "$directory\$sample.log"
    $start.Environment['SERIAL_TABS_SCROLL_ROUNDS'] = "$Rounds"
    $start.Environment['SERIAL_MONITOR_LAYOUT_PATH'] = "$directory\$name-layout.json"
    $process = [Diagnostics.Process]::Start($start)
    try {
        if (!$process.WaitForExit(600000)) { $process.Kill(); throw "Timed out: $name" }
        if ($process.ExitCode -ne 0) { Get-Content -Encoding utf8 "$directory\$name.json" -Tail 6; throw "Failed: $name" }
        $result = Get-Content -Encoding utf8 "$directory\$name.metrics.json" -Raw | ConvertFrom-Json
        if ($name -like 'scroll-*') {
            $surfaces = if ($sample -eq 'wide') { @('raw') } else { @('raw','packets','search') }
            foreach ($surface in $surfaces) {
                $expected = if ($surface -eq 'raw') { $Rounds } else { 1 }
                foreach ($phaseName in 'wheel','thumb') {
                    $measured = @($result.phases | Where-Object { $_.surface -eq $surface -and $_.phase -eq $phaseName })
                    if ($measured.Count -ne $expected) { throw "Missing $surface $phaseName measurements." }
                }
            }
        }
        foreach ($phase in $result.phases) {
            if ($phase.blank -or $phase.bad -or $phase.changeMs.n -lt 10 -or
                $phase.changeMs.max -gt 250 -or $phase.silentTailMs -gt 250 -or $phase.queueMs.max -gt 250) {
                throw "Invalid frames or no sustained scrolling in $name ($($phase.phase)). See $directory"
            }
        }
        Write-Host "$name  $($result.count) records  $($result.length) bytes  $([math]::Round($result.afterJumps.working / 1MB, 1)) MiB resident"
        $result.phases | Select-Object surface,phase,inputs,@{Name='Changes';Expression={$_.changeMs.n}},
            @{Name='ChangeP95Ms';Expression={$_.changeMs.p95}},@{Name='MaxGapMs';Expression={$_.changeMs.max}},
            @{Name='QueueP95Ms';Expression={$_.queueMs.p95}},blank,bad | Format-Table
    } finally { $process.Dispose() }
}

# Keep only one large input on disk. The same immutable file goes to each
# version in a separate process, with the app's temporary profile switch.
foreach ($sample in 'modbus','wide') {
    $path = Join-Path $directory "$sample.log"
    $wide = $sample -eq 'wide'
    $rows = if ($wide) { $WideRows } else { 2 * $Pairs }
    $required = if ($wide) { [long]$rows * 196640 } else { [long]$Pairs * 487 }
    if ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($path)).AvailableFreeSpace -lt ($required + 1GB)) {
        throw 'Insufficient sample storage.'
    }
    try {
        [HexScrollFixture]::Write($path, $rows, $wide)
        if ($PagedAppPath) { Measure-LogScroll $PagedAppPath $sample "paged-$sample" }
        Measure-LogScroll $AppPath $sample "scroll-$sample"
    } finally {
        if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path }
    }
}
