using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SE2Together.Distribution;

public sealed record GameInstallationCandidate(
    string Game2Dir,
    string GameExePath,
    string GameBuildVersion,
    bool HasTogetherInstalled,
    bool HasLegacyCoopFolder,
    string SourceDescription);

/// <summary>
/// Discovers Steam and Space Engineers 2 (Game2) installations across all Steam library folders.
/// </summary>
public static class SteamGameLocator
{
    private static readonly Regex LibraryPathRegex = new(
        "\"path\"\\s+\"([^\"]+)\"",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static IReadOnlyList<GameInstallationCandidate> DiscoverInstallations(IEnumerable<string>? additionalSteamRoots = null)
    {
        HashSet<string> steamRoots = new(StringComparer.OrdinalIgnoreCase);

        if (OperatingSystem.IsWindows())
        {
            TryAddSteamRegistryPaths(steamRoots);
        }

        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrEmpty(programFilesX86))
        {
            steamRoots.Add(Path.Combine(programFilesX86, "Steam"));
        }

        if (additionalSteamRoots is not null)
        {
            foreach (string root in additionalSteamRoots)
            {
                if (!string.IsNullOrWhiteSpace(root))
                {
                    steamRoots.Add(root.Trim());
                }
            }
        }

        HashSet<string> libraryFolders = new(StringComparer.OrdinalIgnoreCase);
        foreach (string steamRoot in steamRoots)
        {
            if (!Directory.Exists(steamRoot))
            {
                continue;
            }

            libraryFolders.Add(steamRoot);
            string vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdfPath))
            {
                foreach (string parsed in ParseLibraryFoldersVdf(File.ReadAllText(vdfPath)))
                {
                    libraryFolders.Add(parsed);
                }
            }
        }

        List<GameInstallationCandidate> results = new();
        HashSet<string> seenGameDirs = new(StringComparer.OrdinalIgnoreCase);

        foreach (string lib in libraryFolders)
        {
            string game2Dir = Path.Combine(lib, "steamapps", "common", "SpaceEngineers2", "Game2");
            if (!seenGameDirs.Add(game2Dir))
            {
                continue;
            }

            if (TryValidateGame2Directory(game2Dir, $"Steam-Bibliothek ({lib})", out GameInstallationCandidate? candidate) &&
                candidate is not null)
            {
                results.Add(candidate);
            }
        }

        return results;
    }

    public static IReadOnlyList<string> ParseLibraryFoldersVdf(string vdfContent)
    {
        List<string> paths = new();
        if (string.IsNullOrWhiteSpace(vdfContent))
        {
            return paths;
        }

        foreach (Match match in LibraryPathRegex.Matches(vdfContent))
        {
            if (match.Groups.Count > 1)
            {
                string raw = match.Groups[1].Value.Replace(@"\\", @"\").Trim();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    paths.Add(raw);
                }
            }
        }

        return paths;
    }

    public static bool TryValidateGame2Directory(
        string game2Dir,
        string sourceDescription,
        out GameInstallationCandidate? candidate)
    {
        candidate = null;
        if (string.IsNullOrWhiteSpace(game2Dir) || !Directory.Exists(game2Dir))
        {
            return false;
        }

        string exePath = Path.Combine(game2Dir, "SpaceEngineers2.exe");
        string libraryDllPath = Path.Combine(game2Dir, "VRage.Library.dll");
        if (!File.Exists(exePath) || !File.Exists(libraryDllPath))
        {
            return false;
        }

        string version = "unbekannt";
        try
        {
            string? fv = FileVersionInfo.GetVersionInfo(libraryDllPath).FileVersion;
            if (!string.IsNullOrWhiteSpace(fv))
            {
                version = fv;
            }
        }
        catch
        {
            // Keep fallback string.
        }

        bool hasTogether = File.Exists(Path.Combine(game2Dir, "Plugins", "SE2Together", "SE2Together.dll"));
        bool hasLegacy = Directory.Exists(Path.Combine(game2Dir, "Plugins", "SE2Coop4P")) ||
                         Directory.Exists(Path.Combine(game2Dir, "Plugins", "SE2CoopMod"));

        candidate = new GameInstallationCandidate(
            Path.GetFullPath(game2Dir),
            exePath,
            version,
            hasTogether,
            hasLegacy,
            sourceDescription);
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static void TryAddSteamRegistryPaths(HashSet<string> roots)
    {
        try
        {
            object? hkcu = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null);
            if (hkcu is string s1 && !string.IsNullOrWhiteSpace(s1))
            {
                roots.Add(s1.Replace('/', '\\'));
            }

            object? hklm32 = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null);
            if (hklm32 is string s2 && !string.IsNullOrWhiteSpace(s2))
            {
                roots.Add(s2.Replace('/', '\\'));
            }

            object? hklm64 = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath", null);
            if (hklm64 is string s3 && !string.IsNullOrWhiteSpace(s3))
            {
                roots.Add(s3.Replace('/', '\\'));
            }
        }
        catch
        {
            // Registry read failure is non-fatal; fallback paths still apply.
        }
    }
}
