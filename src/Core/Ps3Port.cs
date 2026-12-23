using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace JStarsModLoader.Core;

/// <summary>Which game the Mod Loader deploys to.</summary>
public static class GameTargets
{
    public const string Ps4 = "ps4";   // PS4 CUSA01593 v01.02 + J-Project Re:+ (CPK TOC masking + loose files)
    public const string Ps3 = "ps3";   // PS3 BLUS31519 / BLES02136 + "J-Stars Victory VS-EX: Fan Revival" port (its own mods/ folder)

    public static string Normalize(string? t) =>
        string.Equals(t?.Trim(), Ps3, StringComparison.OrdinalIgnoreCase) ? Ps3 : Ps4;
}

/// <summary>What a mod file was built for, judged from its STPK pack magic (PS3 is big-endian "STPK", PS4 little-endian "KPTS").</summary>
public enum AssetPlatform { Unknown, Ps3, Ps4 }

public sealed record Ps3PortInfo(
    string PortFolder,
    string DiscFolder,
    string DataDir,
    string TitleId,
    string AppVersion,
    string LauncherExe,
    bool Portable,
    bool Built,
    bool CanGrowArchives,
    List<string> Errors,
    List<string> Warnings)
{
    public bool IsValid => Errors.Count == 0;
    /// <summary>The port's launcher sets JSP_MODS_DIR to &lt;install&gt;\mods and JSP_MODS_LIST to &lt;install&gt;\mods.txt.</summary>
    public string ModsDir => Path.Combine(PortFolder, "mods");
    public string ModsListPath => Path.Combine(PortFolder, "mods.txt");
    /// <summary>The launcher writes the game's stderr to &lt;install&gt;\game\run\play_stderr.txt (the port logs every "[mods] ..." decision to it).</summary>
    public string StderrLogPath
    {
        get
        {
            foreach (var dir in new[] { Path.Combine(PortFolder, "game", "run"), PortFolder, Ps3Port.AppDataDir })
            {
                string p = Path.Combine(dir, "play_stderr.txt");
                if (File.Exists(p)) return p;
            }
            return Path.Combine(PortFolder, "game", "run", "play_stderr.txt");
        }
    }
}

public sealed class Ps3DeployState
{
    [System.Text.Json.Serialization.JsonPropertyName("deployed")]
    public bool Deployed { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("deployed_at_utc")]
    public string DeployedAtUtc { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("port_folder")]
    public string PortFolder { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("profile_name")]
    public string ProfileName { get; set; } = "";

    /// <summary>Mod Loader folder names that were written to the port.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("deployed_mods")]
    public List<string> DeployedMods { get; set; } = new();

    /// <summary>The port mod ids (folders under &lt;port&gt;\mods) this loader created, in mods.txt load order.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("port_mod_ids")]
    public List<string> PortModIds { get; set; } = new();

    [System.Text.Json.Serialization.JsonPropertyName("deployed_file_count")]
    public int DeployedFileCount { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("skipped_mods")]
    public List<string> SkippedMods { get; set; } = new();
}

/// <summary>
/// Support for the PS3 port "J-Stars Victory VS-EX: Fan Revival" (ps3recomp). The port has its own mods framework
/// (port/jsp_mods.cpp, jsp_mods_core.h): it reads &lt;install&gt;\mods.txt (one mod id per line, later lines win) and
/// &lt;install&gt;\mods\&lt;id&gt;\mod.json (schema 1, interface "cpk-entry"), and serves each archive as a virtual file with the
/// replaced entries written in place. Nothing on the disc copy is ever modified, so "Restore Vanilla" only has to remove
/// the folders and the mods.txt lines this loader wrote.
/// Port rules mirrored here so a mod is rejected with a clear reason before the game refuses it:
///   * an override names "dir/file" whose first folder is one of the six archive folders (not "patch");
///   * the replacement must fit the entry's slot: its stored size rounded up to 2048 (the archive keeps its size);
///   * every "file" source carries its SHA-256; "id" is [a-z0-9-], 1-40 characters, equal to the folder name;
///   * "version" has no spaces or control characters.
/// </summary>
public static class Ps3Port
{
    public const string UsTitleId = "BLUS31519";
    public const string EuTitleId = "BLES02136";
    public const string LauncherName = "jsp-launcher.exe";
    public const string SettingsName = "jsp-settings.exe";
    /// <summary>The game exe the launcher starts: "EXE=" in paths.txt (jsp.exe in the v18 tree; JStarsRecomp.exe in older trees).</summary>
    public const string DefaultGameExeName = "jsp.exe";
    private static readonly string[] KnownGameProcessNames = { "jsp", "JStarsRecomp" };
    public const long Align = 2048;
    public const string MarkerFileName = ".jstars-modloader";
    /// <summary>The source file the Mod Loader's port patch adds (grown archives: replacements larger than their slot).</summary>
    public const string GrowPatchFile = "jsp_mods_cpksize.cpp";
    public const string ModsTxtMarker = "# --- J-Stars Mod Loader: the ids below are written on every Deploy (edit the list in the Mod Loader) ---";

    public static string AppDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "JSP Fan Revival");

    /// <summary>US 1.00 archive table (sizes and counts measured on BLUS31519; other discs only warn).</summary>
    public static readonly IReadOnlyList<CpkSpec> Cpks = new[]
    {
        new CpkSpec("partition_op_patch_ps3.cpk",     "patch",     "Patch",                8_320L,        1),
        new CpkSpec("partition_op_game_ps3.cpk",      "game",      "System / Logos",       11_499_960L,  25),
        new CpkSpec("partition_op_character_ps3.cpk", "character", "Characters / Moves",   705_762_768L, 4_516),
        new CpkSpec("partition_op_map_ps3.cpk",       "map",       "Stages / Maps",        701_705_192L, 241),
        new CpkSpec("partition_op_battle_ps3.cpk",    "battle",    "Battle / HUD / VFX",   89_771_504L,  276),
        new CpkSpec("partition_op_sound_ps3.cpk",     "sound",     "Audio / BGM / Voices", 399_969_288L, 246),
        new CpkSpec("partition_op_progress_ps3.cpk",  "progress",  "Menus / Portraits",    752_591_160L, 14_166),
    };

    /// <summary>The archive folders the port lets a mod override (jsp_mods_core.h archive_of).</summary>
    public static readonly HashSet<string> OverridableArchives = new(StringComparer.OrdinalIgnoreCase)
    {
        "battle", "character", "game", "map", "progress", "sound",
    };

    // ------------------------------------------------------------------------------------------------
    // Locating and checking the port install
    // ------------------------------------------------------------------------------------------------

    public static bool LooksLikePortFolder(string? dir) =>
        !string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, LauncherName)) && File.Exists(Path.Combine(dir, "firstrun.py"));

    /// <summary>Finds a port install near the Mod Loader (the folder itself, its parents, and two levels of their subfolders).</summary>
    public static string? AutoDetectPortFolder(string appBaseDir)
    {
        var dir = new DirectoryInfo(appBaseDir);
        for (int i = 0; i < 4 && dir != null; i++, dir = dir.Parent)
        {
            if (LooksLikePortFolder(dir.FullName)) return dir.FullName;
            foreach (var sub in SafeSubdirs(dir.FullName))
            {
                if (LooksLikePortFolder(sub)) return sub;
                foreach (var sub2 in SafeSubdirs(sub))
                    if (LooksLikePortFolder(sub2)) return sub2;
            }
        }
        return null;
    }

    private static IEnumerable<string> SafeSubdirs(string dir)
    {
        try { return Directory.GetDirectories(dir); }
        catch { return Array.Empty<string>(); }
    }

    public static Ps3PortInfo Inspect(string? portFolder)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        string folder = string.IsNullOrWhiteSpace(portFolder) ? "" : Path.GetFullPath(portFolder.Trim());
        string disc = "", dataDir = "", titleId = "", appVer = "";
        bool portable = false, built = false, canGrow = false;

        Ps3PortInfo Result() => new(folder, disc, dataDir, titleId, appVer, Path.Combine(folder, LauncherName),
            portable, built, canGrow, errors, warnings);

        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            errors.Add("PS3 port folder does not exist (pick the \"JSP Fan Revival\" folder that holds jsp-launcher.exe).");
            return Result();
        }
        if (!File.Exists(Path.Combine(folder, LauncherName)))
        {
            errors.Add($"{LauncherName} not found in the PS3 port folder.");
            return Result();
        }

        var ini = ReadIni(Path.Combine(folder, "jsp-install.ini"));
        portable = ini.TryGetValue("portable", out var p) && p.Trim() == "1";
        disc = UnpackPath(ini.GetValueOrDefault("disc", ""), folder);
        if (string.IsNullOrWhiteSpace(disc))
        {
            errors.Add("The port has no disc folder yet: run run.cmd in the port folder once (it asks for your disc folder and EBOOT.elf and builds the game).");
            return Result();
        }
        if (!Directory.Exists(Path.Combine(disc, "PS3_GAME")))
        {
            errors.Add($"The port's disc folder has no PS3_GAME folder: {disc}");
            return Result();
        }

        string sfo = Path.Combine(disc, "PS3_GAME", "PARAM.SFO");
        try
        {
            var f = GameSpec.ReadSfo(sfo);
            titleId = f.GetValueOrDefault("TITLE_ID", "") ?? "";
            appVer = f.GetValueOrDefault("APP_VER", "") ?? "";
        }
        catch (Exception ex)
        {
            errors.Add($"Could not read PS3_GAME/PARAM.SFO: {ex.Message}");
        }
        if (titleId.Length > 0 && titleId != UsTitleId && titleId != EuTitleId)
            errors.Add($"TITLE_ID is '{titleId}': the port supports {UsTitleId} (US) and {EuTitleId} (EU).");
        else if (titleId == EuTitleId)
            warnings.Add("EU disc (BLES02136): the port verifies its mod features on the US disc (BLUS31519) first; replacement mods should still load.");

        dataDir = Path.Combine(disc, "PS3_GAME", "USRDIR", "data", "PS3");
        if (!Directory.Exists(dataDir))
        {
            errors.Add("PS3_GAME/USRDIR/data/PS3 is missing in the disc folder.");
        }
        else
        {
            foreach (var spec in Cpks)
            {
                string cpk = Path.Combine(dataDir, spec.FileName);
                if (!File.Exists(cpk)) { errors.Add($"Missing archive: {spec.FileName}"); continue; }
                long len = new FileInfo(cpk).Length;
                if (titleId == UsTitleId && len != spec.ExpectedSize)
                    warnings.Add($"{spec.FileName} is {len:N0} bytes (the US 1.00 disc has {spec.ExpectedSize:N0}).");
            }
        }

        string exe = ReadGameExeName(folder);
        built = File.Exists(Path.Combine(folder, "paths.txt")) && File.Exists(Path.Combine(folder, "game", exe));
        if (!built)
            warnings.Add($"The port has not been built yet (no paths.txt / game\\{exe}): run run.cmd in the port folder. Mods can be deployed, but the game cannot start until the build is done.");

        // The Mod Loader's port patch (port\jsp_mods_cpksize.cpp and the grown-archive changes in jsp_mods_core.h / jsp_mods.cpp) lets a
        // replacement be larger than its slot. It only counts once the game exe was built after the patch, on the US disc (its table address).
        string growSrc = Path.Combine(folder, "port", GrowPatchFile);
        canGrow = built && titleId == UsTitleId && File.Exists(growSrc) &&
                  File.GetLastWriteTimeUtc(Path.Combine(folder, "game", exe)) >= File.GetLastWriteTimeUtc(growSrc);

        return Result();
    }

    /// <summary>jsp-install.ini, [install] section, as key -> value (the port writes it with configparser).</summary>
    private static Dictionary<string, string> ReadIni(string path)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return d;
        string section = "";
        foreach (var raw in File.ReadAllLines(path))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
            if (line.StartsWith('[') && line.EndsWith(']')) { section = line[1..^1].Trim(); continue; }
            if (!section.Equals("install", StringComparison.OrdinalIgnoreCase)) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            d[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return d;
    }

    /// <summary>firstrun.py stores paths inside the install folder as "@APP@/rel".</summary>
    private static string UnpackPath(string s, string root)
    {
        s = (s ?? "").Trim();
        if (s.StartsWith("@APP@", StringComparison.Ordinal))
        {
            string rest = s[5..].TrimStart('/', '\\');
            return rest.Length == 0 ? root : Path.GetFullPath(Path.Combine(root, rest.Replace('/', Path.DirectorySeparatorChar)));
        }
        return s;
    }

    /// <summary>EXE= from the launcher's paths.txt.</summary>
    public static string ReadGameExeName(string portFolder)
    {
        try
        {
            string paths = Path.Combine(portFolder, "paths.txt");
            if (File.Exists(paths))
                foreach (var line in File.ReadAllLines(paths))
                    if (line.StartsWith("EXE=", StringComparison.Ordinal) && line.Length > 4)
                        return Path.GetFileName(line[4..].Trim());
        }
        catch { }
        return DefaultGameExeName;
    }

    /// <summary>True when the port's game exe runs from this port folder (by path when Windows lets us read it, else by name).</summary>
    public static bool IsGameRunning(string? portFolder = null)
    {
        var names = new HashSet<string>(KnownGameProcessNames, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(portFolder)) names.Add(Path.GetFileNameWithoutExtension(ReadGameExeName(portFolder)));
        string? gameDir = string.IsNullOrWhiteSpace(portFolder) ? null : Path.GetFullPath(Path.Combine(portFolder, "game"));
        foreach (var name in names)
        {
            foreach (var proc in Process.GetProcessesByName(name))
            {
                using (proc)
                {
                    if (gameDir == null) return true;
                    try
                    {
                        string? exePath = proc.MainModule?.FileName;
                        if (exePath == null || exePath.StartsWith(gameDir, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    catch { return true; }   // no access to its path: assume it is the port
                }
            }
        }
        return false;
    }

    public static void Launch(Ps3PortInfo info)
    {
        if (!info.Built)
            throw new InvalidOperationException("The PS3 port has not been built yet. Run run.cmd in the port folder first.");
        Process.Start(new ProcessStartInfo
        {
            FileName = info.LauncherExe,
            WorkingDirectory = info.PortFolder,
            UseShellExecute = true,
        });
    }

    /// <summary>The "[mods] ..." lines of the last game session (the port's own report of what it applied or refused).</summary>
    public static List<string> ReadModsLog(Ps3PortInfo info)
    {
        var lines = new List<string>();
        string path = info.StderrLogPath;
        if (!File.Exists(path)) return lines;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? l;
            while ((l = sr.ReadLine()) != null)
                if (l.StartsWith("[mods]", StringComparison.Ordinal)) lines.Add(l);
        }
        catch { /* the game may hold it; best effort */ }
        return lines;
    }

    // ------------------------------------------------------------------------------------------------
    // Asset checks
    // ------------------------------------------------------------------------------------------------

    /// <summary>The entry's slot as the port computes it: its stored size (or extract size) rounded up to 2048.</summary>
    public static long SlotOf(CpkFileEntry e)
    {
        long size = e.FileSize != 0 ? e.FileSize : e.ExtractSize;
        return (size + Align - 1) / Align * Align;
    }

    /// <summary>Entries whose slot overlaps another row's (rows that share data): the port cannot write over those.</summary>
    public static HashSet<string> SharedSlotEntries(GameAssetIndex index)
    {
        var shared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var byCpk in index.AllEntries.GroupBy(e => e.CpkFileName))
        {
            var rows = byCpk.Where(e => SlotOf(e) > 0).OrderBy(e => e.AbsoluteOffset).ToList();
            for (int i = 0; i + 1 < rows.Count; i++)
            {
                if (rows[i].AbsoluteOffset + SlotOf(rows[i]) > rows[i + 1].AbsoluteOffset)
                {
                    shared.Add(rows[i].NormalizedKey);
                    shared.Add(rows[i + 1].NormalizedKey);
                }
            }
        }
        return shared;
    }

    /// <summary>Reads the start of an STPK-based pack (decoding the first $CMP block when compressed) and tells PS3 from PS4 data.</summary>
    public static AssetPlatform SniffPlatform(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var head = new byte[Math.Min(fs.Length, 0x30)];
            fs.ReadExactly(head, 0, head.Length);
            if (head.Length < 4) return AssetPlatform.Unknown;
            var plat = MagicPlatform(head);
            if (plat != AssetPlatform.Unknown) return plat;
            if (!SrdPack.IsCmp(head) || head.Length < 0x30) return AssetPlatform.Unknown;

            // $CMP: 0x20-byte header, then blocks "$C??" with a big-endian block length at +8 (header included).
            uint blockLen = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(0x28, 4));
            if (blockLen < 16 || blockLen > 64 * 1024 * 1024 || 0x20 + (long)blockLen > fs.Length) return AssetPlatform.Unknown;
            var buf = new byte[0x20 + blockLen];
            fs.Seek(0, SeekOrigin.Begin);
            fs.ReadExactly(buf, 0, buf.Length);
            byte[] first = SrdPack.DecompressFirstBlock(buf);
            return MagicPlatform(first);
        }
        catch
        {
            return AssetPlatform.Unknown;
        }
    }

    private static AssetPlatform MagicPlatform(byte[] b)
    {
        if (b.Length < 4) return AssetPlatform.Unknown;
        if (b[0] == 'S' && b[1] == 'T' && b[2] == 'P' && b[3] == 'K') return AssetPlatform.Ps3;
        if (b[0] == 'K' && b[1] == 'P' && b[2] == 'T' && b[3] == 'S') return AssetPlatform.Ps4;
        return AssetPlatform.Unknown;
    }

    // ------------------------------------------------------------------------------------------------
    // Deploy / restore
    // ------------------------------------------------------------------------------------------------

    public sealed record DeployResult(bool Success, Ps3DeployState State, int DeployedFileCount, List<string> Messages);

    /// <summary>
    /// Writes every enabled replacement mod that the port can load to &lt;port&gt;\mods\&lt;id&gt;\ (files\ + mod.json) and lists them
    /// in &lt;port&gt;\mods.txt. Mods are listed lowest priority first, because the port lets a later line win a conflict
    /// (the Mod Loader's Priority #1 wins). A mod with any file the port would refuse is skipped whole, with the reason.
    /// </summary>
    public static DeployResult Deploy(Ps3PortInfo info, GameAssetIndex index, IReadOnlyList<ModEntry> modsInPriorityOrder,
        bool useHardlinks, Ps3DeployState previous, string profileName, Action<string> emit)
    {
        var messages = new List<string>();
        void Say(string m) { messages.Add(m); emit(m); }

        if (IsGameRunning(info.PortFolder))
        {
            Say("ERROR: The PS3 port's game is running. Close the game before deploying mods (the port reads mods only when it starts).");
            return new DeployResult(false, previous, 0, messages);
        }
        if (!info.IsValid)
        {
            foreach (var e in info.Errors) Say("ERROR: " + e);
            return new DeployResult(false, previous, 0, messages);
        }
        if (index.TotalCount == 0)
        {
            Say("ERROR: The PS3 disc archives could not be indexed, so mod files cannot be checked.");
            return new DeployResult(false, previous, 0, messages);
        }

        Directory.CreateDirectory(info.ModsDir);

        // 1. Remove what an earlier deploy wrote (every folder that carries a Mod Loader marker, also one another Mod Loader copy wrote);
        //    their ids leave mods.txt below, so the list never names a folder that is gone.
        var removedIds = RemoveManagedFolders(info, quiet: true, emit);

        var shared = SharedSlotEntries(index);
        var state = new Ps3DeployState
        {
            Deployed = true,
            DeployedAtUtc = DateTime.UtcNow.ToString("O"),
            PortFolder = info.PortFolder,
            ProfileName = profileName,
        };

        var enabled = modsInPriorityOrder.Where(m => m.IsEnabled).SelectMany(m => m.Stages()).ToList();
        var takenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in SafeSubdirs(info.ModsDir))
            if (!File.Exists(Path.Combine(d, MarkerFileName))) takenIds.Add(Path.GetFileName(d));   // the player's own port mods

        int files = 0;
        var deployedInPriorityOrder = new List<(ModEntry? Mod, string PortId)>();
        var addonPlans = new List<Ps3Addon.Plan>();
        var mapPlans = new List<Ps3Addon.MapPlan>();
        var mapIds = new List<string>();
        foreach (var mod in enabled)
        {
            if (mod.IsAddonMap)
            {
                var mp = Ps3Addon.CheckMap(mod, index);
                if (!info.CanGrowArchives) mp.Add("add-on stages need a PS3 port built with the Mod Loader's patch (runtime-patches/ps3-port).");
                if (mp.Count > 0)
                {
                    Say($"SKIPPED '{mod.Name}' (add-on stage):");
                    foreach (var pr in mp.Take(8)) Say("    - " + pr);
                    state.SkippedMods.Add(mod.FolderName);
                    continue;
                }
                int prevSlot = mapPlans.Count(m => m.Preview >= 0);
                if (prevSlot >= Ps3Addon.PreviewSlotNames.Length || Ps3Addon.PreviewImageOf(mod, mod.Manifest.BaseMapId, index) == null) prevSlot = -1;
                var plan = new Ps3Addon.MapPlan(mod, mod.Manifest.BaseMapId, Ps3Addon.FirstStageNameRow + mapPlans.Count, Ps3Addon.DisplayNameOf(mod), prevSlot);
                string mid = UniquePortId(mod, takenIds);
                takenIds.Add(mid);
                mapPlans.Add(plan);
                mapIds.Add(mid);
                deployedInPriorityOrder.Add((mod, mid));   // written after the loop, once every add-on stage's file sizes are known
                continue;
            }
            if (mod.IsAddonCharacter)
            {
                var ap = Ps3Addon.Check(mod, index);
                if (ap.Count == 0 && addonPlans.Count >= Ps3Addon.Slots.Length)
                    ap.Add($"the PS3 port has {Ps3Addon.Slots.Length} add-on fighter slots ({string.Join(", ", Ps3Addon.Slots)}), all taken by higher-priority add-ons.");
                if (ap.Count > 0)
                {
                    Say($"SKIPPED '{mod.Name}' (add-on fighter):");
                    foreach (var pr in ap.Take(8)) Say("    - " + pr);
                    state.SkippedMods.Add(mod.FolderName);
                    continue;
                }
                var plan = new Ps3Addon.Plan(mod, Ps3Addon.Slots[addonPlans.Count], mod.Manifest.BaseCharacterId, Ps3Addon.DisplayNameOf(mod));
                string aid = UniquePortId(mod, takenIds);
                takenIds.Add(aid);
                string adir = Path.Combine(info.ModsDir, aid);
                try
                {
                    Say($"Preparing add-on '{mod.Name}' as fighter {plan.Slot} (\"{plan.DisplayName}\", after {GameSpec.GetFighterName(plan.Base)}):");
                    int n = Ps3Addon.WritePortMod(plan, aid, adir, info.TitleId, index, useHardlinks, Say);
                    files += n;
                    addonPlans.Add(plan);
                    deployedInPriorityOrder.Add((mod, aid));
                    state.DeployedMods.Add(mod.FolderName);
                    Say($"Prepared '{mod.Name}' for the PS3 port as mods\\{aid} ({n} file(s)).");
                }
                catch (Exception ex)
                {
                    try { if (Directory.Exists(adir)) Directory.Delete(adir, recursive: true); } catch { }
                    Say($"SKIPPED '{mod.Name}': could not write it to the port ({ex.Message}).");
                    state.SkippedMods.Add(mod.FolderName);
                }
                continue;
            }
            var problems = CheckMod(mod, index, shared, info.CanGrowArchives);
            if (problems.Count > 0)
            {
                Say($"SKIPPED '{mod.Name}' (not loadable by the PS3 port):");
                foreach (var pr in problems.Take(8)) Say("    - " + pr);
                if (problems.Count > 8) Say($"    - ... and {problems.Count - 8} more");
                state.SkippedMods.Add(mod.FolderName);
                continue;
            }

            string id = UniquePortId(mod, takenIds);
            takenIds.Add(id);
            string modDir = Path.Combine(info.ModsDir, id);
            try
            {
                int n = WritePortMod(mod, id, modDir, info.TitleId, index, useHardlinks);
                files += n;
                deployedInPriorityOrder.Add((mod, id));
                state.DeployedMods.Add(mod.FolderName);
                Say($"Prepared '{mod.Name}' for the PS3 port as mods\\{id} ({n} file(s)).");
            }
            catch (Exception ex)
            {
                try { if (Directory.Exists(modDir)) Directory.Delete(modDir, recursive: true); } catch { }
                Say($"SKIPPED '{mod.Name}': could not write it to the port ({ex.Message}).");
                state.SkippedMods.Add(mod.FolderName);
            }
        }

        // Add-on stages: every version of a switched entry at one size (the largest), then each add-on stage's port mod.
        var switchSizes = Ps3Addon.SwitchSizes(mapPlans, index);
        var paddedDisc = Ps3Addon.PaddedDiscFiles(switchSizes, index, Say);
        for (int k = 0; k < mapPlans.Count; k++)
        {
            var plan = mapPlans[k];
            string mdir = Path.Combine(info.ModsDir, mapIds[k]);
            try
            {
                Say($"Preparing add-on stage '{plan.Mod.Name}' (\"{plan.DisplayName}\", on {GameSpec.GetStageName(plan.Base)}):");
                int n = Ps3Addon.WriteMapPortMod(plan, mapIds[k], mdir, info.TitleId, index, useHardlinks, Say, switchSizes);
                files += n;
                state.DeployedMods.Add(plan.Mod.FolderName);
                Say($"Prepared '{plan.Mod.Name}' for the PS3 port as mods\\{mapIds[k]} ({n} file(s)); pick it in Stage Select after the stock stages.");
            }
            catch (Exception ex)
            {
                try { if (Directory.Exists(mdir)) Directory.Delete(mdir, recursive: true); } catch { }
                Say($"SKIPPED '{plan.Mod.Name}': could not write it to the port ({ex.Message}).");
                state.SkippedMods.Add(plan.Mod.FolderName);
                deployedInPriorityOrder.RemoveAll(x => x.PortId == mapIds[k]);
                mapPlans.RemoveAt(k); mapIds.RemoveAt(k); k--;
            }
        }

        // Add-on names: one shared mod, highest priority, built on top of whatever a deployed mod made of the resident packs.
        if (addonPlans.Count > 0 || mapPlans.Count > 0)
        {
            string nid = Ps3Addon.NamesModId;
            for (int k = 2; takenIds.Contains(nid); k++) nid = Ps3Addon.NamesModId + "-" + k;
            string ndir = Path.Combine(info.ModsDir, nid);
            try
            {
                string? SourceOf(string rel)
                {
                    foreach (var (m, _) in deployedInPriorityOrder)
                    {
                        if (m == null || m.IsAddon) continue;
                        var f = m.Files.FirstOrDefault(x => index.TryResolveRelativePath(x.TargetRelativePath, out var e) && e != null &&
                                                            string.Equals(e.RelativePath.Replace('\\', '/'), rel, StringComparison.OrdinalIgnoreCase));
                        if (f != null) return f.SourceFullPath;
                    }
                    return null;
                }
                int n = Ps3Addon.WriteNamesMod(addonPlans, mapPlans, ndir, info.TitleId, index, SourceOf, Say, paddedDisc);
                if (n > 0)
                {
                    takenIds.Add(nid);
                    files += n;
                    deployedInPriorityOrder.Insert(0, (null, nid));
                }
            }
            catch (Exception ex)
            {
                try { if (Directory.Exists(ndir)) Directory.Delete(ndir, recursive: true); } catch { }
                Say($"WARNING: the add-on fighters' names could not be written ({ex.Message}); their name rows stay empty.");
            }
        }

        // 2. mods.txt: the player's own lines stay; this loader's block lists its mods lowest priority first (the last line wins).
        state.PortModIds = deployedInPriorityOrder.Select(x => x.PortId).Reverse().ToList();
        WriteModsTxt(info, previous.PortModIds.Concat(removedIds), state.PortModIds);
        state.DeployedFileCount = files;
        if (state.PortModIds.Count == 0) state.Deployed = false;

        Say(state.PortModIds.Count == 0
            ? (enabled.Count == 0 ? "No mods enabled — the PS3 port runs the stock game." : "No enabled mod can be loaded by the PS3 port — the port runs the stock game.")
            : $"Deployed {state.PortModIds.Count} mod(s) ({files} file(s)) to the PS3 port; {state.SkippedMods.Count} skipped. The port applies them at the next start (see play_stderr.txt, \"[mods]\" lines).");
        return new DeployResult(true, state, files, messages);
    }

    public static List<string> Restore(Ps3PortInfo info, Ps3DeployState previous, Action<string> emit)
    {
        var msgs = new List<string>();
        if (IsGameRunning(info.PortFolder))
        {
            msgs.Add("ERROR: The PS3 port's game is running. Close the game first.");
            emit(msgs[0]);
            return msgs;
        }
        var removed = RemoveManagedFolders(info, quiet: false, emit);
        WriteModsTxt(info, previous.PortModIds.Concat(removed), new List<string>());
        string s = $"Restored the PS3 port to the stock game ({removed.Count} Mod Loader mod folder(s) removed; your disc files were never changed).";
        msgs.Add(s);
        emit(s);
        return msgs;
    }

    /// <summary>Why the port would refuse this mod (empty = loadable).</summary>
    public static List<string> CheckMod(ModEntry mod, GameAssetIndex index, ISet<string> sharedSlots, bool canGrowArchives = false)
    {
        var problems = new List<string>();
        if (mod.IsAddonCharacter) return Ps3Addon.Check(mod, index);
        if (mod.IsAddonMap) return Ps3Addon.CheckMap(mod, index);
        if (mod.Files.Count == 0)
        {
            problems.Add("the mod has no game files.");
            return problems;
        }

        foreach (var f in mod.Files)
        {
            string rel = f.TargetRelativePath.Replace('\\', '/');
            if (f.TargetKind != AssetTargetKind.CpkRedirect || !index.TryResolveRelativePath(rel, out var entry) || entry == null)
            {
                problems.Add(f.TargetKind == AssetTargetKind.VanillaLooseFile
                    ? $"{rel}: loose PS4 files (movies, overlays) are not part of the PS3 disc archives."
                    : $"{rel}: no file with this path in the PS3 disc archives.");
                continue;
            }
            string top = rel.Split('/')[0];
            if (!OverridableArchives.Contains(top))
            {
                problems.Add($"{rel}: the port does not let mods change the \"{top}\" archive.");
                continue;
            }
            long slot = SlotOf(entry);
            long len = new FileInfo(f.SourceFullPath).Length;
            if (canGrowArchives)
            {
                // The patched port appends a replacement that does not fit its slot after the archive's end, so no size limit applies here.
            }
            else if (slot == 0)
                problems.Add($"{rel}: this entry is empty in the PS3 archive, so it has no space to replace.");
            else if (sharedSlots.Contains(entry.NormalizedKey))
                problems.Add($"{rel}: this entry shares its data with another entry in the PS3 archive, so the port cannot replace it.");
            else if (len > slot)
                problems.Add($"{rel}: {ModFileMapping.FormatBytes(len)} is larger than the PS3 slot of {ModFileMapping.FormatBytes(slot)} ({len:N0} > {slot:N0} B). The port writes replacements in place, so a file may be at most its original size rounded up to 2 KB (a port rebuilt with the Mod Loader's grown-archives patch lifts this).");
            if (SniffPlatform(f.SourceFullPath) == AssetPlatform.Ps4)
                problems.Add($"{rel}: this is a PS4-format file (little-endian \"KPTS\" pack). The PS3 port needs PS3-format files (big-endian \"STPK\"), e.g. made from the PS3 disc's own assets.");
        }
        return problems;
    }

    private static int WritePortMod(ModEntry mod, string id, string modDir, string titleId, GameAssetIndex index, bool useHardlinks)
    {
        if (Directory.Exists(modDir)) Directory.Delete(modDir, recursive: true);
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, MarkerFileName), mod.FolderName + Environment.NewLine);

        var overrides = new JsonArray();
        var entries = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in mod.Files)
        {
            index.TryResolveRelativePath(f.TargetRelativePath, out var entry);
            string rel = entry!.RelativePath.Replace('\\', '/');   // the archive's own spelling of the path
            if (!seen.Add(rel)) continue;                           // two files of the mod name one entry: the first one is used
            string fileRel = "files/" + rel;
            string dest = Path.Combine(modDir, "files", rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            ModManager.DeploySingleFile(f.SourceFullPath, dest, useHardlinks);
            overrides.Add(new JsonObject
            {
                ["entry"] = rel,
                ["file"] = fileRel,
                ["sha256"] = GameSpec.ComputeSha256(dest),
            });
            entries.Add(rel);
        }

        // A model's _m/_i/_v packs (and any other files that share a stem) load together: if a higher-priority mod takes one,
        // the port drops the whole group instead of mixing two mods into one model.
        var groups = new JsonArray();
        foreach (var g in entries.GroupBy(StemOf).Where(g => g.Count() > 1))
            groups.Add(new JsonArray(g.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()));

        var manifest = new JsonObject
        {
            ["schema"] = 1,
            ["id"] = id,
            ["version"] = PortVersion(mod.Version),
            ["title"] = mod.Name,
            ["game"] = new JsonObject { ["title_ids"] = new JsonArray(titleId) },
            ["interfaces"] = new JsonObject { ["cpk-entry"] = 1 },
            ["overrides"] = overrides,
        };
        if (groups.Count > 0) manifest["groups"] = groups;

        var opts = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        File.WriteAllText(Path.Combine(modDir, "mod.json"), manifest.ToJsonString(opts), new UTF8Encoding(false));
        return entries.Count;
    }

    private static string StemOf(string rel)
    {
        string lower = rel.ToLowerInvariant();
        foreach (var suffix in new[] { "_m.pak", "_i.pak", "_v.pak" })
            if (lower.EndsWith(suffix, StringComparison.Ordinal)) return lower[..^suffix.Length];
        return lower;
    }

    /// <summary>A port mod id: [a-z0-9-], 1-40 characters, not used by another folder in the port's mods folder.</summary>
    private static string UniquePortId(ModEntry mod, ISet<string> taken)
    {
        string baseId = SanitizePortId(string.IsNullOrWhiteSpace(mod.Manifest.Id) ? mod.FolderName : mod.Manifest.Id);
        string id = baseId;
        for (int n = 2; taken.Contains(id); n++)
        {
            string suffix = "-" + n;
            id = baseId[..Math.Min(baseId.Length, 40 - suffix.Length)].TrimEnd('-') + suffix;
        }
        return id;
    }

    public static string SanitizePortId(string raw)
    {
        var sb = new StringBuilder();
        foreach (char c0 in raw.ToLowerInvariant())
        {
            char c = (c0 >= 'a' && c0 <= 'z') || (c0 >= '0' && c0 <= '9') ? c0 : '-';
            if (c == '-' && (sb.Length == 0 || sb[^1] == '-')) continue;
            sb.Append(c);
        }
        string s = sb.ToString().Trim('-');
        if (s.Length > 40) s = s[..40].TrimEnd('-');
        return s.Length == 0 ? "mod" : s;
    }

    private static string PortVersion(string v)
    {
        var sb = new StringBuilder();
        foreach (char c in v ?? "")
            if (c > 0x20 && c != 0x7F) sb.Append(c);
        string s = sb.ToString();
        if (s.Length == 0) s = "1.0.0";
        return s.Length > 40 ? s[..40] : s;
    }

    /// <summary>Deletes every port mod folder that carries the Mod Loader's marker; returns their ids.</summary>
    private static List<string> RemoveManagedFolders(Ps3PortInfo info, bool quiet, Action<string> emit)
    {
        var removed = new List<string>();
        if (!Directory.Exists(info.ModsDir)) return removed;
        foreach (var dir in SafeSubdirs(info.ModsDir))
        {
            if (!File.Exists(Path.Combine(dir, MarkerFileName))) continue;   // never touch a port mod this loader did not write
            try
            {
                Directory.Delete(dir, recursive: true);
                removed.Add(Path.GetFileName(dir));
                if (!quiet) emit($"Removed PS3 port mod folder mods\\{Path.GetFileName(dir)}.");
            }
            catch (Exception ex)
            {
                emit($"WARNING: could not remove mods\\{Path.GetFileName(dir)} ({ex.Message}).");
            }
        }
        return removed;
    }

    /// <summary>Keeps the player's own mods.txt lines, replaces this loader's block. Deletes mods.txt when nothing is left in it.</summary>
    private static void WriteModsTxt(Ps3PortInfo info, IEnumerable<string> previousIds, IReadOnlyList<string> newIdsInLoadOrder)
    {
        string path = info.ModsListPath;
        var ours = new HashSet<string>(previousIds.Concat(newIdsInLoadOrder), StringComparer.Ordinal);
        var kept = new List<string>();
        if (File.Exists(path))
        {
            foreach (var raw in File.ReadAllLines(path))
            {
                string t = raw.Trim();
                if (t == ModsTxtMarker) continue;
                string idPart = t.Split('#')[0].Trim();
                if (idPart.Length > 0 && ours.Contains(idPart)) continue;
                // A line whose folder is gone makes the port refuse the whole set (and turns online off): it is dropped.
                if (idPart.Length > 0 && !File.Exists(Path.Combine(info.ModsDir, idPart, "mod.json"))) continue;
                kept.Add(raw);
            }
            while (kept.Count > 0 && kept[^1].Trim().Length == 0) kept.RemoveAt(kept.Count - 1);
        }

        bool keptHasIds = kept.Any(l => l.Split('#')[0].Trim().Length > 0);
        if (newIdsInLoadOrder.Count == 0 && !keptHasIds)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        var lines = new List<string>(kept);
        if (newIdsInLoadOrder.Count > 0)
        {
            if (lines.Count > 0) lines.Add("");
            lines.Add(ModsTxtMarker);
            lines.AddRange(newIdsInLoadOrder);
        }
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, string.Join("\r\n", lines) + "\r\n", new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}
