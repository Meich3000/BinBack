Erste Version von BinBack – portabler Uninstaller für Windows 11 ohne Werbung und ohne Telemetrie.
*First release of BinBack – portable uninstaller for Windows 11, no ads, no telemetry. English below.*

![BinBack](https://raw.githubusercontent.com/Meich3000/BinBack/main/docs/screenshots/programs-dark.png)

### Neu

- Programmliste: Win32/MSI (64/32 Bit, Maschine und Benutzer) und Store-Apps, Suche, Details mit allen Registry-Werten
- Defekte Einträge und verkettete MSI-Pakete (Burn-Bundles) werden erkannt
- Deinstallieren über msiexec, Hersteller-Deinstaller oder Store, optional still und mit Wiederherstellungspunkt
- Restsuche: Dateien, Registry, Dienste, Aufgaben, Verknüpfungen, COM/MSI – eingestuft und begründet
- Erzwungen entfernen für defekte oder halb deinstallierte Programme
- Gefundene Reste werden vor dem Löschen gesichert und lassen sich über den Verlauf wiederherstellen
  (nicht gesichert: was der Hersteller-Deinstaller bzw. msiexec selbst entfernt)
- Windows-11-Oberfläche, hell/dunkel, Deutsch/Englisch

### Download

`BinBack.exe` – eine Datei, keine Installation, Windows 11 x64, startet mit Administratorrechten.
Prüfsumme: siehe `BinBack.exe.sha256`. Die EXE ist **unsigniert**; SmartScreen warnt beim ersten Start
(„Weitere Informationen“ → „Trotzdem ausführen“).

### Bekannte Einschränkungen

- Restsuche nur im Profil des angemeldeten Benutzers (umgeleitete Ordner wie OneDrive nicht gesondert)
- Store-Apps nur für den angemeldeten Benutzer
- Junctions werden beim Rückgängig als Verzeichnis-Symlink wiederhergestellt

Alle Details: [CHANGELOG](https://github.com/Meich3000/BinBack/blob/main/CHANGELOG.md)

---

**English:** program list (Win32/MSI, Store apps) with details, broken-entry and bundle detection, uninstall via
msiexec / vendor uninstaller / Store, leftover scan with rated findings, force removal, leftovers backed up before deletion
and restorable from the history, Windows 11 UI (light/dark, German/English). Single unsigned x64 EXE, no setup, requires administrator
rights; SmartScreen warns on first start. Checksum in `BinBack.exe.sha256`.
