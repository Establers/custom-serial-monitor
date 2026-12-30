[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][ValidatePattern('^COM[1-9][0-9]*$')][string]$Port,
    [ValidatePattern('^build(?:-[A-Za-z0-9_-]+)?$')][string]$BuildDirectory='build-boot-guide',
    [Parameter(Mandatory=$true)][string]$EvidenceDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$labRoot=Split-Path -Parent $PSScriptRoot
$build=Join-Path $labRoot $BuildDirectory
$project=Join-Path $labRoot 'tests/ModbusUartCheck/ModbusUartCheck.csproj'
$evidence=[IO.Path]::GetFullPath($EvidenceDirectory)

# Own the port exclusively. After checking the build and board, this mode sends
# RESET CONFIRM twice. Never auto-flash, recover a connection or retry a send.
dotnet run --project $project -c Release -- boot-guide $Port $build $evidence
if ($LASTEXITCODE -ne 0) { throw "Boot guide check failed ($LASTEXITCODE). Inspect evidence before any further TX." }
