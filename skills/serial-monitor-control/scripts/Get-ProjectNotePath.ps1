[CmdletBinding()]
param([Parameter(Mandatory = $true)][string]$ProjectRoot)

# Offline lookup only. Never create files or open the serial device.
$ErrorActionPreference = 'Stop'
$absolute = '^(?:[a-z]:[\\/]|\\\\[^\\/]+[\\/][^\\/]+)'
if ($ProjectRoot -notmatch $absolute -or $env:USERPROFILE -notmatch $absolute) {
    throw 'Use absolute paths for the project and Windows user profile.'
}

# Resolve aliases in the root and its parents before deriving the key. Resolve-Path
# alone retains junction names in both Windows PowerShell 5.1 and PowerShell 7.
function Resolve-NoteProjectRoot([string]$Path) {
    for ($hop = 0; $hop -lt 32; $hop++) {
        $directory = Get-Item -LiteralPath $Path -Force
        if ($directory -isnot [IO.DirectoryInfo]) { throw 'Not a project directory' }
        for ($link = $directory; $link; $link = $link.Parent) {
            if (($link.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
                $link.LinkType -in 'Junction', 'SymbolicLink') { break }
        }
        if (!$link) { return $directory }
        $target = @($link.Target)[0]
        if (!$target) { throw 'Cannot resolve project directory link' }
        $suffix = $directory.FullName.Substring($link.FullName.Length).TrimStart('\')
        $Path = [IO.Path]::Combine($link.Parent.FullName, $target, $suffix)
    }
    throw 'Too many project directory links'
}

$root = Resolve-NoteProjectRoot $ProjectRoot
$profileDir = Get-Item -LiteralPath $env:USERPROFILE -Force -ErrorAction Stop
if ($profileDir.PSProvider.Name -ne 'FileSystem' -or !$profileDir.PSIsContainer -or
    ($profileDir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid user home' }
$key = $root.FullName.ToLowerInvariant()
if ($root.Parent) { $key = $key.TrimEnd('\') }
$name = ($root.Name.ToLowerInvariant() -replace '[^\p{L}\p{Nd}_-]+', '-').Trim('-')
if (!$name) { $name = 'project' }
$name = $name.Substring(0, [Math]::Min(40, $name.Length))
$folder = $profileDir.FullName
foreach ($part in '.serial-monitor', 'skills', 'docs') {
    $folder = [IO.Path]::Combine($folder, $part)
    if (Test-Path -LiteralPath $folder) {
        $item = Get-Item -LiteralPath $folder -Force
        if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Invalid note directory'
        }
    }
}
if ($folder -eq $key -or $folder.StartsWith($key.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Note would be in the project'
}

# Older helpers hashed a trailing separator when present. Only reuse that exact
# file if it already exists and there is no canonical note. Never move either.
$keys = @($key)
if ($root.Parent) { $keys += "$key\" }
$canonical = $null
foreach ($candidate in $keys) {
    $hash = [Security.Cryptography.SHA256]::Create()
    try { $bytes = $hash.ComputeHash([Text.Encoding]::UTF8.GetBytes($candidate)) }
    finally { $hash.Dispose() }
    $id = [BitConverter]::ToString($bytes, 0, 8).Replace('-', '').ToLowerInvariant()
    $note = [IO.Path]::Combine($folder, "$name-$id.md")
    if (!$canonical) { $canonical = $note }
    if (!(Test-Path -LiteralPath $note)) { continue }
    $file = Get-Item -LiteralPath $note -Force
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $file.LinkType -eq 'HardLink') { throw 'Expected an unlinked project note file' }
    return $note
}
$canonical
