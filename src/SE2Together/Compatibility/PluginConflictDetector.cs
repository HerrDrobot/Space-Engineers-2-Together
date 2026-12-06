using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Keen.VRage.Core.Plugins;

namespace SE2Together.Compatibility;

public sealed record ConflictReport(
    bool HasActiveConflict,
    IReadOnlyList<string> ActiveConflicts,
    IReadOnlyList<string> InformationalNotes)
{
    public static ConflictReport Clean { get; } =
        new(false, Array.Empty<string>(), Array.Empty<string>());
}

/// <summary>
/// Detects active or requested legacy co-op plugins (e.g., SE2Coop4P / SE2CoopMod)
/// without modifying or deleting files on disk.
/// An inactive legacy folder on disk is reported as informational only and does not block SE2Together.
/// </summary>
public static class PluginConflictDetector
{
    private static readonly string[] LegacyIdentifiers =
    {
        "SE2CoopMod",
        "SE2Coop4P"
    };

    public static ConflictReport Detect(
        PluginHost? host,
        string currentPluginDirectory,
        string? pluginsRootOverride = null,
        string[]? commandLineArgsOverride = null,
        string? devPluginsOverride = null)
    {
        List<string> activeConflicts = new();
        List<string> notes = new();

        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            string? name = asm.GetName().Name;
            if (!string.IsNullOrEmpty(name) && IsLegacyName(name))
            {
                activeConflicts.Add($"Loaded legacy assembly detected: '{name}' ({asm.Location}).");
            }
        }

        if (host is not null)
        {
            foreach (IPlugin plugin in host.Plugins)
            {
                Type pluginType = plugin.GetType();
                string? asmName = pluginType.Assembly.GetName().Name;
                if (!string.IsNullOrEmpty(asmName) && IsLegacyName(asmName))
                {
                    activeConflicts.Add($"Active legacy plugin instance detected in PluginHost: '{pluginType.FullName}'.");
                }
            }
        }

        string[]? args = commandLineArgsOverride ?? host?.Args;
        if (args is not null)
        {
            // Native PluginHost uses the first argument starting with "-plugins:".
            string? pluginsArg = args.FirstOrDefault(s => s.StartsWith("-plugins:", StringComparison.Ordinal));
            if (!string.IsNullOrEmpty(pluginsArg))
            {
                string rawList = pluginsArg.Substring("-plugins:".Length);
                CheckRequestedPluginList(rawList, "-plugins", activeConflicts);
            }
        }

        string? devPlugins = devPluginsOverride ?? AppContext.GetData("DEV_PLUGINS") as string;
        if (!string.IsNullOrEmpty(devPlugins) && (args is null || !args.Contains("-noDevPlugins")))
        {
            CheckRequestedPluginList(devPlugins, "DEV_PLUGINS", activeConflicts);
        }

        string? pluginsRoot = pluginsRootOverride ?? Directory.GetParent(currentPluginDirectory)?.FullName;
        if (!string.IsNullOrEmpty(pluginsRoot) && Directory.Exists(pluginsRoot))
        {
            foreach (string folderName in LegacyIdentifiers)
            {
                string candidateDir = Path.Combine(pluginsRoot, folderName);
                if (Directory.Exists(candidateDir))
                {
                    notes.Add($"Inactive legacy plugin folder present at '{candidateDir}' (not loaded; ignored).");
                }
            }
        }

        return new ConflictReport(activeConflicts.Count > 0, activeConflicts, notes);
    }

    private static void CheckRequestedPluginList(string rawList, string sourceName, List<string> activeConflicts)
    {
        string[] entries = rawList.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string entry in entries)
        {
            string fileNameNoExt = Path.GetFileNameWithoutExtension(entry);
            if (IsLegacyName(fileNameNoExt) ||
                LegacyIdentifiers.Any(id => entry.Contains(id, StringComparison.OrdinalIgnoreCase)))
            {
                activeConflicts.Add($"Legacy plugin requested in {sourceName}: '{entry}'.");
            }
        }
    }

    private static bool IsLegacyName(string candidate)
    {
        return LegacyIdentifiers.Any(legacy => candidate.Equals(legacy, StringComparison.OrdinalIgnoreCase));
    }
}
