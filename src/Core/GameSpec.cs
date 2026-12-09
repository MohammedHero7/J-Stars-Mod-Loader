using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace JStarsModLoader.Core;

public sealed record CpkSpec(
    string FileName,
    string ShortName,
    string Category,
    long ExpectedSize,
    int ExpectedFileCount);

public sealed record GameValidationResult(
    bool IsValid,
    string TitleId,
    string AppVersion,
    bool EbootSha256Matches,
    string ActualEbootSha256,
    List<string> Errors,
    List<string> Warnings);

public static class GameSpec
{
    public const string TitleId = "CUSA01593";
    public const string AppVersion = "01.02";
    public const string ExpectedEbootSha256 = "d43b7b5db10b5808c06691b27ef0ce1b5d27da6b1e07d811db5bea125ceaed54";

    /// <summary>
    /// Exact CPK table embedded in eboot.bin at virtual address 0x7cb7a0.
    /// eboot.bin validates both byte size and file count at 0x3729f5..0x372a1f.
    /// </summary>
    public static readonly IReadOnlyList<CpkSpec> Cpks = new[]
    {
        new CpkSpec("partition_op_patch_ps4.cpk",     "patch",     "Patch / Localization", 98_366_824L,  3_087),
        new CpkSpec("partition_op_game_ps4.cpk",      "game",      "System / Logos",       27_841_000L,     28),
        new CpkSpec("partition_op_character_ps4.cpk", "character", "Characters / Moves",   754_857_424L, 4_516),
        new CpkSpec("partition_op_map_ps4.cpk",       "map",       "Stages / Maps",        457_227_240L,   241),
        new CpkSpec("partition_op_battle_ps4.cpk",    "battle",    "Battle / HUD / VFX",   91_639_280L,    276),
        new CpkSpec("partition_op_sound_ps4.cpk",     "sound",     "Audio / BGM / Voices", 399_969_288L,   246),
        new CpkSpec("partition_op_progress_ps4.cpk",  "progress",  "Menus / Portraits",    745_544_008L, 14_170),
    };

    public static readonly IReadOnlyList<(int Id, string Name)> PlayableFighters = new[]
    {
        (0, "Luffy"), (1, "Ace"), (2, "Hancock"), (3, "Akainu"),
        (4, "Naruto"), (5, "Sasuke"), (6, "Madara"), (7, "Goku"),
        (8, "Frieza"), (9, "Vegeta"), (10, "Yusuke"), (11, "Toguro"),
        (12, "Hiei"), (13, "Toriko"), (14, "Zebra"), (15, "Ichigo"),
        (16, "Aizen"), (17, "Gon"), (18, "Killua"), (22, "Kenshin"),
        (23, "Shishio"), (24, "Seiya"), (25, "Kenshiro"), (26, "Raoh"),
        (27, "Oga & Baby Beel"), (28, "Gintoki"), (29, "Medaka"),
        (30, "Ryotsu"), (31, "Arale & Gatchan"), (32, "Koro-sensei"),
        (33, "Saiki"), (34, "Momotaro"), (35, "Bo-Bobo"), (36, "Tsuna & Reborn"),
        (37, "Luckyman"), (38, "Taro"), (39, "Jonathan"), (40, "Joseph"), (41, "Nube"),
    };

    public static readonly IReadOnlyList<(int Id, string Name)> Stages = new[]
    {
        (0, "Planet Namek"), (1, "Hidden Leaf Village"), (2, "Alabasta"),
        (3, "Vegetable Sky"), (4, "Penguin Village"), (5, "Katsushika"),
        (6, "Sanctuary"), (7, "Soul Society"), (8, "Juppongatana HQ"),
        (9, "Dark Tournament Arena"), (10, "Otokojuku"), (11, "Yoshiwara"),
    };

    public static string GetFighterName(int id)
    {
        foreach (var f in PlayableFighters)
            if (f.Id == id) return f.Name;
        return $"Fighter #{id:D3}";
    }

    public static string GetStageName(int id)
    {
        foreach (var s in Stages)
            if (s.Id == id) return s.Name;
        return $"Map #{id:D2}";
    }

    public static readonly HashSet<string> KnownVanillaLooseFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "game/content/shareoverlayimage_US.png",
        "movie/mainmode.mp4",
        "movie/US/opening_movie_US.mp4",
        "movie/US/staffroll_US.mp4",
    };

    public static string GetDataPs4Dir(string gameFolder) =>
        Path.Combine(gameFolder, "data", "PS4");

    public static GameValidationResult ValidateGameFolder(string gameFolder)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        string titleId = "";
        string appVer = "";
        string ebootHash = "";
        bool hashMatches = false;

        if (string.IsNullOrWhiteSpace(gameFolder) || !Directory.Exists(gameFolder))
        {
            errors.Add("Game folder does not exist.");
            return new GameValidationResult(false, titleId, appVer, false, ebootHash, errors, warnings);
        }

        string ebootPath = Path.Combine(gameFolder, "eboot.bin");
        if (!File.Exists(ebootPath))
        {
            errors.Add("eboot.bin not found in selected folder.");
        }
        else
        {
            ebootHash = ComputeSha256(ebootPath);
            hashMatches = string.Equals(ebootHash, ExpectedEbootSha256, StringComparison.OrdinalIgnoreCase);
            if (!hashMatches)
            {
                errors.Add($"eboot.bin SHA-256 mismatch (expected CUSA01593 v01.02).");
            }
        }

        string sfoPath = Path.Combine(gameFolder, "sce_sys", "param.sfo");
        if (!File.Exists(sfoPath))
        {
            errors.Add("sce_sys/param.sfo is missing.");
        }
        else
        {
            try
            {
                var fields = ReadSfo(sfoPath);
                fields.TryGetValue("TITLE_ID", out titleId!);
                fields.TryGetValue("APP_VER", out appVer!);
                titleId ??= "";
                appVer ??= "";
                if (titleId != TitleId)
                    errors.Add($"TITLE_ID is '{titleId}', expected '{TitleId}'.");
                if (appVer != AppVersion)
                    errors.Add($"APP_VER is '{appVer}', expected '{AppVersion}'.");
            }
            catch (Exception ex)
            {
                errors.Add($"Failed to parse param.sfo: {ex.Message}");
            }
        }

        string dataPs4 = GetDataPs4Dir(gameFolder);
        if (!Directory.Exists(dataPs4))
        {
            errors.Add("data/PS4 directory is missing.");
        }
        else
        {
            foreach (var cpk in Cpks)
            {
                string cpkPath = Path.Combine(dataPs4, cpk.FileName);
                if (!File.Exists(cpkPath))
                {
                    errors.Add($"Missing archive: {cpk.FileName}");
                }
                else
                {
                    long len = new FileInfo(cpkPath).Length;
                    if (len != cpk.ExpectedSize)
                    {
                        warnings.Add($"{cpk.FileName} size is {len:N0} bytes (eboot.bin expects {cpk.ExpectedSize:N0}).");
                    }
                }
            }
        }

        return new GameValidationResult(errors.Count == 0, titleId, appVer, hashMatches, ebootHash, errors, warnings);
    }

    public static string? AutoDetectGameFolder(string appBaseDir)
    {
        // 1. Check J-Project RE+ launcher-settings.json in LocalAppData
        try
        {
            string settingsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "J-Project-REplus", "GlobalSigninPreview", "launcher-settings.json");
            if (File.Exists(settingsPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
                if (doc.RootElement.TryGetProperty("game_folder", out var gf))
                {
                    string? path = gf.GetString();
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(Path.Combine(path, "eboot.bin")))
                        return path;
                }
            }
        }
        catch { /* best effort */ }

        // 2. Check sibling folders around appBaseDir and parent directories
        var roots = new List<string>();
        var dir = new DirectoryInfo(appBaseDir);
        for (int i = 0; i < 4 && dir != null; i++)
        {
            roots.Add(dir.FullName);
            dir = dir.Parent;
        }

        foreach (var root in roots)
        {
            string direct = Path.Combine(root, "CUSA01593-patch");
            if (File.Exists(Path.Combine(direct, "eboot.bin"))) return direct;

            try
            {
                foreach (var sub in Directory.GetDirectories(root, "*REplus*"))
                {
                    string candidate = Path.Combine(sub, "CUSA01593-patch");
                    if (File.Exists(Path.Combine(candidate, "eboot.bin"))) return candidate;
                }
            }
            catch { }
        }

        return null;
    }

    public static string? AutoDetectLauncherExe(string appBaseDir, string? gameFolder)
    {
        if (!string.IsNullOrWhiteSpace(gameFolder))
        {
            var parent = Directory.GetParent(gameFolder);
            if (parent != null)
            {
                string nextToGame = Path.Combine(parent.FullName, "J-Project-REplus-Launcher.exe");
                if (File.Exists(nextToGame)) return nextToGame;
            }
        }

        var dir = new DirectoryInfo(appBaseDir);
        for (int i = 0; i < 4 && dir != null; i++)
        {
            string direct = Path.Combine(dir.FullName, "J-Project-REplus-Launcher.exe");
            if (File.Exists(direct)) return direct;
            try
            {
                foreach (var sub in Directory.GetDirectories(dir.FullName, "*REplus*"))
                {
                    string candidate = Path.Combine(sub, "J-Project-REplus-Launcher.exe");
                    if (File.Exists(candidate)) return candidate;
                }
            }
            catch { }
            dir = dir.Parent;
        }

        return null;
    }

    public static string ComputeSha256(string filePath)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    public static string ComputeSha256(byte[] data)
    {
        return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    }

    public static Dictionary<string, string> ReadSfo(string path)
    {
        byte[] b = File.ReadAllBytes(path);
        if (b.Length < 20) throw new InvalidDataException("param.sfo too short.");
        uint magic = BitConverter.ToUInt32(b, 0);
        if (magic != 0x46535000u) throw new InvalidDataException("Invalid SFO magic.");

        uint keysOff = BitConverter.ToUInt32(b, 8);
        uint dataOff = BitConverter.ToUInt32(b, 12);
        uint count = BitConverter.ToUInt32(b, 16);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        for (uint i = 0; i < count; i++)
        {
            int p = (int)(20 + 16 * i);
            if (p + 16 > b.Length) break;
            ushort keyRel = BitConverter.ToUInt16(b, p);
            ushort fmt = BitConverter.ToUInt16(b, p + 2);
            uint len = BitConverter.ToUInt32(b, p + 4);
            uint valRel = BitConverter.ToUInt32(b, p + 12);

            int kStart = (int)(keysOff + keyRel);
            int kEnd = Array.IndexOf(b, (byte)0, kStart);
            if (kEnd < 0) continue;
            string key = Encoding.UTF8.GetString(b, kStart, kEnd - kStart);

            if (fmt == 0x0204 || fmt == 0x0004)
            {
                int vStart = (int)(dataOff + valRel);
                int vEnd = Math.Min(b.Length, vStart + (int)len);
                while (vEnd > vStart && b[vEnd - 1] == 0) vEnd--;
                values[key] = Encoding.UTF8.GetString(b, vStart, vEnd - vStart);
            }
        }
        return values;
    }
}
