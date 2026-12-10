# Design: Freeware-Uninstaller für Windows 11

Stand: 2026-12-09 · Status: freigegeben (Auftraggeber, 2026-12-09)
Name: **BinBack** (Auftraggeber, 2026-12-09)

## 1. Zweck und Anlass

Viele Programme lassen sich unter Windows nicht sauber entfernen: Der Deinstaller stürzt ab, fehlt oder
hinterlässt Dienste, Registry-Schlüssel und Ordner, die eine Neuinstallation blockieren (konkreter Anlass:
Dell-Command-/Dell-Update-Pakete am 2026-12-09, die nur mit Adminrechten, msiexec und manueller Bereinigung
zu entfernen waren).

Das Tool soll installierte Programme auflisten, sie entfernen und danach – auf Nachfrage – Reste in
Registry und Dateisystem finden und löschen. Es erscheint später als werbefreie Freeware mit Quellcode
auf GitHub. Vorbild für den Funktionskern ist Revo Uninstaller Pro (Deinstallieren + Restsuche +
erzwungene Deinstallation); kein Code, keine Texte, keine Daten von Revo werden übernommen.

## 2. Ziele

1. Liste aller installierten Programme (klassische Win32/MSI-Programme und Windows-Store-Apps)
   mit Suche, Sortierung und Details.
2. Deinstallation über den Hersteller-Deinstaller bzw. msiexec bzw. Paketverwaltung (Store-Apps).
3. Nach jeder Deinstallation die Frage: „Nach Resten suchen?“ → Funde anzeigen → Nutzer wählt aus → löschen.
4. Erzwungenes Entfernen, wenn der Deinstaller fehlt, abstürzt, mit Fehler endet oder der Eintrag danach
   noch existiert.
5. Sicherung vor jedem Löschen und Rückgängig-Funktion.
6. Moderne Windows-11-Oberfläche (Fluent, Mica, Hell/Dunkel nach System), keine Werbung, keine Telemetrie.
7. Portable einzelne EXE, startet mit Adminrechten.

## 3. Nicht-Ziele (Version 1)

- Kein Kernel-Treiber, kein Installations-Mitschnitt (Install-Monitoring).
- Keine Datenbank mit vorgefertigten Deinstallations-Protokollen.
- Keine Cleaner-Module (Junk-Dateien, Browser-Spuren, Evidence Remover, sicheres Löschen), kein Autostart-Manager.
- Keine Browser-Erweiterungen, keine Treiber-Deinstallation.
- Keine Kommandozeilenversion, keine Shell-Erweiterung im Explorer-Kontextmenü.
- Keine Online-Funktionen (kein Auto-Update, keine Telemetrie, keine Cloud).

## 4. Anti-Ziele (wäre ein Fehlschlag, auch wenn es technisch läuft)

- Das Tool beschädigt Windows oder andere Programme, weil es gemeinsam genutzte Einträge löscht.
- Es löscht etwas ohne Bestätigung des Nutzers oder ohne Sicherung.
- Es wirkt wie Adware/Scareware (Werbung, Upsell, „Ihr PC hat 1.234 Probleme“).
- Virenscanner schlagen beim Download oder Start Alarm.

## 5. Randbedingungen

- **Zielsystem:** Windows 11 x64 (Pflicht); Windows 10 22H2 und ARM64 nur, wenn ohne Mehraufwand möglich.
- **Rechte:** Manifest `requireAdministrator`; das Tool läuft immer erhöht.
- **Technik (vom Auftraggeber gewählt):** C#, WPF, Bibliothek WPF-UI (lepoco/wpfui, MIT) für den Windows-11-Look.
- **.NET-Version:** .NET 10 (LTS), `net10.0-windows10.0.19041.0` (für die Store-App-API). SDK 10.0.201 am
  2026-12-09 per winget auf dem Entwicklungs-PC installiert.
  [Annahme: .NET 8 ist seit Nov. 2026 außerhalb des Supports – nicht verifiziert.]
- **Auslieferung:** GitHub Releases; self-contained Single-File-EXE (x64), zusätzlich ZIP.
- **Signatur** (Auftraggeber, 2026-12-09): Version 1 unsigniert (SmartScreen-Warnung akzeptiert); danach Antrag
  bei der SignPath Foundation (kostenlose Signatur für OSS). Release-Build läuft deshalb von Anfang an
  reproduzierbar über GitHub Actions, damit die Signatur später nur als Schritt ergänzt wird.
- **Lizenz:** GPL-3.0 (Auftraggeber, 2026-12-09). Verhindert, dass Dritte eine Adware-Variante als
  Closed Source verbreiten; WPF-UI unter MIT ist kompatibel.
- **Sprachen:** Deutsch und Englisch über Ressourcendateien, Sprache folgt der Windows-Sprache.

## 6. Lösungswege (betrachtet)

| Weg | Kurzbeschreibung | Abwägung |
|---|---|---|
| **A – C# + WPF + WPF-UI (gewählt)** | Etabliertes Desktop-Framework, Fluent-Look über Bibliothek | Echter Win11-Look, voller Zugriff auf Registry/MSI/Dienste/Aufgaben/Store-Apps, einfache portable EXE. Nachteil: C# statt Python, EXE ~60–70 MB self-contained [Schätzung]. |
| B – C# + WinUI 3 | Microsofts native Win11-Oberfläche | Optisch minimal besser, aber portabel + Admin + Single-File mit spürbar mehr Aufwand, kein Designer. |
| C – Python + PyQt6 + PyQt-Fluent-Widgets | Hauptsprache des Auftraggebers | PyInstaller-EXEs mit Admin-Löschfunktionen lösen häufig Virenscanner-Fehlalarme aus – für öffentliche Freeware ein K.-o.-Kriterium; Store-Apps nur über PowerShell. |

Gewählt: **A** (Auftraggeber, 2026-12-09).

## 7. Funktionsbeschreibung

### 7.1 Programmliste

Quellen:
- `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall` (64-Bit-Ansicht)
- `HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall` (32-Bit)
- `HKCU\...\Uninstall` des angemeldeten Benutzers. Achtung: Bei Erhöhung mit anderem Admin-Konto
  zeigt HKCU auf das Admin-Profil → das Tool ermittelt den interaktiv angemeldeten Benutzer (Besitzer der
  Explorer-Sitzung) und liest dessen Hive unter `HKU\<SID>`.
- **Fremd-Admin-Fall** (Tool-Konto ≠ angemeldeter Benutzer; Auftraggeber, 2026-12-09: *erkennen und warnen*):
  Banner-Hinweis; Pro-Benutzer-Programme (HKCU-Einträge, Pro-Benutzer-MSI, Store-Apps) werden angezeigt,
  aber Deinstallieren/Erzwingen ist für sie gesperrt (Begründung im Tooltip). Maschinenweite Programme normal.
- Store-Apps über `Windows.Management.Deployment.PackageManager` (für den angemeldeten Benutzer).

Filter (umschaltbar unter „Systemeinträge anzeigen“):
- ausgeblendet: `SystemComponent=1`, Einträge mit `ParentKeyName` (Updates/Patches), Einträge ohne `DisplayName`,
  Store-Frameworks (`IsFramework`) und System-Apps (`SignatureKind = System`).
- Waisen-Kennzeichnung → Symbol „defekt“, Aktion „Erzwungen entfernen“:
  - EXE-Einträge: Deinstaller-Datei aus `UninstallString` existiert nicht.
  - MSI-Einträge: `MsiQueryProductState` ≠ installiert **oder** zwischengespeichertes Paket (`LocalPackage`)
    fehlt. (Der UninstallString zeigt bei MSI immer auf msiexec und taugt nicht zur Prüfung.)
- Burn-/Bundle-Einträge (`BundleProviderKey` vorhanden): Die verketteten, meist versteckten MSI-Pakete werden
  über `HKLM\SOFTWARE\Classes\Installer\Dependencies` aufgelöst und im Detailbereich als „gehört zu“ angezeigt
  (Anlass Dell: Bundle entfernt, verkettete MSIs blieben). [Entscheidung des Entwicklers, siehe §10]

Spalten: Symbol (aus `DisplayIcon`), Name, Hersteller, Version, Größe (`EstimatedSize`, sonst leer),
Installationsdatum, Typ (MSI / EXE / Store), Architektur (32/64), Zustand (ok / defekt).
Suche über Name und Hersteller; Sortierung per Spaltenkopf; Detailbereich mit allen Registry-Werten,
Installationsordner (öffnen), Registry-Schlüssel (in regedit öffnen).

### 7.2 Deinstallation

1. Nutzer wählt ein Programm → Bestätigungsdialog (Name, Hersteller, Version).
2. Optional (Einstellung, Standard aus): Wiederherstellungspunkt anlegen; wenn Systemschutz aus ist, Hinweis statt Fehler.
   Achtung: Windows legt standardmäßig höchstens einen Punkt pro 24 h an (`SystemRestorePointCreationFrequency`)
   und meldet trotzdem Erfolg → nach dem Aufruf prüfen, ob wirklich ein neuer Punkt existiert, sonst Hinweis.
3. Aufruf je Typ:
   - MSI (`WindowsInstaller=1` oder `MsiExec` im UninstallString): `msiexec /x {ProductCode}` – sichtbar;
     Option „Still deinstallieren“ → `/qn /norestart` + Protokoll `/l*v`.
   - EXE: `UninstallString` sichtbar; Option „Still“ nutzt `QuietUninstallString`, falls vorhanden.
   - Store-App: `PackageManager.RemovePackageAsync`.
4. Warten auf Ende: Viele Deinstaller starten einen Kindprozess und beenden sich sofort (z. B. NSIS kopiert
   sich nach %TEMP%). Das Tool startet den Deinstaller in einem Job-Objekt (ohne `KILL_ON_JOB_CLOSE`) und
   wartet, bis alle Prozesse des Jobs beendet sind. Grenzen: COM-/DCOM-Server (InstallShield `IDriver.exe`,
   `ISBEW64`), der msiexec-Dienst, Dienste und Breakaway-Prozesse landen nicht im Job; verbleibende
   Tray-Prozesse halten den Job offen. Deshalb zusätzlich periodisch prüfen, ob der Uninstall-Eintrag
   verschwunden ist. Fortschrittsanzeige mit Schaltfläche „Nicht mehr warten“.
5. Ergebnis prüfen – **einziges verlässliches Erfolgskriterium: Der Uninstall-Eintrag ist weg.**
   Exit-Codes nur als Zusatzinformation: MSI 0/3010/1641 = Erfolg (3010/1641 mit Neustart), 1602 = vom Nutzer
   abgebrochen (kein Angebot „Erzwingen“, sondern „Abgebrochen“), 1605 = Produkt in diesem Kontext unbekannt
   (meist falsches Benutzerkonto bei Pro-Benutzer-MSI – kein Erfolg). EXE-Deinstaller-Codes sind nicht genormt;
   NSIS/Inno liefern den Code des Startprozesses, bevor die Arbeit getan ist.
   - Eintrag weg → Dialog „Nach Resten suchen?“ (Ja / Nein).
   - Eintrag noch da (und nicht abgebrochen) → Dialog „Deinstallation nicht vollständig. Erzwungen entfernen?“.
6. Hinweis „Neustart erforderlich“, wenn Exit-Code 3010/1641 oder `PendingFileRenameOperations` neu gesetzt.

### 7.3 Restsuche

Kennungen, aus denen gesucht wird (vor der Deinstallation gesammelt, weil der Eintrag danach weg ist):
DisplayName, Publisher, InstallLocation, Pfade aus `DisplayIcon`/`UninstallString`, ProductCode,
UpgradeCode (nicht über `MsiGetProductInfo` verfügbar → rückwärts über `Installer\UpgradeCodes` suchen, welcher
UpgradeCode-Schlüssel die gepackte ProductCode enthält), Dienste mit ImagePath im Installationsordner,
PackageFamilyName (Store).

**Bestimmung des Installationsordners** (sicherheitskritisch, alles darin gilt als „Sicher“):
1. `InstallLocation`, wenn gesetzt und existent.
2. Sonst abgeleitet aus dem Ordner von `DisplayIcon` bzw. dem Deinstaller in `UninstallString` – aber **nie**, wenn
   dieser Ordner unter `%WINDIR%`, `ProgramData\Package Cache`, `%TEMP%`, `Windows\Installer` oder
   `InstallShield Installation Information` liegt.
3. Ein Ordner gilt **nicht** als eigener Installationsordner (Funde darin höchstens „Unsicher“), wenn er direkt eine
   Programm-Files-/ProgramData-Wurzel ist, wenn er nur eine Ebene tief liegt und ein Herstellername ist
   (z. B. `C:\Program Files\Dell`), oder wenn ein anderer registrierter Eintrag (auch versteckte) seine Dateien
   darin hat.
4. Ohne verlässlichen Ordner: keine „Sicher“-Dateifunde, nur Registry-Funde über exakte Kennungen.

Suchorte – Dateisystem:
- InstallLocation; `Program Files`, `Program Files (x86)` jeweils `\<Publisher>\<Name>` und `\<Name>`
- `ProgramData`, `%APPDATA%`, `%LOCALAPPDATA%`, `%USERPROFILE%\AppData\LocalLow` des angemeldeten Benutzers
- Startmenü (alle Benutzer + Benutzer), Desktop: Verknüpfungen, deren Ziel im Installationsordner liegt oder fehlt
- Store-Apps: `%LOCALAPPDATA%\Packages\<PackageFamilyName>`

Suchorte – Registry:
- `HKLM\SOFTWARE[\WOW6432Node]\<Publisher>\<Name>`, `HKU\<SID>\Software\<Publisher>\<Name>`
- Run/RunOnce-Werte, App Paths, Dienste (`HKLM\SYSTEM\CurrentControlSet\Services`, ImagePath im Installationsordner).
  Dienste vom Typ Kernel-/Dateisystemtreiber werden **nur angezeigt, nie gelöscht** (Risiko: Filtertreiber in
  `UpperFilters`/`LowerFilters` → Gerät fällt aus, im schlimmsten Fall kein Boot).
- MSI-Registrierung (gepackte GUID), je nach Installationskontext:
  - pro Maschine: `HKLM\SOFTWARE\Classes\Installer\{Products,Features,UpgradeCodes}`,
    `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-18\{Products,Components}`
  - pro Benutzer: `HKU\<SID>\Software\Microsoft\Installer\{Products,Features,UpgradeCodes}`,
    `...\Installer\UserData\<SID>\{Products,Components}`
  - verwaltet: `...\Installer\Managed\<SID>\...`
  - `HKLM\SOFTWARE\Classes\Installer\Dependencies` (Bundle-Abhängigkeiten)
  - UpgradeCodes-/Komponenten-**Werte** dieses Produkts entfernen; Komponenten-Schlüssel nur löschen, wenn kein
    anderes Produkt sie referenziert.
  - das zwischengespeicherte Paket `C:\Windows\Installer\<x>.msi` (Pfad aus `LocalPackage`) als **einzige
    erlaubte Ausnahme** unter `%WINDIR%`, nur die exakt referenzierte Datei.
- COM-Registrierungen (`CLSID\...\InprocServer32`/`LocalServer32`) unter `HKLM\SOFTWARE\Classes` **und**
  `HKU\<SID>_Classes`, deren Pfad im Installationsordner liegt.
- Nicht verändert in v1 (nur als Hinweis angezeigt): `PATH`-Einträge, `SharedDLLs`-Zähler, Dateizuordnungen –
  dort würde ein Wert geändert statt gelöscht.

Weitere Systemobjekte: geplante Aufgaben, deren Aktion auf den Installationsordner zeigt.

Einstufung (bestimmt die Vorauswahl):
- **Sicher** (vorausgewählt): Pfad liegt im Installationsordner; Registry-Schlüssel exakt `<Publisher>\<Name>`;
  Dienst/Aufgabe/COM/Verknüpfung zeigt in den Installationsordner oder auf eine nicht mehr vorhandene Datei dort.
- **Wahrscheinlich** (vorausgewählt): Ordner/Schlüssel mit exaktem Programmnamen in AppData/ProgramData/Software.
- **Unsicher** (nicht vorausgewählt): Treffer nur über Hersteller oder Namensähnlichkeit, Hersteller-Ordner.

Schutzregeln (harte Sperren, nie löschbar, auch nicht manuell):
- Windows-Verzeichnis samt Unterbaum (einzige Ausnahme: `LocalPackage`-MSI, s. o.), System32/SysWOW64,
  Wurzeln von Program Files, ProgramData, AppData, Common Files, Benutzerprofil-Wurzeln.
- Registry: die Schlüssel `SOFTWARE`, `SOFTWARE\Microsoft`, `SOFTWARE\Classes`, `SOFTWARE\Classes\Installer`,
  `CurrentVersion\Uninstall`, `SYSTEM\CurrentControlSet\Services` sind **als Schlüssel selbst** geschützt,
  nicht ihr Unterbaum (sonst wäre die MSI-Bereinigung unmöglich).
- Objekte im Besitz von TrustedInstaller oder mit verweigertem Zugriff: v1 übernimmt **keinen** Besitz und
  ändert keine ACLs; solche Funde erscheinen als „gesperrt – nicht löschbar“. [Entscheidung des Entwicklers, §10]
- Alles, was im InstallLocation eines **anderen noch installierten** Programms liegt oder auf dessen Dateien zeigt.
- Hersteller-Ordner/-Schlüssel nur, wenn sie nach dem Löschen der übrigen Funde leer wären.
- Microsoft als Hersteller: nur Funde der Stufe „Sicher“.

Darstellung: Baum/Liste gruppiert nach Registry, Dateien & Ordner, Dienste, Aufgaben, Verknüpfungen;
je Fund Pfad, Größe, Einstufung, Begründung („liegt im Installationsordner“). Schaltflächen
„Ausgewählte löschen“, „Alle sicheren auswählen“, „Abbrechen“.

### 7.4 Erzwungenes Entfernen

Für defekte Einträge oder nach gescheiterter Deinstallation:
1. Prozesse aus dem Installationsordner beenden, zugehörige Dienste stoppen.
2. Bei MSI zuerst der saubere Weg über die MSI-API: `MsiConfigureProductEx(..., INSTALLSTATE_ABSENT, "REBOOT=ReallySuppress")`.
   Erst wenn das scheitert, Registry-Bereinigung.
3. Bei Bundles: verkettete MSI-Pakete (über `Installer\Dependencies`) werden mit angeboten.
4. Restsuche wie 7.3, zusätzlich Uninstall-Eintrag und MSI-Registrierung als „Sicher“.
5. Nutzer bestätigt die Auswahl → Löschen mit Sicherung (7.5); Dienste per Service-Control-Manager löschen;
   gesperrte Dateien zum Löschen beim Neustart vormerken (`MoveFileEx` mit `MOVEFILE_DELAY_UNTIL_REBOOT`) –
   jede Datei einzeln, danach die (dann leeren) Ordner. Vorgemerkte Dateien werden vorher in die Sicherung
   kopiert; scheitert das Kopieren an der Sperre, wird das im Fund ausgewiesen („ohne Sicherung“) und braucht
   eine eigene Bestätigung.

### 7.5 Sicherung und Rückgängig

- Je Löschvorgang ein Sicherungsordner `%ProgramData%\BinBack\Backups\<Zeitstempel>_<Programm>\`
  mit Manifest (JSON: was, woher, Einstufung).
- Registry: Export jedes Schlüssels als `.reg` vor dem Löschen.
- Dateien/Ordner (Auftraggeber, 2026-12-09: *eigener Sicherungsordner*, kein Papierkorb): werden vor dem
  Löschen als ZIP in den Sicherungsordner gepackt, Pfade und Attribute im Manifest. Vorher Platzprüfung auf dem
  Ziellaufwerk; ab 2 GB Sicherungsgröße Nachfrage. Gesperrte Dateien, die nicht gelesen werden können, sind als
  „ohne Sicherung“ markiert und brauchen eine eigene Bestätigung. Keine Option „endgültig ohne Sicherung“.
- Dienste: Konfiguration (Name, ImagePath, Starttyp, Abhängigkeiten) ins Manifest; geplante Aufgaben: XML-Export.
- Ansicht „Verlauf“: Liste der Vorgänge mit „Rückgängig“ (Registry importieren, Aufgaben/Dienste neu anlegen,
  Dateien aus dem ZIP an den Originalort zurück; vorhandene Dateien werden nicht überschrieben, sondern gemeldet). Sicherungen älter als 30 Tage werden beim Start angeboten zu löschen.
- Ein Text-Protokoll aller Aktionen (`%ProgramData%\BinBack\Logs\`), lesbar und mit Zeitstempel.

### 7.6 Oberfläche

```
┌──────────────────────────────────────────────────────────────────────┐
│ BinBack                                          (Mica-Hintergrund)│
├──────────────┬───────────────────────────────────────────────────────┤
│ ▣ Programme  │ 🔍 Suchen…                [Systemeinträge ☐]  [⟳]     │
│ ▣ Store-Apps │ ┌───┬──────────────────┬────────────┬───────┬───────┐ │
│ ▣ Verlauf    │ │   │ Name             │ Hersteller │ Größe │ Datum │ │
│              │ │ ▪ │ Dell Update      │ Dell Inc.  │ 54 MB │ 2025… │ │
│              │ │ ⚠ │ Altes Tool       │ Foo GmbH   │   –   │ 2021… │ │
│              │ └───┴──────────────────┴────────────┴───────┴───────┘ │
│              │ Details: Version 5.5.0 · MSI · 64-Bit · C:\Program…   │
│ ⚙ Einstell.  │          [Deinstallieren]  [Erzwungen entfernen]      │
└──────────────┴───────────────────────────────────────────────────────┘
```

Navigation links (WPF-UI NavigationView), Hell/Dunkel folgt Windows, Mica-Hintergrund, Dialoge als
ContentDialog. Restsuche-Ergebnis als eigene Seite mit gruppierter Liste und Häkchen.

## 8. Teststrategie

- Erkennungs- und Einstufungslogik gegen abstrahierte Registry/Dateisystem-Schnittstellen mit Unit-Tests
  (Fixtures: typische Einträge MSI, NSIS, Inno Setup, InstallShield, defekt).
- Echte Lösch-Tests nur in **Windows Sandbox** (in Windows 11 Pro enthalten) mit Testinstallern
  (selbst gebaut: MSI per WiX, NSIS, Inno Setup), nie auf dem Arbeits-PC.
- Schutzregeln als eigene Testgruppe: Jede geschützte Wurzel muss abgelehnt werden.

## 9. Dem Entwickler überlassen

Projekt-/Ordnerstruktur, MVVM-Umsetzung (z. B. CommunityToolkit.Mvvm), Abhängigkeitsinjektion,
Icon-Extraktion, Ähnlichkeitsmaß für Namensabgleich, Details der Fortschrittsanzeige, Logging-Bibliothek.

## 10. Entscheidungen des Entwicklers (nach Gegenprüfung, vom Auftraggeber überprüfbar)

1. Erfolgskriterium einer Deinstallation ist allein „Uninstall-Eintrag ist weg“; Exit-Codes nur Zusatzinfo.
2. Installationsordner-Bestimmung nach den Regeln in §7.3; Herstellerordner nie als „Sicher“.
3. Kein Besitz-Übernehmen / keine ACL-Änderung in v1; gesperrte Funde werden nur angezeigt.
4. Treiber-Dienste, `PATH`, `SharedDLLs`, Dateizuordnungen: in v1 nur Hinweis, kein Löschen/Ändern.
5. Erzwungenes Entfernen von MSI: erst MSI-API (`MsiConfigureProductEx` ABSENT), dann Registry; `LocalPackage`-MSI
   ist einzige erlaubte Datei unter `%WINDIR%`.
6. Bundles: verkettete MSIs über `Installer\Dependencies` auflösen und mit anbieten.
7. Store-Apps: v1 entfernt nur für den Benutzer; Bereitstellung für neue Benutzer
   (`Remove-AppxProvisionedPackage`) bleibt unangetastet.
8. Restsuche durchsucht das Profil des angemeldeten Benutzers (`HKU\<SID>`, `HKU\<SID>_Classes`, sein AppData),
   nicht alle Profile.

## 11. Offene Entscheidungen des Auftraggebers

– keine –

Entschieden: Name zunächst „Win11Cleaner“, am 2026-12-10 vor der ersten Veröffentlichung in **BinBack** umbenannt
(Microsofts Markenrichtlinien untersagen Microsoft-Marken und deren Abwandlungen in fremden Produktnamen); Projektordner
Desktop\Win11Cleaner; Lizenz GPL-3.0; .NET-10-SDK-Installation freigegeben (beides 2026-12-09).
