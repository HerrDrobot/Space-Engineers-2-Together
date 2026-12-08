# Space Engineers 2 Together

Eigenständige Koop-Mod für Space Engineers 2 (Ziel: Host + bis zu 3 Clients = 4 Spieler).

## Kennungen
- **Anzeigename:** Space Engineers 2 Together
- **Assembly:** `SE2Together.dll` (Namespace `SE2Together`)
- **Pluginverzeichnis:** `Game2\Plugins\SE2Together`
- **Konfiguration:** `together_config.json`
- **Installationsdatensatz:** `together_install.json`
- **Logdatei:** `SE2Together.log`
- **Paketpräfix:** `SE2Together-`
- **Kandidatenversion:** `0.1.0-alpha.11` (AssemblyVersion `0.1.0.11`, Ziel-Spielbuild: `4.1.1.84`, Kanal: `alpha`)

## Für Spieler / Mitspieler (Ein-Datei-Anleitung)
1. **`SE2Together-Setup-0.1.0-alpha.11.exe`** öffnen.
2. Automatisch erkannten Space-Engineers-2-Ordner (`Game2`) bestätigen (oder bei Bedarf auswählen) und auf **Installieren** klicken.
3. Über die neue Verknüpfung **„Space Engineers 2 Together“** (Desktop / Startmenü) starten und auf **Spielen** klicken.

Vorhandene Altmods (z. B. `SE2Coop4P`), Spielstände und Steam-Startoptionen bleiben unverändert.

## Reparatur bei gescheitertem Update
Falls ein Update durch Dateisperren, Absturz oder Verbindungsabbruch unterbrochen wurde:
1. Laufendes Spiel schließen.
2. **`SE2Together-Setup-0.1.0-alpha.11.exe`** erneut öffnen und auf **Aktualisieren / Reparieren** klicken (Konfiguration `together_config.json` und Spielstände bleiben erhalten).
3. Details bei Problemen stehen im Updater-Log unter `%LocalAppData%\SE2Together\updater.log` bzw. `Game2\Plugins\SE2Together\SE2Together.log`.

## Updatequelle
Aktuell ist noch kein GitHub-Remote / Update-Repository eingerichtet (`updateRepository` ist leer).
- Offline-Erstinstallation und Spielen funktionieren vollständig ohne Internet.
- Online-Updates melden ehrlich „Updatequelle noch nicht eingerichtet“, bis ein eigenes Together-Repository konfiguriert wird.

## Build & StageOnly-Artefakte
```powershell
.\scripts\Stage-Candidate.ps1
```
Erzeugt unter `artifacts\stage\`:
- `SE2Together-0.1.0-alpha.11-stage.zip` (Updatepaket)
- `SE2Together-Setup-0.1.0-alpha.11.exe` (eigenständige Setup-EXE mit eingebettetem Paket & Launcher)
- `SE2Together.Launcher.exe` (eigenständiger Launcher)
- `manifest.candidate.json` (Release- & Prüf-Manifest mit SHA-256-Hashes)
