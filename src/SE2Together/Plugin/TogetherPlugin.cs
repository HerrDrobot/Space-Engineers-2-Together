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
using SE2Together.UI;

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
    private readonly JoinCoordinator _joinCoordinator;
    private readonly MainMenuUpdateOverlay _mainMenuOverlay;
    private readonly InGameMenuSessionPanel _inGameSessionPanel;
    private readonly ConflictReport _conflictReport;
    private readonly Action<EngineBuilder> _beforeEngineHandler;
    private readonly Action<List<VRageProject>> _beforeProjectsHandler;
    private CompatibilityCheckResult? _compatibilityResult;
    private bool _bridgeActivated;
    private int _disposed;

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

        _conflictReport = PluginConflictDetector.Detect(_host, _pluginDirectory);
        foreach (string note in _conflictReport.InformationalNotes)
        {
            _logger.Info($"[ConflictCheck] {note}");
        }
        if (_conflictReport.HasActiveConflict)
        {
            foreach (string finding in _conflictReport.ActiveConflicts)
            {
                _logger.Error($"[CONFLICT] {finding}");
            }
            _logger.Error("[CONFLICT] Active or requested legacy co-op plugin detected. SE2Together will remain disabled.");
        }

        _config = TogetherConfig.LoadOrCreate(_pluginDirectory, msg => _logger.Warn(msg));
        _logger.Info($"Config loaded: MaxPlayers={_config.MaxPlayers}, DefaultLobbyVisibility={_config.DefaultLobbyVisibility}, DisableAutoPauseInMultiplayer={_config.DisableAutoPauseInMultiplayer}, AutoCheckUpdates={_config.AutoCheckUpdates}, CustomRepoConfigured={_config.IsCustomRepositoryConfigured}");

        _sessionBridge = new NativeSessionBridge(_config, _logger);
        _joinCoordinator = new JoinCoordinator(_logger);
        _mainMenuOverlay = new MainMenuUpdateOverlay(_config, _logger, _pluginDirectory, _joinCoordinator);
        _inGameSessionPanel = new InGameMenuSessionPanel(_sessionBridge, _logger);

        _beforeEngineHandler = OnBeforeEngineInstantiated;
        _beforeProjectsHandler = OnBeforeProjectsLoaded;

        if (!_conflictReport.HasActiveConflict)
        {
            _host.OnBeforeEngineInstantiated += _beforeEngineHandler;
            _host.OnBeforeProjectsLoaded += _beforeProjectsHandler;
        }

        _logger.Flush();
    }

    public static bool ShouldActivateBridge(ConflictReport conflicts, CompatibilityCheckResult compatibility)
    {
        return !conflicts.HasActiveConflict && compatibility.IsCompatible;
    }

    private void OnBeforeEngineInstantiated(EngineBuilder engineBuilder)
    {
        CompatibilityCheckResult compat = EnsureCompatibilityChecked();
        if (!ShouldActivateBridge(_conflictReport, compat))
        {
            _logger.Error("[Compatibility] Required engine bindings failed. NativeSessionBridge activation aborted.");
            return;
        }

        _bridgeActivated = true;
        _sessionBridge.OnBeforeEngineInstantiated(engineBuilder);
        _mainMenuOverlay.AttachToEngineBuilder(engineBuilder);
        _inGameSessionPanel.AttachToEngineBuilder(engineBuilder);
    }

    private void OnBeforeProjectsLoaded(List<VRageProject> projects)
    {
        EnsureCompatibilityChecked();
    }

    private CompatibilityCheckResult EnsureCompatibilityChecked()
    {
        if (_compatibilityResult is not null)
        {
            return _compatibilityResult;
        }

        CompatibilityCheckResult compat = EngineCompatibilityChecker.Check();
        _compatibilityResult = compat;
        _logger.Info($"[Compatibility] DetectedGameBuild={compat.DetectedGameBuild}, IsCompatible={compat.IsCompatible}");
        foreach (string warn in compat.Warnings)
        {
            _logger.Warn($"[Compatibility] {warn}");
        }
        foreach (string err in compat.Errors)
        {
            _logger.Error($"[Compatibility] {err}");
        }
        return compat;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _host.OnBeforeEngineInstantiated -= _beforeEngineHandler;
        _host.OnBeforeProjectsLoaded -= _beforeProjectsHandler;

        _inGameSessionPanel.Dispose();
        _mainMenuOverlay.Dispose();
        _joinCoordinator.Dispose();
        _sessionBridge.Dispose();
        _logger.Info($"=== {TogetherProductInfo.ProductName} disposed cleanly (BridgeActivated={_bridgeActivated}) ===");
        _logger.Dispose();
    }
}
