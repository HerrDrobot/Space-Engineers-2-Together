using System;
using System.Diagnostics;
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
/// Minimal MainMenu update indicator and one-click "Aktualisieren und neu starten" integration.
/// Runs update checks outside the game/UI tick and uses native IGameApp.ExitGame() for shutdown.
/// </summary>
public sealed class MainMenuUpdateOverlay : IDisposable
{
    private readonly TogetherConfig _config;
    private readonly TogetherLogger _logger;
    private readonly string _pluginDirectory;
    private readonly CancellationTokenSource _cts = new();

    private UIEngineComponent? _uiEngine;
    private GameCoreScene? _coreScene;
    private IGameApp? _gameApp;
    private UpdateCheckResult? _latestCheck;
    private bool _updateInProgress;
    private int _disposed;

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
        string? game2Dir = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(_pluginDirectory)));
        LocalInstallRecord? installRec = !string.IsNullOrEmpty(game2Dir)
            ? TogetherInstaller.TryLoadInstallRecord(game2Dir)
            : null;

        string? manifestUrl = !string.IsNullOrWhiteSpace(_config.UpdateRepository)
            ? _config.UpdateRepository
            : installRec?.UpdateManifestUrl;

        _ = Task.Run(async () =>
        {
            try
            {
                UpdateCheckResult result = await TogetherUpdater.CheckForUpdatesAsync(
                    manifestUrl,
                    TogetherProductInfo.CandidateVersion,
                    UpdateChannel.Alpha,
                    _cts.Token).ConfigureAwait(false);

                _latestCheck = result;
                _logger.Info($"[MainMenuUI] Background update check: Status={result.Status}, Message={result.Message}");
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

        UpdateCheckResult? check = _latestCheck;
        string statusText = check switch
        {
            null => "Updateprüfung läuft...",
            { Status: UpdateCheckStatus.NotConfigured } => "Updatequelle noch nicht eingerichtet",
            { Status: UpdateCheckStatus.UpdateAvailable, AvailableManifest: not null } => $"Update verfügbar: {check.AvailableManifest.Version}",
            _ => check.Message
        };

        bool hasUpdate = check?.Status == UpdateCheckStatus.UpdateAvailable && check.AvailableManifest is not null;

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
            Text = statusText,
            Foreground = hasUpdate ? Brushes.Cyan : Brushes.LightGray,
            FontSize = 11
        };
        stack.Children.Add(statusBlock);

        if (hasUpdate && check?.AvailableManifest is not null)
        {
            ReleaseManifest targetManifest = check.AvailableManifest;
            Button updateBtn = new()
            {
                Content = "Aktualisieren und neu starten",
                HorizontalAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 4),
                Margin = new Thickness(0, 4, 0, 0)
            };

            updateBtn.Click += async (_, _) =>
            {
                if (_updateInProgress)
                {
                    return;
                }
                _updateInProgress = true;
                updateBtn.IsEnabled = false;
                statusBlock.Text = $"Lade {targetManifest.Version}...";

                try
                {
                    await ExecuteOrderedUpdateAndRestartAsync(targetManifest, statusBlock);
                }
                catch (Exception ex)
                {
                    _updateInProgress = false;
                    updateBtn.IsEnabled = true;
                    statusBlock.Text = $"Update fehlgeschlagen: {ex.Message}";
                }
            };

            stack.Children.Add(updateBtn);
        }

        Border badge = new()
        {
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
    }

    private async Task ExecuteOrderedUpdateAndRestartAsync(ReleaseManifest manifest, TextBlock statusBlock)
    {
        // Only allow one-click restart from MainMenu when no world session is loaded.
        if (_coreScene?.GameServer is not null || _coreScene?.GameClient is not null)
        {
            Dispatcher.UIThread.Post(() => statusBlock.Text = "Bitte zuerst die laufende Welt verlassen.");
            _updateInProgress = false;
            return;
        }

        UpdateDownloadResult dl = await TogetherUpdater.DownloadAndVerifyPackageAsync(manifest, _cts.Token).ConfigureAwait(false);
        if (!dl.Success || string.IsNullOrEmpty(dl.StagedZipPath))
        {
            Dispatcher.UIThread.Post(() => statusBlock.Text = dl.Message);
            _updateInProgress = false;
            return;
        }

        string game2Dir = Path.GetFullPath(Path.Combine(_pluginDirectory, "..", ".."));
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

        _cts.Cancel();
        _cts.Dispose();

        if (_uiEngine is not null)
        {
            _uiEngine.ScreenManager.OnScreenOpened -= OnScreenOpened;
            _uiEngine = null;
        }
    }
}
