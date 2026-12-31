[CmdletBinding()]
param([Parameter(Mandatory = $true)][string]$SkillRoot)

$ErrorActionPreference = 'Stop'
$entry = Join-Path $SkillRoot 'SKILL.md'
# Codex 0.177.1 counts the UTF-8 file including frontmatter. Check the
# Windows checkout even on a machine where Git used LF.
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$text = $utf8.GetString([IO.File]::ReadAllBytes($entry))
$size = $utf8.GetByteCount(($text -replace '(?<!\r)\n', "`r`n"))
if ($size -gt 8000) {
    throw "$entry exceeds the Codex prompt limit ($size > 8000 bytes with CRLF). Move task details into references/."
}
