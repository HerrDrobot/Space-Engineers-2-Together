using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace SE2Together.Distribution;

public sealed record LaunchGameResult(bool Success, string Message, int? ProcessId);

/// <summary>
/// Launches Space Engineers 2 exclusively with Space Engineers 2 Together
/// using an explicit working directory and absolute plugin path.
/// </summary>
public static class GameLauncherService
{
    public static string BuildExclusivePluginArgument(string game2Dir)
    {
        string pluginDll = Path.Combine(TogetherInstaller.GetPluginDirectory(game2Dir), "SE2Together.dll");
        return $"-plugins:\"{pluginDll}\"";
    }

    public static LaunchGameResult LaunchGame(string game2Dir)
    {
        if (!SteamGameLocator.TryValidateGame2Directory(game2Dir, "Startprüfung", out GameInstallationCandidate? game) || game is null)
        {
            return new LaunchGameResult(false, $"Space Engineers 2 wurde unter '{game2Dir}' nicht gefunden.", null);
        }

        string pluginDll = Path.Combine(TogetherInstaller.GetPluginDirectory(game.Game2Dir), "SE2Together.dll");
        if (!File.Exists(pluginDll))
        {
            return new LaunchGameResult(false, "SE2Together.dll fehlt. Bitte zuerst reparieren oder neu installieren.", null);
        }

        if (TogetherInstaller.IsGameRunningForDirectory(game.Game2Dir))
        {
            return new LaunchGameResult(false, "Space Engineers 2 läuft bereits. Es wird keine zweite Instanz gestartet.", null);
        }

        string args = BuildExclusivePluginArgument(game.Game2Dir);
        ProcessStartInfo psi = new()
        {
            FileName = game.GameExePath,
            Arguments = args,
            WorkingDirectory = game.Game2Dir,
            UseShellExecute = false
        };

        try
        {
            Process? proc = Process.Start(psi);
            if (proc is null)
            {
                return new LaunchGameResult(false, "SpaceEngineers2.exe konnte nicht gestartet werden.", null);
            }

            return new LaunchGameResult(true, "Space Engineers 2 Together wird gestartet...", proc.Id);
        }
        catch (Exception ex)
        {
            return new LaunchGameResult(false, $"Spielstart fehlgeschlagen: {ex.Message}", null);
        }
    }
}

public static class ExternalUpdateHelper
{
    public const string ApplyUpdateFlag = "--apply-update";

    public static bool TrySpawnExternalApply(
        string launcherExePath,
        int waitForPid,
        string stagedZipPath,
        string game2Dir,
        string launcherDir,
        ReleaseManifest manifest,
        string restartTarget)
    {
        if (!File.Exists(launcherExePath) || !File.Exists(stagedZipPath))
        {
            return false;
        }

        string tempHelper = Path.Combine(Path.GetTempPath(), $"SE2Together_Updater_{Guid.NewGuid():N}.exe");
        string tempManifest = Path.Combine(Path.GetTempPath(), $"SE2Together_Manifest_{Guid.NewGuid():N}.json");

        File.Copy(launcherExePath, tempHelper, overwrite: true);
        File.WriteAllText(tempManifest, JsonSerializer.Serialize(manifest, ReleaseManifest.JsonOptions));

        string args = string.Join(" ",
            ApplyUpdateFlag,
            waitForPid.ToString(),
            Quote(stagedZipPath),
            Quote(game2Dir),
            Quote(launcherDir),
            Quote(tempManifest),
            Quote(restartTarget));

        ProcessStartInfo psi = new()
        {
            FileName = tempHelper,
            Arguments = args,
            WorkingDirectory = Path.GetTempPath(),
            UseShellExecute = false
        };

        return Process.Start(psi) is not null;
    }

    public static int RunApplyUpdateWorker(string[] args)
    {
        // Expected: --apply-update <pid> <zipPath> <game2Dir> <launcherDir> <manifestPath> <restartTarget>
        if (args.Length < 7)
        {
            return 2;
        }

        int waitPid = int.TryParse(args[1], out int parsed) ? parsed : 0;
        string zipPath = args[2];
        string game2Dir = args[3];
        string launcherDir = args[4];
        string manifestPath = args[5];
        string restartTarget = args[6];

        if (waitPid > 0)
        {
            try
            {
                using Process proc = Process.GetProcessById(waitPid);
                proc.WaitForExit(30000);
            }
            catch
            {
                // Process already exited.
            }
        }

        // Brief grace delay for Windows file handle release after process exit.
        System.Threading.Thread.Sleep(500);

        ReleaseManifest? manifest = null;
        if (File.Exists(manifestPath))
        {
            try
            {
                manifest = JsonSerializer.Deserialize<ReleaseManifest>(File.ReadAllText(manifestPath), ReleaseManifest.JsonOptions);
            }
            catch { }
        }

        InstallOperationResult result = TogetherInstaller.InstallOrUpdateFromZip(
            zipPath,
            game2Dir,
            launcherDir,
            manifest: manifest,
            createShortcuts: true,
            allowSelfLauncherOverwrite: true);

        try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
        try { if (File.Exists(manifestPath)) File.Delete(manifestPath); } catch { }

        if (!result.Success)
        {
            return 1;
        }

        if (string.Equals(restartTarget, "game", StringComparison.OrdinalIgnoreCase))
        {
            GameLauncherService.LaunchGame(game2Dir);
        }
        else if (string.Equals(restartTarget, "launcher", StringComparison.OrdinalIgnoreCase))
        {
            string launcherExe = Path.Combine(launcherDir, "SE2Together.Launcher.exe");
            if (File.Exists(launcherExe))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = launcherExe,
                    WorkingDirectory = launcherDir,
                    UseShellExecute = false
                });
            }
        }

        return 0;
    }

    private static string Quote(string value) => $"\"{value.TrimEnd('\\')}\"";
}
