using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace JStarsModLoader.Core;

public sealed class ModManifest
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0.0";

    [JsonPropertyName("author")]
    public string Author { get; set; } = "Unknown";

    [JsonPropertyName("category")]
    public string Category { get; set; } = "Other";

    [JsonPropertyName("description")]
    public string Description { get; set; } = "";

    /// <summary>"replacement" (default), "character" (add-on fighter), or "map" (add-on stage).</summary>
    [JsonPropertyName("mod_type")]
    public string ModType { get; set; } = "replacement";

    [JsonPropertyName("base_character_id")]
    public int BaseCharacterId { get; set; } = 0;

    [JsonPropertyName("base_map_id")]
    public int BaseMapId { get; set; } = 0;

    [JsonPropertyName("logo")]
    public string Logo { get; set; } = "";

    [JsonPropertyName("banner")]
    public string Banner { get; set; } = "";

    // Backward-compatible legacy alias
    [JsonPropertyName("image")]
    public string Image { get; set; } = "";

    /// <summary>"ps3" for a mod made for (or converted to) the PS3 port; empty = PS4 / unknown.</summary>
    [JsonPropertyName("platform")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string Platform { get; set; } = "";

    /// <summary>An Add-on Character's name in the game's menus (PS3 port); empty = the mod's name without " (...)" parts.</summary>
    [JsonPropertyName("display_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string DisplayName { get; set; } = "";

    /// <summary>A "map" mod that holds several add-on stages lists them here, each with its own folder inside the mod; empty = the mod is one stage.</summary>
    [JsonPropertyName("maps")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ModMapInfo>? Maps { get; set; }
}

/// <summary>One stage of a mod that holds several: its files sit in <see cref="Folder"/>, laid out as in a single-stage mod.</summary>
public sealed class ModMapInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("folder")]
    public string Folder { get; set; } = "";

    [JsonPropertyName("base_map_id")]
    public int BaseMapId { get; set; } = 0;

    /// <summary>The folder as a "path/" prefix with forward slashes ("" when it is missing).</summary>
    [JsonIgnore]
    public string Prefix => Folder.Replace('\\', '/').Trim('/') is { Length: > 0 } f ? f + "/" : "";
}

public sealed class ModFileMapping
{
    public required string SourceFullPath { get; init; }
    public required string SourceRelativePath { get; init; }
    public required string TargetRelativePath { get; init; }
    public required AssetTargetKind TargetKind { get; init; }
    public required string TargetCpk { get; init; }
    public required long ModFileSize { get; init; }
    public required long OriginalFileSize { get; init; }
    public required bool AutoMatched { get; init; }

    public string NormalizedTargetKey => TargetRelativePath.Replace('\\', '/').ToLowerInvariant();
    public string SizeDeltaText => OriginalFileSize > 0
        ? $"{FormatBytes(ModFileSize)} (orig {FormatBytes(OriginalFileSize)})"
        : FormatBytes(ModFileSize);

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F2} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }
}

public sealed class ModEntry : INotifyPropertyChanged
{
    private bool isEnabled;
    private int priority;
    private int conflictCount;
    private string conflictSummary = "";
    private string? logoPath;
    private ImageSource? logoImage;
    private string? bannerPath;
    private ImageSource? bannerImage;

    public required string FolderName { get; init; }
    public required string FolderPath { get; init; }
    public required ModManifest Manifest { get; set; }
    public required List<ModFileMapping> Files { get; set; }

    public string? LogoPath => logoPath;
    public ImageSource? LogoImage => logoImage;
    public bool HasLogo => logoImage != null;

    public string? BannerPath => bannerPath;
    public ImageSource? BannerImage => bannerImage;
    public bool HasBanner => bannerImage != null;

    /// <summary>Shown in the Mods list: prefers dedicated square Logo, falls back to Banner.</summary>
    public ImageSource? ListThumbnail => logoImage ?? bannerImage;
    public bool HasListThumbnail => ListThumbnail != null;

    public void ReloadMedia(string? newLogoPath, string? newBannerPath)
    {
        logoPath = newLogoPath;
        logoImage = LoadImageUnlocked(newLogoPath);
        bannerPath = newBannerPath;
        bannerImage = LoadImageUnlocked(newBannerPath);
        OnPropertyChanged(nameof(LogoPath));
        OnPropertyChanged(nameof(LogoImage));
        OnPropertyChanged(nameof(HasLogo));
        OnPropertyChanged(nameof(BannerPath));
        OnPropertyChanged(nameof(BannerImage));
        OnPropertyChanged(nameof(HasBanner));
        OnPropertyChanged(nameof(ListThumbnail));
        OnPropertyChanged(nameof(HasListThumbnail));
    }

    private static ImageSource? LoadImageUnlocked(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public string Id => string.IsNullOrWhiteSpace(Manifest.Id) ? FolderName : Manifest.Id;
    public string Name => string.IsNullOrWhiteSpace(Manifest.Name) ? FolderName : Manifest.Name;
    public string Version => string.IsNullOrWhiteSpace(Manifest.Version) ? "1.0.0" : Manifest.Version;
    public string Author => string.IsNullOrWhiteSpace(Manifest.Author) ? "Unknown" : Manifest.Author;
    public string Category => string.IsNullOrWhiteSpace(Manifest.Category) ? "Other" : Manifest.Category;
    public string Description => Manifest.Description ?? "";
    public string ModType => string.IsNullOrWhiteSpace(Manifest.ModType) ? "replacement" : Manifest.ModType.ToLowerInvariant();
    public bool IsAddonCharacter => ModType == "character";
    public bool IsAddonMap => ModType == "map";
    public bool IsAddon => IsAddonCharacter || IsAddonMap;
    public bool HasSeveralMaps => IsAddonMap && Manifest.Maps is { Count: > 0 };
    /// <summary>How many stages this mod adds to Stage Select.</summary>
    public int MapCount => HasSeveralMaps ? Manifest.Maps!.Count : IsAddonMap ? 1 : 0;

    /// <summary>The mod itself, or one entry per stage when it holds several (each then deploys like a single-stage mod).</summary>
    public IEnumerable<ModEntry> Stages()
    {
        if (!HasSeveralMaps) { yield return this; yield break; }
        foreach (var map in Manifest.Maps!)
        {
            string mapId = string.IsNullOrWhiteSpace(map.Id) ? map.Folder.Replace('\\', '/').Trim('/') : map.Id;
            string mapName = string.IsNullOrWhiteSpace(map.Name) ? mapId : map.Name;
            yield return new ModEntry
            {
                FolderName = $"{FolderName}/{mapId}",
                FolderPath = FolderPath,
                Manifest = new ModManifest
                {
                    Id = $"{Id}-{mapId}", Name = mapName, Version = Version, Author = Author, Category = Category, Description = Description,
                    ModType = "map", BaseMapId = map.BaseMapId, Platform = Manifest.Platform, DisplayName = mapName,
                },
                Files = map.Prefix.Length == 0 ? new List<ModFileMapping>()
                    : Files.Where(f => f.SourceRelativePath.StartsWith(map.Prefix, StringComparison.OrdinalIgnoreCase)).ToList(),
                IsEnabled = IsEnabled,
                Priority = Priority,
            };
        }
    }
    public string BadgeText => IsAddonCharacter
        ? $"+ Fighter ({GameSpec.GetFighterName(Manifest.BaseCharacterId)})"
        : HasSeveralMaps
            ? $"+ {MapCount} Maps"
        : IsAddonMap
            ? $"+ Map ({GameSpec.GetStageName(Manifest.BaseMapId)})"
            : Category;
    public int FileCount => Files.Count;

    public bool IsEnabled
    {
        get => isEnabled;
        set { if (isEnabled != value) { isEnabled = value; OnPropertyChanged(); } }
    }

    public int Priority
    {
        get => priority;
        set { if (priority != value) { priority = value; OnPropertyChanged(); } }
    }

    public int ConflictCount
    {
        get => conflictCount;
        set { if (conflictCount != value) { conflictCount = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasConflicts)); } }
    }

    public bool HasConflicts => conflictCount > 0;

    public string ConflictSummary
    {
        get => conflictSummary;
        set { if (conflictSummary != value) { conflictSummary = value; OnPropertyChanged(); } }
    }

    public long TotalBytes
    {
        get
        {
            long sum = 0;
            foreach (var f in Files) sum += f.ModFileSize;
            return sum;
        }
    }

    public string TotalSizeText => ModFileMapping.FormatBytes(TotalBytes);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class ModConflict
{
    public required string TargetRelativePath { get; init; }
    public required string WinningModName { get; init; }
    public required List<string> InvolvedModNames { get; init; }
}

public sealed class ModProfile
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "Default";

    [JsonPropertyName("order")]
    public List<string> Order { get; set; } = new();

    [JsonPropertyName("enabled")]
    public List<string> Enabled { get; set; } = new();
}

public sealed class LoaderConfig
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("game_folder")]
    public string GameFolder { get; set; } = "";

    [JsonPropertyName("launcher_exe")]
    public string LauncherExe { get; set; } = "";

    /// <summary>"ps4" (CUSA01593 + J-Project Re:+, default) or "ps3" (the JSP Fan Revival PS3 port).</summary>
    [JsonPropertyName("target")]
    public string Target { get; set; } = GameTargets.Ps4;

    /// <summary>The PS3 port install folder (holds jsp-launcher.exe, jsp-install.ini, mods.txt and mods\).</summary>
    [JsonPropertyName("ps3_port_folder")]
    public string Ps3PortFolder { get; set; } = "";

    [JsonPropertyName("use_hardlinks")]
    public bool UseHardlinks { get; set; } = true;

    [JsonPropertyName("active_profile")]
    public string ActiveProfile { get; set; } = "Default";

    [JsonPropertyName("update_repo")]
    public string UpdateRepo { get; set; } = "";

    [JsonPropertyName("auto_check_updates")]
    public bool AutoCheckUpdates { get; set; } = true;

    [JsonPropertyName("profiles")]
    public List<ModProfile> Profiles { get; set; } = new();
}

public sealed class DeployState
{
    [JsonPropertyName("deployed")]
    public bool Deployed { get; set; }

    [JsonPropertyName("deployed_at_utc")]
    public string DeployedAtUtc { get; set; } = "";

    [JsonPropertyName("game_folder")]
    public string GameFolder { get; set; } = "";

    [JsonPropertyName("profile_name")]
    public string ProfileName { get; set; } = "";

    [JsonPropertyName("deployed_mods")]
    public List<string> DeployedMods { get; set; } = new();

    [JsonPropertyName("modified_cpks")]
    public Dictionary<string, CpkDeployRecord> ModifiedCpks { get; set; } = new();

    [JsonPropertyName("deployed_loose_files")]
    public List<string> DeployedLooseFiles { get; set; } = new();

    [JsonPropertyName("backed_up_vanilla_loose_files")]
    public List<string> BackedUpVanillaLooseFiles { get; set; } = new();
}

public sealed class CpkDeployRecord
{
    [JsonPropertyName("toc_offset")]
    public long TocOffset { get; set; }

    [JsonPropertyName("toc_size")]
    public long TocSize { get; set; }

    [JsonPropertyName("expected_cpk_size")]
    public long ExpectedCpkSize { get; set; }

    [JsonPropertyName("vanilla_toc_sha256")]
    public string VanillaTocSha256 { get; set; } = "";

    [JsonPropertyName("masked_paths")]
    public List<string> MaskedPaths { get; set; } = new();
}

public sealed class CustomRosterManifest
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("characters")]
    public List<CustomRosterCharacter> Characters { get; set; } = new();

    [JsonPropertyName("maps")]
    public List<CustomRosterMap> Maps { get; set; } = new();

    /// <summary>Standalone Add-on UI texture pack (portraits, stage previews) loaded by the runtime into its own GPU memory.</summary>
    [JsonPropertyName("ui_srd")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UiSrd { get; set; }

    [JsonPropertyName("ui_srdv")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UiSrdv { get; set; }
}

public sealed class CustomRosterCharacter
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("author")]
    public string Author { get; set; } = "";

    [JsonPropertyName("base_character_id")]
    public int BaseCharacterId { get; set; }

    /// <summary>Index used for this add-on's merged UI textures (portrait: _rgb8_256_chara_ico_{1000 + ui_slot}.png).</summary>
    [JsonPropertyName("ui_slot")]
    public int UiSlot { get; set; }

    [JsonPropertyName("files")]
    public Dictionary<string, string> Files { get; set; } = new();
}

public sealed class CustomRosterMap
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("author")]
    public string Author { get; set; } = "";

    [JsonPropertyName("base_map_id")]
    public int BaseMapId { get; set; }

    /// <summary>Index used for this add-on's merged Stage Select textures (512_256_map_ico_{100 + ui_slot}.png).</summary>
    [JsonPropertyName("ui_slot")]
    public int UiSlot { get; set; }

    [JsonPropertyName("files")]
    public Dictionary<string, string> Files { get; set; } = new();
}

public sealed record DeployReport(
    bool Success,
    int EnabledModCount,
    int DeployedFileCount,
    int MaskedCpkEntryCount,
    int ModifiedCpkCount,
    List<string> Messages);
