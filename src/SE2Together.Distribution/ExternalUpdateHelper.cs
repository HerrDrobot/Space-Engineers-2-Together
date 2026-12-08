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

    public static string GetDefaultUpdaterLogPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "SE2Together", "updater.log");
    }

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

    public static int RunApplyUpdateWorker(
        string[] args,
        int waitTimeoutMs = 30000,
        string? logPathOverride = null,
        bool createShortcuts = true)
    {
        string logPath = logPathOverride ?? GetDefaultUpdaterLogPath();
        // Expected: --apply-update <pid> <zipPath> <game2Dir> <launcherDir> <manifestPath> <restartTarget>
        if (args.Length < 7)
        {
            WriteUpdaterLog(logPath, "ERROR: Zu wenige Argumente für --apply-update.");
            return 2;
        }

        int waitPid = int.TryParse(args[1], out int parsed) ? parsed : 0;
        string zipPath = args[2];
        string game2Dir = args[3];
        string launcherDir = args[4];
        string manifestPath = args[5];
        string restartTarget = args[6];

        WriteUpdaterLog(logPath, $"Start --apply-update: WaitPid={waitPid}, Game2={game2Dir}, Restart={restartTarget}");

        if (waitPid > 0)
        {
            try
            {
                using Process proc = Process.GetProcessById(waitPid);
                if (!proc.WaitForExit(waitTimeoutMs))
                {
                    WriteUpdaterLog(logPath, $"ABORT: Prozess {waitPid} hat sich nicht innerhalb von {waitTimeoutMs} ms beendet.");
                    return 3;
                }
            }
            catch (ArgumentException)
            {
                // Process already exited before WaitForExit.
            }
            catch (Exception ex)
            {
                WriteUpdaterLog(logPath, $"ABORT: Fehler beim Warten auf Prozess {waitPid}: {ex.Message}");
                return 3;
            }
        }

        // Also ensure no SE2Together.Launcher process from launcherDir is still running.
        if (!WaitForDirectoryProcessesToExit("SE2Together.Launcher", launcherDir, waitTimeoutMs))
        {
            WriteUpdaterLog(logPath, $"ABORT: SE2Together.Launcher in '{launcherDir}' läuft noch.");
            return 4;
        }

        // Brief grace delay for Windows file handle release after process exit.
        System.Threading.Thread.Sleep(300);

        if (!File.Exists(manifestPath))
        {
            WriteUpdaterLog(logPath, $"ABORT: Manifestdatei '{manifestPath}' fehlt.");
            return 5;
        }

        ReleaseManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ReleaseManifest>(File.ReadAllText(manifestPath), ReleaseManifest.JsonOptions);
        }
        catch (Exception ex)
        {
            WriteUpdaterLog(logPath, $"ABORT: Manifest konnte nicht gelesen werden: {ex.Message}");
            return 5;
        }

        string manifestErr = "Manifest war leer.";
        if (manifest is null || !manifest.IsValid(out manifestErr))
        {
            WriteUpdaterLog(logPath, $"ABORT: Ungültiges Manifest: {manifestErr}");
            return 5;
        }

        InstallOperationResult result = TogetherInstaller.InstallOrUpdateFromZip(
            zipPath,
            game2Dir,
            launcherDir,
            manifest: manifest,
            createShortcuts: createShortcuts,
            allowSelfLauncherOverwrite: true);

        if (!result.Success)
        {
            WriteUpdaterLog(logPath, $"INSTALL FAILED: {result.Message}");
            return 1;
        }

        // Clean up temporary staged files only after confirmed install success
        try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
        try { if (File.Exists(manifestPath)) File.Delete(manifestPath); } catch { }

        if (string.Equals(restartTarget, "game", StringComparison.OrdinalIgnoreCase))
        {
            LaunchGameResult launch = GameLauncherService.LaunchGame(game2Dir);
            if (!launch.Success)
            {
                WriteUpdaterLog(logPath, $"RESTART FAILED (game): {launch.Message}");
                return 6;
            }
            WriteUpdaterLog(logPath, $"SUCCESS: Update {manifest.Version} installiert und Spiel neu gestartet (PID={launch.ProcessId}).");
        }
        else if (string.Equals(restartTarget, "launcher", StringComparison.OrdinalIgnoreCase))
        {
            string launcherExe = Path.Combine(launcherDir, "SE2Together.Launcher.exe");
            if (!File.Exists(launcherExe))
            {
                WriteUpdaterLog(logPath, $"RESTART FAILED (launcher): '{launcherExe}' fehlt. Installation war erfolgreich.");
                return 6;
            }

            try
            {
                Process? restarted = Process.Start(new ProcessStartInfo
                {
                    FileName = launcherExe,
                    WorkingDirectory = launcherDir,
                    UseShellExecute = false
                });
                if (restarted is null)
                {
                    WriteUpdaterLog(logPath, "RESTART FAILED (launcher): Prozess konnte nicht gestartet werden. Installation war erfolgreich.");
                    return 6;
                }
                WriteUpdaterLog(logPath, $"SUCCESS: Update {manifest.Version} installiert und Launcher neu gestartet (PID={restarted.Id}).");
            }
            catch (Exception ex)
            {
                WriteUpdaterLog(logPath, $"RESTART FAILED (launcher): {ex.Message}. Installation war erfolgreich.");
                return 6;
            }
        }
        else
        {
            WriteUpdaterLog(logPath, $"SUCCESS: Update {manifest.Version} installiert (ohne Neustart).");
        }

        return 0;
    }

    private static bool WaitForDirectoryProcessesToExit(string processName, string directory, int timeoutMs)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return true;
        }

        string fullDir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
        int currentPid = Environment.ProcessId;

        foreach (Process proc in Process.GetProcessesByName(processName))
        {
            try
            {
                if (proc.Id == currentPid)
                {
                    continue;
                }

                string? exe = proc.MainModule?.FileName;
                string? procDir = string.IsNullOrEmpty(exe)
                    ? null
                    : Path.GetDirectoryName(exe)?.TrimEnd(Path.DirectorySeparatorChar);

                if (string.Equals(procDir, fullDir, StringComparison.OrdinalIgnoreCase))
                {
                    if (!proc.WaitForExit(timeoutMs))
                    {
                        return false;
                    }
                }
            }
            catch
            {
                // Ignore inaccessible or already exited process.
            }
            finally
            {
                proc.Dispose();
            }
        }
        return true;
    }

    private static void WriteUpdaterLog(string logPath, string line)
    {
        try
        {
            string? dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.AppendAllText(logPath, $"{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss.fff} {line}{Environment.NewLine}");
        }
        catch
        {
            // Never throw from updater logger.
        }
    }

    private static string Quote(string value) => $"\"{value.TrimEnd('\\')}\"";
}
