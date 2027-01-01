[CmdletBinding()]
param([string]$CliPath)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$pluginRoot = Join-Path $repoRoot 'plugins\serial-monitor'
$packager = Join-Path $PSScriptRoot 'package_agent_plugin.ps1'
$scratch = Join-Path $repoRoot ('artifacts\plugin-tests-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $scratch | Out-Null
$powershell = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
$passed = 0

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}
function Read-Json([string]$Path) { return [IO.File]::ReadAllText($Path) | ConvertFrom-Json }
function Run-Launcher([string]$Root, [string]$Executable, [string]$Mode, [string]$InputText = '', [hashtable]$Environment = @{}) {
    $launcher = Join-Path $Root 'scripts\Start-SerialMonitorMcp.ps1'
    foreach ($value in @($launcher, $Executable)) {
        if ($value.Contains('"')) { throw 'Test paths must not contain double quotes.' }
    }
    $arguments = '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $launcher +
        '" -CliPath "' + $Executable + '" -Mode ' + $Mode
    if (!$Executable) {
        $arguments = '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $launcher + '" -Mode ' + $Mode
    }
    $start = [Diagnostics.ProcessStartInfo]::new($powershell, $arguments)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $start.StandardErrorEncoding = [Text.UTF8Encoding]::new($false)
    $start.EnvironmentVariables['LOCALAPPDATA'] = $scratch
    $start.EnvironmentVariables.Remove('SERIAL_MONITOR_CLI')
    foreach ($name in $Environment.Keys) { $start.EnvironmentVariables[$name] = $Environment[$name] }
    # .NET Framework takes redirected stdin's encoding from Console.InputEncoding
    # during Start; ProcessStartInfo.StandardInputEncoding is unavailable on PS5.
    # A UTF-8 BOM would turn the first initialize request into a JSON parse error.
    $previousInputEncoding = [Console]::InputEncoding
    try {
        [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
        $process = [Diagnostics.Process]::Start($start)
    }
    finally { [Console]::InputEncoding = $previousInputEncoding }
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $errorText = $process.StandardError.ReadToEndAsync()
        if ($InputText) { $process.StandardInput.Write($InputText) }
        $process.StandardInput.Close()
        if (-not $process.WaitForExit(20000)) {
            $process.Kill()
            $process.WaitForExit(1000) | Out-Null
            throw "Plugin launcher exceeded the test deadline (mode=$Mode, CLI=$Executable)."
        }
        Assert-True ([Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($output, $errorText), 2000)) 'Launcher streams remained open.'
        return [PSCustomObject]@{ ExitCode = $process.ExitCode; Output = $output.Result; Error = $errorText.Result }
    }
    finally {
        if (-not $process.HasExited) { $process.Kill() }
        $process.Dispose()
    }
}

# Git-installed copies must already be complete; do not silently fix source drift
# in CI before checking it.
$null = & $packager -Check
$manifest = Read-Json (Join-Path $pluginRoot 'plugin.json')
$compatibility = Read-Json (Join-Path $pluginRoot 'compatibility.json')
$marketplace = Read-Json (Join-Path $repoRoot '.claude-plugin\marketplace.json')
$codexMarketplace = Read-Json (Join-Path $repoRoot '.agents\plugins\marketplace.json')
Assert-True ($codexMarketplace.name -eq $marketplace.name -and
    $codexMarketplace.plugins[0].source.source -eq 'local' -and
    $codexMarketplace.plugins[0].source.path -eq './plugins/serial-monitor') 'Native Codex marketplace cannot resolve the plugin.'
Assert-True ($manifest.'$schema' -eq 'https://agent-plugins.org/schemas/1.0.0/plugin.schema.json') 'Portable plugin schema is missing.'
Assert-True ($marketplace.plugins[0].source -eq './plugins/serial-monitor') 'Marketplace does not reference the packaged plugin.'
foreach ($automatic in @('mcp.json','mcp.codex.json','.mcp.json','scripts\start_mcp.py')) {
    Assert-True (!(Test-Path -LiteralPath (Join-Path $pluginRoot $automatic))) "Unexpected automatic launcher: $automatic"
}
$server = (Read-Json (Join-Path $pluginRoot 'mcp.windows.json')).mcpServers.'serial-monitor'
Assert-True ($server.type -eq 'stdio' -and $server.command -eq 'powershell.exe') 'Optional MCP must use Windows PowerShell.'
Assert-True ($server.args[-1] -eq '${PLUGIN_ROOT}/scripts/Start-SerialMonitorMcp.ps1') 'Wrong optional launcher.'
Assert-True ($server.args -contains '-NoProfile' -and $server.args -contains '-NonInteractive') 'Interactive MCP launcher.'
$passed++

$package = & $packager -OutputDirectory (Join-Path $scratch 'package')
Assert-True (Test-Path -LiteralPath $package.ChecksumPath -PathType Leaf) 'Plugin checksum is missing.'
$archive = [IO.Compression.ZipFile]::OpenRead($package.ZipPath)
try {
    $entries = @($archive.Entries | ForEach-Object FullName)
    foreach ($required in @('.agents/plugins/marketplace.json', '.claude-plugin/marketplace.json', 'README.md', 'LICENSE', 'docs/agent_plugins.md', 'docs/ai_control.md', 'docs/automation-compatibility.md', 'docs/automation-modbus.md', 'docs/automation-rx-check.md', 'docs/ssh-serial-agent.md',
        'plugins/serial-monitor/plugin.json', 'plugins/serial-monitor/mcp.windows.json',
        'plugins/serial-monitor/.claude-plugin/plugin.json', 'plugins/serial-monitor/.codex-plugin/plugin.json',
        'plugins/serial-monitor/scripts/Start-SerialMonitorMcp.ps1',
        'plugins/serial-monitor/skills/serial-monitor-control/SKILL.md',
        'plugins/serial-monitor/skills/serial-monitor-ssh/SKILL.md',
        'plugins/serial-monitor/scripts/Invoke-SerialCtl.ps1', 'plugins/serial-monitor/scripts/linux-python.sh',
        'plugins/serial-monitor/skills/serial-monitor-control/scripts/Get-ProjectNotePath.ps1',
        'plugins/serial-monitor/skills/serial-monitor-control/references/firmware-notes.md',
        'plugins/serial-monitor/skills/serial-monitor-ssh/references/firmware-notes.md',
        'plugins/serial-monitor/skills/serial-monitor-control/references/cli.md',
        'plugins/serial-monitor/skills/serial-monitor-control/references/mcp.md',
        'plugins/serial-monitor/skills/serial-monitor-ssh/references/terminal.md')) {
        Assert-True ($entries -contains ('SerialMonitorPlugin/' + $required)) "ZIP is missing a required/hidden file: $required"
    }
    Assert-True (-not ($entries -like 'SerialMonitorPlugin/plugins/serial-monitor-linux/*')) 'ZIP contains the retired Linux plugin.'
    Assert-True (-not ($entries -like '*/assets/memory/*')) 'ZIP contains retired product memory templates.'
    Assert-True (@($entries | Where-Object { $_ -match '\.(exe|dll|pdb|bin)$|serial-monitor\.local\.json|\.serial-monitor-skill\.json' }).Count -eq 0) 'Plugin ZIP contains app binaries or machine-specific settings.'
    Assert-True (@($entries | Where-Object { $_ -match '(^|/)\.\./|^[A-Za-z]:|^/' }).Count -eq 0) 'ZIP contains an escaping path.'
}
finally { $archive.Dispose() }
# The serial and firmware workflows must share the same per-host lookup.
foreach ($name in @('serial-monitor-control', 'serial-monitor-ssh')) {
    $skill = Join-Path $package.StageDirectory "plugins\serial-monitor\skills\$name"
    $prompt = [IO.File]::ReadAllText((Join-Path $skill 'SKILL.md'))
    Assert-True ($prompt.Contains('version: "' + $compatibility.pluginVersion + '"')) "Skill version mismatch: $name"
    Assert-True ($prompt.Contains('(references/firmware-notes.md)')) "Missing project note guide: $name"
    foreach ($guide in @('firmware.md', 'serial.md')) {
        $text = [IO.File]::ReadAllText((Join-Path $skill "references\$guide"))
        Assert-True ($text.Contains('(firmware-notes.md)')) "Missing note workflow: $name/$guide"
    }
    $notes = [IO.File]::ReadAllText((Join-Path $skill 'references\firmware-notes.md'))
    Assert-True ($prompt.Contains('English for new notes') -and $notes.Contains('new notes in English') -and
        $notes.Contains("existing note's language") -and $prompt.Contains("Reply in the user's language")) "Wrong note or chat language policy: $name"
    foreach ($term in @('aliases', 'checksums/CRC', 'test packets', 'observed RX', 'capture evidence')) {
        Assert-True ($notes.Contains($term)) "Missing protocol or test guidance in $name for $term"
    }
    foreach ($file in Get-ChildItem -LiteralPath $skill -File -Force -Recurse) {
        $text = [IO.File]::ReadAllText($file.FullName)
        Assert-True ($text -notmatch 'SerialMonitor[\\/]Notes|assets[\\/]memory|PRODUCT_TEMPLATE\.md|INDEX\.md') "Retired note workflow in $file"
    }
}
$passed++
foreach ($markdownFile in @(Get-ChildItem -LiteralPath $package.StageDirectory -Recurse -Force -Filter '*.md' -File)) {
    $markdown = [IO.File]::ReadAllText($markdownFile.FullName, [Text.Encoding]::UTF8)
    foreach ($match in [regex]::Matches($markdown, '\[[^\]]*\]\(([^\)]+)\)')) {
        $target = $match.Groups[1].Value
        if ($target -match '^(?:[a-zA-Z][a-zA-Z0-9+.-]*:|#)') { continue }
        $target = [uri]::UnescapeDataString(($target -split '[#?]')[0])
        $localTarget = [IO.Path]::GetFullPath((Join-Path $markdownFile.DirectoryName $target))
        Assert-True (Test-Path -LiteralPath $localTarget) "Plugin Markdown link is broken: $($markdownFile.FullName) -> $target"
    }
}
$expectedHash = (Get-FileHash -LiteralPath $package.ZipPath -Algorithm SHA256).Hash
Assert-True (([IO.File]::ReadAllText($package.ChecksumPath)).StartsWith($expectedHash)) 'Plugin checksum does not match the archive.'
$passed++

# Compile a controlled CLI fixture into a path containing shell metacharacters.
# The launcher must pass paths as arguments, never interpret them as shell code.
$unicode = ([string][char]0xD55C) + [char]0xAE00
$specialDirectory = Join-Path $scratch ($unicode + ' '' $literal ` [custom] ; path')
New-Item -ItemType Directory -Force -Path $specialDirectory | Out-Null
$mockCli = Join-Path $specialDirectory 'serialctl.exe'
$mockSource = @'
using System;
using System.IO;
using System.Diagnostics;
using System.Text;
using System.Threading;
public static class MockSerialMonitorCli {
    public static int Main(string[] args) {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length > 0 && args[0] == "describe") {
            var marker = Environment.GetEnvironmentVariable("SERIAL_MONITOR_TEST_PID");
            if (!String.IsNullOrEmpty(marker)) File.WriteAllText(marker, Process.GetCurrentProcess().Id.ToString());
            if (Environment.GetEnvironmentVariable("SERIAL_MONITOR_TEST_HANG") == "true") Thread.Sleep(10000);
            Console.WriteLine(Environment.GetEnvironmentVariable("SERIAL_MONITOR_TEST_METADATA"));
            return 0;
        }
        if (args.Length > 0 && args[0] == "mcp") {
            var marker = Environment.GetEnvironmentVariable("SERIAL_MONITOR_TEST_MCP_PID");
            if (!String.IsNullOrEmpty(marker)) {
                File.WriteAllText(marker, Process.GetCurrentProcess().Id.ToString());
                var output = Environment.GetEnvironmentVariable("SERIAL_MONITOR_TEST_STREAM") == "stderr" ? Console.Error : Console.Out;
                if (Environment.GetEnvironmentVariable("SERIAL_MONITOR_TEST_FLOOD") == "true") {
                    while (true) { output.Write(new string('X', 8192)); output.Flush(); }
                }
                output.WriteLine("fixture output");
                output.Flush();
                Console.In.ReadToEnd();
            } else Console.WriteLine("MCP_SHOULD_NOT_START_FOR_INVALID_METADATA");
        }
        return 0;
    }
}
'@
$compiledMock = Join-Path $scratch 'fixture-serialctl.exe'
Add-Type -TypeDefinition $mockSource -OutputAssembly $compiledMock -OutputType ConsoleApplication
Copy-Item -LiteralPath $compiledMock -Destination $mockCli
$metadata = @{ success = $true; data = @{ schemaVersion = 1; controlApiVersion = '1.0'; cliVersion = '1.6.0'; minimumPluginVersion = '1.0.0' } }
$goodJson = $metadata | ConvertTo-Json -Depth 5 -Compress
$result = Run-Launcher $pluginRoot $mockCli 'describe' '' @{ SERIAL_MONITOR_TEST_METADATA = $goodJson }
Assert-True ($result.ExitCode -eq 0 -and $result.Error -eq '') ('Valid CLI probe failed: ' + $result.Error)
Assert-True (($result.Output | ConvertFrom-Json).data.cliVersion -eq '1.6.0') 'Probe stdout contains startup text or lost JSON.'
$passed++

# Host output can close or stop draining while stdin remains open. Exercise the
# actual PowerShell launcher, including its child cleanup, on both output streams.
foreach ($stream in @('stdout', 'stderr')) {
    foreach ($failure in @('closed', 'blocked')) {
        $marker = Join-Path $scratch ("mcp-$stream-$failure-pid.txt")
        $launcher = Join-Path $pluginRoot 'scripts\Start-SerialMonitorMcp.ps1'
        $arguments = '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $launcher +
            '" -CliPath "' + $mockCli + '"'
        $start = [Diagnostics.ProcessStartInfo]::new($powershell, $arguments)
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardInput = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.EnvironmentVariables['SERIAL_MONITOR_TEST_METADATA'] = $goodJson
        $start.EnvironmentVariables['SERIAL_MONITOR_TEST_MCP_PID'] = $marker
        $start.EnvironmentVariables['SERIAL_MONITOR_TEST_STREAM'] = $stream
        $start.EnvironmentVariables['SERIAL_MONITOR_TEST_FLOOD'] = if ($failure -eq 'blocked') { 'true' } else { 'false' }
        $process = [Diagnostics.Process]::Start($start)
        try {
            $target = if ($stream -eq 'stdout') { $process.StandardOutput } else { $process.StandardError }
            $other = if ($stream -eq 'stdout') { $process.StandardError } else { $process.StandardOutput }
            $drain = $other.ReadToEndAsync()
            if ($failure -eq 'closed') { $target.Close() }
            Assert-True ($process.WaitForExit(15000)) "Plugin hung with $failure $stream and open stdin."
            Assert-True ($process.ExitCode -ne 0) "Plugin reported success with $failure $stream."
            Assert-True (Test-Path -LiteralPath $marker -PathType Leaf) 'MCP fixture did not start.'
            $fixtureProcessId = [int][IO.File]::ReadAllText($marker)
            Assert-True (-not (Get-Process -Id $fixtureProcessId -ErrorAction SilentlyContinue)) "Plugin leaked its child with $failure $stream."
            Assert-True ($drain.Wait(2000)) 'Unaffected output stream remained open.'
        }
        finally {
            if (-not $process.HasExited) { $process.Kill(); $process.WaitForExit(1000) | Out-Null }
            if (Test-Path -LiteralPath $marker -PathType Leaf) {
                $fixture = Get-Process -Id ([int][IO.File]::ReadAllText($marker)) -ErrorAction SilentlyContinue
                if ($fixture) { $fixture.Kill(); $fixture.Dispose() }
            }
            $process.Dispose()
        }
        $passed++
    }
}

foreach ($invalid in @('old-cli', 'future-api', 'future-plugin', 'bad-json')) {
    $metadata.data.cliVersion = '1.6.0'
    $metadata.data.controlApiVersion = '1.0'
    $metadata.data.minimumPluginVersion = '1.0.0'
    switch ($invalid) {
        'old-cli' { $metadata.data.cliVersion = '1.5.2' }
        'future-api' { $metadata.data.controlApiVersion = '2.0' }
        'future-plugin' { $metadata.data.minimumPluginVersion = '2.0.0' }
    }
    $json = if ($invalid -eq 'bad-json') { 'old application help output' } else { $metadata | ConvertTo-Json -Depth 5 -Compress }
    $result = Run-Launcher $pluginRoot $mockCli 'mcp' '' @{ SERIAL_MONITOR_TEST_METADATA = $json }
    Assert-True ($result.ExitCode -ne 0 -and $result.Output -eq '' -and $result.Error.Contains('Serial Monitor plugin:')) "Invalid metadata started MCP or contaminated stdout: $invalid"
    $passed++
}

$result = Run-Launcher $pluginRoot (Join-Path $scratch 'missing.exe') 'mcp'
Assert-True ($result.ExitCode -ne 0 -and $result.Output -eq '' -and $result.Error.Length -gt 0) 'Missing executable did not fail clearly on stderr.'
$passed++

# A hung compatibility probe has a bounded lifetime and leaves no child behind.
$timeoutPlugin = Join-Path $scratch 'timeout-plugin'
Copy-Item -LiteralPath $pluginRoot -Destination $timeoutPlugin -Recurse -Force
$shortCompatibility = Read-Json (Join-Path $timeoutPlugin 'compatibility.json')
# Leave time for cold CLR/process startup on a busy build machine. The fixture
# deliberately sleeps for ten seconds after writing its PID, so a two-second
# deadline still proves probe timeout and child cleanup without testing startup
# scheduling against an unrealistically narrow 200 ms window.
$shortCompatibility.probeTimeoutMs = 2000
[IO.File]::WriteAllText((Join-Path $timeoutPlugin 'compatibility.json'), ($shortCompatibility | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
$pidMarker = Join-Path $scratch 'probe-pid.txt'
$result = Run-Launcher $timeoutPlugin $mockCli 'mcp' '' @{ SERIAL_MONITOR_TEST_HANG = 'true'; SERIAL_MONITOR_TEST_PID = $pidMarker }
Assert-True ($result.ExitCode -ne 0 -and $result.Output -eq '' -and $result.Error.Contains('timed out')) 'Hung probe was not bounded.'
Assert-True (Test-Path -LiteralPath $pidMarker -PathType Leaf) 'Timed probe fixture did not start.'
$probeProcessId = [int][IO.File]::ReadAllText($pidMarker)
Assert-True (-not (Get-Process -Id $probeProcessId -ErrorAction SilentlyContinue)) 'Timed out probe leaked its CLI process.'
$passed++

# Local sources must resolve their own app without changing environment, registry
# or clients. The fake file is resolved but never executed in this check.
$localApp = Join-Path $scratch 'portable application'
$localPlugin = Join-Path $localApp 'agent-plugin\plugins\serial-monitor'
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $localPlugin) | Out-Null
Copy-Item -LiteralPath $pluginRoot -Destination $localPlugin -Recurse -Force
New-Item -ItemType Directory -Force -Path (Join-Path $localApp 'tools') | Out-Null
$nearbyCli = Join-Path $localApp 'tools\serialctl.exe'
Copy-Item -LiteralPath $mockCli -Destination $nearbyCli
$previousOverride = $env:SERIAL_MONITOR_CLI
try {
    $env:SERIAL_MONITOR_CLI = $null
    $resolved = & (Join-Path $localPlugin 'scripts\Resolve-SerialMonitorCli.ps1')
    Assert-True ($resolved -eq $nearbyCli) 'Local marketplace did not prefer its nearby application.'
    $env:SERIAL_MONITOR_CLI = Join-Path $scratch 'missing-override.exe'
    $failed = $false
    try { & (Join-Path $localPlugin 'scripts\Resolve-SerialMonitorCli.ps1') | Out-Null } catch { $failed = $true }
    Assert-True $failed 'An invalid explicit environment override silently selected another installation.'
}
finally { $env:SERIAL_MONITOR_CLI = $previousOverride }
$passed++

function Resolve-WithRunningApps([string[]]$ApplicationPaths, [string]$ExplicitPath = '') {
    # The mock only lives in this function scope. The actual resolver is still
    # invoked as a script, and no registry/process/client settings are mutated.
    function Get-Process {
        param([string]$Name, $ErrorAction)
        foreach ($application in $ApplicationPaths) { [PSCustomObject]@{ Path = $application } }
    }
    & (Join-Path $pluginRoot 'scripts\Resolve-SerialMonitorCli.ps1') -CliPath $ExplicitPath
}
$runningApps = @()
foreach ($name in @('running A', 'running B')) {
    $applicationRoot = Join-Path $scratch $name
    New-Item -ItemType Directory -Force -Path (Join-Path $applicationRoot 'tools') | Out-Null
    $application = Join-Path $applicationRoot 'SerialMonitor.WinUI.exe'
    [IO.File]::WriteAllBytes($application, [byte[]]@(77, 90))
    Copy-Item -LiteralPath $mockCli -Destination (Join-Path $applicationRoot 'tools\serialctl.exe')
    $runningApps += $application
}
$previousOverride = $env:SERIAL_MONITOR_CLI
try {
    $env:SERIAL_MONITOR_CLI = $null
    $expected = Join-Path (Split-Path -Parent $runningApps[0]) 'tools\serialctl.exe'
    Assert-True ((Resolve-WithRunningApps @($runningApps[0])) -eq $expected) 'Cached plugin could not locate the unique running portable GUI.'
    Assert-True ((Resolve-WithRunningApps @($runningApps[0], $runningApps[0])) -eq $expected) 'Two GUI instances from one app directory were treated as ambiguous binaries.'
    $failed = $false
    try { Resolve-WithRunningApps $runningApps | Out-Null } catch { $failed = $true }
    Assert-True $failed 'Different running application folders were selected arbitrarily.'
    Assert-True ((Resolve-WithRunningApps $runningApps $mockCli) -eq $mockCli) 'Explicit binary selection did not override multiple running apps.'
}
finally { $env:SERIAL_MONITOR_CLI = $previousOverride }
$passed++

if (-not $CliPath) {
    foreach ($configuration in @('Debug', 'Release')) {
        $candidate = Join-Path $repoRoot "SerialMonitor.Cli\bin\$configuration\net11.0\serialctl.exe"
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { $CliPath = $candidate; break }
    }
}
if (-not $CliPath -or -not (Test-Path -LiteralPath $CliPath -PathType Leaf)) {
    throw 'Build SerialMonitor.Cli first or pass -CliPath for the end-to-end MCP launcher test.'
}
$CliPath = (Resolve-Path -LiteralPath $CliPath).ProviderPath
$result = Run-Launcher $pluginRoot $CliPath 'describe'
Assert-True ($result.ExitCode -eq 0 -and $result.Error -eq '') ('Real CLI compatibility probe failed: ' + $result.Error)
Assert-True (($result.Output | ConvertFrom-Json).data.controlApiVersion -eq '1.0') 'Real CLI metadata was not forwarded unchanged.'
$passed++

$requests = @(
    @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{ protocolVersion = '2024-11-05'; capabilities = @{}; clientInfo = @{ name = 'plugin-test'; version = '1.0.0' } } },
    @{ jsonrpc = '2.0'; method = 'notifications/initialized' },
    @{ jsonrpc = '2.0'; id = 2; method = 'ping' },
    @{ jsonrpc = '2.0'; id = 3; method = 'tools/list' },
    @{ jsonrpc = '2.0'; id = 4; method = 'tools/call'; params = @{ name = 'serial_get_capabilities'; arguments = @{} } }
)
$inputText = (@($requests | ForEach-Object { $_ | ConvertTo-Json -Depth 8 -Compress }) -join "`n") + "`n"
# Reproduce GitHub Actions' Windows PowerShell console default on every machine.
$previousInputEncoding = [Console]::InputEncoding
try {
    [Console]::InputEncoding = [Text.UTF8Encoding]::new($true)
    $result = Run-Launcher $pluginRoot $CliPath 'mcp' $inputText
}
finally { [Console]::InputEncoding = $previousInputEncoding }
Assert-True ($result.ExitCode -eq 0 -and $result.Error -eq '') ('End-to-end MCP launcher failed: ' + $result.Error)
$responses = @($result.Output -split '\r?\n' | Where-Object { $_ } | ForEach-Object { $_ | ConvertFrom-Json })
Assert-True ($responses.Count -eq 4) 'MCP launcher added stdout text, lost responses or failed to preserve EOF.'
$rpcErrors = @($responses | Where-Object { $_.error })
Assert-True ($rpcErrors.Count -eq 0) ('MCP launcher returned JSON-RPC errors: ' + ($rpcErrors | ConvertTo-Json -Depth 6 -Compress))
$tools = @($responses | Where-Object id -eq 3)[0].result.tools
Assert-True (@($tools | Where-Object name -eq 'serial_get_capabilities').Count -eq 1) 'Live discovery tool is missing from MCP.'
Assert-True ('serial_terminal_list' -in $tools.name -and 'serial_terminal_read' -in $tools.name -and
    'serial_terminal_input' -in $tools.name) 'Local terminal tools missing from MCP.'
Assert-True ('serial_rule_list' -in $tools.name -and 'serial_rule_apply' -in $tools.name) 'Rule tools missing from MCP.'
Assert-True ('serial_reserve' -in $tools.name -and 'serial_release' -in $tools.name -and
    'serial_reservation_status' -in $tools.name) 'Reservation tools missing from MCP.'
Assert-True ('serial_command_apply' -in $tools.name -and 'serial_command_run' -in $tools.name -and
    'serial_event_stats' -in $tools.name) 'Quick commands or event statistics missing from MCP.'
$capabilityResponse = @($responses | Where-Object id -eq 4)[0].result
Assert-True (-not $capabilityResponse.isError) 'Read-only capability discovery failed through MCP.'
$passed++

# Exercise the per-user pin and the read-only flag without touching the real profile.
$localSettings = Join-Path $scratch 'test-home'
$automationDir = Join-Path $localSettings 'SerialMonitor\automation'
New-Item -ItemType Directory -Force -Path $automationDir | Out-Null
$configFile = Join-Path $automationDir 'plugin-settings.json'
[IO.File]::WriteAllText($configFile, (@{ cliPath = $CliPath; readOnly = $true } | ConvertTo-Json))
$settingsEnv = @{ LOCALAPPDATA = $localSettings }
$previousLocal = $env:LOCALAPPDATA
$previousCli = $env:SERIAL_MONITOR_CLI
try {
    $env:LOCALAPPDATA = $localSettings
    $env:SERIAL_MONITOR_CLI = $null
    $entry = Join-Path $pluginRoot 'scripts\Invoke-SerialCtl.ps1'
    $metadata = & $entry describe --json | ConvertFrom-Json
    Assert-True ($metadata.success -and $metadata.data.readOnly -and 'serial_send' -notin $metadata.data.tools.name) 'CLI ignored plugin read-only settings.'
    $denied = & $entry request --text status --instance instance-missing | ConvertFrom-Json
    Assert-True (!$denied.success -and $denied.error.code -eq 'read_only') 'CLI did not reject TX before discovery.'
    $passed++
}
finally {
    $env:LOCALAPPDATA = $previousLocal
    $env:SERIAL_MONITOR_CLI = $previousCli
}
$result = Run-Launcher $pluginRoot '' 'doctor' '' $settingsEnv
Assert-True ($result.ExitCode -eq 0) ('Pinned CLI diagnosis failed: ' + $result.Error)
$diagnosis = ($result.Output | ConvertFrom-Json).data
Assert-True ($diagnosis.resolution -eq 'plugin-settings' -and $diagnosis.cliPath -eq $CliPath -and
    $diagnosis.cliToolCount -eq $tools.Count -and $diagnosis.missingFeatures.Count -eq 0 -and
    $diagnosis.skillVersion -eq $manifest.version -and $diagnosis.readOnly -and !$diagnosis.updateRecommended) 'Incorrect plugin diagnosis.'
$passed++
$result = Run-Launcher $pluginRoot '' 'mcp' $inputText $settingsEnv
Assert-True ($result.ExitCode -eq 0 -and !$result.Error) ('Inspection launch failed: ' + $result.Error)
$restricted = @($result.Output -split '\r?\n' | Where-Object { $_ } | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object id -eq 3)[0].result.tools
Assert-True ('serial_modbus_build' -in $restricted.name -and 'serial_modbus_read' -notin $restricted.name -and
    'serial_terminal_list' -in $restricted.name -and 'serial_terminal_read' -in $restricted.name -and
    'serial_terminal_input' -notin $restricted.name -and
    'serial_rule_list' -in $restricted.name -and 'serial_rule_apply' -notin $restricted.name -and
    'serial_list_commands' -in $restricted.name -and 'serial_event_stats' -in $restricted.name -and
    'serial_reserve' -notin $restricted.name -and 'serial_release' -notin $restricted.name -and
    'serial_reservation_status' -in $restricted.name -and
    'serial_command_apply' -notin $restricted.name -and 'serial_command_run' -notin $restricted.name -and
    'serial_send' -notin $restricted.name -and 'serial_capture_rx' -notin $restricted.name) 'Unexpected tools in inspection mode.'
$passed++
$result = Run-Launcher $pluginRoot $mockCli 'mcp' '' @{ LOCALAPPDATA = $localSettings; SERIAL_MONITOR_TEST_METADATA = $goodJson }
Assert-True ($result.ExitCode -ne 0 -and !$result.Output -and $result.Error.Contains('read-only MCP')) 'An old CLI downgraded inspection mode.'
$passed++

# Real clients keep stdin open between requests. An EOF-only fixture cannot
# detect a buffered stdin pipe that deadlocks the initialize handshake.
$launcher = Join-Path $pluginRoot 'scripts\Start-SerialMonitorMcp.ps1'
$arguments = '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $launcher +
    '" -CliPath "' + $CliPath + '"'
$start = [Diagnostics.ProcessStartInfo]::new($powershell, $arguments)
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
$start.StandardErrorEncoding = [Text.UTF8Encoding]::new($false)
$previousInputEncoding = [Console]::InputEncoding
try {
    [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
    $process = [Diagnostics.Process]::Start($start)
}
finally { [Console]::InputEncoding = $previousInputEncoding }
try {
    $errorText = $process.StandardError.ReadToEndAsync()
    foreach ($request in $requests) {
        $process.StandardInput.WriteLine(($request | ConvertTo-Json -Depth 8 -Compress))
        $process.StandardInput.Flush()
        if (-not $request.ContainsKey('id')) { continue }
        $replyTask = $process.StandardOutput.ReadLineAsync()
        Assert-True ($replyTask.Wait(10000)) ('MCP response waited for stdin EOF: ' + $request.method)
        Assert-True ($null -ne $replyTask.Result) ('MCP closed before replying to ' + $request.method)
        $reply = $replyTask.Result | ConvertFrom-Json
        Assert-True ($reply.id -eq $request.id -and -not $reply.error) ('Interactive MCP request failed: ' + $request.method)
        if ($request.method -eq 'tools/call') {
            Assert-True (-not $reply.result.isError) 'Interactive capability discovery failed.'
        }
    }
    $trailingOutput = $process.StandardOutput.ReadToEndAsync()
    $process.StandardInput.Close()
    Assert-True ($process.WaitForExit(5000)) 'Interactive MCP did not exit after stdin EOF.'
    Assert-True ([Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($trailingOutput, $errorText), 2000)) 'Interactive MCP streams remained open.'
    Assert-True ($process.ExitCode -eq 0 -and $errorText.Result -eq '' -and $trailingOutput.Result -eq '') 'Interactive MCP emitted unexpected output or failed to exit cleanly.'
}
finally {
    # Closing input also releases the launcher-owned child on assertion failures.
    try { $process.StandardInput.Close() } catch { }
    if (-not $process.HasExited -and -not $process.WaitForExit(2000)) { $process.Kill() }
    $process.Dispose()
}
$passed++

# Installer preflight must reject stale binaries and skills, even when all paths
# exist and the plugin manifest still has the expected version.
$payload = Join-Path $scratch 'release payload'
New-Item -ItemType Directory -Force -Path $payload | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $payload 'Assets\FunBackgrounds') | Out-Null
Copy-Item -LiteralPath (Join-Path $repoRoot 'SerialMonitor.WinUI\Assets\xterm') -Destination (Join-Path $payload 'Assets') -Recurse
Copy-Item -LiteralPath (Join-Path $repoRoot 'SerialMonitor.WinUI\Assets\FunBackgrounds\default_cute_bg.jpg') `
    -Destination (Join-Path $payload 'Assets\FunBackgrounds\default_cute_bg.jpg')
Copy-Item -LiteralPath $package.StageDirectory -Destination (Join-Path $payload 'agent-plugin') -Recurse
New-Item -ItemType Directory -Force -Path (Join-Path $payload 'docs') | Out-Null
foreach ($guide in @('agent_plugins.md', 'ai_control.md', 'automation-compatibility.md', 'rule_batch_example.json', 'quick_commands_example.json', 'automation-modbus.md', 'automation-rx-check.md', 'ssh-serial-agent.md')) {
    Copy-Item -LiteralPath (Join-Path $repoRoot ('docs\' + $guide)) -Destination (Join-Path $payload ('docs\' + $guide))
}
Copy-Item -LiteralPath (Split-Path -Parent $CliPath) -Destination (Join-Path $payload 'tools') -Recurse
$project = [xml][IO.File]::ReadAllText((Join-Path $repoRoot 'SerialMonitor.WinUI\SerialMonitor.WinUI.csproj'))
$appVersion = [string]$project.Project.PropertyGroup.Version
$fixtureSource = 'using System.Reflection; [assembly: AssemblyInformationalVersion("' + $appVersion + '")] public static class PayloadGui { public static void Main() {} }'
$fixtureGui = Join-Path $payload 'SerialMonitor.WinUI.exe'
Add-Type -TypeDefinition $fixtureSource -OutputAssembly $fixtureGui -OutputType ConsoleApplication
$checker = Join-Path $PSScriptRoot 'check_release_payload.ps1'
$checked = & $checker -PortableDirectory $payload
Assert-True ($checked.Checked -and $checked.Version -eq $appVersion) 'Valid release payload was rejected.'
$passed++
foreach ($relative in @('tools\serialctl.exe', 'agent-plugin\plugins\serial-monitor\skills\serial-monitor-control\SKILL.md',
    'agent-plugin\plugins\serial-monitor\skills\serial-monitor-ssh\SKILL.md',
    'agent-plugin\plugins\serial-monitor\scripts\Invoke-SerialCtl.ps1',
    'agent-plugin\.agents\plugins\marketplace.json', 'docs\ssh-serial-agent.md', 'docs\rule_batch_example.json', 'docs\quick_commands_example.json')) {
    $path = Join-Path $payload $relative
    $backup = $path + '.original'
    Copy-Item -LiteralPath $path -Destination $backup
    try {
        if ($relative -eq 'tools\serialctl.exe') { Copy-Item -LiteralPath $mockCli -Destination $path -Force }
        else { [IO.File]::AppendAllText($path, "`nstale payload") }
        $failed = $false
        try { $null = & $checker -PortableDirectory $payload } catch { $failed = $true }
        Assert-True $failed "Stale release payload was accepted: $relative"
    }
    finally { Move-Item -LiteralPath $backup -Destination $path -Force }
    $passed++
}

# A prior CLI with the same product version and API can pass ordinary discovery
# while rejecting the options used by the GUI's SSH sharing worker.
$legacySource = @'
using System;
using System.Reflection;
[assembly: AssemblyInformationalVersion("APP_VERSION")]
public static class LegacyCli {
    public static int Main(string[] args) {
        if (args.Length > 0 && args[0] == "describe") {
            Console.WriteLine("{\"success\":true,\"data\":{\"schemaVersion\":1,\"controlApiVersion\":\"1.0\",\"cliVersion\":\"APP_VERSION\",\"minimumPluginVersion\":\"1.0.0\"}}");
            return 0;
        }
        return Array.IndexOf(args, "--share-full") >= 0 ? 1 : 0;
    }
}
'@
$legacyCli = Join-Path $scratch 'legacy-same-version.exe'
Add-Type -TypeDefinition ($legacySource.Replace('APP_VERSION', $appVersion)) -OutputAssembly $legacyCli -OutputType ConsoleApplication
$path = Join-Path $payload 'tools\serialctl.exe'
$backup = $path + '.original'
Copy-Item -LiteralPath $path -Destination $backup
try {
    Copy-Item -LiteralPath $legacyCli -Destination $path -Force
    $failed = $false
    try { $null = & $checker -PortableDirectory $payload }
    catch {
        if ($_.Exception.Message -notlike '*SSH sharing worker*') { throw }
        $failed = $true
    }
    Assert-True $failed 'Release check accepted a CLI without SSH sharing support.'
}
finally { Move-Item -LiteralPath $backup -Destination $path -Force }
$passed++

Write-Output "Plugin packaging, compatibility, stdio and release payload tests passed: $passed"
