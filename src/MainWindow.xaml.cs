using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using JStarsModLoader.Core;
using JStarsModLoader.Dialogs;

namespace JStarsModLoader;

public sealed class CpkBrowserRow
{
    public required CpkFileEntry Entry { get; init; }
    public string CpkShortName => Entry.CpkShortName;
    public string RelativePath => Entry.RelativePath;
    public uint Id => Entry.Id;
    public string SizeText => ModFileMapping.FormatBytes(Entry.FileSize);
    public string ActiveMod { get; init; } = "";
}

public partial class MainWindow : Window
{
    private readonly ModManager manager;
    private readonly bool reapplyRuntimeOnStartup;
    private readonly string? updatedFromFlag;
    private bool suppressProfileEvent;
    private bool isBusy;
    private UpdateCheckResult? cachedUpdateResult;

    public MainWindow(string rootDir, bool reapplyRuntimeOnStartup = false, string? updatedVersion = null)
    {
        InitializeComponent();
        DarkWindowHelper.EnableDarkTitleBar(this);

        this.reapplyRuntimeOnStartup = reapplyRuntimeOnStartup;
        this.updatedFromFlag = updatedVersion;
        AppVersionText.Text = $"v{AppUpdater.AppVersion}";

        manager = new ModManager(rootDir);
        manager.Log += AppendLog;

        CategoryFilterCombo.ItemsSource = new[] { "All Categories", "Character", "Stage", "Audio", "UI / Visual", "Movie / Loose", "Gameplay", "Other" };
        CategoryFilterCombo.SelectedIndex = 0;

        CpkFilterCombo.ItemsSource = new[] { "All Archives", "character", "map", "battle", "sound", "progress", "patch", "game" };
        CpkFilterCombo.SelectedIndex = 0;

        Loaded += async (_, _) =>
        {
            manager.Initialize();

            if (this.reapplyRuntimeOnStartup && manager.HasModdedRuntimeBinary)
            {
                try
                {
                    manager.InstallModdedRuntime();
                    AppendLog($"[{DateTime.Now:HH:mm:ss}] Auto-refreshed Mod-Enabled jstars_runtime.exe after app update.");
                }
                catch (Exception ex)
                {
                    AppendLog($"[{DateTime.Now:HH:mm:ss}] WARN: Could not auto-refresh Mod-Enabled runtime after update: {ex.Message}");
                }
            }

            BindAllUi();

            if (!string.IsNullOrWhiteSpace(this.updatedFromFlag))
            {
                FooterStatusText.Text = $"✓ Updated to J-Stars Mod Loader v{AppUpdater.AppVersion}!";
                AppendLog($"[{DateTime.Now:HH:mm:ss}] Successfully updated to J-Stars Mod Loader v{AppUpdater.AppVersion}.");
            }

            string effectiveRepo = AppUpdater.ResolveEffectiveRepo(manager.Config.UpdateRepo, manager.RootDir);
            if (manager.Config.AutoCheckUpdates && !string.IsNullOrWhiteSpace(effectiveRepo))
            {
                await CheckForUpdatesAsync(interactive: false);
            }
        };
    }

    private void AppendLog(string message)
    {
        Dispatcher.Invoke(() =>
        {
            LogTextBox.AppendText(message + Environment.NewLine);
            LogTextBox.ScrollToEnd();
        });
    }

    private void SetBusy(bool busy, string? status = null)
    {
        isBusy = busy;
        BtnDeploy.IsEnabled = !busy;
        BtnDeployLaunch.IsEnabled = !busy;
        BtnRestoreVanilla.IsEnabled = !busy;
        if (status != null) FooterStatusText.Text = status;
    }

    private void BindAllUi()
    {
        // Validation badge
        var v = manager.LastValidation;
        if (v != null && v.IsValid)
        {
            GameStatusBadge.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(23, 42, 30));
            GameStatusBadge.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 197, 94));
            GameStatusText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(74, 222, 128));
            GameStatusText.Text = manager.IsPs3
                ? $"✓ PS3 Port {v.TitleId} v{v.AppVersion}{(manager.Ps3Info?.Built == true ? "" : " (not built yet)")} ({manager.AssetIndex.TotalCount:N0} assets)"
                : $"✓ {v.TitleId} v{v.AppVersion} Verified ({manager.AssetIndex.TotalCount:N0} assets)";
        }
        else
        {
            GameStatusBadge.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(45, 20, 24));
            GameStatusBadge.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 68, 68));
            GameStatusText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(252, 165, 165));
            GameStatusText.Text = manager.IsPs3
                ? "⚠ Select a built PS3 port folder (JSP Fan Revival) in Settings"
                : "⚠ Select valid CUSA01593 v01.02 folder in Settings";
        }

        // Deploy status badge
        if (manager.IsDeployed)
        {
            DeployStatusBadge.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(42, 33, 18));
            DeployStatusBadge.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 183, 59));
            DeployStatusText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(253, 224, 71));
            DeployStatusText.Text = $"MODDED{(manager.IsPs3 ? " (PS3)" : "")}: {manager.DeployedModCount} mod(s), {manager.DeployedFileCount} file(s)";
        }
        else
        {
            DeployStatusBadge.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(28, 34, 51));
            DeployStatusBadge.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(51, 65, 85));
            DeployStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondary");
            DeployStatusText.Text = "CLEAN VANILLA";
        }

        // Profiles
        suppressProfileEvent = true;
        ProfileCombo.ItemsSource = manager.Config.Profiles.Select(p => p.Name).ToList();
        ProfileCombo.SelectedItem = manager.Config.ActiveProfile;
        suppressProfileEvent = false;

        // Settings fields
        SettingsGameFolderBox.Text = manager.Config.GameFolder;
        SettingsLauncherExeBox.Text = manager.Config.LauncherExe;
        SettingsPs3PortBox.Text = manager.Config.Ps3PortFolder;
        SettingsHardlinkCheck.IsChecked = manager.Config.UseHardlinks;
        BindTargetUi();

        string effectiveRepo = AppUpdater.ResolveEffectiveRepo(manager.Config.UpdateRepo, manager.RootDir);
        SettingsUpdateRepoBox.Text = string.IsNullOrWhiteSpace(manager.Config.UpdateRepo) ? effectiveRepo : manager.Config.UpdateRepo;
        SettingsAutoUpdateCheck.IsChecked = manager.Config.AutoCheckUpdates;
        if (cachedUpdateResult == null)
        {
            UpdateStatusText.Text = string.IsNullOrWhiteSpace(effectiveRepo)
                ? $"Current version: v{AppUpdater.AppVersion}  •  Enter a GitHub repository above (e.g. YourName/J-Stars-Mod-Loader) to enable 1-click updates."
                : $"Current version: v{AppUpdater.AppVersion}  •  Update source: github.com/{effectiveRepo}";
        }

        if (!manager.HasModdedRuntimeBinary)
        {
            RuntimeStatusText.Text = "Mod-Enabled runtime (runtime/jstars_runtime_modded.exe) not found yet. Replacement mods work with stock Re:+; include the mod-enabled runtime to enable Add-on Characters/Maps & Expanded Geometry Memory Limits.";
            BtnActivateModRuntime.IsEnabled = false;
        }
        else if (manager.IsModdedRuntimeActive())
        {
            RuntimeStatusText.Text = "✓ Mod-Enabled Runtime ACTIVE — Add-on Characters (page 07/07+), Add-on Maps (Stage Select carousel), AND Expanded Geometry/VRAM/Main/Packet Memory Limits (45× geometry pool for high-poly models) are enabled!";
            BtnActivateModRuntime.IsEnabled = false;
        }
        else
        {
            RuntimeStatusText.Text = "Mod-Enabled Runtime is ready to install — unlocks Add-on Characters/Maps AND expands Geometry (_i.pak 540 KB → 24 MB), VRAM (64 MB+), Main (32 MB+), and Dynamic Packet limits for high-poly models.";
            BtnActivateModRuntime.IsEnabled = true;
        }

        RefreshModListView();
        RefreshCpkBrowser();
        UpdateFooterSummary();
    }

    private void BindTargetUi()
    {
        bool ps3 = manager.IsPs3;
        BtnTargetPs4.Style = (Style)FindResource(ps3 ? "DarkButton" : "PrimaryButton");
        BtnTargetPs3.Style = (Style)FindResource(ps3 ? "PrimaryButton" : "DarkButton");
        Ps3PathsPanel.Visibility = ps3 ? Visibility.Visible : Visibility.Collapsed;
        Ps4PathsPanel.Visibility = ps3 ? Visibility.Collapsed : Visibility.Visible;
        Ps4RuntimeCard.Visibility = ps3 ? Visibility.Collapsed : Visibility.Visible;
        Ps3HowPanel.Visibility = ps3 ? Visibility.Visible : Visibility.Collapsed;
        Ps4HowPanel.Visibility = ps3 ? Visibility.Collapsed : Visibility.Visible;
        BtnDeployLaunch.Content = ps3 ? "▶ Deploy & Launch PS3 Port" : "▶ Deploy & Launch Re:+";
        BtnOpenSaveDir.Content = ps3 ? "Open PS3 Port Save Folder" : "Open Re:+ Save Folder";
        CpkPathColumn.Header = ps3 ? "Relative Path (PS3_GAME/USRDIR/data/PS3/...)" : "Relative Path (data/PS4/...)";

        if (ps3)
        {
            var pi = manager.Ps3Info;
            TargetStatusText.Text = "Deploy writes mods to the PS3 port's own mods folder (mods.txt + mods\\<id>\\mod.json). " +
                "Only PS3-format replacement files that fit the original slot can load; PS4-format files and Add-on Characters/Maps are skipped with the reason in the Activity Log. The PS4 game folder is not touched.";
            Ps3DiscText.Text = pi == null ? "" :
                pi.IsValid
                    ? $"Disc: {pi.DiscFolder}  •  {pi.TitleId} v{pi.AppVersion}  •  {(pi.Built ? "built, ready to launch" : "not built yet: run run.cmd in the port folder")}{(pi.CanGrowArchives ? "  •  larger replacement files allowed (port patch active)" : "")}"
                    : string.Join("  ", pi.Errors);
        }
        else
        {
            TargetStatusText.Text = "Deploy masks CPK entries in the PS4 game folder and redirects them to loose files (J-Project Re:+). The PS3 port is not touched.";
            Ps3DiscText.Text = "";
        }
    }

    private void TargetPs4_Click(object sender, RoutedEventArgs e) => SwitchTarget(GameTargets.Ps4);
    private void TargetPs3_Click(object sender, RoutedEventArgs e) => SwitchTarget(GameTargets.Ps3);

    private void SwitchTarget(string target)
    {
        if (isBusy) return;
        manager.SetTarget(target);
        BindAllUi();
        FooterStatusText.Text = manager.IsPs3 ? "Target: PS3 port (JSP Fan Revival)." : "Target: PS4 (J-Project Re:+).";
    }

    private void BrowsePs3PortFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Select the PS3 port folder (JSP Fan Revival) that holds jsp-launcher.exe",
            SelectedPath = manager.Config.Ps3PortFolder,
            UseDescriptionForTitle = true,
        };
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        if (!Ps3Port.LooksLikePortFolder(dlg.SelectedPath))
        {
            System.Windows.MessageBox.Show(this, "That folder has no jsp-launcher.exe and firstrun.py. Pick the \"JSP Fan Revival\" folder of the PS3 port.",
                "PS3 Port Folder", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        manager.SetPs3PortFolder(dlg.SelectedPath);
        BindAllUi();
    }

    private void RefreshModListView()
    {
        var selected = ModsGrid.SelectedItem as ModEntry;
        string search = ModSearchBox.Text?.Trim() ?? "";
        string cat = CategoryFilterCombo.SelectedItem?.ToString() ?? "All Categories";

        IEnumerable<ModEntry> items = manager.Mods;
        if (cat != "All Categories")
            items = items.Where(m => string.Equals(m.Category, cat, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(search))
        {
            items = items.Where(m =>
                m.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                m.Author.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                m.Description.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                m.Files.Any(f => f.TargetRelativePath.Contains(search, StringComparison.OrdinalIgnoreCase)));
        }

        var list = items.ToList();
        ModsGrid.ItemsSource = list;
        EmptyModsBanner.Visibility = manager.Mods.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (selected != null && list.Contains(selected))
            ModsGrid.SelectedItem = selected;
        else if (list.Count > 0)
            ModsGrid.SelectedIndex = 0;
        else
            UpdateInspector(null);
    }

    private void UpdateInspector(ModEntry? mod)
    {
        if (mod == null)
        {
            InspectorBannerCard.Visibility = Visibility.Collapsed;
            InspectorBannerImage.Source = null;
            InspectorBannerBgBrush.ImageSource = null;
            InspectorLogoCard.Visibility = Visibility.Collapsed;
            InspectorLogoBrush.ImageSource = null;
            InspectorTitle.Text = "Select a mod to inspect";
            InspectorSubtitle.Text = "Priority #1 (top of list) wins file conflicts.";
            InspectorDesc.Text = "";
            InspectorConflictBox.Visibility = Visibility.Collapsed;
            InspectorFilesHeader.Text = "TARGET FILES";
            ModFilesGrid.ItemsSource = null;
            BtnSetModLogo.IsEnabled = BtnSetModBanner.IsEnabled = BtnEditMod.IsEnabled = BtnOpenModFolder.IsEnabled = BtnDeleteMod.IsEnabled = BtnConvertPs3.IsEnabled = false;
            return;
        }

        if (mod.HasBanner)
        {
            InspectorBannerImage.Source = mod.BannerImage;
            InspectorBannerBgBrush.ImageSource = mod.BannerImage;
            InspectorBannerCard.Visibility = Visibility.Visible;
        }
        else
        {
            InspectorBannerImage.Source = null;
            InspectorBannerBgBrush.ImageSource = null;
            InspectorBannerCard.Visibility = Visibility.Collapsed;
        }

        if (mod.HasLogo)
        {
            InspectorLogoBrush.ImageSource = mod.LogoImage;
            InspectorLogoCard.Visibility = Visibility.Visible;
        }
        else
        {
            InspectorLogoBrush.ImageSource = null;
            InspectorLogoCard.Visibility = Visibility.Collapsed;
        }

        InspectorTitle.Text = mod.Name;
        string modeDesc = mod.IsAddonCharacter
            ? $"Add-on Fighter (Base: {GameSpec.GetFighterName(mod.Manifest.BaseCharacterId)}) — Native Character Select Grid (Page 07/07+)"
            : mod.HasSeveralMaps
                ? $"{mod.MapCount} Add-on Maps ({string.Join(", ", mod.Stages().Select(s => s.Name))}) — Native Stage Select Carousel"
            : mod.IsAddonMap
                ? $"Add-on Map (Base: {GameSpec.GetStageName(mod.Manifest.BaseMapId)}) — Native Stage Select Carousel"
                : $"{mod.Category}  •  Priority #{mod.Priority}";
        InspectorSubtitle.Text = $"v{mod.Version}  •  by {mod.Author}  •  {modeDesc}";
        InspectorDesc.Text = string.IsNullOrWhiteSpace(mod.Description) ? "(No description)" : mod.Description;

        if (mod.HasConflicts)
        {
            InspectorConflictBox.Visibility = Visibility.Visible;
            InspectorConflictText.Text = $"⚠ {mod.ConflictCount} file conflict(s):\n{mod.ConflictSummary}";
        }
        else
        {
            InspectorConflictBox.Visibility = Visibility.Collapsed;
        }

        InspectorFilesHeader.Text = $"TARGET FILES ({mod.FileCount} • {mod.TotalSizeText})";
        ModFilesGrid.ItemsSource = mod.Files;
        BtnSetModLogo.IsEnabled = BtnSetModBanner.IsEnabled = BtnEditMod.IsEnabled = BtnOpenModFolder.IsEnabled = BtnDeleteMod.IsEnabled = true;
        BtnConvertPs3.IsEnabled = !string.Equals(mod.Manifest.Platform, "ps3", StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateFooterSummary()
    {
        // Sidebar & footer summary
        int enabled = manager.Mods.Count(m => m.IsEnabled);
        int addonChars = manager.Mods.Count(m => m.IsEnabled && m.IsAddonCharacter);
        int addonMaps = manager.Mods.Where(m => m.IsEnabled).Sum(m => m.MapCount);
        SideEnabledCount.Text = $"{enabled} / {manager.Mods.Count}";
        SideAddonCount.Text = $"{addonChars} Ch / {addonMaps} Map";
        SideConflictCount.Text = manager.Conflicts.Count.ToString();
        SideConflictCount.Foreground = manager.Conflicts.Count > 0
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(252, 211, 77))
            : (System.Windows.Media.Brush)FindResource("TextPrimary");
        SideAssetCount.Text = manager.AssetIndex.TotalCount.ToString("N0");

        FooterStatusText.Text = $"{enabled} of {manager.Mods.Count} mod(s) enabled  •  Profile: {manager.Config.ActiveProfile}";
        if (manager.Conflicts.Count > 0)
        {
            FooterConflictBadge.Visibility = Visibility.Visible;
            FooterConflictText.Text = $"⚠ {manager.Conflicts.Count} file conflict(s) — Priority #1 wins";
        }
        else
        {
            FooterConflictBadge.Visibility = Visibility.Collapsed;
            FooterConflictText.Text = "";
        }
    }

    private void RefreshCpkBrowser()
    {
        string cpkFilter = CpkFilterCombo.SelectedItem?.ToString() ?? "All Archives";
        string search = CpkSearchBox.Text?.Trim() ?? "";

        // Map active enabled mod overrides for quick visibility
        var activeWinners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in manager.Mods.Where(m => m.IsEnabled))
        {
            foreach (var f in mod.Files)
            {
                activeWinners.TryAdd(f.NormalizedTargetKey, mod.Name);
            }
        }

        IEnumerable<CpkFileEntry> query = manager.AssetIndex.AllEntries;
        if (cpkFilter != "All Archives")
            query = query.Where(e => string.Equals(e.CpkShortName, cpkFilter, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(search))
            query = query.Where(e => e.RelativePath.Contains(search, StringComparison.OrdinalIgnoreCase));

        var rows = query.Select(e => new CpkBrowserRow
        {
            Entry = e,
            ActiveMod = activeWinners.TryGetValue(e.NormalizedKey, out var owner) ? $"✓ {owner}" : "",
        }).ToList();

        CpkBrowserGrid.ItemsSource = rows;
        CpkCountText.Text = $"{rows.Count:N0} / {manager.AssetIndex.TotalCount:N0} assets";
    }

    // --- NAVIGATION & EVENT HANDLERS ---

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageMods == null) return;
        PageMods.Visibility = NavMods.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageCpk.Visibility = NavCpk.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageLog.Visibility = NavLog.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ModsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateInspector(ModsGrid.SelectedItem as ModEntry);

    private void ModCheckBox_Click(object sender, RoutedEventArgs e)
    {
        manager.RecalculateConflicts();
        manager.SaveConfig();
        UpdateInspector(ModsGrid.SelectedItem as ModEntry);
        UpdateFooterSummary();
        RefreshCpkBrowser();
    }

    private void ModFilter_Changed(object sender, EventArgs e)
    {
        if (IsLoaded) RefreshModListView();
    }

    private void CpkFilter_Changed(object sender, EventArgs e)
    {
        if (IsLoaded) RefreshCpkBrowser();
    }

    private void CpkBrowserGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var row = CpkBrowserGrid.SelectedItem as CpkBrowserRow;
        BtnExtractAsset.IsEnabled = BtnCreateModFromAsset.IsEnabled = row != null;
        if (row == null)
        {
            CpkInspectorText.Text = "Select any game asset to inspect its internal format or extract it into a new mod.";
            return;
        }
        try
        {
            string info = CpkArchive.InspectFileHeader(row.Entry);
            CpkInspectorText.Text = $"{row.Entry.CpkFileName}  |  Offset: 0x{row.Entry.AbsoluteOffset:X}  |  {row.Entry.FileSize:N0} B  |  {info}";
        }
        catch (Exception ex)
        {
            CpkInspectorText.Text = $"Could not inspect header: {ex.Message}";
        }
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e)
    {
        if (ModsGrid.SelectedItem is ModEntry mod)
        {
            manager.MoveMod(mod, -1);
            RefreshModListView();
            ModsGrid.SelectedItem = mod;
            UpdateFooterSummary();
            RefreshCpkBrowser();
        }
    }

    private void MoveDown_Click(object sender, RoutedEventArgs e)
    {
        if (ModsGrid.SelectedItem is ModEntry mod)
        {
            manager.MoveMod(mod, +1);
            RefreshModListView();
            ModsGrid.SelectedItem = mod;
            UpdateFooterSummary();
            RefreshCpkBrowser();
        }
    }

    private void RefreshMods_Click(object sender, RoutedEventArgs e)
    {
        manager.RefreshAll();
        BindAllUi();
    }

    private void InstallModFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Install J-Stars Mod (.zip, .cpk, .pak, .awb, .acb, .mp4, .png)",
            Filter = "Supported Mod Files|*.zip;*.cpk;*.pak;*.awb;*.acb;*.mp4;*.png|All Files|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        InstallPaths(dlg.FileNames);
    }

    private void InstallModFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Select a mod folder to install into the Mod Loader",
            UseDescriptionForTitle = true,
        };
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        InstallPaths(new[] { dlg.SelectedPath });
    }

    private void Window_DragEnter(object sender, System.Windows.DragEventArgs e)
    {
        if (!isBusy && e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
            DragDropOverlay.Visibility = Visibility.Visible;
    }

    private void Window_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        DragDropOverlay.Visibility = Visibility.Collapsed;
    }

    private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (!isBusy && e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
            DragDropOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            e.Effects = System.Windows.DragDropEffects.None;
            DragDropOverlay.Visibility = Visibility.Collapsed;
        }
        e.Handled = true;
    }

    private void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        DragDropOverlay.Visibility = Visibility.Collapsed;
        if (isBusy) return;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] paths && paths.Length > 0)
        {
            NavMods.IsChecked = true;
            InstallPaths(paths);
        }
    }

    private async void InstallPaths(string[] paths)
    {
        SetBusy(true, "Installing mod(s)...");
        ModEntry? lastInstalled = null;
        try
        {
            await Task.Run(() =>
            {
                foreach (var p in paths)
                {
                    lastInstalled = manager.InstallFromPath(p);
                }
            });
            BindAllUi();
            if (lastInstalled != null) ModsGrid.SelectedItem = lastInstalled;
            FooterStatusText.Text = $"Installed {paths.Length} item(s). Click 'Deploy Mods' to apply.";
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, $"Install failed:\n{ex.Message}", "Install Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void NewMod_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ModMetadataDialog("Create New Mod Template") { Owner = this };
        if (dlg.ShowDialog() != true) return;
        var mod = manager.CreateBlankMod(dlg.ModName, dlg.ModAuthor, dlg.ModCategory, dlg.ModDescription,
                                         dlg.ModType, dlg.BaseCharacterId, dlg.BaseMapId);
        if (!string.IsNullOrWhiteSpace(dlg.SelectedLogoSourcePath))
            manager.SetModLogo(mod, dlg.SelectedLogoSourcePath);
        if (!string.IsNullOrWhiteSpace(dlg.SelectedBannerSourcePath))
            manager.SetModBanner(mod, dlg.SelectedBannerSourcePath);
        BindAllUi();
        ModsGrid.SelectedItem = mod;
        OpenInExplorer(mod.FolderPath);
    }

    private void SetModLogo_Click(object sender, RoutedEventArgs e)
    {
        if (ModsGrid.SelectedItem is not ModEntry mod) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Choose Square Logo / Icon for '{mod.Name}'",
            Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp|All Files|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            manager.SetModLogo(mod, dlg.FileName);
            UpdateInspector(mod);
            FooterStatusText.Text = $"Updated logo for '{mod.Name}'.";
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, $"Could not set logo:\n{ex.Message}", "Logo Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SetModBanner_Click(object sender, RoutedEventArgs e)
    {
        if (ModsGrid.SelectedItem is not ModEntry mod) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Choose Banner / Image Bar for '{mod.Name}'",
            Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp|All Files|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            manager.SetModBanner(mod, dlg.FileName);
            UpdateInspector(mod);
            FooterStatusText.Text = $"Updated banner for '{mod.Name}'.";
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, $"Could not set banner:\n{ex.Message}", "Banner Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void EditMod_Click(object sender, RoutedEventArgs e)
    {
        if (ModsGrid.SelectedItem is not ModEntry mod) return;
        var dlg = new ModMetadataDialog($"Edit Mod — {mod.Name}", mod.Manifest, mod.LogoPath, mod.BannerPath) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        mod.Manifest.Name = dlg.ModName;
        mod.Manifest.Author = dlg.ModAuthor;
        mod.Manifest.Version = dlg.ModVersion;
        mod.Manifest.Category = dlg.ModCategory;
        mod.Manifest.ModType = dlg.ModType;
        mod.Manifest.BaseCharacterId = dlg.BaseCharacterId;
        mod.Manifest.BaseMapId = dlg.BaseMapId;
        mod.Manifest.Description = dlg.ModDescription;
        manager.SaveModManifest(mod);

        if (!string.IsNullOrWhiteSpace(dlg.SelectedLogoSourcePath))
            manager.SetModLogo(mod, dlg.SelectedLogoSourcePath);
        else if (dlg.LogoCleared)
            manager.ClearModLogo(mod);

        if (!string.IsNullOrWhiteSpace(dlg.SelectedBannerSourcePath))
            manager.SetModBanner(mod, dlg.SelectedBannerSourcePath);
        else if (dlg.BannerCleared)
            manager.ClearModBanner(mod);

        RefreshModListView();
        UpdateInspector(mod);
    }

    private void OpenModFolder_Click(object sender, RoutedEventArgs e)
    {
        if (ModsGrid.SelectedItem is ModEntry mod) OpenInExplorer(mod.FolderPath);
    }

    private async void ConvertPs3_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy || ModsGrid.SelectedItem is not ModEntry mod) return;
        SetBusy(true, $"Converting '{mod.Name}' to PS3...");
        try
        {
            var report = await Task.Run(() => manager.ConvertModToPs3(mod));
            BindAllUi();
            System.Windows.MessageBox.Show(this, string.Join("\n", report.Messages.Take(40)) + (report.Messages.Count > 40 ? "\n..." : ""),
                report.Success ? "Converted to PS3" : "PS3 Conversion", MessageBoxButton.OK, report.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
            FooterStatusText.Text = report.Messages.LastOrDefault() ?? "";
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, $"Conversion failed:\n{ex.Message}", "PS3 Conversion", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void DeleteMod_Click(object sender, RoutedEventArgs e)
    {
        if (ModsGrid.SelectedItem is not ModEntry mod) return;
        var res = System.Windows.MessageBox.Show(
            this,
            $"Permanently delete mod '{mod.Name}'?\n\n{mod.FolderPath}",
            "Delete Mod",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        manager.DeleteMod(mod);
        BindAllUi();
    }

    private void ExtractAsset_Click(object sender, RoutedEventArgs e)
    {
        if (CpkBrowserGrid.SelectedItem is not CpkBrowserRow row) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Extract CPK Asset",
            FileName = row.Entry.FileName,
            Filter = "All Files|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            CpkArchive.ExtractEntry(row.Entry, dlg.FileName);
            FooterStatusText.Text = $"Extracted {row.Entry.RelativePath} ({row.SizeText}).";
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, $"Extraction failed:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CreateModFromAsset_Click(object sender, RoutedEventArgs e)
    {
        if (CpkBrowserGrid.SelectedItem is not CpkBrowserRow row) return;
        var dlg = new InputDialog(
            "Create Mod From Vanilla Asset",
            $"Extract '{row.Entry.RelativePath}' ({row.SizeText}) into a new mod folder ready for editing.\n\nEnter mod name:",
            $"Edit - {Path.GetFileNameWithoutExtension(row.Entry.FileName)}")
        { Owner = this };

        if (dlg.ShowDialog() != true) return;
        try
        {
            var mod = manager.CreateModFromCpkAsset(row.Entry, dlg.Value);
            BindAllUi();
            NavMods.IsChecked = true;
            ModsGrid.SelectedItem = mod;
            OpenInExplorer(mod.FolderPath);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, $"Failed to create mod:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void Deploy_Click(object sender, RoutedEventArgs e) => await RunDeployAsync(launchAfter: false);
    private async void DeployAndLaunch_Click(object sender, RoutedEventArgs e) => await RunDeployAsync(launchAfter: true);

    private async Task RunDeployAsync(bool launchAfter)
    {
        if (isBusy) return;
        SetBusy(true, "Deploying mods...");
        try
        {
            var report = await Task.Run(() => manager.Deploy());
            BindAllUi();
            if (!report.Success)
            {
                System.Windows.MessageBox.Show(this, string.Join("\n", report.Messages), "Deploy Failed", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            FooterStatusText.Text = report.Messages.LastOrDefault() ?? "Deployment complete.";

            if (manager.IsPs3 && manager.Ps3State.SkippedMods.Count > 0)
            {
                var skipped = report.Messages.Where(m => m.StartsWith("SKIPPED", StringComparison.Ordinal) || m.StartsWith("    - ", StringComparison.Ordinal)).ToList();
                System.Windows.MessageBox.Show(this,
                    $"{manager.Ps3State.SkippedMods.Count} enabled mod(s) cannot be loaded by the PS3 port and were skipped:\n\n" +
                    string.Join("\n", skipped.Take(30)) + (skipped.Count > 30 ? "\n..." : "") +
                    "\n\nThe full list is in the Activity Log.",
                    "PS3 Port: Mods Skipped", MessageBoxButton.OK, MessageBoxImage.Information);
            }

            if (launchAfter)
            {
                manager.LaunchGame();
                FooterStatusText.Text = manager.IsPs3 ? "Mods deployed & PS3 port started." : "Mods deployed & J-Project Re:+ Launcher started.";
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, $"Deployment failed:\n{ex.Message}", "Deploy Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void RestoreVanilla_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy) return;
        SetBusy(true, "Restoring clean vanilla files...");
        try
        {
            var report = await Task.Run(() => manager.RestoreVanilla());
            BindAllUi();
            if (!report.Success)
            {
                System.Windows.MessageBox.Show(this, string.Join("\n", report.Messages), "Restore Failed", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            FooterStatusText.Text = report.Messages.LastOrDefault() ?? "Vanilla state restored.";
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, $"Restore failed:\n{ex.Message}", "Restore Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressProfileEvent) return;
        if (ProfileCombo.SelectedItem is string name)
        {
            manager.SwitchProfile(name);
            BindAllUi();
        }
    }

    private void NewProfile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new InputDialog("New Profile", "Enter a name for the new mod profile:", "Custom Profile", "Copy enabled mods from current profile", true) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        try
        {
            manager.CreateProfile(dlg.Value, dlg.OptionChecked);
            BindAllUi();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "Profile Error", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        if (manager.Config.Profiles.Count <= 1)
        {
            System.Windows.MessageBox.Show(this, "You must keep at least one profile.", "Profiles", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string name = manager.Config.ActiveProfile;
        if (System.Windows.MessageBox.Show(this, $"Delete profile '{name}'?", "Delete Profile", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        manager.DeleteProfile(name);
        BindAllUi();
    }

    private void VerifyIntegrity_Click(object sender, RoutedEventArgs e)
    {
        manager.RefreshAll();
        BindAllUi();
        var v = manager.LastValidation;
        if (manager.IsPs3)
        {
            if (v != null && v.IsValid)
                AppendLog($"[{DateTime.Now:HH:mm:ss}] PS3 PORT OK: {v.TitleId} v{v.AppVersion}, {manager.AssetIndex.TotalCount:N0} disc CPK assets indexed, port {(manager.Ps3Info?.Built == true ? "built" : "NOT built yet (run run.cmd)")}.");
            foreach (var err in v?.Errors ?? new List<string>()) AppendLog($"[{DateTime.Now:HH:mm:ss}] FAIL: {err}");
            foreach (var w in v?.Warnings ?? new List<string>()) AppendLog($"[{DateTime.Now:HH:mm:ss}] WARN: {w}");
            var portLog = manager.ReadPs3ModsLog();
            AppendLog($"[{DateTime.Now:HH:mm:ss}] The port's own mod report from its last start ({portLog.Count} line(s), play_stderr.txt):");
            foreach (var l in portLog) AppendLog("    " + l);
            return;
        }
        if (v != null && v.IsValid)
        {
            AppendLog($"[{DateTime.Now:HH:mm:ss}] INTEGRITY PASS: {v.TitleId} v{v.AppVersion}, eboot.bin SHA-256 verified, {manager.AssetIndex.TotalCount:N0} CPK assets intact.");
            foreach (var w in v.Warnings) AppendLog($"[{DateTime.Now:HH:mm:ss}] WARN: {w}");
        }
        else if (v != null)
        {
            foreach (var err in v.Errors) AppendLog($"[{DateTime.Now:HH:mm:ss}] FAIL: {err}");
        }
    }

    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(LogTextBox.Text))
        {
            System.Windows.Clipboard.SetText(LogTextBox.Text);
            FooterStatusText.Text = "Activity log copied to clipboard.";
        }
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e) => LogTextBox.Clear();

    private void BrowseGameFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Select your J-Stars Victory VS+ CUSA01593 v01.02 folder containing eboot.bin",
            SelectedPath = manager.Config.GameFolder,
            UseDescriptionForTitle = true,
        };
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        manager.SetGameFolder(dlg.SelectedPath);
        BindAllUi();
    }

    private void BrowseLauncherExe_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select J-Project-REplus-Launcher.exe",
            Filter = "Executable|*.exe",
        };
        if (dlg.ShowDialog(this) != true) return;
        manager.Config.LauncherExe = dlg.FileName;
        manager.SaveConfig();
        SettingsLauncherExeBox.Text = dlg.FileName;
    }

    private void SettingsHardlinkCheck_Click(object sender, RoutedEventArgs e)
    {
        manager.Config.UseHardlinks = SettingsHardlinkCheck.IsChecked == true;
        manager.SaveConfig();
    }

    private void SaveUpdateRepo_Click(object sender, RoutedEventArgs e)
    {
        string raw = SettingsUpdateRepoBox.Text?.Trim() ?? "";
        if (string.IsNullOrEmpty(raw))
        {
            manager.Config.UpdateRepo = "";
            manager.SaveConfig();
            cachedUpdateResult = null;
            ResetHeaderUpdateButton();
            UpdateStatusText.Text = $"Current version: v{AppUpdater.AppVersion}  •  GitHub auto-update repository cleared.";
            FooterStatusText.Text = "Update repository cleared.";
            return;
        }

        string? normalized = AppUpdater.NormalizeGitHubRepo(raw);
        if (string.IsNullOrEmpty(normalized))
        {
            System.Windows.MessageBox.Show(this,
                "Please enter a valid GitHub repository in 'owner/repo' format or a full GitHub URL (e.g. https://github.com/YourName/J-Stars-Mod-Loader).",
                "Invalid Repository", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        manager.Config.UpdateRepo = normalized;
        manager.SaveConfig();
        SettingsUpdateRepoBox.Text = normalized;
        cachedUpdateResult = null;
        ResetHeaderUpdateButton();
        UpdateStatusText.Text = $"Current version: v{AppUpdater.AppVersion}  •  Saved update source: github.com/{normalized}";
        FooterStatusText.Text = $"Saved GitHub update repository: {normalized}";
    }

    private void SettingsAutoUpdateCheck_Click(object sender, RoutedEventArgs e)
    {
        manager.Config.AutoCheckUpdates = SettingsAutoUpdateCheck.IsChecked == true;
        manager.SaveConfig();
    }

    private async void HeaderUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (cachedUpdateResult != null && cachedUpdateResult.Success && cachedUpdateResult.UpdateAvailable)
        {
            ShowUpdateDialog(cachedUpdateResult);
            return;
        }

        string effectiveRepo = AppUpdater.ResolveEffectiveRepo(manager.Config.UpdateRepo, manager.RootDir);
        if (string.IsNullOrWhiteSpace(effectiveRepo))
        {
            NavSettings.IsChecked = true;
            SettingsUpdateRepoBox.Focus();
            FooterStatusText.Text = "Enter your GitHub repository (owner/repo) in Settings to enable 1-click updates, or use 'Install Update from Local ZIP…'.";
            return;
        }

        await CheckForUpdatesAsync(interactive: true);
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        // Auto-save any repo text typed into the Settings box before checking
        string boxText = SettingsUpdateRepoBox.Text?.Trim() ?? "";
        if (!string.IsNullOrEmpty(boxText))
        {
            string? norm = AppUpdater.NormalizeGitHubRepo(boxText);
            if (!string.IsNullOrEmpty(norm) && !norm.Equals(manager.Config.UpdateRepo, StringComparison.OrdinalIgnoreCase))
            {
                manager.Config.UpdateRepo = norm;
                manager.SaveConfig();
                SettingsUpdateRepoBox.Text = norm;
            }
        }
        await CheckForUpdatesAsync(interactive: true);
    }

    private async Task CheckForUpdatesAsync(bool interactive)
    {
        string repo = AppUpdater.ResolveEffectiveRepo(manager.Config.UpdateRepo, manager.RootDir);
        if (string.IsNullOrWhiteSpace(repo))
        {
            if (interactive)
            {
                System.Windows.MessageBox.Show(this,
                    "No GitHub repository is configured yet.\n\nEnter 'owner/repo' (or paste the GitHub repo URL) in Settings → App Updates, or use 'Install Update from Local ZIP…'.",
                    "Configure Update Source", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return;
        }

        BtnCheckUpdates.IsEnabled = false;
        BtnHeaderUpdate.IsEnabled = false;
        if (interactive)
        {
            UpdateStatusText.Text = $"Checking github.com/{repo}/releases…";
            FooterStatusText.Text = $"Checking for updates on {repo}…";
        }

        var result = await AppUpdater.CheckForUpdateAsync(repo);
        BtnCheckUpdates.IsEnabled = true;
        BtnHeaderUpdate.IsEnabled = true;
        cachedUpdateResult = result;

        if (!result.Success)
        {
            UpdateStatusText.Text = $"Current version: v{AppUpdater.AppVersion}  •  {result.ErrorMessage}";
            if (interactive)
            {
                FooterStatusText.Text = "Update check failed.";
                System.Windows.MessageBox.Show(this, result.ErrorMessage, "Update Check", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        if (result.UpdateAvailable)
        {
            BtnHeaderUpdate.Content = $"⬆ Update v{result.LatestVersion}";
            BtnHeaderUpdate.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(18, 48, 30));
            BtnHeaderUpdate.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 197, 94));
            BtnHeaderUpdate.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(74, 222, 128));
            BtnHeaderUpdate.ToolTip = $"New version v{result.LatestVersion} available on {result.Repo} — click to view notes & update!";
            UpdateStatusText.Text = $"⬆ Update available: v{result.LatestVersion} (installed: v{AppUpdater.AppVersion}) — {result.ReleaseName}";
            FooterStatusText.Text = $"Update available: v{result.LatestVersion} on {result.Repo}!";
            AppendLog($"[{DateTime.Now:HH:mm:ss}] Update available: v{result.LatestVersion} ({result.ReleaseName}) from github.com/{result.Repo}");

            if (interactive)
                ShowUpdateDialog(result);
        }
        else
        {
            ResetHeaderUpdateButton();
            UpdateStatusText.Text = $"✓ Up to date! Installed v{AppUpdater.AppVersion} (latest on {result.Repo}: v{result.LatestVersion}).";
            if (interactive)
            {
                FooterStatusText.Text = $"Up to date (v{AppUpdater.AppVersion}).";
                ShowUpdateDialog(result);
            }
        }
    }

    private void ResetHeaderUpdateButton()
    {
        BtnHeaderUpdate.Content = "↻ Updates";
        BtnHeaderUpdate.ClearValue(System.Windows.Controls.Control.BackgroundProperty);
        BtnHeaderUpdate.ClearValue(System.Windows.Controls.Control.BorderBrushProperty);
        BtnHeaderUpdate.ClearValue(System.Windows.Controls.Control.ForegroundProperty);
        BtnHeaderUpdate.ToolTip = "Check for App & Runtime Updates on GitHub Releases";
    }

    private void ShowUpdateDialog(UpdateCheckResult info)
    {
        bool reapplyRuntime = manager.IsModdedRuntimeActive();
        var dlg = new UpdateDialog(info, manager.RootDir, reapplyRuntime) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.UpdateLaunched)
        {
            System.Windows.Application.Current.Shutdown();
        }
    }

    private void InstallUpdateFromZip_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select J-Stars Mod Loader Update Archive (.zip or JStarsModLoader.exe)",
            Filter = "Update Packages|*.zip;*.exe|All Files|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;

        var confirm = System.Windows.MessageBox.Show(this,
            $"Apply update from:\n{Path.GetFileName(dlg.FileName)}\n\n" +
            "This will update JStarsModLoader.exe and the Mod-Enabled runtime, then restart the app.\n" +
            "Your mods, backups, profiles, and settings will NOT be touched.\n\nContinue?",
            "Install Local Update", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            bool reapplyRuntime = manager.IsModdedRuntimeActive();
            AppUpdater.StageAndLaunchUpdater(dlg.FileName, manager.RootDir, reapplyRuntime, targetVersion: null);
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "Update Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenReleasesPage_Click(object sender, RoutedEventArgs e)
    {
        string repo = AppUpdater.ResolveEffectiveRepo(SettingsUpdateRepoBox.Text?.Trim(), manager.RootDir);
        if (string.IsNullOrWhiteSpace(repo))
            repo = AppUpdater.ResolveEffectiveRepo(manager.Config.UpdateRepo, manager.RootDir);
        string url = AppUpdater.GetReleasesPageUrl(repo);
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private void ActivateModRuntime_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            manager.InstallModdedRuntime();
            BindAllUi();
            FooterStatusText.Text = "Mod-Enabled jstars_runtime.exe activated!";
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "Runtime Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RestoreStockRuntime_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            manager.RestoreVanillaRuntime();
            BindAllUi();
            FooterStatusText.Text = "Restored original stock J-Project Re:+ runtime.";
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "Runtime Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenModsDir_Click(object sender, RoutedEventArgs e) => OpenInExplorer(manager.ModsDir);
    private void OpenGameDir_Click(object sender, RoutedEventArgs e)
    {
        string dir = manager.IsPs3 ? manager.Config.Ps3PortFolder : manager.Config.GameFolder;
        if (Directory.Exists(dir)) OpenInExplorer(dir);
    }
    private void OpenBackupsDir_Click(object sender, RoutedEventArgs e) => OpenInExplorer(manager.BackupsDir);
    private void OpenSaveDir_Click(object sender, RoutedEventArgs e)
    {
        if (manager.IsPs3)
        {
            var pi = manager.Ps3Info;
            if (pi == null || !Directory.Exists(pi.PortFolder)) return;
            string root = pi.Portable ? pi.PortFolder : Ps3Port.AppDataDir;
            string ps3Saves = Path.Combine(root, "hdd0", "home", "00000001", "savedata");
            OpenInExplorer(Directory.Exists(ps3Saves) ? ps3Saves : root);
            return;
        }
        string saveDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "J-Project-REplus", "GlobalSigninPreview");
        if (Directory.Exists(saveDir)) OpenInExplorer(saveDir);
    }

    private static void OpenInExplorer(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }
}
