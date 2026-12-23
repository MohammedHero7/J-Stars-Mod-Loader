using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace JStarsModLoader.Core;

/// <summary>
/// Add-on Characters on the PS3 port. The port (patched by the Mod Loader) can add the fighter ids 19, 20 and 21 to the character select
/// list ("roster" interface); the disc already has rows for those ids in its archives (stubs). An add-on becomes one port mod:
///
///   * roster: { id = slot, after = base, logo_as = base, card_as = base, owned = true } (a tile right after the base fighter);
///   * every slot row under character/, battle/ and progress/ that has a base-fighter counterpart gets the base's bytes, or the add-on's own
///     file for that base row (its converted model, textures). A progress/ "_m" pack that differs from the slot's own only by the id digits
///     is left alone (it names the slot's textures);
///   * voices: sound/&lt;LANG&gt;/CV_/PV_&lt;slot&gt;_.. banks are in no archive; they are served as loose files, aliases of the base's banks
///     (or the add-on's own bank files).
///
/// Names: the select screen and the menus read the fighter's name from text tables inside the resident packs
/// (game/resident/game_resident_&lt;LANG&gt;_m.pak and progress/resident/progress_resident_&lt;LANG&gt;_m.pak, A_CharacterName_&lt;LANG&gt; row N =
/// fighter N). One generated port mod carries both packs per language with every add-on's name in its slot's rows, so several add-ons
/// share the packs.
/// </summary>
public static class Ps3Addon
{
    public static readonly int[] Slots = { 19, 20, 21 };
    public const string NamesModId = "jsml-addon-names";

    private static readonly string[] SlotArchives = { "character", "battle", "progress" };
    private static readonly Regex VoiceRx = new(@"^sound/([A-Za-z_]+)/(CV|PV)_(\d{3})_(\d{2})_ST_([A-Za-z_]+)\.(acb|awb)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TipRx = new(@"^(progress/game/loading_game/tips/(?:[A-Z]+/loading_game_tips_(?:title|mes)|loading_game_tips)_chara_)(\d{3})(_000_[A-Z]+_[mv]\.pak)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ResidentRx = new(@"^(game/resident/game_resident|progress/resident/progress_resident)_([A-Za-z]+)_m\.pak$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TextRowRx = new(@"^([A-Za-z]+)_(\d{3})_([A-Za-z_]+)\.txt$", RegexOptions.CultureInvariant);

    public sealed record Plan(ModEntry Mod, int Slot, int Base, string DisplayName);

    // ---- Add-on Maps (the port's "addon-map" interface) ----------------------------------------------------------------------------------
    // An add-on stage is chosen in the stage select carousel after the stock stages; the game is given its base stage's id, and while it is the
    // chosen stage the port serves its files for the base stage's entries (both versions live in the archive, the port switches between them).
    // Its name is row NameRow of the stage name tables (K_MapName_<LANG>: rows 0..12 on the disc, the add-ons' from 13), written by the shared
    // names mod. The stage select pack (progress/map_select) is shared by every stage, so an add-on's copy of it is not used (its preview is
    // the base stage's).
    public sealed record MapPlan(ModEntry Mod, int Base, int NameRow, string DisplayName, int Preview = -1);

    // Stage select previews: the "?" entry's region previews in the shared stage select pack (progress_scene_map_select_ALL, the
    // logo set map_select_logo_texture: 512_256_map_ico_012_HOKUBEI/OUSHU/ASIA.png, 512x200 BC3); a US game shows only HOKUBEI, so the
    // add-on stages' previews go over OUSHU (preview 0) and ASIA (preview 1), the port's stage select hook draws them from there.
    public const string StageSelectAllM = "progress/map_select/progress_scene_map_select_ALL_m.pak";
    public const string StageSelectAllV = "progress/map_select/progress_scene_map_select_ALL_v.pak";
    public static readonly string[] PreviewSlotNames = { "512_256_map_ico_012_OUSHU.png", "512_256_map_ico_012_ASIA.png" };
    public static readonly string[] PreviewImageNames = { "preview.png", "stage_preview.png", "preview.jpg", "stage_preview.jpg" };

    /// <summary>
    /// An add-on stage's Stage Select preview as a 512x200 R,G,B,A image: an image file in its folder (preview.png, ...), else its own
    /// stage select pack's preview of its base stage (512_256_map_ico_&lt;base&gt;.png in progress_scene_map_select_&lt;LANG&gt;_v). Null when none.
    /// </summary>
    public static byte[]? PreviewImageOf(ModEntry mod, int baseStage, GameAssetIndex index)
    {
        const int W = 512, H = 200;
        static byte[] Swap(byte[] px) { var o = (byte[])px.Clone(); for (int i = 0; i + 4 <= o.Length; i += 4) (o[i], o[i + 2]) = (o[i + 2], o[i]); return o; }
        string? image = PreviewImageNames.Select(n => Path.Combine(mod.FolderPath, n)).FirstOrDefault(File.Exists);
        if (image != null)
        {
            try { byte[] px = Ps4Texture.LoadImageBgra(image, out int iw, out int ih); return Swap(Ps4Texture.CoverResize(px, iw, ih, W, H)); } catch { }
        }
        foreach (var f in mod.Files)
        {
            var m = Regex.Match(f.TargetRelativePath.Replace('\\', '/'), @"^progress/map_select/progress_scene_map_select_([A-Za-z]+)_v\.pak$", RegexOptions.IgnoreCase);
            if (!m.Success || m.Groups[1].Value.Equals("ALL", StringComparison.OrdinalIgnoreCase)) continue;
            string lang = m.Groups[1].Value;
            if (!index.TryResolveRelativePath($"progress/map_select/progress_scene_map_select_{lang}_m.pak", out var me) || me == null) continue;
            try
            {
                var mp = Ps3Convert.ParsePack(SrdPack.Unwrap(CpkArchive.ReadEntryBytes(me)));
                var vp = Ps3Convert.ParsePack(SrdPack.Unwrap(File.ReadAllBytes(f.SourceFullPath)));
                if (mp == null || vp == null || !mp.BigEndian || !vp.BigEndian) continue;
                var im = mp.Entries.FirstOrDefault(e => e.Name.StartsWith("map_select_map_", StringComparison.OrdinalIgnoreCase));
                var iv = vp.Entries.FirstOrDefault(e => e.Name.StartsWith("map_select_map_", StringComparison.OrdinalIgnoreCase));
                if (im == null || iv == null) continue;
                var mp2 = Ps3Convert.ParsePack(mp.Bytes(im)); var vp2 = Ps3Convert.ParsePack(vp.Bytes(iv));
                var srd = mp2?.Entries.FirstOrDefault(e => e.Name.EndsWith(".srd", StringComparison.OrdinalIgnoreCase));
                var srdv = vp2?.Entries.FirstOrDefault(e => e.Name.EndsWith(".srdv", StringComparison.OrdinalIgnoreCase));
                if (srd == null || srdv == null) continue;
                if (!Ps3Convert.ReadTextures(mp2!.Bytes(srd), bigEndian: true).TryGetValue($"512_256_map_ico_{Id3(baseStage)}.png", out var t)) continue;
                byte[] rgba = Ps3Convert.DecodePs3Texture(t, vp2!.Bytes(srdv));
                return t.Width == W && t.Height == H ? rgba : Swap(Ps4Texture.CoverResize(Swap(rgba), t.Width, t.Height, W, H));
            }
            catch { }
        }
        return null;
    }
    public const int FirstStageNameRow = 13;
    public const int StockStages = 12;

    /// <summary>Why the port cannot load this add-on stage (empty = loadable).</summary>
    public static List<string> CheckMap(ModEntry mod, GameAssetIndex index)
    {
        var problems = new List<string>();
        int b = mod.Manifest.BaseMapId;
        if (b < 0 || b >= StockStages) { problems.Add($"its base stage id {b} is not a stock stage (0..{StockStages - 1})."); return problems; }
        if (mod.Files.Count == 0) problems.Add("the mod has no game files.");
        foreach (var f in mod.Files)
        {
            string rel = f.TargetRelativePath.Replace('\\', '/');
            if (!index.TryResolveRelativePath(rel, out var e) || e == null) { problems.Add($"{rel}: no file with this path in the PS3 disc archives."); continue; }
            if (Ps3Port.SniffPlatform(f.SourceFullPath) == AssetPlatform.Ps4)
                problems.Add($"{rel}: this is a PS4-format file. Convert the add-on to PS3 first (Convert to PS3).");
        }
        return problems;
    }

    /// <summary>Writes the add-on stage's port mod; returns the number of files it serves.</summary>
    /// <summary>
    /// The size every version of each switched entry is served at: the largest of the disc's file and the add-ons' files (the archive's row has
    /// one size; SrdPack.PadCmpTo brings the others up to it without a run of plain zeros).
    /// </summary>
    public static Dictionary<string, long> SwitchSizes(IReadOnlyList<MapPlan> maps, GameAssetIndex index)
    {
        var t = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in maps)
            foreach (var f in m.Mod.Files)
            {
                if (!index.TryResolveRelativePath(f.TargetRelativePath, out var e) || e == null) continue;
                string rel = e.RelativePath.Replace('\\', '/');
                if (rel.StartsWith("progress/map_select/", StringComparison.OrdinalIgnoreCase)) continue;
                long len = new FileInfo(f.SourceFullPath).Length;
                t[rel] = Math.Max(t.TryGetValue(rel, out var cur) ? cur : e.FileSize, len);
            }
        return t;
    }

    /// <summary>The disc's own files of the switched entries, padded to their switch size, where the disc's file is the smaller one.</summary>
    public static Dictionary<string, byte[]> PaddedDiscFiles(IReadOnlyDictionary<string, long> sizes, GameAssetIndex index, Action<string> say)
    {
        var o = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rel, size) in sizes)
        {
            if (!index.TryResolveRelativePath(rel, out var e) || e == null || e.FileSize >= size) continue;
            try { o[rel] = SrdPack.PadCmpTo(CpkArchive.ReadEntryBytes(e), size); }
            catch (Exception ex) { say($"    {rel}: the disc's file could not be padded to the add-on's size ({ex.Message}); the stock stage may not load while an add-on is installed"); }
        }
        return o;
    }

    public static int WriteMapPortMod(MapPlan plan, string id, string modDir, string titleId, GameAssetIndex index, bool useHardlinks, Action<string> say,
        IReadOnlyDictionary<string, long>? sizes = null)
    {
        if (Directory.Exists(modDir)) Directory.Delete(modDir, recursive: true);
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, Ps3Port.MarkerFileName), plan.Mod.FolderName + Environment.NewLine);
        var files = new JsonArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in plan.Mod.Files)
        {
            if (!index.TryResolveRelativePath(f.TargetRelativePath, out var e) || e == null) continue;
            string rel = e.RelativePath.Replace('\\', '/');
            if (!seen.Add(rel)) continue;
            if (rel.StartsWith("progress/map_select/", StringComparison.OrdinalIgnoreCase))
            {
                say($"    {rel}: the stage select pack is shared by every stage, not switched (its preview goes to a spare slot of the shared stage select set)");
                continue;
            }
            string dest = Path.Combine(modDir, "files", rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            long len = new FileInfo(f.SourceFullPath).Length;
            if (sizes != null && sizes.TryGetValue(rel, out long want) && want > len)
            {
                try { File.WriteAllBytes(dest, SrdPack.PadCmpTo(File.ReadAllBytes(f.SourceFullPath), want)); }
                catch (Exception ex)
                {
                    say($"    {rel}: could not be padded to {want:N0} B ({ex.Message}), served as it is");
                    ModManager.DeploySingleFile(f.SourceFullPath, dest, useHardlinks);
                }
            }
            else ModManager.DeploySingleFile(f.SourceFullPath, dest, useHardlinks);
            files.Add(new JsonObject { ["entry"] = rel, ["file"] = "files/" + rel, ["sha256"] = GameSpec.ComputeSha256(dest) });
        }
        if (files.Count == 0) throw new InvalidDataException("none of its files is a stage file the port can switch");
        // The battle stage's memory pools are fixed sizes (func_0043EBE8 on the US disc: "battle map_M" 5.72 MiB, "battle map_V" 42 MiB,
        // "battle map_I" 2 KiB) and the game does not check them: a stage that unpacks larger overwrites the graphics next to it.
        foreach (var f in plan.Mod.Files)
        {
            var mm = Regex.Match(f.TargetRelativePath.Replace('\\', '/'), @"^map/battle_map/map\d\d_([mvi])\.pak$", RegexOptions.IgnoreCase);
            if (!mm.Success) continue;
            long limit = char.ToLowerInvariant(mm.Groups[1].Value[0]) switch { 'm' => 0x5B7800, 'v' => 0x2A01000, _ => 0x800 };
            try
            {
                long un = SrdPack.Unwrap(File.ReadAllBytes(f.SourceFullPath)).LongLength;
                if (un > limit)
                    say($"    WARNING: {f.TargetRelativePath} unpacks to {un / 1048576.0:F2} MiB, more than the game's {limit / 1048576.0:F2} MiB for it: the stage will overwrite other graphics (re-convert it with this Mod Loader, or reduce the stage)");
            }
            catch { }
        }
        WriteManifest(modDir, new JsonObject
        {
            ["schema"] = 1,
            ["id"] = id,
            ["version"] = PortVersion(plan.Mod.Version),
            ["title"] = plan.Mod.Name,
            ["game"] = new JsonObject { ["title_ids"] = new JsonArray(titleId) },
            ["interfaces"] = new JsonObject { ["addon-map"] = 1 },
            ["addon_map"] = plan.Preview >= 0
                ? new JsonObject { ["base"] = plan.Base, ["name_row"] = plan.NameRow, ["preview"] = plan.Preview, ["files"] = files }
                : new JsonObject { ["base"] = plan.Base, ["name_row"] = plan.NameRow, ["files"] = files },
        });
        say($"    stage add-on on stage {plan.Base}: {files.Count} file(s) switched in while it is chosen, name row {plan.NameRow}");
        return files.Count;
    }

    public const string CardSetM = "progress/character_img/progress_character_img_ALL_m.pak";
    public const string CardSetV = "progress/character_img/progress_character_img_ALL_v.pak";

    /// <summary>
    /// The add-on's select card as a 256x220 R,G,B,A image, from the same sources as the PS4 Mod-Enabled runtime's (AddonUiMerger), best
    /// first: an image file in the add-on's folder (portrait.png, ...), its story-mode standing art (mainmode_chartachi_&lt;base&gt;_00, cut to
    /// head and shoulders), its own 256 card (progress/common/chara_256_ico). Null when it has none. <paramref name="from"/> names the source.
    /// </summary>
    public static byte[]? CardImageOf(Plan plan, GameAssetIndex index, out string from)
    {
        const int W = 256, H = 220;
        static byte[] Swap(byte[] px) { var o = (byte[])px.Clone(); for (int i = 0; i + 4 <= o.Length; i += 4) (o[i], o[i + 2]) = (o[i + 2], o[i]); return o; }   // BGRA <-> RGBA
        from = "";
        string? image = AddonUiMerger.PortraitImageNames.Select(n => Path.Combine(plan.Mod.FolderPath, n)).FirstOrDefault(File.Exists);
        if (image != null)
        {
            try
            {
                byte[] px = Ps4Texture.LoadImageBgra(image, out int iw, out int ih);
                from = Path.GetFileName(image);
                return Swap(Ps4Texture.CoverResize(px, iw, ih, W, H));
            }
            catch { }
        }
        foreach (var (stem, standing) in new[] { ($"progress/mainmode/chartachi/mainmode_chartachi_{Id3(plan.Base)}_00_ALL", true),
                                                 ($"progress/common/chara_256_ico/_rgb8_256_chara_ico_{Id3(plan.Base)}_ALL", false) })
        {
            var f = plan.Mod.Files.FirstOrDefault(x => x.TargetRelativePath.Replace('\\', '/').Equals(stem + "_v.pak", StringComparison.OrdinalIgnoreCase));
            if (f == null || !index.TryResolveRelativePath(stem + "_m.pak", out var me) || me == null) continue;
            try
            {
                var mp = Ps3Convert.ParsePack(SrdPack.Unwrap(CpkArchive.ReadEntryBytes(me)));
                var vp = Ps3Convert.ParsePack(SrdPack.Unwrap(File.ReadAllBytes(f.SourceFullPath)));
                if (mp == null || vp == null || !mp.BigEndian || !vp.BigEndian) continue;
                var srd = mp.Entries.FirstOrDefault(e => e.Size > 0 && e.Name.EndsWith(".srd", StringComparison.OrdinalIgnoreCase));
                var srdv = vp.Entries.FirstOrDefault(e => e.Size > 0 && e.Name.EndsWith(".srdv", StringComparison.OrdinalIgnoreCase));
                if (srd == null || srdv == null) continue;
                var t = Ps3Convert.ReadTextures(mp.Bytes(srd), bigEndian: true).Values.FirstOrDefault();
                if (t == null) continue;
                byte[] rgba = Ps3Convert.DecodePs3Texture(t, vp.Bytes(srdv));
                byte[] bgra = Swap(rgba);
                byte[] card = standing ? Ps4Texture.PortraitFromStandingArt(bgra, t.Width, t.Height, W, H)
                                       : Ps4Texture.CoverResize(bgra, t.Width, t.Height, W, H);
                from = $"{Path.GetFileName(f.SourceFullPath)} ({t.Width}x{t.Height})";
                return Swap(card);
            }
            catch { }
        }
        return null;
    }

    /// <summary>The name the game shows: the manifest's "display_name", else the mod's name without " (...)" parts.</summary>
    public static string DisplayNameOf(ModEntry mod)
    {
        string n = !string.IsNullOrWhiteSpace(mod.Manifest.DisplayName) ? mod.Manifest.DisplayName : mod.Name;
        n = n.Trim();
        if (string.IsNullOrWhiteSpace(mod.Manifest.DisplayName))
        {
            int p = n.IndexOf(" (", StringComparison.Ordinal);
            if (p > 0) n = n[..p];
        }
        n = n.Trim();
        return n.Length > 40 ? n[..40] : n;
    }

    static string Id3(int id) => id.ToString("000");

    /// <summary>The path with the fighter id token (between "_" or "/" and "_", "." or "/") changed.</summary>
    public static string ReplaceId(string rel, int from, int to) =>
        Regex.Replace(rel, $@"(?<=[_/]){Id3(from)}(?=[_./])", Id3(to));

    static bool HasId(string rel, int id) => Regex.IsMatch(rel, $@"(?<=[_/]){Id3(id)}(?=[_./])");

    static string TopOf(string rel) { int i = rel.IndexOf('/'); return i < 0 ? rel : rel[..i]; }

    /// <summary>Why the port cannot load this add-on (empty = loadable).</summary>
    public static List<string> Check(ModEntry mod, GameAssetIndex index)
    {
        var problems = new List<string>();
        int b = mod.Manifest.BaseCharacterId;
        if (b < 0 || b > 99 || Slots.Contains(b) || !index.TryResolveRelativePath($"character/model/character_model_{Id3(b)}_m.pak", out _))
        {
            problems.Add($"its base fighter id {b} is not a stock fighter of the PS3 disc.");
            return problems;
        }
        if (mod.Files.Count == 0) problems.Add("the mod has no game files.");
        foreach (var f in mod.Files)
        {
            string rel = f.TargetRelativePath.Replace('\\', '/');
            if (Ps3Port.SniffPlatform(f.SourceFullPath) == AssetPlatform.Ps4)
                problems.Add($"{rel}: this is a PS4-format file. Convert the add-on to PS3 first (Convert to PS3).");
        }
        return problems;
    }

    /// <summary>Writes the add-on's port mod; returns the number of files and loose entries it serves.</summary>
    public static int WritePortMod(Plan plan, string id, string modDir, string titleId, GameAssetIndex index, bool useHardlinks, Action<string> say)
    {
        if (Directory.Exists(modDir)) Directory.Delete(modDir, recursive: true);
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, Ps3Port.MarkerFileName), plan.Mod.FolderName + Environment.NewLine);

        int slot = plan.Slot, bas = plan.Base;
        var modFiles = new Dictionary<string, ModFileMapping>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in plan.Mod.Files)
        {
            index.TryResolveRelativePath(f.TargetRelativePath, out var e);
            string rel = (e?.RelativePath ?? f.TargetRelativePath).Replace('\\', '/');
            modFiles.TryAdd(rel, f);
        }
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var overrides = new JsonArray();
        var entries = new List<string>();
        int fromMod = 0, fromBase = 0, keptOwn = 0;

        void AddFile(string slotRel, string? sourcePath, byte[]? bytes)
        {
            string dest = Path.Combine(modDir, "files", slotRel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (sourcePath != null) ModManager.DeploySingleFile(sourcePath, dest, useHardlinks);
            else File.WriteAllBytes(dest, bytes!);
            overrides.Add(new JsonObject
            {
                ["entry"] = slotRel,
                ["file"] = "files/" + slotRel,
                ["sha256"] = GameSpec.ComputeSha256(dest),
            });
            entries.Add(slotRel);
        }

        // 1. Slot rows with a base counterpart.
        foreach (var e in index.AllEntries)
        {
            string slotRel = e.RelativePath.Replace('\\', '/');
            string top = TopOf(slotRel).ToLowerInvariant();
            if (!SlotArchives.Contains(top) || !HasId(slotRel, slot)) continue;
            string baseRel = ReplaceId(slotRel, slot, bas);
            if (!index.TryResolveRelativePath(baseRel, out var be) || be == null) continue;
            baseRel = be.RelativePath.Replace('\\', '/');

            if (modFiles.TryGetValue(baseRel, out var mf))
            {
                used.Add(baseRel);
                AddFile(slotRel, mf.SourceFullPath, null);
                fromMod++;
                continue;
            }
            byte[] baseRaw = CpkArchive.ReadEntryBytes(be);
            byte[] slotRaw = CpkArchive.ReadEntryBytes(e);
            if (baseRaw.AsSpan().SequenceEqual(slotRaw) ||
                (top == "progress" && slotRel.EndsWith("_m.pak", StringComparison.OrdinalIgnoreCase) && OnlyIdDiffers(baseRaw, slotRaw, bas, slot)))
            {
                keptOwn++;
                continue;
            }
            AddFile(slotRel, null, baseRaw);
            fromBase++;
        }

        // 2. Voices: loose banks for the slot (the disc has none), aliases of the base's or the add-on's own files.
        var loose = new JsonArray();
        foreach (var e in index.AllEntries)
        {
            string baseRel = e.RelativePath.Replace('\\', '/');
            var m = VoiceRx.Match(baseRel);
            if (!m.Success || m.Groups[3].Value != Id3(bas)) continue;
            string slotRel = ReplaceId(baseRel, bas, slot);
            if (index.TryResolveRelativePath(slotRel, out _)) continue;   // a row exists: never the case on the US disc
            if (modFiles.TryGetValue(baseRel, out var mf))
            {
                used.Add(baseRel);
                string dest = Path.Combine(modDir, "files", slotRel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                ModManager.DeploySingleFile(mf.SourceFullPath, dest, useHardlinks);
                loose.Add(new JsonObject { ["path"] = slotRel, ["file"] = "files/" + slotRel, ["sha256"] = GameSpec.ComputeSha256(dest) });
            }
            else loose.Add(new JsonObject { ["path"] = slotRel, ["alias"] = baseRel });
        }
        int voices = loose.Count;

        // 2a. Loading-screen tips: the game shows a tip page of a fighter in the match, "..._chara_<id>_000_..", and the disc has none for the
        //     slots. It does not notice the missing files: it walks the empty memory for a model that is not there, forever (a white screen when
        //     the match loads). The slot always gets the base's page, or the add-on's own.
        foreach (var e in index.AllEntries)
        {
            string baseRel = e.RelativePath.Replace('\\', '/');
            var m = TipRx.Match(baseRel);
            if (!m.Success || m.Groups[2].Value != Id3(bas)) continue;
            string slotRel = m.Groups[1].Value + Id3(slot) + m.Groups[3].Value;
            if (index.TryResolveRelativePath(slotRel, out _)) continue;
            if (modFiles.TryGetValue(baseRel, out var mf))
            {
                used.Add(baseRel);
                string dest = Path.Combine(modDir, "files", slotRel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                ModManager.DeploySingleFile(mf.SourceFullPath, dest, useHardlinks);
                loose.Add(new JsonObject { ["path"] = slotRel, ["file"] = "files/" + slotRel, ["sha256"] = GameSpec.ComputeSha256(dest) });
            }
            else loose.Add(new JsonObject { ["path"] = slotRel, ["alias"] = baseRel });
        }
        if (loose.Count == voices) say($"    WARNING: no loading-screen tip found for {GameSpec.GetFighterName(bas)}: a match with slot {slot} can stop on a white screen");

        // 2b. Its own select card: the select screen draws every card from one shared set loaded at boot (CardSetV, "256_chara_ico.srd"),
        //     which already holds placeholder cards "_rgb8_256_chara_ico_019/020/021.png"; the shared mod writes the add-on's card over the
        //     slot's placeholder (WriteNamesMod). Without a card of its own, the slot borrows the base fighter's card ("card_as").
        bool ownCard = CardImageOf(plan, index, out _) != null;
        foreach (var k in modFiles.Keys.Where(k => k.StartsWith($"progress/common/chara_256_ico/_rgb8_256_chara_ico_{Id3(bas)}_ALL_", StringComparison.OrdinalIgnoreCase) ||
                                                   (ownCard && k.StartsWith($"progress/mainmode/chartachi/mainmode_chartachi_{Id3(bas)}_00_ALL_", StringComparison.OrdinalIgnoreCase))).ToList())
            used.Add(k);   // card sources: drawn into the shared card set (the slot has no story-mode standing art row)

        // 3. The add-on's other files: base-fighter files with no slot row cannot be placed (they would change the base fighter).
        int dropped = 0;
        foreach (var (rel, mf) in modFiles)
        {
            if (used.Contains(rel)) continue;
            if (HasId(rel, bas)) { dropped++; say($"    {rel}: the PS3 disc has no slot {slot} row for it, not used"); continue; }
            if (!index.TryResolveRelativePath(rel, out var e) || e == null) { say($"    {rel}: not on the PS3 disc, not used"); continue; }
            AddFile(e.RelativePath.Replace('\\', '/'), mf.SourceFullPath, null);
            say($"    {rel}: not a per-fighter file, replaced as is (it changes the game for every fighter)");
        }

        var groups = new JsonArray();
        foreach (var g in entries.GroupBy(StemOf).Where(g => g.Count() > 1))
            groups.Add(new JsonArray(g.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()));

        var interfaces = new JsonObject { ["cpk-entry"] = 1, ["roster"] = 2 };
        if (loose.Count > 0) interfaces["loose-file"] = 1;
        var manifest = new JsonObject
        {
            ["schema"] = 1,
            ["id"] = id,
            ["version"] = PortVersion(plan.Mod.Version),
            ["title"] = plan.Mod.Name,
            ["game"] = new JsonObject { ["title_ids"] = new JsonArray(titleId) },
            ["interfaces"] = interfaces,
            ["roster"] = new JsonObject
            {
                ["fighters"] = new JsonArray(ownCard
                    ? new JsonObject { ["id"] = slot, ["after"] = bas, ["logo_as"] = bas, ["owned"] = true }
                    : new JsonObject { ["id"] = slot, ["after"] = bas, ["logo_as"] = bas, ["card_as"] = bas, ["owned"] = true }),
            },
            ["overrides"] = overrides,
        };
        if (loose.Count > 0) manifest["loose"] = loose;
        if (groups.Count > 0) manifest["groups"] = groups;
        WriteManifest(modDir, manifest);

        say($"    slot {slot}: {fromMod} file(s) from the add-on, {fromBase} from {GameSpec.GetFighterName(bas)}, {keptOwn} kept as the slot's own, {voices} voice bank(s), {loose.Count - voices} loading tip file(s)" +
            (dropped > 0 ? $", {dropped} add-on file(s) without a slot row" : ""));
        return entries.Count + loose.Count;
    }

    /// <summary>
    /// Writes the shared names mod: each resident pack (both kinds, every language on the disc) with the add-ons' names in their slots'
    /// name rows, and the base fighter's profile texts in empty profile rows. <paramref name="sourceOf"/> gives a pack's current bytes
    /// (a deployed mod's, else null for the disc's). Returns the number of packs written (0 = nothing to write, no folder made).
    /// </summary>
    public static int WriteNamesMod(IReadOnlyList<Plan> plans, IReadOnlyList<MapPlan> maps, string modDir, string titleId, GameAssetIndex index, Func<string, string?> sourceOf, Action<string> say,
        IReadOnlyDictionary<string, byte[]>? extraFiles = null)
    {
        if (Directory.Exists(modDir)) Directory.Delete(modDir, recursive: true);
        var packs = new List<(string Rel, byte[] Bytes)>();
        foreach (var e in index.AllEntries)
        {
            string rel = e.RelativePath.Replace('\\', '/');
            if (!ResidentRx.IsMatch(rel)) continue;
            string? src = sourceOf(rel);
            byte[] raw = src != null ? File.ReadAllBytes(src) : CpkArchive.ReadEntryBytes(e);
            byte[] top = SrdPack.Unwrap(raw);
            int changed = 0;
            byte[]? edited = EditPack(top, "", plans, maps, ref changed);
            if (edited == null || changed == 0) continue;
            packs.Add((rel, Ps3Convert.CompressLike(edited, raw)));
        }
        // The shared card set: each add-on's card for its slot. The set is loaded at boot into a fixed space (a set that grew by one card
        // overwrote the select screen's background, 2026-12-11), so the card goes where the slots' 64x55 placeholder records are: as DXT1 at
        // the largest 256:220 size that fits its share (one add-on: the full 256x220), the record's $TXR and $RSI describing it.
        try
        {
            var cards = plans.Select(p => (p, px: CardImageOf(p, index, out string src), src)).Where(x => x.px != null).ToList();
            if (cards.Count > 0 && index.TryResolveRelativePath(CardSetM, out var csm) && csm != null && index.TryResolveRelativePath(CardSetV, out var csv) && csv != null)
            {
                string? srcM = sourceOf(CardSetM), srcV = sourceOf(CardSetV);
                byte[] rawM = srcM != null ? File.ReadAllBytes(srcM) : CpkArchive.ReadEntryBytes(csm);
                byte[] rawV = srcV != null ? File.ReadAllBytes(srcV) : CpkArchive.ReadEntryBytes(csv);
                byte[] decM = SrdPack.Unwrap(rawM), decV = SrdPack.Unwrap(rawV);
                var mp = Ps3Convert.ParsePack(decM)!; var vp = Ps3Convert.ParsePack(decV)!;
                var srdE = mp.Entries.First(e => e.Name.EndsWith(".srd", StringComparison.OrdinalIgnoreCase));
                var srdvE = vp.Entries.First(e => e.Name.EndsWith(".srdv", StringComparison.OrdinalIgnoreCase));
                byte[] srd = mp.Bytes(srdE);
                var texs = Ps3Convert.ReadTextures(srd, bigEndian: true);
                // The three slot records lie back to back: their bytes are one pool, shared out among the add-ons that have a card (a slot
                // without an add-on is not on the select screen, so its placeholder may be overwritten). Else each card keeps its own record.
                var recs = Slots.Select(sl => texs.TryGetValue($"_rgb8_256_chara_ico_{Id3(sl)}.png", out var r) ? r : null).ToList();
                bool pooled = recs.All(r => r != null) && recs[1]!.Offset == recs[0]!.Offset + recs[0]!.Size && recs[2]!.Offset == recs[1]!.Offset + recs[1]!.Size &&
                              recs[2]!.Offset + recs[2]!.Size <= srdvE.Size;
                int poolStart = pooled ? recs[0]!.Offset : 0, poolSize = pooled ? recs[2]!.Offset + recs[2]!.Size - recs[0]!.Offset : 0;
                int share = cards.Count > 0 ? poolSize / cards.Count / 0x80 * 0x80 : 0;
                int put = 0, k = 0;
                foreach (var (p, rgba, src) in cards.OrderBy(c => c.p.Slot))
                {
                    string name = $"_rgb8_256_chara_ico_{Id3(p.Slot)}.png";
                    if (!texs.TryGetValue(name, out var t0) || t0.Offset + t0.Size > srdvE.Size)
                    {
                        say($"Card: the shared card set has no record for slot {p.Slot}; {p.DisplayName} shows the slot's placeholder card.");
                        continue;
                    }
                    var t = pooled ? t0 with { Offset = poolStart + share * k, Size = share } : t0;
                    k++;
                    // the largest 256:220 size (both multiples of 4, at most 256x220) whose DXT1 bytes fit the space
                    int w = 256;
                    while (w > 4 && (w / 4) * (((w * 220 / 256) + 3) / 4) * 8 > t.Size) w -= 4;
                    int h = ((w * 220 / 256) + 3) / 4 * 4;
                    byte[] dxt = Ps3Convert.EncodePs3Image(rgba!, 256, 220, w, h, 0x0f);
                    if (dxt.Length > t.Size || !DescribeCardRecord(srd, name, t.Offset, w, h, dxt.Length))
                    {
                        say($"Card: slot {p.Slot}'s record could not take the card; {p.DisplayName} shows the slot's placeholder card.");
                        continue;
                    }
                    dxt.CopyTo(decV, srdvE.Offset + t.Offset);
                    Array.Clear(decV, srdvE.Offset + t.Offset + dxt.Length, t.Size - dxt.Length);
                    put++;
                    say($"Card: {p.DisplayName} for slot {p.Slot} from {src}: {w}x{h} DXT1 in {t.Size:N0} B of the slots' card space.");
                }
                if (put > 0)
                {
                    byte[] newM = Ps3ModelConvert.RebuildPs3Pack(decM, new Dictionary<string, byte[]> { [srdE.Name] = srd });
                    packs.Add((csm.RelativePath.Replace('\\', '/'), Ps3Convert.CompressLike(newM, rawM)));
                    packs.Add((csv.RelativePath.Replace('\\', '/'), Ps3Convert.CompressLike(decV, rawV)));
                }
            }
        }
        catch (Exception ex) { say($"Card: the shared card set could not be built ({ex.Message}); the add-ons show the slots' placeholder cards."); }

        // Stage select previews (the region previews of the "?" entry)
        try
        {
            var withPreview = maps.Where(m => m.Preview >= 0 && m.Preview < PreviewSlotNames.Length).ToList();
            if (withPreview.Count > 0 && index.TryResolveRelativePath(StageSelectAllM, out var am) && am != null && index.TryResolveRelativePath(StageSelectAllV, out var av) && av != null)
            {
                var mp = Ps3Convert.ParsePack(SrdPack.Unwrap(CpkArchive.ReadEntryBytes(am)))!;
                string? srcV = sourceOf(StageSelectAllV);
                byte[] rawV = srcV != null ? File.ReadAllBytes(srcV) : CpkArchive.ReadEntryBytes(av);
                byte[] decV = SrdPack.Unwrap(rawV);
                var vp = Ps3Convert.ParsePack(decV)!;
                var srd = mp.Entries.First(e => e.Name.StartsWith("map_select_logo_texture", StringComparison.OrdinalIgnoreCase) && e.Name.EndsWith(".srd", StringComparison.OrdinalIgnoreCase));
                var srdv = vp.Entries.First(e => e.Name.StartsWith("map_select_logo_texture", StringComparison.OrdinalIgnoreCase) && e.Name.EndsWith(".srdv", StringComparison.OrdinalIgnoreCase));
                var texs = Ps3Convert.ReadTextures(mp.Bytes(srd), bigEndian: true);
                int put = 0;
                foreach (var m in withPreview)
                {
                    var img = PreviewImageOf(m.Mod, m.Base, index);
                    if (img == null || !texs.TryGetValue(PreviewSlotNames[m.Preview], out var t) || t.Width != 512 || t.Height != 200) continue;
                    byte[] px = Ps3Convert.EncodePs3Image(img, 512, 200, 512, 200, t.Format);
                    if (px.Length != t.Size || t.Offset + t.Size > srdv.Size) continue;
                    px.CopyTo(decV, srdv.Offset + t.Offset);
                    put++;
                    say($"Preview: {m.DisplayName} in the stage select's {PreviewSlotNames[m.Preview]} slot.");
                }
                if (put > 0) packs.Add((av.RelativePath.Replace('\\', '/'), Ps3Convert.CompressLike(decV, rawV)));
            }
        }
        catch (Exception ex) { say($"Preview: the stage select previews could not be written ({ex.Message}); the add-on stages show their base stages' pictures."); }

        if (extraFiles != null)
            foreach (var (rel, bytes) in extraFiles) { packs.Add((rel, bytes)); say($"Stage switch: {rel}: the disc's file padded to {bytes.Length:N0} B (the add-on's size)"); }
        if (packs.Count == 0) return 0;

        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, Ps3Port.MarkerFileName), "add-on names" + Environment.NewLine);
        var overrides = new JsonArray();
        foreach (var (rel, bytes) in packs)
        {
            string dest = Path.Combine(modDir, "files", rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.WriteAllBytes(dest, bytes);
            overrides.Add(new JsonObject { ["entry"] = rel, ["file"] = "files/" + rel, ["sha256"] = GameSpec.ComputeSha256(dest) });
        }
        WriteManifest(modDir, new JsonObject
        {
            ["schema"] = 1,
            ["id"] = Path.GetFileName(modDir),
            ["version"] = $"1.{plans.Count}.{maps.Count}",
            ["title"] = "Add-on fighter and stage names, fighter cards (Mod Loader)",
            ["game"] = new JsonObject { ["title_ids"] = new JsonArray(titleId) },
            ["interfaces"] = new JsonObject { ["cpk-entry"] = 1 },
            ["overrides"] = overrides,
        });
        say($"Names: {string.Join(", ", plans.Select(p => $"fighter {p.Slot} = \"{p.DisplayName}\"").Concat(maps.Select(m => $"stage row {m.NameRow} = \"{m.DisplayName}\"")))} in {packs.Count} text pack(s).");
        return packs.Count;
    }

    // Text tables: A_CharacterName_* (CharacterName_NNN) and A_RealCharacterName_* (RCharacterName_NNN) get the add-on's name;
    // G_JPCharainfo_* and H_MuseumCharacterInfo_* rows that are empty for the slot get the base fighter's text.
    static byte[]? EditPack(byte[] pack, string packName, IReadOnlyList<Plan> plans, IReadOnlyList<MapPlan> maps, ref int changed)
    {
        var pk = Ps3Convert.ParsePack(pack);
        if (pk == null || !pk.BigEndian) return null;
        bool nameTable = packName.StartsWith("A_CharacterName_", StringComparison.OrdinalIgnoreCase) ||
                         packName.StartsWith("A_RealCharacterName_", StringComparison.OrdinalIgnoreCase);
        bool infoTable = packName.StartsWith("G_JPCharainfo_", StringComparison.OrdinalIgnoreCase) ||
                         packName.StartsWith("H_MuseumCharacterInfo_", StringComparison.OrdinalIgnoreCase);
        var replace = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var e in pk.Entries)
        {
            if (e.Name.EndsWith(".pak", StringComparison.OrdinalIgnoreCase))
            {
                var child = EditPack(pk.Bytes(e), e.Name, plans, maps, ref changed);
                if (child != null) replace[e.Name] = child;
                continue;
            }
            if (!nameTable && !infoTable) continue;
            var m = TextRowRx.Match(e.Name);
            if (!m.Success) continue;
            var plan = plans.FirstOrDefault(p => Id3(p.Slot) == m.Groups[2].Value);
            if (plan == null) continue;
            byte[] cur = pk.Bytes(e);
            if (nameTable)
            {
                replace[e.Name] = EncodeText(plan.DisplayName, cur);
                changed++;
            }
            else if (cur.Length <= 4)
            {
                var be = pk.Find($"{m.Groups[1].Value}_{Id3(plan.Base)}_{m.Groups[3].Value}.txt");
                if (be == null || be.Size <= 4) continue;
                replace[e.Name] = pk.Bytes(be);
                changed++;
            }
        }
        byte[]? outp = replace.Count == 0 ? null : Ps3ModelConvert.RebuildPs3Pack(pack, replace);
        // Stage names: K_MapName_<LANG> gets rows MapName_013.. for the add-on stages (by their NameRow; a gap row reads "?")
        var km = Regex.Match(packName, @"^K_MapName_([A-Za-z_]+)\.pak$");
        if (km.Success && maps.Count > 0)
        {
            var cur = Ps3Convert.ParsePack(outp ?? pack)!;
            int have = cur.Entries.Count, last = maps.Max(m => m.NameRow);
            byte[] like = cur.Entries.Count > 0 ? cur.Bytes(cur.Entries[0]) : new byte[] { 0xFF, 0xFE, 0, 0 };
            var add = new List<(string, byte[])>();
            for (int r = have; r <= last; r++)
            {
                var mp = maps.FirstOrDefault(m => m.NameRow == r);
                add.Add(($"MapName_{r:000}_{km.Groups[1].Value}.txt", EncodeText(mp != null ? mp.DisplayName : "?", like)));
            }
            if (add.Count > 0)
            {
                outp = Ps3ModelConvert.AppendPs3Pack(outp ?? pack, add);
                changed += add.Count;
            }
        }
        return outp;
    }

    /// <summary>UTF-16 with BOM and a terminator, in the byte order of the row it replaces (little-endian on the US disc).</summary>
    static byte[] EncodeText(string text, byte[] like)
    {
        bool bigEndian = like.Length >= 2 && like[0] == 0xFE && like[1] == 0xFF;
        var enc = bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode;
        var body = enc.GetBytes(text);
        var b = new byte[2 + body.Length + 2];
        b[0] = bigEndian ? (byte)0xFE : (byte)0xFF;
        b[1] = bigEndian ? (byte)0xFF : (byte)0xFE;
        body.CopyTo(b, 2);
        return b;
    }

    /// <summary>True when the two packs differ only where the base id's digits stand for the slot's.</summary>
    static bool OnlyIdDiffers(byte[] baseRaw, byte[] slotRaw, int bas, int slot)
    {
        byte[] a, b;
        try { a = SrdPack.Unwrap(baseRaw); b = SrdPack.Unwrap(slotRaw); } catch { return false; }
        if (a.Length != b.Length) return false;
        byte[] f = Encoding.ASCII.GetBytes(Id3(bas)), t = Encoding.ASCII.GetBytes(Id3(slot));
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] == b[i]) continue;
            // a differing byte must lie in an occurrence of the base digits in a that reads as the slot digits in b
            bool ok = false;
            for (int s = Math.Max(0, i - 2); s <= i && s + 3 <= a.Length && !ok; s++)
                ok = a[s] == f[0] && a[s + 1] == f[1] && a[s + 2] == f[2] && b[s] == t[0] && b[s + 1] == t[1] && b[s + 2] == t[2];
            if (!ok) return false;
        }
        return true;
    }

    /// <summary>
    /// Rewrites the card record <paramref name="name"/> of a PS3 card set's .srd as a w x h DXT1 image of <paramref name="size"/> bytes at its
    /// given place in the .srdv: the $TXR layout byte (3 = a DXT image whose sides are not powers of two, as the disc's own), size, pitch (block columns x 8),
    /// format, one level; the $RSI resource offset and size. False when not found.
    /// </summary>
    static bool DescribeCardRecord(byte[] srd, string name, int offset, int w, int h, int size)
    {
        foreach (var (tag, ds, dl, ss, sl) in SrdBlocks(srd, 0, srd.Length))
        {
            if (tag != "$TXR" || dl < 16) continue;
            foreach (var (ctag, cds, cdl, _, _) in SrdBlocks(srd, ss, ss + sl))
            {
                if (ctag != "$RSI" || cdl < 33) continue;
                int z = Array.IndexOf(srd, (byte)0, cds + 32);
                string n = Encoding.ASCII.GetString(srd, cds + 32, (z < 0 ? cds + cdl : z) - (cds + 32));
                if (n != name) break;
                srd[ds + 4] = 0x03;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(srd.AsSpan(ds + 6), (ushort)w);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(srd.AsSpan(ds + 8), (ushort)h);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(srd.AsSpan(ds + 10), (ushort)((w + 3) / 4 * 8));
                srd[ds + 12] = 0x0f;
                srd[ds + 13] = 0x01;
                uint old = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(srd.AsSpan(cds + 16));
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(srd.AsSpan(cds + 16), (old & 0xF0000000u) | (uint)offset);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(srd.AsSpan(cds + 20), (uint)size);
                return true;
            }
        }
        return false;
    }

    static IEnumerable<(string Tag, int DataStart, int DataLen, int SubStart, int SubLen)> SrdBlocks(byte[] d, int start, int end)
    {
        int p = start;
        while (p + 16 <= end && d[p] == '$')
        {
            string tag = Encoding.ASCII.GetString(d, p, 4);
            int dl = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p + 4));
            int sl = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p + 8));
            int ds = p + 16, ss = ds + ((dl + 15) & ~15);
            if (dl < 0 || sl < 0 || ss + (long)sl > end) yield break;
            yield return (tag, ds, dl, ss, sl);
            p = ss + ((sl + 15) & ~15);
        }
    }

    static string StemOf(string rel)
    {
        string lower = rel.ToLowerInvariant();
        foreach (var suffix in new[] { "_m.pak", "_i.pak", "_v.pak" })
            if (lower.EndsWith(suffix, StringComparison.Ordinal)) return lower[..^suffix.Length];
        return lower;
    }

    static string PortVersion(string v)
    {
        var sb = new StringBuilder();
        foreach (char c in v ?? "") if (c > 0x20 && c != 0x7F) sb.Append(c);
        string s = sb.ToString();
        if (s.Length == 0) s = "1.0.0";
        return s.Length > 40 ? s[..40] : s;
    }

    static void WriteManifest(string modDir, JsonObject manifest)
    {
        var opts = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        File.WriteAllText(Path.Combine(modDir, "mod.json"), manifest.ToJsonString(opts), new UTF8Encoding(false));
    }
}
