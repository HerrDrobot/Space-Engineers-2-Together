using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace SE2Together.Distribution;

public sealed record PackageValidationResult(
    bool IsValid,
    string? Error,
    string? PackageSha256,
    long PackageSizeBytes,
    IReadOnlyList<string> PluginEntries,
    IReadOnlyList<string> LauncherEntries);

/// <summary>
/// Validates installer/updater ZIP archives for integrity, allowed paths, and required Together artifacts.
/// </summary>
public static class PackageValidator
{
    private static readonly string[] ForbiddenNames =
    {
        "SE2CoopMod",
        "SE2Coop4P",
        "SpaceEngineers2.dll",
        "SpaceEngineers2.exe",
        "VRage.Library.dll",
        "VRage.Core.dll",
        "Game2.Client.dll",
        "Game2.Simulation.dll",
        "Game2.Game.dll"
    };

    public static string ComputeFileSha256(string filePath)
    {
        using FileStream fs = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    public static PackageValidationResult ValidateZipFile(string zipPath, ReleaseManifest? expectedManifest = null)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
        {
            return new PackageValidationResult(false, "Paketdatei wurde nicht gefunden.", null, 0, Array.Empty<string>(), Array.Empty<string>());
        }

        FileInfo fi = new(zipPath);
        long size = fi.Length;
        if (size <= 0)
        {
            return new PackageValidationResult(false, "Paketdatei ist leer.", null, size, Array.Empty<string>(), Array.Empty<string>());
        }

        string sha256 = ComputeFileSha256(zipPath);

        if (expectedManifest is not null)
        {
            if (!expectedManifest.IsValid(out string manifestErr))
            {
                return new PackageValidationResult(false, manifestErr, sha256, size, Array.Empty<string>(), Array.Empty<string>());
            }
            if (expectedManifest.PackageSizeBytes != size)
            {
                return new PackageValidationResult(false,
                    $"Paketgröße stimmt nicht überein (erwartet {expectedManifest.PackageSizeBytes} Bytes, erhalten {size} Bytes).",
                    sha256, size, Array.Empty<string>(), Array.Empty<string>());
            }
            if (!string.Equals(expectedManifest.PackageSha256, sha256, StringComparison.OrdinalIgnoreCase))
            {
                return new PackageValidationResult(false,
                    $"SHA-256-Prüfsumme ungültig (erwartet {expectedManifest.PackageSha256}, erhalten {sha256}).",
                    sha256, size, Array.Empty<string>(), Array.Empty<string>());
            }
        }

        List<string> pluginEntries = new();
        List<string> launcherEntries = new();
        bool hasTogetherDll = false;

        try
        {
            using ZipArchive archive = ZipFile.OpenRead(zipPath);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string normalized = entry.FullName.Replace('\\', '/');
                if (string.IsNullOrEmpty(normalized) || normalized.EndsWith('/'))
                {
                    continue;
                }

                if (Path.IsPathRooted(normalized) ||
                    normalized.Contains("..", StringComparison.Ordinal) ||
                    normalized.Contains(':'))
                {
                    return new PackageValidationResult(false,
                        $"Ungültiger Archivpfad erkannt: '{entry.FullName}'.",
                        sha256, size, pluginEntries, launcherEntries);
                }

                string fileName = Path.GetFileName(normalized);
                foreach (string forbidden in ForbiddenNames)
                {
                    if (fileName.Contains(forbidden, StringComparison.OrdinalIgnoreCase))
                    {
                        return new PackageValidationResult(false,
                            $"Unzulässige Datei im Updatepaket: '{entry.FullName}'.",
                            sha256, size, pluginEntries, launcherEntries);
                    }
                }

                if (normalized.StartsWith("SE2Together/", StringComparison.OrdinalIgnoreCase))
                {
                    pluginEntries.Add(normalized);
                    if (string.Equals(normalized, "SE2Together/SE2Together.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        hasTogetherDll = true;
                    }
                }
                else if (normalized.StartsWith("Launcher/", StringComparison.OrdinalIgnoreCase))
                {
                    launcherEntries.Add(normalized);
                }
                else
                {
                    return new PackageValidationResult(false,
                        $"Datei außerhalb der erlaubten Zielordner (SE2Together/ oder Launcher/): '{entry.FullName}'.",
                        sha256, size, pluginEntries, launcherEntries);
                }
            }
        }
        catch (Exception ex)
        {
            return new PackageValidationResult(false, $"ZIP-Archiv beschädigt: {ex.Message}", sha256, size, pluginEntries, launcherEntries);
        }

        if (!hasTogetherDll)
        {
            return new PackageValidationResult(false, "Pflichtdatei 'SE2Together/SE2Together.dll' fehlt im Paket.", sha256, size, pluginEntries, launcherEntries);
        }

        return new PackageValidationResult(true, null, sha256, size, pluginEntries, launcherEntries);
    }
}
