using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace JStarsModLoader.Core;

public sealed class GameAssetIndex
{
    private readonly Dictionary<string, CpkFileEntry> byRelativePath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<CpkFileEntry>> byFileName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CpkHeaderInfo> headers = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<CpkFileEntry> allEntries = new();

    public IReadOnlyList<CpkFileEntry> AllEntries => allEntries;
    public IReadOnlyDictionary<string, CpkHeaderInfo> Headers => headers;
    public int TotalCount => allEntries.Count;

    public static GameAssetIndex Load(string gameFolder, string tocBackupDir) =>
        LoadFromDir(GameSpec.GetDataPs4Dir(gameFolder), GameSpec.Cpks, tocBackupDir);

    /// <summary>Indexes the given archives in one folder (data/PS4 of the PS4 game, or PS3_GAME/USRDIR/data/PS3 of the PS3 disc).
    /// With a TOC backup folder, a backed-up vanilla TOC is preferred so masked entries still resolve (PS4 only; the PS3 disc is never written).</summary>
    public static GameAssetIndex LoadFromDir(string dataDir, IEnumerable<CpkSpec> specs, string? tocBackupDir)
    {
        var index = new GameAssetIndex();
        if (!Directory.Exists(dataDir)) return index;

        foreach (var spec in specs)
        {
            string cpkPath = Path.Combine(dataDir, spec.FileName);
            if (!File.Exists(cpkPath)) continue;

            // Prefer vanilla TOC backup if it exists so masked entries still resolve to their original vanilla names!
            byte[]? tocOverride = null;
            string? backupPath = tocBackupDir == null ? null : Path.Combine(tocBackupDir, spec.FileName + ".toc.bak");
            if (backupPath != null && File.Exists(backupPath))
            {
                tocOverride = File.ReadAllBytes(backupPath);
            }

            var toc = CpkArchive.ParseToc(cpkPath, tocOverride, spec.ShortName);
            index.headers[spec.FileName] = toc.Header;

            foreach (var entry in toc.Entries)
            {
                index.allEntries.Add(entry);
                index.byRelativePath[entry.NormalizedKey] = entry;

                if (!index.byFileName.TryGetValue(entry.FileName, out var list))
                {
                    list = new List<CpkFileEntry>(1);
                    index.byFileName[entry.FileName] = list;
                }
                list.Add(entry);
            }
        }

        return index;
    }

    public bool TryResolveRelativePath(string relativePath, out CpkFileEntry? entry)
    {
        string norm = NormalizeModRelativePath(relativePath);
        return byRelativePath.TryGetValue(norm, out entry);
    }

    /// <summary>
    /// Attempts to resolve any file inside a mod folder to its canonical game path under data/PS4/.
    /// Supports:
    ///   - data/PS4/character/battle_character/battle_character_000_v.pak
    ///   - PS4/character/battle_character/battle_character_000_v.pak
    ///   - character/battle_character/battle_character_000_v.pak
    ///   - movie/mainmode.mp4
    ///   - battle_character_000_v.pak (unique filename auto-match against 22,564 CPK entries!)
    /// </summary>
    public ResolvedAssetTarget ResolveModFile(string relPathFromModRoot)
    {
        string cleaned = NormalizeModRelativePath(relPathFromModRoot);

        // Strip common wrapper prefixes modders use
        string stripped = StripKnownPrefixes(cleaned);

        if (byRelativePath.TryGetValue(stripped, out var exactCpk))
        {
            return new ResolvedAssetTarget(
                CanonicalRelativePath: exactCpk.RelativePath,
                Kind: AssetTargetKind.CpkRedirect,
                CpkEntry: exactCpk,
                AutoMatchedByFileName: false);
        }

        // Check known vanilla loose files (movies, shareoverlayimage)
        foreach (var loose in GameSpec.KnownVanillaLooseFiles)
        {
            if (string.Equals(stripped, loose, StringComparison.OrdinalIgnoreCase))
            {
                return new ResolvedAssetTarget(
                    CanonicalRelativePath: loose,
                    Kind: AssetTargetKind.VanillaLooseFile,
                    CpkEntry: null,
                    AutoMatchedByFileName: false);
            }
        }

        // Check if it matches a unique filename in any CPK (e.g. user dropped battle_character_000_v.pak or BGM_JP.awb directly!)
        string fileName = Path.GetFileName(stripped);
        if (!string.IsNullOrEmpty(fileName) && byFileName.TryGetValue(fileName, out var matches) && matches.Count == 1)
        {
            var single = matches[0];
            return new ResolvedAssetTarget(
                CanonicalRelativePath: single.RelativePath,
                Kind: AssetTargetKind.CpkRedirect,
                CpkEntry: single,
                AutoMatchedByFileName: true);
        }

        // Check unique loose filename match (e.g., opening_movie_US.mp4, mainmode.mp4)
        var looseMatches = GameSpec.KnownVanillaLooseFiles
            .Where(l => string.Equals(Path.GetFileName(l), fileName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (looseMatches.Count == 1)
        {
            return new ResolvedAssetTarget(
                CanonicalRelativePath: looseMatches[0],
                Kind: AssetTargetKind.VanillaLooseFile,
                CpkEntry: null,
                AutoMatchedByFileName: true);
        }

        // Otherwise, treat as an additional custom loose file under data/PS4/
        return new ResolvedAssetTarget(
            CanonicalRelativePath: stripped,
            Kind: AssetTargetKind.CustomLooseFile,
            CpkEntry: null,
            AutoMatchedByFileName: false);
    }

    public static string NormalizeModRelativePath(string path)
    {
        return path.Replace('\\', '/').Trim().TrimStart('/');
    }

    public static string StripKnownPrefixes(string normalizedPath)
    {
        string p = normalizedPath;
        string[] prefixes =
        {
            "CUSA01593-patch/data/PS4/",
            "CUSA01593/data/PS4/",
            "data/PS4/",
            "PS4/",
            "PS3_GAME/USRDIR/data/PS3/",
            "USRDIR/data/PS3/",
            "data/PS3/",
            "PS3/",
            "files/",
            "assets/",
        };

        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var pref in prefixes)
            {
                if (p.StartsWith(pref, StringComparison.OrdinalIgnoreCase))
                {
                    p = p.Substring(pref.Length);
                    changed = true;
                    break;
                }
            }
        }
        return p;
    }
}

public enum AssetTargetKind
{
    CpkRedirect,
    VanillaLooseFile,
    CustomLooseFile,
}

public sealed record ResolvedAssetTarget(
    string CanonicalRelativePath,
    AssetTargetKind Kind,
    CpkFileEntry? CpkEntry,
    bool AutoMatchedByFileName);
