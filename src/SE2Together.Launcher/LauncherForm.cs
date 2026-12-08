using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SE2Together.Distribution;

namespace SE2Together.Launcher;

public sealed class LauncherForm : Form
{
    private readonly Label _titleLabel;
    private readonly Label _versionLabel;
    private readonly Label _gamePathLabel;
    private readonly Label _updateStatusLabel;
    private readonly Button _playButton;
    private readonly Button _updateButton;
    private readonly Button _checkUpdatesButton;
    private readonly Button _selectFolderButton;
    private readonly Button _openLogButton;

    private string _game2Dir = string.Empty;
    private LocalInstallRecord? _installRecord;
    private ReleaseManifest? _availableUpdate;
    private CancellationTokenSource? _updateCts;

    public LauncherForm()
    {
        Text = "Space Engineers 2 Together";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(520, 290);
        BackColor = Color.FromArgb(24, 28, 36);
        ForeColor = Color.WhiteSmoke;
        Font = new Font("Segoe UI", 9.5f);

        _titleLabel = new Label
        {
            Text = "Space Engineers 2 Together",
            Font = new Font("Segoe UI", 14f, FontStyle.Bold),
            ForeColor = Color.White,
            Location = new Point(20, 16),
            AutoSize = true
        };

        _versionLabel = new Label
        {
            Text = "Installierte Version: wird ermittelt...",
            Location = new Point(20, 52),
            Size = new Size(480, 22)
        };

        _gamePathLabel = new Label
        {
            Text = "Spielordner: wird gesucht...",
            ForeColor = Color.LightGray,
            Location = new Point(20, 76),
            Size = new Size(480, 22),
            AutoEllipsis = true
        };

        _updateStatusLabel = new Label
        {
            Text = "Updatestatus: wird geprüft...",
            ForeColor = Color.LightSkyBlue,
            Location = new Point(20, 108),
            Size = new Size(480, 38)
        };

        _playButton = new Button
        {
            Text = "Spielen",
            Location = new Point(20, 162),
            Size = new Size(220, 44),
            BackColor = Color.FromArgb(46, 125, 50),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 11f, FontStyle.Bold)
        };
        _playButton.Click += OnPlayClicked;

        _updateButton = new Button
        {
            Text = "Aktualisieren",
            Location = new Point(256, 162),
            Size = new Size(244, 44),
            BackColor = Color.FromArgb(25, 118, 210),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
            Enabled = false
        };
        _updateButton.Click += OnUpdateClicked;

        _checkUpdatesButton = new Button
        {
            Text = "Auf Updates prüfen",
            Location = new Point(20, 224),
            Size = new Size(150, 34),
            BackColor = Color.FromArgb(45, 52, 66),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        _checkUpdatesButton.Click += async (_, _) => await CheckForUpdatesAsync(isManual: true);

        _selectFolderButton = new Button
        {
            Text = "Spielordner wählen",
            Location = new Point(182, 224),
            Size = new Size(156, 34),
            BackColor = Color.FromArgb(45, 52, 66),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        _selectFolderButton.Click += OnSelectFolderClicked;

        _openLogButton = new Button
        {
            Text = "Log öffnen",
            Location = new Point(350, 224),
            Size = new Size(150, 34),
            BackColor = Color.FromArgb(45, 52, 66),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        _openLogButton.Click += OnOpenLogClicked;

        Controls.AddRange(new Control[]
        {
            _titleLabel, _versionLabel, _gamePathLabel, _updateStatusLabel,
            _playButton, _updateButton, _checkUpdatesButton, _selectFolderButton, _openLogButton
        });

        Load += async (_, _) =>
        {
            RefreshInstallationState();
            await CheckForUpdatesAsync(isManual: false);
        };
        FormClosing += (_, _) => _updateCts?.Cancel();
    }

    private void RefreshInstallationState()
    {
        if (string.IsNullOrEmpty(_game2Dir))
        {
            IReadOnlyList<GameInstallationCandidate> found = SteamGameLocator.DiscoverInstallations();
            foreach (GameInstallationCandidate cand in found)
            {
                if (cand.HasTogetherInstalled)
                {
                    _game2Dir = cand.Game2Dir;
                    break;
                }
            }
            if (string.IsNullOrEmpty(_game2Dir) && found.Count > 0)
            {
                _game2Dir = found[0].Game2Dir;
            }
        }

        if (string.IsNullOrEmpty(_game2Dir) ||
            !SteamGameLocator.TryValidateGame2Directory(_game2Dir, "Auswahl", out GameInstallationCandidate? validated) ||
            validated is null)
        {
            _versionLabel.Text = "Installierte Version: Kein gültiges Spielverzeichnis gefunden";
            _gamePathLabel.Text = "Spielordner: bitte manuell auswählen";
            _playButton.Enabled = false;
            return;
        }

        _game2Dir = validated.Game2Dir;
        _installRecord = TogetherInstaller.TryLoadInstallRecord(_game2Dir);
        string ver = _installRecord?.InstalledVersion ?? (validated.HasTogetherInstalled ? "unbekannt" : "nicht installiert");
        string channel = _installRecord?.Channel ?? "alpha";

        _versionLabel.Text = $"Installierte Version: {ver} (Kanal: {channel})";
        _gamePathLabel.Text = $"Spielordner: {_game2Dir}";
        _playButton.Enabled = validated.HasTogetherInstalled;
    }

    private async Task CheckForUpdatesAsync(bool isManual)
    {
        _updateCts?.Cancel();
        _updateCts = new CancellationTokenSource();
        CancellationToken ct = _updateCts.Token;

        _availableUpdate = null;
        _updateButton.Enabled = false;

        string installedVer = _installRecord?.InstalledVersion ?? "0.1.0-alpha.10";
        UpdateChannel channel = SemVerVersion.ParseChannel(_installRecord?.Channel);
        ResolvedUpdateSource source = UpdateSourceResolver.Resolve(_game2Dir);

        if (!isManual && !source.AutoCheckUpdates)
        {
            _updateStatusLabel.ForeColor = Color.Khaki;
            _updateStatusLabel.Text = "Updatestatus: Automatische Updateprüfung deaktiviert (manuell prüfbar).";
            return;
        }

        _updateStatusLabel.ForeColor = Color.LightSkyBlue;
        _updateStatusLabel.Text = "Updatestatus: Prüfe auf Updates...";

        UpdateCheckResult res = await TogetherUpdater.CheckForUpdatesAsync(source.FeedUrl, installedVer, channel, ct);
        if (IsDisposed) return;

        switch (res.Status)
        {
            case UpdateCheckStatus.NotConfigured:
                _updateStatusLabel.ForeColor = Color.Khaki;
                _updateStatusLabel.Text = "Updatestatus: Updatequelle noch nicht eingerichtet. Offline-Spielen ist bereit.";
                break;
            case UpdateCheckStatus.UpToDate:
                _updateStatusLabel.ForeColor = Color.LightGreen;
                _updateStatusLabel.Text = $"Updatestatus: {res.Message}";
                break;
            case UpdateCheckStatus.UpdateAvailable:
                _availableUpdate = res.AvailableManifest;
                _updateButton.Enabled = _availableUpdate is not null;
                _updateStatusLabel.ForeColor = Color.Cyan;
                _updateStatusLabel.Text = $"Updatestatus: {res.Message}";
                break;
            default:
                _updateStatusLabel.ForeColor = Color.LightCoral;
                _updateStatusLabel.Text = $"Updatestatus: {res.Message}";
                break;
        }
    }

    private void OnPlayClicked(object? sender, EventArgs e)
    {
        if (string.IsNullOrEmpty(_game2Dir))
        {
            return;
        }

        LaunchGameResult res = GameLauncherService.LaunchGame(_game2Dir);
        _updateStatusLabel.ForeColor = res.Success ? Color.LightGreen : Color.LightCoral;
        _updateStatusLabel.Text = res.Message;

        // Close Launcher cleanly once Space Engineers 2 has started so SE2Together.Launcher.exe
        // does not hold a file lock during later in-game updates.
        if (res.Success)
        {
            Close();
        }
    }

    private async void OnUpdateClicked(object? sender, EventArgs e)
    {
        if (_availableUpdate is null || string.IsNullOrEmpty(_game2Dir))
        {
            return;
        }

        if (TogetherInstaller.IsGameRunningForDirectory(_game2Dir))
        {
            _updateStatusLabel.ForeColor = Color.LightCoral;
            _updateStatusLabel.Text = "Space Engineers 2 läuft noch. Bitte zuerst das Spiel schließen.";
            return;
        }

        _updateButton.Enabled = false;
        _playButton.Enabled = false;
        _updateStatusLabel.ForeColor = Color.LightSkyBlue;
        _updateStatusLabel.Text = $"Lade Update {_availableUpdate.Version} herunter...";

        UpdateDownloadResult dl = await TogetherUpdater.DownloadAndVerifyPackageAsync(_availableUpdate);
        if (!dl.Success || string.IsNullOrEmpty(dl.StagedZipPath))
        {
            _updateStatusLabel.ForeColor = Color.LightCoral;
            _updateStatusLabel.Text = dl.Message;
            _playButton.Enabled = true;
            _updateButton.Enabled = true;
            return;
        }

        string launcherDir = _installRecord?.LauncherDir ?? AppContext.BaseDirectory;
        string? currentExe = Environment.ProcessPath;

        if (!string.IsNullOrEmpty(currentExe) && File.Exists(currentExe))
        {
            bool spawned = ExternalUpdateHelper.TrySpawnExternalApply(
                currentExe,
                Environment.ProcessId,
                dl.StagedZipPath,
                _game2Dir,
                launcherDir,
                _availableUpdate,
                restartTarget: "launcher");

            if (spawned)
            {
                Close();
                return;
            }
        }

        _updateStatusLabel.ForeColor = Color.LightCoral;
        _updateStatusLabel.Text = "Externer Updatehelfer konnte nicht gestartet werden.";
        _playButton.Enabled = true;
        _updateButton.Enabled = true;
    }

    private void OnSelectFolderClicked(object? sender, EventArgs e)
    {
        using FolderBrowserDialog dlg = new()
        {
            Description = "Bitte den SpaceEngineers2\\Game2-Ordner auswählen",
            UseDescriptionForTitle = true
        };

        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            if (SteamGameLocator.TryValidateGame2Directory(dlg.SelectedPath, "Manuell", out _))
            {
                _game2Dir = dlg.SelectedPath;
                RefreshInstallationState();
            }
            else
            {
                MessageBox.Show(this,
                    "In diesem Ordner wurden SpaceEngineers2.exe und VRage.Library.dll nicht gefunden.",
                    "Ungültiger Spielordner",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
    }

    private void OnOpenLogClicked(object? sender, EventArgs e)
    {
        if (string.IsNullOrEmpty(_game2Dir))
        {
            return;
        }

        string logPath = Path.Combine(TogetherInstaller.GetPluginDirectory(_game2Dir), "SE2Together.log");
        if (!File.Exists(logPath))
        {
            MessageBox.Show(this, "Es wurde noch keine SE2Together.log erstellt.", "Logdatei", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Process.Start(new ProcessStartInfo { FileName = logPath, UseShellExecute = true });
    }
}
