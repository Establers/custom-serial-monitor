[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$installer = Join-Path $repo 'skills\Install-Skill.ps1'
$source = Join-Path $repo 'skills\serial-monitor-control'
$resolver = Join-Path $source 'scripts\Find-SerialCtl.ps1'
$scratch = Join-Path $repo ('artifacts\skill-tests-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($scratch) | Out-Null
$cli = Join-Path $scratch 'serialctl.exe'
[IO.File]::WriteAllBytes($cli, [byte[]]@(77, 90, 0))
$project = Join-Path $scratch 'project with spaces'
$passed = 0
function Assert-True([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
function Expect-Failure([scriptblock]$Action) {
    $failed = $false
    try { & $Action | Out-Null } catch { $failed = $true }
    Assert-True $failed 'Expected operation to fail.'
}

# A checkout with LF alone can hide a prompt that truncates in a Windows ZIP.
$limitCheck = Join-Path $PSScriptRoot 'check_skill_prompt.ps1'
$testPrompt = Join-Path $scratch 'SKILL.md'
$utf8 = [Text.UTF8Encoding]::new($false)
$boundary = ('a' * 7995) + "`n" + [char]0xD55C
[IO.File]::WriteAllText($testPrompt, $boundary, $utf8)
& $limitCheck -SkillRoot $scratch
[IO.File]::AppendAllText($testPrompt, '!', $utf8)
Expect-Failure { & $limitCheck -SkillRoot $scratch }
$passed++

& $installer -Client All -Scope Project -RootDirectory $project -CliPath $cli -WhatIf | Out-Null
Assert-True (-not (Test-Path -LiteralPath $project)) '-WhatIf created files.'
$passed++

$installed = @(& $installer -Client All -Scope Project -RootDirectory $project -CliPath $cli)
Assert-True ($installed.Count -eq 3) 'Not all hosts were installed.'
$sourceHash = (Get-FileHash -LiteralPath (Join-Path $source 'SKILL.md')).Hash
foreach ($item in $installed) {
    Assert-True ((Get-FileHash -LiteralPath (Join-Path $item.SkillPath 'SKILL.md')).Hash -eq $sourceHash) 'Installed skill differs.'
    $found = & (Join-Path $item.SkillPath 'scripts\Find-SerialCtl.ps1')
    Assert-True ($found -eq $cli) 'Installed resolver lost CLI path.'
}
$passed++

& $installer -Client All -Scope Project -RootDirectory $project -CliPath $cli | Out-Null
$passed++

$claude = ($installed | Where-Object Client -eq 'Claude').SkillPath
$codex = ($installed | Where-Object Client -eq 'Codex').SkillPath
$codexSkill = Join-Path $codex 'SKILL.md'
$lookup = Join-Path $codex 'scripts\Get-ProjectNotePath.ps1'
$profileRoot = Join-Path $scratch 'private profile'
$firstBoard = Join-Path $scratch 'first lab\board [test]'
$secondBoard = Join-Path $scratch 'second lab\board [test]'
foreach ($directory in @($profileRoot, $firstBoard, $secondBoard)) {
    [IO.Directory]::CreateDirectory($directory) | Out-Null
}
$originalProfile = $env:USERPROFILE
$originalLocal = $env:LOCALAPPDATA
try {
    $env:USERPROFILE = $profileRoot
    $env:LOCALAPPDATA = Join-Path $profileRoot 'AppData\Local'
    $firstNote = & $lookup -ProjectRoot $firstBoard
    $secondNote = & $lookup -ProjectRoot $secondBoard
    Assert-True ($firstNote -ne $secondNote) 'Same-name projects shared a note.'
    Assert-True ((& $lookup -ProjectRoot $firstBoard) -ceq $firstNote) 'The note path changed on repeat lookup.'
    Assert-True ((Split-Path -Parent $firstNote) -eq (Join-Path $profileRoot '.serial-monitor\skills\docs')) 'Wrong note home.'
    Assert-True ((Split-Path -Leaf $firstNote) -cmatch '^board-test-[0-9a-f]{16}\.md$') 'Unexpected note name.'
    foreach ($path in @("$firstBoard\", "$firstBoard/")) {
        Assert-True ((& $lookup -ProjectRoot $path) -ceq $firstNote) 'Trailing separator changed the note key.'
    }
    $aliasDir = Join-Path $scratch 'alias'
    New-Item -ItemType Junction -Path $aliasDir -Target (Split-Path -Parent $firstBoard) | Out-Null
    $aliasRoot = Join-Path $aliasDir (Split-Path -Leaf $firstBoard)
    Assert-True ((& $lookup -ProjectRoot $aliasRoot) -ceq $firstNote) 'A parent junction created a second project key.'
    Push-Location $scratch
    try {
        Expect-Failure { & $lookup -ProjectRoot 'first lab\board [test]' }
        $env:USERPROFILE = 'private profile'
        Expect-Failure { & $lookup -ProjectRoot $firstBoard }
    }
    finally { Pop-Location }
    $env:USERPROFILE = $firstBoard
    Expect-Failure { & $lookup -ProjectRoot $firstBoard }
    foreach ($directory in @($profileRoot, $firstBoard, $secondBoard)) {
        Assert-True (@(Get-ChildItem -LiteralPath $directory -Force).Count -eq 0) 'Note lookup left files behind.'
    }
    $env:USERPROFILE = $profileRoot
    $legacy = Join-Path $env:LOCALAPPDATA 'SerialMonitor\Notes'
    [IO.Directory]::CreateDirectory($legacy) | Out-Null
    [IO.File]::WriteAllText((Join-Path $legacy 'INDEX.md'), 'Existing user notes')
    $notes = Split-Path -Parent $firstNote
    [IO.Directory]::CreateDirectory($notes) | Out-Null
    # Old Windows lookups included a final separator in the digest when supplied.
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $bytes = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(("$firstBoard\").ToLowerInvariant())) }
    finally { $sha.Dispose() }
    $oldId = [BitConverter]::ToString($bytes, 0, 8).Replace('-', '').ToLowerInvariant()
    $prior = Join-Path $notes "board-test-$oldId.md"
    Assert-True ($prior -ne $firstNote) 'Regression fixture must differ from the canonical name.'
    [IO.File]::WriteAllText($prior, 'Keep existing project notes')
    Assert-True ((& $lookup -ProjectRoot $firstBoard) -ceq $prior) 'Existing project note was orphaned.'
    [IO.File]::WriteAllText($firstNote, "User text`r`nProtocol and test evidence")
    $original = (Get-FileHash -LiteralPath $firstNote).Hash
    Assert-True ((& $lookup -ProjectRoot $firstBoard.ToUpperInvariant()) -eq $firstNote) 'Case changed the Windows project key.'
    Assert-True ((& $lookup -ProjectRoot "$firstBoard\") -ceq $firstNote) 'Canonical file should win without merging.'
    Assert-True ([IO.File]::ReadAllText($prior) -eq 'Keep existing project notes') 'Prior file was modified.'
    Assert-True ((Get-FileHash -LiteralPath $firstNote).Hash -eq $original) 'Lookup rewrote the project note.'
    Assert-True (@(Get-ChildItem -LiteralPath $notes -Force).Count -eq 2) 'Lookup seeded extra files.'
    Assert-True ([IO.File]::ReadAllText((Join-Path $legacy 'INDEX.md')) -eq 'Existing user notes') 'Legacy index changed.'
    New-Item -ItemType HardLink -Path $secondNote -Target $firstNote | Out-Null
    Expect-Failure { & $lookup -ProjectRoot $secondBoard }
    [IO.File]::Delete($secondNote)
    [IO.Directory]::CreateDirectory($secondNote) | Out-Null
    Expect-Failure { & $lookup -ProjectRoot $secondBoard }
    $env:USERPROFILE = Join-Path $scratch 'linked profile'
    [IO.Directory]::CreateDirectory($env:USERPROFILE) | Out-Null
    New-Item -ItemType Junction -Path (Join-Path $env:USERPROFILE '.serial-monitor') -Target $legacy | Out-Null
    Expect-Failure { & $lookup -ProjectRoot $firstBoard }
    Assert-True (@(Get-ChildItem -LiteralPath $legacy -Force).Count -eq 1) 'Lookup wrote through a junction.'
}
finally {
    $env:USERPROFILE = $originalProfile
    $env:LOCALAPPDATA = $originalLocal
}
$passed++
$before = (Get-Item -LiteralPath $codexSkill).LastWriteTimeUtc
Add-Content -LiteralPath (Join-Path $claude 'SKILL.md') -Value 'local user modification'
Expect-Failure { & $installer -Client All -Scope Project -RootDirectory $project -CliPath $cli }
Assert-True ((Get-Item -LiteralPath $codexSkill).LastWriteTimeUtc -eq $before) 'Preflight failure partially overwrote another host.'
$passed++

& $installer -Client All -Scope Project -RootDirectory $project -CliPath $cli -Force | Out-Null
Assert-True ((Get-FileHash -LiteralPath (Join-Path $claude 'SKILL.md')).Hash -eq $sourceHash) '-Force did not restore managed files.'
$passed++

$unmanagedRoot = Join-Path $scratch 'unmanaged'
$unmanaged = Join-Path $unmanagedRoot '.claude\skills\serial-monitor-control'
New-Item -ItemType Directory -Force -Path $unmanaged | Out-Null
Set-Content -LiteralPath (Join-Path $unmanaged 'SKILL.md') -Value 'user-owned skill'
Expect-Failure { & $installer -Client Claude -Scope Project -RootDirectory $unmanagedRoot -CliPath $cli }
Assert-True ((Get-Content -LiteralPath (Join-Path $unmanaged 'SKILL.md') -Raw).Trim() -eq 'user-owned skill') 'Unmanaged skill was overwritten.'
$passed++

$personal = @(& $installer -Client All -Scope User -RootDirectory (Join-Path $scratch 'personal') -CliPath $cli)
Assert-True (($personal | Where-Object Client -eq 'Copilot').SkillPath.EndsWith('.copilot\skills\serial-monitor-control')) 'Personal Copilot destination is wrong.'
$passed++

Expect-Failure { & $resolver -CliPath (Join-Path $scratch 'missing.exe') }
$passed++

$previousOverride = $env:SERIAL_MONITOR_CLI
try {
    $env:SERIAL_MONITOR_CLI = Join-Path $scratch 'missing.exe'
    Assert-True ((& $resolver -CliPath $cli) -eq $cli) 'Explicit CLI did not override the environment.'
    Expect-Failure { & $resolver }
}
finally { $env:SERIAL_MONITOR_CLI = $previousOverride }
$passed++

$package = & (Join-Path $repo 'scripts\package_agent_skill.ps1') -OutputDirectory (Join-Path $scratch 'package')
Assert-True (Test-Path -LiteralPath $package.ChecksumPath -PathType Leaf) 'Package checksum is missing.'
$archive = [IO.Compression.ZipFile]::OpenRead($package.ZipPath)
try {
    $entries = @($archive.Entries | Where-Object Length -gt 0 | ForEach-Object FullName)
    foreach ($required in @('README.md', 'LICENSE', 'skills/Install-Skill.ps1', 'skills/SkillInstall.Common.ps1', 'docs/agent_skills.md',
        'docs/ai_control.md', 'docs/automation-modbus.md', 'docs/automation-rx-check.md', 'skills/serial-monitor-control/SKILL.md',
        'skills/serial-monitor-control/references/mcp.md', 'skills/serial-monitor-control/scripts/Find-SerialCtl.ps1',
        'skills/serial-monitor-control/references/firmware-notes.md',
        'skills/serial-monitor-control/scripts/Get-ProjectNotePath.ps1')) {
        Assert-True ($entries -contains ('SerialMonitorSkills/' + $required)) "Missing ZIP entry: $required"
    }
    Assert-True (-not ($entries -like '*/assets/memory/*')) 'Standalone skill contains retired product memory templates.'
    Assert-True (@($entries | Where-Object { $_ -match '\.(exe|dll|bin|pdb)$|serial-monitor\.local\.json|\.serial-monitor-skill\.json' }).Count -eq 0) 'Package contains binaries or machine-specific settings.'
    $zipPaths = @{}
    foreach ($entryName in $entries) { $zipPaths[[IO.Path]::GetFullPath((Join-Path $scratch $entryName))] = $true }
    foreach ($entry in $archive.Entries | Where-Object { $_.FullName.EndsWith('.md') }) {
        $reader = [IO.StreamReader]::new($entry.Open())
        try { $markdown = $reader.ReadToEnd() } finally { $reader.Dispose() }
        foreach ($link in [regex]::Matches($markdown, '(?<!!)\[[^\]]+\]\(([^)]+)\)')) {
            $url = $link.Groups[1].Value
            if ($url -match '^https?://' -or $url -match '^#') { continue }
            $basePath = Split-Path -Parent (Join-Path $scratch $entry.FullName)
            $target = [IO.Path]::GetFullPath((Join-Path $basePath $url.Split('#', 2)[0]))
            Assert-True ($zipPaths.ContainsKey($target)) "Broken ZIP guide link: $($entry.FullName) -> $url"
        }
    }
}
finally { $archive.Dispose() }
$checksum = (Get-Content -LiteralPath $package.ChecksumPath -Raw).Trim()
Assert-True ($checksum -eq ((Get-FileHash -LiteralPath $package.ZipPath).Hash + ' *SerialMonitorSkills.zip')) 'Package checksum does not match.'
$passed++

$download = Join-Path $scratch 'download with spaces'
Expand-Archive -LiteralPath $package.ZipPath -DestinationPath $download
$downloadInstaller = Join-Path $download 'SerialMonitorSkills\skills\Install-Skill.ps1'
$receiver = @(& $downloadInstaller -Client All -Scope User -RootDirectory (Join-Path $scratch 'receiver') -CliPath $cli)
Assert-True ($receiver.Count -eq 3) 'Downloaded ZIP could not install all hosts.'
foreach ($item in $receiver) {
    Assert-True ((& (Join-Path $item.SkillPath 'scripts\Find-SerialCtl.ps1')) -eq $cli) 'Downloaded installer did not pin the separately installed CLI.'
    Assert-True ((Get-FileHash -LiteralPath (Join-Path $item.SkillPath 'SKILL.md')).Hash -eq $sourceHash) 'Downloaded skill differs from source.'
}
$passed++
Write-Output "Agent skill installation/package tests passed: $passed"
