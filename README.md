# Space Engineers 2 Together

Eigenständige Koop-Mod für Space Engineers 2 (Ziel: Host + bis zu 3 Clients = 4 Spieler).

## Kennungen
- **Anzeigename:** Space Engineers 2 Together
- **Assembly:** `SE2Together.dll` (Namespace `SE2Together`)
- **Pluginverzeichnis:** `Game2\Plugins\SE2Together`
- **Konfiguration:** `together_config.json`
- **Logdatei:** `SE2Together.log`
- **Paketpräfix:** `SE2Together-`
- **Kandidatenversion:** `0.1.0-alpha.4` (AssemblyVersion `0.1.0.4`, Kanal: `alpha`)

## Für Spieler / Mitspieler (Ohne Ordnerarbeit)
1. **`SE2Together-Setup-0.1.0-alpha.4.exe`** öffnen.
2. Automatisch erkannten Space-Engineers-2-Ordner (`Game2`) prüfen (oder bei Bedarf auswählen) und auf **Installieren** klicken.
3. Über die neue Verknüpfung **„Space Engineers 2 Together“** (Desktop / Startmenü) starten und auf **Spielen** klicken.

Vorhandene Altmods (z. B. `SE2Coop4P`), Spielstände und Steam-Startoptionen bleiben unverändert.

## Updatequelle
Aktuell ist noch kein GitHub-Remote / Update-Repository eingerichtet (`updateRepository` ist leer).
- Offline-Erstinstallation und Spielen funktionieren vollständig ohne Internet.
- Online-Updates melden ehrlich „Updatequelle noch nicht eingerichtet“, bis ein eigenes Together-Repository konfiguriert wird.

## Build & StageOnly-Artefakte
```powershell
.\scripts\Stage-Candidate.ps1
```
Erzeugt unter `artifacts\stage\`:
- `SE2Together-0.1.0-alpha.4-stage.zip` (Updatepaket)
- `SE2Together-Setup-0.1.0-alpha.4.exe` (eigenständige Setup-EXE mit eingebettetem Paket & Launcher)
- `SE2Together.Launcher.exe` (eigenständiger Launcher)
- `manifest.candidate.json` (Release- & Prüf-Manifest mit SHA-256-Hashes)
