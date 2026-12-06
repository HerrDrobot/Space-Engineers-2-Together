using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Keen.VRage.Core.Plugins;

namespace SE2Together.Compatibility;

public sealed record ConflictReport(bool HasConflict, IReadOnlyList<string> Findings)
{
    public static ConflictReport Clean { get; } = new(false, Array.Empty<string>());
}

/// <summary>
/// Detects legacy co-op mod installations or loaded assemblies (e.g., SE2Coop4P / SE2CoopMod)
/// without modifying or deleting them.
/// </summary>
public static class PluginConflictDetector
{
    private static readonly string[] LegacyAssemblyNames =
    {
        "SE2CoopMod",
        "SE2Coop4P"
    };

    private static readonly string[] LegacyPluginFolderNames =
    {
        "SE2Coop4P",
        "SE2CoopMod"
    };

    public static ConflictReport Detect(PluginHost? host, string currentPluginDirectory, string? pluginsRootOverride = null)
    {
        List<string> findings = new();

        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            string? name = asm.GetName().Name;
            if (!string.IsNullOrEmpty(name) &&
                LegacyAssemblyNames.Any(legacy => name.Equals(legacy, StringComparison.OrdinalIgnoreCase)))
            {
                findings.Add($"Loaded legacy assembly detected: '{name}' ({asm.Location}).");
            }
        }

        if (host is not null)
        {
            foreach (IPlugin plugin in host.Plugins)
            {
                Type pluginType = plugin.GetType();
                string? asmName = pluginType.Assembly.GetName().Name;
                if (!string.IsNullOrEmpty(asmName) &&
                    LegacyAssemblyNames.Any(legacy => asmName.Equals(legacy, StringComparison.OrdinalIgnoreCase)))
                {
                    findings.Add($"Active legacy plugin instance detected in PluginHost: '{pluginType.FullName}'.");
                }
            }
        }

        string? pluginsRoot = pluginsRootOverride ?? Directory.GetParent(currentPluginDirectory)?.FullName;
        if (!string.IsNullOrEmpty(pluginsRoot) && Directory.Exists(pluginsRoot))
        {
            foreach (string folderName in LegacyPluginFolderNames)
            {
                string candidateDir = Path.Combine(pluginsRoot, folderName);
                if (Directory.Exists(candidateDir))
                {
                    findings.Add($"Legacy plugin directory present at '{candidateDir}'. Remove or disable it before running SE2Together.");
                }
            }
        }

        return new ConflictReport(findings.Count > 0, findings);
    }
}
