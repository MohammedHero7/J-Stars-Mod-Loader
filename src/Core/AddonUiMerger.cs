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

    /// <summary>Optional Character Select portrait image in an Add-on Character's folder (scaled to 256x220).</summary>
    public static readonly string[] PortraitImageNames =
    {
        "portrait.png", "portrait.jpg", "portrait.jpeg", "portrait.bmp",
        "css_portrait.png", "select_portrait.png",
    };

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
        // Converted to the exact vanilla portrait format (256x220 BGRA8, layout 0, same $TXR header as the base
        // character's portrait) so the tile shows it framed like every other fighter.
        SrdPack.SrdLocation? portraitPack = null;
        for (int slot = 0; slot < chars.Count; slot++)
        {
            var mod = chars[slot];
            int baseId = mod.Manifest.BaseCharacterId;
            string srcName = $"_rgb8_256_chara_ico_{baseId:000}.png";
            string dstName = $"_rgb8_256_chara_ico_{CharTextureBase + slot}.png";
            try
            {
                // Portrait sources, best first. Each yields a finished tw x th image (computed after the template).
                Func<int, int, byte[]>? make = null;
                string from = "";

                string? image = PortraitImageNames.Select(n => Path.Combine(mod.FolderPath, n)).FirstOrDefault(File.Exists);
                if (image != null)
                {
                    byte[] px = Ps4Texture.LoadImageBgra(image, out int iw, out int ih);
                    make = (tw, th) => Ps4Texture.CoverResize(px, iw, ih, tw, th);
                    from = Path.GetFileName(image);
                }
                else
                {
                    var candidates = new List<(string MKey, string VKey, string Tex, bool StandingArt)>
                    {
                        (CharacterImgM.ToLowerInvariant(), CharacterImgV.ToLowerInvariant(), srcName, false),
                        ($"progress/mainmode/chartachi/mainmode_chartachi_{baseId:000}_00_all_m.pak",
                         $"progress/mainmode/chartachi/mainmode_chartachi_{baseId:000}_00_all_v.pak",
                         $"chara_tachi_{baseId:000}_00.png", true),
                        ($"progress/common/chara_256_ico/_rgb8_256_chara_ico_{baseId:000}_all_m.pak",
                         $"progress/common/chara_256_ico/_rgb8_256_chara_ico_{baseId:000}_all_v.pak", srcName, false),
                    };
                    foreach (var (mKey, vKey, texName, standing) in candidates)
                    {
                        var vFile = FindFile(mod, vKey);
                        if (vFile == null) continue;
                        try
                        {
                            byte[] srcV = File.ReadAllBytes(vFile.SourceFullPath);
                            var modM = FindFile(mod, mKey);
                            byte[] srcM = modM != null ? File.ReadAllBytes(modM.SourceFullPath)
                                : ReadBase(mKey, out _) ?? throw new FileNotFoundException($"{mKey} not found in mod or game CPKs.");
                            var src = SrdPack.FindTexture(srcM, srcV, texName)
                                      ?? throw new InvalidDataException($"{texName} not found");
                            var res = SrdPack.TextureResource(src.Srd, texName)
                                      ?? throw new InvalidDataException($"{texName} has an unsupported resource layout");
                            byte[] px = Ps4Texture.DecodeToBgra(res.Header, src.Srdv.AsSpan(res.Offset, res.Size).ToArray(), out int iw, out int ih);
                            if (standing)
                            {
                                make = (tw, th) => Ps4Texture.PortraitFromStandingArt(px, iw, ih, tw, th);
                            }
                            else
                            {
                                byte[] vis = Ps4Texture.CropToOpaque(px, iw, ih, out int vw, out int vh);
                                make = (tw, th) => Ps4Texture.CoverResize(vis, vw, vh, tw, th);
                            }
                            from = $"{Path.GetFileName(vFile.SourceFullPath)} ({iw}x{ih})";
                            break;
                        }
                        catch (Exception ex)
                        {
                            result.Messages.Add($"WARNING: '{mod.Name}': could not read {Path.GetFileName(vFile.SourceFullPath)} for the portrait: {ex.Message}");
                        }
                    }
                }
                if (make == null)
                {
                    result.Messages.Add($"'{mod.Name}' has no portrait source (portrait.png, character_img, chartachi standing art or 256 icon pack); Character Select will show the base character's portrait.");
                    continue;
                }

                // Vanilla portrait of the base character = exact target format & $TXR header.
                if (portraitPack == null)
                {
                    byte[]? bm = ReadBase(CharacterImgM, out _);
                    byte[]? bv = ReadBase(CharacterImgV, out _);
                    if (bm == null || bv == null) throw new FileNotFoundException("progress_character_img_ALL pack not found in game CPKs.");
                    portraitPack = SrdPack.FindTexture(bm, bv, "_rgb8_256_chara_ico_000.png")
                                   ?? throw new InvalidDataException($"portrait SRD not found in {CharacterImgM}");
                }
                string templateName = SrdPack.HasTexture(portraitPack.Srd, srcName) ? srcName : "_rgb8_256_chara_ico_000.png";
                var tres = SrdPack.TextureResource(portraitPack.Srd, templateName)
                           ?? throw new InvalidDataException($"{templateName} has an unsupported resource layout");
                var (tw, th, tfmt, tlayout) = Ps4Texture.ReadHeader(tres.Header);
                if (tfmt != 0x01 || tlayout != 0)
                    throw new InvalidDataException($"unexpected vanilla portrait format 0x{tfmt:x2}/layout {tlayout}");
                byte[] encoded = Ps4Texture.EncodeBgraLayout0(make(tw, th), tw, th);
                if (encoded.Length != tres.Size)
                    throw new InvalidDataException($"encoded portrait is {encoded.Length} bytes, vanilla slot is {tres.Size}");
                byte[] patched = (byte[])portraitPack.Srdv.Clone();
                Buffer.BlockCopy(encoded, 0, patched, tres.Offset, encoded.Length);

                EnsureDest();
                (uiSrd, uiSrdv) = SrdPack.CopyTexture(portraitPack.Srd, patched, templateName, uiSrd!, uiSrdv!, dstName, portraitPack.Srd);
                changed = true;
                result.CharsWithPortrait.Add(mod.FolderName);
                result.Messages.Add($"Character Select portrait for '{mod.Name}' added as {dstName} (from {from} -> {tw}x{th}).");
            }
            catch (Exception ex)
            {
                result.Messages.Add($"WARNING: Could not add Character Select portrait for '{mod.Name}': {ex.Message}");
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
