<#
.SYNOPSIS
    Writes tests\sandbox\BinBack.local.wsb from the template BinBack.wsb with this repository's absolute path.

.DESCRIPTION
    Windows Sandbox .wsb files need absolute host paths. This script replaces the REPO_ROOT placeholder in the template with the
    repository root (two levels above this script) and writes BinBack.local.wsb (gitignored) next to it.
    It changes nothing else. With -Start it opens the generated file (starts Windows Sandbox).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tests\sandbox\prepare-sandbox.ps1 -Start
#>
[CmdletBinding()]
param([switch]$Start)

$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path.TrimEnd('\')
$template = Join-Path $PSScriptRoot 'BinBack.wsb'
$target = Join-Path $PSScriptRoot 'BinBack.local.wsb'

$exe = Join-Path $repoRoot 'publish\BinBack.exe'
if (-not (Test-Path -LiteralPath $exe)) {
    Write-Warning "publish\BinBack.exe fehlt - zuerst den Publish-Befehl aus README.md ausfuehren."
}
$installers = Join-Path $repoRoot 'tests\sandbox\installers\out'
if (-not (Test-Path -LiteralPath $installers)) {
    Write-Warning 'installers\out fehlt - zuerst tests\sandbox\build-test-installers.ps1 ausfuehren.'
}

$content = [System.IO.File]::ReadAllText($template)
$content = $content.Replace('__REPO_ROOT__', [System.Security.SecurityElement]::Escape($repoRoot))
[System.IO.File]::WriteAllText($target, $content, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "Geschrieben: $target"

if ($Start) {
    Invoke-Item -LiteralPath $target
}
else {
    Write-Host "Starten: Doppelklick auf die Datei oder erneut mit -Start."
}
