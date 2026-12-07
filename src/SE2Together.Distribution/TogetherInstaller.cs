using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;

namespace SE2Together.Distribution;

public sealed record InstallOperationResult(
    bool Success,
    string Message,
    LocalInstallRecord? Record);

/// <summary>
/// Transactional installer, repairer, and uninstaller for Space Engineers 2 Together.
/// Preserves together_config.json, game saves, and any inactive legacy mods (SE2Coop4P).
/// </summary>
public static class TogetherInstaller
{
    public const string MutexName = @"Local\SE2Together_InstallUpdate_Mutex";
    public const string InstallRecordFileName = "together_install.json";
    public const string ConfigFileName = "together_config.json";
    public const string ShortcutName = "Space Engineers 2 Together.lnk";

    public static string GetDefaultLauncherDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "SE2Together", "Launcher");
    }

    public static string GetPluginDirectory(string game2Dir) =>
        Path.Combine(game2Dir, "Plugins", "SE2Together");

    public static LocalInstallRecord? TryLoadInstallRecord(string game2Dir)
    {
        string recordPath = Path.Combine(GetPluginDirectory(game2Dir), InstallRecordFileName);
        if (!File.Exists(recordPath))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<LocalInstallRecord>(File.ReadAllText(recordPath), ReleaseManifest.JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static bool IsGameRunningForDirectory(string game2Dir)
    {
        try
        {
            string fullGameDir = Path.GetFullPath(game2Dir).TrimEnd(Path.DirectorySeparatorChar);
            foreach (Process proc in Process.GetProcessesByName("SpaceEngineers2"))
            {
                try
                {
                    string? exe = proc.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(exe))
                    {
                        string? procDir = Path.GetDirectoryName(exe)?.TrimEnd(Path.DirectorySeparatorChar);
                        if (string.Equals(procDir, fullGameDir, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
                catch
                {
                    // Process may have exited or denied access; ignore.
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            // Ignore enumeration failure.
        }
        return false;
    }

    public static InstallOperationResult InstallOrUpdateFromZip(
        string zipPath,
        string game2Dir,
        string launcherDir,
        ReleaseManifest? manifest = null,
        string? installedVersionOverride = null,
        string? channelOverride = null,
        string? updateManifestUrl = null,
        bool createShortcuts = true,
        bool allowSelfLauncherOverwrite = true)
    {
        if (!SteamGameLocator.TryValidateGame2Directory(game2Dir, "Zielprüfung", out GameInstallationCandidate? game) || game is null)
        {
            return new InstallOperationResult(false, $"Ungültiges Space-Engineers-2-Verzeichnis: '{game2Dir}'.", null);
        }

        if (IsGameRunningForDirectory(game2Dir))
        {
            return new InstallOperationResult(false, "Space Engineers 2 läuft noch. Bitte zuerst das Spiel schließen.", null);
        }

        PackageValidationResult validation = PackageValidator.ValidateZipFile(zipPath, manifest);
        if (!validation.IsValid)
        {
            return new InstallOperationResult(false, $"Paketprüfung fehlgeschlagen: {validation.Error}", null);
        }

        using Mutex mutex = new(false, MutexName);
        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(5));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                return new InstallOperationResult(false, "Ein anderer Installations- oder Updatevorgang läuft bereits.", null);
            }

            string pluginDir = GetPluginDirectory(game2Dir);
            string tempExtractDir = Path.Combine(Path.GetTempPath(), "SE2Together_Stage_" + Guid.NewGuid().ToString("N"));
            string backupPluginDir = Path.Combine(Path.GetTempPath(), "SE2Together_BackupPlugin_" + Guid.NewGuid().ToString("N"));
            string backupLauncherDir = Path.Combine(Path.GetTempPath(), "SE2Together_BackupLauncher_" + Guid.NewGuid().ToString("N"));

            List<string> replacedFiles = new();
            List<(string Target, string Backup)> backups = new();

            try
            {
                Directory.CreateDirectory(tempExtractDir);
                ZipFile.ExtractToDirectory(zipPath, tempExtractDir, overwriteFiles: true);

                string stagedPluginDir = Path.Combine(tempExtractDir, "SE2Together");
                string stagedLauncherDir = Path.Combine(tempExtractDir, "Launcher");

                Directory.CreateDirectory(pluginDir);
                List<string> ownedPluginFiles = new();

                // Transactionally swap plugin files while preserving together_config.json.
                foreach (string srcFile in Directory.GetFiles(stagedPluginDir, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(stagedPluginDir, srcFile);
                    if (string.Equals(rel, ConfigFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string dstFile = Path.Combine(pluginDir, rel);
                    SwapFileWithBackup(srcFile, dstFile, backupPluginDir, rel, backups, replacedFiles);
                    ownedPluginFiles.Add(rel);
                }

                // Transactionally swap launcher files if present in package and allowed.
                string launcherExePath = Path.Combine(launcherDir, "SE2Together.Launcher.exe");
                if (Directory.Exists(stagedLauncherDir))
                {
                    if (!allowSelfLauncherOverwrite)
                    {
                        throw new IOException("Launcher-Update erfordert den externen Updatehelfer.");
                    }

                    Directory.CreateDirectory(launcherDir);
                    foreach (string srcFile in Directory.GetFiles(stagedLauncherDir, "*", SearchOption.AllDirectories))
                    {
                        string rel = Path.GetRelativePath(stagedLauncherDir, srcFile);
                        string dstFile = Path.Combine(launcherDir, rel);
                        SwapFileWithBackup(srcFile, dstFile, backupLauncherDir, rel, backups, replacedFiles);
                    }
                }

                string version = manifest?.Version ?? installedVersionOverride ?? "0.1.0-alpha.4";
                string asmVersion = manifest?.AssemblyVersion ?? "0.1.0.4";
                string channel = manifest?.Channel ?? channelOverride ?? (SemVerVersion.TryParse(version, out SemVerVersion sv) && sv.IsPreRelease ? "alpha" : "stable");

                LocalInstallRecord? existing = TryLoadInstallRecord(game2Dir);
                string resolvedManifestUrl = updateManifestUrl ?? existing?.UpdateManifestUrl ?? string.Empty;

                LocalInstallRecord record = new()
                {
                    ProductName = ReleaseManifest.ExpectedProductName,
                    ProductId = ReleaseManifest.ExpectedProductId,
                    InstalledVersion = version,
                    AssemblyVersion = asmVersion,
                    Channel = channel,
                    Game2Dir = game.Game2Dir,
                    PluginDir = pluginDir,
                    LauncherDir = launcherDir,
                    LauncherExePath = File.Exists(launcherExePath) ? launcherExePath : (existing?.LauncherExePath ?? string.Empty),
                    UpdateManifestUrl = resolvedManifestUrl,
                    OwnedPluginFiles = ownedPluginFiles,
                    InstalledAtUtc = DateTimeOffset.UtcNow
                };

                string recordPath = Path.Combine(pluginDir, InstallRecordFileName);
                File.WriteAllText(recordPath, JsonSerializer.Serialize(record, ReleaseManifest.JsonOptions));

                if (createShortcuts && OperatingSystem.IsWindows() && File.Exists(record.LauncherExePath))
                {
                    TryCreateShortcuts(record.LauncherExePath, launcherDir);
                }

                return new InstallOperationResult(true, $"Space Engineers 2 Together v{version} erfolgreich installiert.", record);
            }
            catch (Exception ex)
            {
                RollbackBackups(backups, replacedFiles);
                return new InstallOperationResult(false, $"Installation fehlgeschlagen (Rollback durchgeführt): {ex.Message}", null);
            }
            finally
            {
                TryDeleteDirectory(tempExtractDir);
                TryDeleteDirectory(backupPluginDir);
                TryDeleteDirectory(backupLauncherDir);
            }
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    public static InstallOperationResult Uninstall(string game2Dir, string? launcherDirOverride = null, bool removeShortcuts = true)
    {
        if (IsGameRunningForDirectory(game2Dir))
        {
            return new InstallOperationResult(false, "Space Engineers 2 läuft noch. Bitte zuerst das Spiel schließen.", null);
        }

        using Mutex mutex = new(false, MutexName);
        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(5));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                return new InstallOperationResult(false, "Ein anderer Installations- oder Updatevorgang läuft bereits.", null);
            }

            LocalInstallRecord? record = TryLoadInstallRecord(game2Dir);
            string pluginDir = GetPluginDirectory(game2Dir);
            string launcherDir = launcherDirOverride ?? record?.LauncherDir ?? GetDefaultLauncherDirectory();

            // Remove only Together-owned files; preserve together_config.json if user wants, or remove Together folder if only owned files remain.
            if (Directory.Exists(pluginDir))
            {
                if (record?.OwnedPluginFiles is { Count: > 0 })
                {
                    foreach (string rel in record.OwnedPluginFiles)
                    {
                        string path = Path.Combine(pluginDir, rel);
                        if (File.Exists(path)) File.Delete(path);
                    }
                }

                foreach (string knownFile in new[] { "SE2Together.dll", "SE2Together.pdb", "Start-SE2Together.bat", "SE2Together.log", InstallRecordFileName })
                {
                    string path = Path.Combine(pluginDir, knownFile);
                    if (File.Exists(path)) File.Delete(path);
                }

                // If directory is now empty, remove it. (together_config.json may remain if desired, or if empty remove dir.)
                if (Directory.GetFiles(pluginDir, "*", SearchOption.AllDirectories).Length == 0)
                {
                    TryDeleteDirectory(pluginDir);
                }
            }

            if (Directory.Exists(launcherDir))
            {
                TryDeleteDirectory(launcherDir);
            }

            if (removeShortcuts && OperatingSystem.IsWindows())
            {
                TryRemoveShortcuts();
            }

            return new InstallOperationResult(true, "Space Engineers 2 Together wurde sauber deinstalliert (Konfiguration und Alt-Mods blieben erhalten).", null);
        }
        catch (Exception ex)
        {
            return new InstallOperationResult(false, $"Deinstallation fehlgeschlagen: {ex.Message}", null);
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    private static void SwapFileWithBackup(
        string srcFile,
        string dstFile,
        string backupRoot,
        string relPath,
        List<(string Target, string Backup)> backups,
        List<string> replacedFiles)
    {
        string? dstParent = Path.GetDirectoryName(dstFile);
        if (!string.IsNullOrEmpty(dstParent))
        {
            Directory.CreateDirectory(dstParent);
        }

        if (File.Exists(dstFile))
        {
            string backupFile = Path.Combine(backupRoot, relPath);
            string? backupParent = Path.GetDirectoryName(backupFile);
            if (!string.IsNullOrEmpty(backupParent))
            {
                Directory.CreateDirectory(backupParent);
            }
            File.Copy(dstFile, backupFile, overwrite: true);
            backups.Add((dstFile, backupFile));
        }

        File.Copy(srcFile, dstFile, overwrite: true);
        replacedFiles.Add(dstFile);
    }

    private static void RollbackBackups(List<(string Target, string Backup)> backups, List<string> replacedFiles)
    {
        HashSet<string> backedUpTargets = new(backups.Select(b => b.Target), StringComparer.OrdinalIgnoreCase);
        foreach (string created in replacedFiles)
        {
            if (!backedUpTargets.Contains(created))
            {
                try { if (File.Exists(created)) File.Delete(created); } catch { }
            }
        }

        foreach ((string target, string backup) in backups)
        {
            try
            {
                if (File.Exists(backup))
                {
                    File.Copy(backup, target, overwrite: true);
                }
            }
            catch
            {
                // Best-effort rollback.
            }
        }
    }

    [SupportedOSPlatform("windows")]
    public static void TryCreateShortcuts(string targetExePath, string workingDir)
    {
        string desktopLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), ShortcutName);
        string startMenuDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "Space Engineers 2 Together");
        string startMenuLink = Path.Combine(startMenuDir, ShortcutName);

        CreateShortcutCom(desktopLink, targetExePath, workingDir, "Space Engineers 2 Together Launcher");
        Directory.CreateDirectory(startMenuDir);
        CreateShortcutCom(startMenuLink, targetExePath, workingDir, "Space Engineers 2 Together Launcher");
    }

    [SupportedOSPlatform("windows")]
    public static void TryRemoveShortcuts()
    {
        try
        {
            string desktopLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), ShortcutName);
            if (File.Exists(desktopLink)) File.Delete(desktopLink);

            string startMenuDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "Space Engineers 2 Together");
            if (Directory.Exists(startMenuDir)) TryDeleteDirectory(startMenuDir);
        }
        catch
        {
            // Ignore shortcut cleanup errors.
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CreateShortcutCom(string shortcutPath, string targetPath, string workingDir, string description)
    {
        try
        {
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell is null) return;
            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            shortcut.TargetPath = targetPath;
            shortcut.WorkingDirectory = workingDir;
            shortcut.Description = description;
            shortcut.Save();
        }
        catch
        {
            // Non-fatal if WScript.Shell is unavailable.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
