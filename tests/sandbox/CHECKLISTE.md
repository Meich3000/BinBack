# BinBack 1.0.0 – Sandbox-Prüfung und Handtest-Checkliste

Stand: 2026-12-10 · Gilt für: `publish\BinBack.exe` aus dem Commit, der getaggt werden soll.
Zweck: Alles, was die Unit-Tests nicht abdecken (echtes Löschen, elevierte Pfade, Oberfläche), einmal von Hand prüfen,
bevor `v1.0.0` getaggt und veröffentlicht wird. Abweichungen → Issue oder Fix-Commit, danach betroffene Punkte erneut.

<a id="inhalt"></a>
## Inhalt

1. [Legende](#legende)
2. [Vorbereitung auf dem Host](#vorbereitung)
3. [Start in der Sandbox und Grundprüfungen](#start)
4. [Testinstaller-Zyklen](#zyklen)
   1. [WiX-MSI „BinBackTest MSI“](#zyklus-msi)
   2. [NSIS „BinBackTest NSIS“](#zyklus-nsis)
   3. [Inno Setup „BinBackTest Inno“ (32 Bit)](#zyklus-inno)
   4. [WiX-Burn-Bundle „BinBackTest Bundle“ mit verketteter MSI](#zyklus-bundle)
   5. [Defektes Paket „BinBackTest Broken“](#zyklus-defekt)
5. [Deinstallations-Ablauf: Sonderfälle](#ablauf)
6. [Sicherung, Rückgängig, Datenordner](#sicherung)
7. [Wiederherstellungspunkt](#wiederherstellungspunkt)
8. [Elevierte Pfade: Admin-Konsole (Host) und Sandbox](#elevierte-tests)
9. [Dateisystem- und Registry-Sonderfälle](#sonderfaelle)
10. [Benutzerkonten und Profile](#konten)
11. [Single-File-EXE, Sprache, Symbole](#single-file)
12. [Oberfläche: Seiten und Dialoge (Sichtprüfung)](#oberflaeche)
13. [Vor dem Release](#release)

<a id="legende"></a>
## 1. Legende

| Marke | Wo | Bedeutung |
|---|---|---|
| **[H]** | Host, normale Konsole | Nur bauen/vorbereiten im Repo-Ordner – installiert und verändert nichts am System. |
| **[S]** | Windows Sandbox | Normaler Fall; Sandbox wird danach verworfen. |
| **[A]** | Host, Admin-Konsole | `dotnet test` aus einer **als Administrator** gestarteten Konsole im Repo-Ordner. Die Tests räumen ihre temporären Ordner/Schlüssel selbst auf; Rückstände nach einem Abbruch prüfen (siehe 8). |
| **[R]** | echter Rechner oder VM | Sandbox kann es nicht (z. B. kein Systemschutz, keine Domäne/Entra ID, kein OneDrive). Möglichst eine Test-VM nehmen, **nie** Löschtests am Arbeits-PC. |

Jeder Punkt: `- [ ]` abhaken, wenn die **Erwartung** erfüllt ist; sonst Abweichung notieren (Issue-Nummer dahinter).
Einstufungen: **Sicher** / **Wahrscheinlich** (vorausgewählt), **Unsicher** (nicht vorausgewählt), **Nur zur Info** (nie löschbar), **Geschützt/gesperrt** (nie löschbar) – Spec §7.3.

[↑ Inhalt](#inhalt)

<a id="vorbereitung"></a>
## 2. Vorbereitung auf dem Host

> **Testinstaller und Skripte aus `tests\sandbox\installers` nie auf dem Host ausführen oder installieren.**
> Die gebauten Installer in `installers\out\` lassen sich auch auf dem Host doppelklicken; sie verweigern dort
> zwar die Installation (Benutzer ≠ `WDAGUtilityAccount`), verlassen Sie sich aber nicht darauf. Die
> Überschreibung (`ALLOWHOST=1` bzw. `/ALLOWHOST`, `-AllowNonSandbox`) nur in einer Wegwerf-Test-VM benutzen.

- [ ] **[H] Release-Build sauber** – `dotnet build -c Release` und `dotnet test` im Repo-Ordner.
  Erwartung: 0 Warnungen, 0 Fehler, alle Tests grün.
- [ ] **[H] Publish** – Befehl aus `README.md`:
  `dotnet publish src/BinBack.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish`
  Erwartung: `publish\BinBack.exe` (~70 MB komprimiert), daneben nur `.pdb`-Dateien.
- [ ] **[H] Testinstaller einmal bauen (Vorab-Schritt, nur Build)** –
  `powershell -ExecutionPolicy Bypass -File tests\sandbox\build-test-installers.ps1`.
  Das Skript installiert nichts und startet keinen der Installer; fehlende Werkzeuge werden mit Befehl gemeldet
  (selbst ausführen): `dotnet tool install --global wix --version 5.0.2`,
  `wix extension add -g WixToolset.Bal.wixext/5.0.2`, `winget install --id NSIS.NSIS -e`,
  `winget install --id JRSoftware.InnoSetup -e`. Danach Skript erneut.
  Erwartung: Zusammenfassung zeigt „gebaut“ für Payload, WiX MSI, WiX Bundle-Payload-MSI, WiX Burn-Bundle, NSIS,
  NSIS pro Benutzer, Inno Setup; „bereit“ für das defekte Paket. Ausgabe in `tests\sandbox\installers\out\`.
  Hinweis: Die WiX-/NSIS-/Inno-Quellen wurden bei der Erstellung **nicht** gebaut (Werkzeuge fehlten) – Build-Fehler
  hier sind Fix-Befunde. Das Bundle setzt `LicenseUrl` (GPL-Link, nur Platzhalter; WixStdBA-Theme
  `hyperlinkLicense` erwartet einen Wert).
- [ ] **[H] Sandbox-Konfiguration** – `powershell -ExecutionPolicy Bypass -File tests\sandbox\prepare-sandbox.ps1 -Start`.
  Erwartung: `tests\sandbox\BinBack.local.wsb` entsteht (gitignored), Sandbox startet ohne Netzwerk,
  Explorer zeigt `C:\TestInstallers`; `C:\BinBack\BinBack.exe` vorhanden; beide Ordner schreibgeschützt.
- [ ] **[A] Aufräumen Host (einmalig, aus Task 9)** – leerer Ordner `C:\BinBack.Tests` vorhanden? Dann
  `rmdir C:\BinBack.Tests` (Admin-Konsole). Erwartung: Ordner weg.

[↑ Inhalt](#inhalt)

<a id="start"></a>
## 3. Start in der Sandbox und Grundprüfungen

- [ ] **[S] Start: läuft erhöht** – `C:\BinBack\BinBack.exe` doppelklicken (in der Sandbox ist UAC aus,
  daher keine Abfrage). Erwartung: Prozess läuft erhöht (Task-Manager → Details → „Erhöht“: Ja; Manifest
  `requireAdministrator`); Fenster mit Mica, Navigation Programme / Store-Apps / Verlauf / Einstellungen.
- [ ] **[S] Datenordner angelegt (R38/R41)** – in einer Admin-PowerShell:
  `(Get-Acl C:\ProgramData\BinBack).Owner`, `icacls C:\ProgramData\BinBack`, dasselbe für `Backups` und `Logs`.
  Erwartung: Besitzer `BUILTIN\Administratoren`; nur Administratoren + SYSTEM (Vollzugriff), Vererbung aus;
  kein Eintrag für Benutzer/Authentifizierte Benutzer.
- [ ] **[S] Protokoll** – `C:\ProgramData\BinBack\Logs\BinBack_<yyyy-MM-dd>.log`.
  Erwartung: lesbare Zeilen `yyyy-MM-dd HH:mm:ss | Aktion | Detail`; nach jedem Test unten neue Zeilen.
- [ ] **[S] Programmliste** – Erwartung: Programme der Sandbox erscheinen; Suche filtert nach Name und Hersteller;
  Spaltensortierung per Kopf; „Systemeinträge anzeigen“ blendet SystemComponent-/Patch-Einträge ein.
- [ ] **[S] Keine Netzwerkzugriffe** – Sandbox ohne Netzwerk; die App läuft vollständig. Erwartung: keine Fehler,
  keine Wartezeiten durch Netzwerk.

[↑ Inhalt](#inhalt)

<a id="zyklen"></a>
## 4. Testinstaller-Zyklen

Ablauf je Testinstaller (Brief Task 17, Step 2):
**installieren → Startmenü-Verknüpfung einmal starten → in BinBack deinstallieren → Restsuche → löschen →
Verlauf: Rückgängig → erneut löschen.**
„Erneut löschen“: Programm erneut installieren, erneut deinstallieren, Restsuche, löschen (beim defekten Paket:
nach Rückgängig ist der Uninstall-Eintrag wieder da → erneut „Erzwungen entfernen“).

Die Verknüpfung startet `BinBackTestTool.exe "<Produkt>"`, das Laufzeit-Reste anlegt:
`%ProgramData%\<Produkt>\state.txt`, `%APPDATA%\<Produkt>\settings.txt`, `%LOCALAPPDATA%\<Produkt>\cache.txt`,
`HKCU\Software\BinBackTest Vendor\<Produkt>` (Wert `LastRun`).

<a id="zyklus-msi"></a>
### 4.1 WiX-MSI „BinBackTest MSI“ – `C:\TestInstallers\out\BinBackTest-MSI.msi`

- [ ] **[S] Installieren + Verknüpfung starten.** Erwartung: Eintrag „BinBackTest MSI“, Typ MSI, 64-Bit, Zustand ok,
  Hersteller „BinBackTest Vendor“; Detailbereich zeigt alle Registry-Werte, Installationsordner
  `C:\Program Files\BinBackTest Vendor\BinBackTest MSI` (Öffnen startet Explorer dort).
- [ ] **[S] Deinstallieren (sichtbar).** Erwartung: Bestätigungsdialog mit Name/Hersteller/Version;
  `msiexec /x {ProductCode}` sichtbar; danach Eintrag weg → Frage „Nach Resten suchen?“.
- [ ] **[S] Deinstallieren still (zweiter Durchlauf mit Option „Still deinstallieren“).** Erwartung: kein MSI-Fenster;
  MSI-Protokoll (`/l*v`) entsteht im Logs-Ordner (Admin-eigen).
- [ ] **[S] Restsuche.** Erwartung (mindestens):
  `HKLM\SOFTWARE\BinBackTest Vendor\BinBackTest MSI` (Sicher, exakt Hersteller\Name),
  `HKU\<SID>\Software\BinBackTest Vendor\BinBackTest MSI` (Sicher),
  `C:\ProgramData\BinBackTest MSI` (Wahrscheinlich), `%APPDATA%\BinBackTest MSI`, `%LOCALAPPDATA%\BinBackTest MSI` (Wahrscheinlich);
  Herstellerschlüssel `…\BinBackTest Vendor` nur Unsicher und nur löschbar, wenn danach leer.
  Keine Funde unter `C:\Windows`, keine fremden Programme.
- [ ] **[S] Löschen.** Erwartung: Sicherungsordner `C:\ProgramData\BinBack\Backups\<yyyyMMdd-HHmmss>_BinBackTest MSI\`
  mit `manifest.json`, `.reg`-Exporten und ZIP; alle ausgewählten Funde weg; Ergebnisliste ohne Fehler.
- [ ] **[S] Rückgängig.** Erwartung: Ordner, Dateien (Inhalt gleich) und Registry-Schlüssel wieder da;
  Ergebnisbericht ohne Fehler. Zweites „Rückgängig“ auf denselben Vorgang: vorhandene Dateien werden **nicht**
  überschrieben, sondern gemeldet.
- [ ] **[S] Erneut löschen** (neu installieren, deinstallieren, Restsuche). Erwartung: dieselben Funde, löschbar;
  Verlauf zeigt zwei Vorgänge.

<a id="zyklus-nsis"></a>
### 4.2 NSIS „BinBackTest NSIS“ – `C:\TestInstallers\out\BinBackTest-NSIS-Setup.exe`

Das Paket installiert einen **laufenden** Dienst `BinBackTestNsisSvc` (Autostart, `BinBackTestTool.exe --service`) und
startet am Ende einen **laufenden** Prozess `BinBackTestTool.exe --wait` aus dem Installationsordner. Beide sperren
`BinBackTestTool.exe`; der (absichtlich schlampige) NSIS-Deinstaller kann sie deshalb weder stoppen noch löschen.

- [ ] **[S] Installieren + Verknüpfung starten.** Erwartung: Eintrag Typ EXE, 64-Bit, Zustand ok, Größe aus
  `EstimatedSize`; InstallLocation `C:\Program Files\BinBackTest Vendor\BinBackTest NSIS`;
  `sc query BinBackTestNsisSvc` → RUNNING; Task-Manager zeigt `BinBackTestTool.exe` zweimal (Dienst + `--wait`).
- [ ] **[S] Deinstallieren mit laufendem Prozess/Dienst (Job-Objekt-Wartezeit, Spec §7.2 Schritt 4).** NSIS kopiert
  sich nach `%TEMP%` und beendet den Startprozess sofort. Erwartung: BinBack wartet, bis der NSIS-Deinstaller
  (Bestätigen/Fertig) wirklich fertig ist; Fortschrittsdialog mit „Nicht mehr warten“; danach Eintrag weg →
  „Nach Resten suchen?“. Der Installationsordner mit `BinBackTestTool.exe` bleibt (gesperrt), Dienst und Prozess laufen
  weiter.
- [ ] **[S] Still deinstallieren.** Erwartung: `QuietUninstallString` (`/S`) wird benutzt, kein NSIS-Fenster.
- [ ] **[S] Restsuche.** Erwartung (mindestens):
  Installationsordner mit `BinBackTestTool.exe` (Sicher), Dienst `BinBackTestNsisSvc` (Sicher – ImagePath im
  Installationsordner), Verknüpfung
  `C:\ProgramData\Microsoft\Windows\Start Menu\Programs\BinBackTest NSIS\BinBackTest NSIS.lnk` (Sicher – Ziel im
  Installationsordner), `HKLM\SOFTWARE\BinBackTest Vendor\BinBackTest NSIS` (Sicher), `C:\ProgramData\BinBackTest NSIS`
  (Wahrscheinlich), AppData-Ordner und HKU-Schlüssel wie 4.1.
- [ ] **[S] Löschen bei laufendem Prozess.** Erwartung: Dienst per SCM gestoppt und gelöscht
  (`sc query BinBackTestNsisSvc` → 1060), Konfiguration im Manifest. Die Restlöschung beendet **keine** Prozesse
  (das tut nur „Erzwungen entfernen“): die vom `--wait`-Prozess gesperrte `BinBackTestTool.exe` wird gesichert (lesbar)
  und zum Löschen beim Neustart vorgemerkt (`PendingFileRenameOperations`), Hinweis „Neustart erforderlich“ –
  Verhalten notieren. Verknüpfung und übrige Funde weg. Danach `Stop-Process -Name BinBackTestTool`.
- [ ] **[S] Rückgängig.** Erwartung: Dienst neu angelegt (Name, ImagePath, Starttyp „Automatisch“ wie vorher, nicht
  gestartet), Dateien, Verknüpfung und Schlüssel wieder da.
- [ ] **[S] Erneut löschen.** Erwartung wie 4.1.
- [ ] **[S] Erzwungen entfernen mit laufendem Dienst und Prozess (Spec §7.4 Schritt 1, Ledger T10/T12).** Sandbox
  neu oder alles entfernt; NSIS neu installieren (Dienst und `--wait`-Prozess laufen), dann den Deinstaller
  umbenennen (`Rename-Item "C:\Program Files\BinBackTest Vendor\BinBackTest NSIS\uninstall.exe" uninstall.bak`, Pfad wie
  im UninstallString), Liste aktualisieren → Zustand „defekt“ (R63: „Erzwungen entfernen“ in der Liste nur für
  defekte Einträge), dann **ohne** vorherige Deinstallation „Erzwungen entfernen“. Erwartung: Bestätigungsdialog **vor** jedem Stoppen nennt allgemein, dass
  Prozesse aus dem Installationsordner beendet und zugehörige Dienste gestoppt werden (Namen werden vorab nicht
  aufgezählt); nach Bestätigung Bericht „Gestoppte Dienste: BinBackTestNsisSvc“ und „Beendete Prozesse:
  BinBackTestTool.exe“; Restsuche zeigt Uninstall-Eintrag, Ordner, Dienst als Sicher; nach dem Löschen sind Dienst
  (`sc query` → 1060), Prozess und Ordner weg, kein Neustart nötig. BinBack selbst und Windows-Prozesse werden
  nie beendet.

<a id="zyklus-inno"></a>
### 4.3 Inno Setup „BinBackTest Inno“ (32 Bit) – `C:\TestInstallers\out\BinBackTest-Inno-Setup.exe`

- [ ] **[S] Installieren + Verknüpfung starten.** Erwartung: Eintrag Typ EXE, Architektur **32-Bit**
  (WOW6432Node), Ordner `C:\Program Files (x86)\BinBackTest Vendor\BinBackTest Inno`.
- [ ] **[S] Deinstallieren.** Inno startet eine Kopie (`_iu*.tmp`) und beendet sich. Erwartung: BinBack wartet bis
  zum Ende; Eintrag weg.
- [ ] **[S] Restsuche.** Erwartung (mindestens):
  `HKLM\SOFTWARE\WOW6432Node\BinBackTest Vendor\BinBackTest Inno` (Sicher), geplante Aufgabe `\BinBackTest Inno Task`
  (Sicher – Aktion im Installationsordner), `C:\ProgramData\BinBackTest Inno` (Wahrscheinlich), AppData/HKU wie 4.1.
- [ ] **[S] Löschen.** Erwartung: Aufgabe gelöscht (`schtasks /Query /TN "BinBackTest Inno Task"` → nicht gefunden),
  XML-Export in der Sicherung.
- [ ] **[S] Rückgängig.** Erwartung: Aufgabe per XML-Import wieder angelegt (Konto SYSTEM, Trigger wöchentlich).
- [ ] **[S] Erneut löschen.** Erwartung wie 4.1.

<a id="zyklus-bundle"></a>
### 4.4 WiX-Burn-Bundle „BinBackTest Bundle“ – `C:\TestInstallers\out\BinBackTest-Bundle-Setup.exe`

- [ ] **[S] Installieren.** Erwartung: Eintrag „BinBackTest Bundle“ sichtbar; die verkettete MSI
  „BinBackTest Bundle Payload“ ist versteckt (erscheint nur mit „Systemeinträge anzeigen“).
- [ ] **[S] Verkettete MSI erkannt (R24, Annahme aus Task 6).** Erwartung: Detailbereich des Bundles zeigt
  „Verkettete Pakete: BinBackTest Bundle Payload“; Detail der MSI zeigt „Gehört zu: BinBackTest Bundle“.
- [ ] **[S] Normale Deinstallation des Bundles.** Erwartung: Bundle- und MSI-Eintrag weg; Restsuche findet
  die Reste von „BinBackTest Bundle“; Funde der Payload (`BinBackTest Bundle Payload`) höchstens Unsicher
  (nur Namensähnlichkeit) oder gar nicht – Verhalten notieren.
- [ ] **[S] Löschen → Rückgängig → neu installieren.**
- [ ] **[S] Erzwungen entfernen des Bundles.** Vorher die Bundle-EXE im Paket-Cache umbenennen (Pfad aus dem
  UninstallString des Bundles, `C:\ProgramData\Package Cache\<Bundle-ID>\…`), Liste aktualisieren → „defekt“ (R63).
  Erwartung: Bestätigungsdialog **vor** jedem Stoppen/Beenden;
  Dialog „Verkettete Pakete“ bietet „BinBackTest Bundle Payload“ an (nicht vorausgewählte Ketten-MSIs anderer Bundles
  erscheinen nicht); nach Auswahl wird die MSI über `MsiConfigureProductEx` (ABSENT) entfernt; Restsuche zeigt
  Uninstall-Eintrag und MSI-Registrierung als Sicher; Ketten-MSI-Dateien nicht vorausgewählt, solange die MSI
  in „andere Programme“ zählt (R58).
- [ ] **[S] Nach dem Löschen:** Bundle- und Payload-Eintrag weg, `C:\ProgramData\Package Cache` nicht als Ganzes
  gelöscht (nur geschützt angezeigt oder gar nicht).

<a id="zyklus-defekt"></a>
### 4.5 Defektes Paket „BinBackTest Broken“ – `C:\TestInstallers\src\broken-package\install-broken-package.ps1`

Installieren: Admin-PowerShell in der Sandbox,
`powershell -ExecutionPolicy Bypass -File C:\TestInstallers\src\broken-package\install-broken-package.ps1`.
Das Skript bricht außerhalb der Sandbox ab (Benutzer ≠ `WDAGUtilityAccount`); `-AllowNonSandbox` nur in einer Test-VM.

- [ ] **[S] Liste.** Erwartung: „BinBackTest Broken“ mit Symbol/Zustand **defekt** (Deinstaller-Datei fehlt);
  „Deinstallieren“ gesperrt, „Erzwungen entfernen“ möglich.
- [ ] **[S] Erzwungen entfernen.** Erwartung: Bestätigung, dann Funde mindestens:
  Uninstall-Schlüssel `HKLM\…\Uninstall\BinBackTestBroken` (Sicher), Installationsordner und Dateien (Sicher),
  `HKLM\SOFTWARE\BinBackTest Vendor\BinBackTest Broken` inkl. Unterschlüssel `Settings` (Sicher), HKU-Schlüssel (Sicher),
  Run-Wert `BinBackTest Broken` (nur der **Wert**, nie der Run-Schlüssel), `C:\ProgramData\BinBackTest Broken`,
  Startmenü-Verknüpfung (Ziel fehlt), Dienst `BinBackTestBrokenSvc` (Sicher),
  **versteckte** Aufgabe `\BinBackTest Broken Hidden Task` (TASK_ENUM_HIDDEN, Ledger T8),
  COM `HKLM\SOFTWARE\Classes\CLSID\{4575B7C0-…}` und `HKU\<SID>_Classes\CLSID\{ADCBD638-…}`
  (Pfad über `HKU\<SID>_Classes`, **nicht** über den Link `HKU\<SID>\Software\Classes`).
- [ ] **[S] Nur zur Info.** Erwartung: Treiberdienst `BinBackTestBrokenDrv` und der PATH-Eintrag des Installationsordners
  erscheinen als „Nur zur Info“ – nicht auswählbar, nach dem Löschen unverändert vorhanden
  (`sc qc BinBackTestBrokenDrv`, Maschinen-PATH).
- [ ] **[S] Unbekannte Werttypen (Ledger T9).** Herstellerschlüssel enthält `NoneValue` (REG_NONE) und
  `ResourceList` (REG_RESOURCE_LIST, für .NET „Unknown“). Erwartung: REG_NONE wird als `hex(0):` gesichert;
  der Schlüssel mit REG_RESOURCE_LIST gilt als **nicht vollständig gesichert** und braucht die eigene Bestätigung
  „ohne Sicherung“; nach Rückgängig sind die darstellbaren Werte (REG_SZ, REG_EXPAND_SZ, REG_MULTI_SZ, REG_QWORD,
  REG_BINARY, REG_NONE, DWORD in `Settings`) mit gleichem Typ und Inhalt wieder da.
- [ ] **[S] Rückgängig.** Erwartung: Uninstall-Eintrag wieder da (Programm erscheint wieder als defekt), Dienst,
  versteckte Aufgabe, Verknüpfung, COM-Schlüssel, Dateien wieder angelegt.
- [ ] **[S] Erneut erzwungen entfernen.** Erwartung: gleiche Funde, alles löschbar, Eintrag weg.

[↑ Inhalt](#inhalt)

<a id="ablauf"></a>
## 5. Deinstallations-Ablauf: Sonderfälle

- [ ] **[S] Abbruch durch Nutzer (MSI 1602).** MSI-Deinstallation im msiexec-Dialog abbrechen. Erwartung: Meldung
  „Abgebrochen“, **kein** Angebot „Erzwungen entfernen“.
- [ ] **[S] „Nicht mehr warten“.** Während NSIS-Deinstaller offen ist, „Nicht mehr warten“. Erwartung: Ablauf geht
  weiter; Eintrag noch da → „Deinstallation nicht vollständig. Erzwungen entfernen?“; bei noch laufendem Deinstaller
  erst Hinweis „läuft noch“ (StillRunning), Restsuche erst danach.
- [ ] **[S] Deinstallation unvollständig.** NSIS installieren, `uninstall.exe` im Installationsordner umbenennen
  (Deinstaller fehlt → defekt) bzw. Deinstaller abbrechen. Erwartung: Angebot „Erzwungen entfernen“.
- [ ] **[S] Gesperrte Datei → Löschen beim Neustart (MoveFileEx).** Defektes Paket installieren, in einer zweiten
  PowerShell `$f=[IO.File]::Open('C:\Program Files\BinBackTest Vendor\BinBackTest Broken\app.dat','Open','Read','None')`
  offen halten, dann erzwungen entfernen. Erwartung: Datei wird – sofern lesbar – gesichert, sonst als
  „ohne Sicherung“ mit eigener Bestätigung; dann „beim Neustart löschen“ vorgemerkt
  (`HKLM\SYSTEM\CurrentControlSet\Control\Session Manager` → `PendingFileRenameOperations` enthält den Pfad);
  Hinweis „Neustart erforderlich“. Zugriff verweigert (ACL) führt **nie** zu MoveFileEx, sondern zu
  „gesperrt – nicht löschbar“ (R46).
- [ ] **[S] Beschreibbarer Deinstaller-Ordner.** NSIS installieren, dann
  `icacls "C:\Program Files\BinBackTest Vendor\BinBackTest NSIS" /grant *S-1-5-32-545:(OI)(CI)M`.
  Erwartung: vor der Deinstallation Warnung, dass der Deinstaller von Nicht-Administratoren verändert werden kann.
- [ ] **[S] Große Sicherung (≥ 2 GB).** Defektes Paket installieren,
  `fsutil file createnew "C:\Program Files\BinBackTest Vendor\BinBackTest Broken\big.bin" 2200000000`, erzwungen entfernen.
  Erwartung: Nachfrage „Sicherung ist größer als 2 GB“; bei Nein wird nichts gelöscht. Keine Option „ohne Sicherung“.
- [ ] **[S] Fremde Programme bleiben unberührt.** Bei allen Restsuchen: nichts aus `C:\Windows` (außer exakt dem
  `LocalPackage`-MSI im Erzwingen-Fall), keine Wurzeln von Program Files/ProgramData/AppData, keine Ordner/Schlüssel
  anderer installierter Programme vorausgewählt oder löschbar.
- [ ] **[S] HKLM-Fremdeintrag mit `%LOCALAPPDATA%` (Ledger T8).** Beobachten: Hat irgendein Maschinen-Eintrag einen
  Pfad mit `%LOCALAPPDATA%`, fehlen alle AppData-Funde (sichere Richtung). Notieren, ob das in der Sandbox auftritt.
- [ ] **[R] Store-App deinstallieren.** In einer VM eine entbehrliche Store-App über die Seite „Store-Apps“ entfernen.
  Erwartung: `RemovePackageAsync` für den angemeldeten Benutzer; Restsuche zeigt nur
  `%LOCALAPPDATA%\Packages\<PackageFamilyName>`; nichts unter `WindowsApps`.

[↑ Inhalt](#inhalt)

<a id="sicherung"></a>
## 6. Sicherung, Rückgängig, Datenordner

- [ ] **[S] Verlauf listet Sicherungen.** Erwartung: jede Sicherung aus Abschnitt 4 mit Programm, Datum, Anzahl,
  Größe; „Rückgängig“ mit Bestätigung und Ergebnisbericht.
- [ ] **[S] Alte Sicherungen beim Start (Spec §7.5).** Uhr der Sandbox 31 Tage vorstellen
  (`Set-Date (Get-Date).AddDays(31)`), App neu starten. Erwartung: Angebot „Sicherungen älter als 30 Tage löschen“;
  Löschen entfernt nur diese Sicherungsordner (manifest.json zuletzt); Liste danach neu geladen.
  Ohne alte Sicherungen: kein Dialog beim Start.
- [ ] **[S] Untergeschobener Datenordner (R38).** App schließen, `C:\ProgramData\BinBack` löschen, neu anlegen
  und Besitzer auf den Benutzer setzen (`icacls C:\ProgramData\BinBack /setowner $env:USERNAME` in PowerShell), App starten.
  Erwartung: Meldung „Sicherungen nicht verfügbar“ mit Grund; Deinstallieren/Erzwingen/Rückgängig gesperrt;
  der Ordner wird nicht repariert (keine ACL-Änderung). Danach Ordner löschen → beim nächsten Start sauber neu angelegt.
- [ ] **[S] Untrusted `settings.json`.** Besitzer von `C:\ProgramData\BinBack\settings.json` auf den Benutzer
  setzen, App starten. Erwartung: Standardwerte (beide Schalter aus), kein Absturz.
- [ ] **[S] Einstellungen speichern.** Schalter „Wiederherstellungspunkt“ und „Still deinstallieren“ umschalten, App
  neu starten. Erwartung: Werte bleiben; Deinstallationsdialog übernimmt „Still“ als Vorgabe.

[↑ Inhalt](#inhalt)

<a id="wiederherstellungspunkt"></a>
## 7. Wiederherstellungspunkt

- [ ] **[S] Systemschutz nicht verfügbar.** In der Sandbox Einstellung „Wiederherstellungspunkt“ an, Programm
  deinstallieren. Erwartung: Hinweis „Systemschutz ist aus“ (z. B. Code 1058 / `0x80070422`, Dienst deaktiviert)
  statt Fehler; die Deinstallation läuft danach normal weiter.
- [ ] **[R] Erster Punkt wird angelegt.** VM mit eingeschaltetem Systemschutz auf C:. Erwartung: neuer Punkt
  (Typ APPLICATION_UNINSTALL, Beschreibung mit Programmname) in `rstrui` sichtbar.
- [ ] **[R] Frequenzgrenze beim zweiten Versuch.** Sofort ein zweites Programm deinstallieren (Standard:
  höchstens ein Punkt pro 24 h, `SystemRestorePointCreationFrequency`). Erwartung: Hinweis „Frequenzgrenze“ –
  Windows meldet Erfolg, aber kein neuer Punkt existiert.
- [ ] **[R] `RPSessionInterval`.** Nur zur Deutung: ist der Wert gesetzt, wird trotzdem immer ein Versuch gemacht
  (R52); Meldung passt zum Ergebnis.

[↑ Inhalt](#inhalt)

<a id="elevierte-tests"></a>
## 8. Elevierte Pfade: Admin-Konsole (Host) und Sandbox

Einige Tests prüfen nicht-eleviert nur den Ablehnungspfad. Die [A]-Punkte einmal aus einer **Admin-Konsole** im
Repo-Ordner ausführen (Explorer muss laufen, Dienst „Sekundäre Anmeldung“ (seclogon) darf nicht deaktiviert sein).

- [ ] **[A] Gesamte Testsuite eleviert** – `dotnet test -c Release`. Erwartung: alle grün.
- [ ] **[A] Rückstände nach dem elevierten Lauf prüfen.** Die Tests legen nur Temp-Ordner und Schlüssel unter
  `HKCU\Software\BinBack.Tests\<guid>` an und räumen sie auf; nach einem Abbruch (Strg+C, Absturz) können
  Reste bleiben. Prüfen: `Test-Path C:\BinBack.Tests`,
  `Get-ChildItem HKCU:\Software\BinBack.Tests -ErrorAction SilentlyContinue`,
  `Get-ChildItem $env:TEMP -Filter 'BinBack*' -ErrorAction SilentlyContinue`. Erwartung: nichts vorhanden bzw.
  nur leere Hüllen; Reste von Hand entfernen (nur diese Pfade).
- [ ] **[A] De-elevierter Start (R48)** – `dotnet test -c Release --filter "FullyQualifiedName~De_elevated"`.
  Erwartung: grün; der Test startet einen Prozess über das Shell-Token (CreateProcessWithTokenW) als Benutzer mit
  mittlerer Integrität.
- [ ] **[R] De-elevierter Benutzer-Deinstaller mit Kindprozess (R48, Job-Zuweisung bei seclogon).** Test-VM mit
  **eingeschalteter UAC** (Explorer läuft nicht erhöht). `BinBackTest-NSIS-User-Setup.exe /ALLOWHOST` als normaler
  Benutzer installieren (pro Benutzer, HKCU-Uninstall-Eintrag, keine Erhöhung). In BinBack „BinBackTest NSIS User“
  (Scope Benutzer) deinstallieren. Der Deinstaller kopiert sich als `Au_.exe` nach `%TEMP%`, beendet sich und startet
  zusätzlich `BinBackTestTool-wait.exe --wait 20`. Erwartung: `Au_.exe` und `BinBackTestTool-wait.exe` laufen **nicht
  eleviert** (Task-Manager → Details → Spalte „Erhöht“: Nein); BinBack wartet, bis beide fertig sind (~20 s);
  danach Eintrag weg → „Nach Resten suchen?“. Mit deaktiviertem Dienst „Sekundäre Anmeldung“ wiederholt: es startet
  **nichts**, Meldung statt elevierten Ersatzstarts. Hinweis: `%TEMP%\BinBackTestTool-wait.exe` bleibt nach der
  Pro-Benutzer-Deinstallation liegen – erwartet (vom Test-Deinstaller selbst kopiert), **kein Befund**.
- [ ] **[S] Benutzer-Deinstaller in der Sandbox wird verweigert (R48).** In der Sandbox ist UAC aus, Explorer läuft
  erhöht, es gibt kein Token mittlerer Integrität. `BinBackTest-NSIS-User-Setup.exe` installieren, in BinBack
  deinstallieren. Erwartung: BinBack startet den Deinstaller **nicht** (kein elevierter Ersatzstart), meldet
  das verständlich; Eintrag bleibt; danach wird „Erzwungen entfernen“ angeboten (Rückfrage nach dem Fehlschlag –
  in der Liste ist „Erzwungen entfernen“ für intakte Einträge gesperrt, R63).
- [ ] **[A] Datenordner mit Besitzer Administratoren (R41)** –
  `dotnet test -c Release --filter "FullyQualifiedName~WindowsSecureFolderTests"`. Erwartung: grün; der Test
  `Creates_protected_admin_only_folders_when_elevated_and_refuses_otherwise` läuft eleviert den Erfolgspfad.
- [ ] **[A] Restore-Ziel (R40–R43)** – `dotnet test -c Release --filter "FullyQualifiedName~WindowsRestoreTargetTests"`.
  Erwartung: grün, inkl. Junction-Vorfahr abgelehnt, aufgezeichnete Junction gefolgt, Junction am neuen Datei-/
  Ordnernamen nicht gefolgt, neue Verknüpfung nach dem Anlegen geprüft (verschwunden bzw. durch fremden Link ersetzt →
  abgelehnt, fremder Link bleibt).
- [ ] **[H] Bekannte Lücke: CheckNewLink-Zeitstempelregel (R43, Ledger T9).** Der Zweig „Link liegt nicht im gepinnten
  Elternordner und ist älter als der Wiederherstellungsbeginn → nicht löschen“ wird von keinem Test erreicht und ist
  auch von Hand nicht auslösbar: Er setzt voraus, dass sich der Elternordner zwischen Anlegen und Prüfen ändert, was
  die gehaltenen Pins (Freigabe nur Lesen) verhindern – reine Abwehr in der Tiefe. Kein Handtest; geht als Testlücke
  in die Final-Fix-Welle (Test über einen Seam, der den Pin-Vergleich fehlschlagen lässt). Hier nur abhaken, dass
  dieser Punkt dort eingetragen ist.
- [ ] **[A] Löschpfade (MoveFileEx, SCM, Aufgaben, NtDeleteKey)** –
  `dotnet test -c Release --filter "FullyQualifiedName~WindowsNativeFileOpsTests|FullyQualifiedName~WindowsServiceControlTests|FullyQualifiedName~WindowsTaskViewTests|FullyQualifiedName~WindowsRegistryViewTests"`.
  Erwartung: grün. Echte Ausführung der Erfolgspfade zusätzlich in der Sandbox über 4.2 (Dienst), 4.3 (Aufgabe),
  4.5 (Schlüssel) und Abschnitt 5 (MoveFileEx).
- [ ] **[A] Wiederherstellungspunkt-WMI lesend** –
  `dotnet test -c Release --filter "FullyQualifiedName~Real_wmi_reads_are_read_only_smoke"`. Erwartung: grün,
  ohne einen Punkt anzulegen.
- [ ] **[S] `FSCTL_SET_REPARSE_POINT` mit nur `FILE_WRITE_ATTRIBUTES` (R42).** Prüfen, dass ein gepinnter Ordner
  während der Wiederherstellung nicht per WRITE_ATTRIBUTES-Handle zur Junction gemacht werden kann bzw. dass die
  Pfadprüfung (FinalPath = Eltern-Pin + Segment) den Tausch erkennt. Erwartung: Restore bricht für diesen Eintrag
  mit Meldung ab, nichts landet im Junction-Ziel. (Manueller Versuch mit einem kleinen Hilfsprogramm, das
  `CreateFile(FILE_WRITE_ATTRIBUTES)` + `DeviceIoControl(FSCTL_SET_REPARSE_POINT)` auf einen leeren Vorfahren-Ordner
  ausführt, während ein Restore läuft – nur in der Sandbox/VM.)

[↑ Inhalt](#inhalt)

<a id="sonderfaelle"></a>
## 9. Dateisystem- und Registry-Sonderfälle

- [ ] **[S] Junction im Installationsordner.** Defektes Paket installieren,
  `cmd /c mklink /J "C:\Program Files\BinBackTest Vendor\BinBackTest Broken\link" C:\ProgramData\BinBackTestJunctionTarget`
  (Zielordner mit einer Datei vorher anlegen), erzwungen entfernen. Erwartung: nur der Link wird entfernt, die Datei
  im Ziel bleibt; Rückgängig legt den Link als **Verzeichnis-Symlink** wieder an (v1-Verhalten, Ledger T9).
- [ ] **[S] Datei-Symlink am neuen Namen (R43).** Vor einem Rückgängig an der Stelle einer zu restaurierenden Datei
  einen Datei-Symlink anlegen (`mklink <Dateipfad> C:\Windows\win.ini`). Erwartung: Restore folgt dem Link nicht,
  meldet „vorhanden“, `win.ini` unverändert.
- [ ] **[R] Symlink-Restore mit `\??\`-Ziel (Entwicklermodus).** Mit eingeschaltetem Entwicklermodus einen
  Symlink mit NT-Ziel (`\??\C:\…`) im Installationsordner sichern/löschen/wiederherstellen. Erwartung: Ziel wird beim
  Vergleich ohne `\??\`/`\\?\` gleich behandelt; Restore gelingt.
- [ ] **[R] 8.3-Kurznamen.** Auf einem Laufwerk mit aktiven Kurznamen (`fsutil 8dot3name query C:`) einen Pfad in
  Kurzform (`C:\PROGRA~1\…`) als Restore-/Löschziel. Erwartung: abgelehnt bzw. über die Langform geprüft; die
  8.3-Unit-Tests laufen dort wirklich (sonst kehren sie still zurück, Ledger T4).
- [ ] **[R] Zugeordnetes Netzlaufwerk / `subst`-Laufwerk.** `subst X: C:\Temp\binback` und ein zugeordnetes Netzlaufwerk;
  Eintrag mit InstallLocation bzw. DisplayIcon darauf. Erwartung: Netzlaufwerk-Wurzel wird für Restore abgelehnt
  (IsLocalDriveRoot), Symbole von Netzlaufwerken werden nicht geladen, Schutzprüfung blockiert die UI nicht
  (Scanner nie auf dem UI-Thread) und nicht auflösbare Pfade gelten als geschützt.
- [ ] **[R] OneDrive / verschobenes Profil.** Benutzer mit per OneDrive umgeleitetem Desktop/Dokumente bzw. Profil
  auf anderem Laufwerk: Restsuche und Rückgängig für Funde dort. Erwartung: Restore unter dem umgeleiteten Pfad
  gelingt oder meldet klar; Ordnerumleitung (`User Shell Folders`) wird in v1 nicht gesucht – nur notieren.
- [ ] **[S] Registry-Symlinks unter HKU (Ledger T9/T10).** Rückgängig des defekten Pakets (COM-Schlüssel unter
  `HKU\<SID>_Classes`). Erwartung: Schlüssel wird unter `_Classes` wiederhergestellt; ein Pfad über
  `HKU\<SID>\Software\Classes` (Registry-Link) wird vom Remover verweigert und kommt im Scan nicht vor.

[↑ Inhalt](#inhalt)

<a id="konten"></a>
## 10. Benutzerkonten und Profile

- [ ] **[S] Fremd-Admin-Fall (Spec §7.1).** In der Sandbox zweites Admin-Konto anlegen
  (Admin-PowerShell: `New-LocalUser binbackadmin -Password (Read-Host -AsSecureString)`,
  `Add-LocalGroupMember -SID S-1-5-32-544 -Member binbackadmin` – SID statt Gruppenname, unabhängig von der Sprache),
  als angemeldeter Benutzer
  ein Pro-Benutzer-Programm haben (defektes Paket schreibt HKCU) und BinBack per „Als anderer Benutzer ausführen“
  mit `binbackadmin` starten. Erwartung: Banner „anderer Administrator“; Pro-Benutzer-Programme sichtbar, aber
  Deinstallieren/Erzwingen gesperrt mit Begründung im Tooltip; Maschinen-Programme normal; Restsuche nutzt das Profil
  des angemeldeten Benutzers (`HKU\<SID>`), nicht `binbackadmin`.
- [ ] **[R] Entra-ID-Konto (Ledger T7).** Rechner mit Entra-ID-Anmeldung (`AzureAD\…`). Erwartung: angemeldeter
  Benutzer wird erkannt (SID ↔ Name, `NTAccount.Translate`), kein Fremd-Admin-Fehlalarm; Pro-Benutzer-Programme und
  AppData-Funde vorhanden.
- [ ] **[R] Profilpfad unbekannt.** Wenn `ProfileList` des Sitzungsbenutzers nicht lesbar ist: Erwartung keine
  Session-AppData-Funde, kein Raten von `C:\Users\<Name>` (R29), kein Absturz.

[↑ Inhalt](#inhalt)

<a id="single-file"></a>
## 11. Single-File-EXE, Sprache, Symbole

- [ ] **[S] System.Management im Single-File.** Wiederherstellungspunkt-Option aktivieren und deinstallieren (siehe 7).
  Erwartung: kein `FileNotFoundException`/`TypeInitializationException` zu System.Management; Hinweis statt Absturz.
- [ ] **[S] Satellite-Assembly (Deutsch) im Single-File.** Sandbox mit deutscher Windows-Anzeigesprache (folgt dem
  Host): Erwartung alle Texte deutsch (Satellite `de\BinBack.resources.dll` ist in der EXE gebündelt).
- [ ] **[R] Englisches Windows.** Erwartung: alle Texte englisch (Fallback), keine Ressourcen-Schlüssel sichtbar.
- [ ] **[S] Programmsymbole.** Erwartung: Symbole aus `DisplayIcon` erscheinen (CreateBitmapSourceFromHIcon auf
  MTA-Thread); fehlende Symbole → leere Zelle, keine Ausnahme.
- [ ] **[S] Regedit öffnen (LastKey).** Detailbereich → „In Regedit öffnen“. Erwartung: Regedit springt auf den
  Uninstall-Schlüssel; auf deutschem Windows funktioniert das Präfix `Computer\` (Regedit zeigt „Computer“).
- [ ] **[S] Ordner öffnen.** Erwartung: Explorer öffnet den Installationsordner; Pfade mit `,` werden abgelehnt (R56).

[↑ Inhalt](#inhalt)

<a id="oberflaeche"></a>
## 12. Oberfläche: Seiten und Dialoge (Sichtprüfung)

Jeweils **hell und dunkel** prüfen (Einstellungen → Personalisierung → Farben in der Sandbox; die App folgt live).

- [ ] **[S] Seite Programme** – Spalten Symbol, Name, Hersteller, Version, Größe, Datum, Typ, Architektur, Zustand;
  Detailbereich mit Registry-Werten (nur lesen), Ordner/Regedit-Schaltflächen; Banner (Fremd-Admin, Sicherung n. v.).
- [ ] **[S] Seite Store-Apps** – nur Store-Apps; Frameworks/System-Apps erst mit „Systemeinträge anzeigen“.
- [ ] **[S] Seite Reste** – Gruppen Registry / Dateien und Ordner / Dienste und Aufgaben / Verknüpfungen / Nur zur Info;
  je Fund Pfad, Größe, Einstufung, Begründung; „Alle sicheren auswählen“, „Ausgewählte löschen“, „Abbrechen“;
  geschützte und Info-Funde nicht anhakbar.
- [ ] **[S] Seite Verlauf** – Liste, „Rückgängig“, „Alte Sicherungen löschen“; Layout hell/dunkel ohne abgeschnittene Texte.
- [ ] **[S] Seite Einstellungen** – zwei Schalter, Datenordner (nur lesen), Version 1.0.0, Lizenz GPL-3.0,
  Repository-Link (Platzhalter vor Release ersetzen, siehe 13); Layout hell/dunkel.
- [ ] **[S] Dialoge** – jeder einmal gesehen, Texte vollständig, Schaltflächen sinnvoll beschriftet:
  Deinstallation bestätigen (mit „Still deinstallieren“) · Beschreibbarer Deinstaller · Wiederherstellungspunkt-Hinweis
  · Wiederherstellungspunkt fehlgeschlagen · Fortschritt mit „Nicht mehr warten“ · Nach Resten suchen? ·
  Läuft noch · Erzwungen entfernen? · Erzwingen bestätigen · Bericht erzwungenes Entfernen · Verkettete Pakete ·
  Keine Reste gefunden · Neustart erforderlich · Abgebrochen · Gesperrt (Fremd-Admin) · Fehler · Löschen bestätigen ·
  Große Sicherung · Ohne Sicherung · Aktionen nicht verfügbar · Nicht (mehr) installiert · Rückgängig bestätigen ·
  Rückgängig-Bericht · Alte Sicherungen löschen · Bericht Sicherungen gelöscht · Keine alten Sicherungen ·
  Einstellungen nicht gespeichert · Startfehler.
- [ ] **[S] Akzentfarbe live** – während die App läuft **nur** die Windows-Akzentfarbe ändern (Einstellungen →
  Personalisierung → Farben → Akzentfarbe; einmal sehr hell, z. B. Gelb, einmal sehr dunkel). Erwartung: die
  Primärschaltfläche („Deinstallieren“) übernimmt die neue Farbe, und ihre **Textfarbe** wechselt mit, sodass der Text
  lesbar bleibt (kein Neustart der App nötig).
- [ ] **[S] Auswahl verschiebt nichts** – in der Programmliste Zeilen nacheinander anklicken. Erwartung: die
  Auswahlmarkierung erscheint, ohne dass Spalten oder Zellinhalte seitlich springen.
- [ ] **[S] Keine Adware-Anmutung (Anti-Ziel)** – keine Zähler wie „1.234 Probleme“, keine Werbung, keine Upsells.

[↑ Inhalt](#inhalt)

<a id="release"></a>
## 13. Vor dem Release

- [ ] **[H]** Ressource `Settings_RepositoryUrl` (`src/BinBack.App/Resources/Strings*.resx`) auf die echte GitHub-URL
  setzen (derzeit Platzhalter, Ledger T16), neu bauen, Abschnitt 12 Einstellungen kurz wiederholen.
- [ ] **[H]** Virenscanner: `publish\BinBack.exe` mit Microsoft Defender prüfen (Anti-Ziel „Virenscanner schlagen Alarm“).
  Erwartung: kein Fund.
- [ ] **[H]** Release-Dateien: nur `BinBack.exe` (plus ZIP und SHA-256), **keine** `.pdb` aus `publish\`.
- [ ] **[H]** Alle Punkte oben grün oder als bekannte Einschränkung im `CHANGELOG.md` vermerkt.
- [ ] **[H]** Erst danach (Freigabe durch Auftraggeber): Tag `v1.0.0`, GitHub-Release mit `BinBack.exe`, ZIP und SHA-256.

[↑ Inhalt](#inhalt)
