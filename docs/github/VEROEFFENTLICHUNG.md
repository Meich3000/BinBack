# Veröffentlichung auf GitHub – Checkliste

Alles hier ist vorbereitet, aber **noch nicht ausgeführt**. Ziel-Repo: `Meich3000/BinBack` (öffentlich).

## Repo-Angaben

**Beschreibung (About):**

> Portabler Freeware-Uninstaller für Windows 11 – Programme und Reste entfernen, mit Sicherung und Rückgängig. Keine Werbung, keine Telemetrie.

**Topics:** `uninstaller` `windows-11` `wpf` `dotnet` `csharp` `wpf-ui` `cleaner` `leftovers` `freeware` `portable`

**Social Preview** (Settings → General → Social preview, nur im Browser möglich): `docs/github/social-preview.png`
(1280 × 640).

## Vor dem Veröffentlichen

1. Sandbox-Test nach [tests/sandbox/CHECKLISTE.md](../../tests/sandbox/CHECKLISTE.md) – oder Release zunächst als
   Vorabversion (`--prerelease`, siehe unten).
2. Entscheiden: volle Git-Historie oder ein einzelner Startcommit (siehe „Historie“).
3. In [CHANGELOG.md](../../CHANGELOG.md) „unveröffentlicht“ durch das Datum ersetzen und committen.

## Historie

Der aktuelle Stand enthält keine privaten Angaben mehr. **Ältere Commits** enthalten noch den Vornamen als
Beispielbenutzer in Tests (`C:\Users\<Vorname>`), den Rechnernamen des Entwicklungs-PCs und den alten Projektnamen
„Win11Cleaner“ (vor der Umbenennung wegen Microsofts Markenrichtlinien). Commit-Autor ist überall
die noreply-Adresse von GitHub.

- **Volle Historie:** einfach `main` pushen.
- **Ein Startcommit** (Historie bleibt nur lokal):

  ```powershell
  git checkout --orphan veroeffentlichung
  git commit -m "BinBack 1.0.0"
  ```

  (`git checkout --orphan` behält alle Dateien im Index; `git switch --orphan` würde sie leeren.)

  Danach in den Befehlen unten `veroeffentlichung:main` statt `main` pushen.

## Befehle (PowerShell, im Projektordner)

```powershell
gh repo create Meich3000/BinBack --public --source . --remote origin --description "Portabler Freeware-Uninstaller für Windows 11 – Programme und Reste entfernen, mit Sicherung und Rückgängig. Keine Werbung, keine Telemetrie."
```

```powershell
gh repo edit Meich3000/BinBack --add-topic uninstaller,windows-11,wpf,dotnet,csharp,wpf-ui,cleaner,leftovers,freeware,portable
```

```powershell
git push -u origin main
```

EXE aus genau diesem Stand bauen und Prüfsumme schreiben:

```powershell
dotnet publish src/BinBack.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```

```powershell
"$((Get-FileHash publish\BinBack.exe -Algorithm SHA256).Hash.ToLower())  BinBack.exe" | Set-Content -Encoding ascii publish\BinBack.exe.sha256
```

Tag und Release (für eine Vorabversion `--prerelease` anhängen):

```powershell
git tag -a v1.0.0 -m "BinBack 1.0.0"
```

```powershell
git push origin v1.0.0
```

```powershell
gh release create v1.0.0 publish\BinBack.exe publish\BinBack.exe.sha256 --title "BinBack 1.0.0" --notes-file docs\github\RELEASE-v1.0.0.md
```

## Danach

- Die GitHub-Action `build` läuft bei jedem Push auf `main` (Tests ohne Render-Test, Publish als Artefakt).
- Im Release prüfen: Bild in den Release-Notes lädt (zeigt auf `main`), Prüfsumme stimmt mit der hochgeladenen EXE.
