[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$AppPath,
    [switch]$LifecycleChecks,
    [switch]$ProfileChecks,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../artifacts/tabs-native')
)
$ErrorActionPreference = 'Stop'
if ($LifecycleChecks) {
    if ($ProfileChecks) { throw 'Run lifecycle and profile checks separately.' }
    $ProfileChecks = $true
}
$app = (Resolve-Path -LiteralPath $AppPath).Path
$hook = Join-Path $PSScriptRoot 'native-tabs-smoke'
dotnet build (Join-Path $hook 'NativeTabsHook.csproj') -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw 'Tab test hook build failed.' }

$directory = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) ([guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $directory -Force | Out-Null
$result = Join-Path $directory 'result.json'
$start = [Diagnostics.ProcessStartInfo]::new($app)
$start.UseShellExecute = $false
$start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$start.WorkingDirectory = Split-Path -Parent $app
$start.Environment['DOTNET_STARTUP_HOOKS'] = Join-Path $hook 'bin/Release/net11.0-windows10.0.19041.0/NativeTabsHook.dll'
$start.Environment['SERIAL_TABS_TEST_RESULT'] = $result
$start.Environment['SERIAL_TABS_LIFECYCLE_CHECKS'] = [int]$LifecycleChecks.IsPresent
$start.Environment['SERIAL_TABS_PROFILE_CHECKS'] = [int]$ProfileChecks.IsPresent
$start.Environment['SERIAL_MONITOR_LAYOUT_PATH'] = Join-Path $directory 'inspector-layout.json'
$process = [Diagnostics.Process]::Start($start)
try {
    if (!$process.WaitForExit(90000)) { throw "Native tab test timed out: $result" }
    if (!(Test-Path -LiteralPath $result)) { throw "Missing report (exit $($process.ExitCode)): $result" }
    $report = Get-Content -LiteralPath $result -Raw | ConvertFrom-Json
    if ($report.error) { throw $report.error }
    $minimum = if ($ProfileChecks) { 20 } else { 127 }
    if ($process.ExitCode -ne 0 -or $report.checks.Count -lt $minimum) { throw "Incomplete checks: $result" }
    Write-Output "PASS: $($report.checks.Count) native tab checks. Report: $result"
} finally {
    if (!$process.HasExited) { Stop-Process -InputObject $process -Force }
    $process.Dispose()
}
