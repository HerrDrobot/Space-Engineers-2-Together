using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace SE2Together.Distribution;

public sealed record PackageValidationResult(
    bool IsValid,
    string? Error,
    string? PackageSha256,
    long PackageSizeBytes,
    string? ModAssemblyVersion,
    IReadOnlyList<string> PluginEntries,
    IReadOnlyList<string> LauncherEntries);

/// <summary>
/// Validates installer/updater ZIP archives for integrity, allowed paths,
/// artifact hashes, and managed assembly version without executing package code.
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

    public static string ComputeBytesSha256(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data));

    public static PackageValidationResult ValidateZipFile(
        string zipPath,
        ReleaseManifest expectedManifest,
        string? installedGameBuild = null)
    {
        if (expectedManifest is null)
        {
            return new PackageValidationResult(false, "Manifest fehlt; ungeprüfte Paketinstallation wird abgelehnt.", null, 0, null, Array.Empty<string>(), Array.Empty<string>());
        }

        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
        {
            return new PackageValidationResult(false, "Paketdatei wurde nicht gefunden.", null, 0, null, Array.Empty<string>(), Array.Empty<string>());
        }

        FileInfo fi = new(zipPath);
        long size = fi.Length;
        if (size <= 0)
        {
            return new PackageValidationResult(false, "Paketdatei ist leer.", null, size, null, Array.Empty<string>(), Array.Empty<string>());
        }

        string sha256 = ComputeFileSha256(zipPath);

        if (!expectedManifest.IsValid(out string manifestErr, installedGameBuild))
        {
            return new PackageValidationResult(false, manifestErr, sha256, size, null, Array.Empty<string>(), Array.Empty<string>());
        }
        if (expectedManifest.PackageSizeBytes != size)
        {
            return new PackageValidationResult(false,
                $"Paketgröße stimmt nicht überein (erwartet {expectedManifest.PackageSizeBytes} Bytes, erhalten {size} Bytes).",
                sha256, size, null, Array.Empty<string>(), Array.Empty<string>());
        }
        if (!string.Equals(expectedManifest.PackageSha256, sha256, StringComparison.OrdinalIgnoreCase))
        {
            return new PackageValidationResult(false,
                $"SHA-256-Prüfsumme ungültig (erwartet {expectedManifest.PackageSha256}, erhalten {sha256}).",
                sha256, size, null, Array.Empty<string>(), Array.Empty<string>());
        }

        List<string> pluginEntries = new();
        List<string> launcherEntries = new();
        Dictionary<string, (long Size, string Sha256)> actualEntries = new(StringComparer.OrdinalIgnoreCase);
        string? modAssemblyVersion = null;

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
                        sha256, size, null, pluginEntries, launcherEntries);
                }

                string fileName = Path.GetFileName(normalized);
                foreach (string forbidden in ForbiddenNames)
                {
                    if (fileName.Contains(forbidden, StringComparison.OrdinalIgnoreCase))
                    {
                        return new PackageValidationResult(false,
                            $"Unzulässige Datei im Updatepaket: '{entry.FullName}'.",
                            sha256, size, null, pluginEntries, launcherEntries);
                    }
                }

                if (normalized.StartsWith("SE2Together/", StringComparison.OrdinalIgnoreCase))
                {
                    pluginEntries.Add(normalized);
                }
                else if (normalized.StartsWith("Launcher/", StringComparison.OrdinalIgnoreCase))
                {
                    launcherEntries.Add(normalized);
                }
                else
                {
                    return new PackageValidationResult(false,
                        $"Datei außerhalb der erlaubten Zielordner (SE2Together/ oder Launcher/): '{entry.FullName}'.",
                        sha256, size, null, pluginEntries, launcherEntries);
                }

                using Stream es = entry.Open();
                using MemoryStream ms = new();
                es.CopyTo(ms);
                byte[] bytes = ms.ToArray();
                actualEntries[normalized] = (bytes.LongLength, ComputeBytesSha256(bytes));

                if (string.Equals(normalized, "SE2Together/SE2Together.dll", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryReadManagedAssemblyVersion(bytes, out modAssemblyVersion, out string asmErr))
                    {
                        return new PackageValidationResult(false,
                            $"SE2Together.dll ist keine gültige verwaltete Assembly: {asmErr}",
                            sha256, size, null, pluginEntries, launcherEntries);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            return new PackageValidationResult(false, $"ZIP-Archiv beschädigt: {ex.Message}", sha256, size, null, pluginEntries, launcherEntries);
        }

        if (!actualEntries.ContainsKey("SE2Together/SE2Together.dll"))
        {
            return new PackageValidationResult(false, "Pflichtdatei 'SE2Together/SE2Together.dll' fehlt im Paket.", sha256, size, null, pluginEntries, launcherEntries);
        }

        if (!actualEntries.ContainsKey("SE2Together/SE2Together.Distribution.dll"))
        {
            return new PackageValidationResult(false, "Pflichtdatei 'SE2Together/SE2Together.Distribution.dll' fehlt im Paket.", sha256, size, null, pluginEntries, launcherEntries);
        }

        if (!string.Equals(modAssemblyVersion, expectedManifest.AssemblyVersion, StringComparison.Ordinal))
        {
            return new PackageValidationResult(false,
                $"AssemblyVersion von SE2Together.dll ({modAssemblyVersion}) stimmt nicht mit Manifest ({expectedManifest.AssemblyVersion}) überein.",
                sha256, size, modAssemblyVersion, pluginEntries, launcherEntries);
        }

        foreach (ArtifactHashEntry art in expectedManifest.InstalledArtifacts)
        {
            string normArt = art.RelativePath.Replace('\\', '/');
            if (!actualEntries.TryGetValue(normArt, out (long Size, string Sha256) found))
            {
                return new PackageValidationResult(false,
                    $"Im Manifest gefordertes Artefakt fehlt im Paket: '{art.RelativePath}'.",
                    sha256, size, modAssemblyVersion, pluginEntries, launcherEntries);
            }
            if (found.Size != art.SizeBytes || !string.Equals(found.Sha256, art.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return new PackageValidationResult(false,
                    $"Artefakt-Hash oder -Größe stimmt nicht überein für '{art.RelativePath}'.",
                    sha256, size, modAssemblyVersion, pluginEntries, launcherEntries);
            }
        }

        return new PackageValidationResult(true, null, sha256, size, modAssemblyVersion, pluginEntries, launcherEntries);
    }

    public static bool TryReadManagedAssemblyVersion(byte[] peBytes, out string? version, out string error)
    {
        version = null;
        error = string.Empty;
        try
        {
            using MemoryStream ms = new(peBytes, writable: false);
            using PEReader peReader = new(ms);
            if (!peReader.HasMetadata)
            {
                error = "Keine .NET-Metadaten vorhanden.";
                return false;
            }

            MetadataReader md = peReader.GetMetadataReader();
            if (!md.IsAssembly)
            {
                error = "Kein gültiges Assembly-Manifest.";
                return false;
            }

            Version v = md.GetAssemblyDefinition().Version;
            version = v.ToString();
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
