#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidatePattern('^\d{8}-[0-9a-f]{12}$')]
    [string]$RunId
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$root = git -C $repo config --local --get serialmonitor.buildRoot
if ($LASTEXITCODE -ne 0 -or ![IO.Path]::IsPathFullyQualified($root)) {
    throw 'Set serialmonitor.buildRoot to an absolute path in the local Git config.'
}
$root = [IO.Path]::GetFullPath($root)
if ($root -eq $repo -or $root.StartsWith("$repo\", [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Choose a build location outside the source repository.'
}

$resume = $PSBoundParameters.ContainsKey('RunId')
if (!$resume) {
    $RunId = (Get-Date -Format 'yyyyMMdd-') + [guid]::NewGuid().ToString('N').Substring(0, 12)
}
$run = Join-Path $root "runs\$RunId"
$source = Join-Path $run 'src'
if (!$resume) {
    # Native hooks and tests locate sources relative to their build directories.
    $files = git -C $repo -c core.quotePath=false ls-files --cached --others --exclude-standard --deduplicate
    if ($LASTEXITCODE -ne 0) { throw 'Could not enumerate the source files.' }
    New-Item -ItemType Directory -Path $run | Out-Null
    foreach ($relative in $files) {
        $inputFile = Join-Path $repo $relative
        if (![IO.File]::Exists($inputFile)) { continue } # Locally deleted files
        $outputFile = Join-Path $source $relative
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($outputFile)) | Out-Null
        [IO.File]::Copy($inputFile, $outputFile)
    }
}
if (!(Test-Path -LiteralPath "$source\SerialMonitor.WinUI\SerialMonitor.WinUI.sln" -PathType Leaf)) {
    throw "Build workspace missing or incomplete: $source"
}

$env:TEMP = $env:TMP = $env:TMPDIR = [IO.Directory]::CreateDirectory("$run\tmp").FullName
$env:DOTNET_CLI_HOME = Join-Path $root 'cli'
$env:NUGET_PACKAGES = Join-Path $root 'nuget\packages'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $root 'nuget\http'
$env:NUGET_PLUGINS_CACHE_PATH = Join-Path $root 'nuget\plugins'
$env:NUGET_SCRATCH = Join-Path $root 'nuget\scratch'
foreach ($sdk in @("$root\.dotnet", "$repo\.dotnet")) {
    if (Test-Path -LiteralPath "$sdk\dotnet.exe" -PathType Leaf) {
        $env:DOTNET_ROOT = $env:DOTNET_ROOT_X64 = $sdk
        $env:PATH = "$sdk;$env:PATH"
        break
    }
}
Set-Location -LiteralPath $source
Write-Host "RunId $RunId  $source"
