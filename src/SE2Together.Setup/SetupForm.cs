using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows.Forms;
using SE2Together.Distribution;

namespace SE2Together.Setup;

public sealed class SetupForm : Form
{
    private readonly Label _titleLabel;
    private readonly Label _subtitleLabel;
    private readonly Label _pathLabel;
    private readonly ComboBox _candidatesBox;
    private readonly Button _browseButton;
    private readonly Label _statusLabel;
    private readonly CheckBox _shortcutCheckBox;
    private readonly Button _installButton;
    private readonly Button _uninstallButton;
    private readonly Button _launchButton;

    private readonly ReleaseManifest? _embeddedManifest;
    private LocalInstallRecord? _lastInstallRecord;

    public SetupForm()
    {
        _embeddedManifest = LoadEmbeddedManifest();
        string ver = _embeddedManifest?.Version ?? "0.1.0-alpha.4";

        Text = $"Space Engineers 2 Together – Setup ({ver})";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 320);
        BackColor = Color.FromArgb(24, 28, 36);
        ForeColor = Color.WhiteSmoke;
        Font = new Font("Segoe UI", 9.5f);

        _titleLabel = new Label
        {
            Text = $"Space Engineers 2 Together (v{ver})",
            Font = new Font("Segoe UI", 14f, FontStyle.Bold),
            ForeColor = Color.White,
            Location = new Point(20, 16),
            AutoSize = true
        };

        _subtitleLabel = new Label
        {
            Text = "Offline-Erstinstallation für Plugin, Launcher und Verknüpfungen (Kanal: Alpha).",
            ForeColor = Color.LightGray,
            Location = new Point(20, 46),
            Size = new Size(520, 22)
        };

        _pathLabel = new Label
        {
            Text = "Erkannte Space-Engineers-2-Installation (Game2):",
            Location = new Point(20, 82),
            AutoSize = true
        };

        _candidatesBox = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDown,
            Location = new Point(20, 106),
            Size = new Size(424, 28),
            BackColor = Color.FromArgb(36, 42, 54),
            ForeColor = Color.White
        };
        _candidatesBox.TextChanged += (_, _) => UpdateStatusForSelectedPath();

        _browseButton = new Button
        {
            Text = "Durchsuchen...",
            Location = new Point(452, 105),
            Size = new Size(88, 29),
            BackColor = Color.FromArgb(45, 52, 66),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        _browseButton.Click += OnBrowseClicked;

        _shortcutCheckBox = new CheckBox
        {
            Text = "Desktop- und Startmenü-Verknüpfung für Together-Launcher erstellen",
            Checked = true,
            Location = new Point(20, 144),
            Size = new Size(520, 24)
        };

        _statusLabel = new Label
        {
            Text = "Suche Steam-Bibliotheken...",
            ForeColor = Color.LightSkyBlue,
            Location = new Point(20, 176),
            Size = new Size(520, 62)
        };

        _installButton = new Button
        {
            Text = "Installieren",
            Location = new Point(20, 254),
            Size = new Size(176, 42),
            BackColor = Color.FromArgb(46, 125, 50),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 10.5f, FontStyle.Bold)
        };
        _installButton.Click += OnInstallClicked;

        _uninstallButton = new Button
        {
            Text = "Deinstallieren",
            Location = new Point(208, 254),
            Size = new Size(146, 42),
            BackColor = Color.FromArgb(140, 50, 50),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        _uninstallButton.Click += OnUninstallClicked;

        _launchButton = new Button
        {
            Text = "Launcher öffnen",
            Location = new Point(366, 254),
            Size = new Size(174, 42),
            BackColor = Color.FromArgb(25, 118, 210),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Enabled = false
        };
        _launchButton.Click += OnLaunchClicked;

        Controls.AddRange(new Control[]
        {
            _titleLabel, _subtitleLabel, _pathLabel, _candidatesBox, _browseButton,
            _shortcutCheckBox, _statusLabel, _installButton, _uninstallButton, _launchButton
        });

        Load += (_, _) => DiscoverInstallations();
    }

    private void DiscoverInstallations()
    {
        _candidatesBox.Items.Clear();
        IReadOnlyList<GameInstallationCandidate> found = SteamGameLocator.DiscoverInstallations();
        foreach (GameInstallationCandidate cand in found)
        {
            _candidatesBox.Items.Add(cand.Game2Dir);
        }

        if (_candidatesBox.Items.Count > 0)
        {
            _candidatesBox.SelectedIndex = 0;
        }
        else
        {
            _statusLabel.ForeColor = Color.Khaki;
            _statusLabel.Text = "Keine Space-Engineers-2-Installation automatisch gefunden. Bitte den Game2-Ordner auswählen.";
        }
    }

    private void UpdateStatusForSelectedPath()
    {
        string path = _candidatesBox.Text.Trim();
        if (!SteamGameLocator.TryValidateGame2Directory(path, "Auswahl", out GameInstallationCandidate? cand) || cand is null)
        {
            _installButton.Enabled = false;
            _uninstallButton.Enabled = false;
            _statusLabel.ForeColor = Color.Khaki;
            _statusLabel.Text = "Bitte ein gültiges SpaceEngineers2\\Game2-Verzeichnis auswählen.";
            return;
        }

        _installButton.Enabled = true;
        _uninstallButton.Enabled = cand.HasTogetherInstalled;
        _installButton.Text = cand.HasTogetherInstalled ? "Aktualisieren / Reparieren" : "Installieren";

        LocalInstallRecord? existing = TogetherInstaller.TryLoadInstallRecord(cand.Game2Dir);
        string existingText = existing is not null
            ? $"Vorhanden: Together {existing.InstalledVersion} ({existing.Channel})"
            : (cand.HasTogetherInstalled ? "Vorhanden: SE2Together.dll" : "Noch nicht installiert");

        string legacyNote = cand.HasLegacyCoopFolder
            ? "\nHinweis: Alter Ordner SE2Coop4P vorhanden (bleibt unverändert)."
            : string.Empty;

        _statusLabel.ForeColor = Color.LightGreen;
        _statusLabel.Text = $"Spielbuild {cand.GameBuildVersion} erkannt. {existingText}.{legacyNote}";
    }

    private void OnBrowseClicked(object? sender, EventArgs e)
    {
        using FolderBrowserDialog dlg = new()
        {
            Description = "Bitte den SpaceEngineers2\\Game2-Ordner auswählen",
            UseDescriptionForTitle = true
        };

        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            _candidatesBox.Text = dlg.SelectedPath;
        }
    }

    private void OnInstallClicked(object? sender, EventArgs e)
    {
        string game2Dir = _candidatesBox.Text.Trim();
        string tempZip = Path.Combine(Path.GetTempPath(), $"SE2Together_SetupPayload_{Guid.NewGuid():N}.zip");
        try
        {
            if (_embeddedManifest is null)
            {
                _statusLabel.ForeColor = Color.LightCoral;
                _statusLabel.Text = "Eingebettetes Updatemanifest (Payload.manifest.json) fehlt in dieser Setup-Datei.";
                return;
            }

            if (!ExtractEmbeddedPayload(tempZip))
            {
                _statusLabel.ForeColor = Color.LightCoral;
                _statusLabel.Text = "Eingebettetes Installationspaket (Payload.zip) fehlt in dieser Setup-Datei.";
                return;
            }

            string? feedUrl = string.IsNullOrWhiteSpace(_embeddedManifest.FeedUrl) ? null : _embeddedManifest.FeedUrl;
            InstallOperationResult result = TogetherInstaller.InstallOrUpdateFromZip(
                tempZip,
                game2Dir,
                TogetherInstaller.GetDefaultLauncherDirectory(),
                manifest: _embeddedManifest,
                updateManifestUrl: feedUrl,
                createShortcuts: _shortcutCheckBox.Checked,
                allowSelfLauncherOverwrite: true);

            _statusLabel.ForeColor = result.Success ? Color.LightGreen : Color.LightCoral;
            _statusLabel.Text = result.Message;
            if (result.Success)
            {
                _lastInstallRecord = result.Record;
                _launchButton.Enabled = File.Exists(_lastInstallRecord?.LauncherExePath);
                UpdateStatusForSelectedPath();
            }
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    private void OnUninstallClicked(object? sender, EventArgs e)
    {
        string game2Dir = _candidatesBox.Text.Trim();
        DialogResult confirm = MessageBox.Show(this,
            "Space Engineers 2 Together (Plugin, Launcher und Verknüpfungen) wirklich entfernen?\nSpielstände und together_config.json bleiben erhalten.",
            "Deinstallation bestätigen",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);

        if (confirm != DialogResult.Yes)
        {
            return;
        }

        InstallOperationResult result = TogetherInstaller.Uninstall(game2Dir);
        _statusLabel.ForeColor = result.Success ? Color.LightGreen : Color.LightCoral;
        _statusLabel.Text = result.Message;
        _launchButton.Enabled = false;
        UpdateStatusForSelectedPath();
    }

    private void OnLaunchClicked(object? sender, EventArgs e)
    {
        string? exe = _lastInstallRecord?.LauncherExePath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? string.Empty,
            UseShellExecute = false
        });
        Close();
    }

    private static bool ExtractEmbeddedPayload(string destinationPath)
    {
        Assembly asm = typeof(SetupForm).Assembly;
        foreach (string resName in asm.GetManifestResourceNames())
        {
            if (resName.EndsWith("Payload.zip", StringComparison.OrdinalIgnoreCase))
            {
                using Stream? src = asm.GetManifestResourceStream(resName);
                if (src is null) return false;
                using FileStream dst = File.Create(destinationPath);
                src.CopyTo(dst);
                return true;
            }
        }
        return false;
    }

    private static ReleaseManifest? LoadEmbeddedManifest()
    {
        Assembly asm = typeof(SetupForm).Assembly;
        foreach (string resName in asm.GetManifestResourceNames())
        {
            if (resName.EndsWith("Payload.manifest.json", StringComparison.OrdinalIgnoreCase))
            {
                using Stream? src = asm.GetManifestResourceStream(resName);
                if (src is null) return null;
                return JsonSerializer.Deserialize<ReleaseManifest>(src, ReleaseManifest.JsonOptions);
            }
        }
        return null;
    }
}
