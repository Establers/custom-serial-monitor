[CmdletBinding()]
param(
    [string]$Tag,
    [string]$Ref,
    [switch]$Publish
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$winui = Join-Path $root 'SerialMonitor.WinUI/SerialMonitor.WinUI.csproj'
$cli = Join-Path $root 'SerialMonitor.Cli/SerialMonitor.Cli.csproj'
$installer = Join-Path $root 'installer/SerialMonitor.iss'

function Get-ProjectVersion([string]$Path) {
    # The SDK supplies a default Version even when the project omits it.
    $project = [xml][IO.File]::ReadAllText($Path)
    $nodes = $project.SelectNodes('/Project/PropertyGroup/Version')
    if ($nodes.Count -ne 1) { throw "Expected exactly one Version in $Path." }
    return $nodes[0].InnerText.Trim()
}

$appVersion = Get-ProjectVersion $winui
$cliVersion = Get-ProjectVersion $cli
$defines = [regex]::Matches([IO.File]::ReadAllText($installer),
    '(?m)^[ \t]*#define[ \t]+MyAppVersion[ \t]+"([^"\r\n]*)"[ \t]*\r?$')
if ($defines.Count -ne 1) { throw "Expected exactly one MyAppVersion in $installer." }
$installerVersion = $defines[0].Groups[1].Value
if ($appVersion -notmatch '\A[0-9]+\.[0-9]+\.[0-9]+\z' -or
    $appVersion -cne $cliVersion -or $appVersion -cne $installerVersion) {
    throw "Source versions must match (X.Y.Z). WinUI='$appVersion', CLI='$cliVersion', installer='$installerVersion'."
}

if ($Publish -and !$Tag) { throw 'Publishing requires a release tag.' }
if ($Tag) {
    if ($Ref -cne 'refs/heads/main') { throw 'Releases require the main branch.' }
    if ($Tag -cne "v$appVersion") { throw "Expected release tag v$appVersion." }
    $notes = Join-Path $root "docs/release_notes_$Tag.md"
    if (!(Test-Path -LiteralPath $notes -PathType Leaf) -or !(Get-Item -LiteralPath $notes).Length) {
        throw "Missing release notes for $Tag."
    }
    foreach ($path in $winui, $cli) {
        $evaluated = & dotnet msbuild $path -getProperty:Version -p:Configuration=Release
        if ($LASTEXITCODE -ne 0 -or [string]$evaluated -cne $appVersion) {
            throw "Expected evaluated Release Version $appVersion in $path, got '$evaluated'."
        }
    }
}

return [version]$appVersion
