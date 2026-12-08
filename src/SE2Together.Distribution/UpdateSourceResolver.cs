using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SE2Together.Distribution;

public sealed record ResolvedUpdateSource(
    string? FeedUrl,
    bool AutoCheckUpdates,
    bool IsCustomRepository);

/// <summary>
/// Shared, game-assembly-independent resolver for update feed URL and AutoCheckUpdates
/// across Setup, LocalInstallRecord, Launcher, and MainMenu.
/// </summary>
public static class UpdateSourceResolver
{
    public const string ConfigFileName = "together_config.json";

    private sealed class PartialTogetherConfig
    {
        public bool? AutoCheckUpdates { get; set; }
        public string? UpdateRepository { get; set; }
    }

    public static ResolvedUpdateSource Resolve(
        string game2Dir,
        string? configUpdateRepoOverride = null,
        bool? configAutoCheckOverride = null)
    {
        string? configRepo = configUpdateRepoOverride;
        bool? configAutoCheck = configAutoCheckOverride;

        if ((configRepo is null || !configAutoCheck.HasValue) && !string.IsNullOrWhiteSpace(game2Dir))
        {
            string configPath = Path.Combine(TogetherInstaller.GetPluginDirectory(game2Dir), ConfigFileName);
            if (File.Exists(configPath))
            {
                try
                {
                    PartialTogetherConfig? parsed = JsonSerializer.Deserialize<PartialTogetherConfig>(
                        File.ReadAllText(configPath),
                        ReleaseManifest.JsonOptions);
                    if (parsed is not null)
                    {
                        configRepo ??= parsed.UpdateRepository;
                        if (!configAutoCheck.HasValue)
                        {
                            configAutoCheck = parsed.AutoCheckUpdates;
                        }
                    }
                }
                catch
                {
                    // Ignore malformed config and fall back safely.
                }
            }
        }

        bool hasCustomRepo = !string.IsNullOrWhiteSpace(configRepo);
        string? effectiveFeedUrl = hasCustomRepo ? configRepo!.Trim() : null;

        if (string.IsNullOrWhiteSpace(effectiveFeedUrl) && !string.IsNullOrWhiteSpace(game2Dir))
        {
            LocalInstallRecord? installRec = TogetherInstaller.TryLoadInstallRecord(game2Dir);
            if (!string.IsNullOrWhiteSpace(installRec?.UpdateManifestUrl))
            {
                effectiveFeedUrl = installRec.UpdateManifestUrl.Trim();
            }
        }

        return new ResolvedUpdateSource(
            effectiveFeedUrl,
            configAutoCheck ?? true,
            hasCustomRepo);
    }

    public static async Task<UpdateCheckResult> ExecuteConfiguredCheckAsync(
        string game2Dir,
        string installedVersion,
        UpdateChannel activeChannel,
        bool isManual,
        CancellationToken cancellationToken = default,
        HttpClient? httpClientOverride = null)
    {
        ResolvedUpdateSource source = Resolve(game2Dir);
        if (!isManual && !source.AutoCheckUpdates)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.NotConfigured,
                "Automatische Updateprüfung deaktiviert (manuell prüfbar).",
                installedVersion,
                activeChannel,
                null);
        }

        return await TogetherUpdater.CheckForUpdatesAsync(
            source.FeedUrl,
            installedVersion,
            activeChannel,
            cancellationToken,
            httpClientOverride).ConfigureAwait(false);
    }
}
