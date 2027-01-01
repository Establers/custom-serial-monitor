[CmdletBinding()]
param([Parameter(Mandatory = $true)][string]$ProjectRoot)

# Offline lookup only. Never create files or open the serial device.
$ErrorActionPreference = 'Stop'
$root = Get-Item -LiteralPath $ProjectRoot -Force -ErrorAction Stop
if ($root.PSProvider.Name -ne 'FileSystem' -or !$root.PSIsContainer -or !$env:USERPROFILE) { throw 'No project or user home' }
$profileDir = Get-Item -LiteralPath $env:USERPROFILE -Force -ErrorAction Stop
if ($profileDir.PSProvider.Name -ne 'FileSystem' -or !$profileDir.PSIsContainer -or
    ($profileDir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid user home' }
$key = $root.FullName.ToLowerInvariant()
$hash = [Security.Cryptography.SHA256]::Create()
try { $bytes = $hash.ComputeHash([Text.Encoding]::UTF8.GetBytes($key)) }
finally { $hash.Dispose() }
$id = [BitConverter]::ToString($bytes, 0, 8).Replace('-', '').ToLowerInvariant()
$name = ($root.Name.ToLowerInvariant() -replace '[^\p{L}\p{Nd}_-]+', '-').Trim('-')
if (!$name) { $name = 'project' }
$name = $name.Substring(0, [Math]::Min(40, $name.Length))
$note = $profileDir.FullName
$fileName = "$name-$id.md"
foreach ($part in '.serial-monitor', 'skills', 'docs', $fileName) {
    $note = [IO.Path]::Combine($note, $part)
    if (Test-Path -LiteralPath $note -ErrorAction Stop) {
        $item = Get-Item -LiteralPath $note -Force -ErrorAction Stop
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked note path' }
        if ($item.PSIsContainer -ne ($part -ne $fileName)) { throw 'Unexpected note path type' }
    }
}
if ($note -eq $key -or $note.StartsWith($key.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Note would be in the project'
}
$note
