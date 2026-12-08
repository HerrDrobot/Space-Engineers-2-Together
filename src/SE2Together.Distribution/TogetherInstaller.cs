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
    LocalInstallRecord? Record,
    string? RetainedBackupPath = null);

/// <summary>
/// Transactional installer, repairer, and root-bound uninstaller for Space Engineers 2 Together.
/// Preserves together_config.json, game saves, foreign files, and inactive legacy mods (SE2Coop4P).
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

    public static bool TryResolveSafeChildPath(string rootDir, string relativePath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        if (Path.IsPathRooted(relativePath) ||
            relativePath.Contains("..", StringComparison.Ordinal) ||
            relativePath.Contains(':'))
        {
            return false;
        }

        string normalizedRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string candidate = Path.GetFullPath(Path.Combine(normalizedRoot, relativePath));

        if (!candidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        fullPath = candidate;
        return true;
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
        ReleaseManifest manifest,
        string? updateManifestUrl = null,
        bool createShortcuts = true,
        bool allowSelfLauncherOverwrite = true,
        bool allowDowngrade = false,
        Action<int>? onFileSwappedTestHook = null,
        Action<string>? onRollbackTargetTestHook = null,
        Action? onAfterRecordWriteTestHook = null)
    {
        if (!SteamGameLocator.TryValidateGame2Directory(game2Dir, "Zielprüfung", out GameInstallationCandidate? game) || game is null)
        {
            return new InstallOperationResult(false, $"Ungültiges Space-Engineers-2-Verzeichnis: '{game2Dir}'.", null);
        }

        if (IsGameRunningForDirectory(game2Dir))
        {
            return new InstallOperationResult(false, "Space Engineers 2 läuft noch. Bitte zuerst das Spiel schließen.", null);
        }

        PackageValidationResult validation = PackageValidator.ValidateZipFile(zipPath, manifest, game.GameBuildVersion);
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

            string pluginDir = GetPluginDirectory(game.Game2Dir);
            string recordPath = Path.Combine(pluginDir, InstallRecordFileName);
            string tempExtractDir = Path.Combine(Path.GetTempPath(), "SE2Together_Stage_" + Guid.NewGuid().ToString("N"));
            string backupRootDir = Path.Combine(Path.GetTempPath(), "SE2Together_Backup_" + Guid.NewGuid().ToString("N"));

            List<string> createdTargets = new();
            List<(string Target, string Backup)> backups = new();
            List<string> pendingTempFiles = new();
            int swapCount = 0;

            try
            {
                Directory.CreateDirectory(tempExtractDir);
                Directory.CreateDirectory(backupRootDir);
                ZipFile.ExtractToDirectory(zipPath, tempExtractDir, overwriteFiles: true);

                string stagedPluginDir = Path.Combine(tempExtractDir, "SE2Together");
                string stagedLauncherDir = Path.Combine(tempExtractDir, "Launcher");

                Directory.CreateDirectory(pluginDir);
                LocalInstallRecord? existing = TryLoadInstallRecord(game.Game2Dir);

                if (!allowDowngrade &&
                    existing is not null &&
                    SemVerVersion.TryParse(existing.InstalledVersion, out SemVerVersion installedSv) &&
                    SemVerVersion.TryParse(manifest.Version, out SemVerVersion incomingSv) &&
                    incomingSv < installedSv)
                {
                    return new InstallOperationResult(
                        false,
                        $"Downgrade abgelehnt: Installierte Version ({existing.InstalledVersion}) ist neuer als das Paket ({manifest.Version}).",
                        null);
                }

                // Plan new owned files
                List<string> newOwnedPluginFiles = new();
                List<(string Src, string Dst, string BackupKey)> plannedSwaps = new();

                foreach (string srcFile in Directory.GetFiles(stagedPluginDir, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(stagedPluginDir, srcFile);
                    if (string.Equals(rel, ConfigFileName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(rel, InstallRecordFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (!TryResolveSafeChildPath(pluginDir, rel, out string dstFile))
                    {
                        throw new InvalidOperationException($"Ungültiger Plugin-Zielpfad: '{rel}'.");
                    }
                    plannedSwaps.Add((srcFile, dstFile, Path.Combine("plugin", rel)));
                    newOwnedPluginFiles.Add(rel);
                }

                List<string> newOwnedLauncherFiles = new();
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
                        if (!TryResolveSafeChildPath(launcherDir, rel, out string dstFile))
                        {
                            throw new InvalidOperationException($"Ungültiger Launcher-Zielpfad: '{rel}'.");
                        }
                        plannedSwaps.Add((srcFile, dstFile, Path.Combine("launcher", rel)));
                        newOwnedLauncherFiles.Add(rel);
                    }
                }
                else if (existing?.OwnedLauncherFiles is { Count: > 0 })
                {
                    newOwnedLauncherFiles.AddRange(existing.OwnedLauncherFiles);
                }

                // Determine obsolete owned files to remove transactionally
                List<(string Target, string BackupKey)> plannedRemovals = new();
                if (existing is not null)
                {
                    HashSet<string> newPluginSet = new(newOwnedPluginFiles, StringComparer.OrdinalIgnoreCase);
                    foreach (string oldRel in existing.OwnedPluginFiles)
                    {
                        if (!newPluginSet.Contains(oldRel) &&
                            !string.Equals(oldRel, ConfigFileName, StringComparison.OrdinalIgnoreCase) &&
                            TryResolveSafeChildPath(pluginDir, oldRel, out string oldFull) &&
                            File.Exists(oldFull))
                        {
                            plannedRemovals.Add((oldFull, Path.Combine("removed_plugin", oldRel)));
                        }
                    }

                    if (Directory.Exists(stagedLauncherDir))
                    {
                        HashSet<string> newLauncherSet = new(newOwnedLauncherFiles, StringComparer.OrdinalIgnoreCase);
                        foreach (string oldRel in existing.OwnedLauncherFiles)
                        {
                            if (!newLauncherSet.Contains(oldRel) &&
                                TryResolveSafeChildPath(launcherDir, oldRel, out string oldFull) &&
                                File.Exists(oldFull))
                            {
                                plannedRemovals.Add((oldFull, Path.Combine("removed_launcher", oldRel)));
                            }
                        }
                    }
                }

                // Back up existing together_install.json first as part of the same transaction
                if (File.Exists(recordPath))
                {
                    string recordBackup = Path.Combine(backupRootDir, InstallRecordFileName);
                    File.Copy(recordPath, recordBackup, overwrite: true);
                    backups.Add((recordPath, recordBackup));
                }

                // Execute planned swaps
                foreach ((string src, string dst, string backupKey) in plannedSwaps)
                {
                    SwapFileWithBackup(src, dst, backupRootDir, backupKey, backups, createdTargets, pendingTempFiles);
                    swapCount++;
                    onFileSwappedTestHook?.Invoke(swapCount);
                }

                // Execute planned removals of obsolete owned files
                foreach ((string target, string backupKey) in plannedRemovals)
                {
                    string backupFile = Path.Combine(backupRootDir, backupKey);
                    string? backupParent = Path.GetDirectoryName(backupFile);
                    if (!string.IsNullOrEmpty(backupParent)) Directory.CreateDirectory(backupParent);
                    File.Copy(target, backupFile, overwrite: true);
                    backups.Add((target, backupFile));
                    File.Delete(target);
                }

                // Atomically write together_install.json on the same volume
                string launcherExePath = Path.Combine(launcherDir, "SE2Together.Launcher.exe");
                string resolvedManifestUrl = updateManifestUrl ?? existing?.UpdateManifestUrl ?? string.Empty;

                LocalInstallRecord record = new()
                {
                    ProductName = ReleaseManifest.ExpectedProductName,
                    ProductId = ReleaseManifest.ExpectedProductId,
                    InstalledVersion = manifest.Version,
                    AssemblyVersion = manifest.AssemblyVersion,
                    Channel = manifest.Channel,
                    Game2Dir = game.Game2Dir,
                    PluginDir = pluginDir,
                    LauncherDir = launcherDir,
                    LauncherExePath = File.Exists(launcherExePath) ? launcherExePath : (existing?.LauncherExePath ?? string.Empty),
                    UpdateManifestUrl = resolvedManifestUrl,
                    OwnedPluginFiles = newOwnedPluginFiles,
                    OwnedLauncherFiles = newOwnedLauncherFiles,
                    InstalledAtUtc = DateTimeOffset.UtcNow
                };

                string tempRecordPath = Path.Combine(pluginDir, $".{InstallRecordFileName}.{Guid.NewGuid():N}.tmp");
                pendingTempFiles.Add(tempRecordPath);
                File.WriteAllText(tempRecordPath, JsonSerializer.Serialize(record, ReleaseManifest.JsonOptions));
                if (!File.Exists(recordPath))
                {
                    createdTargets.Add(recordPath);
                }
                File.Move(tempRecordPath, recordPath, overwrite: true);
                pendingTempFiles.Remove(tempRecordPath);

                onAfterRecordWriteTestHook?.Invoke();

                if (createShortcuts && OperatingSystem.IsWindows() && File.Exists(record.LauncherExePath))
                {
                    TryCreateShortcuts(record.LauncherExePath, launcherDir);
                }

                TryDeleteDirectory(backupRootDir);
                return new InstallOperationResult(true, $"Space Engineers 2 Together v{manifest.Version} erfolgreich installiert.", record);
            }
            catch (Exception ex)
            {
                RollbackResult rb = RollbackBackups(backups, createdTargets, onRollbackTargetTestHook);
                if (rb.Complete)
                {
                    TryDeleteDirectory(backupRootDir);
                    return new InstallOperationResult(false,
                        $"Installation fehlgeschlagen (Rollback vollständig durchgeführt): {ex.Message}", null);
                }

                return new InstallOperationResult(false,
                    $"Installation fehlgeschlagen ({ex.Message}). Rollback unvollständig für: {string.Join(", ", rb.FailedTargets)}. Sicherung behalten unter: {backupRootDir}",
                    null,
                    RetainedBackupPath: backupRootDir);
            }
            finally
            {
                foreach (string tmpFile in pendingTempFiles)
                {
                    try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
                }
                TryDeleteDirectory(tempExtractDir);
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

            string fullGame2Dir = Path.GetFullPath(game2Dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string pluginDir = GetPluginDirectory(fullGame2Dir);
            string fullPluginDir = Path.GetFullPath(pluginDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            LocalInstallRecord? record = TryLoadInstallRecord(fullGame2Dir);
            string authoritativeLauncherDir = Path.GetFullPath(launcherDirOverride ?? GetDefaultLauncherDirectory())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // 1) Validate record, installation roots, and explicit safe deletion list BEFORE deleting anything!
            List<string> filesToDelete = new();

            if (record is not null)
            {
                if (!string.Equals(record.ProductId, ReleaseManifest.ExpectedProductId, StringComparison.Ordinal))
                {
                    return new InstallOperationResult(false, $"Ungültige Produktkennung im Installationsdatensatz ('{record.ProductId}'); Deinstallation abgebrochen.", null);
                }

                if (!string.IsNullOrWhiteSpace(record.Game2Dir) &&
                    !string.Equals(Path.GetFullPath(record.Game2Dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), fullGame2Dir, StringComparison.OrdinalIgnoreCase))
                {
                    return new InstallOperationResult(false, $"Installationsdatensatz gehört zu einem anderen Spielverzeichnis ('{record.Game2Dir}'); Deinstallation abgebrochen.", null);
                }

                if (!string.IsNullOrWhiteSpace(record.PluginDir) &&
                    !string.Equals(Path.GetFullPath(record.PluginDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), fullPluginDir, StringComparison.OrdinalIgnoreCase))
                {
                    return new InstallOperationResult(false, $"Installationsdatensatz verweist auf ein fremdes Pluginverzeichnis ('{record.PluginDir}'); Deinstallation abgebrochen.", null);
                }

                if (!string.IsNullOrWhiteSpace(record.LauncherDir) &&
                    !string.Equals(Path.GetFullPath(record.LauncherDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), authoritativeLauncherDir, StringComparison.OrdinalIgnoreCase))
                {
                    return new InstallOperationResult(false, $"Installationsdatensatz verweist auf eine unzulässige Launcherwurzel ('{record.LauncherDir}'); Deinstallation abgebrochen.", null);
                }

                foreach (string rel in record.OwnedPluginFiles)
                {
                    if (string.Equals(rel, ConfigFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (!TryResolveSafeChildPath(fullPluginDir, rel, out string safePath))
                    {
                        return new InstallOperationResult(false, $"Ungültiger Plugin-Dateipfad im Installationsdatensatz ('{rel}'); Deinstallation abgebrochen.", null);
                    }
                    filesToDelete.Add(safePath);
                }

                foreach (string rel in record.OwnedLauncherFiles)
                {
                    if (!TryResolveSafeChildPath(authoritativeLauncherDir, rel, out string safePath))
                    {
                        return new InstallOperationResult(false, $"Ungültiger Launcher-Dateipfad im Installationsdatensatz ('{rel}'); Deinstallation abgebrochen.", null);
                    }
                    filesToDelete.Add(safePath);
                }
            }

            // Always include known core Together-owned files inside their validated roots
            foreach (string knownPluginFile in new[] { "SE2Together.dll", "SE2Together.Distribution.dll", "SE2Together.pdb", "Start-SE2Together.bat", "SE2Together.log", InstallRecordFileName })
            {
                if (TryResolveSafeChildPath(fullPluginDir, knownPluginFile, out string safePath))
                {
                    filesToDelete.Add(safePath);
                }
            }

            if (TryResolveSafeChildPath(authoritativeLauncherDir, "SE2Together.Launcher.exe", out string launcherExe))
            {
                filesToDelete.Add(launcherExe);
            }

            // 2) Execute deletions and track any failures
            List<string> deleteErrors = new();
            foreach (string path in filesToDelete.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!File.Exists(path))
                {
                    continue;
                }

                try
                {
                    File.Delete(path);
                }
                catch (Exception ex)
                {
                    deleteErrors.Add($"{path}: {ex.Message}");
                }
            }

            // Remove directories ONLY if completely empty (never delete foreign files or subfolders)
            DeleteDirectoryIfEmpty(fullPluginDir);
            DeleteDirectoryIfEmpty(authoritativeLauncherDir);

            if (removeShortcuts && OperatingSystem.IsWindows())
            {
                TryRemoveShortcuts();
            }

            if (deleteErrors.Count > 0)
            {
                return new InstallOperationResult(false,
                    $"Deinstallation unvollständig; folgende Dateien konnten nicht entfernt werden: {string.Join("; ", deleteErrors)}",
                    null);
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
        string backupKey,
        List<(string Target, string Backup)> backups,
        List<string> createdTargets,
        List<string> pendingTempFiles)
    {
        string? dstParent = Path.GetDirectoryName(dstFile);
        if (!string.IsNullOrEmpty(dstParent))
        {
            Directory.CreateDirectory(dstParent);
        }

        if (File.Exists(dstFile))
        {
            string backupFile = Path.Combine(backupRoot, backupKey);
            string? backupParent = Path.GetDirectoryName(backupFile);
            if (!string.IsNullOrEmpty(backupParent))
            {
                Directory.CreateDirectory(backupParent);
            }
            File.Copy(dstFile, backupFile, overwrite: true);
            backups.Add((dstFile, backupFile));
        }
        else
        {
            createdTargets.Add(dstFile);
        }

        string tempDst = Path.Combine(dstParent ?? Path.GetTempPath(), $".{Path.GetFileName(dstFile)}.{Guid.NewGuid():N}.tmp");
        pendingTempFiles.Add(tempDst);
        File.Copy(srcFile, tempDst, overwrite: true);
        File.Move(tempDst, dstFile, overwrite: true);
        pendingTempFiles.Remove(tempDst);
    }

    private sealed record RollbackResult(bool Complete, IReadOnlyList<string> FailedTargets);

    private static RollbackResult RollbackBackups(
        List<(string Target, string Backup)> backups,
        List<string> createdTargets,
        Action<string>? onRollbackTargetTestHook)
    {
        List<string> failed = new();
        HashSet<string> backedUpTargets = new(backups.Select(b => b.Target), StringComparer.OrdinalIgnoreCase);

        foreach (string created in createdTargets)
        {
            if (!backedUpTargets.Contains(created))
            {
                try
                {
                    if (File.Exists(created)) File.Delete(created);
                }
                catch
                {
                    failed.Add(created);
                }
            }
        }

        foreach ((string target, string backup) in backups)
        {
            try
            {
                onRollbackTargetTestHook?.Invoke(target);
                if (File.Exists(backup))
                {
                    string? parent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    File.Copy(backup, target, overwrite: true);
                }
            }
            catch
            {
                failed.Add(target);
            }
        }

        return new RollbackResult(failed.Count == 0, failed);
    }

    private static void DeleteDirectoryIfEmpty(string dirPath)
    {
        try
        {
            if (Directory.Exists(dirPath) &&
                Directory.GetFileSystemEntries(dirPath, "*", SearchOption.AllDirectories).Length == 0)
            {
                Directory.Delete(dirPath, recursive: true);
            }
        }
        catch
        {
            // Ignore non-empty or locked dir cleanup.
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
