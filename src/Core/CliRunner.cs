using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace JStarsModLoader.Core;

public static class CliRunner
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    public static int Run(string[] args, string rootDir)
    {
        AttachConsole(-1);
        var manager = new ModManager(rootDir);
        manager.Log += Console.WriteLine;
        manager.Initialize();

        string cmd = args[0].ToLowerInvariant();
        switch (cmd)
        {
            case "--status":
            case "--verify":
            {
                var v = manager.LastValidation!;
                Console.WriteLine($"Game Folder : {manager.Config.GameFolder}");
                Console.WriteLine($"Launcher    : {manager.Config.LauncherExe}");
                Console.WriteLine($"Validation  : {(v.IsValid ? "VALID" : "INVALID")} (TITLE_ID={v.TitleId}, APP_VER={v.AppVersion}, eboot_sha256_ok={v.EbootSha256Matches})");
                foreach (var e in v.Errors) Console.WriteLine($"  ERROR: {e}");
                foreach (var w in v.Warnings) Console.WriteLine($"  WARN : {w}");
                Console.WriteLine($"CPK Assets  : {manager.AssetIndex.TotalCount:N0} across {manager.AssetIndex.Headers.Count} archives");
                Console.WriteLine($"Profile     : {manager.Config.ActiveProfile}");
                Console.WriteLine($"Mods        : {manager.Mods.Count} installed ({manager.Mods.Count(m => m.IsEnabled)} enabled), {manager.Conflicts.Count} conflict(s)");
                Console.WriteLine($"Deployed    : {(manager.State.Deployed ? $"YES ({manager.State.DeployedLooseFiles.Count} files, {manager.State.ModifiedCpks.Count} CPKs masked)" : "NO (Vanilla)")}");
                return v.IsValid ? 0 : 1;
            }
            case "--deploy":
            {
                var report = manager.Deploy();
                return report.Success ? 0 : 1;
            }
            case "--restore":
            {
                var report = manager.RestoreVanilla();
                return report.Success ? 0 : 1;
            }
            case "--list-cpk":
            {
                string filter = args.Length > 1 ? args[1] : "";
                var matches = manager.AssetIndex.AllEntries
                    .Where(e => string.IsNullOrEmpty(filter) ||
                                e.RelativePath.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                                e.CpkShortName.Equals(filter, StringComparison.OrdinalIgnoreCase))
                    .Take(100)
                    .ToList();
                foreach (var e in matches)
                {
                    Console.WriteLine($"[{e.CpkShortName,-9}] {e.RelativePath} ({e.FileSize:N0} B)");
                }
                Console.WriteLine($"Shown {matches.Count} of {manager.AssetIndex.TotalCount:N0} total assets.");
                return 0;
            }
            case "--extract":
            {
                if (args.Length < 3)
                {
                    Console.WriteLine("Usage: JStarsModLoader.exe --extract <relative/asset/path> <output-file>");
                    return 2;
                }
                if (!manager.AssetIndex.TryResolveRelativePath(args[1], out var entry) || entry == null)
                {
                    Console.WriteLine($"Asset not found in CPKs: {args[1]}");
                    return 1;
                }
                CpkArchive.ExtractEntry(entry, args[2]);
                Console.WriteLine($"Extracted {entry.RelativePath} ({entry.FileSize:N0} B) -> {args[2]}");
                return 0;
            }
            case "--self-test":
            {
                return RunSelfTest(manager);
            }
            case "--check-update":
            {
                string repoArg = args.Length > 1 ? args[1] : AppUpdater.ResolveEffectiveRepo(manager.Config.UpdateRepo, manager.RootDir);
                Console.WriteLine($"Current Version : v{AppUpdater.AppVersion}");
                Console.WriteLine($"Update Repo     : {(string.IsNullOrWhiteSpace(repoArg) ? "(not configured)" : repoArg)}");
                var res = AppUpdater.CheckForUpdateAsync(repoArg).GetAwaiter().GetResult();
                if (!res.Success)
                {
                    Console.WriteLine($"Status          : ERROR — {res.ErrorMessage}");
                    return 1;
                }
                Console.WriteLine($"Latest Release  : v{res.LatestVersion} ({res.ReleaseName})");
                Console.WriteLine($"Update Available: {(res.UpdateAvailable ? "YES" : "NO (Up to date)")}");
                if (!string.IsNullOrEmpty(res.AssetName))
                    Console.WriteLine($"Package Asset   : {res.AssetName} ({res.SizeText})");
                Console.WriteLine($"Release URL     : {res.HtmlUrl}");
                return 0;
            }
            default:
                Console.WriteLine("J-Stars Victory VS+ Mod Loader CLI");
                Console.WriteLine("  --status | --verify         Validate game, CPKs, and show mod status");
                Console.WriteLine("  --deploy                    Deploy enabled mods");
                Console.WriteLine("  --restore                   Restore clean vanilla state");
                Console.WriteLine("  --list-cpk [filter]         List indexed CPK assets");
                Console.WriteLine("  --extract <asset> <out>     Extract a single asset from CPK");
                Console.WriteLine("  --check-update [owner/repo] Check GitHub Releases for a newer version");
                Console.WriteLine("  --self-test                 Run non-destructive round-trip TOC mask/restore test");
                return 0;
        }
    }

    private static int RunSelfTest(ModManager manager)
    {
        Console.WriteLine("=== Running Non-Destructive CPK TOC Mask & Round-Trip Verification ===");
        if (manager.LastValidation == null || !manager.LastValidation.IsValid)
        {
            Console.WriteLine("FAIL: Game folder did not validate.");
            return 1;
        }

        if (manager.AssetIndex.TotalCount != 22564)
        {
            Console.WriteLine($"FAIL: Expected 22,564 CPK assets, got {manager.AssetIndex.TotalCount}.");
            return 1;
        }
        Console.WriteLine($"PASS: All 7 CPKs parsed cleanly ({manager.AssetIndex.TotalCount:N0} assets).");

        // Test TOC masking in-memory on both an unshared entry (character) and a shared-filename entry (progress)
        string dataPs4 = GameSpec.GetDataPs4Dir(manager.Config.GameFolder);
        var tests = new[]
        {
            ("partition_op_character_ps4.cpk", "character/battle_character/battle_character_000_v.pak", 4516),
            ("partition_op_sound_ps4.cpk",     "sound/jp/bgm_jp.awb", 246),
            ("partition_op_progress_ps4.cpk",  "progress/game/loading_game/tips/us/loading_game_tips_001_tgs_all_v.pak", 14170),
        };

        foreach (var (cpkName, targetKey, expectedCount) in tests)
        {
            string cpkPath = Path.Combine(dataPs4, cpkName);
            byte[] vanillaToc = CpkArchive.ReadRawTocChunk(cpkPath);
            string vanillaHash = GameSpec.ComputeSha256(vanillaToc);

            byte[] maskedToc = CpkArchive.BuildMaskedTocChunk(
                vanillaToc, cpkPath, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { targetKey }, out int maskedCount);

            if (maskedCount != 1)
            {
                Console.WriteLine($"FAIL: {cpkName} expected 1 masked entry, got {maskedCount}.");
                return 1;
            }
            if (maskedToc.Length != vanillaToc.Length)
            {
                Console.WriteLine($"FAIL: {cpkName} TOC size changed ({maskedToc.Length} != {vanillaToc.Length}).");
                return 1;
            }

            var reparsed = CpkArchive.ParseToc(cpkPath, maskedToc);
            if (reparsed.Entries.Count != expectedCount)
            {
                Console.WriteLine($"FAIL: {cpkName} reparsed entry count {reparsed.Entries.Count} != {expectedCount}.");
                return 1;
            }
            if (reparsed.Entries.Any(e => e.NormalizedKey == targetKey))
            {
                Console.WriteLine($"FAIL: {cpkName} target '{targetKey}' is still visible after masking!");
                return 1;
            }
            // Verify sibling shared-filename entries in progress were NOT affected
            if (cpkName == "partition_op_progress_ps4.cpk")
            {
                bool cnStillThere = reparsed.Entries.Any(e => e.NormalizedKey == "progress/game/loading_game/tips/cn/loading_game_tips_001_tgs_all_v.pak");
                bool frStillThere = reparsed.Entries.Any(e => e.NormalizedKey == "progress/game/loading_game/tips/fr/loading_game_tips_001_tgs_all_v.pak");
                if (!cnStillThere || !frStillThere)
                {
                    Console.WriteLine("FAIL: Masking shared filename in progress broke sibling CN/FR entries!");
                    return 1;
                }
            }
            Console.WriteLine($"PASS: {cpkName} masked '{targetKey}' cleanly (TOC bytes={maskedToc.Length:N0}, count={reparsed.Entries.Count}, vanillaHash={vanillaHash[..12]}...).");
        }

        // Verify unique filename auto-resolution
        var auto = manager.AssetIndex.ResolveModFile("battle_character_000_v.pak");
        if (!auto.AutoMatchedByFileName || auto.CanonicalRelativePath != "character/battle_character/battle_character_000_v.pak")
        {
            Console.WriteLine($"FAIL: Auto-match failed for battle_character_000_v.pak -> {auto.CanonicalRelativePath}");
            return 1;
        }
        var autoBgm = manager.AssetIndex.ResolveModFile("BGM_JP.awb");
        if (!autoBgm.AutoMatchedByFileName || autoBgm.CanonicalRelativePath != "sound/JP/BGM_JP.awb")
        {
            Console.WriteLine($"FAIL: Auto-match failed for BGM_JP.awb -> {autoBgm.CanonicalRelativePath}");
            return 1;
        }
        Console.WriteLine("PASS: Auto-resolution of loose filenames (battle_character_000_v.pak, BGM_JP.awb) verified.");
        Console.WriteLine("=== ALL SELF-TESTS PASSED ===");
        return 0;
    }
}
