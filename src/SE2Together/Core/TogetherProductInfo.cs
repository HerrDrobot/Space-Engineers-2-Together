using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using SE2Together.Distribution;

namespace SE2Together.Core;

/// <summary>
/// Canonical product, assembly, protocol, and version metadata for Space Engineers 2 Together.
/// </summary>
public static class TogetherProductInfo
{
    public const string ProductName = "Space Engineers 2 Together";
    public const string AssemblyName = "SE2Together";
    public const string PluginDirectoryName = "SE2Together";
    public const string ConfigFileName = "together_config.json";
    public const string LogFileName = "SE2Together.log";
    public const string PackagePrefix = "SE2Together-";
    public const string ProtocolId = ReleaseManifest.ExpectedProtocolId;
    public const string ExpectedGameBuild = ReleaseManifest.ExpectedGameBuild;

    public const string CandidateVersion = "0.1.0-alpha.11";
    public const string NumericAssemblyVersion = "0.1.0.11";

    public static string GetInformationalVersion()
    {
        Assembly asm = typeof(TogetherProductInfo).Assembly;
        AssemblyInformationalVersionAttribute? attr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        return attr?.InformationalVersion ?? CandidateVersion;
    }

    public static string ComputeLoadedDllSha256()
    {
        try
        {
            string location = typeof(TogetherProductInfo).Assembly.Location;
            if (string.IsNullOrWhiteSpace(location) || !File.Exists(location))
            {
                return "unknown";
            }

            using FileStream stream = File.OpenRead(location);
            byte[] hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash);
        }
        catch
        {
            return "unknown";
        }
    }
}
