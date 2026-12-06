# Space Engineers 2 Together

Eigenständige Koop-Mod für Space Engineers 2 (Ziel: Host + bis zu 3 Clients = 4 Spieler).

## Kennungen
- **Anzeigename:** Space Engineers 2 Together
- **Assembly:** `SE2Together.dll` (Namespace `SE2Together`)
- **Pluginverzeichnis:** `Game2\Plugins\SE2Together`
- **Konfiguration:** `together_config.json`
- **Logdatei:** `SE2Together.log`
- **Paketpräfix:** `SE2Together-`
- **Kandidatenversion:** `0.1.0-alpha.1` (AssemblyVersion `0.1.0.1`)

## Build & StageOnly-Kandidat
```powershell
.\scripts\Stage-Candidate.ps1
```
Der Spielpfad kann über die Umgebungsvariable `SE2_GAME_DIR` oder `-p:SE2GameDir="..."` überschrieben werden (Standard: `F:\SteamLibrary\steamapps\common\SpaceEngineers2\Game2`).
