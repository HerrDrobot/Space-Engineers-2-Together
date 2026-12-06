using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SE2Together.Core;

/// <summary>
/// Bounded, self-contained configuration persisted in together_config.json.
/// </summary>
public sealed class TogetherConfig
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public int MaxPlayers { get; set; } = 4;
    public string DefaultLobbyVisibility { get; set; } = "FriendsOnly";
    public bool DisableAutoPauseInMultiplayer { get; set; } = true;
    public bool EnableDistanceDiagnostics { get; set; } = true;
    public int DiagnosticSampleIntervalMs { get; set; } = 1000;
    public bool AutoCheckUpdates { get; set; } = false;
    public string UpdateRepository { get; set; } = string.Empty;

    [JsonIgnore]
    public bool IsUpdaterConfigured =>
        AutoCheckUpdates && !string.IsNullOrWhiteSpace(UpdateRepository);

    public void Normalize()
    {
        MaxPlayers = Math.Clamp(MaxPlayers, 1, 4);
        DiagnosticSampleIntervalMs = Math.Clamp(DiagnosticSampleIntervalMs, 250, 10000);

        if (DefaultLobbyVisibility is not ("Hidden" or "FriendsOnly" or "Private" or "Public"))
        {
            DefaultLobbyVisibility = "FriendsOnly";
        }

        // Without an explicitly configured Together repository, updates remain cleanly disabled.
        if (string.IsNullOrWhiteSpace(UpdateRepository))
        {
            UpdateRepository = string.Empty;
            AutoCheckUpdates = false;
        }
    }

    public static TogetherConfig LoadOrCreate(string pluginDirectory, Action<string>? log = null)
    {
        string configPath = Path.Combine(pluginDirectory, TogetherProductInfo.ConfigFileName);
        TogetherConfig config = new();

        if (File.Exists(configPath))
        {
            try
            {
                string json = File.ReadAllText(configPath);
                TogetherConfig? parsed = JsonSerializer.Deserialize<TogetherConfig>(json, JsonOptions);
                if (parsed is not null)
                {
                    config = parsed;
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Config] Failed to parse '{configPath}', using defaults: {ex.Message}");
            }
        }

        config.Normalize();

        try
        {
            Directory.CreateDirectory(pluginDirectory);
            string serialized = JsonSerializer.Serialize(config, JsonOptions);
            File.WriteAllText(configPath, serialized);
        }
        catch (Exception ex)
        {
            log?.Invoke($"[Config] Failed to persist '{configPath}': {ex.Message}");
        }

        return config;
    }
}
