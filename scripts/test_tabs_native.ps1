[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$AppPath,
    [switch]$LifecycleChecks,
    [switch]$StabilityChecks,
    [switch]$ConsoleChecks,
    [switch]$LocalTerminal,
    [switch]$TerminalControl,
    [switch]$ReconnectChecks,
    [switch]$LiveChecks,
    [switch]$CommandChecks,
    [switch]$TraceUiStalls,
    [switch]$ProfileChecks,
    [switch]$GroupChecks,
    [switch]$GroupPointerChecks,
    [switch]$WorkbenchChecks,
    [switch]$FocusChecks,
    [switch]$SftpProgress,
    [switch]$SftpExplorer,
    [ValidateSet("Before", "After")][string]$SshSetup,
    [ValidateSet("Before", "After", "Split", "Retry")][string]$SshCommands,
    [ValidateRange(0, 86400)][int]$SoakSeconds = 0,
    [ValidateRange(1, 10)][int]$RateMultiplier = 1,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../artifacts/tabs-native')
)
$ErrorActionPreference = 'Stop'
if ($TerminalControl) { $LocalTerminal = $true }
if ($LocalTerminal -and ($PSBoundParameters.Keys | Where-Object { $_ -notin 'LocalTerminal','TerminalControl','AppPath','OutputDirectory' })) {
    throw 'Run the local terminal checks separately.'
}
if ($ConsoleChecks -and ($PSBoundParameters.Keys | Where-Object { $_ -notin 'ConsoleChecks','AppPath','OutputDirectory' })) {
    throw 'Run the isolated console transition checks separately.'
}
if ($ReconnectChecks -and !$SoakSeconds) { $SoakSeconds = 240 }
if ($CommandChecks -and ($PSBoundParameters.Keys | Where-Object { $_ -notin 'CommandChecks','AppPath','OutputDirectory' })) {
    throw 'Run the isolated HEX and quick command checks separately.'
}
if ($LiveChecks -and ($PSBoundParameters.Keys | Where-Object { $_ -notin 'LiveChecks','AppPath','OutputDirectory' })) {
    throw 'Run the single-tab live RX checks separately.'
}
if ($StabilityChecks -and ($PSBoundParameters.Keys | Where-Object { $_ -notin 'StabilityChecks','TraceUiStalls','AppPath','OutputDirectory' })) {
    throw 'Run the isolated UI stall and minimize checks separately.'
}
if ($GroupPointerChecks) { $GroupChecks = $true }
if ($FocusChecks -and ($WorkbenchChecks -or $GroupChecks -or $SoakSeconds -or $LifecycleChecks -or $ProfileChecks -or $SftpProgress -or $SshSetup -or $SshCommands)) {
    throw 'Run the focus checks separately.'
}
if ($WorkbenchChecks -and ($GroupChecks -or $SoakSeconds -or $LifecycleChecks -or $ProfileChecks -or $SftpProgress -or $SshSetup -or $SshCommands)) {
    throw 'Run the workbench scale checks separately.'
}
if ($GroupChecks -and ($LifecycleChecks -or $ProfileChecks -or ($GroupPointerChecks -and $SoakSeconds) -or $SftpProgress -or $SshSetup -or $SshCommands)) {
    throw 'Run group checks separately.'
}
if ($LifecycleChecks) {
    if ($ProfileChecks) { throw 'Run lifecycle and profile checks separately.' }
    $ProfileChecks = $true
}
if ($SoakSeconds -and $ProfileChecks) { throw 'Run profile checks and the soak separately.' }
if ($SftpProgress -and ($SoakSeconds -or $ProfileChecks)) { throw 'Run SFTP progress checks separately.' }
if ($SshSetup -and ($SftpProgress -or $SoakSeconds -or $ProfileChecks)) { throw 'Run SSH setup checks separately.' }
if ($SshCommands -and ($SshSetup -or $SftpProgress -or $SoakSeconds -or $ProfileChecks -or !$env:SM_TEST_SSH_PORT)) {
    throw 'Run SSH command checks separately through scripts/test_ssh_loopback.py.'
}
$app = (Resolve-Path -LiteralPath $AppPath).Path
$hook = Join-Path $PSScriptRoot 'native-tabs-smoke'
dotnet build (Join-Path $hook 'NativeTabsHook.csproj') -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw 'Tab test hook build failed.' }
if ($TraceUiStalls) {
    $trace = Join-Path $PSScriptRoot 'ui-stall-trace'
    dotnet build (Join-Path $trace 'UiStallTrace.csproj') -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'UI trace build failed.' }
}

$directory = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) ([guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $directory -Force | Out-Null
$result = Join-Path $directory 'result.json'
$start = [Diagnostics.ProcessStartInfo]::new($app)
$start.UseShellExecute = $false
if (!$SftpProgress -and !$SshSetup -and !$SshCommands -and !$ReconnectChecks) { $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden }
$start.WorkingDirectory = Split-Path -Parent $app
$start.Environment['DOTNET_STARTUP_HOOKS'] = Join-Path $hook 'bin/Release/net11.0-windows10.0.19041.0/NativeTabsHook.dll'
$start.Environment['SERIAL_TABS_TEST_RESULT'] = $result
$start.Environment['SERIAL_TABS_STABILITY'] = [int]$StabilityChecks.IsPresent
$start.Environment['SERIAL_TABS_CONSOLE'] = [int]$ConsoleChecks.IsPresent
$start.Environment['SERIAL_TABS_LOCAL'] = [int]$LocalTerminal.IsPresent
$start.Environment.Remove('SERIAL_TABS_CONTROL_CLI') | Out-Null
if ($TerminalControl) {
    $repo = Split-Path -Parent $PSScriptRoot
    $bin = Join-Path $repo 'SerialMonitor.Cli/bin/Release/net11.0'
    $isolated = (New-Item -ItemType Directory -Path (Join-Path $directory 'cli')).FullName
    foreach ($file in 'serialctl.exe','serialctl.dll','serialctl.runtimeconfig.json','serialctl.deps.json','SerialMonitor.Core.dll') {
        Copy-Item -LiteralPath (Join-Path $bin $file) -Destination $isolated
    }
    $configPath = Join-Path $isolated 'serialctl.runtimeconfig.json'
    $config = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    $config.runtimeOptions.configProperties | Add-Member -NotePropertyName 'SerialMonitor.UseTemporaryRuntimeStorage' -NotePropertyValue $true -Force
    $config | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $configPath -Encoding utf8
    $start.Environment['SERIAL_TABS_CONTROL_CLI'] = Join-Path $isolated 'serialctl.exe'
    $start.Environment['SERIAL_TABS_CONTROL_PROBE'] = (Resolve-Path (Join-Path $repo 'SerialMonitor.TestProcessProbe/bin/Release/net11.0/SerialMonitor.TestProcessProbe.exe')).Path
    if ($env:SM_TEST_TERMINAL_PORT) {
        # Worker discovery must see only the isolated GUI. Never edit a supplied build.
        $copy = Join-Path $directory 'app'
        Copy-Item -LiteralPath (Split-Path -Parent $app) -Destination $copy -Recurse
        if (Test-Path (Join-Path $copy 'tools')) { throw 'Use a clean Release build for the terminal fixture.' }
        Copy-Item -LiteralPath $isolated -Destination (Join-Path $copy 'tools') -Recurse
        $start.FileName = Join-Path $copy 'SerialMonitor.WinUI.exe'
        $start.WorkingDirectory = $copy
    }
}
$start.Environment['SERIAL_TABS_LIVE'] = [int]$LiveChecks.IsPresent
$start.Environment['SERIAL_TABS_COMMANDS'] = [int]$CommandChecks.IsPresent
$start.Environment['SERIAL_TABS_GROUPS'] = [int]$GroupChecks.IsPresent
$start.Environment['SERIAL_TABS_POINTER'] = [int]$GroupPointerChecks.IsPresent
$start.Environment['SERIAL_TABS_WORKBENCH'] = [int]$WorkbenchChecks.IsPresent
$start.Environment['SERIAL_TABS_FOCUS'] = [int]$FocusChecks.IsPresent
$start.Environment['SERIAL_TABS_SSH_SETUP'] = $SshSetup
$start.Environment['SERIAL_TABS_SSH_COMMANDS'] = $SshCommands
$start.Environment['SERIAL_TABS_SFTP_PROGRESS'] = [int]$SftpProgress.IsPresent
$start.Environment['SERIAL_TABS_LIFECYCLE_CHECKS'] = [int]$LifecycleChecks.IsPresent
$start.Environment['SERIAL_TABS_PROFILE_CHECKS'] = [int]$ProfileChecks.IsPresent
$start.Environment['SERIAL_TABS_SOAK_SECONDS'] = $SoakSeconds
$start.Environment['SERIAL_TABS_SOAK_RATE'] = $RateMultiplier
$start.Environment['SERIAL_TABS_RECONNECT'] = [int]$ReconnectChecks.IsPresent
$start.Environment['SERIAL_MONITOR_LAYOUT_PATH'] = Join-Path $directory 'inspector-layout.json'
$process = $null
$observer = $null
$explorer = $null
try {
    if ($SftpExplorer) {
        if ($SshCommands -ne 'After') { throw 'Use scripts/test_ssh_loopback.py --native-commands After --explorer.' }
        . (Join-Path $hook 'ExplorerWindow.ps1')
        $explorer = Open-ExplorerFixture $env:SM_TEST_SSH_ROOT
        $start.Environment['SERIAL_TABS_EXPLORER'] = Get-ExplorerTargets $explorer
    }
    $started = [DateTime]::UtcNow
    $process = [Diagnostics.Process]::Start($start)
    if ($TraceUiStalls) {
        $watch = [Diagnostics.ProcessStartInfo]::new('dotnet')
        $watch.UseShellExecute = $false
        $watch.CreateNoWindow = $true
        $watch.ArgumentList.Add((Join-Path $trace 'bin/Release/net11.0-windows/UiStallTrace.dll'))
        $watch.ArgumentList.Add([string]$process.Id)
        $watch.ArgumentList.Add('--test')
        $observer = [Diagnostics.Process]::Start($watch)
    }
    # The full SSH run also opens the editor, input, and file menus and renders their screenshots.
    $timeout = if ($LocalTerminal -and $env:SERIAL_TABS_PROGRAMS -eq '1') { 180000 }
        elseif ($SoakSeconds) { ($SoakSeconds + 240) * 1000 }
        elseif ($TerminalControl -and $env:SM_TEST_TERMINAL_PORT) { 170000 }
        elseif ($GroupChecks -or $WorkbenchChecks -or $FocusChecks -or $SshCommands -in 'After','Retry') { 150000 }
        else { 90000 }
    if (!$process.WaitForExit($timeout)) { throw "Native tab test timed out: $result" }
    if (!(Test-Path -LiteralPath $result)) { throw "Missing report (exit $($process.ExitCode)): $result" }
    $report = Get-Content -LiteralPath $result -Raw | ConvertFrom-Json
    if ($report.error) { throw $report.error }
    if ($observer) {
        if (!$observer.WaitForExit(10000) -or $observer.ExitCode) { throw 'UI trace observer failed.' }
        $stack = Get-ChildItem "$env:TEMP/SerialMonitor.WinUI.Tests/diagnostics/instance-$($process.Id)-*/last_ui_stack.txt" |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($stack) { Copy-Item -LiteralPath $stack.FullName -Destination $directory }
        if ($StabilityChecks -and (!$stack -or !(Select-String -LiteralPath $stack.FullName -SimpleMatch 'CheckSerialStabilityAsync'))) {
            throw "Did not capture the injected UI stall. See $directory"
        }
    }
    if ($SoakSeconds -and !(Test-Path -LiteralPath (Join-Path $directory 'soak.json'))) {
        throw "Missing soak report: $directory"
    }
    if ($ReconnectChecks -and !(Test-Path -LiteralPath (Join-Path $directory 'cycles.jsonl'))) {
        throw "No completed MOCK reconnects. Allow more time with -SoakSeconds. Report: $directory"
    }
    if ($SftpProgress -and !(Test-Path -LiteralPath (Join-Path $directory 'sftp-progress.png'))) {
        throw "Missing SFTP progress screenshot: $directory"
    }
    if ($SshSetup -and !(Test-Path -LiteralPath (Join-Path $directory 'ssh-setup.png'))) {
        throw "Missing SSH setup screenshot: $directory"
    }
    if ($SshCommands -eq 'Retry') {
        if (!(Test-Path -LiteralPath (Join-Path $directory 'ssh-retry.txt'))) { throw "Missing retry trace in $directory" }
    } elseif ($SshCommands -and !$SftpExplorer) {
        $expected = if ($env:SM_TEST_EDITOR_SAMPLE) { 'editor-benchmark.json' } else { 'ssh-commands.png' }
        if (!(Test-Path -LiteralPath (Join-Path $directory $expected))) { throw "Missing $expected in $directory" }
    }
    $minimum = if ($SshSetup -or $SftpProgress -or $SshCommands) { 5 } elseif ($SoakSeconds) { 23 } elseif ($GroupChecks) { 30 } elseif ($ProfileChecks) { 20 } else { 141 }
    if ($StabilityChecks -or $LiveChecks -or $ConsoleChecks) { $minimum = 20 }
    if ($CommandChecks) { $minimum = 20 }
    if ($LocalTerminal) { $minimum = 20 }
    if ($TerminalControl) { $minimum = 65 }
    if ($LiveChecks -and !(Test-Path -LiteralPath (Join-Path $directory 'single.json'))) {
        throw "Missing live RX report: $directory"
    }
    if ($process.ExitCode -ne 0 -or $report.checks.Count -lt $minimum) { throw "Incomplete checks: $result" }
    Write-Output "PASS: $($report.checks.Count) native tab checks. Report: $result"
} finally {
    if ($process) {
        if (!$process.HasExited) { Stop-Process -InputObject $process -Force }
        if ($SshCommands -eq 'Retry') {
            # The test can stop dispatching before the hook can write result.json.
            $diagnostics = Get-ChildItem "$env:TEMP/SerialMonitor.WinUI.Tests/diagnostics/instance-$($process.Id)-*" -Directory -ErrorAction SilentlyContinue |
                Where-Object CreationTimeUtc -ge $started.AddSeconds(-1) |
                Sort-Object CreationTimeUtc -Descending | Select-Object -First 1
            if ($diagnostics) {
                Get-ChildItem -LiteralPath $diagnostics.FullName -File |
                    Where-Object Name -in 'last_ui_delay.txt','ui_stack_request.txt','last_ui_stack.txt','last_ssh.txt','last_ui_dispatch.txt' |
                    Copy-Item -Destination $directory
            }
        }
        $process.Dispose()
    }
    if ($observer) {
        if (!$observer.WaitForExit(2000)) { Stop-Process -InputObject $observer -Force }
        $observer.Dispose()
    }
    if ($explorer -and $explorer.Document.Folder.Self.Path -eq (Join-Path $env:SM_TEST_SSH_ROOT 'Explorer-test')) {
        $explorer.Quit()
    }
}
