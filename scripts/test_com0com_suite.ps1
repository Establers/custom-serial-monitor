#requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'Run')]
param(
    [Parameter(ParameterSetName = 'Run')]
    [string]$TestAssembly = (Join-Path $PSScriptRoot '../SerialMonitor.WinUI.Tests/bin/x64/Release/net11.0-windows10.0.19041.0/win10-x64/SerialMonitor.WinUI.Tests.dll'),
    [Parameter(ParameterSetName = 'Run')]
    [string]$ResultsDirectory = (Join-Path $PSScriptRoot '../artifacts/com0com'),
    [Parameter(Mandatory, ParameterSetName = 'Verify')]
    [string]$VerifyTrx
)

$ErrorActionPreference = 'Stop'
$manifest = Join-Path $PSScriptRoot 'serial-peer/com0com-60.txt'
$expected = @(Get-Content -LiteralPath $manifest -Encoding utf8)
if ($expected.Count -ne 60 -or ($expected | Sort-Object -Unique).Count -ne 60) {
    throw 'The com0com manifest must contain exactly 60 distinct cases.'
}

function Confirm-Com0ComResults([string]$Path) {
    [xml]$report = Get-Content -LiteralPath $Path -Raw -Encoding utf8
    $rows = @($report.TestRun.Results.UnitTestResult)
    $changes = Compare-Object $expected @($rows.testName) -CaseSensitive
    if ($rows.Count -ne 60 -or $changes) {
        throw "Unexpected com0com test set in $Path. Differences: $($changes.InputObject -join ', ')"
    }
    $failed = @($rows | Where-Object outcome -cne 'Passed')
    if ($failed.Count -gt 0 -or $report.TestRun.ResultSummary.outcome -cne 'Completed') {
        throw "Failed or skipped tests in $Path. $($failed.testName -join ', ')"
    }
    # The opt-in soak returns immediately if its environment switch is absent.
    $soak = $rows | Where-Object testName -like '*.Com4Com5_LongRunningSoak_PreservesBoundedSequence'
    if ([TimeSpan]::Parse($soak.duration, [CultureInfo]::InvariantCulture).TotalSeconds -lt 36) {
        throw "The 36-second soak did not run to completion in $Path."
    }
    Write-Host "com0com 60/60 passed. Soak $($soak.duration). TRX $Path"
}

if ($PSCmdlet.ParameterSetName -eq 'Verify') {
    Confirm-Com0ComResults $VerifyTrx
    return
}

$assembly = (Resolve-Path -LiteralPath $TestAssembly).Path
$map = Get-Item -LiteralPath 'HKLM:\HARDWARE\DEVICEMAP\SERIALCOMM'
foreach ($pair in @(@('CNCA0','CNCA0','10'), @('CNCB0','CNCB0','20'), @('CNCA1','COM4','11'), @('CNCB1','COM5','21'))) {
    $id, $port, $device = $pair
    $key = Get-Item -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Enum\com0com\port\$id"
    $settings = Get-Item -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Enum\com0com\port\$id\Device Parameters"
    if ($key.GetValue('Service') -ne 'com0com' -or $settings.GetValue('PortName') -ne $port -or
        $map.GetValue("\Device\com0com$device") -ne $port) {
        throw "Unexpected virtual port mapping for $id. Expected $port."
    }
}

# Only the test assembly takes the shared virtual-port lease. Keep all
# theory rows in the manifest, but select each method just once in VSTest.
$methods = $expected | ForEach-Object { $_.Split('(')[0] } | Sort-Object -Unique
$filter = ($methods | ForEach-Object { "FullyQualifiedName=$_" }) -join '|'
$flags = [ordered]@{
    SERIAL_MONITOR_TEST_COM0COM_PAIR0 = '1'
    SERIAL_MONITOR_TEST_COM0COM_PAIR1 = '1'
    SERIAL_COM0COM_TEST = '1'
    SERIAL_COM0COM_ROUTING_TEST = '1'
    SERIAL_COM0COM_STRESS_TEST = '1'
    SERIAL_COM0COM_SOAK_TEST = '1'
    SERIAL_COM0COM_SOAK_HOURS = '0.01'
}
$id = (Get-Date -Format 'yyyyMMdd-HHmmss-') + [guid]::NewGuid().ToString('N').Substring(0, 8)
$dir = (New-Item -ItemType Directory -Path (Join-Path $ResultsDirectory $id)).FullName
$trx = Join-Path $dir 'com0com.trx'
Copy-Item -LiteralPath $manifest -Destination $dir
@{
    testAssembly = $assembly
    testSha256 = (Get-FileHash -LiteralPath $assembly).Hash
    appSha256 = (Get-FileHash -LiteralPath (Join-Path (Split-Path $assembly) 'SerialMonitor.WinUI.dll')).Hash
    flags = $flags
    filter = $filter
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dir 'run.json') -Encoding utf8
Write-Host "com0com results $dir"
$prior = @{}
try {
    foreach ($name in $flags.Keys) {
        $prior[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $flags[$name])
    }
    dotnet test $assembly --filter $filter --logger 'console;verbosity=normal' `
        --logger 'trx;LogFileName=com0com.trx' --results-directory $dir 2>&1 |
        Tee-Object -FilePath (Join-Path $dir 'test.log')
    if ($LASTEXITCODE -ne 0) { throw "VSTest failed. See $dir" }
}
finally {
    foreach ($name in $prior.Keys) {
        [Environment]::SetEnvironmentVariable($name, $prior[$name])
    }
}
Confirm-Com0ComResults $trx
