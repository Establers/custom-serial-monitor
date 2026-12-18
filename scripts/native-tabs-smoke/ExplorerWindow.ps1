# Opt-in only. Use a new window on the loopback fixture, never the user's files.
function Open-ExplorerFixture([string]$Root) {
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, WindowsBase
    Add-Type -TypeDefinition @"
using System.Runtime.InteropServices;
public static class FixtureWindow {
    [DllImport("user32.dll")] public static extern bool ShowWindow(nint h, int state);
    [DllImport("user32.dll")] public static extern bool MoveWindow(nint h, int x, int y, int w, int height, bool repaint);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
}
"@
    if ([FixtureWindow]::GetSystemMetrics(0) -lt 1900 -or [FixtureWindow]::GetSystemMetrics(1) -lt 960) {
        throw 'Explorer checks require a 1920x1080 desktop at 100% scaling.'
    }
    $folder = Join-Path $Root 'Explorer-test'
    $source = Join-Path $folder 'upload-bundle'
    New-Item -ItemType Directory -Path (Join-Path $source 'sub'),(Join-Path $source 'empty') | Out-Null
    [IO.File]::WriteAllBytes((Join-Path $source 'sub\adc.log'), [Security.Cryptography.RandomNumberGenerator]::GetBytes(65537))
    $shell = New-Object -ComObject Shell.Application
    $previous = @($shell.Windows() | ForEach-Object { $_.HWND })
    $shell.Explore($folder)
    for ($i = 0; $i -lt 100; $i++) {
        Start-Sleep -Milliseconds 100
        foreach ($window in $shell.Windows()) {
            if ($window.HWND -notin $previous -and $window.Document.Folder.Self.Path -eq $folder) { return $window }
        }
    }
    throw 'No new File Explorer window opened for the temporary folder.'
}

function Get-ExplorerTargets($Window) {
    $handle = [IntPtr]$Window.HWND
    [void][FixtureWindow]::ShowWindow($handle, 9)
    if (![FixtureWindow]::MoveWindow($handle, 1110, 0, 800, 900, $true)) { throw 'Cannot position Explorer.' }
    Start-Sleep -Milliseconds 650
    $root = [Windows.Automation.AutomationElement]::FromHandle($handle)
    $name = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'upload-bundle')
    $type = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem)
    $match = [Windows.Automation.AndCondition]::new($name, $type)
    $item = $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $match)
    if (!$item) { throw 'Missing upload-bundle in Explorer.' }
    $bounds = $item.Current.BoundingRectangle
    return @{ handle = $handle.ToInt64(); x = [int]($bounds.Left + 40); y = [int]($bounds.Top + $bounds.Height/2) } | ConvertTo-Json -Compress
}
