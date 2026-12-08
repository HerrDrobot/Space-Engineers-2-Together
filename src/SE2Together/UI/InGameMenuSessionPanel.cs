using System;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.Game2.Client.UI.Menu.InGameMenu;
using Keen.VRage.Core.EngineComponents;
using Keen.VRage.DCS.Components;
using Keen.VRage.UI.EngineComponents;
using Keen.VRage.UI.Screens;
using SE2Together.Core;
using SE2Together.Session;

namespace SE2Together.UI;

/// <summary>
/// Compact Together session status, join code, copy, and Steam invite panel inside InGameMenuScreen (ESC).
/// Reads only immutable HostLobbySnapshot instances and dispatches UI updates via Dispatcher.UIThread.
/// </summary>
public sealed class InGameMenuSessionPanel : IDisposable
{
    public const string PanelName = "SE2Together_InGameSessionPanel";

    private readonly NativeSessionBridge _bridge;
    private readonly TogetherLogger _logger;
    private readonly object _gate = new();

    private UIEngineComponent? _uiEngine;
    private long _menuGeneration;
    private Action<HostLobbySnapshot>? _activeUiUpdater;
    private int _disposed;

    public InGameMenuSessionPanel(NativeSessionBridge bridge, TogetherLogger logger)
    {
        _bridge = bridge;
        _logger = logger;
    }

    public void AttachToEngineBuilder(EngineBuilder engineBuilder)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        engineBuilder.EntityBuilder.OnEntityAllocatedCallback += OnEngineEntityAllocated;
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
                _bridge.HostLobbyChanged += OnHostLobbyChanged;
                _logger.Info("[InGameMenuUI] Subscribed to ScreenManager.OnScreenOpened and HostLobbyChanged.");
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"[InGameMenuUI] Failed to attach to UIEngineComponent: {ex.Message}");
        }
    }

    private void OnHostLobbyChanged(HostLobbySnapshot snapshot)
    {
        Action<HostLobbySnapshot>? updater;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            updater = _activeUiUpdater;
        }

        updater?.Invoke(snapshot);
    }

    private void OnScreenOpened(ScreenView screen)
    {
        if (Volatile.Read(ref _disposed) != 0 || screen is not InGameMenuScreen inGameMenu)
        {
            return;
        }

        try
        {
            AttachPanel(inGameMenu);
        }
        catch (Exception ex)
        {
            _logger.Warn($"[InGameMenuUI] Failed to attach session panel to InGameMenuScreen: {ex.Message}");
        }
    }

    public static Border CreateSessionPanelControl(
        out TextBlock headerBlock,
        out TextBlock statusBlock,
        out TextBlock detailsBlock,
        out TextBlock codeBlock,
        out Button copyBtn,
        out Button inviteBtn,
        out TextBlock feedbackBlock)
    {
        StackPanel stack = new() { Spacing = 4 };

        headerBlock = new TextBlock
        {
            Text = TogetherProductInfo.ProductName,
            Foreground = Brushes.White,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold
        };
        stack.Children.Add(headerBlock);

        statusBlock = new TextBlock
        {
            Text = "Sitzungsstatus wird geladen...",
            Foreground = Brushes.LightSkyBlue,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 310
        };
        stack.Children.Add(statusBlock);

        detailsBlock = new TextBlock
        {
            Text = string.Empty,
            Foreground = Brushes.LightGray,
            FontSize = 11
        };
        stack.Children.Add(detailsBlock);

        codeBlock = new TextBlock
        {
            Text = "Beitrittscode: -",
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = FontWeight.Bold
        };
        stack.Children.Add(codeBlock);

        StackPanel buttonRow = new()
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(0, 4, 0, 0)
        };

        copyBtn = new Button
        {
            Content = "Code kopieren",
            Padding = new Thickness(8, 4),
            IsEnabled = false
        };
        inviteBtn = new Button
        {
            Content = "Steam-Freund einladen",
            Padding = new Thickness(8, 4),
            IsEnabled = false
        };
        buttonRow.Children.Add(copyBtn);
        buttonRow.Children.Add(inviteBtn);
        stack.Children.Add(buttonRow);

        feedbackBlock = new TextBlock
        {
            Text = string.Empty,
            Foreground = Brushes.Khaki,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 310,
            IsVisible = false
        };
        stack.Children.Add(feedbackBlock);

        return new Border
        {
            Name = PanelName,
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

    public static void ApplySnapshotToControls(
        HostLobbySnapshot snap,
        TextBlock headerBlock,
        TextBlock statusBlock,
        TextBlock detailsBlock,
        TextBlock codeBlock,
        Button copyBtn,
        Button inviteBtn)
    {
        if (snap.Role == SessionRole.Client)
        {
            headerBlock.Text = $"{TogetherProductInfo.ProductName} – Client";
            statusBlock.Text = snap.StatusMessage ?? "Mit Host-Sitzung verbunden";
            statusBlock.Foreground = Brushes.LightGreen;
            detailsBlock.Text = $"Typ: {snap.SessionTypeName}";
            codeBlock.IsVisible = false;
            copyBtn.IsVisible = false;
            inviteBtn.IsVisible = false;
            return;
        }

        if (snap.Role != SessionRole.Host || snap.Phase == HostLobbyPhase.None)
        {
            headerBlock.Text = TogetherProductInfo.ProductName;
            statusBlock.Text = snap.StatusMessage ?? "Keine aktive Mehrspielersitzung";
            statusBlock.Foreground = Brushes.LightGray;
            detailsBlock.Text = string.Empty;
            codeBlock.IsVisible = false;
            copyBtn.IsEnabled = false;
            inviteBtn.IsEnabled = false;
            return;
        }

        headerBlock.Text = $"{TogetherProductInfo.ProductName} – Host";
        statusBlock.Text = snap.StatusMessage ?? snap.Phase.ToString();
        statusBlock.Foreground = snap.Phase switch
        {
            HostLobbyPhase.Ready => Brushes.LightGreen,
            HostLobbyPhase.DummyOrOffline or HostLobbyPhase.Faulted => Brushes.LightCoral,
            _ => Brushes.Khaki
        };
        detailsBlock.Text = $"Sichtbarkeit: {snap.EffectiveVisibility} | Max. Spieler: {snap.MaxPlayers}";

        bool hasCode = !string.IsNullOrEmpty(snap.JoinCodeDisplay);
        codeBlock.IsVisible = true;
        codeBlock.Text = hasCode
            ? $"Beitrittscode: {snap.JoinCodeDisplay}"
            : (snap.Phase == HostLobbyPhase.DummyOrOffline ? "Beitrittscode: nicht verfügbar" : "Beitrittscode: wird erzeugt...");

        copyBtn.IsVisible = true;
        copyBtn.IsEnabled = hasCode;

        inviteBtn.IsVisible = true;
        inviteBtn.IsEnabled = snap.IsLobby && snap.HasValidSteamLobbyId;
    }

    private void AttachPanel(InGameMenuScreen inGameMenu)
    {
        if (inGameMenu.Content is not Panel rootPanel)
        {
            return;
        }

        Border panel = CreateSessionPanelControl(
            out TextBlock headerBlock,
            out TextBlock statusBlock,
            out TextBlock detailsBlock,
            out TextBlock codeBlock,
            out Button copyBtn,
            out Button inviteBtn,
            out TextBlock feedbackBlock);

        MainMenuUpdateOverlay.PlaceBadgeInRootPanel(rootPanel, panel, PanelName);

        long myGen;
        lock (_gate)
        {
            myGen = ++_menuGeneration;
            _activeUiUpdater = snap =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsGenerationCurrent(myGen)) return;
                    ApplySnapshotToControls(snap, headerBlock, statusBlock, detailsBlock, codeBlock, copyBtn, inviteBtn);
                });
            };
        }

        copyBtn.Click += async (_, _) =>
        {
            if (!IsGenerationCurrent(myGen)) return;
            string? code = _bridge.LobbySnapshot.JoinCodeDisplay;
            if (string.IsNullOrEmpty(code))
            {
                feedbackBlock.Text = "Kein Beitrittscode verfügbar.";
                feedbackBlock.IsVisible = true;
                return;
            }

            try
            {
                var clipboard = TopLevel.GetTopLevel(panel)?.Clipboard;
                if (clipboard is not null)
                {
                    await clipboard.SetTextAsync(code);
                    feedbackBlock.Text = $"Code '{code}' kopiert.";
                    feedbackBlock.Foreground = Brushes.LightGreen;
                    feedbackBlock.IsVisible = true;
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.Warn($"[InGameMenuUI] Clipboard copy failed: {ex.Message}");
            }

            feedbackBlock.Text = $"Bitte Code manuell abschreiben: {code}";
            feedbackBlock.Foreground = Brushes.Khaki;
            feedbackBlock.IsVisible = true;
        };

        inviteBtn.Click += (_, _) =>
        {
            if (!IsGenerationCurrent(myGen)) return;
            bool ok = _bridge.TryInviteSteamFriend(out string msg);
            feedbackBlock.Text = msg;
            feedbackBlock.Foreground = ok ? Brushes.LightGreen : Brushes.Khaki;
            feedbackBlock.IsVisible = true;
        };

        ApplySnapshotToControls(_bridge.LobbySnapshot, headerBlock, statusBlock, detailsBlock, codeBlock, copyBtn, inviteBtn);

        inGameMenu.OnDisposing += _ =>
        {
            lock (_gate)
            {
                if (_menuGeneration == myGen)
                {
                    _menuGeneration++;
                    _activeUiUpdater = null;
                }
            }
        };
    }

    private bool IsGenerationCurrent(long expectedGen)
    {
        lock (_gate)
        {
            return Volatile.Read(ref _disposed) == 0 && _menuGeneration == expectedGen;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            _menuGeneration++;
            _activeUiUpdater = null;
        }

        _bridge.HostLobbyChanged -= OnHostLobbyChanged;

        if (_uiEngine is not null)
        {
            _uiEngine.ScreenManager.OnScreenOpened -= OnScreenOpened;
            _uiEngine = null;
        }
    }
}
