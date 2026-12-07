using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SE2Together.Distribution;

public sealed class ArtifactHashEntry
{
    public string RelativePath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
}

/// <summary>
/// Full release manifest for Space Engineers 2 Together updates and staged packages.
/// </summary>
public sealed class ReleaseManifest
{
    public const string ExpectedProductId = "SE2Together";
    public const string ExpectedProductName = "Space Engineers 2 Together";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public string ProductName { get; set; } = ExpectedProductName;
    public string ProductId { get; set; } = ExpectedProductId;
    public string Version { get; set; } = string.Empty;
    public string AssemblyVersion { get; set; } = string.Empty;
    public string Channel { get; set; } = "alpha";
    public string ProtocolId { get; set; } = "SE2TOGETHER_PROTO_V1";
    public string TargetGameBuild { get; set; } = string.Empty;
    public string PackageFileName { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
    public long PackageSizeBytes { get; set; }
    public string PackageSha256 { get; set; } = string.Empty;
    public List<ArtifactHashEntry> InstalledArtifacts { get; set; } = new();
    public string Notes { get; set; } = string.Empty;
    public DateTimeOffset PublishedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public bool IsValid(out string error)
    {
        if (!string.Equals(ProductId, ExpectedProductId, StringComparison.Ordinal))
        {
            error = $"Unerwartete Produktkennung '{ProductId}' (erwartet '{ExpectedProductId}').";
            return false;
        }
        if (!SemVerVersion.TryParse(Version, out _))
        {
            error = $"Ungültige SemVer-Version '{Version}'.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(Channel) ||
            (!Channel.Equals("alpha", StringComparison.OrdinalIgnoreCase) &&
             !Channel.Equals("stable", StringComparison.OrdinalIgnoreCase)))
        {
            error = $"Ungültiger Updatekanal '{Channel}'.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(PackageSha256) || PackageSha256.Length != 64)
        {
            error = "Fehlender oder ungültiger Paket-SHA256-Hash im Manifest.";
            return false;
        }
        if (PackageSizeBytes <= 0)
        {
            error = "Ungültige Paketgröße im Manifest.";
            return false;
        }

        error = string.Empty;
        return true;
    }
}

/// <summary>
/// Persisted local installation state in together_install.json.
/// </summary>
public sealed class LocalInstallRecord
{
    public string ProductName { get; set; } = ReleaseManifest.ExpectedProductName;
    public string ProductId { get; set; } = ReleaseManifest.ExpectedProductId;
    public string InstalledVersion { get; set; } = string.Empty;
    public string AssemblyVersion { get; set; } = string.Empty;
    public string Channel { get; set; } = "alpha";
    public string Game2Dir { get; set; } = string.Empty;
    public string PluginDir { get; set; } = string.Empty;
    public string LauncherDir { get; set; } = string.Empty;
    public string LauncherExePath { get; set; } = string.Empty;
    public string UpdateManifestUrl { get; set; } = string.Empty;
    public List<string> OwnedPluginFiles { get; set; } = new();
    public DateTimeOffset InstalledAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
