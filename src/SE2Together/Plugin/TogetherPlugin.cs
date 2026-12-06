using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using Keen.VRage.Core.EngineComponents;
using Keen.VRage.Core.Plugins;
using Keen.VRage.Core.Project;
using SE2Together.Compatibility;
using SE2Together.Core;
using SE2Together.Session;

namespace SE2Together.Plugin;

/// <summary>
/// Main IPlugin entrypoint for Space Engineers 2 Together.
/// </summary>
public sealed class TogetherPlugin : IPlugin, IDisposable
{
    private readonly PluginHost _host;
    private readonly string _pluginDirectory;
    private readonly TogetherLogger _logger;
    private readonly TogetherConfig _config;
    private readonly NativeSessionBridge _sessionBridge;
    private readonly Action<EngineBuilder> _beforeEngineHandler;
    private readonly Action<List<VRageProject>> _beforeProjectsHandler;
    private int _disposed;
    private bool _compatibilityChecked;

    public TogetherPlugin(PluginHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _pluginDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppContext.BaseDirectory;
        _logger = new TogetherLogger(_pluginDirectory);

        string dllHash = TogetherProductInfo.ComputeLoadedDllSha256();
        string infoVersion = TogetherProductInfo.GetInformationalVersion();
        _logger.Info($"=== {TogetherProductInfo.ProductName} v{infoVersion} (Assembly {TogetherProductInfo.NumericAssemblyVersion}) ===");
        _logger.Info($"Protocol={TogetherProductInfo.ProtocolId} | ExpectedBuild={TogetherProductInfo.ExpectedGameBuild} | DllSha256={dllHash}");
        _logger.Info($"PluginDir={_pluginDirectory}");

        ConflictReport conflicts = PluginConflictDetector.Detect(_host, _pluginDirectory);
        if (conflicts.HasConflict)
        {
            foreach (string finding in conflicts.Findings)
            {
                _logger.Error($"[CONFLICT] {finding}");
            }
            _logger.Error("[CONFLICT] Legacy co-op mod detected. SE2Together will not apply invasive patches while a conflicting mod is present.");
        }

        _config = TogetherConfig.LoadOrCreate(_pluginDirectory, msg => _logger.Warn(msg));
        _logger.Info($"Config loaded: MaxPlayers={_config.MaxPlayers}, DefaultLobbyVisibility={_config.DefaultLobbyVisibility}, DisableAutoPauseInMultiplayer={_config.DisableAutoPauseInMultiplayer}, UpdaterConfigured={_config.IsUpdaterConfigured}");

        _sessionBridge = new NativeSessionBridge(_config, _logger);

        _beforeEngineHandler = OnBeforeEngineInstantiated;
        _beforeProjectsHandler = OnBeforeProjectsLoaded;

        if (!conflicts.HasConflict)
        {
            _host.OnBeforeEngineInstantiated += _beforeEngineHandler;
            _host.OnBeforeProjectsLoaded += _beforeProjectsHandler;
        }

        _logger.Flush();
    }

    private void OnBeforeEngineInstantiated(EngineBuilder engineBuilder)
    {
        RunCompatibilityCheckOnce();
        _sessionBridge.OnBeforeEngineInstantiated(engineBuilder);
    }

    private void OnBeforeProjectsLoaded(List<VRageProject> projects)
    {
        RunCompatibilityCheckOnce();
    }

    private void RunCompatibilityCheckOnce()
    {
        if (_compatibilityChecked)
        {
            return;
        }
        _compatibilityChecked = true;

        CompatibilityCheckResult compat = EngineCompatibilityChecker.Check();
        _logger.Info($"[Compatibility] DetectedGameBuild={compat.DetectedGameBuild}, IsCompatible={compat.IsCompatible}");
        foreach (string warn in compat.Warnings)
        {
            _logger.Warn($"[Compatibility] {warn}");
        }
        foreach (string err in compat.Errors)
        {
            _logger.Error($"[Compatibility] {err}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _host.OnBeforeEngineInstantiated -= _beforeEngineHandler;
        _host.OnBeforeProjectsLoaded -= _beforeProjectsHandler;

        _sessionBridge.Dispose();
        _logger.Info($"=== {TogetherProductInfo.ProductName} disposed cleanly ===");
        _logger.Dispose();
    }
}
