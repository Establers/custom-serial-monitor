# Keep the plugin's path pin, compatibility checks and read-only policy on
# every invocation. Do not turn CLI arguments into a shell command string.
& (Join-Path $PSScriptRoot 'Start-SerialMonitorMcp.ps1') -Mode cli -CliArguments $args
exit $LASTEXITCODE
