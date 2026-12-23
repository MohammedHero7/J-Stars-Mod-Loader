using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace JStarsModLoader.Core;

public sealed class ModManager
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly string[] AutoLogoNames =
    {
        "logo.png", "logo.jpg", "logo.jpeg", "logo.bmp",
        "icon.png", "icon.jpg", "icon.jpeg", "icon.bmp",
    };

    private static readonly string[] AutoBannerNames =
    {
        "banner.png", "banner.jpg", "banner.jpeg", "banner.bmp",
        "preview.png", "preview.jpg", "preview.jpeg", "preview.bmp",
        "cover.png", "cover.jpg", "cover.jpeg",
        "thumbnail.png", "thumbnail.jpg", "thumbnail.jpeg",
    };

    private static readonly HashSet<string> IgnoredModFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "mod.json",
        "manifest.json",
        "readme.txt",
        "readme.md",
        "license.txt",
        "license",
        "logo.png", "logo.jpg", "logo.jpeg", "logo.bmp",
        "icon.png", "icon.jpg", "icon.jpeg", "icon.bmp",
        "banner.png", "banner.jpg", "banner.jpeg", "banner.bmp",
        "preview.png", "preview.jpg", "preview.jpeg", "preview.bmp",
        "thumbnail.png", "thumbnail.jpg", "thumbnail.jpeg",
        "cover.png", "cover.jpg", "cover.jpeg",
        "portrait.png", "portrait.jpg", "portrait.jpeg", "portrait.bmp",
        "css_portrait.png", "select_portrait.png",
        "desktop.ini",
        "thumbs.db",
        ".ds_store",
    };

    public string RootDir { get; }
    public string ModsDir => Path.Combine(RootDir, "mods");
    public string BackupsDir => Path.Combine(RootDir, "backups");
    public string TocBackupDir => Path.Combine(BackupsDir, "toc");
    public string LooseBackupDir => Path.Combine(BackupsDir, "loose");
    public string RuntimeBackupDir => Path.Combine(BackupsDir, "runtime");
    public string ModdedRuntimeSource => Path.Combine(RootDir, "runtime", "jstars_runtime_modded.exe");
    public string ConfigPath => Path.Combine(RootDir, "config.json");
    public string DeployStatePath => Path.Combine(RootDir, "deploy-state.json");
    public string Ps3DeployStatePath => Path.Combine(RootDir, "deploy-state-ps3.json");
    public string GeneratedDir => Path.Combine(RootDir, "generated");

    public LoaderConfig Config { get; private set; } = new();
    public DeployState State { get; private set; } = new();
    public Ps3DeployState Ps3State { get; private set; } = new();
    /// <summary>The PS3 port install as last inspected (only when the target is the PS3 port).</summary>
    public Ps3PortInfo? Ps3Info { get; private set; }
    public bool IsPs3 => GameTargets.Normalize(Config.Target) == GameTargets.Ps3;

    /// <summary>Deploy status of the current target, for the UI.</summary>
    public bool IsDeployed => IsPs3 ? Ps3State.Deployed : State.Deployed;
    public int DeployedModCount => IsPs3 ? Ps3State.PortModIds.Count : State.DeployedMods.Count;
    public int DeployedFileCount => IsPs3 ? Ps3State.DeployedFileCount : State.DeployedLooseFiles.Count;
    public GameAssetIndex AssetIndex { get; private set; } = new();
    public GameValidationResult? LastValidation { get; private set; }
    public List<ModEntry> Mods { get; } = new();
    private bool modsScanned;
    public List<ModConflict> Conflicts { get; } = new();

    public event Action<string>? Log;

    public ModManager(string rootDir)
    {
        RootDir = Path.GetFullPath(rootDir);
        Directory.CreateDirectory(ModsDir);
        Directory.CreateDirectory(TocBackupDir);
        Directory.CreateDirectory(LooseBackupDir);
    }

    private void Emit(string msg) => Log?.Invoke($"[{DateTime.Now:HH:mm:ss}] {msg}");

    public void Initialize()
    {
        LoadConfig();
        LoadDeployState();

        bool configChanged = false;
        if (string.IsNullOrWhiteSpace(Config.GameFolder) || !Directory.Exists(Config.GameFolder))
        {
            string? detected = GameSpec.AutoDetectGameFolder(RootDir);
            if (!string.IsNullOrWhiteSpace(detected))
            {
                Config.GameFolder = detected;
                configChanged = true;
                Emit($"Auto-detected game folder: {detected}");
            }
        }

        if (string.IsNullOrWhiteSpace(Config.LauncherExe) || !File.Exists(Config.LauncherExe))
        {
            string? launcher = GameSpec.AutoDetectLauncherExe(RootDir, Config.GameFolder);
            if (!string.IsNullOrWhiteSpace(launcher))
            {
                Config.LauncherExe = launcher;
                configChanged = true;
                Emit($"Auto-detected J-Project Re:+ launcher: {launcher}");
            }
        }

        if (string.IsNullOrWhiteSpace(Config.Ps3PortFolder) || !Directory.Exists(Config.Ps3PortFolder))
        {
            string? port = Ps3Port.AutoDetectPortFolder(RootDir);
            if (!string.IsNullOrWhiteSpace(port))
            {
                Config.Ps3PortFolder = port;
                configChanged = true;
                Emit($"Auto-detected PS3 port (JSP Fan Revival): {port}");
            }
        }

        string normalizedTarget = GameTargets.Normalize(Config.Target);
        if (Config.Target != normalizedTarget) { Config.Target = normalizedTarget; configChanged = true; }

        EnsureActiveProfile();

        // Save only after the mods are scanned: saving syncs the mod list into the active profile, and before the scan that
        // list is empty (it used to wipe the profile's order and enabled mods whenever a path was auto-detected).
        RefreshAll();
        if (configChanged) SaveConfig();
    }

    public void SetTarget(string target)
    {
        string t = GameTargets.Normalize(target);
        if (t == GameTargets.Normalize(Config.Target)) return;
        Config.Target = t;
        SaveConfig();
        Emit(t == GameTargets.Ps3
            ? "Target: PS3 port (JSP Fan Revival). Deploy writes mods to the port's mods folder; the PS4 game is left as it is."
            : "Target: PS4 (J-Project Re:+). Deploy masks CPK entries in the PS4 game folder; the PS3 port is left as it is.");
        RefreshAll();
    }

    public void SetPs3PortFolder(string folder)
    {
        Config.Ps3PortFolder = folder.Trim();
        SaveConfig();
        RefreshAll();
    }

    public void LoadConfig()
    {
        if (File.Exists(ConfigPath))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<LoaderConfig>(File.ReadAllText(ConfigPath), JsonOpts);
                if (loaded != null) Config = loaded;
            }
            catch (Exception ex)
            {
                Emit($"Warning: Could not parse config.json ({ex.Message}); using defaults.");
                Config = new LoaderConfig();
            }
        }
        EnsureActiveProfile();
    }

    public void SaveConfig()
    {
        SyncModsToActiveProfile();
        WriteJsonAtomic(ConfigPath, Config);
    }

    public void LoadDeployState()
    {
        LoadPs3DeployState();
        if (File.Exists(DeployStatePath))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<DeployState>(File.ReadAllText(DeployStatePath), JsonOpts);
                if (loaded != null) State = loaded;
            }
            catch
            {
                State = new DeployState();
            }
        }
    }

    private void SaveDeployState() => WriteJsonAtomic(DeployStatePath, State);

    private void LoadPs3DeployState()
    {
        Ps3State = new Ps3DeployState();
        if (!File.Exists(Ps3DeployStatePath)) return;
        try
        {
            Ps3State = JsonSerializer.Deserialize<Ps3DeployState>(File.ReadAllText(Ps3DeployStatePath), JsonOpts) ?? new Ps3DeployState();
        }
        catch
        {
            Ps3State = new Ps3DeployState();
        }
    }

    private void SavePs3DeployState() => WriteJsonAtomic(Ps3DeployStatePath, Ps3State);

    public ModProfile GetActiveProfile()
    {
        EnsureActiveProfile();
        return Config.Profiles.First(p => string.Equals(p.Name, Config.ActiveProfile, StringComparison.OrdinalIgnoreCase));
    }

    private void EnsureActiveProfile()
    {
        if (Config.Profiles.Count == 0)
        {
            Config.Profiles.Add(new ModProfile { Name = "Default" });
        }
        if (string.IsNullOrWhiteSpace(Config.ActiveProfile) ||
            !Config.Profiles.Any(p => string.Equals(p.Name, Config.ActiveProfile, StringComparison.OrdinalIgnoreCase)))
        {
            Config.ActiveProfile = Config.Profiles[0].Name;
        }
    }

    public void SwitchProfile(string profileName)
    {
        SyncModsToActiveProfile();
        var target = Config.Profiles.FirstOrDefault(p => string.Equals(p.Name, profileName, StringComparison.OrdinalIgnoreCase));
        if (target == null) return;
        Config.ActiveProfile = target.Name;
        ApplyActiveProfileToMods();
        RecalculateConflicts();
        SaveConfig();
        Emit($"Switched to profile '{target.Name}'.");
    }

    public ModProfile CreateProfile(string name, bool copyCurrent)
    {
        string trimmed = name.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) throw new ArgumentException("Profile name cannot be empty.");
        if (Config.Profiles.Any(p => string.Equals(p.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Profile '{trimmed}' already exists.");

        SyncModsToActiveProfile();
        var current = GetActiveProfile();
        var created = new ModProfile
        {
            Name = trimmed,
            Order = copyCurrent ? new List<string>(current.Order) : Mods.Select(m => m.FolderName).ToList(),
            Enabled = copyCurrent ? new List<string>(current.Enabled) : new List<string>(),
        };
        Config.Profiles.Add(created);
        Config.ActiveProfile = created.Name;
        ApplyActiveProfileToMods();
        RecalculateConflicts();
        SaveConfig();
        Emit($"Created profile '{created.Name}'.");
        return created;
    }

    public void DeleteProfile(string name)
    {
        if (Config.Profiles.Count <= 1)
            throw new InvalidOperationException("Cannot delete the last remaining profile.");
        int idx = Config.Profiles.FindIndex(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;
        Config.Profiles.RemoveAt(idx);
        Config.ActiveProfile = Config.Profiles[0].Name;
        ApplyActiveProfileToMods();
        RecalculateConflicts();
        SaveConfig();
        Emit($"Deleted profile '{name}'.");
    }

    public void SetGameFolder(string folder)
    {
        Config.GameFolder = folder.Trim();
        if (string.IsNullOrWhiteSpace(Config.LauncherExe) || !File.Exists(Config.LauncherExe))
        {
            Config.LauncherExe = GameSpec.AutoDetectLauncherExe(RootDir, Config.GameFolder) ?? Config.LauncherExe;
        }
        SaveConfig();
        RefreshAll();
    }

    public void RefreshAll()
    {
        if (IsPs3)
        {
            var info = Ps3Port.Inspect(Config.Ps3PortFolder);
            Ps3Info = info;
            ReconcilePs3State(info);
            LastValidation = new GameValidationResult(info.IsValid, info.TitleId, info.AppVersion, info.IsValid, "",
                new List<string>(info.Errors), new List<string>(info.Warnings));
            if (Directory.Exists(info.DataDir))
            {
                var sw0 = Stopwatch.StartNew();
                AssetIndex = GameAssetIndex.LoadFromDir(info.DataDir, Ps3Port.Cpks, tocBackupDir: null);
                sw0.Stop();
                Emit($"Indexed {AssetIndex.TotalCount:N0} PS3 CPK assets across {AssetIndex.Headers.Count} archives in {sw0.ElapsedMilliseconds} ms ({info.TitleId}).");
            }
            else
            {
                AssetIndex = new GameAssetIndex();
            }
            ScanMods();
            return;
        }

        Ps3Info = null;
        LastValidation = GameSpec.ValidateGameFolder(Config.GameFolder);
        if (!string.IsNullOrWhiteSpace(Config.GameFolder) && Directory.Exists(GameSpec.GetDataPs4Dir(Config.GameFolder)))
        {
            var sw = Stopwatch.StartNew();
            AssetIndex = GameAssetIndex.Load(Config.GameFolder, TocBackupDir);
            sw.Stop();
            Emit($"Indexed {AssetIndex.TotalCount:N0} CPK assets across {AssetIndex.Headers.Count} archives in {sw.ElapsedMilliseconds} ms.");
        }
        else
        {
            AssetIndex = new GameAssetIndex();
        }

        ScanMods();
    }

    public void ScanMods()
    {
        Directory.CreateDirectory(ModsDir);
        var discovered = new List<ModEntry>();

        foreach (var dir in Directory.GetDirectories(ModsDir).OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
        {
            string folderName = Path.GetFileName(dir);
            if (folderName.StartsWith(".")) continue;
            discovered.Add(ReadModFolder(dir));
        }

        Mods.Clear();
        Mods.AddRange(discovered);
        modsScanned = true;
        ApplyActiveProfileToMods();
        RecalculateConflicts();
    }

    private ModEntry ReadModFolder(string dirPath)
    {
        string folderName = Path.GetFileName(dirPath);
        ModManifest manifest = new()
        {
            Id = SanitizeId(folderName),
            Name = folderName,
            Version = "1.0.0",
            Author = "Unknown",
            Category = "Other",
            Description = "",
        };

        string manifestPath = Path.Combine(dirPath, "mod.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<ModManifest>(File.ReadAllText(manifestPath), JsonOpts);
                if (parsed != null)
                {
                    if (string.IsNullOrWhiteSpace(parsed.Id)) parsed.Id = SanitizeId(folderName);
                    if (string.IsNullOrWhiteSpace(parsed.Name)) parsed.Name = folderName;
                    manifest = parsed;
                }
            }
            catch (Exception ex)
            {
                Emit($"Warning: Invalid mod.json in '{folderName}': {ex.Message}");
            }
        }

        string? resolvedLogoPath = ResolveModMediaPath(dirPath, manifest.Logo, AutoLogoNames);
        string? resolvedBannerPath = ResolveModMediaPath(dirPath, !string.IsNullOrWhiteSpace(manifest.Banner) ? manifest.Banner : manifest.Image, AutoBannerNames);

        var explicitMediaRels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mrel in new[] { manifest.Logo, manifest.Banner, manifest.Image })
        {
            if (!string.IsNullOrWhiteSpace(mrel))
                explicitMediaRels.Add(mrel.Replace('\\', '/').TrimStart('/'));
        }

        var mappings = new List<ModFileMapping>();
        foreach (var file in Directory.GetFiles(dirPath, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(dirPath, file).Replace('\\', '/');
            string fileName = Path.GetFileName(file);
            if (IgnoredModFiles.Contains(fileName) && !rel.Contains('/')) continue;
            if (fileName.Equals("mod.json", StringComparison.OrdinalIgnoreCase) && !rel.Contains('/')) continue;
            if (explicitMediaRels.Contains(rel)) continue;

            // In a mod with several stages each stage folder is laid out like a mod of its own.
            string stagePrefix = manifest.Maps?.Select(m => m.Prefix).FirstOrDefault(p => p.Length > 0 && rel.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ?? "";
            var resolved = AssetIndex.ResolveModFile(rel[stagePrefix.Length..]);
            long modLen = new FileInfo(file).Length;
            long origLen = resolved.CpkEntry?.FileSize ?? 0;
            if (resolved.Kind == AssetTargetKind.VanillaLooseFile && !IsPs3 && !string.IsNullOrWhiteSpace(Config.GameFolder))
            {
                string origLoose = Path.Combine(GameSpec.GetDataPs4Dir(Config.GameFolder), resolved.CanonicalRelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(origLoose)) origLen = new FileInfo(origLoose).Length;
            }

            mappings.Add(new ModFileMapping
            {
                SourceFullPath = file,
                SourceRelativePath = rel,
                TargetRelativePath = resolved.CanonicalRelativePath,
                TargetKind = resolved.Kind,
                TargetCpk = resolved.CpkEntry?.CpkShortName ?? (resolved.Kind == AssetTargetKind.VanillaLooseFile ? "loose" : "custom"),
                ModFileSize = modLen,
                OriginalFileSize = origLen,
                AutoMatched = resolved.AutoMatchedByFileName,
            });
        }

        // Auto-infer category if left as default
        if (string.Equals(manifest.Category, "Other", StringComparison.OrdinalIgnoreCase) && mappings.Count > 0)
        {
            var topTarget = mappings.GroupBy(m => m.TargetCpk).OrderByDescending(g => g.Count()).First().Key;
            manifest.Category = topTarget switch
            {
                "character" => "Character",
                "map" => "Stage",
                "sound" => "Audio",
                "battle" or "progress" or "game" => "UI / Visual",
                "loose" => "Movie / Loose",
                _ => "Other",
            };
        }

        var entry = new ModEntry
        {
            FolderName = folderName,
            FolderPath = dirPath,
            Manifest = manifest,
            Files = mappings,
        };
        entry.ReloadMedia(resolvedLogoPath, resolvedBannerPath);
        return entry;
    }

    private static string? ResolveModMediaPath(string dirPath, string? manifestField, string[] autoNames)
    {
        if (!string.IsNullOrWhiteSpace(manifestField))
        {
            string explicitPath = Path.Combine(dirPath, manifestField.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(explicitPath)) return explicitPath;
        }
        foreach (var candidate in autoNames)
        {
            string p = Path.Combine(dirPath, candidate);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public void SetModLogo(ModEntry mod, string sourceImagePath)
    {
        string destPath = CopyModMediaFile(mod.FolderPath, sourceImagePath, "logo", AutoLogoNames);
        mod.Manifest.Logo = Path.GetFileName(destPath);
        SaveModManifest(mod);
        mod.ReloadMedia(destPath, mod.BannerPath);
        Emit($"Updated logo for '{mod.Name}' ({mod.Manifest.Logo}).");
    }

    public void ClearModLogo(ModEntry mod)
    {
        DeleteModMediaFile(mod.FolderPath, mod.LogoPath, AutoLogoNames);
        mod.Manifest.Logo = "";
        SaveModManifest(mod);
        mod.ReloadMedia(null, mod.BannerPath);
        Emit($"Removed logo for '{mod.Name}'.");
    }

    public void SetModBanner(ModEntry mod, string sourceImagePath)
    {
        string destPath = CopyModMediaFile(mod.FolderPath, sourceImagePath, "banner", AutoBannerNames);
        mod.Manifest.Banner = Path.GetFileName(destPath);
        mod.Manifest.Image = "";
        SaveModManifest(mod);
        mod.ReloadMedia(mod.LogoPath, destPath);
        Emit($"Updated banner for '{mod.Name}' ({mod.Manifest.Banner}).");
    }

    public void ClearModBanner(ModEntry mod)
    {
        DeleteModMediaFile(mod.FolderPath, mod.BannerPath, AutoBannerNames);
        mod.Manifest.Banner = "";
        mod.Manifest.Image = "";
        SaveModManifest(mod);
        mod.ReloadMedia(mod.LogoPath, null);
        Emit($"Removed banner for '{mod.Name}'.");
    }

    private static string CopyModMediaFile(string modFolder, string sourceImagePath, string baseName, string[] cleanupNames)
    {
        if (!File.Exists(sourceImagePath))
            throw new FileNotFoundException("Selected image file does not exist.", sourceImagePath);

        string srcFull = Path.GetFullPath(sourceImagePath);
        foreach (var old in cleanupNames)
        {
            string oldPath = Path.Combine(modFolder, old);
            if (File.Exists(oldPath) && !string.Equals(Path.GetFullPath(oldPath), srcFull, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(oldPath); } catch { }
            }
        }

        string ext = Path.GetExtension(sourceImagePath).ToLowerInvariant();
        if (ext is not (".png" or ".jpg" or ".jpeg" or ".bmp")) ext = ".png";
        string destPath = Path.Combine(modFolder, baseName + ext);

        if (!string.Equals(srcFull, Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
            File.Copy(sourceImagePath, destPath, overwrite: true);

        return destPath;
    }

    private static void DeleteModMediaFile(string modFolder, string? currentPath, string[] cleanupNames)
    {
        if (!string.IsNullOrWhiteSpace(currentPath) &&
            currentPath.StartsWith(modFolder, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(currentPath))
        {
            try { File.Delete(currentPath); } catch { }
        }
        foreach (var old in cleanupNames)
        {
            string p = Path.Combine(modFolder, old);
            if (File.Exists(p)) { try { File.Delete(p); } catch { } }
        }
    }

    private void ApplyActiveProfileToMods()
    {
        var profile = GetActiveProfile();
        var orderMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < profile.Order.Count; i++)
            orderMap[profile.Order[i]] = i;

        var enabledSet = new HashSet<string>(profile.Enabled, StringComparer.OrdinalIgnoreCase);

        Mods.Sort((a, b) =>
        {
            bool hasA = orderMap.TryGetValue(a.FolderName, out int ia);
            bool hasB = orderMap.TryGetValue(b.FolderName, out int ib);
            if (hasA && hasB) return ia.CompareTo(ib);
            if (hasA) return -1;
            if (hasB) return 1;
            return string.Compare(a.FolderName, b.FolderName, StringComparison.OrdinalIgnoreCase);
        });

        for (int i = 0; i < Mods.Count; i++)
        {
            Mods[i].Priority = i + 1;
            Mods[i].IsEnabled = enabledSet.Contains(Mods[i].FolderName);
        }
    }

    public void SyncModsToActiveProfile()
    {
        if (!modsScanned) return;   // the in-memory list is not the mods folder yet: keep the saved profile as it is
        var profile = GetActiveProfile();
        profile.Order = Mods.Select(m => m.FolderName).ToList();
        profile.Enabled = Mods.Where(m => m.IsEnabled).Select(m => m.FolderName).ToList();
    }

    public void MoveMod(ModEntry mod, int delta)
    {
        int idx = Mods.IndexOf(mod);
        if (idx < 0) return;
        int next = idx + delta;
        if (next < 0 || next >= Mods.Count) return;

        Mods.RemoveAt(idx);
        Mods.Insert(next, mod);
        for (int i = 0; i < Mods.Count; i++) Mods[i].Priority = i + 1;
        RecalculateConflicts();
        SaveConfig();
    }

    public void RecalculateConflicts()
    {
        Conflicts.Clear();
        foreach (var m in Mods)
        {
            m.ConflictCount = 0;
            m.ConflictSummary = "";
        }

        // Priority #1 (index 0) is HIGHEST priority and wins conflicts.
        // Add-on Characters & Add-on Maps load dynamically per slot and do not conflict with replacements.
        var fileOwners = new Dictionary<string, List<(ModEntry Mod, string DisplayPath)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in Mods.Where(m => m.IsEnabled && !m.IsAddon))
        {
            foreach (var file in mod.Files)
            {
                if (!fileOwners.TryGetValue(file.NormalizedTargetKey, out var owners))
                {
                    owners = new List<(ModEntry, string)>();
                    fileOwners[file.NormalizedTargetKey] = owners;
                }
                if (!owners.Any(o => ReferenceEquals(o.Mod, mod)))
                    owners.Add((mod, file.TargetRelativePath));
            }
        }

        var perModConflicts = new Dictionary<ModEntry, List<string>>();
        foreach (var kvp in fileOwners)
        {
            if (kvp.Value.Count <= 1) continue;
            var winner = kvp.Value[0].Mod;
            string displayPath = kvp.Value[0].DisplayPath;
            var names = kvp.Value.Select(o => o.Mod.Name).ToList();

            Conflicts.Add(new ModConflict
            {
                TargetRelativePath = displayPath,
                WinningModName = winner.Name,
                InvolvedModNames = names,
            });

            foreach (var (m, _) in kvp.Value)
            {
                if (!perModConflicts.TryGetValue(m, out var list))
                {
                    list = new List<string>();
                    perModConflicts[m] = list;
                }
                string status = ReferenceEquals(m, winner)
                    ? $"WINS: {displayPath}"
                    : $"OVERRIDDEN by {winner.Name}: {displayPath}";
                list.Add(status);
            }
        }

        foreach (var kvp in perModConflicts)
        {
            kvp.Key.ConflictCount = kvp.Value.Count;
            kvp.Key.ConflictSummary = string.Join(Environment.NewLine, kvp.Value);
        }
    }

    public void SaveModManifest(ModEntry mod)
    {
        string path = Path.Combine(mod.FolderPath, "mod.json");
        WriteJsonAtomic(path, mod.Manifest);
        Emit($"Saved mod.json for '{mod.Name}'.");
    }

    public ModEntry CreateBlankMod(string name, string author, string category, string description,
                                   string modType = "replacement", int baseCharId = 0, int baseMapId = 0)
    {
        string folderName = UniqueModFolderName(name);
        string destDir = Path.Combine(ModsDir, folderName);
        Directory.CreateDirectory(destDir);

        var manifest = new ModManifest
        {
            Id = SanitizeId(folderName),
            Name = name.Trim(),
            Version = "1.0.0",
            Author = string.IsNullOrWhiteSpace(author) ? "Unknown" : author.Trim(),
            Category = modType == "character" ? "Character" : modType == "map" ? "Stage" : (string.IsNullOrWhiteSpace(category) ? "Other" : category.Trim()),
            Description = description?.Trim() ?? "",
            ModType = modType,
            BaseCharacterId = baseCharId,
            BaseMapId = baseMapId,
        };
        WriteJsonAtomic(Path.Combine(destDir, "mod.json"), manifest);
        ScanMods();
        var entry = Mods.First(m => string.Equals(m.FolderName, folderName, StringComparison.OrdinalIgnoreCase));
        Emit($"Created mod template '{entry.Name}' ({modType}) at {entry.FolderPath}.");
        return entry;
    }

    public ModEntry CreateModFromCpkAsset(CpkFileEntry asset, string? customModName = null)
    {
        string modName = string.IsNullOrWhiteSpace(customModName)
            ? $"Mod - {Path.GetFileNameWithoutExtension(asset.FileName)}"
            : customModName.Trim();
        string folderName = UniqueModFolderName(modName);
        string destDir = Path.Combine(ModsDir, folderName);
        Directory.CreateDirectory(destDir);

        string outAssetPath = Path.Combine(destDir, asset.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        CpkArchive.ExtractEntry(asset, outAssetPath);

        var manifest = new ModManifest
        {
            Id = SanitizeId(folderName),
            Name = modName,
            Version = "1.0.0",
            Author = Environment.UserName,
            Category = asset.CpkShortName switch
            {
                "character" => "Character",
                "map" => "Stage",
                "sound" => "Audio",
                _ => "UI / Visual",
            },
            Description = $"Extracted from {asset.CpkFileName} ({asset.RelativePath}) ready for editing.",
        };
        WriteJsonAtomic(Path.Combine(destDir, "mod.json"), manifest);
        ScanMods();
        var entry = Mods.First(m => string.Equals(m.FolderName, folderName, StringComparison.OrdinalIgnoreCase));
        Emit($"Created editable mod '{entry.Name}' from {asset.RelativePath}.");
        return entry;
    }

    public ModEntry InstallFromPath(string sourcePath)
    {
        if (Directory.Exists(sourcePath))
        {
            return InstallFromDirectory(sourcePath);
        }
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("Selected path does not exist.", sourcePath);

        string ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (ext == ".zip")
            return InstallFromZip(sourcePath);
        if (ext == ".cpk")
            return InstallFromCpkFile(sourcePath);

        // Standalone asset file (.pak, .acb, .awb, .mp4, .png, etc.)
        return InstallSingleAssetFile(sourcePath);
    }

    private ModEntry InstallFromDirectory(string sourceDir)
    {
        string baseName = Path.GetFileName(sourceDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string folderName = UniqueModFolderName(baseName);
        string destDir = Path.Combine(ModsDir, folderName);

        // Unwrap single nested folder if it doesn't look like a game directory (e.g., "data", "PS4", "character", etc.)
        string effectiveSource = UnwrapSingleRootFolder(sourceDir);
        CopyDirectoryRecursive(effectiveSource, destDir);

        EnsureModManifest(destDir, baseName);
        ScanMods();
        var entry = Mods.First(m => string.Equals(m.FolderName, folderName, StringComparison.OrdinalIgnoreCase));
        entry.IsEnabled = true;
        RecalculateConflicts();
        SaveConfig();
        Emit($"Installed folder mod '{entry.Name}' ({entry.FileCount} files).");
        return entry;
    }

    private ModEntry InstallFromZip(string zipPath)
    {
        string baseName = Path.GetFileNameWithoutExtension(zipPath);
        string tempDir = Path.Combine(Path.GetTempPath(), "jstars_mod_import_" + Guid.NewGuid().ToString("N"));
        try
        {
            ZipFile.ExtractToDirectory(zipPath, tempDir, overwriteFiles: true);
            string effectiveSource = UnwrapSingleRootFolder(tempDir);
            string folderName = UniqueModFolderName(baseName);
            string destDir = Path.Combine(ModsDir, folderName);
            CopyDirectoryRecursive(effectiveSource, destDir);

            EnsureModManifest(destDir, baseName);
            ScanMods();
            var entry = Mods.First(m => string.Equals(m.FolderName, folderName, StringComparison.OrdinalIgnoreCase));
            entry.IsEnabled = true;
            RecalculateConflicts();
            SaveConfig();
            Emit($"Installed ZIP mod '{entry.Name}' ({entry.FileCount} files).");
            return entry;
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }

    private ModEntry InstallFromCpkFile(string cpkPath)
    {
        string baseName = Path.GetFileNameWithoutExtension(cpkPath);
        var toc = CpkArchive.ParseToc(cpkPath);
        string folderName = UniqueModFolderName(baseName);
        string destDir = Path.Combine(ModsDir, folderName);
        Directory.CreateDirectory(destDir);

        int count = 0;
        foreach (var entry in toc.Entries)
        {
            if (entry.FileSize == 0) continue;
            string outPath = Path.Combine(destDir, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            CpkArchive.ExtractEntry(entry, outPath);
            count++;
        }

        WriteJsonAtomic(Path.Combine(destDir, "mod.json"), new ModManifest
        {
            Id = SanitizeId(folderName),
            Name = baseName,
            Version = "1.0.0",
            Author = "Imported CPK",
            Category = "Other",
            Description = $"Extracted {count} file(s) from {Path.GetFileName(cpkPath)}.",
        });

        ScanMods();
        var mod = Mods.First(m => string.Equals(m.FolderName, folderName, StringComparison.OrdinalIgnoreCase));
        mod.IsEnabled = true;
        RecalculateConflicts();
        SaveConfig();
        Emit($"Imported CPK archive '{mod.Name}' ({count} files extracted).");
        return mod;
    }

    private ModEntry InstallSingleAssetFile(string filePath)
    {
        string fileName = Path.GetFileName(filePath);
        string baseName = Path.GetFileNameWithoutExtension(filePath);
        var resolved = AssetIndex.ResolveModFile(fileName);

        string folderName = UniqueModFolderName(baseName);
        string destDir = Path.Combine(ModsDir, folderName);
        string relTarget = resolved.CanonicalRelativePath.Replace('/', Path.DirectorySeparatorChar);
        string destFile = Path.Combine(destDir, relTarget);
        Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
        File.Copy(filePath, destFile, overwrite: true);

        WriteJsonAtomic(Path.Combine(destDir, "mod.json"), new ModManifest
        {
            Id = SanitizeId(folderName),
            Name = baseName,
            Version = "1.0.0",
            Author = "Local File",
            Category = "Other",
            Description = resolved.AutoMatchedByFileName
                ? $"Auto-matched '{fileName}' -> {resolved.CanonicalRelativePath}"
                : $"Single-file mod for {resolved.CanonicalRelativePath}",
        });

        ScanMods();
        var mod = Mods.First(m => string.Equals(m.FolderName, folderName, StringComparison.OrdinalIgnoreCase));
        mod.IsEnabled = true;
        RecalculateConflicts();
        SaveConfig();
        Emit($"Installed single-file mod '{mod.Name}' -> {resolved.CanonicalRelativePath}.");
        return mod;
    }

    public void DeleteMod(ModEntry mod)
    {
        if (Directory.Exists(mod.FolderPath))
        {
            Directory.Delete(mod.FolderPath, recursive: true);
        }
        Mods.Remove(mod);
        for (int i = 0; i < Mods.Count; i++) Mods[i].Priority = i + 1;
        RecalculateConflicts();
        SaveConfig();
        Emit($"Deleted mod '{mod.Name}'.");
    }

    public static bool IsGameRuntimeRunning()
    {
        return Process.GetProcessesByName("jstars_runtime").Length > 0;
    }

    /// <summary>
    /// Ensures permanent, verified backups of all 7 vanilla CPK TOC chunks exist before any modification.
    /// </summary>
    public void EnsureVanillaTocBackups(string gameFolder)
    {
        Directory.CreateDirectory(TocBackupDir);
        string dataPs4 = GameSpec.GetDataPs4Dir(gameFolder);

        foreach (var spec in GameSpec.Cpks)
        {
            string backupPath = Path.Combine(TocBackupDir, spec.FileName + ".toc.bak");
            string metaPath = Path.Combine(TocBackupDir, spec.FileName + ".toc.json");
            if (File.Exists(backupPath) && File.Exists(metaPath))
                continue;

            string cpkPath = Path.Combine(dataPs4, spec.FileName);
            if (!File.Exists(cpkPath)) continue;

            var hdr = CpkArchive.ReadHeader(cpkPath);
            if (hdr.FileLength != spec.ExpectedSize || hdr.Files != spec.ExpectedFileCount)
            {
                Emit($"Warning: {spec.FileName} differs from expected vanilla size/count ({hdr.FileLength:N0} B / {hdr.Files} files). Backing up current TOC.");
            }

            byte[] rawToc = CpkArchive.ReadRawTocChunk(cpkPath, hdr);
            File.WriteAllBytes(backupPath, rawToc);

            var meta = new CpkDeployRecord
            {
                TocOffset = hdr.TocOffset,
                TocSize = hdr.TocSize,
                ExpectedCpkSize = hdr.FileLength,
                VanillaTocSha256 = GameSpec.ComputeSha256(rawToc),
            };
            WriteJsonAtomic(metaPath, meta);
            Emit($"Backed up vanilla TOC for {spec.FileName} ({rawToc.Length:N0} B, SHA-256 {meta.VanillaTocSha256[..12]}...).");
        }
    }

    public DeployReport Deploy()
    {
        if (IsPs3) return DeployPs3();
        var messages = new List<string>();
        if (IsGameRuntimeRunning())
        {
            string err = "jstars_runtime.exe is currently running! Close the game before deploying mods.";
            Emit("ERROR: " + err);
            return new DeployReport(false, 0, 0, 0, 0, new List<string> { err });
        }

        var validation = GameSpec.ValidateGameFolder(Config.GameFolder);
        LastValidation = validation;
        if (!validation.IsValid)
        {
            foreach (var e in validation.Errors) Emit("ERROR: " + e);
            return new DeployReport(false, 0, 0, 0, 0, validation.Errors);
        }

        string gameFolder = Config.GameFolder;
        string dataPs4 = GameSpec.GetDataPs4Dir(gameFolder);

        // Step 1: Backup vanilla TOCs (only happens once, never overwrites existing vanilla backups)
        EnsureVanillaTocBackups(gameFolder);

        // Step 2: Cleanly restore previous deployment first so disabled/removed mods leave zero residue
        if (State.Deployed)
        {
            RestoreVanillaInternal(quiet: true);
        }

        // Step 3: Split enabled mods into static replacements vs dynamic Add-on Characters & Add-on Maps
        // PS3 conversions (platform "ps3") hold PS3-format files: on the PS4 game they would break the archives' contents, so they are skipped.
        foreach (var ps3Only in Mods.Where(m => m.IsEnabled && string.Equals(m.Manifest.Platform, "ps3", StringComparison.OrdinalIgnoreCase)))
        {
            string skip = $"SKIPPED '{ps3Only.Name}': it is a PS3-format mod (for the PS3 port target), not for the PS4 game.";
            messages.Add(skip);
            Emit(skip);
        }
        var enabledMods = Mods.Where(m => m.IsEnabled && !string.Equals(m.Manifest.Platform, "ps3", StringComparison.OrdinalIgnoreCase)).ToList();
        var replacementMods = enabledMods.Where(m => !m.IsAddon).ToList();
        var addonChars = enabledMods.Where(m => m.IsAddonCharacter).ToList();
        var addonMaps = enabledMods.Where(m => m.IsAddonMap).SelectMany(m => m.Stages()).ToList();
        foreach (var empty in addonMaps.Where(m => m.Files.Count == 0).ToList())
        {
            string w = $"WARNING: stage '{empty.Name}' has no files in its folder and was left out ({empty.FolderName}).";
            messages.Add(w);
            Emit(w);
            addonMaps.Remove(empty);
        }

        var winningFiles = new Dictionary<string, (ModEntry Mod, ModFileMapping File)>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in replacementMods)
        {
            foreach (var file in mod.Files)
            {
                if (!winningFiles.ContainsKey(file.NormalizedTargetKey))
                {
                    winningFiles[file.NormalizedTargetKey] = (mod, file);
                }
            }
        }

        // Step 3b: Merge Add-on Stage Select previews & Character Select portraits into the shared UI packs
        // (extra uniquely named textures; vanilla textures untouched) so they show the first time the menus open.
        var generatedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // game rel path -> generated file
        AddonUiMerger.Result? uiMerge = null;
        if (addonChars.Count > 0 || addonMaps.Count > 0)
        {
            try
            {
                uiMerge = AddonUiMerger.Build(GeneratedDir, AssetIndex,
                    key => winningFiles.TryGetValue(key, out var w) ? w.File.SourceFullPath : null,
                    addonChars, addonMaps);
                foreach (var m in uiMerge.Messages)
                {
                    messages.Add(m);
                    Emit(m);
                }
                foreach (var (rel, path) in uiMerge.Files)
                {
                    winningFiles.Remove(rel.Replace('\\', '/').ToLowerInvariant());
                    generatedFiles[rel] = path;
                }
            }
            catch (Exception ex)
            {
                string w = "WARNING: Add-on UI texture merge failed (previews/portraits will fall back to base images): " + ex.Message;
                messages.Add(w);
                Emit(w);
                uiMerge = null;
                generatedFiles.Clear();
            }
        }

        // Group CPK masks per archive
        var masksByCpk = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in GameSpec.Cpks)
            masksByCpk[spec.FileName] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (_, (_, file)) in winningFiles)
        {
            if (file.TargetKind == AssetTargetKind.CpkRedirect &&
                AssetIndex.TryResolveRelativePath(file.TargetRelativePath, out var cpkEntry) &&
                cpkEntry != null)
            {
                masksByCpk[cpkEntry.CpkFileName].Add(cpkEntry.NormalizedKey);
            }
        }

        var newState = new DeployState
        {
            Deployed = true,
            DeployedAtUtc = DateTime.UtcNow.ToString("O"),
            GameFolder = gameFolder,
            ProfileName = Config.ActiveProfile,
            DeployedMods = enabledMods.Select(m => m.FolderName).ToList(),
        };

        int totalMasked = 0;
        int modifiedCpks = 0;

        foreach (var rel in generatedFiles.Keys)
        {
            if (AssetIndex.TryResolveRelativePath(rel, out var genEntry) && genEntry != null)
                masksByCpk[genEntry.CpkFileName].Add(genEntry.NormalizedKey);
        }

        // Step 4: Apply TOC masks to each affected CPK (preserving exact file size & file count!)
        foreach (var spec in GameSpec.Cpks)
        {
            var toMask = masksByCpk[spec.FileName];
            if (toMask.Count == 0) continue;

            string cpkPath = Path.Combine(dataPs4, spec.FileName);
            string backupTocPath = Path.Combine(TocBackupDir, spec.FileName + ".toc.bak");
            string metaPath = Path.Combine(TocBackupDir, spec.FileName + ".toc.json");

            byte[] vanillaToc = File.ReadAllBytes(backupTocPath);
            var meta = JsonSerializer.Deserialize<CpkDeployRecord>(File.ReadAllText(metaPath), JsonOpts)!;

            byte[] maskedToc = CpkArchive.BuildMaskedTocChunk(vanillaToc, cpkPath, toMask, out int maskedCount);
            CpkArchive.WriteTocChunkInPlace(cpkPath, meta.TocOffset, maskedToc, meta.ExpectedCpkSize);

            // Verify post-write CPK TOC parses cleanly and still has exact file count
            var verifyToc = CpkArchive.ParseToc(cpkPath);
            if (verifyToc.Entries.Count != spec.ExpectedFileCount)
                throw new InvalidDataException($"Post-write verification failed for {spec.FileName}: file count {verifyToc.Entries.Count} != {spec.ExpectedFileCount}.");

            newState.ModifiedCpks[spec.FileName] = new CpkDeployRecord
            {
                TocOffset = meta.TocOffset,
                TocSize = meta.TocSize,
                ExpectedCpkSize = meta.ExpectedCpkSize,
                VanillaTocSha256 = meta.VanillaTocSha256,
                MaskedPaths = toMask.OrderBy(x => x).ToList(),
            };

            totalMasked += maskedCount;
            modifiedCpks++;
            string m = $"Masked {maskedCount} TOC entry(s) in {spec.FileName} (size={meta.ExpectedCpkSize:N0} B, count={spec.ExpectedFileCount} preserved).";
            messages.Add(m);
            Emit(m);
        }

        // Step 5: Deploy loose files to data/PS4/<TargetRelativePath>
        int deployedFiles = 0;
        foreach (var (_, (mod, file)) in winningFiles)
        {
            string relOs = file.TargetRelativePath.Replace('/', Path.DirectorySeparatorChar);
            string destPath = Path.Combine(dataPs4, relOs);
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

            // If this replaces an existing vanilla loose file (e.g. mainmode.mp4), back it up once!
            if (file.TargetKind == AssetTargetKind.VanillaLooseFile && File.Exists(destPath))
            {
                string looseBackupPath = Path.Combine(LooseBackupDir, relOs);
                if (!File.Exists(looseBackupPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(looseBackupPath)!);
                    File.Copy(destPath, looseBackupPath, overwrite: false);
                    Emit($"Backed up vanilla loose file: {file.TargetRelativePath}");
                }
                newState.BackedUpVanillaLooseFiles.Add(file.TargetRelativePath);
            }

            if (File.Exists(destPath))
            {
                File.SetAttributes(destPath, FileAttributes.Normal);
                File.Delete(destPath);
            }

            DeploySingleFile(file.SourceFullPath, destPath, Config.UseHardlinks);
            newState.DeployedLooseFiles.Add(file.TargetRelativePath);
            deployedFiles++;
        }

        // Step 5b: Deploy generated merged UI packs (Add-on previews & portraits)
        foreach (var (rel, path) in generatedFiles)
        {
            string destPath = Path.Combine(dataPs4, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            if (File.Exists(destPath))
            {
                File.SetAttributes(destPath, FileAttributes.Normal);
                File.Delete(destPath);
            }
            DeploySingleFile(path, destPath, Config.UseHardlinks);
            newState.DeployedLooseFiles.Add(rel);
            deployedFiles++;
        }

        // Step 6: Generate custom-roster.json for dynamic Add-on Characters & Add-on Maps
        string customRosterPath = Path.Combine(gameFolder, "custom-roster.json");
        if (addonChars.Count > 0 || addonMaps.Count > 0)
        {
            var roster = new CustomRosterManifest
            {
                Version = 1,
                UiSrd = uiMerge?.UiSrdPath?.Replace(Path.DirectorySeparatorChar, '/'),
                UiSrdv = uiMerge?.UiSrdvPath?.Replace(Path.DirectorySeparatorChar, '/'),
            };
            for (int slot = 0; slot < addonChars.Count; slot++)
            {
                var c = addonChars[slot];
                var entry = new CustomRosterCharacter
                {
                    Id = c.Id,
                    Name = c.Name,
                    Author = c.Author,
                    BaseCharacterId = c.Manifest.BaseCharacterId,
                    UiSlot = slot,
                };
                foreach (var f in c.Files)
                    entry.Files[f.NormalizedTargetKey] = f.SourceFullPath.Replace('\\', '/');
                roster.Characters.Add(entry);
            }
            for (int slot = 0; slot < addonMaps.Count; slot++)
            {
                var m = addonMaps[slot];
                var entry = new CustomRosterMap
                {
                    Id = m.Id,
                    Name = m.Name,
                    Author = m.Author,
                    BaseMapId = m.Manifest.BaseMapId,
                    UiSlot = slot,
                };
                bool previewMerged = uiMerge?.MapsWithPreview.Contains(m.FolderName) == true;
                foreach (var f in m.Files)
                {
                    // The Stage Select pack is now merged globally (preview lives under its own texture name),
                    // so it must not be swapped per-map anymore (that made vanilla Namek show the add-on's picture).
                    if (previewMerged && f.NormalizedTargetKey.StartsWith(AddonUiMerger.MapSelectPrefix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    entry.Files[f.NormalizedTargetKey] = f.SourceFullPath.Replace('\\', '/');
                }
                roster.Maps.Add(entry);
            }
            WriteJsonAtomic(customRosterPath, roster);
            string rm = $"Wrote custom-roster.json ({roster.Characters.Count} add-on character(s), {roster.Maps.Count} add-on map(s)).";
            messages.Add(rm);
            Emit(rm);

            // Ensure Mod-Enabled Runtime is installed so in-game native menus load custom-roster.json
            if (File.Exists(ModdedRuntimeSource) && !IsModdedRuntimeActive())
            {
                InstallModdedRuntime();
                messages.Add("Activated Mod-Enabled jstars_runtime.exe for Add-on Characters & Maps.");
            }
        }
        else if (File.Exists(customRosterPath))
        {
            File.Delete(customRosterPath);
        }

        if (enabledMods.Count == 0)
        {
            newState.Deployed = false;
        }

        State = newState;
        SaveDeployState();
        SaveConfig();

        string summary = enabledMods.Count == 0
            ? "No mods enabled — game is in clean vanilla state."
            : $"Deployed {enabledMods.Count} mod(s) ({addonChars.Count} add-on char(s), {addonMaps.Count} add-on map(s), {deployedFiles} replacement file(s), {totalMasked} CPK mask(s)).";
        messages.Add(summary);
        Emit(summary);

        return new DeployReport(true, enabledMods.Count, deployedFiles + addonChars.Count + addonMaps.Count, totalMasked, modifiedCpks, messages);
    }

    private DeployReport DeployPs3()
    {
        var info = Ps3Port.Inspect(Config.Ps3PortFolder);
        Ps3Info = info;
        var result = Ps3Port.Deploy(info, AssetIndex, Mods, Config.UseHardlinks, Ps3State, Config.ActiveProfile, Emit);
        if (result.Success)
        {
            Ps3State = result.State;
            SavePs3DeployState();
            SaveConfig();
        }
        return new DeployReport(result.Success, result.State.PortModIds.Count, result.DeployedFileCount, 0, 0, result.Messages);
    }

    /// <summary>
    /// The saved PS3 deploy state only counts the port mod folders that are still there (the port folder may have been
    /// reinstalled, moved, or cleaned by hand), so the "MODDED" badge never claims mods the port will not load.
    /// </summary>
    private void ReconcilePs3State(Ps3PortInfo info)
    {
        if (!Ps3State.Deployed && Ps3State.PortModIds.Count == 0) return;
        bool samePort = string.Equals(Path.GetFullPath(Ps3State.PortFolder.Length > 0 ? Ps3State.PortFolder : "."),
                                      string.IsNullOrWhiteSpace(info.PortFolder) ? "" : Path.GetFullPath(info.PortFolder),
                                      StringComparison.OrdinalIgnoreCase);
        var present = samePort
            ? Ps3State.PortModIds.Where(id => File.Exists(Path.Combine(info.ModsDir, id, Ps3Port.MarkerFileName))).ToList()
            : new List<string>();
        if (present.Count == Ps3State.PortModIds.Count && samePort) return;
        if (present.Count == 0)
        {
            if (Ps3State.Deployed) Emit("The PS3 port no longer has the mods of the last Deploy (folder changed or cleaned): state reset to stock.");
            Ps3State = new Ps3DeployState();
        }
        else
        {
            Ps3State.PortModIds = present;
        }
        SavePs3DeployState();
    }

    public sealed record ConvertReport(bool Success, ModEntry? Created, List<string> Messages);

    /// <summary>
    /// Makes a PS3 copy of a PS4 texture mod: every changed texture in its "_v" packs is converted to the PS3 layout (Ps3Convert) and the
    /// result is a new replacement mod "&lt;folder&gt;-PS3" next to it. Needs both games: the PS4 folder (the vanilla PS4 files describe where
    /// the mod's textures are) and the PS3 port's disc. Files that are the same on both platforms (sound banks) are copied; model geometry
    /// ("_i" packs, changed models in "_m" packs) is not converted and is reported.
    /// </summary>
    public ConvertReport ConvertModToPs3(ModEntry mod)
    {
        var msgs = new List<string>();
        void Say(string m) { msgs.Add(m); Emit(m); }
        var ps3 = Ps3Port.Inspect(Config.Ps3PortFolder);
        if (!ps3.IsValid) { Say("ERROR: the PS3 port folder is not set or not valid (Settings): " + string.Join(" ", ps3.Errors)); return new ConvertReport(false, null, msgs); }
        var ps4Check = GameSpec.ValidateGameFolder(Config.GameFolder);
        if (!Directory.Exists(GameSpec.GetDataPs4Dir(Config.GameFolder)))
        {
            Say("ERROR: converting needs the PS4 game folder too (Settings, PS4 target): its vanilla files say where the mod's textures are.");
            return new ConvertReport(false, null, msgs);
        }
        if (!ps4Check.IsValid) foreach (var w in ps4Check.Errors) Say("WARNING (PS4 folder): " + w);

        var idx3 = IsPs3 && AssetIndex.TotalCount > 0 ? AssetIndex : GameAssetIndex.LoadFromDir(ps3.DataDir, Ps3Port.Cpks, null);
        var idx4 = !IsPs3 && AssetIndex.TotalCount > 0 ? AssetIndex : GameAssetIndex.Load(Config.GameFolder, TocBackupDir);
        byte[] Read(CpkFileEntry e)
        {
            var b = new byte[e.FileSize];
            using var fs = new FileStream(e.CpkFullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek(e.AbsoluteOffset, SeekOrigin.Begin);
            fs.ReadExactly(b, 0, b.Length);
            return b;
        }

        if (mod.HasSeveralMaps)
        {
            Say($"ERROR: '{mod.Name}' holds {mod.MapCount} stages; convert single-stage mods one at a time.");
            return new ConvertReport(false, null, msgs);
        }
        var outputs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var byTarget = mod.Files.GroupBy(f => f.NormalizedTargetKey).ToDictionary(g => g.Key, g => g.First());
        var doneModelStems = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in byTarget.Values)
        {
            string rel = f.TargetRelativePath.Replace('\\', '/');
            if (!idx3.TryResolveRelativePath(rel, out var e3) || e3 == null) { Say($"  {rel}: not on the PS3 disc, skipped"); continue; }
            byte[] modRaw = File.ReadAllBytes(f.SourceFullPath);
            byte[] modDec;
            try { modDec = SrdPack.Unwrap(modRaw); } catch (Exception ex) { Say($"  {rel}: cannot read it ({ex.Message}), skipped"); continue; }
            if (!Ps3Convert.IsPs4Pack(modDec))
            {
                if (Ps3Port.SniffPlatform(f.SourceFullPath) == AssetPlatform.Ps3 || rel.EndsWith(".acb", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".awb", StringComparison.OrdinalIgnoreCase))
                {
                    outputs[e3.RelativePath] = modRaw;
                    Say($"  {rel}: same format on both platforms, copied");
                }
                else Say($"  {rel}: not a pack this tool converts, skipped");
                continue;
            }
            if (rel.StartsWith("map/battle_map/", StringComparison.OrdinalIgnoreCase) && rel.EndsWith("_param_m.pak", StringComparison.OrdinalIgnoreCase))
            {
                // A stage's parameters (start positions, breakable objects, ...): data files and node scenes, converted where they line up.
                string stem = rel[..^"_m.pak".Length];
                if (!doneModelStems.Add(stem.ToLowerInvariant())) continue;
                ConvertNestedPair(stem, byTarget, idx3, idx4, Read, outputs, Say);
                continue;
            }
            if (rel.StartsWith("map/battle_map/", StringComparison.OrdinalIgnoreCase) && !rel.Contains("_param_", StringComparison.OrdinalIgnoreCase) &&
                (rel.EndsWith("_m.pak", StringComparison.OrdinalIgnoreCase) || rel.EndsWith("_v.pak", StringComparison.OrdinalIgnoreCase)))
            {
                // A stage: its scenes (meshes, collision) and textures, the _m and _v packs together, once per stem.
                string stem = rel[..^"_m.pak".Length];
                if (!doneModelStems.Add(stem.ToLowerInvariant())) continue;
                ConvertStagePair(stem, byTarget, idx3, idx4, Read, outputs, Say);
                continue;
            }
            if ((rel.EndsWith("_m.pak", StringComparison.OrdinalIgnoreCase) || rel.EndsWith("_v.pak", StringComparison.OrdinalIgnoreCase)) &&
                IsNestedPair(rel[..^"_m.pak".Length], idx3, Read))
            {
                // Packs in packs (battle_character: effects, battle HUD): converted together, once per stem.
                string stem = rel[..^"_m.pak".Length];
                if (!doneModelStems.Add(stem.ToLowerInvariant())) continue;
                ConvertNestedPair(stem, byTarget, idx3, idx4, Read, outputs, Say);
                continue;
            }
            if (rel.EndsWith("_m.pak", StringComparison.OrdinalIgnoreCase) || rel.EndsWith("_i.pak", StringComparison.OrdinalIgnoreCase))
            {
                // A model: its "_m" (description) and "_i" (geometry) packs are converted together, once per stem.
                string stem = rel[..^"_m.pak".Length];
                if (!doneModelStems.Add(stem.ToLowerInvariant())) continue;
                ConvertModelPair(stem, byTarget, idx3, idx4, Read, outputs, Say);
                continue;
            }
            if (!rel.EndsWith("_v.pak", StringComparison.OrdinalIgnoreCase))
            {
                Say($"  {rel}: not a pack this tool converts, skipped");
                continue;
            }
            string mrel = rel[..^"_v.pak".Length] + "_m.pak";
            if (!idx3.TryResolveRelativePath(mrel, out var m3) || m3 == null || !idx4.TryResolveRelativePath(mrel, out var m4) || m4 == null ||
                !idx4.TryResolveRelativePath(rel, out var e4) || e4 == null)
            {
                Say($"  {rel}: its texture table ({mrel}) is not on both discs, skipped");
                continue;
            }
            byte[] ps4ModM = byTarget.TryGetValue(mrel.ToLowerInvariant(), out var modM) ? SrdPack.Unwrap(File.ReadAllBytes(modM.SourceFullPath)) : SrdPack.Unwrap(Read(m4));
            try
            {
                byte[] ps3VanVRaw = Read(e3);
                var r = Ps3Convert.ConvertTexturePack(modDec, SrdPack.Unwrap(Read(e4)), ps4ModM, SrdPack.Unwrap(Read(m4)), SrdPack.Unwrap(ps3VanVRaw), SrdPack.Unwrap(Read(m3)));
                foreach (var n in r.Notes) Say($"    {n}");
                if (r.TexturesConverted == 0) { Say($"  {rel}: no changed texture found, skipped"); continue; }
                byte[] packed = Ps3Convert.CompressLike(r.Ps3Decompressed, ps3VanVRaw);
                outputs[e3.RelativePath] = packed;
                Say($"  {rel}: {r.TexturesConverted} texture(s) converted, {r.TexturesKept} kept from the PS3 disc ({ModFileMapping.FormatBytes(packed.Length)}, PS3 original {ModFileMapping.FormatBytes(ps3VanVRaw.Length)})");
            }
            catch (Exception ex)
            {
                Say($"  {rel}: conversion failed ({ex.Message}), skipped");
            }
        }
        if (outputs.Count == 0)
        {
            Say($"Nothing of '{mod.Name}' could be converted to PS3.");
            return new ConvertReport(false, null, msgs);
        }

        string folder = UniqueModFolderName(mod.FolderName + "-PS3");
        string dir = Path.Combine(ModsDir, folder);
        Directory.CreateDirectory(dir);
        foreach (var (rel, bytes) in outputs)
        {
            string dest = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.WriteAllBytes(dest, bytes);
        }
        foreach (var media in new[] { mod.LogoPath, mod.BannerPath })
            if (!string.IsNullOrWhiteSpace(media) && File.Exists(media)) File.Copy(media, Path.Combine(dir, Path.GetFileName(media)), overwrite: true);
        WriteJsonAtomic(Path.Combine(dir, "mod.json"), new ModManifest
        {
            Id = SanitizeId(folder),
            Name = mod.Name + " (PS3)",
            Version = mod.Version,
            Author = mod.Author,
            Category = mod.Category,
            Description = $"PS3 conversion of '{mod.Name}' made by the Mod Loader." +
                          (mod.IsAddonCharacter ? " On the PS3 port it is an added fighter (slot 19, 20 or 21) after its base fighter." :
                           mod.IsAddonMap ? " On the PS3 port it is an added stage in Stage Select, after the stock stages." : "") +
                          (string.IsNullOrWhiteSpace(mod.Description) ? "" : " " + mod.Description),
            ModType = mod.IsAddonCharacter ? "character" : mod.IsAddonMap ? "map" : "replacement",
            BaseCharacterId = mod.Manifest.BaseCharacterId,
            BaseMapId = mod.Manifest.BaseMapId,
            DisplayName = mod.Manifest.DisplayName,
            Logo = mod.LogoPath != null ? Path.GetFileName(mod.LogoPath) : "",
            Banner = mod.BannerPath != null ? Path.GetFileName(mod.BannerPath) : "",
            Platform = "ps3",
        });
        ScanMods();
        SaveConfig();
        var created = Mods.FirstOrDefault(m => string.Equals(m.FolderName, folder, StringComparison.OrdinalIgnoreCase));
        Say($"Created PS3 mod '{folder}' ({outputs.Count} file(s)). Enable it and deploy with the PS3 target.");
        return new ConvertReport(true, created, msgs);
    }

    /// <summary>
    /// A stage's "_m"/"_v" pair (map/battle_map/mapNN): the changed textures of its "_v" pack (Ps3Convert.ConvertTexturePack, in place), then
    /// every scene (.srd + .srdv) the mod changed (Ps3ModelConvert.ConvertScene: meshes appended to the scene's .srdv, collision converted).
    /// </summary>
    private static void ConvertStagePair(string stem, Dictionary<string, ModFileMapping> byTarget, GameAssetIndex idx3, GameAssetIndex idx4,
        Func<CpkFileEntry, byte[]> read, Dictionary<string, byte[]> outputs, Action<string> say)
    {
        string mrel = stem + "_m.pak", vrel = stem + "_v.pak";
        if (!idx3.TryResolveRelativePath(mrel, out var m3) || m3 == null || !idx4.TryResolveRelativePath(mrel, out var m4) || m4 == null ||
            !idx3.TryResolveRelativePath(vrel, out var v3) || v3 == null || !idx4.TryResolveRelativePath(vrel, out var v4) || v4 == null)
        {
            say($"  {stem}_m/_v.pak: this stage is not on both discs, skipped");
            return;
        }
        try
        {
            byte[] m3Raw = read(m3), v3Raw = read(v3);
            byte[] van3M = SrdPack.Unwrap(m3Raw), van3V = SrdPack.Unwrap(v3Raw);
            byte[] van4M = SrdPack.Unwrap(read(m4)), van4V = SrdPack.Unwrap(read(v4));
            byte[] mod4M = byTarget.TryGetValue(mrel.ToLowerInvariant(), out var fm) ? SrdPack.Unwrap(File.ReadAllBytes(fm.SourceFullPath)) : van4M;
            byte[] mod4V = byTarget.TryGetValue(vrel.ToLowerInvariant(), out var fv) ? SrdPack.Unwrap(File.ReadAllBytes(fv.SourceFullPath)) : van4V;

            // 1. textures (in place, at the PS3 records' sizes)
            byte[] newV = van3V;
            int tex = 0;
            var tr = Ps3Convert.ConvertTexturePack(mod4V, van4V, mod4M, van4M, van3V, van3M);
            if (tr.TexturesConverted > 0) { newV = tr.Ps3Decompressed; tex = tr.TexturesConverted; }
            foreach (var n in tr.Notes.Where(n => !n.Contains("outside the textures") && !n.Contains("not in the mod's texture table") && !n.Contains(".pak:")).Take(10))
                say($"    {n}");

            // 2. scenes
            var p4m = Ps3Convert.ParsePack(mod4M)!; var p4vm = Ps3Convert.ParsePack(van4M)!; var p3m = Ps3Convert.ParsePack(van3M)!;
            var p4v = Ps3Convert.ParsePack(mod4V)!; var p4vv = Ps3Convert.ParsePack(van4V)!; var p3v = Ps3Convert.ParsePack(newV)!;
            var repM = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var repV = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            int meshes = 0, blocks = 0, scenes = 0;
            foreach (var e3 in p3m.Entries.Where(e => e.Size > 0 && e.Name.EndsWith(".srd", StringComparison.OrdinalIgnoreCase)))
            {
                string n4 = Ps3Convert.ToPs4Name(e3.Name);
                if (n4.EndsWith("_texture.srd", StringComparison.OrdinalIgnoreCase) || n4.EndsWith("_shader.srd", StringComparison.OrdinalIgnoreCase)) continue;
                var em = p4m.Find(n4); var ev = p4vm.Find(n4);
                var emv = p4v.Find(n4 + "v"); var evv = p4vv.Find(n4 + "v"); var e3v = p3v.Find(e3.Name + "v");
                if (em == null || ev == null || emv == null || evv == null || e3v == null) continue;
                byte[] mSrd = p4m.Bytes(em), vSrd = p4vm.Bytes(ev), mSrdv = p4v.Bytes(emv), vSrdv = p4vv.Bytes(evv);
                if (mSrd.AsSpan().SequenceEqual(vSrd) && mSrdv.AsSpan().SequenceEqual(vSrdv)) continue;
                try
                {
                    var r = Ps3ModelConvert.ConvertScene(mSrd, mSrdv, vSrd, vSrdv, p3m.Bytes(e3), p3v.Bytes(e3v));
                    foreach (var n in r?.Notes.Take(12) ?? Enumerable.Empty<string>()) say($"    {e3.Name}: {n}");
                    if (r == null) continue;
                    repM[e3.Name] = r.Ps3Srd;
                    repV[e3v.Name] = r.Ps3Srdv;
                    meshes += r.Meshes; blocks += r.Blocks; scenes++;
                }
                catch (Exception ex) { say($"    {e3.Name}: not converted ({ex.Message})"); }
            }
            byte[] outM = repM.Count > 0 ? Ps3ModelConvert.RebuildPs3Pack(van3M, repM) : van3M;
            byte[] outV = repV.Count > 0 ? Ps3ModelConvert.RebuildPs3Pack(newV, repV) : newV;
            if (repM.Count > 0) outputs[m3.RelativePath] = Ps3Convert.CompressLike(outM, m3Raw);
            if (repV.Count > 0 || tex > 0) outputs[v3.RelativePath] = Ps3Convert.CompressLike(outV, v3Raw);
            say(scenes == 0 && tex == 0
                ? $"  {stem}_m/_v.pak: nothing the converter could carry over"
                : $"  {stem}_m/_v.pak: {scenes} scene(s) ({meshes} mesh(es), {blocks} data/collision block(s)) and {tex} texture(s) converted (PS3 _v {ModFileMapping.FormatBytes(outV.Length)}, original {ModFileMapping.FormatBytes(van3V.Length)} unpacked)");
        }
        catch (Exception ex)
        {
            say($"  {stem}_m/_v.pak: conversion failed ({ex.Message}), skipped");
        }
    }

    /// <summary>True when the PS3 disc's "_m" pack of this stem holds packs (effect packs, image packs) rather than files.</summary>
    private static bool IsNestedPair(string stem, GameAssetIndex idx3, Func<CpkFileEntry, byte[]> read)
    {
        if (!idx3.TryResolveRelativePath(stem + "_m.pak", out var m3) || m3 == null) return false;
        try
        {
            var dec = SrdPack.Unwrap(read(m3));
            var pk = Ps3Convert.ParsePack(dec);
            // a model pack also holds a few small packs (color_effect_*, voice streams) next to its .srd models: it stays a model
            return pk != null && pk.Entries.Any(e => e.Name.EndsWith(".pak", StringComparison.OrdinalIgnoreCase)) &&
                   !pk.Entries.Any(e => e.Size > 0 && e.Name.EndsWith(".srd", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    /// <summary>A "_m"/"_v" pair of nested packs (Ps3Convert.ConvertNestedPair): effect colors and textures at any depth.</summary>
    private static void ConvertNestedPair(string stem, Dictionary<string, ModFileMapping> byTarget, GameAssetIndex idx3, GameAssetIndex idx4,
        Func<CpkFileEntry, byte[]> read, Dictionary<string, byte[]> outputs, Action<string> say)
    {
        string mrel = stem + "_m.pak", vrel = stem + "_v.pak";
        if (!idx3.TryResolveRelativePath(mrel, out var m3) || m3 == null || !idx4.TryResolveRelativePath(mrel, out var m4) || m4 == null)
        {
            say($"  {mrel}: not on both discs, skipped");
            return;
        }
        idx3.TryResolveRelativePath(vrel, out var v3); idx4.TryResolveRelativePath(vrel, out var v4);
        byte[] m3Raw = read(m3);
        byte[] van4M = SrdPack.Unwrap(read(m4));
        byte[] mod4M = byTarget.TryGetValue(mrel.ToLowerInvariant(), out var fm) ? SrdPack.Unwrap(File.ReadAllBytes(fm.SourceFullPath)) : van4M;
        byte[]? v3Raw = v3 != null ? read(v3) : null;
        byte[]? van4V = v4 != null ? SrdPack.Unwrap(read(v4)) : null;
        byte[]? mod4V = byTarget.TryGetValue(vrel.ToLowerInvariant(), out var fv) ? SrdPack.Unwrap(File.ReadAllBytes(fv.SourceFullPath)) : van4V;
        try
        {
            var r = Ps3Convert.ConvertNestedPair(mod4M, van4M, SrdPack.Unwrap(m3Raw), mod4V, van4V, v3Raw != null ? SrdPack.Unwrap(v3Raw) : null);
            foreach (var n in r.Notes.Take(30)) say($"    {n}");
            if (r.Notes.Count > 30) say($"    ... and {r.Notes.Count - 30} more note(s)");
            if (r.Ps3M != null) outputs[m3.RelativePath] = Ps3Convert.CompressLike(r.Ps3M, m3Raw);
            if (r.Ps3V != null && v3 != null) outputs[v3.RelativePath] = Ps3Convert.CompressLike(r.Ps3V, v3Raw!);
            say(r.Ps3M == null && r.Ps3V == null
                ? $"  {stem}_m/_v.pak: nothing the converter could carry over"
                : $"  {stem}_m/_v.pak: {r.DataFiles} effect file(s) and {r.Textures} texture(s) converted");
        }
        catch (Exception ex)
        {
            say($"  {stem}_m/_v.pak: conversion failed ({ex.Message}), skipped");
        }
    }

    /// <summary>
    /// One model ("_m" + "_i" packs): every model .srd the mod changed (or whose .srdi it changed) is converted with Ps3ModelConvert against
    /// the PS3 disc's model, and both PS3 packs are rebuilt. The mod's own pack is used where it ships one, else the vanilla PS4 one.
    /// </summary>
    private static void ConvertModelPair(string stem, Dictionary<string, ModFileMapping> byTarget, GameAssetIndex idx3, GameAssetIndex idx4,
        Func<CpkFileEntry, byte[]> read, Dictionary<string, byte[]> outputs, Action<string> say)
    {
        string mrel = stem + "_m.pak", irel = stem + "_i.pak";
        if (!idx3.TryResolveRelativePath(mrel, out var m3) || m3 == null || !idx4.TryResolveRelativePath(mrel, out var m4) || m4 == null ||
            !idx3.TryResolveRelativePath(irel, out var i3) || i3 == null || !idx4.TryResolveRelativePath(irel, out var i4) || i4 == null)
        {
            say($"  {stem}_m/_i.pak: this model is not on both discs, skipped");
            return;
        }
        byte[] van3MRaw = read(m3), van3IRaw = read(i3);
        byte[] van3M = SrdPack.Unwrap(van3MRaw), van3I = SrdPack.Unwrap(van3IRaw);
        byte[] van4M = SrdPack.Unwrap(read(m4)), van4I = SrdPack.Unwrap(read(i4));
        byte[] mod4M = byTarget.TryGetValue(mrel.ToLowerInvariant(), out var fm) ? SrdPack.Unwrap(File.ReadAllBytes(fm.SourceFullPath)) : van4M;
        byte[] mod4I = byTarget.TryGetValue(irel.ToLowerInvariant(), out var fi) ? SrdPack.Unwrap(File.ReadAllBytes(fi.SourceFullPath)) : van4I;
        var pm = Ps3Convert.ParsePack(mod4M); var pv = Ps3Convert.ParsePack(van4M); var p3m = Ps3Convert.ParsePack(van3M);
        var pmi = Ps3Convert.ParsePack(mod4I); var pvi = Ps3Convert.ParsePack(van4I); var p3i = Ps3Convert.ParsePack(van3I);
        if (pm == null || pv == null || p3m == null || pmi == null || pvi == null || p3i == null || pm.BigEndian || !p3m.BigEndian)
        {
            say($"  {stem}_m/_i.pak: not the expected PS4 / PS3 packs, skipped");
            return;
        }

        var newM = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var newI = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        int models = 0;
        foreach (var e3 in p3m.Entries.Where(e => e.Size > 0 && e.Name.EndsWith(".srd", StringComparison.OrdinalIgnoreCase)))
        {
            string n4 = Ps3Convert.ToPs4Name(e3.Name);
            var em = pm.Find(n4); var ev = pv.Find(n4);
            if (em == null || ev == null) continue;
            var ei3 = p3i.Find(e3.Name + "i"); var emi = pmi.Find(n4 + "i"); var evi = pvi.Find(n4 + "i");
            bool srdChanged = !pm.Bytes(em).AsSpan().SequenceEqual(pv.Bytes(ev));
            bool srdiChanged = emi != null && evi != null && !pmi.Bytes(emi).AsSpan().SequenceEqual(pvi.Bytes(evi));
            if (!srdChanged && !srdiChanged) continue;
            if (e3.Name.Contains("_texture", StringComparison.OrdinalIgnoreCase)) continue;   // texture tables: read by the "_v" conversion
            if (ei3 == null || emi == null || emi.Size == 0)
            {
                say($"    {e3.Name}: changed by the mod but not a model this tool converts, kept vanilla");
                continue;
            }
            try
            {
                var r = Ps3ModelConvert.ConvertModel(pm.Bytes(em), pmi.Bytes(emi), pv.Bytes(ev), p3m.Bytes(e3));
                newM[e3.Name] = r.Ps3Srd;
                newI[ei3.Name] = r.Ps3Srdi;
                models++;
                foreach (var n in r.Notes) say($"    {n}");
                say($"    {e3.Name}: {r.Meshes} mesh(es) converted (geometry {ModFileMapping.FormatBytes(r.Ps3Srdi.Length)}, PS3 original {ModFileMapping.FormatBytes(ei3.Size)})");
            }
            catch (Exception ex)
            {
                say($"    {e3.Name}: not converted ({ex.Message})");
            }
        }
        foreach (var em in pm.Entries.Where(e => e.Size > 0 && !e.Name.EndsWith(".srd", StringComparison.OrdinalIgnoreCase)))
        {
            var ev = pv.Find(em.Name);
            if (ev == null || !pm.Bytes(em).AsSpan().SequenceEqual(pv.Bytes(ev)))
                say($"    {em.Name}: changed by the mod, not converted (kept vanilla)");
        }
        if (models == 0)
        {
            say($"  {stem}_m/_i.pak: no changed model could be converted, skipped");
            return;
        }
        outputs[m3.RelativePath] = Ps3Convert.CompressLike(Ps3ModelConvert.RebuildPs3Pack(van3M, newM), van3MRaw);
        outputs[i3.RelativePath] = Ps3Convert.CompressLike(Ps3ModelConvert.RebuildPs3Pack(van3I, newI), van3IRaw);
        say($"  {stem}_m/_i.pak: {models} model(s) converted ({ModFileMapping.FormatBytes(outputs[m3.RelativePath].Length)} + " +
            $"{ModFileMapping.FormatBytes(outputs[i3.RelativePath].Length)}; PS3 originals {ModFileMapping.FormatBytes(van3MRaw.Length)} + {ModFileMapping.FormatBytes(van3IRaw.Length)})");
    }

    /// <summary>The port's own "[mods] ..." report from its last start (PS3 target only).</summary>
    public List<string> ReadPs3ModsLog()
    {
        var info = Ps3Info ?? Ps3Port.Inspect(Config.Ps3PortFolder);
        return Ps3Port.ReadModsLog(info);
    }

    public bool HasModdedRuntimeBinary => File.Exists(ModdedRuntimeSource);

    public bool IsModdedRuntimeActive()
    {
        if (!HasModdedRuntimeBinary || string.IsNullOrWhiteSpace(Config.LauncherExe)) return false;
        string? launcherDir = Path.GetDirectoryName(Config.LauncherExe);
        if (string.IsNullOrEmpty(launcherDir)) return false;
        string targetRuntime = Path.Combine(launcherDir, "runtime", "jstars_runtime.exe");
        if (!File.Exists(targetRuntime)) return false;
        return string.Equals(GameSpec.ComputeSha256(targetRuntime), GameSpec.ComputeSha256(ModdedRuntimeSource), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The J-Project Re:+ release the bundled Mod-Enabled runtime is built from.</summary>
    public const string RuntimePortVersion = "v1.0.1re-b";

    /// <summary>True when the file is the runtime the installed port release shipped (its build-manifest.json lists the hash).</summary>
    private static bool IsOfficialRuntime(string launcherDir, string runtimePath)
    {
        try
        {
            string manifest = Path.Combine(launcherDir, "build-manifest.json");
            if (!File.Exists(manifest)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
            return doc.RootElement.TryGetProperty("files", out var files)
                && files.TryGetProperty("runtime/jstars_runtime.exe", out var sha)
                && string.Equals(sha.GetString(), GameSpec.ComputeSha256(runtimePath), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string ReadPortVersion(string releaseJsonPath)
    {
        try
        {
            if (!File.Exists(releaseJsonPath)) return "";
            using var doc = JsonDocument.Parse(File.ReadAllText(releaseJsonPath));
            return doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
        }
        catch { return ""; }
    }

    public void InstallModdedRuntime()
    {
        if (IsGameRuntimeRunning())
            throw new InvalidOperationException("Close the game before switching runtime.");
        if (!HasModdedRuntimeBinary)
            throw new FileNotFoundException("Mod-Enabled runtime binary not found.", ModdedRuntimeSource);

        string? launcherDir = Path.GetDirectoryName(Config.LauncherExe);
        if (string.IsNullOrEmpty(launcherDir))
            throw new InvalidOperationException("Launcher path is not configured.");

        string targetRuntime = Path.Combine(launcherDir, "runtime", "jstars_runtime.exe");
        string releaseJsonPath = Path.Combine(launcherDir, "release.json");
        Directory.CreateDirectory(RuntimeBackupDir);

        string bakRuntime = Path.Combine(RuntimeBackupDir, "jstars_runtime.vanilla.exe");
        string bakRelease = Path.Combine(RuntimeBackupDir, "release.vanilla.json");
        // After a port update the installed runtime is a newer original: it replaces the backup, so Restore never brings an older one back.
        bool officialInstalled = File.Exists(targetRuntime) && IsOfficialRuntime(launcherDir, targetRuntime);
        if (File.Exists(targetRuntime) && (officialInstalled || !File.Exists(bakRuntime)))
            File.Copy(targetRuntime, bakRuntime, overwrite: true);
        if (File.Exists(releaseJsonPath) && (officialInstalled || !File.Exists(bakRelease)))
            File.Copy(releaseJsonPath, bakRelease, overwrite: true);
        string portVersion = ReadPortVersion(releaseJsonPath);
        if (AppUpdater.ParseVersion(portVersion) < AppUpdater.ParseVersion(RuntimePortVersion))
            Emit($"WARNING: the Mod-Enabled runtime is made for J-Project Re:+ {RuntimePortVersion}, but {(portVersion.Length > 0 ? portVersion : "an older version")} is installed. Update the port first: https://github.com/2ndstatus/JProjectRePlus/releases");

        File.Copy(ModdedRuntimeSource, targetRuntime, overwrite: true);
        string newSha = GameSpec.ComputeSha256(targetRuntime);

        if (File.Exists(releaseJsonPath))
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(releaseJsonPath), JsonOpts) ?? new();
            dict["runtime_sha256"] = newSha;
            WriteJsonAtomic(releaseJsonPath, dict);
        }
        Emit($"Installed Mod-Enabled jstars_runtime.exe (SHA-256 {newSha[..12]}...) and updated release.json.");
    }

    public void RestoreVanillaRuntime()
    {
        if (IsGameRuntimeRunning())
            throw new InvalidOperationException("Close the game before switching runtime.");
        string? launcherDir = Path.GetDirectoryName(Config.LauncherExe);
        if (string.IsNullOrEmpty(launcherDir)) return;

        string bakRuntime = Path.Combine(RuntimeBackupDir, "jstars_runtime.vanilla.exe");
        string bakRelease = Path.Combine(RuntimeBackupDir, "release.vanilla.json");
        if (File.Exists(bakRuntime))
            File.Copy(bakRuntime, Path.Combine(launcherDir, "runtime", "jstars_runtime.exe"), overwrite: true);
        if (File.Exists(bakRelease))
            File.Copy(bakRelease, Path.Combine(launcherDir, "release.json"), overwrite: true);
        Emit("Restored original stock J-Project Re:+ runtime.");
    }

    public DeployReport RestoreVanilla()
    {
        if (IsPs3)
        {
            var info = Ps3Port.Inspect(Config.Ps3PortFolder);
            if (Ps3Port.IsGameRunning(info.PortFolder))
            {
                string err = "The PS3 port's game is running! Close the game before restoring vanilla.";
                Emit("ERROR: " + err);
                return new DeployReport(false, 0, 0, 0, 0, new List<string> { err });
            }
            var ps3Msgs = string.IsNullOrWhiteSpace(info.PortFolder) || !Directory.Exists(info.PortFolder)
                ? new List<string> { "PS3 port folder is not set; nothing to restore." }
                : Ps3Port.Restore(info, Ps3State, Emit);
            Ps3State = new Ps3DeployState();
            SavePs3DeployState();
            return new DeployReport(true, 0, 0, 0, 0, ps3Msgs);
        }

        if (IsGameRuntimeRunning())
        {
            string err = "jstars_runtime.exe is currently running! Close the game before restoring vanilla.";
            Emit("ERROR: " + err);
            return new DeployReport(false, 0, 0, 0, 0, new List<string> { err });
        }

        var msgs = RestoreVanillaInternal(quiet: false);
        return new DeployReport(true, 0, 0, 0, 0, msgs);
    }

    private List<string> RestoreVanillaInternal(bool quiet)
    {
        var msgs = new List<string>();
        string gameFolder = !string.IsNullOrWhiteSpace(State.GameFolder) && Directory.Exists(State.GameFolder)
            ? State.GameFolder
            : Config.GameFolder;

        if (string.IsNullOrWhiteSpace(gameFolder) || !Directory.Exists(gameFolder))
        {
            State = new DeployState();
            SaveDeployState();
            return msgs;
        }

        string dataPs4 = GameSpec.GetDataPs4Dir(gameFolder);

        // 1. Restore all backed-up vanilla CPK TOCs (for every CPK that has a backup!)
        int restoredCpks = 0;
        foreach (var spec in GameSpec.Cpks)
        {
            string backupPath = Path.Combine(TocBackupDir, spec.FileName + ".toc.bak");
            string metaPath = Path.Combine(TocBackupDir, spec.FileName + ".toc.json");
            string cpkPath = Path.Combine(dataPs4, spec.FileName);

            if (!File.Exists(backupPath) || !File.Exists(metaPath) || !File.Exists(cpkPath))
                continue;

            var meta = JsonSerializer.Deserialize<CpkDeployRecord>(File.ReadAllText(metaPath), JsonOpts)!;
            byte[] currentToc = CpkArchive.ReadRawTocChunk(cpkPath);
            string currentHash = GameSpec.ComputeSha256(currentToc);

            if (!string.Equals(currentHash, meta.VanillaTocSha256, StringComparison.OrdinalIgnoreCase))
            {
                byte[] vanillaToc = File.ReadAllBytes(backupPath);
                CpkArchive.WriteTocChunkInPlace(cpkPath, meta.TocOffset, vanillaToc, meta.ExpectedCpkSize);
                restoredCpks++;
                if (!quiet) Emit($"Restored vanilla TOC for {spec.FileName} (SHA-256 verified).");
            }
        }

        // 2. Remove all deployed modded loose files and clean empty directories
        int removedFiles = 0;
        var dirsToPrune = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in State.DeployedLooseFiles)
        {
            string full = Path.Combine(dataPs4, rel.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full))
            {
                File.SetAttributes(full, FileAttributes.Normal);
                File.Delete(full);
                removedFiles++;
            }
            string? dir = Path.GetDirectoryName(full);
            while (!string.IsNullOrEmpty(dir) &&
                   !string.Equals(dir, dataPs4, StringComparison.OrdinalIgnoreCase) &&
                   dir.StartsWith(dataPs4, StringComparison.OrdinalIgnoreCase))
            {
                dirsToPrune.Add(dir);
                dir = Path.GetDirectoryName(dir);
            }
        }

        // 3. Restore any backed-up vanilla loose files (movies, shareoverlayimage)
        int restoredLoose = 0;
        if (Directory.Exists(LooseBackupDir))
        {
            foreach (var bakFile in Directory.GetFiles(LooseBackupDir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(LooseBackupDir, bakFile);
                string dst = Path.Combine(dataPs4, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(bakFile, dst, overwrite: true);
                restoredLoose++;
            }
        }

        // 4. Prune empty directories created under data/PS4 and remove custom-roster.json
        string customRosterFile = Path.Combine(gameFolder, "custom-roster.json");
        if (File.Exists(customRosterFile))
        {
            try { File.Delete(customRosterFile); } catch { }
        }
        foreach (var dir in dirsToPrune.OrderByDescending(d => d.Length))
        {
            try
            {
                if (Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0)
                    Directory.Delete(dir);
            }
            catch { }
        }

        State = new DeployState();
        SaveDeployState();

        string summary = $"Restored vanilla state ({restoredCpks} CPK TOC(s) restored, {removedFiles} deployed file(s) removed, {restoredLoose} vanilla loose file(s) restored).";
        msgs.Add(summary);
        if (!quiet) Emit(summary);
        return msgs;
    }

    public void LaunchGame()
    {
        if (IsPs3)
        {
            var info = Ps3Port.Inspect(Config.Ps3PortFolder);
            Ps3Port.Launch(info);
            Emit($"Launched the PS3 port ({Ps3Port.LauncherName}).");
            return;
        }

        if (string.IsNullOrWhiteSpace(Config.LauncherExe) || !File.Exists(Config.LauncherExe))
            throw new FileNotFoundException("J-Project-REplus-Launcher.exe path is not configured or does not exist.");

        Process.Start(new ProcessStartInfo
        {
            FileName = Config.LauncherExe,
            WorkingDirectory = Path.GetDirectoryName(Config.LauncherExe)!,
            UseShellExecute = true,
        });
        Emit($"Launched {Path.GetFileName(Config.LauncherExe)}.");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    internal static void DeploySingleFile(string source, string destination, bool preferHardlink)
    {
        if (preferHardlink &&
            string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(destination), StringComparison.OrdinalIgnoreCase))
        {
            if (CreateHardLinkW(destination, source, IntPtr.Zero))
                return;
        }
        File.Copy(source, destination, overwrite: true);
    }

    private static string UnwrapSingleRootFolder(string dir)
    {
        var gameRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "data", "PS4", "battle", "character", "game", "map", "movie", "progress", "sound"
        };

        string current = dir;
        for (int depth = 0; depth < 3; depth++)
        {
            var files = Directory.GetFiles(current);
            var subdirs = Directory.GetDirectories(current);
            if (files.Length == 0 && subdirs.Length == 1)
            {
                string subName = Path.GetFileName(subdirs[0]);
                if (!gameRoots.Contains(subName))
                {
                    current = subdirs[0];
                    continue;
                }
            }
            break;
        }
        return current;
    }

    private void EnsureModManifest(string modDir, string fallbackName)
    {
        string path = Path.Combine(modDir, "mod.json");
        if (File.Exists(path)) return;

        WriteJsonAtomic(path, new ModManifest
        {
            Id = SanitizeId(Path.GetFileName(modDir)),
            Name = fallbackName,
            Version = "1.0.0",
            Author = "Unknown",
            Category = "Other",
            Description = "",
        });
    }

    private string UniqueModFolderName(string rawName)
    {
        string clean = string.Concat(rawName.Trim().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        if (string.IsNullOrWhiteSpace(clean)) clean = "NewMod";

        string candidate = clean;
        int n = 2;
        while (Directory.Exists(Path.Combine(ModsDir, candidate)))
        {
            candidate = $"{clean}_{n++}";
        }
        return candidate;
    }

    private static string SanitizeId(string name)
    {
        var chars = name.ToLowerInvariant().Select(c =>
            (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_' ? c : '-').ToArray();
        string s = new string(chars).Trim('-');
        return string.IsNullOrEmpty(s) ? "mod" : s[..Math.Min(64, s.Length)];
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectoryRecursive(dir, Path.Combine(destDir, Path.GetFileName(dir)));
        }
    }

    private static void WriteJsonAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, JsonOpts));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
        finally
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
        }
    }
}
