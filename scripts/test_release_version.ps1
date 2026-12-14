[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('serial-release-' + [guid]::NewGuid().ToString('N'))
$checker = Join-Path $root 'scripts/check_release_version.ps1'
$main = 'refs/heads/main'
$tag = 'v2.3.4'
$passed = 0

function Test-Check([string]$Name, [hashtable]$Options, [string]$ErrorPattern) {
    $failure = $null
    try { $version = & $checker @Options } catch { $failure = $_.Exception.Message }
    if ($ErrorPattern) {
        if (!$failure -or $failure -notmatch $ErrorPattern) { throw "$Name expected '$ErrorPattern', got '$failure'." }
    } elseif ($failure -or $version -isnot [version] -or $version.ToString() -ne '2.3.4') {
        throw "$Name expected version 2.3.4, got '$version' and '$failure'."
    }
    Write-Output "PASS $Name"
    $script:passed++
}

try {
    foreach ($dir in 'scripts', 'SerialMonitor.WinUI', 'SerialMonitor.Cli', 'installer', 'docs') {
        New-Item -ItemType Directory -Path (Join-Path $root $dir) | Out-Null
    }
    Copy-Item (Join-Path $PSScriptRoot 'check_release_version.ps1') $checker
    $project = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><Version>2.3.4</Version></PropertyGroup></Project>'
    $installer = '#define MyAppVersion "2.3.4"'
    $sources = @{
        'SerialMonitor.WinUI/SerialMonitor.WinUI.csproj' = $project
        'SerialMonitor.Cli/SerialMonitor.Cli.csproj' = $project
        'installer/SerialMonitor.iss' = $installer
    }
    foreach ($file in $sources.Keys) { [IO.File]::WriteAllText((Join-Path $root $file), $sources[$file]) }

    $release = @{ Tag = $tag; Ref = $main }
    Test-Check 'artifact only' @{ Ref = 'refs/heads/topic' }
    Test-Check 'payload check' @{}
    Test-Check 'publish without tag' @{ Ref = $main; Publish = $true } 'tag'
    Test-Check 'wrong branch' @{ Tag = $tag; Ref = 'refs/heads/topic' } 'main'
    Test-Check 'wrong tag' @{ Tag = 'v2.3.5'; Ref = $main } 'tag'
    Test-Check 'malformed tag' @{ Tag = 'V2.3.4'; Ref = $main } 'tag'
    Test-Check 'missing notes' $release 'notes'
    [IO.File]::WriteAllText((Join-Path $root "docs/release_notes_$tag.md"), 'Test notes')
    Test-Check 'draft' $release
    Test-Check 'publish' @{ Tag = $tag; Ref = $main; Publish = $true }

    foreach ($file in $sources.Keys) {
        $path = Join-Path $root $file
        $source = $sources[$file]
        [IO.File]::WriteAllText($path, $source.Replace('2.3.4', '2.3.5'))
        Test-Check "mismatch $file" $release 'versions must match'
        Test-Check "artifact mismatch $file" @{} 'versions must match'
        [IO.File]::WriteAllText($path, ($source -replace '<Version>.*?</Version>|#define MyAppVersion .*', ''))
        Test-Check "missing version $file" $release 'exactly one'
        [IO.File]::WriteAllText($path, $source)
    }
    foreach ($name in 'SerialMonitor.WinUI', 'SerialMonitor.Cli') {
        $override = Join-Path $root "$name/Directory.Build.targets"
        [IO.File]::WriteAllText($override, '<Project><PropertyGroup><Version>2.3.5</Version></PropertyGroup></Project>')
        Test-Check "MSBuild override $name" $release 'evaluated'
        Remove-Item -LiteralPath $override
    }
    Write-Output "$passed release version checks passed."
} finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
