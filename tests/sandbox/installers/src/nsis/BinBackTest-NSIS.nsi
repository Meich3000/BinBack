; BinBack sandbox test installer (NSIS 3). Built by build-test-installers.ps1:
;   makensis /DOUTDIR=<out> /DPAYLOAD=<out\payload> BinBackTest-NSIS.nsi
;
; 64-bit per-machine install to "C:\Program Files\BinBackTest Vendor\BinBackTest NSIS".
; The uninstaller is deliberately sloppy (typical NSIS behaviour) and leaves behind:
;   - %ProgramData%\BinBackTest NSIS\settings.ini
;   - HKLM\SOFTWARE\BinBackTest Vendor\BinBackTest NSIS
;   - Start-menu shortcut "BinBackTest NSIS" (target no longer exists after uninstall)
;   - service BinBackTestNsisSvc (auto start, RUNNING: BinBackTestTool.exe --service; the running service and the running
;     process "BinBackTestTool.exe --wait" started at the end of setup lock BinBackTestTool.exe, so the uninstaller cannot
;     delete it and the install folder stays as well)
; Refuses to install outside Windows Sandbox (user WDAGUtilityAccount) unless started with /ALLOWHOST (test VM).
; NSIS copies its uninstaller to %TEMP% and returns at once: checks the job-object wait (spec section 7.2 step 4).

Unicode true
SetCompressor /SOLID lzma
RequestExecutionLevel admin

!ifndef OUTDIR
  !error "OUTDIR not defined (use build-test-installers.ps1)"
!endif
!ifndef PAYLOAD
  !error "PAYLOAD not defined (use build-test-installers.ps1)"
!endif

!define PRODUCT "BinBackTest NSIS"
!define VENDOR "BinBackTest Vendor"
!define SERVICE "BinBackTestNsisSvc"
!define UNINSTKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\BinBackTestNSIS"

Name "${PRODUCT}"
OutFile "${OUTDIR}\BinBackTest-NSIS-Setup.exe"
InstallDir "$PROGRAMFILES64\${VENDOR}\${PRODUCT}"
ShowInstDetails show
ShowUninstDetails show

!include FileFunc.nsh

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
  SetShellVarContext all
  SetRegView 64

  SetOutPath "$INSTDIR"
  File "${PAYLOAD}\BinBackTestTool.exe"
  File "${PAYLOAD}\readme.txt"
  WriteUninstaller "$INSTDIR\uninstall.exe"

  ; $APPDATA with SetShellVarContext all = %ProgramData%
  SetOutPath "$APPDATA\${PRODUCT}"
  File "${PAYLOAD}\settings.ini"
  SetOutPath "$INSTDIR"

  CreateDirectory "$SMPROGRAMS\${PRODUCT}"
  CreateShortcut "$SMPROGRAMS\${PRODUCT}\${PRODUCT}.lnk" "$INSTDIR\BinBackTestTool.exe" '"${PRODUCT}"'

  WriteRegStr HKLM "Software\${VENDOR}\${PRODUCT}" "InstallPath" "$INSTDIR"

  nsExec::ExecToLog '"$SYSDIR\sc.exe" create ${SERVICE} binPath= "\"$INSTDIR\BinBackTestTool.exe\" --service" start= auto DisplayName= "${PRODUCT} Service"'
  Pop $0
  nsExec::ExecToLog '"$SYSDIR\sc.exe" start ${SERVICE}'
  Pop $0
  ; running process from the install folder (forced removal must stop it)
  Exec '"$INSTDIR\BinBackTestTool.exe" --wait'

  WriteRegStr HKLM "${UNINSTKEY}" "DisplayName" "${PRODUCT}"
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayVersion" "1.0.0"
  WriteRegStr HKLM "${UNINSTKEY}" "Publisher" "${VENDOR}"
  WriteRegStr HKLM "${UNINSTKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayIcon" "$INSTDIR\BinBackTestTool.exe"
  WriteRegStr HKLM "${UNINSTKEY}" "UninstallString" '"$INSTDIR\uninstall.exe"'
  WriteRegStr HKLM "${UNINSTKEY}" "QuietUninstallString" '"$INSTDIR\uninstall.exe" /S'
  WriteRegDWORD HKLM "${UNINSTKEY}" "EstimatedSize" 64
  WriteRegDWORD HKLM "${UNINSTKEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINSTKEY}" "NoRepair" 1
SectionEnd

Section "Uninstall"
  SetShellVarContext all
  SetRegView 64

  Delete "$INSTDIR\BinBackTestTool.exe"
  Delete "$INSTDIR\readme.txt"
  Delete "$INSTDIR\uninstall.exe"
  RMDir "$INSTDIR"
  ; deliberately NOT removed: shortcut, %ProgramData% folder, vendor registry key, service
  DeleteRegKey HKLM "${UNINSTKEY}"
SectionEnd
