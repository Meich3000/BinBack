; BinBack sandbox test installer (NSIS 3), PER USER. Built by build-test-installers.ps1:
;   makensis /DOUTDIR=<out> /DPAYLOAD=<out\payload> BinBackTest-NSIS-User.nsi
;
; Per-user install without elevation (RequestExecutionLevel user) to %LOCALAPPDATA%\Programs\BinBackTest NSIS User,
; Uninstall entry under HKCU. Purpose: ledger R48 - BinBack starts per-user EXE uninstallers DE-ELEVATED through
; the shell token. The uninstaller (NSIS copies itself to %TEMP% as Au_.exe and exits at once) additionally starts a
; child process "BinBackTestTool-wait.exe --wait 20" from %TEMP%, so the job-object wait has to cover two generations of
; child processes. Check in Task Manager (Details, column "Elevated") that both run NOT elevated.
; Refuses to install outside Windows Sandbox (user WDAGUtilityAccount) unless started with /ALLOWHOST (test VM).

Unicode true
SetCompressor /SOLID lzma
RequestExecutionLevel user

!ifndef OUTDIR
  !error "OUTDIR not defined (use build-test-installers.ps1)"
!endif
!ifndef PAYLOAD
  !error "PAYLOAD not defined (use build-test-installers.ps1)"
!endif

!define PRODUCT "BinBackTest NSIS User"
!define VENDOR "BinBackTest Vendor"
!define UNINSTKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\BinBackTestNSISUser"

!include FileFunc.nsh

Name "${PRODUCT}"
OutFile "${OUTDIR}\BinBackTest-NSIS-User-Setup.exe"
InstallDir "$LOCALAPPDATA\Programs\${PRODUCT}"
ShowInstDetails show
ShowUninstDetails show

Function .onInit
  ReadEnvStr $0 USERNAME
  StrCmp $0 "WDAGUtilityAccount" sandbox
  ${GetParameters} $1
  ClearErrors
  ${GetOptions} $1 "/ALLOWHOST" $2
  IfErrors 0 sandbox
  MessageBox MB_ICONSTOP "BinBack-Testinstaller: nur in Windows Sandbox ausfuehren (Test-VM: /ALLOWHOST)." /SD IDOK
  Abort
sandbox:
FunctionEnd

Page directory
Page instfiles
UninstPage uninstConfirm
UninstPage instfiles

Section "Install"
  SetShellVarContext current

  SetOutPath "$INSTDIR"
  File "${PAYLOAD}\BinBackTestTool.exe"
  File "${PAYLOAD}\readme.txt"
  WriteUninstaller "$INSTDIR\uninstall.exe"

  CreateDirectory "$SMPROGRAMS\${PRODUCT}"
  CreateShortcut "$SMPROGRAMS\${PRODUCT}\${PRODUCT}.lnk" "$INSTDIR\BinBackTestTool.exe" '"${PRODUCT}"'

  WriteRegStr HKCU "${UNINSTKEY}" "DisplayName" "${PRODUCT}"
  WriteRegStr HKCU "${UNINSTKEY}" "DisplayVersion" "1.0.0"
  WriteRegStr HKCU "${UNINSTKEY}" "Publisher" "${VENDOR}"
  WriteRegStr HKCU "${UNINSTKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINSTKEY}" "DisplayIcon" "$INSTDIR\BinBackTestTool.exe"
  WriteRegStr HKCU "${UNINSTKEY}" "UninstallString" '"$INSTDIR\uninstall.exe"'
  WriteRegDWORD HKCU "${UNINSTKEY}" "EstimatedSize" 64
  WriteRegDWORD HKCU "${UNINSTKEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTKEY}" "NoRepair" 1
SectionEnd

Section "Uninstall"
  SetShellVarContext current

  ; child process of the (already copied) uninstaller: runs 20 s from %TEMP%
  CopyFiles /SILENT "$INSTDIR\BinBackTestTool.exe" "$TEMP\BinBackTestTool-wait.exe"
  Exec '"$TEMP\BinBackTestTool-wait.exe" --wait 20'

  Delete "$INSTDIR\BinBackTestTool.exe"
  Delete "$INSTDIR\readme.txt"
  Delete "$INSTDIR\uninstall.exe"
  RMDir "$INSTDIR"
  Delete "$SMPROGRAMS\${PRODUCT}\${PRODUCT}.lnk"
  RMDir "$SMPROGRAMS\${PRODUCT}"
  DeleteRegKey HKCU "${UNINSTKEY}"
SectionEnd
