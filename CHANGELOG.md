# Changelog

Alle nennenswerten Änderungen an BinBack. Format angelehnt an [Keep a Changelog](https://keepachangelog.com/de/1.1.0/),
Versionen nach [Semantic Versioning](https://semver.org/lang/de/).

## [1.0.0] – 2026-12-10

Erste Version.

### Hinzugefügt

- **Programmliste** für Windows 11 x64: klassische Win32-/MSI-Programme (64 und 32 Bit, maschinenweit und des
  angemeldeten Benutzers) und Store-Apps; Suche, Sortierung, Symbole, Detailbereich mit allen Registry-Werten,
  „Installationsordner öffnen“ und „In Regedit öffnen“; Systemeinträge umschaltbar.
- **Kennzeichnung defekter Einträge** (Deinstaller fehlt, MSI nicht installiert oder zwischengespeichertes Paket fehlt).
- **Burn-/Bundle-Erkennung**: verkettete MSI-Pakete werden über `Installer\Dependencies` aufgelöst und angezeigt.
- **Deinstallation** über msiexec, Hersteller-Deinstaller oder Paketverwaltung (Store), optional still; Warten auf
  alle Prozesse des Deinstallers (Job-Objekt) mit „Nicht mehr warten“; Erfolg nur, wenn der Uninstall-Eintrag weg ist;
  Neustart-Hinweis bei 3010/1641 oder vorgemerkten Dateien.
- **Restsuche** nach der Deinstallation: Dateien und Ordner, Registry, Dienste, geplante Aufgaben, Verknüpfungen,
  COM-Registrierungen, MSI-Registrierung; Einstufung Sicher / Wahrscheinlich / Unsicher mit Begründung.
- **Erzwungen entfernen** für defekte oder unvollständig deinstallierte Programme: Prozesse und Dienste stoppen,
  MSI über die Windows-Installer-API entfernen, verkettete MSIs mit anbieten, gesperrte Dateien beim Neustart löschen.
- **Sicherung der Reste vor dem Löschen** in `%ProgramData%\BinBack\Backups` (Registry als `.reg`, Dateien als ZIP,
  Dienste und Aufgaben) mit Nachfrage ab 2 GB; **Verlauf mit Rückgängig**; alte Sicherungen (> 30 Tage) werden beim
  Start zum Löschen angeboten.
- **Optionaler Wiederherstellungspunkt** vor der Deinstallation mit Prüfung, ob wirklich ein neuer Punkt angelegt wurde.
- **Aktionsprotokoll** in `%ProgramData%\BinBack\Logs` (30 Tage Aufbewahrung).
- **Einstellungen**: Wiederherstellungspunkt, still deinstallieren als Vorgabe.
- **Oberfläche** im Windows-11-Stil (WPF-UI, Mica, hell/dunkel nach System), Deutsch und Englisch nach Windows-Sprache.
- **Portable Single-File-EXE** (self-contained, x64, komprimiert), startet immer mit Administratorrechten.

### Sicherheit

- Harte Schutzregeln für Windows, Programm-/Daten-/Profilwurzeln und gemeinsam genutzte Registry-Container – auch über
  Junctions und symbolische Links hinweg; Funde anderer installierter Programme werden nie angeboten.
- Kein Besitz-Übernehmen, keine ACL-Änderung; Treiberdienste, `PATH`, `SharedDLLs` und Dateizuordnungen nur als Hinweis.
- Eigener Datenordner mit Besitzer Administratoren und geschützter DACL; untergeschobene Ordner/Sicherungen werden
  abgelehnt.
- Wiederherstellen und Löschen über gepinnte Handles ohne Folgen von Reparse-Points.
- Umgebungsvariablen nur aus dem Systemblock; Deinstaller ohne Shell; Pro-Benutzer-Deinstaller laufen de-eleviert –
  auch msiexec für Pro-Benutzer-MSIs, beim Deinstallieren wie beim erzwungenen Entfernen.
- Keine Werbung, keine Telemetrie, keine Netzwerkzugriffe.
- Pro-Benutzer-Uninstall-Einträge (HKCU/HKU) lösen keine MSI-Aktionen auf Maschinenprodukte aus: Produktcodes zählen
  nur, wenn das MSI im Benutzerkontext registriert ist.
- Pro-Benutzer-Installationsordner gelten nur im Profil des angemeldeten Benutzers als verlässlich.
- Funde, deren Ordnerkette sich seit der Suche geändert hat (z. B. neue Junction), werden weder gesichert noch gelöscht.
- Ohne `InstallLocation` gilt ein Installationsordner nur als verlässlich, wenn Symbol- und Deinstallerpfad
  übereinstimmen; ein einzelnes Signal ergibt höchstens „Unsicher“, widersprüchliche Pfade gar keinen Ordner.
- Registry-Funde (Schlüssel, Werte, Dienste) werden nur gelöscht, solange sie genau der Sicherung entsprechen;
  was seitdem hinzukam oder sich änderte, bleibt stehen.
- „Rückgängig“ stellt keine Dateien wieder her, die Windows beim nächsten Start löschen würde (vorgemerkte
  Neustart-Löschungen); das geht erst nach dem Neustart.

### Bekannte Einschränkungen

- Unsigniert (SmartScreen-Warnung beim ersten Start).
- Restsuche nur im Profil des angemeldeten Benutzers; umgeleitete Benutzerordner (z. B. OneDrive) werden nicht
  gesondert durchsucht.
- Junctions werden beim Rückgängig als Verzeichnis-Symlink wiederhergestellt.
- Store-Apps werden nur für den angemeldeten Benutzer entfernt, Bereitstellungen bleiben unangetastet.
- „Erzwungen entfernen“ steht in der Liste nur für defekte Einträge; sonst erst nach fehlgeschlagener Deinstallation.
