<#
.SYNOPSIS
    Builds the BinBack sandbox test installers into tests\sandbox\installers\out.

.DESCRIPTION
    Installs NOTHING. Checks for the build tools, prints the install commands for missing ones (run them yourself) and
    builds whatever is available:

      payload    BinBackTestTool.exe   .NET Framework csc.exe (part of Windows)        always
      WiX v5     BinBackTest-MSI.msi, BinBackTest-Bundle-Payload.msi, BinBackTest-Bundle-Setup.exe (Burn bundle, chained MSI)
                                    dotnet tool "wix" 5.x + extension WixToolset.Bal.wixext (bundle only)
      NSIS       BinBackTest-NSIS-Setup.exe, BinBackTest-NSIS-User-Setup.exe (per user)   makensis
      Inno Setup BinBackTest-Inno-Setup.exe   ISCC

    The broken package needs no build: installers\src\broken-package\install-broken-package.ps1 (run it inside the
    sandbox, elevated).

    The built installers are only ever run inside Windows Sandbox (see CHECKLISTE.md), never on the host. They refuse
    to install outside the sandbox (user WDAGUtilityAccount) unless given the override for a test VM:
    MSI ALLOWHOST=1, Burn bundle ALLOWHOST=1, NSIS /ALLOWHOST, Inno /ALLOWHOST=1.

.PARAMETER Clean
    Deletes installers\out before building.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tests\sandbox\build-test-installers.ps1
#>
[CmdletBinding()]
param([switch]$Clean)

$ErrorActionPreference = 'Stop'

$src = Join-Path $PSScriptRoot 'installers\src'
$out = Join-Path $PSScriptRoot 'installers\out'
$payloadOut = Join-Path $out 'payload'

$results = New-Object System.Collections.Generic.List[object]
$installHints = New-Object System.Collections.Generic.List[string]

function Add-Result([string]$Name, [string]$Status, [string]$Detail) {
    $results.Add([pscustomobject]@{ Paket = $Name; Status = $Status; Detail = $Detail })
}

function Find-Tool([string]$Command, [string[]]$Candidates) {
    $cmd = Get-Command $Command -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd) { return $cmd.Source }
    foreach ($candidate in $Candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate -PathType Leaf)) { return $candidate }
    }
    return $null
}

# Runs a native build command; returns $true on exit code 0.
function Invoke-NativeBuild([string]$Name, [string]$Exe, [string[]]$Arguments, [string]$Output) {
    Write-Host "== $Name" -ForegroundColor Cyan
    & $Exe @Arguments
    if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $Output)) {
        Add-Result $Name 'gebaut' $Output
        return $true
    }
    Add-Result $Name 'FEHLER' "Exit-Code $LASTEXITCODE"
    return $false
}

if ($Clean -and (Test-Path -LiteralPath $out)) {
    Remove-Item -LiteralPath $out -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $payloadOut | Out-Null

# --- Payload (always available: .NET Framework 4.x compiler ships with Windows) ---------------------------------------
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
    throw "csc.exe nicht gefunden ($csc). .NET Framework 4.x (Windows-Bestandteil) wird fuer die Test-Payload benoetigt."
}
$payloadExe = Join-Path $payloadOut 'BinBackTestTool.exe'
$null = Invoke-NativeBuild 'Payload BinBackTestTool.exe' $csc @('/nologo', '/target:winexe', '/optimize+', '/r:System.ServiceProcess.dll', "/out:$payloadExe", (Join-Path $src 'payload\BinBackTestTool.cs')) $payloadExe
Copy-Item -LiteralPath (Join-Path $src 'payload\readme.txt') -Destination $payloadOut -Force
Copy-Item -LiteralPath (Join-Path $src 'payload\settings.ini') -Destination $payloadOut -Force
if (-not (Test-Path -LiteralPath $payloadExe)) {
    throw 'Payload konnte nicht gebaut werden - Abbruch.'
}

# --- WiX v5 (dotnet tool "wix") ---------------------------------------------------------------------------------------
$wixRequired = '5.0.2'
$wix = Find-Tool 'wix' @((Join-Path $env:USERPROFILE '.dotnet\tools\wix.exe'))
if (-not $wix) {
    $installHints.Add("WiX v5:      dotnet tool install --global wix --version $wixRequired")
    $installHints.Add("             wix extension add -g WixToolset.Bal.wixext/$wixRequired")
    Add-Result 'WiX (MSI, Bundle)' 'uebersprungen' 'wix nicht gefunden'
}
else {
    $wixVersion = (& $wix --version | Select-Object -First 1).Trim()
    $wixSemVer = ($wixVersion -split '\+')[0]
    if (-not $wixSemVer.StartsWith('5.')) {
        $installHints.Add("WiX v5:      dotnet tool update --global wix --version $wixRequired   (gefunden: $wixVersion)")
        Add-Result 'WiX (MSI, Bundle)' 'uebersprungen' "WiX $wixVersion statt 5.x"
    }
    else {
        $productWxs = Join-Path $src 'wix\product.wxs'
        $msi = Join-Path $out 'BinBackTest-MSI.msi'
        $null = Invoke-NativeBuild 'WiX MSI' $wix @('build', '-arch', 'x64',
            '-d', 'ProductName=BinBackTest MSI',
            '-d', 'UpgradeCode=A77E316F-ACD7-4549-B5DE-5F3EF929CDC8',
            '-d', "PayloadDir=$payloadOut",
            '-o', $msi, $productWxs) $msi

        $payloadMsi = Join-Path $out 'BinBackTest-Bundle-Payload.msi'
        $payloadBuilt = Invoke-NativeBuild 'WiX Bundle-Payload-MSI' $wix @('build', '-arch', 'x64',
            '-d', 'ProductName=BinBackTest Bundle Payload',
            '-d', 'UpgradeCode=8A3173DE-328F-4516-A2BE-1A71E7618515',
            '-d', "PayloadDir=$payloadOut",
            '-o', $payloadMsi, $productWxs) $payloadMsi

        $extensions = (& $wix extension list -g) -join "`n"
        if ($extensions -notmatch 'WixToolset\.Bal\.wixext') {
            $installHints.Add("WiX-Bundle:  wix extension add -g WixToolset.Bal.wixext/$wixSemVer")
            Add-Result 'WiX Burn-Bundle' 'uebersprungen' 'Erweiterung WixToolset.Bal.wixext fehlt'
        }
        elseif (-not $payloadBuilt) {
            Add-Result 'WiX Burn-Bundle' 'uebersprungen' 'Bundle-Payload-MSI fehlt'
        }
        else {
            $bundle = Join-Path $out 'BinBackTest-Bundle-Setup.exe'
            $null = Invoke-NativeBuild 'WiX Burn-Bundle' $wix @('build', '-ext', 'WixToolset.Bal.wixext',
                '-d', "PayloadMsi=$payloadMsi",
                '-o', $bundle, (Join-Path $src 'wix\bundle.wxs')) $bundle
        }
    }
}

# --- NSIS ---------------------------------------------------------------------------------------------------------------
$makensis = Find-Tool 'makensis' @(
    (Join-Path ${env:ProgramFiles(x86)} 'NSIS\makensis.exe'),
    (Join-Path $env:ProgramFiles 'NSIS\makensis.exe'))
if (-not $makensis) {
    $installHints.Add('NSIS:        winget install --id NSIS.NSIS -e')
    Add-Result 'NSIS' 'uebersprungen' 'makensis nicht gefunden'
}
else {
    $nsisExe = Join-Path $out 'BinBackTest-NSIS-Setup.exe'
    $null = Invoke-NativeBuild 'NSIS' $makensis @('/V2', "/DOUTDIR=$out", "/DPAYLOAD=$payloadOut",
        (Join-Path $src 'nsis\BinBackTest-NSIS.nsi')) $nsisExe
    $nsisUserExe = Join-Path $out 'BinBackTest-NSIS-User-Setup.exe'
    $null = Invoke-NativeBuild 'NSIS pro Benutzer' $makensis @('/V2', "/DOUTDIR=$out", "/DPAYLOAD=$payloadOut",
        (Join-Path $src 'nsis\BinBackTest-NSIS-User.nsi')) $nsisUserExe
}

# --- Inno Setup ---------------------------------------------------------------------------------------------------------
$iscc = Find-Tool 'iscc' @(
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'))
if (-not $iscc) {
    $installHints.Add('Inno Setup:  winget install --id JRSoftware.InnoSetup -e')
    Add-Result 'Inno Setup' 'uebersprungen' 'ISCC nicht gefunden'
}
else {
    $innoExe = Join-Path $out 'BinBackTest-Inno-Setup.exe'
    $null = Invoke-NativeBuild 'Inno Setup' $iscc @('/Q', "/DOutDir=$out", "/DPayload=$payloadOut",
        (Join-Path $src 'inno\BinBackTest-Inno.iss')) $innoExe
}

# --- Broken package (no build) -----------------------------------------------------------------------------------------
Add-Result 'Defektes Paket' 'bereit' (Join-Path $src 'broken-package\install-broken-package.ps1')

# --- Summary ------------------------------------------------------------------------------------------------------------
Write-Host ''
$results | Format-Table -AutoSize | Out-String -Width 200 | Write-Host
if ($installHints.Count -gt 0) {
    Write-Host 'Fehlende Werkzeuge - Installationsbefehle (selbst ausfuehren, danach dieses Skript erneut starten):' -ForegroundColor Yellow
    foreach ($hint in $installHints) { Write-Host "  $hint" }
}
Write-Host ''
Write-Host "Ausgabe: $out"
Write-Host 'Weiter: tests\sandbox\prepare-sandbox.ps1 (erzeugt BinBack.local.wsb), dann CHECKLISTE.md.'

if ($results | Where-Object { $_.Status -eq 'FEHLER' }) { exit 1 }
exit 0
