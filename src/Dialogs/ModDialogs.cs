using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using JStarsModLoader.Core;

namespace JStarsModLoader.Dialogs;

public static class DarkWindowHelper
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void EnableDarkTitleBar(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int enabled = 1;
            // DWMWA_USE_IMMERSIVE_DARK_MODE = 20 (Win11 / Win10 20H1+), fallback 19
            if (DwmSetWindowAttribute(hwnd, 20, ref enabled, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(hwnd, 19, ref enabled, sizeof(int));
            }
        };
    }
}

public sealed class InputDialog : Window
{
    private readonly System.Windows.Controls.TextBox inputBox;
    private readonly System.Windows.Controls.CheckBox? checkBox;

    public string Value => inputBox.Text.Trim();
    public bool OptionChecked => checkBox?.IsChecked == true;

    public InputDialog(string title, string prompt, string defaultValue = "", string? optionalCheckLabel = null, bool defaultChecked = true)
    {
        Title = title;
        Width = 430;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["BgRoot"];
        Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["TextPrimary"];
        DarkWindowHelper.EnableDarkTitleBar(this);

        var stack = new StackPanel { Margin = new Thickness(18) };
        stack.Children.Add(new TextBlock
        {
            Text = prompt,
            FontSize = 13,
            Margin = new Thickness(0, 0, 0, 8),
            TextWrapping = TextWrapping.Wrap,
        });

        inputBox = new System.Windows.Controls.TextBox
        {
            Text = defaultValue,
            Style = (Style)System.Windows.Application.Current.Resources["DarkTextBox"],
            Margin = new Thickness(0, 0, 0, 12),
        };
        stack.Children.Add(inputBox);

        if (!string.IsNullOrEmpty(optionalCheckLabel))
        {
            checkBox = new System.Windows.Controls.CheckBox
            {
                Content = optionalCheckLabel,
                IsChecked = defaultChecked,
                Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["TextSecondary"],
                Margin = new Thickness(0, 0, 0, 14),
            };
            stack.Children.Add(checkBox);
        }

        var btnRow = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
        };
        var cancel = new System.Windows.Controls.Button
        {
            Content = "Cancel",
            IsCancel = true,
            Style = (Style)System.Windows.Application.Current.Resources["DarkButton"],
            Margin = new Thickness(0, 0, 8, 0),
            MinWidth = 84,
        };
        var ok = new System.Windows.Controls.Button
        {
            Content = "OK",
            IsDefault = true,
            Style = (Style)System.Windows.Application.Current.Resources["PrimaryButton"],
            MinWidth = 84,
        };
        ok.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(inputBox.Text)) return;
            DialogResult = true;
            Close();
        };

        btnRow.Children.Add(cancel);
        btnRow.Children.Add(ok);
        stack.Children.Add(btnRow);
        Content = stack;
        Loaded += (_, _) => { inputBox.Focus(); inputBox.SelectAll(); };
    }
}

public sealed class ModMetadataDialog : Window
{
    private readonly System.Windows.Controls.TextBox nameBox;
    private readonly System.Windows.Controls.TextBox authorBox;
    private readonly System.Windows.Controls.TextBox versionBox;
    private readonly System.Windows.Controls.ComboBox categoryBox;
    private readonly System.Windows.Controls.ComboBox modTypeBox;
    private readonly System.Windows.Controls.ComboBox baseFighterBox;
    private readonly System.Windows.Controls.ComboBox baseMapBox;
    private readonly StackPanel baseFighterPanel;
    private readonly StackPanel baseMapPanel;
    private readonly System.Windows.Controls.TextBox descBox;
    private readonly System.Windows.Controls.TextBox logoBox;
    private readonly System.Windows.Controls.TextBox bannerBox;

    public string ModName => nameBox.Text.Trim();
    public string ModAuthor => authorBox.Text.Trim();
    public string ModVersion => versionBox.Text.Trim();
    public string ModCategory => categoryBox.SelectedItem?.ToString() ?? "Other";
    public string ModType => modTypeBox.SelectedIndex switch
    {
        1 => "character",
        2 => "map",
        _ => "replacement",
    };
    public int BaseCharacterId => baseFighterBox.SelectedIndex >= 0 ? GameSpec.PlayableFighters[baseFighterBox.SelectedIndex].Id : 0;
    public int BaseMapId => baseMapBox.SelectedIndex >= 0 ? GameSpec.Stages[baseMapBox.SelectedIndex].Id : 0;
    public string ModDescription => descBox.Text.Trim();
    public string? SelectedLogoSourcePath { get; private set; }
    public bool LogoCleared { get; private set; }
    public string? SelectedBannerSourcePath { get; private set; }
    public bool BannerCleared { get; private set; }

    public ModMetadataDialog(string title, ModManifest? existing = null, string? currentLogoPath = null, string? currentBannerPath = null)
    {
        Title = title;
        Width = 480;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["BgRoot"];
        Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["TextPrimary"];
        DarkWindowHelper.EnableDarkTitleBar(this);

        var tbStyle = (Style)System.Windows.Application.Current.Resources["DarkTextBox"];
        var stack = new StackPanel { Margin = new Thickness(18) };

        void AddLabel(string text) => stack.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["TextSecondary"],
            Margin = new Thickness(0, 6, 0, 4),
        });

        AddLabel("Mod Name");
        nameBox = new System.Windows.Controls.TextBox { Style = tbStyle, Text = existing?.Name ?? "" };
        stack.Children.Add(nameBox);

        var row = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });

        var authorPanel = new StackPanel();
        authorPanel.Children.Add(new TextBlock
        {
            Text = "Author",
            FontSize = 12,
            Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["TextSecondary"],
            Margin = new Thickness(0, 4, 0, 4),
        });
        authorBox = new System.Windows.Controls.TextBox { Style = tbStyle, Text = existing?.Author ?? Environment.UserName };
        authorPanel.Children.Add(authorBox);
        Grid.SetColumn(authorPanel, 0);
        row.Children.Add(authorPanel);

        var verPanel = new StackPanel();
        verPanel.Children.Add(new TextBlock
        {
            Text = "Version",
            FontSize = 12,
            Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["TextSecondary"],
            Margin = new Thickness(0, 4, 0, 4),
        });
        versionBox = new System.Windows.Controls.TextBox { Style = tbStyle, Text = existing?.Version ?? "1.0.0" };
        verPanel.Children.Add(versionBox);
        Grid.SetColumn(verPanel, 2);
        row.Children.Add(verPanel);
        stack.Children.Add(row);

        AddLabel("Mod Type");
        modTypeBox = new System.Windows.Controls.ComboBox
        {
            ItemsSource = new[]
            {
                "Asset Replacement (Replaces existing CPK/loose files)",
                "Add-on Character (Native Character Select Grid — Page 07/07+)",
                "Add-on Map (Native Stage Select < Stage Name > Carousel)",
            },
            SelectedIndex = existing?.ModType?.ToLowerInvariant() switch
            {
                "character" => 1,
                "map" => 2,
                _ => 0,
            },
            FontSize = 12.5,
        };
        stack.Children.Add(modTypeBox);

        baseFighterPanel = new StackPanel();
        baseFighterPanel.Children.Add(new TextBlock
        {
            Text = "Base Character Engine Slot (moveset/fighter ID used when selected)",
            FontSize = 12,
            Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["TextSecondary"],
            Margin = new Thickness(0, 6, 0, 4),
        });
        baseFighterBox = new System.Windows.Controls.ComboBox
        {
            ItemsSource = GameSpec.PlayableFighters.Select(f => $"{f.Id:D3} — {f.Name}").ToList(),
            FontSize = 12.5,
        };
        int curFIdx = 0;
        if (existing != null)
        {
            for (int i = 0; i < GameSpec.PlayableFighters.Count; i++)
                if (GameSpec.PlayableFighters[i].Id == existing.BaseCharacterId) { curFIdx = i; break; }
        }
        baseFighterBox.SelectedIndex = curFIdx;
        baseFighterPanel.Children.Add(baseFighterBox);
        stack.Children.Add(baseFighterPanel);

        baseMapPanel = new StackPanel();
        baseMapPanel.Children.Add(new TextBlock
        {
            Text = "Base Map Engine Slot (map ID used when selected)",
            FontSize = 12,
            Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["TextSecondary"],
            Margin = new Thickness(0, 6, 0, 4),
        });
        baseMapBox = new System.Windows.Controls.ComboBox
        {
            ItemsSource = GameSpec.Stages.Select(s => $"map{s.Id:D2} — {s.Name}").ToList(),
            FontSize = 12.5,
        };
        int curMIdx = 0;
        if (existing != null)
        {
            for (int i = 0; i < GameSpec.Stages.Count; i++)
                if (GameSpec.Stages[i].Id == existing.BaseMapId) { curMIdx = i; break; }
        }
        baseMapBox.SelectedIndex = curMIdx;
        baseMapPanel.Children.Add(baseMapBox);
        stack.Children.Add(baseMapPanel);

        void SyncTypePanels()
        {
            baseFighterPanel.Visibility = modTypeBox.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            baseMapPanel.Visibility = modTypeBox.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        }
        modTypeBox.SelectionChanged += (_, _) => SyncTypePanels();
        SyncTypePanels();

        AddLabel("Category");
        categoryBox = new System.Windows.Controls.ComboBox
        {
            ItemsSource = new[] { "Character", "Stage", "Audio", "UI / Visual", "Movie / Loose", "Gameplay", "Other" },
            SelectedItem = existing?.Category ?? "Character",
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 12.5,
        };
        if (categoryBox.SelectedIndex < 0) categoryBox.SelectedIndex = 6;
        stack.Children.Add(categoryBox);

        AddLabel("Mod Logo / Square Icon (optional — shown in Mods list)");
        var logoRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var clearLogoBtn = new System.Windows.Controls.Button
        {
            Content = "Clear",
            Style = (Style)System.Windows.Application.Current.Resources["DarkButton"],
            Margin = new Thickness(6, 0, 0, 0),
        };
        var browseLogoBtn = new System.Windows.Controls.Button
        {
            Content = "Choose Logo…",
            Style = (Style)System.Windows.Application.Current.Resources["DarkButton"],
            Margin = new Thickness(6, 0, 0, 0),
        };
        DockPanel.SetDock(clearLogoBtn, Dock.Right);
        DockPanel.SetDock(browseLogoBtn, Dock.Right);
        logoBox = new System.Windows.Controls.TextBox
        {
            Style = tbStyle,
            IsReadOnly = true,
            Text = !string.IsNullOrWhiteSpace(currentLogoPath) ? System.IO.Path.GetFileName(currentLogoPath) : "(None)",
        };
        browseLogoBtn.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select Mod Logo (Square Icon)",
                Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp|All Files|*.*",
            };
            if (dlg.ShowDialog(this) == true)
            {
                SelectedLogoSourcePath = dlg.FileName;
                LogoCleared = false;
                logoBox.Text = System.IO.Path.GetFileName(dlg.FileName);
            }
        };
        clearLogoBtn.Click += (_, _) =>
        {
            SelectedLogoSourcePath = null;
            LogoCleared = true;
            logoBox.Text = "(None)";
        };
        logoRow.Children.Add(clearLogoBtn);
        logoRow.Children.Add(browseLogoBtn);
        logoRow.Children.Add(logoBox);
        stack.Children.Add(logoRow);

        AddLabel("Mod Banner / Image Bar (optional — shown in Inspector)");
        var bannerRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var clearBannerBtn = new System.Windows.Controls.Button
        {
            Content = "Clear",
            Style = (Style)System.Windows.Application.Current.Resources["DarkButton"],
            Margin = new Thickness(6, 0, 0, 0),
        };
        var browseBannerBtn = new System.Windows.Controls.Button
        {
            Content = "Choose Banner…",
            Style = (Style)System.Windows.Application.Current.Resources["DarkButton"],
            Margin = new Thickness(6, 0, 0, 0),
        };
        DockPanel.SetDock(clearBannerBtn, Dock.Right);
        DockPanel.SetDock(browseBannerBtn, Dock.Right);
        bannerBox = new System.Windows.Controls.TextBox
        {
            Style = tbStyle,
            IsReadOnly = true,
            Text = !string.IsNullOrWhiteSpace(currentBannerPath) ? System.IO.Path.GetFileName(currentBannerPath) : "(None)",
        };
        browseBannerBtn.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select Mod Banner Image",
                Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp|All Files|*.*",
            };
            if (dlg.ShowDialog(this) == true)
            {
                SelectedBannerSourcePath = dlg.FileName;
                BannerCleared = false;
                bannerBox.Text = System.IO.Path.GetFileName(dlg.FileName);
            }
        };
        clearBannerBtn.Click += (_, _) =>
        {
            SelectedBannerSourcePath = null;
            BannerCleared = true;
            bannerBox.Text = "(None)";
        };
        bannerRow.Children.Add(clearBannerBtn);
        bannerRow.Children.Add(browseBannerBtn);
        bannerRow.Children.Add(bannerBox);
        stack.Children.Add(bannerRow);

        AddLabel("Description");
        descBox = new System.Windows.Controls.TextBox
        {
            Style = tbStyle,
            Text = existing?.Description ?? "",
            Height = 76,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 0, 14),
        };
        stack.Children.Add(descBox);

        var btnRow = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
        };
        var cancel = new System.Windows.Controls.Button
        {
            Content = "Cancel",
            IsCancel = true,
            Style = (Style)System.Windows.Application.Current.Resources["DarkButton"],
            Margin = new Thickness(0, 0, 8, 0),
            MinWidth = 88,
        };
        var ok = new System.Windows.Controls.Button
        {
            Content = "Save",
            IsDefault = true,
            Style = (Style)System.Windows.Application.Current.Resources["PrimaryButton"],
            MinWidth = 88,
        };
        ok.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text)) return;
            DialogResult = true;
            Close();
        };

        btnRow.Children.Add(cancel);
        btnRow.Children.Add(ok);
        stack.Children.Add(btnRow);

        Content = stack;
        Loaded += (_, _) => nameBox.Focus();
    }
}

public sealed class UpdateDialog : Window
{
    private readonly UpdateCheckResult info;
    private readonly string appRootDir;
    private readonly bool reapplyModdedRuntime;
    private readonly System.Windows.Controls.ProgressBar progressBar;
    private readonly TextBlock statusLabel;
    private readonly System.Windows.Controls.Button btnInstall;
    private readonly System.Windows.Controls.Button btnGitHub;
    private readonly System.Windows.Controls.Button btnClose;
    private CancellationTokenSource? downloadCts;
    private bool isDownloading;

    public bool UpdateLaunched { get; private set; }

    public UpdateDialog(UpdateCheckResult info, string appRootDir, bool reapplyModdedRuntime)
    {
        this.info = info;
        this.appRootDir = appRootDir;
        this.reapplyModdedRuntime = reapplyModdedRuntime;

        Title = info.UpdateAvailable
            ? $"Update Available — v{info.LatestVersion}"
            : "J-Stars Mod Loader — Up to Date";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["BgRoot"];
        Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["TextPrimary"];
        DarkWindowHelper.EnableDarkTitleBar(this);

        var root = new StackPanel { Margin = new Thickness(22) };

        // Header banner
        var headerCard = new Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(18, 24, 38)),
            BorderBrush = new SolidColorBrush(info.UpdateAvailable
                ? System.Windows.Media.Color.FromRgb(34, 197, 94)
                : System.Windows.Media.Color.FromRgb(51, 65, 85)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 12, 16, 12),
            Margin = new Thickness(0, 0, 0, 14),
        };
        var headerStack = new StackPanel();
        headerStack.Children.Add(new TextBlock
        {
            Text = info.UpdateAvailable
                ? $"NEW VERSION AVAILABLE: v{info.LatestVersion}"
                : $"YOU ARE UP TO DATE (v{info.CurrentVersion})",
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(info.UpdateAvailable
                ? System.Windows.Media.Color.FromRgb(74, 222, 128)
                : System.Windows.Media.Color.FromRgb(245, 183, 59)),
        });
        headerStack.Children.Add(new TextBlock
        {
            Text = info.UpdateAvailable
                ? $"Installed: v{info.CurrentVersion}  →  Latest: v{info.LatestVersion}  •  {info.ReleaseName}"
                : $"Latest GitHub Release on {info.Repo}: {info.TagName}",
            FontSize = 12,
            Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["TextSecondary"],
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        if (!string.IsNullOrEmpty(info.AssetName))
        {
            headerStack.Children.Add(new TextBlock
            {
                Text = $"Package: {info.AssetName} ({info.SizeText})  •  Your mods, backups & settings are never touched.",
                FontSize = 11.5,
                Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["TextMuted"],
                Margin = new Thickness(0, 4, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        headerCard.Child = headerStack;
        root.Children.Add(headerCard);

        // Release notes
        root.Children.Add(new TextBlock
        {
            Text = "RELEASE NOTES",
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["AccentGold"],
            Margin = new Thickness(0, 0, 0, 6),
        });
        var notesBorder = new Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(10, 13, 19)),
            BorderBrush = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["BorderBrushDark"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4),
            Height = 180,
            Margin = new Thickness(0, 0, 0, 14),
        };
        var notesBox = new System.Windows.Controls.TextBox
        {
            IsReadOnly = true,
            Text = info.ReleaseNotes,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = System.Windows.Media.Brushes.Transparent,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(203, 213, 225)),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8),
            FontSize = 12,
        };
        notesBorder.Child = notesBox;
        root.Children.Add(notesBorder);

        // Progress + status
        statusLabel = new TextBlock
        {
            Text = !info.UpdateAvailable
                ? "You already have the latest version installed. You can still reinstall if needed."
                : string.IsNullOrEmpty(info.DownloadUrl)
                    ? "No downloadable .zip asset was attached to this GitHub release. Click 'Open on GitHub' to download manually."
                    : "Click 'Download & Install Update' to update the app and Mod-Enabled runtime automatically.",
            FontSize = 12,
            Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["TextSecondary"],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        };
        root.Children.Add(statusLabel);

        progressBar = new System.Windows.Controls.ProgressBar
        {
            Height = 10,
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Visibility = Visibility.Collapsed,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 197, 94)),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 29, 44)),
            BorderThickness = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 14),
        };
        root.Children.Add(progressBar);

        // Action buttons
        var btnRow = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 2, 0, 0) };
        btnGitHub = new System.Windows.Controls.Button
        {
            Content = "Open on GitHub",
            Style = (Style)System.Windows.Application.Current.Resources["DarkButton"],
            MinWidth = 120,
        };
        btnGitHub.Click += (_, _) =>
        {
            string url = string.IsNullOrWhiteSpace(info.HtmlUrl) ? AppUpdater.GetReleasesPageUrl(info.Repo) : info.HtmlUrl;
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        };
        DockPanel.SetDock(btnGitHub, Dock.Left);
        btnRow.Children.Add(btnGitHub);

        var rightBtns = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
        };
        btnClose = new System.Windows.Controls.Button
        {
            Content = info.UpdateAvailable ? "Later" : "Close",
            Style = (Style)System.Windows.Application.Current.Resources["DarkButton"],
            Margin = new Thickness(0, 0, 8, 0),
            MinWidth = 88,
        };
        btnClose.Click += (_, _) =>
        {
            if (isDownloading)
            {
                downloadCts?.Cancel();
                return;
            }
            Close();
        };

        btnInstall = new System.Windows.Controls.Button
        {
            Content = info.UpdateAvailable ? "⬇ Download & Install Update" : "Reinstall This Version",
            Style = (Style)System.Windows.Application.Current.Resources[info.UpdateAvailable ? "PrimaryButton" : "DarkButton"],
            IsEnabled = !string.IsNullOrEmpty(info.DownloadUrl),
            MinWidth = 185,
        };
        btnInstall.Click += async (_, _) => await StartDownloadAndInstallAsync();

        rightBtns.Children.Add(btnClose);
        rightBtns.Children.Add(btnInstall);
        DockPanel.SetDock(rightBtns, Dock.Right);
        btnRow.Children.Add(rightBtns);
        root.Children.Add(btnRow);

        Content = root;
        Closing += (_, e) =>
        {
            if (isDownloading)
            {
                downloadCts?.Cancel();
            }
        };
    }

    private async System.Threading.Tasks.Task StartDownloadAndInstallAsync()
    {
        if (isDownloading || string.IsNullOrEmpty(info.DownloadUrl)) return;
        isDownloading = true;
        btnInstall.IsEnabled = false;
        btnClose.Content = "Cancel";
        progressBar.Visibility = Visibility.Visible;
        progressBar.IsIndeterminate = true;
        statusLabel.Text = $"Downloading {info.AssetName}…";

        downloadCts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<(long BytesReceived, long TotalBytes)>(p =>
            {
                if (p.TotalBytes > 0)
                {
                    progressBar.IsIndeterminate = false;
                    progressBar.Value = Math.Clamp((double)p.BytesReceived * 100.0 / p.TotalBytes, 0, 100);
                    statusLabel.Text = $"Downloading {info.AssetName}… {ModFileMapping.FormatBytes(p.BytesReceived)} / {ModFileMapping.FormatBytes(p.TotalBytes)} ({progressBar.Value:0}%)";
                }
                else
                {
                    progressBar.IsIndeterminate = true;
                    statusLabel.Text = $"Downloading {info.AssetName}… {ModFileMapping.FormatBytes(p.BytesReceived)}";
                }
            });

            string downloadedPath = await AppUpdater.DownloadUpdateFileAsync(
                info.DownloadUrl, info.AssetName, progress, downloadCts.Token);

            progressBar.IsIndeterminate = true;
            statusLabel.Text = "Extracting update & preparing safe restart…";

            await System.Threading.Tasks.Task.Run(() =>
                AppUpdater.StageAndLaunchUpdater(downloadedPath, appRootDir, reapplyModdedRuntime, info.LatestVersion));

            UpdateLaunched = true;
            isDownloading = false;
            DialogResult = true;
            Close();
        }
        catch (OperationCanceledException)
        {
            isDownloading = false;
            btnInstall.IsEnabled = true;
            btnClose.Content = info.UpdateAvailable ? "Later" : "Close";
            progressBar.Visibility = Visibility.Collapsed;
            statusLabel.Text = "Download cancelled.";
        }
        catch (Exception ex)
        {
            isDownloading = false;
            btnInstall.IsEnabled = true;
            btnClose.Content = info.UpdateAvailable ? "Later" : "Close";
            progressBar.Visibility = Visibility.Collapsed;
            statusLabel.Text = $"Update failed: {ex.Message}";
            System.Windows.MessageBox.Show(this, ex.Message, "Update Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            downloadCts?.Dispose();
            downloadCts = null;
        }
    }
}
