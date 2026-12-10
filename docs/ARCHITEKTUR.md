# BinBack – Architektur

Stand: 2026-12-10 · Version 1.0.0 (unveröffentlicht) · Verbindliche Anforderungen: [Spezifikation](specs/2026-12-09-uninstaller-design.md)

<a id="inhalt"></a>
## Inhalt

1. [Zweck](#zweck)
2. [Aufbau: Projekte und Schichten](#aufbau)
3. [Hauptkomponenten (Core)](#core)
4. [Oberfläche (App)](#app)
5. [Abläufe](#ablaeufe)
6. [Datenablage `%ProgramData%\BinBack`](#datenablage)
7. [Sicherheitsmodell](#sicherheit)
8. [Abhängigkeiten](#abhaengigkeiten)
9. [Build, Test, Publish](#build)
10. [Nutzung](#nutzung)

<a id="zweck"></a>
## 1. Zweck

BinBack ist ein portabler Uninstaller für Windows 11 x64 (eine EXE, läuft immer erhöht). Er listet installierte
Programme (Win32/MSI, Store-Apps), startet deren Deinstaller, sucht danach auf Nachfrage Reste in Registry und
Dateisystem und löscht die ausgewählten Funde – immer erst nach Bestätigung und Sicherung, rückgängig machbar.
Für defekte Einträge gibt es „Erzwungen entfernen“. Keine Werbung, keine Telemetrie, kein Netzwerkzugriff.

Leitlinie aus Spec §4 (Anti-Ziele): lieber einen Rest übersehen als etwas Fremdes oder Gemeinsames löschen. Jede
Zweifelsfrage wird deshalb „fail-closed“ entschieden (nicht lesbar = nicht leer, nicht auflösbar = geschützt).

[↑ Inhalt](#inhalt)

<a id="aufbau"></a>
## 2. Aufbau: Projekte und Schichten

| Projekt | Art | Inhalt |
|---|---|---|
| `src/BinBack.Core` | Bibliothek | Fachlogik und Windows-Zugriff: Inventar, Deinstallation, Restsuche, Schutzregeln, Sicherung/Wiederherstellung, Löschen, Protokoll, Einstellungen. Keine WPF-Abhängigkeit. |
| `src/BinBack.App` | WPF-EXE (`BinBack.exe`) | Oberfläche (WPF-UI, MVVM), Kompositionswurzel, Dienst-Adapter („Seams“) zwischen ViewModels und Core. |
| `tests/BinBack.Core.Tests` | xUnit | Unit-Tests gegen Fakes (`IRegistryView`, `IFileSystem` …) und gezielte Windows-Tests (temporäre Ordner, `HKCU\Software\BinBack.Tests\<guid>`). |
| `tests/BinBack.App.Tests` | xUnit | ViewModel- und Ablauf-Tests gegen Fakes der Seams; Ressourcen-Vollständigkeit. |
| `tests/sandbox` | Skripte + Checkliste | Testinstaller, Windows-Sandbox-Konfiguration, Handtest-Checkliste ([CHECKLISTE.md](../tests/sandbox/CHECKLISTE.md)). |

Schichtenregel: App → Core, nie umgekehrt. Alle Windows-Zugriffe des Core liegen hinter Schnittstellen im Namensraum
`BinBack.Core.Platform` (bzw. `Safety`, `Msi`, `Inventory`), damit Entscheidungslogik ohne echtes System testbar
ist. Blockierende Core-Aufrufe laufen nie auf dem UI-Thread (Netzlaufwerke, WMI, SCM).

Gemeinsame Build-Einstellungen in `Directory.Build.props`: `net10.0-windows10.0.19041.0`, x64, Nullable, Warnungen
als Fehler, Version 1.0.0. SDK-Version in `global.json` (10.0.201, `rollForward: latestFeature`).

[↑ Inhalt](#inhalt)

<a id="core"></a>
## 3. Hauptkomponenten (Core)

| Bereich | Wichtigste Typen | Aufgabe |
|---|---|---|
| Modell | `InstalledProgram`, `Leftover`, `Confidence` (Safe/Likely/Unsafe), `LeftoverKind`, `RegArch` | Gemeinsame Datentypen. Registry-Pfade immer mit Hive-Präfix (`HKLM\`, `HKU\` …). |
| Inventar | `ProgramInventory`, `UninstallEntryReader`, `RegistryValueParser`, `WindowsStoreAppSource` | Programmliste aus HKLM (64/32 Bit) und `HKU\<SID>` des angemeldeten Benutzers (nie HKCU), Store-Apps über `PackageManager`; Waisen-Kennzeichnung („defekt“). |
| Sitzung | `SessionUser`, `ISessionUserSource` | Interaktiv angemeldeter Benutzer (eigene Sitzung vor Konsole), SID, Profilpfad; Fremd-Admin-Erkennung per SID-Vergleich. |
| MSI | `MsiGuid`, `IMsiApi`/`WindowsMsiApi`, `MsiRegistrationFinder`, `BundleResolver` | Gepackte GUIDs, Produktzustand/`LocalPackage`, MSI-Registrierungsfunde, Auflösung verketteter MSIs eines Burn-Bundles über `Installer\Dependencies`. |
| Deinstallation | `UninstallCommandBuilder`, `UninstallRunner`, `ExitCodeInterpreter`, `JobObjectProcessRunner` | Befehl je Typ (msiexec aus System32, EXE ohne Shell, Store), Start im Job-Objekt, Warten auf alle Job-Prozesse plus Präsenzprüfung des Uninstall-Eintrags; Benutzer-Deinstaller de-eleviert. |
| Erzwungen | `ForcedRemovalPlanner` | Prozesse/Dienste aus dem Installationsordner stoppen, MSI zuerst per `MsiConfigureProductEx` (ABSENT), dann Restsuche inkl. Uninstall-Eintrag und MSI-Registrierung; nur nicht geteilte Ketten-MSIs. |
| Restsuche | `LeftoverScanner`, `InstallFolderResolver`, `FileLeftoverFinder`, `RegistryLeftoverFinder`, `SystemObjectFinder`, `OtherProgramGuard`, `ScanContext`, `ScanScope` | Bestimmung des Installationsordners (Spec §7.3), Funde in Dateisystem, Registry, Diensten, Aufgaben, Verknüpfungen, COM, MSI; Einstufung; Ausschluss von allem, was anderen Programmen gehört. |
| Schutz | `ProtectionRules`, `PathNormalizer`, `IPathResolver`/`WindowsPathResolver`, `IKnownFolders` | Harte Sperren (Windows, Wurzeln, Container-Schlüssel, Package Cache …) lexikalisch **und** nach Link-Auflösung; Normalisierung nur mit Maschinenvariablen. |
| Sicherung | `BackupService`, `FileBackup`, `RegistryBackup`, `RegFileWriter`/`RegFileReader`, `BackupManifest`, `ZipEntryNames` | Sicherungsordner je Vorgang: `manifest.json`, `.reg`-Exporte, ZIP der Dateien, Dienst-Konfiguration, Aufgaben-XML; Größen-/Platzprüfung (2 GB); Wiederherstellung ohne Überschreiben. |
| Löschen | `LeftoverRemover`, `INativeFileOps`, `IServiceControl`, `ITaskView` | Löscht nur gesicherte Manifest-Einträge, Datei für Datei über gepinnte Handles; Dienste per SCM, Aufgaben per Task Scheduler, Registry per `NtDeleteKey`; gesperrte Dateien per `MoveFileEx` beim Neustart. |
| Wiederherstellung | `IRestoreTarget`/`WindowsRestoreTarget`, `SafePathWalker` | Anlegen per `NtCreateFile` relativ zum gepinnten Elternordner, keine Reparse-Points folgen außer exakt aufgezeichneten. |
| Systemschutz | `RestorePointService`, `ISystemRestore`/`WindowsSystemRestore` | Wiederherstellungspunkt (WMI, Typ APPLICATION_UNINSTALL), prüft danach, ob wirklich ein neuer Punkt existiert (Frequenzgrenze), 3-min-Deckel. |
| Protokoll | `ActionLog` | Tagesdateien `BinBack_yyyy-MM-dd.log`, eine Zeile je Aktion, zeileninjektionsfest, wirft nie; Aufbewahrung 30 Tage. |
| Datenordner | `ISecureFolder`/`WindowsSecureFolder`, `TrustedOwners` | Anlage/Prüfung des eigenen Ordners mit geschützter DACL. |
| Einstellungen | `AppSettings`, `ISettingsStore`/`SettingsStore` | `settings.json` (Wiederherstellungspunkt, Still als Vorgabe); nicht vertrauenswürdig → Standardwerte. |
| Umgebung | `IMachineEnvironment` | System32 über `GetSystemDirectory`, Variablen nur aus dem Systemblock (`ExpandEnvironmentStringsForUserW(NULL)`). |

[↑ Inhalt](#inhalt)

<a id="app"></a>
## 4. Oberfläche (App)

- **Kompositionswurzel** `App.xaml.cs`: Datenordner sichern (`EnsureAppFolders`), DI-Container
  (`Microsoft.Extensions.DependencyInjection`), System-Theme (hell/dunkel live), Hauptfenster, Protokoll-Aufbewahrung,
  Angebot alter Sicherungen beim Start.
- **Seiten** (WPF-UI `NavigationView`, Mica): Programme, Store-Apps (gemeinsame `ProgramListView`), Verlauf,
  Einstellungen; Reste-Seite ohne Menüeintrag. Dialoge als WPF-UI `ContentDialog` (`WpfDialogService`).
- **ViewModels** (CommunityToolkit.Mvvm): `ProgramsViewModel`, `UninstallFlowViewModel` (Deinstallieren/Erzwingen),
  `LeftoversViewModel`, `HistoryViewModel`, `SettingsViewModel`.
- **Seams** (`Services/I*.cs`): `IProgramSource`, `IUninstallService`, `IScanService`, `IBackupService`,
  `IRemovalService`, `IBackupHistory`, `IRestorePointCreator`, `IShellLauncher`, `IIconProvider`, `IDialogService` …
  mit Windows-/Core-Adaptern: `InventoryProgramSource`, `CoreUninstallService`, `CoreScanService`,
  `CoreBackupService`, `CoreRemovalService`, `CoreBackupHistory`, `CoreRestorePointCreator` (alle in
  `Services/CoreFlowServices.cs`, gemeinsame Sitzungsobjekte über `CoreSessionFactory`), `RegistryProgramDetailsSource`,
  `WindowsShellLauncher`, `ShellIconProvider`, `WpfDialogService`, `StoredUninstallSettings`,
  `NavigationViewNavigator`. Jeder Ablauf lädt die Programmliste frisch (R57)
  und liest die Einstellungen einmal.
- **Texte**: `Resources/Strings.resx` (Englisch, neutral) und `Strings.de.resx` (Satellite „de“); Auswahl nach
  Windows-Anzeigesprache, Fallback Englisch.
- **Listen-Konventionen** (`App.xaml`): jede `DataGrid` nimmt den impliziten Stil (Kartenfläche, dezente
  Wechselzeilen) und die Zeilenvorlage `ListRowStyle` (`BasedOn DefaultDataGridRowStyle`). Eigene Zeilenstile immer
  `BasedOn="{StaticResource ListRowStyle}"`, **nie** `BasedOn="{x:Type DataGridRow}"` – das fällt auf den
  WPF-Standardstil zurück (Systemfarben, im Dunkelmodus weiße Zeilen, unlesbar). Die Auswahlmarkierung
  („SelectionPill“) liegt als Overlay am linken Rand der Zellenspalte, nicht in der Auto-Spalte des Zeilenkopfs –
  sonst verbreitert die Auswahl die Spalte und die Zellen springen (M2).
- **Seiten scrollen nicht als Ganzes:** Jede Seite setzt `ScrollViewer.CanContentScroll="False"` auf dem `Page`.
  Sonst packt WPF-UIs `NavigationView` die Seite in einen ScrollViewer unbegrenzter Höhe: die `DataGrid` verliert die
  Virtualisierung und Werkzeugleiste/Schaltflächen scrollen aus dem Bild. Gescrollt wird nur im eigenen
  ScrollViewer bzw. in der Liste der Seite.
- **Textfarbe der Seiten:** Jede Seite setzt `Foreground="{DynamicResource TextFillColorPrimaryBrush}"` auf dem
  `Page`. Die `NavigationView` zeigt Seiten in einem `Frame`; dort erbt eine `Page` die Textfarbe des Fensters nicht,
  sondern nimmt den WPF-Standard (Schwarz). Ohne die Zeile ist jeder Text ohne eigene Farbe im Dunkelmodus schwarz
  auf Dunkelgrau – nur beim Start, ein Theme-Wechsel bei offenem Fenster verdeckt es.
- **Programmliste:** kurze Spalten mit fester Breite, nur Name/Hersteller teilen sich den Rest (`*`, mit
  `MinWidth`). `Auto`-Spalten einer virtualisierten `DataGrid` wachsen beim Scrollen und schieben die Liste über
  den sichtbaren Bereich hinaus (letzte Spalten abgeschnitten). Lange Zellen werden mit „…“ gekürzt, Tooltip zeigt
  den vollen Text. Die Architektur steht in der Detailzeile, nicht in einer eigenen Spalte.
- **Erzwungen entfernen** wird in der Liste nur für defekte Einträge angeboten (`CanForce => IsBroken && !IsBlocked`,
  R63); intakte Programme erst nach fehlgeschlagener Deinstallation über die Rückfrage im Ablauf. Der Tooltip nennt
  den Grund (`ForceBlockedReason`).
- **Render-Test** `tests/BinBack.App.Tests/UiRenderTests.cs` (Kategorie `UiRender`): baut das echte Hauptfenster
  (App-Ressourcen, WPF-UI-Theme, NavigationView) mit Beispieldaten außerhalb des Bildschirms, zeigt jede Seite und
  einen Dialog hell und dunkel, schreibt PNGs nach `tests/ui-renders/` (gitignored) und prüft auf den gerenderten
  Pixeln: Kontrast (Listenköpfe/-zellen und Akzentschaltflächen 4,5:1, auch für zehn Windows-Akzentfarben; übrige
  Texte 3:1; deaktivierte 2:1), Werkzeugleiste sichtbar (Seite scrollt nicht), Auswahl verschiebt keine Zellen,
  Spalten passen (kein abgeschnittener Kopf, keine abgeschnittene kurze Spalte, kein Querscrollen), Liste bleibt
  bei aufgeklappten Details mehrere Zeilen hoch. Wie beim echten Start: Theme zuerst, dann je Theme ein neues
  Fenster in Standardgröße 1200 × 720; die Akzentfarben-Runde (wechselt das Theme am offenen Fenster) kommt zuletzt.
  Das Theme, das nicht dem Windows-Theme entspricht, wird zwangsläufig am offenen Fenster gesetzt – Startfehler
  dieses Themes sieht der Test daher nicht.
  Braucht eine angemeldete Desktop-Sitzung, ca. 30 s; die CI überspringt ihn (siehe 9).
- **Logo/Icon:** Quelle `src/BinBack.App/Assets/logo.svg` (≥ 32 px) und `logo-small.svg` (16–24 px, dickere
  Linien). `python src/BinBack.App/Assets/make_icons.py` erzeugt `app.ico` (10 Größen, EXE- und Fenster-Icon),
  `logo-256.png` (Titelleiste) und `docs/logo.png` (README). Pack-URIs immer mit Assemblynamen
  (`pack://application:,,,/BinBack;component/...`), sonst findet der Render-Test sie nicht.
- **Lizenzen:** `THIRD-PARTY-NOTICES.md`, `licenses/*.txt` und `LICENSE` sind als Ressource in der EXE und unter
  Einstellungen → Über lesbar (`LicenseTexts`); dort auch Copyright, Gewährleistungsausschluss und Markenhinweis
  (GPL-3.0 §5 d). Neue NuGet-Abhängigkeit → Tabelle in `THIRD-PARTY-NOTICES.md` und `LicenseTextsTests` ergänzen.
- **README-Screenshots** (`docs/screenshots/`) stammen aus dem Render-Test: `programs-overview-dark/-light` →
  `programs-dark/-light`, `leftovers-dark`, `dialog-dark` → `confirm-dark`, `history-dark`. Nach UI-Änderungen
  den Render-Test laufen lassen und die Dateien neu kopieren.

[↑ Inhalt](#inhalt)

<a id="ablaeufe"></a>
## 5. Abläufe

```
Programm wählen ─► Bestätigung ─► (Wiederherstellungspunkt) ─► Deinstaller im Job-Objekt ─► Eintrag weg?
                                                                                            │
                         ┌──────────── ja ◄──────────────────────────────────────────────────┤
                         ▼                                                                   nein / defekt
             „Nach Resten suchen?“ ─► Restsuche ─► Reste-Seite ─► Bestätigung ─► Sicherung ─► Löschen
                                                        ▲                                     │
             „Erzwungen entfernen?“ ─► Planer (Stopp, MSI-API, Ketten-MSIs) ┘          Verlauf: Rückgängig
```

- Kennungen (Name, Hersteller, Ordner, ProductCode, `LocalPackage`, Dienste) werden **vor** der Deinstallation
  gesammelt, weil der Uninstall-Eintrag danach fehlt.
- Erfolgskriterium ist allein „Uninstall-Eintrag ist weg“; Exit-Codes nur Zusatzinfo (MSI 0/3010/1641 Erfolg,
  1602 abgebrochen, 1605 kein Erfolg).
- Löschen: Bestätigung → Sicherung (ab 2 GB oder Platzmangel Nachfrage; nicht sicherbare Funde nur mit eigener
  Bestätigung „ohne Sicherung“) → Löschen der gesicherten Einträge → Ergebnis mit Neustart-Hinweis.
- Rückgängig: Registry-Import, Dienste/Aufgaben neu anlegen, Dateien aus dem ZIP; vorhandene Dateien werden gemeldet,
  nie überschrieben.

[↑ Inhalt](#inhalt)

<a id="datenablage"></a>
## 6. Datenablage `%ProgramData%\BinBack`

| Pfad | Inhalt |
|---|---|
| `Backups\<yyyyMMdd-HHmmss>_<Programm>\` | `manifest.json` (was, woher, Einstufung, Attribute, aufgezeichnete Links), `.reg`-Exporte, ZIP der Dateien, Aufgaben-XML |
| `Logs\BinBack_yyyy-MM-dd.log` | Aktionsprotokoll (Zeile `yyyy-MM-dd HH:mm:ss \| Aktion \| Detail`), MSI-Protokolle stiller Deinstallationen |
| `settings.json` | Einstellungen |

Der Ordner wird mit **explizitem Besitzer Administratoren** und geschützter DACL angelegt (nur Administratoren +
SYSTEM, keine Vererbung). Ein vorhandener Ordner wird nur geprüft, nie repariert: Reparse-Point, fremder Besitzer
oder Schreibrecht für andere → keine Sicherungen, Deinstallieren/Erzwingen/Rückgängig gesperrt, Meldung mit Grund.
Grund: Standardbenutzer dürfen unter `%ProgramData%` anlegen; ein untergeschobenes `manifest.json` würde sonst bei
einem erhöhten Rückgängig abgespielt (R38, R41). Sicherungen älter als 30 Tage werden beim Start zum Löschen angeboten.

[↑ Inhalt](#inhalt)

<a id="sicherheit"></a>
## 7. Sicherheitsmodell

Das Tool läuft erhöht und verarbeitet Daten, die Standardbenutzer und beliebige Installer schreiben können
(Registry-Einträge, Pfade, Umgebung, Ordner). Kernregeln (Ledger-Rulings in Klammern):

1. **Nichts ohne Bestätigung und Sicherung.** Keine Option „ohne Sicherung“; Löschen nur für Manifest-Einträge mit
   erfolgreicher Sicherung, sonst eigene Bestätigung (Spec §7.5).
2. **Schutzregeln als harte Sperre** (`ProtectionRules`): Windows-Verzeichnis (einzige Ausnahme exakt die
   `LocalPackage`-MSI), Wurzeln, Container-Schlüssel, `Package Cache`, `WindowsApps`, Profilwurzeln; Prüfung
   lexikalisch **und** auf der per Handle aufgelösten Form; Auflösungsfehler = geschützt (R15–R18). Treiberdienste,
   `PATH`, `SharedDLLs`, Dateizuordnungen nur anzeigen. Kein Besitz-Übernehmen, keine ACL-Änderung; Zugriff
   verweigert = „gesperrt“, nie `MoveFileEx` (R46).
3. **Fremdes bleibt unberührt:** Funde in Ordnern oder mit Zielen anderer installierter Programme (inkl. versteckter
   Einträge, Bundle-Ketten, Link-Aliase) werden ausgeschlossen (R19–R23, R36, R58); nicht lesbare Schlüssel gelten
   nie als leer (R9/R10); Herstellerordner/-schlüssel nur nicht-rekursiv und nur wenn leer.
4. **Gepinnte Handles, keinen Reparse-Points folgen:** Wiederherstellen und Löschen öffnen jede Pfadkomponente
   relativ zum gepinnten Elternhandle (`NtCreateFile`, `FILE_OPEN_REPARSE_POINT`, `OBJ_DONT_REPARSE`), prüfen
   `FinalPath(Kind) = FinalPath(Eltern) + \Name` und folgen einem Link nur, wenn er bei der Sicherung exakt so
   aufgezeichnet wurde; Links werden als Link gelöscht (R40, R42–R44, R47). `MoveFileEx` beim Neustart nur, wenn kein
   Vorfahr für Nicht-Admins beschreibbar ist (R44b). Zip-Slip-Schutz beim Entpacken.
5. **Nur Maschinenvariablen:** Erweiterung von `%…%` ausschließlich aus dem Systemblock; System32 über
   `GetSystemDirectory`; Benutzer-`HKCU\Environment` kann weder msiexec-Pfad noch Restsuche umlenken (R49, R51).
   Pfade fremder Benutzer werden nicht auf den Sitzungsbenutzer expandiert (R22, R37).
6. **Kein Shell-Umweg:** Deinstaller werden ohne `cmd.exe`/Shell gestartet, nur `.exe` (R50); msiexec mit vollem
   System32-Pfad; Explorer/Regedit aus dem Windows-Verzeichnis mit Argumentliste, Pfade mit `,` abgelehnt (R56).
   Native DLLs nur aus System32 (`DefaultDllImportSearchPaths`, R26).
7. **De-elevierte Benutzer-Deinstaller:** Pro-Benutzer-Deinstaller (EXE und, R65, msiexec für Pro-Benutzer-MSIs)
   laufen über das Shell-Token (`CreateProcessWithTokenW`) mit mittlerer Integrität; schlägt das fehl, startet nichts (R48). Maschinen-
   Deinstaller in für Nicht-Admins beschreibbaren Ordnern → Warnung vor dem Start.
8. **Vertrauenswürdige Besitzer:** Eigene Dateien/Ordner werden mit Besitzer Administratoren angelegt; vertraut wird
   nur Administratoren und SYSTEM (`TrustedOwners`, R41) – gilt für Sicherungen und `settings.json`.
9. **Fremd-Admin-Fall:** Läuft das Tool unter einem anderen Konto als der angemeldete Benutzer, sind dessen
   Pro-Benutzer-Programme sichtbar, aber gesperrt (Spec §7.1, R28).
10. **Kein Netzwerk, keine Telemetrie;** Symbole/Ordner auf Netz-/Wechsellaufwerken werden nicht angefasst
    (keine NTLM-Lecks, keine Blockade).
11. **Pro-Benutzer-Einträge steuern keine Maschinen-MSI (C1):** Alles aus HKCU/HKU-Uninstall-Einträgen ist
    benutzerkontrolliert. Ein dort genannter Produktcode zählt nur, wenn das Produkt im Benutzerkontext dieser SID
    registriert ist (`MsiGetProductInfoEx`, USERMANAGED/USERUNMANAGED; `MsiUserContext`). Sonst: Eintrag wie EXE
    behandelt, ein msiexec-Befehl im Eintrag wird nicht ausgeführt (gesperrt), Erzwingen entfernt keine MSI,
    Restsuche sucht keine Maschinen-MSI-Registrierung, keine Ketten-/Bundle-Verknüpfung zu Maschinen-MSIs.
    `LocalPackage` und Zustand kommen aus dem Benutzerkontext (nur lesende Abfragen). R65: auch bestätigte
    Pro-Benutzer-MSIs laufen nie eleviert (Paket-Cache und Custom Actions sind benutzerkontrolliert) – Deinstallieren
    und Erzwingen starten `msiexec /x {Code}` (Erzwingen: `/qn /norestart`) de-eleviert wie unter 7; nie
    `MsiConfigureProductEx`. Geht die De-Elevation nicht, startet nichts; Erzwingen überspringt dann den MSI-Schritt,
    meldet es und räumt Registry/Dateien weiter auf.
12. **Installationsordner pro Benutzer (I1):** Der Ordner eines Pro-Benutzer-Eintrags gilt nur als verlässlich, wenn
    er im Profil des Sitzungsbenutzers liegt; sonst keine „Sicher“-Funde aus diesem Ordner.
13. **Unverändert seit der Suche (I2):** Die Restsuche zeichnet je Datei-/Ordnerfund die Reparse-Vorfahren auf
    (`Leftover.ScanAncestors`). Sicherung und Löschen zeichnen erneut auf; weicht die Kette ab (z. B. Ordner inzwischen
    durch eine Junction ersetzt), wird der Fund weder gesichert noch gelöscht (`backup.changedSinceScan`,
    „geändert seit der Suche – nicht gelöscht“).

[↑ Inhalt](#inhalt)

<a id="abhaengigkeiten"></a>
## 8. Abhängigkeiten

Laufzeit: .NET 10 (self-contained in der EXE), Windows 11 x64. Build: .NET SDK 10.0.201 (`global.json`).

| Paket | Version | Projekt | Zweck | Lizenz |
|---|---|---|---|---|
| WPF-UI | 4.3.0 | App | Fluent-Oberfläche (NavigationView, ContentDialog, Mica) | MIT |
| CommunityToolkit.Mvvm | 8.4.2 | App | MVVM (ObservableObject, RelayCommand) | MIT |
| Microsoft.Extensions.DependencyInjection | 10.0.1 | App | DI-Container | MIT |
| System.IO.Abstractions | 23.1.1 | Core | testbares Dateisystem (`IFileSystem`) | MIT |
| System.Management | 10.0.16 | Core | WMI (Wiederherstellungspunkte) | MIT |
| TaskScheduler | 2.12.2 | Core | Geplante Aufgaben (Lesen, Export/Import, Löschen) | MIT |
| xunit / xunit.runner.visualstudio | 2.9.3 / 3.1.4 | Tests | Testframework | Apache-2.0 |
| Microsoft.NET.Test.Sdk | 17.14.1 | Tests | Testausführung | MIT |
| TestableIO.System.IO.Abstractions.TestingHelpers | 23.1.1 | Tests | `MockFileSystem` | MIT |
| coverlet.collector | 6.0.4 | Tests | Abdeckung | MIT |

`dotnet list package --vulnerable --include-transitive` (2026-12-10): keine anfälligen Pakete. Neuere Hauptversionen
(z. B. System.Management 11, Test-SDK 18, xunit.runner 4) bewusst nicht übernommen.

Windows-APIs (P/Invoke, nur System32): `msi.dll` (MsiQueryProductState, MsiGetProductInfo, MsiGetProductInfoEx, MsiConfigureProductEx),
`ntdll.dll` (NtCreateFile, NtDeleteKey), `kernel32.dll` (Job-Objekte, MoveFileEx, GetFinalPathNameByHandle),
`advapi32.dll` (SCM, Tokens, CreateProcessWithTokenW), `userenv.dll` (ExpandEnvironmentStringsForUser),
`wtsapi32.dll` (Sitzung), Shell (Symbole, Verknüpfungen), WinRT `PackageManager` (Store-Apps).

[↑ Inhalt](#inhalt)

<a id="build"></a>
## 9. Build, Test, Publish

```
dotnet build -c Release
dotnet test -c Release
dotnet publish src/BinBack.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```

- Ergebnis: `publish\BinBack.exe` (self-contained, komprimiert, ~70 MB) plus `.pdb` (nicht ausliefern).
- CI: `.github/workflows/build.yml` (Windows, `permissions: contents: read`) führt die Tests mit
  `--filter "Category!=UiRender&Category!=DesktopSession"` und denselben Publish aus und lädt `publish/` als Artefakt
  hoch. Der Render-Test (siehe 4) und die Kategorie `DesktopSession` (Explorer ohne Adminrechte, WMI-Klasse der
  Systemwiederherstellung, Registry-Typen von Windows 11 — fehlen auf dem Server-Runner) brauchen einen echten
  Windows-11-Desktop und laufen nur lokal: `dotnet test -c Release` (alles) oder einzeln
  `dotnet test -c Release --filter "Category=UiRender"`; Bilder in `tests/ui-renders/` ansehen.
- Tests ohne Admin-Rechte prüfen bei elevierten Pfaden den Ablehnungsfall; einige Erfolgspfade laufen nur aus einer
  Admin-Konsole (z. B. `dotnet test --filter "FullyQualifiedName~De_elevated"`). Echte Deinstallations-/Löschtests nur
  in Windows Sandbox: `tests/sandbox/build-test-installers.ps1` → `tests/sandbox/prepare-sandbox.ps1` →
  [CHECKLISTE.md](../tests/sandbox/CHECKLISTE.md).

[↑ Inhalt](#inhalt)

<a id="nutzung"></a>
## 10. Nutzung

1. `BinBack.exe` starten (UAC bestätigen). Keine Installation nötig.
2. Programm suchen/auswählen → **Deinstallieren** (optional „Still deinstallieren“) oder bei defekten Einträgen
   **Erzwungen entfernen**.
3. Nach erfolgreicher Deinstallation „Nach Resten suchen?“ → Reste-Seite: Funde prüfen (Sicher/Wahrscheinlich
   vorausgewählt) → **Ausgewählte löschen**.
4. **Verlauf**: jeder Löschvorgang lässt sich mit **Rückgängig** wiederherstellen.
5. **Einstellungen**: Wiederherstellungspunkt vor der Deinstallation (Standard aus), still deinstallieren als Vorgabe.

[↑ Inhalt](#inhalt)
