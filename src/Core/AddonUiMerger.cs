using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace JStarsModLoader.Core;

/// <summary>
/// Builds merged copies of the game's shared UI packs so Add-on Maps and Add-on Characters get their own,
/// uniquely named textures that are present from the very first time the menu opens:
///
///   Stage Select (progress/map_select/progress_scene_map_select_{REGION}_m/_v.pak)
///     + 512_256_map_ico_{100 + ui_slot}.png            (stage preview)
///     + _rgb8_512_256_map_ico_tx_{100 + ui_slot}.png    (series logo shown on the preview)
///
///   Character Select portraits (progress/character_img/progress_character_img_ALL_m/_v.pak, loaded at boot)
///     + _rgb8_256_chara_ico_{1000 + ui_slot}.png        (grid tile portrait)
///
/// Vanilla textures are never modified, so vanilla stages/characters keep their own images.
/// The Mod-Enabled runtime looks these names up and falls back to the base map/character image when missing.
/// </summary>
public static class AddonUiMerger
{
    public const int MapTextureBase = 100;
    public const int CharTextureBase = 1000;

    public const string CharacterImgM = "progress/character_img/progress_character_img_ALL_m.pak";
    public const string CharacterImgV = "progress/character_img/progress_character_img_ALL_v.pak";
    public const string MapSelectPrefix = "progress/map_select/progress_scene_map_select_";

    private static readonly Regex MapSelectV = new(@"^progress/map_select/progress_scene_map_select_([a-z]+)_v\.pak$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public sealed class Result
    {
        /// <summary>Game-relative target path (as in the CPK) -> generated file on disk.</summary>
        public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Folder names of Add-on Maps whose Stage Select preview was merged.</summary>
        public HashSet<string> MapsWithPreview { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Folder names of Add-on Characters whose portrait was merged.</summary>
        public HashSet<string> CharsWithPortrait { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Messages { get; } = new();
    }

    /// <param name="outDir">Folder that receives generated packs (wiped first).</param>
    /// <param name="index">Vanilla CPK index used to read base packs.</param>
    /// <param name="replacementFor">Normalized target key -> winning replacement mod file, if any (merged on top of it).</param>
    /// <param name="chars">Enabled Add-on Characters in roster order (index = ui_slot).</param>
    /// <param name="maps">Enabled Add-on Maps in roster order (index = ui_slot).</param>
    public static Result Build(string outDir, GameAssetIndex index, Func<string, string?> replacementFor,
                               IReadOnlyList<ModEntry> chars, IReadOnlyList<ModEntry> maps)
    {
        var result = new Result();
        if (Directory.Exists(outDir))
        {
            try { Directory.Delete(outDir, recursive: true); } catch { }
        }
        if (chars.Count == 0 && maps.Count == 0) return result;

        byte[]? ReadBase(string rel, out string targetRel)
        {
            targetRel = rel;
            if (index.TryResolveRelativePath(rel, out var entry) && entry != null)
            {
                targetRel = entry.RelativePath.Replace('\\', '/');
            }
            string? replacement = replacementFor(rel.ToLowerInvariant());
            if (replacement != null && File.Exists(replacement)) return File.ReadAllBytes(replacement);
            if (entry == null) return null;
            if (entry.FileSize != entry.ExtractSize)
                throw new InvalidDataException($"{rel} is CRILAYLA-compressed inside {entry.CpkFileName}; merging is not supported.");
            return CpkArchive.ReadEntryBytes(entry);
        }

        static ModFileMapping? FindFile(ModEntry mod, string normalizedKey) =>
            mod.Files.FirstOrDefault(f => string.Equals(f.NormalizedTargetKey, normalizedKey, StringComparison.OrdinalIgnoreCase));

        void Save(string targetRel, byte[] data)
        {
            string path = Path.Combine(outDir, targetRel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, data);
            result.Files[targetRel] = path;
        }

        // ------------------------------------------------------------------ Stage Select previews
        var mapPacks = new Dictionary<string, (string MRel, string VRel, byte[] M, byte[] V)>(StringComparer.OrdinalIgnoreCase);
        for (int slot = 0; slot < maps.Count; slot++)
        {
            var mod = maps[slot];
            int baseId = mod.Manifest.BaseMapId;
            bool any = false;
            foreach (var vFile in mod.Files)
            {
                var m = MapSelectV.Match(vFile.NormalizedTargetKey);
                if (!m.Success) continue;
                string region = m.Groups[1].Value;
                string mKey = $"{MapSelectPrefix}{region}_m.pak";
                string vKey = $"{MapSelectPrefix}{region}_v.pak";
                try
                {
                    if (!mapPacks.TryGetValue(region, out var dst))
                    {
                        byte[]? bm = ReadBase(mKey, out string mRel);
                        byte[]? bv = ReadBase(vKey, out string vRel);
                        if (bm == null || bv == null) throw new FileNotFoundException($"Base pack {vKey} not found in game CPKs.");
                        dst = (mRel, vRel, bm, bv);
                    }

                    byte[] srcV = File.ReadAllBytes(vFile.SourceFullPath);
                    var modM = FindFile(mod, mKey);
                    byte[] srcM = modM != null ? File.ReadAllBytes(modM.SourceFullPath) : (ReadBase(mKey, out _) ?? dst.M);

                    var pairs = new (string Src, string Dst)[]
                    {
                        ($"512_256_map_ico_{baseId:000}.png", $"512_256_map_ico_{MapTextureBase + slot}.png"),
                        ($"_rgb8_512_256_map_ico_tx_{baseId:000}.png", $"_rgb8_512_256_map_ico_tx_{MapTextureBase + slot}.png"),
                    };
                    var newM = dst.M;
                    var newV = dst.V;
                    int copied = 0;
                    foreach (var (srcName, dstName) in pairs)
                    {
                        var src = SrdPack.FindTexture(srcM, srcV, srcName);
                        var at = SrdPack.FindTexture(newM, newV, $"512_256_map_ico_{baseId:000}.png")
                                 ?? SrdPack.FindTexture(newM, newV, srcName);
                        if (src == null || at == null) continue;
                        var (srd, srdv) = SrdPack.CopyTexture(src.Srd, src.Srdv, srcName, at.Srd, at.Srdv, dstName);
                        (newM, newV) = SrdPack.ReplaceAt(newM, newV, at.Path, srd, srdv);
                        copied++;
                    }
                    if (copied == 0) throw new InvalidDataException($"preview texture 512_256_map_ico_{baseId:000}.png not found in the mod's {vKey}");
                    mapPacks[region] = (dst.MRel, dst.VRel, newM, newV);
                    any = true;
                    result.Messages.Add($"Stage Select preview for '{mod.Name}' merged as 512_256_map_ico_{MapTextureBase + slot}.png ({region.ToUpperInvariant()}).");
                }
                catch (Exception ex)
                {
                    result.Messages.Add($"WARNING: Could not merge Stage Select preview for '{mod.Name}': {ex.Message}");
                }
            }
            if (any) result.MapsWithPreview.Add(mod.FolderName);
        }
        foreach (var (_, pack) in mapPacks)
        {
            Save(pack.MRel, pack.M);
            Save(pack.VRel, pack.V);
        }

        // ------------------------------------------------------------------ Character Select portraits
        if (chars.Count > 0)
        {
            byte[]? dstM = null, dstV = null;
            string dstMRel = CharacterImgM, dstVRel = CharacterImgV;
            for (int slot = 0; slot < chars.Count; slot++)
            {
                var mod = chars[slot];
                int baseId = mod.Manifest.BaseCharacterId;
                string srcName = $"_rgb8_256_chara_ico_{baseId:000}.png";
                string dstName = $"_rgb8_256_chara_ico_{CharTextureBase + slot}.png";

                // Portrait sources, best first: the mod's own character_img pack, then its 256 icon pack.
                var candidates = new List<(string MKey, string VKey)>
                {
                    (CharacterImgM.ToLowerInvariant(), CharacterImgV.ToLowerInvariant()),
                    ($"progress/common/chara_256_ico/_rgb8_256_chara_ico_{baseId:000}_all_m.pak",
                     $"progress/common/chara_256_ico/_rgb8_256_chara_ico_{baseId:000}_all_v.pak"),
                };
                bool done = false;
                foreach (var (mKey, vKey) in candidates)
                {
                    var vFile = FindFile(mod, vKey);
                    if (vFile == null) continue;
                    try
                    {
                        if (dstM == null || dstV == null)
                        {
                            dstM = ReadBase(CharacterImgM, out dstMRel);
                            dstV = ReadBase(CharacterImgV, out dstVRel);
                            if (dstM == null || dstV == null) throw new FileNotFoundException("progress_character_img_ALL pack not found in game CPKs.");
                        }
                        byte[] srcV = File.ReadAllBytes(vFile.SourceFullPath);
                        var modM = FindFile(mod, mKey);
                        byte[]? srcM = modM != null ? File.ReadAllBytes(modM.SourceFullPath) : ReadBase(mKey, out _);
                        if (srcM == null) throw new FileNotFoundException($"{mKey} not found in mod or game CPKs.");

                        var src = SrdPack.FindTexture(srcM, srcV, srcName)
                                  ?? throw new InvalidDataException($"{srcName} not found in the mod's {Path.GetFileName(vFile.SourceFullPath)}");
                        var at = SrdPack.FindTexture(dstM, dstV, srcName)
                                 ?? throw new InvalidDataException($"{srcName} not found in {CharacterImgM}");
                        var (srd, srdv) = SrdPack.CopyTexture(src.Srd, src.Srdv, srcName, at.Srd, at.Srdv, dstName);
                        (dstM, dstV) = SrdPack.ReplaceAt(dstM, dstV, at.Path, srd, srdv);
                        result.CharsWithPortrait.Add(mod.FolderName);
                        result.Messages.Add($"Character Select portrait for '{mod.Name}' merged as {dstName} (from {Path.GetFileName(vFile.SourceFullPath)}).");
                        done = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        result.Messages.Add($"WARNING: Could not merge Character Select portrait for '{mod.Name}' from {Path.GetFileName(vFile.SourceFullPath)}: {ex.Message}");
                    }
                }
                if (!done && !result.Messages.Any(m => m.Contains($"'{mod.Name}'", StringComparison.Ordinal)))
                {
                    result.Messages.Add($"'{mod.Name}' has no portrait pack (progress_character_img_ALL_v.pak or _rgb8_256_chara_ico_{baseId:000}_ALL_v.pak); Character Select will show the base character's portrait.");
                }
            }
            if (dstM != null && dstV != null && result.CharsWithPortrait.Count > 0)
            {
                Save(dstMRel, dstM);
                Save(dstVRel, dstV);
            }
        }

        return result;
    }
}
