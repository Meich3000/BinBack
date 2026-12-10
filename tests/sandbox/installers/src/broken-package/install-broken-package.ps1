#Requires -RunAsAdministrator
<#
.SYNOPSIS
    BinBack sandbox test: "installs" a deliberately broken program (no external tool needed).

.DESCRIPTION
    ONLY RUN INSIDE WINDOWS SANDBOX (elevated PowerShell). Refuses to run unless the user is WDAGUtilityAccount
    (the sandbox account); -AllowNonSandbox overrides that for a disposable test VM. Writes an Uninstall entry "BinBackTest Broken" whose
    UninstallString points to an uninstaller that does not exist, plus typical program traces:

      C:\Program Files\BinBackTest Vendor\BinBackTest Broken\       readme.txt, app.dat, data\cache.bin
      HKLM\...\Uninstall\BinBackTestBroken                        UninstallString -> missing EXE (entry shown as "defekt")
      HKLM\SOFTWARE\BinBackTest Vendor\BinBackTest Broken            incl. REG_NONE, REG_RESOURCE_LIST (unknown type),
                                                               REG_EXPAND_SZ, REG_MULTI_SZ, REG_QWORD, REG_BINARY
      HKCU\Software\BinBackTest Vendor\BinBackTest Broken
      HKLM\...\CurrentVersion\Run  value "BinBackTest Broken"
      %ProgramData%\BinBackTest Broken\state.txt
      Start menu (all users): "BinBackTest Broken.lnk" -> missing EXE in the install folder
      service BinBackTestBrokenSvc (manual start, image in the install folder, does not exist)
      hidden scheduled task "\BinBackTest Broken Hidden Task" (action in the install folder)
      COM: HKLM\SOFTWARE\Classes\CLSID\{4575B7C0-...} and HKCU\Software\Classes\CLSID\{ADCBD638-...} (InprocServer32)
      kernel driver service BinBackTestBrokenDrv (demand start, .sys missing)  -> must only be SHOWN
      machine PATH entry for the install folder                              -> must only be SHOWN

    Expected in BinBack: entry marked "defekt", action "Erzwungen entfernen" finds all of the above.
#>
[CmdletBinding()]
param(
    # Test VM only: allow running outside Windows Sandbox. Never use this on a work machine.
    [switch]$AllowNonSandbox
)

$ErrorActionPreference = 'Stop'

if ($env:USERNAME -ne 'WDAGUtilityAccount' -and -not $AllowNonSandbox) {
    throw 'Nur in Windows Sandbox ausfuehren (Benutzer WDAGUtilityAccount). Dieses Skript veraendert Registry, Dienste und Aufgaben des Rechners. Test-VM: -AllowNonSandbox.'
}

$product = 'BinBackTest Broken'
$vendor = 'BinBackTest Vendor'
$folder = Join-Path $env:ProgramFiles "$vendor\$product"
$missingExe = Join-Path $folder 'BinBackTestBroken.exe'
$missingUninstaller = Join-Path $folder 'uninst\BinBackTestBroken-Uninstall.exe'

Add-Type -Namespace BinBackTest -Name NativeReg -MemberDefinition @'
[DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
public static extern int RegSetValueExW(IntPtr hKey, string lpValueName, int reserved, int dwType, byte[] lpData, int cbData);
'@

function Set-RawRegistryValue([Microsoft.Win32.RegistryKey]$Key, [string]$Name, [int]$Type, [byte[]]$Data) {
    $status = [BinBackTest.NativeReg]::RegSetValueExW($Key.Handle.DangerousGetHandle(), $Name, 0, $Type, $Data, $Data.Length)
    if ($status -ne 0) { throw "RegSetValueExW($Name, type $Type) failed: $status" }
}

$hklm = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)

# 1. Install folder (files only, no executable)
New-Item -ItemType Directory -Force -Path (Join-Path $folder 'data') | Out-Null
Set-Content -Path (Join-Path $folder 'readme.txt') -Value 'BinBack sandbox test: broken package.' -Encoding ASCII
[System.IO.File]::WriteAllBytes((Join-Path $folder 'app.dat'), [byte[]](0..255))
[System.IO.File]::WriteAllBytes((Join-Path $folder 'data\cache.bin'), [byte[]](1..64))

# 2. Uninstall entry pointing to a missing uninstaller
$uninstall = $hklm.CreateSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\BinBackTestBroken')
try {
    $uninstall.SetValue('DisplayName', $product)
    $uninstall.SetValue('DisplayVersion', '1.0.0')
    $uninstall.SetValue('Publisher', $vendor)
    $uninstall.SetValue('InstallLocation', $folder)
    $uninstall.SetValue('DisplayIcon', "$missingExe,0")
    $uninstall.SetValue('UninstallString', "`"$missingUninstaller`" /remove")
    $uninstall.SetValue('EstimatedSize', 1, [Microsoft.Win32.RegistryValueKind]::DWord)
    $uninstall.SetValue('InstallDate', (Get-Date -Format 'yyyyMMdd'))
} finally { $uninstall.Dispose() }

# 3. Vendor key with all value types (backup/undo coverage; REG_RESOURCE_LIST = unknown to .NET)
$vendorKey = $hklm.CreateSubKey("SOFTWARE\$vendor\$product")
try {
    $vendorKey.SetValue('InstallPath', $folder)
    $vendorKey.SetValue('DataPath', '%ProgramData%\BinBackTest Broken', [Microsoft.Win32.RegistryValueKind]::ExpandString)
    $vendorKey.SetValue('Modules', [string[]]@('core', 'extras'), [Microsoft.Win32.RegistryValueKind]::MultiString)
    $vendorKey.SetValue('InstallTicks', [long]637000000000000000, [Microsoft.Win32.RegistryValueKind]::QWord)
    $vendorKey.SetValue('Blob', [byte[]](0xDE, 0xAD, 0xBE, 0xEF), [Microsoft.Win32.RegistryValueKind]::Binary)
    $vendorKey.SetValue('NoneValue', [byte[]](1, 2, 3), [Microsoft.Win32.RegistryValueKind]::None)
    Set-RawRegistryValue -Key $vendorKey -Name 'ResourceList' -Type 8 -Data ([byte[]](0, 0, 0, 0))
    $sub = $vendorKey.CreateSubKey('Settings')
    $sub.SetValue('Level', 3, [Microsoft.Win32.RegistryValueKind]::DWord)
    $sub.Dispose()
} finally { $vendorKey.Dispose() }

# 4. Per-user key of the session user
$userKey = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey("Software\$vendor\$product")
try { $userKey.SetValue('LastRun', (Get-Date -Format s)) } finally { $userKey.Dispose() }

# 5. Run value
$run = $hklm.CreateSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\Run')
try { $run.SetValue($product, "`"$missingExe`" --tray") } finally { $run.Dispose() }

# 6. ProgramData
$dataFolder = Join-Path $env:ProgramData $product
New-Item -ItemType Directory -Force -Path $dataFolder | Out-Null
Set-Content -Path (Join-Path $dataFolder 'state.txt') -Value 'state' -Encoding ASCII

# 7. Start-menu shortcut (all users) to the missing EXE
$startMenu = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs'
$shell = New-Object -ComObject WScript.Shell
$link = $shell.CreateShortcut((Join-Path $startMenu "$product.lnk"))
$link.TargetPath = $missingExe
$link.WorkingDirectory = $folder
$link.Save()

# 8. Service (never started)
if (-not (Get-Service -Name 'BinBackTestBrokenSvc' -ErrorAction SilentlyContinue)) {
    New-Service -Name 'BinBackTestBrokenSvc' -DisplayName "$product Service" -BinaryPathName "`"$missingExe`" --service" -StartupType Manual | Out-Null
}

# 9. Hidden scheduled task (TASK_ENUM_HIDDEN check)
$action = New-ScheduledTaskAction -Execute $missingExe -Argument '--task'
$trigger = New-ScheduledTaskTrigger -Weekly -DaysOfWeek Monday -At 3am
$settings = New-ScheduledTaskSettingsSet -Hidden
Register-ScheduledTask -TaskName "$product Hidden Task" -TaskPath '\' -Action $action -Trigger $trigger -Settings $settings -User 'SYSTEM' -Force | Out-Null

# 10. COM registrations (machine and session user's Classes) pointing into the install folder
$comMachine = $hklm.CreateSubKey('SOFTWARE\Classes\CLSID\{4575B7C0-DFD6-4E18-A331-0B25D2BED2CF}\InprocServer32')
try { $comMachine.SetValue('', (Join-Path $folder 'BinBackTestBroken.dll')) } finally { $comMachine.Dispose() }
$comUser = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Software\Classes\CLSID\{ADCBD638-2CBF-4112-A6EE-B42A2240CB9A}\InprocServer32')
try { $comUser.SetValue('', (Join-Path $folder 'BinBackTestBrokenUser.dll')) } finally { $comUser.Dispose() }

# 11. Kernel driver service entry (never started; BinBack must only show it, never delete it)
if (-not (Get-Service -Name 'BinBackTestBrokenDrv' -ErrorAction SilentlyContinue)) {
    & "$env:SystemRoot\System32\sc.exe" create BinBackTestBrokenDrv type= kernel start= demand binPath= "$folder\BinBackTestBroken.sys" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe create BinBackTestBrokenDrv failed: $LASTEXITCODE" }
}

# 12. Machine PATH entry (BinBack must only show it as a hint, never change PATH)
$environment = $hklm.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager\Environment', $true)
try {
    $path = [string]$environment.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
    if (($path -split ';') -notcontains $folder) {
        $environment.SetValue('Path', ($path.TrimEnd(';') + ';' + $folder), [Microsoft.Win32.RegistryValueKind]::ExpandString)
    }
} finally { $environment.Dispose() }

$hklm.Dispose()
Write-Host "Broken package '$product' written. Uninstaller '$missingUninstaller' does not exist (by design)."
