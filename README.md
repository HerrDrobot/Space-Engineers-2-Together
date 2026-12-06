# Space Engineers 2 Together

Eigenständige Koop-Mod für Space Engineers 2 (Ziel: Host + bis zu 3 Clients = 4 Spieler).

## Kennungen
- **Anzeigename:** Space Engineers 2 Together
- **Assembly:** `SE2Together.dll` (Namespace `SE2Together`)
- **Pluginverzeichnis:** `Game2\Plugins\SE2Together`
- **Konfiguration:** `together_config.json`
- **Logdatei:** `SE2Together.log`
- **Paketpräfix:** `SE2Together-`
- **Kandidatenversion:** `0.1.0-alpha.2` (AssemblyVersion `0.1.0.2`)

## Paketstruktur & Startanweisung
Das Stage-ZIP enthält bereits den Unterordner `SE2Together\`:
- `SE2Together\SE2Together.dll`
- `SE2Together\SE2Together.pdb`
- `SE2Together\Start-SE2Together.bat`

**Installation (nach Freigabe):**
1. Das ZIP direkt nach `F:\SteamLibrary\steamapps\common\SpaceEngineers2\Game2\Plugins\` entpacken (nicht noch einmal in einen zusätzlichen `SE2Together`-Unterordner).
2. Resultierender DLL-Pfad: `F:\SteamLibrary\steamapps\common\SpaceEngineers2\Game2\Plugins\SE2Together\SE2Together.dll`
3. Ein vorhandener inaktiver Altordner `Game2\Plugins\SE2Coop4P` muss nicht gelöscht oder verschoben werden, solange er nicht über `-plugins:` geladen wird.

**Getrennter Teststart (ausschließlich SE2Together):**
```text
SpaceEngineers2.exe -plugins:Game2\Plugins\SE2Together\SE2Together.dll
```
Alternativ `Game2\Plugins\SE2Together\Start-SE2Together.bat` ausführen. Bestehende Steam-Startoptionen und alte Verknüpfungen bleiben unberührt.

## Build & StageOnly-Kandidat
```powershell
.\scripts\Stage-Candidate.ps1
```
Der Spielpfad kann über die Umgebungsvariable `SE2_GAME_DIR` oder `-p:SE2GameDir="..."` überschrieben werden (Standard: `F:\SteamLibrary\steamapps\common\SpaceEngineers2\Game2`).
