<img src="docs/logo.png" alt="BinBack-Logo" width="96" align="right">

# BinBack

**Portabler Freeware-Uninstaller für Windows 11 – ohne Werbung, ohne Telemetrie, Open Source (GPL-3.0).**
Entfernt Programme und auf Wunsch auch ihre Reste. Gefundene Reste werden vor dem Löschen gesichert und lassen
sich über den Verlauf wiederherstellen.

[English below](#english)

![Programmliste im dunklen Modus](docs/screenshots/programs-dark.png)

## Funktionen

- **Alle installierten Programme** in einer Liste: klassische Win32- und MSI-Programme (64 und 32 Bit,
  maschinenweit und pro Benutzer) und Store-Apps. Mit Suche, Sortierung, Symbolen und einem Detailbereich mit
  allen Registry-Werten. Von dort öffnen sich Installationsordner und Regedit-Schlüssel mit einem Klick.
- **Defekte Einträge erkennen:** fehlender Deinstaller, nicht mehr installiertes MSI, fehlendes Installationspaket.
- **Bundles verstehen:** verkettete MSI-Pakete von Burn-Installern werden angezeigt und mit angeboten.
- **Deinstallieren** über msiexec, den Deinstaller des Herstellers oder die Paketverwaltung (Store), optional still.
  BinBack wartet auf alle Prozesse des Deinstallers und meldet Erfolg erst, wenn der Eintrag wirklich weg ist.
- **Reste finden:** Dateien und Ordner, Registry, Dienste, geplante Aufgaben, Verknüpfungen, COM- und
  MSI-Registrierungen. Jeder Fund ist eingestuft (Sicher / Wahrscheinlich / Unsicher) und begründet; unsichere
  Funde wählst du nur selbst aus.
- **Erzwungen entfernen** für defekte oder halb deinstallierte Programme: Prozesse und Dienste stoppen, MSI über die
  Windows-Installer-API entfernen, gesperrte Dateien beim Neustart löschen.
- **Sicherung und Rückgängig:** Bevor BinBack Reste löscht, landen Registry (`.reg`), Dateien (ZIP), Dienste und
  Aufgaben in `%ProgramData%\BinBack\Backups`. Der Verlauf stellt sie mit einem Klick wieder her. Nicht gesichert
  wird, was der Deinstaller des Herstellers bzw. `msiexec` selbst entfernt; lässt sich ein Rest nicht vollständig
  sichern, löscht BinBack ihn nur nach ausdrücklicher Bestätigung „ohne Sicherung“.
- **Optionaler Wiederherstellungspunkt** vor jeder Deinstallation.
- **Windows-11-Oberfläche** mit Mica, hell/dunkel nach System, Deutsch und Englisch nach Windows-Sprache.

| Reste prüfen und löschen | Verlauf mit Rückgängig |
|---|---|
| ![Restsuche](docs/screenshots/leftovers-dark.png) | ![Verlauf](docs/screenshots/history-dark.png) |

| Rückfrage vor dem Deinstallieren | Heller Modus |
|---|---|
| ![Bestätigung](docs/screenshots/confirm-dark.png) | ![Programmliste hell](docs/screenshots/programs-light.png) |

*Die Bilder zeigen Beispieldaten.*

## Sicherheit

Ein Uninstaller mit Administratorrechten kann viel kaputt machen. BinBack ist deshalb vorsichtig gebaut:

- Feste Schutzregeln für Windows, Programm-, Daten- und Profilordner und gemeinsam genutzte Registry-Bereiche,
  auch über Junctions und symbolische Links hinweg. Dateien anderer installierter Programme werden nie angeboten.
- Keine Besitzübernahme, keine Rechteänderung. Treiberdienste, `PATH`, `SharedDLLs` und Dateizuordnungen werden
  nur angezeigt, nie gelöscht.
- Löschen und Wiederherstellen über festgehaltene Handles, ohne Reparse-Points zu folgen. Hat sich ein Ordnerpfad
  seit der Suche geändert, wird der Fund weder gesichert noch gelöscht.
- Pro-Benutzer-Deinstaller laufen ohne Administratorrechte. Eigener Datenordner, der nur Administratoren gehört.
- Keine Netzwerkzugriffe. Die Entscheidungen hinter diesen Regeln stehen in
  [docs/ENTSCHEIDUNGEN.md](docs/ENTSCHEIDUNGEN.md).

## Download und Start

1. Unter [Releases](https://github.com/Meich3000/BinBack/releases) die `BinBack.exe` herunterladen.
2. Starten – keine Installation nötig. Das Programm fragt nach Administratorrechten.

Voraussetzung: Windows 11 x64. Die EXE ist **unsigniert**; Windows SmartScreen warnt deshalb beim ersten Start
(„Weitere Informationen“ → „Trotzdem ausführen“). Die SHA-256-Prüfsumme steht beim jeweiligen Release.

## Bekannte Einschränkungen

- Die Restsuche durchsucht nur das Profil des angemeldeten Benutzers; umgeleitete Ordner (z. B. OneDrive) nicht
  gesondert.
- Store-Apps werden nur für den angemeldeten Benutzer entfernt.
- „Erzwungen entfernen“ steht in der Liste nur für defekte Einträge, sonst erst nach einer fehlgeschlagenen
  Deinstallation.

Vollständige Liste: [CHANGELOG.md](CHANGELOG.md).

## Selbst bauen

Voraussetzung: .NET SDK 10.0.201 oder neuer (siehe [global.json](global.json)).

```
dotnet build -c Release
dotnet test -c Release
dotnet publish src/BinBack.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```

Ergebnis: `publish\BinBack.exe` (eine Datei, self-contained, x64).

`dotnet test` enthält den Render-Test `UiRenderTests` (Kategorie `UiRender`, ca. 30 s, braucht eine angemeldete
Desktop-Sitzung). Er rendert jede Seite hell und dunkel nach `tests/ui-renders/` und prüft Kontrast und Layout;
aus diesen Bildern stammen die Screenshots oben. Die CI überspringt ihn (`--filter "Category!=UiRender"`).

Echte Deinstallations- und Löschtests laufen nur in Windows Sandbox: [tests/sandbox/CHECKLISTE.md](tests/sandbox/CHECKLISTE.md).

Weitere Dokumentation: [Architektur](docs/ARCHITEKTUR.md) · [Spezifikation](docs/specs/2026-12-09-uninstaller-design.md)
· [Entscheidungen](docs/ENTSCHEIDUNGEN.md)

## Lizenz

Copyright (C) 2026 Meich3000. BinBack ist freie Software unter der GNU General Public License, Version 3
([LICENSE](LICENSE)). Mitgelieferte Bibliotheken (alle MIT-Lizenz) und ihre Hinweise:
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md); dieselben Texte zeigt das Programm unter Einstellungen → Über.

## Haftungsausschluss

BinBack wird kostenlos und **ohne Gewährleistung** bereitgestellt, soweit gesetzlich zulässig (GPL-3.0,
Abschnitte 15 und 16). Ein Uninstaller greift tief ins System ein: Prüfe die Funde vor dem Löschen und lege bei
Bedarf einen Wiederherstellungspunkt an. BinBack sichert die Reste, die es selbst löscht, ersetzt aber kein Backup.

Windows ist eine Marke der Microsoft-Unternehmensgruppe. BinBack ist ein unabhängiges Projekt und steht in
keiner Verbindung zu Microsoft.

---

## English

**Portable freeware uninstaller for Windows 11 – no ads, no telemetry, open source (GPL-3.0).**
Removes programs and, on request, their leftovers. Leftovers are backed up before they are deleted and can be
restored from the history.

### Features

- **Every installed program** in one list: classic Win32 and MSI programs (64 and 32 bit, per machine and per
  user) and Store apps, with search, sorting, icons and a details pane showing all registry values; opens the install
  folder or the registry key in Regedit with one click.
- **Detects broken entries:** missing uninstaller, MSI no longer installed, cached installer package missing.
- **Understands bundles:** MSI packages chained by Burn installers are shown and offered for removal too.
- **Uninstalls** through msiexec, the vendor's uninstaller or the package manager (Store), optionally silent. Waits for
  every process of the uninstaller and reports success only when the entry is really gone.
- **Finds leftovers:** files and folders, registry, services, scheduled tasks, shortcuts, COM and MSI registrations.
  Each finding is rated (safe / likely / unsure) with a reason; unsure findings are never preselected.
- **Force removal** for broken or half-uninstalled programs: stops processes and services, removes MSIs through the
  Windows Installer API, deletes locked files at the next restart.
- **Backup and undo:** registry (`.reg`), files (ZIP), services and tasks are saved to
  `%ProgramData%\BinBack\Backups` before BinBack deletes leftovers; the history restores them with one click. What
  the vendor's uninstaller or `msiexec` removes itself is not backed up; a leftover that cannot be backed up
  completely is deleted only after an explicit "without backup" confirmation.
- **Optional restore point** before each uninstall.
- **Windows 11 look** with Mica, light/dark following the system, German and English following the Windows language.

The screenshots above show sample data; the UI language follows Windows (here German).

### Safety

- Fixed protection rules for Windows, program, data and profile roots and shared registry containers, also across
  junctions and symbolic links; files of other installed programs are never offered.
- No ownership takeover, no permission changes; driver services, `PATH`, `SharedDLLs` and file associations are shown
  only, never deleted.
- Deletion and restore through pinned handles without following reparse points; a finding whose folder chain changed
  since the scan is neither backed up nor deleted.
- Per-user uninstallers run without administrator rights; own data folder owned by Administrators only.
- No network access.

### Download

Get `BinBack.exe` from [Releases](https://github.com/Meich3000/BinBack/releases) and run it – no setup. It
asks for administrator rights. Requires Windows 11 x64. The EXE is **unsigned**, so SmartScreen warns on first start
("More info" → "Run anyway"). Each release lists the SHA-256 checksum.

### Building

Requires .NET SDK 10.0.201 or later. Same commands as above; output `publish\BinBack.exe`. The render test
(`Category=UiRender`, needs a desktop session) produces the screenshots; CI skips it. Real uninstall tests run only in
Windows Sandbox ([checklist, German](tests/sandbox/CHECKLISTE.md)).

### License

Copyright (C) 2026 Meich3000. Free software under the GNU General Public License v3.0 ([LICENSE](LICENSE)). Bundled
libraries (all MIT) and their notices: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md), also shown in the app under
Settings → About.

### Disclaimer

BinBack is provided free of charge and **without any warranty**, to the extent permitted by law (GPL-3.0,
sections 15 and 16). An uninstaller works deep inside the system: review the findings before deleting and create a
restore point if needed. BinBack backs up the leftovers it deletes itself, but it is no substitute for a backup.

Windows is a trademark of the Microsoft group of companies. BinBack is an independent project, not affiliated
with Microsoft.
