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
///   progress/character_img/progress_character_img_ALL_m/_v.pak (resident, loaded at boot):
///     + _rgb8_256_chara_ico_{1000 + ui_slot}.png        (Character Select grid / seat portrait)
///     + 512_256_map_ico_{100 + ui_slot}.png            (Stage Select preview)
///     + _rgb8_512_256_map_ico_tx_{100 + ui_slot}.png    (series logo shown on the preview)
///
/// The Stage Select pack itself is left vanilla (its buffer region has no room to grow).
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
        /// <summary>Standalone Add-on UI texture pack (null when nothing was merged).</summary>
        public string? UiSrdPath { get; set; }
        public string? UiSrdvPath { get; set; }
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

        // Every Add-on UI texture goes into a standalone texture pack (custom-ui.srd + custom-ui.srdv) that the
        // Mod-Enabled runtime loads into its own GPU memory. No game pack is modified: growing the game's packs
        // overflowed their fixed memory regions (corrupted menu background, crash at battle start).
        byte[]? uiSrd = null, uiSrdv = null;
        bool changed = false;

        void EnsureDest()
        {
            if (uiSrd != null && uiSrdv != null) return;
            byte[]? bm = ReadBase(CharacterImgM, out _);
            byte[]? bv = ReadBase(CharacterImgV, out _);
            if (bm == null || bv == null) throw new FileNotFoundException("progress_character_img_ALL pack not found in game CPKs.");
            var at = SrdPack.FindTexture(bm, bv, "_rgb8_256_chara_ico_000.png")
                     ?? throw new InvalidDataException($"portrait SRD not found in {CharacterImgM}");
            uiSrd = SrdPack.StripTextures(at.Srd); // same $CFH/$RSF framing and $RSI conventions as the portrait pack
            uiSrdv = Array.Empty<byte>();
        }

        void CopyInto(byte[] srcM, byte[] srcV, string srcName, string dstName)
        {
            EnsureDest();
            var src = SrdPack.FindTexture(srcM, srcV, srcName)
                      ?? throw new InvalidDataException($"{srcName} not found in the source pack");
            // $RSI header template comes from the vanilla portrait pack (StripTextures removed its TXRs).
            byte[]? bm = ReadBase(CharacterImgM, out _);
            byte[]? bv = ReadBase(CharacterImgV, out _);
            var template = SrdPack.FindTexture(bm!, bv!, "_rgb8_256_chara_ico_000.png")!;
            (uiSrd, uiSrdv) = SrdPack.CopyTexture(src.Srd, src.Srdv, srcName, uiSrd!, uiSrdv!, dstName, template.Srd);
            changed = true;
        }

        // ------------------------------------------------------------------ Stage Select previews
        for (int slot = 0; slot < maps.Count; slot++)
        {
            var mod = maps[slot];
            int baseId = mod.Manifest.BaseMapId;
            var vFile = mod.Files.FirstOrDefault(f => MapSelectV.IsMatch(f.NormalizedTargetKey));
            if (vFile == null) continue;
            string region = MapSelectV.Match(vFile.NormalizedTargetKey).Groups[1].Value;
            string mKey = $"{MapSelectPrefix}{region}_m.pak";
            try
            {
                byte[] srcV = File.ReadAllBytes(vFile.SourceFullPath);
                var modM = FindFile(mod, mKey);
                byte[] srcM = modM != null ? File.ReadAllBytes(modM.SourceFullPath)
                    : ReadBase(mKey, out _) ?? throw new FileNotFoundException($"{mKey} not found in game CPKs.");
                CopyInto(srcM, srcV, $"512_256_map_ico_{baseId:000}.png", $"512_256_map_ico_{MapTextureBase + slot}.png");
                try
                {
                    CopyInto(srcM, srcV, $"_rgb8_512_256_map_ico_tx_{baseId:000}.png", $"_rgb8_512_256_map_ico_tx_{MapTextureBase + slot}.png");
                }
                catch (Exception ex)
                {
                    result.Messages.Add($"WARNING: Stage Select logo for '{mod.Name}' not merged: {ex.Message}");
                }
                result.MapsWithPreview.Add(mod.FolderName);
                result.Messages.Add($"Stage Select preview for '{mod.Name}' merged as 512_256_map_ico_{MapTextureBase + slot}.png.");
            }
            catch (Exception ex)
            {
                result.Messages.Add($"WARNING: Could not merge Stage Select preview for '{mod.Name}': {ex.Message}");
            }
        }

        // ------------------------------------------------------------------ Character Select portraits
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
            bool tried = false;
            foreach (var (mKey, vKey) in candidates)
            {
                var vFile = FindFile(mod, vKey);
                if (vFile == null) continue;
                tried = true;
                try
                {
                    byte[] srcV = File.ReadAllBytes(vFile.SourceFullPath);
                    var modM = FindFile(mod, mKey);
                    byte[] srcM = modM != null ? File.ReadAllBytes(modM.SourceFullPath)
                        : ReadBase(mKey, out _) ?? throw new FileNotFoundException($"{mKey} not found in mod or game CPKs.");
                    CopyInto(srcM, srcV, srcName, dstName);
                    result.CharsWithPortrait.Add(mod.FolderName);
                    result.Messages.Add($"Character Select portrait for '{mod.Name}' merged as {dstName} (from {Path.GetFileName(vFile.SourceFullPath)}).");
                    break;
                }
                catch (Exception ex)
                {
                    result.Messages.Add($"WARNING: Could not merge Character Select portrait for '{mod.Name}' from {Path.GetFileName(vFile.SourceFullPath)}: {ex.Message}");
                }
            }
            if (!tried)
            {
                result.Messages.Add($"'{mod.Name}' has no portrait pack (progress_character_img_ALL_v.pak or _rgb8_256_chara_ico_{baseId:000}_ALL_v.pak); Character Select will show the base character's portrait.");
            }
        }

        if (changed && uiSrd != null && uiSrdv != null)
        {
            Directory.CreateDirectory(outDir);
            result.UiSrdPath = Path.Combine(outDir, "custom-ui.srd");
            result.UiSrdvPath = Path.Combine(outDir, "custom-ui.srdv");
            File.WriteAllBytes(result.UiSrdPath, uiSrd);
            File.WriteAllBytes(result.UiSrdvPath, uiSrdv);
            result.Messages.Add($"Wrote Add-on UI texture pack ({uiSrdv.Length / 1024} KB) loaded by the Mod-Enabled runtime; no game pack modified.");
        }

        return result;
    }
}
