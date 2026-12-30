[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$AppPath,
    [string]$DevicePort = 'CNCA0',
    [string]$DevicePeerPort = 'CNCB0',
    [string]$BridgePort = 'COM4',
    [string]$ExternalPort = 'COM5',
    [ValidateRange(0,1440)][int]$HexSoakMinutes = 0,
    [string]$OutputDirectory,
    [ValidateRange(0,10000)][int]$HexLatencySamples = 0,
    [ValidateSet(8,260)][int]$HexCommandBytes = 260
)
$ErrorActionPreference = 'Stop'
if ($HexSoakMinutes -and $HexLatencySamples) { throw 'Choose either -HexSoakMinutes or -HexLatencySamples.' }
$app = (Resolve-Path -LiteralPath $AppPath).Path
if (@($DevicePort, $DevicePeerPort, $BridgePort, $ExternalPort | Sort-Object -Unique).Count -ne 4) {
    throw 'Specify two distinct virtual COM pairs; never use a physical device.'
}
$virtualPorts = @(Get-CimInstance Win32_SerialPort | Where-Object Name -Like 'com0com*' | Select-Object -ExpandProperty DeviceID)
foreach ($port in @($DevicePort, $DevicePeerPort, $BridgePort, $ExternalPort)) {
    if ($port -notin $virtualPorts) { throw "Not an installed com0com endpoint: $port" }
}
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $PSScriptRoot '../artifacts/bridge-native' }
$output = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) ([guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $output -Force | Out-Null
$profile = Join-Path $env:LOCALAPPDATA 'SerialMonitor/profiles/default.json'
$profileHash = if (Test-Path -LiteralPath $profile) { (Get-FileHash -LiteralPath $profile).Hash }
dotnet build (Join-Path $PSScriptRoot 'native-bridge-smoke/NativeBridgeHook.csproj') -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw 'Bridge test hook build failed.' }
$result = Join-Path $output 'result.json'
$start = [Diagnostics.ProcessStartInfo]::new($app)
$start.UseShellExecute = $false
$start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$start.WorkingDirectory = Split-Path -Parent $app
$start.Environment['DOTNET_STARTUP_HOOKS'] = Join-Path $PSScriptRoot 'native-bridge-smoke/bin/Release/net11.0-windows10.0.19041.0/NativeBridgeHook.dll'
$start.Environment['SERIAL_BRIDGE_TEST_RESULT'] = $result
$start.Environment['SERIAL_BRIDGE_TEST_DEVICE'] = $DevicePort
$start.Environment['SERIAL_BRIDGE_TEST_DEVICE_PEER'] = $DevicePeerPort
$start.Environment['SERIAL_BRIDGE_TEST_APP'] = $BridgePort
$start.Environment['SERIAL_BRIDGE_TEST_EXTERNAL'] = $ExternalPort
$start.Environment['SERIAL_BRIDGE_HEX_MINUTES'] = [string]$HexSoakMinutes
$start.Environment['SERIAL_BRIDGE_LATENCY_SAMPLES'] = [string]$HexLatencySamples
$start.Environment['SERIAL_BRIDGE_COMMAND_BYTES'] = [string]$HexCommandBytes
$process = $null
try {
    $process = [Diagnostics.Process]::Start($start)
    if (-not $process.WaitForExit(60000 + $HexSoakMinutes * 66000 + $HexLatencySamples * 400)) { throw "Native bridge test timed out: $result" }
    if (-not (Test-Path -LiteralPath $result)) { throw "No bridge test report (exit $($process.ExitCode))." }
    $report = Get-Content -LiteralPath $result -Raw | ConvertFrom-Json
    if ($profileHash -and (Get-FileHash -LiteralPath $profile).Hash -ne $profileHash) { throw 'Shared profile changed during the test.' }
    if ($report.error) { throw "$($report.error)`nReport: $result" }
    $completed = if ($HexLatencySamples) { $report.checks -contains 'HEX latency complete' }
        elseif ($HexSoakMinutes) { $report.checks -contains 'HEX soak complete' }
        else { $report.checks.Count -ge 38 }
    if ($process.ExitCode -ne 0 -or !$completed) { throw 'Native bridge checks incomplete.' }
    Write-Output "PASS: $($report.checks.Count) native bridge checks. Report: $result"
} finally {
    if ($process -and -not $process.HasExited) { Stop-Process -InputObject $process -Force }
    if ($process) { $process.Dispose() }
}
