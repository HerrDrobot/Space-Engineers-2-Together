using System;
using System.Collections.Generic;
using System.Text.Json;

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
    public const string ExpectedProtocolId = "SE2TOGETHER_PROTO_V1";
    public const string ExpectedGameBuild = "4.1.1.84";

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
    public string ProtocolId { get; set; } = ExpectedProtocolId;
    public string TargetGameBuild { get; set; } = ExpectedGameBuild;
    public string PackageFileName { get; set; } = string.Empty;
    public string FeedUrl { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
    public long PackageSizeBytes { get; set; }
    public string PackageSha256 { get; set; } = string.Empty;
    public List<ArtifactHashEntry> InstalledArtifacts { get; set; } = new();
    public string Notes { get; set; } = string.Empty;
    public DateTimeOffset PublishedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public bool IsValid(out string error, string? installedGameBuild = null)
    {
        if (!string.Equals(ProductId, ExpectedProductId, StringComparison.Ordinal))
        {
            error = $"Unerwartete Produktkennung '{ProductId}' (erwartet '{ExpectedProductId}').";
            return false;
        }
        if (!string.Equals(ProductName, ExpectedProductName, StringComparison.Ordinal))
        {
            error = $"Unerwarteter Produktname '{ProductName}'.";
            return false;
        }
        if (!string.Equals(ProtocolId, ExpectedProtocolId, StringComparison.Ordinal))
        {
            error = $"Nicht unterstütztes Protokoll '{ProtocolId}' (erwartet '{ExpectedProtocolId}').";
            return false;
        }
        if (!SemVerVersion.TryParse(Version, out SemVerVersion parsedVersion))
        {
            error = $"Ungültige SemVer-Version '{Version}'.";
            return false;
        }
        if (!System.Version.TryParse(AssemblyVersion, out _))
        {
            error = $"Ungültige AssemblyVersion '{AssemblyVersion}'.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(Channel) ||
            (!Channel.Equals("alpha", StringComparison.OrdinalIgnoreCase) &&
             !Channel.Equals("stable", StringComparison.OrdinalIgnoreCase)))
        {
            error = $"Ungültiger Updatekanal '{Channel}'.";
            return false;
        }

        UpdateChannel declaredChannel = SemVerVersion.ParseChannel(Channel);
        if (declaredChannel != parsedVersion.Channel)
        {
            error = $"Widerspruch zwischen Kanal '{Channel}' und Version '{Version}' (erwartet Kanal '{parsedVersion.Channel.ToString().ToLowerInvariant()}').";
            return false;
        }

        if (string.IsNullOrWhiteSpace(TargetGameBuild))
        {
            error = "TargetGameBuild fehlt im Manifest.";
            return false;
        }
        if (!string.IsNullOrEmpty(installedGameBuild) &&
            !string.Equals(installedGameBuild, "unbekannt", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(TargetGameBuild, installedGameBuild, StringComparison.Ordinal))
        {
            error = $"Spielbuild inkompatibel: Paket erwartet {TargetGameBuild}, installiert ist {installedGameBuild}.";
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
        if (InstalledArtifacts is null || InstalledArtifacts.Count == 0)
        {
            error = "InstalledArtifacts fehlt im Manifest.";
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
    public List<string> OwnedLauncherFiles { get; set; } = new();
    public DateTimeOffset InstalledAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
