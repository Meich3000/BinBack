; BinBack sandbox test installer (Inno Setup 6). Built by build-test-installers.ps1:
;   ISCC /DOutDir=<out> /DPayload=<out\payload> BinBackTest-Inno.iss
;
; 32-bit per-machine install (deliberately not 64-bit mode): "C:\Program Files (x86)\BinBackTest Vendor\BinBackTest Inno",
; Uninstall entry and vendor key in the WOW6432Node view. Leaves behind:
;   - %ProgramData%\BinBackTest Inno\settings.ini            (uninsneveruninstall)
;   - HKLM\SOFTWARE\WOW6432Node\BinBackTest Vendor\BinBackTest Inno (no uninsdeletekey)
;   - scheduled task "\BinBackTest Inno Task" (action in the removed install folder)
; Refuses to install outside Windows Sandbox (user WDAGUtilityAccount) unless started with /ALLOWHOST=1 (test VM).

#ifndef OutDir
  #error OutDir not defined (use build-test-installers.ps1)
#endif
#ifndef Payload
  #error Payload not defined (use build-test-installers.ps1)
#endif

#define Product "BinBackTest Inno"
#define Vendor "BinBackTest Vendor"

[Setup]
AppId={{91C4263A-ED79-4733-876D-A4C9328A3A33}
AppName={#Product}
AppVersion=1.0.0
AppPublisher={#Vendor}
DefaultDirName={autopf}\{#Vendor}\{#Product}
DefaultGroupName={#Product}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
OutputDir={#OutDir}
OutputBaseFilename=BinBackTest-Inno-Setup
Compression=lzma2
SolidCompression=yes

[Files]
Source: "{#Payload}\BinBackTestTool.exe"; DestDir: "{app}"
Source: "{#Payload}\readme.txt"; DestDir: "{app}"
Source: "{#Payload}\settings.ini"; DestDir: "{commonappdata}\{#Product}"; Flags: uninsneveruninstall

[Icons]
Name: "{group}\{#Product}"; Filename: "{app}\BinBackTestTool.exe"; Parameters: """{#Product}"""

[Registry]
Root: HKLM; Subkey: "Software\{#Vendor}\{#Product}"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"

[Run]
Filename: "{sys}\schtasks.exe"; Parameters: "/Create /F /TN ""BinBackTest Inno Task"" /SC WEEKLY /RU SYSTEM /TR ""\""{app}\BinBackTestTool.exe\"" --task"""; Flags: runhidden

[Code]
function InitializeSetup(): Boolean;
begin
  Result := (CompareText(GetEnv('USERNAME'), 'WDAGUtilityAccount') = 0)
    or (ExpandConstant('{param:ALLOWHOST|0}') = '1');
  if not Result then
    SuppressibleMsgBox('BinBack-Testinstaller: nur in Windows Sandbox ausfuehren (Test-VM: /ALLOWHOST=1).',
      mbCriticalError, MB_OK, IDOK);
end;
