using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.Game2.Client.UI.Menu.MainMenu;
using Keen.Game2.Simulation.RuntimeSystems;
using Keen.Game2.Simulation.RuntimeSystems.CoreScenes;
using Keen.VRage.Core.EngineComponents;
using Keen.VRage.DCS.Components;
using Keen.VRage.UI.EngineComponents;
using Keen.VRage.UI.Screens;
using SE2Together.Core;
using SE2Together.Distribution;

namespace SE2Together.UI;

/// <summary>
/// Testable state coordinator for MainMenu update status, delayed check arrival,
/// menu generation invalidation, and Game2/manifest resolution.
/// </summary>
public sealed class MainMenuUpdateCoordinator
{
    private readonly object _gate = new();
    private long _menuGeneration;
    private bool _disposed;
    private UpdateCheckResult? _latestCheck;
    private Action<UpdateCheckResult>? _activeUiUpdater;

    public UpdateCheckResult? LatestCheck
    {
        get { lock (_gate) { return _latestCheck; } }
    }

    public static string ResolveGame2Directory(string pluginDirectory)
    {
        return Path.GetFullPath(Path.Combine(pluginDirectory, "..", ".."));
    }

    public static string? ResolveManifestUrl(TogetherConfig config, string pluginDirectory)
    {
        if (!string.IsNullOrWhiteSpace(config.UpdateRepository))
        {
            return config.UpdateRepository;
        }

        string game2Dir = ResolveGame2Directory(pluginDirectory);
        LocalInstallRecord? installRec = TogetherInstaller.TryLoadInstallRecord(game2Dir);
        return string.IsNullOrWhiteSpace(installRec?.UpdateManifestUrl) ? null : installRec.UpdateManifestUrl;
    }

    public long RegisterOpenMenu(Action<UpdateCheckResult> uiUpdater)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return -1;
            }

            long gen = ++_menuGeneration;
            _activeUiUpdater = uiUpdater;
            if (_latestCheck is not null)
            {
                uiUpdater(_latestCheck);
            }
            return gen;
        }
    }

    public void InvalidateOpenMenu(long expectedGeneration)
    {
        lock (_gate)
        {
            if (_menuGeneration == expectedGeneration)
            {
                _menuGeneration++;
                _activeUiUpdater = null;
            }
        }
    }

    public bool PublishCheckResult(UpdateCheckResult result)
    {
        Action<UpdateCheckResult>? updater;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            _latestCheck = result;
            updater = _activeUiUpdater;
        }

        updater?.Invoke(result);
        return updater is not null;
    }

    public bool IsMenuGenerationCurrent(long expectedGeneration)
    {
        lock (_gate)
        {
            return !_disposed && _menuGeneration == expectedGeneration;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _menuGeneration++;
            _activeUiUpdater = null;
        }
    }
}

/// <summary>
/// Minimal MainMenu update indicator and one-click "Aktualisieren und neu starten" integration.
/// Runs update checks outside the game/UI tick and uses native IGameApp.ExitGame() for shutdown.
/// </summary>
public sealed class MainMenuUpdateOverlay : IDisposable
{
    private const string BadgeName = "SE2Together_UpdateBadge";

    private readonly TogetherConfig _config;
    private readonly TogetherLogger _logger;
    private readonly string _pluginDirectory;
    private readonly MainMenuUpdateCoordinator _coordinator = new();
    private readonly CancellationTokenSource _cts = new();

    private UIEngineComponent? _uiEngine;
    private GameCoreScene? _coreScene;
    private IGameApp? _gameApp;
    private bool _updateInProgress;
    private int _disposed;

    public MainMenuUpdateCoordinator Coordinator => _coordinator;

    public MainMenuUpdateOverlay(TogetherConfig config, TogetherLogger logger, string pluginDirectory)
    {
        _config = config;
        _logger = logger;
        _pluginDirectory = pluginDirectory;
    }

    public void AttachToEngineBuilder(EngineBuilder engineBuilder)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _coreScene = engineBuilder.SceneBuilder.UserObject as GameCoreScene;
        engineBuilder.EntityBuilder.OnEntityAllocatedCallback += OnEngineEntityAllocated;
        StartBackgroundUpdateCheck();
    }

    private void OnEngineEntityAllocated(Entity engineEntity)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            UIEngineComponent? ui = engineEntity.TryGet<UIEngineComponent>();
            if (ui is not null && _uiEngine is null)
            {
                _uiEngine = ui;
                _uiEngine.ScreenManager.OnScreenOpened += OnScreenOpened;
                _logger.Info("[MainMenuUI] Subscribed to UIEngineComponent.ScreenManager.OnScreenOpened.");
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"[MainMenuUI] Failed to attach to UIEngineComponent: {ex.Message}");
        }
    }

    private void StartBackgroundUpdateCheck()
    {
        string? manifestUrl = MainMenuUpdateCoordinator.ResolveManifestUrl(_config, _pluginDirectory);

        _ = Task.Run(async () =>
        {
            try
            {
                UpdateCheckResult result = await TogetherUpdater.CheckForUpdatesAsync(
                    manifestUrl,
                    TogetherProductInfo.CandidateVersion,
                    UpdateChannel.Alpha,
                    _cts.Token).ConfigureAwait(false);

                _logger.Info($"[MainMenuUI] Background update check: Status={result.Status}, Message={result.Message}");
                _coordinator.PublishCheckResult(result);
            }
            catch (Exception ex)
            {
                _logger.Warn($"[MainMenuUI] Background update check failed: {ex.Message}");
            }
        });
    }

    private void OnScreenOpened(ScreenView screen)
    {
        if (Volatile.Read(ref _disposed) != 0 || screen is not MainMenuScreen mainMenu)
        {
            return;
        }

        try
        {
            AttachPanelToMainMenu(mainMenu);
        }
        catch (Exception ex)
        {
            _logger.Warn($"[MainMenuUI] Failed to render update badge on MainMenuScreen: {ex.Message}");
        }
    }

    private void AttachPanelToMainMenu(MainMenuScreen mainMenu)
    {
        if (mainMenu.Content is not Panel rootPanel)
        {
            return;
        }

        // Prevent duplicate badges on the same MainMenuScreen
        for (int i = rootPanel.Children.Count - 1; i >= 0; i--)
        {
            if (rootPanel.Children[i] is Border existing && existing.Name == BadgeName)
            {
                rootPanel.Children.RemoveAt(i);
            }
        }

        StackPanel stack = new()
        {
            Spacing = 4
        };

        stack.Children.Add(new TextBlock
        {
            Text = $"{TogetherProductInfo.ProductName} v{TogetherProductInfo.CandidateVersion} (Kanal: alpha)",
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold
        });

        TextBlock statusBlock = new()
        {
            Text = "Updateprüfung läuft...",
            Foreground = Brushes.LightGray,
            FontSize = 11
        };
        stack.Children.Add(statusBlock);

        Button updateBtn = new()
        {
            Content = "Aktualisieren und neu starten",
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(10, 4),
            Margin = new Thickness(0, 4, 0, 0),
            IsVisible = false
        };
        stack.Children.Add(updateBtn);

        ReleaseManifest? pendingManifest = null;
        updateBtn.Click += async (_, _) =>
        {
            if (_updateInProgress || pendingManifest is null)
            {
                return;
            }
            _updateInProgress = true;
            updateBtn.IsEnabled = false;
            statusBlock.Text = $"Lade {pendingManifest.Version}...";

            try
            {
                await ExecuteOrderedUpdateAndRestartAsync(pendingManifest, statusBlock);
            }
            catch (Exception ex)
            {
                _updateInProgress = false;
                updateBtn.IsEnabled = true;
                statusBlock.Text = $"Update fehlgeschlagen: {ex.Message}";
            }
        };

        Border badge = new()
        {
            Name = BadgeName,
            Background = new SolidColorBrush(Color.FromArgb(190, 18, 22, 30)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(120, 100, 160, 220)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8),
            Margin = new Thickness(16),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = stack
        };

        rootPanel.Children.Add(badge);

        long menuGen = 0;
        menuGen = _coordinator.RegisterOpenMenu(result =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_coordinator.IsMenuGenerationCurrent(menuGen))
                {
                    return;
                }

                ApplyCheckResultToControls(result, statusBlock, updateBtn, out pendingManifest);
            });
        });

        mainMenu.OnDisposing += () => _coordinator.InvalidateOpenMenu(menuGen);
    }

    private static void ApplyCheckResultToControls(
        UpdateCheckResult check,
        TextBlock statusBlock,
        Button updateBtn,
        out ReleaseManifest? pendingManifest)
    {
        bool hasUpdate = check.Status == UpdateCheckStatus.UpdateAvailable && check.AvailableManifest is not null;
        pendingManifest = hasUpdate ? check.AvailableManifest : null;

        statusBlock.Text = check.Status switch
        {
            UpdateCheckStatus.NotConfigured => "Updatequelle noch nicht eingerichtet",
            UpdateCheckStatus.UpdateAvailable when check.AvailableManifest is not null => $"Update verfügbar: {check.AvailableManifest.Version}",
            _ => check.Message
        };
        statusBlock.Foreground = hasUpdate ? Brushes.Cyan : Brushes.LightGray;
        updateBtn.IsVisible = hasUpdate;
        updateBtn.IsEnabled = hasUpdate;
    }

    private async Task ExecuteOrderedUpdateAndRestartAsync(ReleaseManifest manifest, TextBlock statusBlock)
    {
        if (_coreScene?.GameServer is not null || _coreScene?.GameClient is not null)
        {
            Dispatcher.UIThread.Post(() => statusBlock.Text = "Bitte zuerst die laufende Welt verlassen.");
            _updateInProgress = false;
            return;
        }

        string game2Dir = MainMenuUpdateCoordinator.ResolveGame2Directory(_pluginDirectory);
        UpdateDownloadResult dl = await TogetherUpdater.DownloadAndVerifyPackageAsync(
            manifest,
            _cts.Token,
            installedGameBuild: TogetherProductInfo.ExpectedGameBuild).ConfigureAwait(false);

        if (!dl.Success || string.IsNullOrEmpty(dl.StagedZipPath))
        {
            Dispatcher.UIThread.Post(() => statusBlock.Text = dl.Message);
            _updateInProgress = false;
            return;
        }

        LocalInstallRecord? rec = TogetherInstaller.TryLoadInstallRecord(game2Dir);
        string launcherDir = rec?.LauncherDir ?? TogetherInstaller.GetDefaultLauncherDirectory();
        string launcherExe = rec?.LauncherExePath ?? Path.Combine(launcherDir, "SE2Together.Launcher.exe");

        if (!File.Exists(launcherExe))
        {
            Dispatcher.UIThread.Post(() => statusBlock.Text = "Together-Launcher nicht gefunden; bitte Setup erneut ausführen.");
            _updateInProgress = false;
            return;
        }

        bool spawned = ExternalUpdateHelper.TrySpawnExternalApply(
            launcherExe,
            Environment.ProcessId,
            dl.StagedZipPath,
            game2Dir,
            launcherDir,
            manifest,
            restartTarget: "game");

        if (!spawned)
        {
            Dispatcher.UIThread.Post(() => statusBlock.Text = "Externer Updatehelfer konnte nicht gestartet werden.");
            _updateInProgress = false;
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            statusBlock.Text = "Spiel wird für Update geordnet beendet...";
            ResolveGameApp()?.ExitGame();
        });
    }

    private IGameApp? ResolveGameApp()
    {
        if (_gameApp is not null)
        {
            return _gameApp;
        }

        if (_coreScene is not null)
        {
            _coreScene.ForEach<IGameApp>(app => _gameApp = app);
        }

        return _gameApp;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _coordinator.Dispose();
        _cts.Cancel();
        _cts.Dispose();

        if (_uiEngine is not null)
        {
            _uiEngine.ScreenManager.OnScreenOpened -= OnScreenOpened;
            _uiEngine = null;
        }
    }
}
