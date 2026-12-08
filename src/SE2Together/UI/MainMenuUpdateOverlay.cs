using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.Game2.Client.UI.Menu.MainMenu;
using Keen.Game2.Simulation;
using Keen.Game2.Simulation.RuntimeSystems;
using Keen.Game2.Simulation.RuntimeSystems.CoreScenes;
using Keen.VRage.Core.EngineComponents;
using Keen.VRage.Core.Services.GameSessions;
using Keen.VRage.DCS.Components;
using Keen.VRage.UI.EngineComponents;
using Keen.VRage.UI.Screens;
using SE2Together.Core;
using SE2Together.Distribution;
using SE2Together.Session;

namespace SE2Together.UI;

public sealed record MainMenuAttemptResult(
    bool ShutdownInitiated,
    string StatusText,
    bool ButtonShouldBeEnabled);

/// <summary>
/// Testable state coordinator for MainMenu update status, delayed check arrival,
/// menu generation invalidation, retryable update attempts, and Game2/manifest resolution.
/// </summary>
public sealed class MainMenuUpdateCoordinator
{
    private readonly object _gate = new();
    private long _menuGeneration;
    private bool _disposed;
    private bool _attemptInProgress;
    private bool _shutdownInitiated;
    private UpdateCheckResult? _latestCheck;
    private Action<UpdateCheckResult>? _activeUiUpdater;

    public UpdateCheckResult? LatestCheck
    {
        get { lock (_gate) { return _latestCheck; } }
    }

    public bool IsAttemptInProgress
    {
        get { lock (_gate) { return _attemptInProgress; } }
    }

    public static string ResolveGame2Directory(string pluginDirectory)
    {
        return Path.GetFullPath(Path.Combine(pluginDirectory, "..", ".."));
    }

    public static string? ResolveManifestUrl(TogetherConfig config, string pluginDirectory)
    {
        string game2Dir = ResolveGame2Directory(pluginDirectory);
        return UpdateSourceResolver.Resolve(game2Dir, config.UpdateRepository, config.AutoCheckUpdates).FeedUrl;
    }

    public static (string? ManifestUrl, bool AutoCheckEnabled) ResolveUpdateSource(TogetherConfig config, string pluginDirectory)
    {
        string game2Dir = ResolveGame2Directory(pluginDirectory);
        ResolvedUpdateSource resolved = UpdateSourceResolver.Resolve(game2Dir, config.UpdateRepository, config.AutoCheckUpdates);
        return (resolved.FeedUrl, resolved.AutoCheckUpdates);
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

    public bool TryBeginUpdateAttempt(long expectedMenuGeneration)
    {
        lock (_gate)
        {
            if (_disposed || _menuGeneration != expectedMenuGeneration || _attemptInProgress || _shutdownInitiated)
            {
                return false;
            }

            _attemptInProgress = true;
            return true;
        }
    }

    public MainMenuAttemptResult CompleteUpdateAttempt(
        long expectedMenuGeneration,
        bool shutdownInitiated,
        string statusText)
    {
        lock (_gate)
        {
            if (shutdownInitiated)
            {
                _shutdownInitiated = true;
                _attemptInProgress = true;
                return new MainMenuAttemptResult(true, statusText, ButtonShouldBeEnabled: false);
            }

            _attemptInProgress = false;
            bool menuStillValid = !_disposed && _menuGeneration == expectedMenuGeneration;
            return new MainMenuAttemptResult(false, statusText, ButtonShouldBeEnabled: menuStillValid);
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
    public const string BadgeName = "SE2Together_UpdateBadge";

    private readonly TogetherConfig _config;
    private readonly TogetherLogger _logger;
    private readonly string _pluginDirectory;
    private readonly JoinCoordinator _joinCoordinator;
    private readonly MainMenuUpdateCoordinator _coordinator = new();
    private readonly CancellationTokenSource _cts = new();

    private UIEngineComponent? _uiEngine;
    private IGameSessionsService? _sessionsService;
    private GameCoreScene? _coreScene;
    private IGameApp? _gameApp;
    private int _disposed;

    public MainMenuUpdateCoordinator Coordinator => _coordinator;

    public MainMenuUpdateOverlay(
        TogetherConfig config,
        TogetherLogger logger,
        string pluginDirectory,
        JoinCoordinator joinCoordinator)
    {
        _config = config;
        _logger = logger;
        _pluginDirectory = pluginDirectory;
        _joinCoordinator = joinCoordinator;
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

            if (_sessionsService is null)
            {
                _sessionsService = engineEntity.Components.OfType<IGameSessionsService>().FirstOrDefault();
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"[MainMenuUI] Failed to attach to UIEngineComponent: {ex.Message}");
        }
    }

    private void StartBackgroundUpdateCheck()
    {
        (string? manifestUrl, bool autoCheckEnabled) = MainMenuUpdateCoordinator.ResolveUpdateSource(_config, _pluginDirectory);

        if (!autoCheckEnabled)
        {
            UpdateCheckResult disabledResult = new(
                UpdateCheckStatus.NotConfigured,
                "Automatische Updateprüfung deaktiviert",
                TogetherProductInfo.CandidateVersion,
                UpdateChannel.Alpha,
                null);
            _logger.Info("[MainMenuUI] Automatic update check skipped (AutoCheckUpdates=false).");
            _coordinator.PublishCheckResult(disabledResult);
            return;
        }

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

    public static void PlaceBadgeInRootPanel(Panel rootPanel, Control badge, string elementName = BadgeName)
    {
        for (int i = rootPanel.Children.Count - 1; i >= 0; i--)
        {
            if (rootPanel.Children[i] is Border existing && existing.Name == elementName)
            {
                rootPanel.Children.RemoveAt(i);
            }
        }

        if (rootPanel is Grid rootGrid)
        {
            int colCount = Math.Max(1, rootGrid.ColumnDefinitions.Count);
            int rowCount = Math.Max(1, rootGrid.RowDefinitions.Count);
            Grid.SetColumn(badge, 0);
            Grid.SetColumnSpan(badge, colCount);
            Grid.SetRow(badge, 0);
            Grid.SetRowSpan(badge, rowCount);
        }

        rootPanel.Children.Add(badge);
    }

    public static Border CreateUpdateBadgeControl(
        out TextBlock statusBlock,
        out Button updateBtn,
        out TextBox joinCodeBox,
        out Button joinBtn,
        out TextBlock joinStatusBlock)
    {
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

        statusBlock = new TextBlock
        {
            Text = "Updateprüfung läuft...",
            Foreground = Brushes.LightGray,
            FontSize = 11
        };
        stack.Children.Add(statusBlock);

        updateBtn = new Button
        {
            Content = "Aktualisieren und neu starten",
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(10, 4),
            Margin = new Thickness(0, 4, 0, 0),
            IsVisible = false
        };
        stack.Children.Add(updateBtn);

        stack.Children.Add(new Border
        {
            Height = 1,
            Background = new SolidColorBrush(Color.FromArgb(80, 140, 170, 220)),
            Margin = new Thickness(0, 6, 0, 4)
        });

        stack.Children.Add(new TextBlock
        {
            Text = "Mit Code beitreten",
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold
        });

        StackPanel joinRow = new()
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6
        };

        joinCodeBox = new TextBox
        {
            Watermark = "Code (z. B. ABCD-EFGH)",
            Width = 175
        };
        joinBtn = new Button
        {
            Content = "Beitreten",
            Padding = new Thickness(10, 4)
        };
        joinRow.Children.Add(joinCodeBox);
        joinRow.Children.Add(joinBtn);
        stack.Children.Add(joinRow);

        joinStatusBlock = new TextBlock
        {
            Text = "Bereit für Beitritt",
            Foreground = Brushes.LightGray,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 280
        };
        stack.Children.Add(joinStatusBlock);

        return new Border
        {
            Name = BadgeName,
            Background = new SolidColorBrush(Color.FromArgb(205, 18, 22, 30)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(140, 100, 160, 220)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 10),
            Margin = new Thickness(16),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = stack
        };
    }

    public static Border CreateUpdateBadgeControl(out TextBlock statusBlock, out Button updateBtn)
    {
        return CreateUpdateBadgeControl(out statusBlock, out updateBtn, out _, out _, out _);
    }

    private void AttachPanelToMainMenu(MainMenuScreen mainMenu)
    {
        if (mainMenu.Content is not Panel rootPanel)
        {
            return;
        }

        _logger.Info($"[MainMenuUI] MainMenuScreen opened (GameFeatureConfig.MultiplayerEnabled={GameFeatureConfig.MultiplayerEnabled}).");

        Border badge = CreateUpdateBadgeControl(
            out TextBlock statusBlock,
            out Button updateBtn,
            out TextBox joinCodeBox,
            out Button joinBtn,
            out TextBlock joinStatusBlock);
        PlaceBadgeInRootPanel(rootPanel, badge, BadgeName);

        ReleaseManifest? pendingManifest = null;
        long menuGen = 0;

        joinBtn.Click += async (_, _) =>
        {
            if (!_coordinator.IsMenuGenerationCurrent(menuGen))
            {
                return;
            }

            joinBtn.IsEnabled = false;
            joinStatusBlock.Text = "Suche Sitzung...";
            joinStatusBlock.Foreground = Brushes.LightSkyBlue;

            IGameSessionsService? sessions = ResolveSessionsService();
            IGameApp? gameApp = ResolveGameApp();
            JoinStateSnapshot res = await _joinCoordinator.TryJoinByCodeAsync(joinCodeBox.Text, sessions, gameApp).ConfigureAwait(false);

            Dispatcher.UIThread.Post(() =>
            {
                if (!_coordinator.IsMenuGenerationCurrent(menuGen))
                {
                    return;
                }

                joinStatusBlock.Text = res.StatusMessage;
                joinStatusBlock.Foreground = res.Phase switch
                {
                    JoinPhase.Succeeded => Brushes.LightGreen,
                    JoinPhase.Failed => Brushes.LightCoral,
                    _ => Brushes.LightSkyBlue
                };
                joinBtn.IsEnabled = !res.IsBusy;
            });
        };

        updateBtn.Click += async (_, _) =>
        {
            if (pendingManifest is null || !_coordinator.TryBeginUpdateAttempt(menuGen))
            {
                return;
            }

            updateBtn.IsEnabled = false;
            statusBlock.Text = $"Lade {pendingManifest.Version}...";

            MainMenuAttemptResult attemptResult = await ExecuteOrderedUpdateAndRestartCoreAsync(
                menuGen,
                pendingManifest,
                () => _coreScene?.GameServer is not null || _coreScene?.GameClient is not null,
                _pluginDirectory,
                () => TogetherUpdater.DownloadAndVerifyPackageAsync(
                    pendingManifest,
                    _cts.Token,
                    installedGameBuild: typeof(Keen.Game2.Simulation.GameFeatureConfig).Assembly.GetName().Version?.ToString() ?? "unknown"),
                (launcherExe, pid, stagedZip, game2Dir, launcherDir, manifest) =>
                    ExternalUpdateHelper.TrySpawnExternalApply(launcherExe, pid, stagedZip, game2Dir, launcherDir, manifest, "game"),
                () => ResolveGameApp()?.ExitGame(),
                _coordinator).ConfigureAwait(false);

            Dispatcher.UIThread.Post(() =>
            {
                if (!_coordinator.IsMenuGenerationCurrent(menuGen))
                {
                    return;
                }

                statusBlock.Text = attemptResult.StatusText;
                updateBtn.IsEnabled = attemptResult.ButtonShouldBeEnabled;
            });
        };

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

        mainMenu.OnDisposing += _ =>
        {
            _coordinator.InvalidateOpenMenu(menuGen);
            _joinCoordinator.InvalidatePendingAttempts();
        };
    }

    private IGameSessionsService? ResolveSessionsService()
    {
        if (_sessionsService is not null)
        {
            return _sessionsService;
        }

        if (_coreScene is not null)
        {
            _sessionsService = _coreScene.Engine?.Components.OfType<IGameSessionsService>().FirstOrDefault();
            if (_sessionsService is null)
            {
                _coreScene.ForEach<IGameSessionsService>(svc => _sessionsService = svc);
            }
        }

        return _sessionsService;
    }

    internal static async Task<MainMenuAttemptResult> ExecuteOrderedUpdateAndRestartCoreAsync(
        long menuGen,
        ReleaseManifest manifest,
        Func<bool> isWorldLoaded,
        string pluginDirectory,
        Func<Task<UpdateDownloadResult>> downloadFunc,
        Func<string, int, string, string, string, ReleaseManifest, bool> spawnHelperFunc,
        Action invokeExitGame,
        MainMenuUpdateCoordinator coordinator)
    {
        string? downloadedZip = null;
        bool shutdownInitiated = false;
        string finalStatus;

        try
        {
            if (isWorldLoaded())
            {
                finalStatus = "Bitte zuerst die laufende Welt verlassen.";
            }
            else
            {
                UpdateDownloadResult dl = await downloadFunc().ConfigureAwait(false);
                if (!dl.Success || string.IsNullOrEmpty(dl.StagedZipPath))
                {
                    finalStatus = dl.Message;
                }
                else
                {
                    downloadedZip = dl.StagedZipPath;
                    string game2Dir = MainMenuUpdateCoordinator.ResolveGame2Directory(pluginDirectory);
                    LocalInstallRecord? rec = TogetherInstaller.TryLoadInstallRecord(game2Dir);
                    string launcherDir = rec?.LauncherDir ?? TogetherInstaller.GetDefaultLauncherDirectory();
                    string launcherExe = rec?.LauncherExePath ?? Path.Combine(launcherDir, "SE2Together.Launcher.exe");

                    if (!File.Exists(launcherExe))
                    {
                        finalStatus = "Together-Launcher nicht gefunden; bitte Setup erneut ausführen.";
                    }
                    else if (!spawnHelperFunc(launcherExe, Environment.ProcessId, downloadedZip, game2Dir, launcherDir, manifest))
                    {
                        finalStatus = "Externer Updatehelfer konnte nicht gestartet werden.";
                    }
                    else
                    {
                        shutdownInitiated = true;
                        downloadedZip = null; // Ownership transferred to external update helper.
                        finalStatus = "Spiel wird für Update geordnet beendet...";
                        Dispatcher.UIThread.Post(invokeExitGame);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            finalStatus = $"Update fehlgeschlagen: {ex.Message}";
        }
        finally
        {
            if (!shutdownInitiated && !string.IsNullOrEmpty(downloadedZip))
            {
                try
                {
                    if (File.Exists(downloadedZip))
                    {
                        File.Delete(downloadedZip);
                    }
                }
                catch
                {
                    // Best-effort temp cleanup.
                }
            }
        }

        return coordinator.CompleteUpdateAttempt(menuGen, shutdownInitiated, finalStatus);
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
