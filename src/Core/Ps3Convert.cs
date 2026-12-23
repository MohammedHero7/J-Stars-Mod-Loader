using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace JStarsModLoader.Core;

/// <summary>
/// Converts PS4 (CUSA01593) texture mods to the PS3 (BLUS31519) format, for the PS3 port.
///
/// What the two formats share and where they differ (measured on the vanilla files of both discs):
///   * Packs ("STPK") hold the same entries in the same order; PS4 writes them little-endian ("KPTS") with "_PS4" in the names.
///   * SRD block headers are big-endian on both. A texture is a $TXR block (u32, u16 flags kept as raw bytes, u16 width, u16 height,
///     u16 pitch, u8 format, u8 mip count) with a $RSI child naming its offset (low 28 bits, high nibble 4 = in the .srdv) and size.
///   * Texture data: PS4 stores each mip level in 8x8-block micro tiles (Morton order inside a tile, tiles row-major, every level padded
///     to whole tiles); PS3 stores the mip levels linearly, back to back. DXT1 (0x0f) and DXT5 (0x11) blocks are byte-identical, so a
///     re-layout reproduces the PS3 disc's own bytes exactly (checked on every DXT texture of vanilla Goku).
///   * Normal maps: PS4 0x14 = BC5 (X block, Y block); PS3 0x13 = DXT5 layout with X in the alpha block (same bytes) and Y in the green of
///     the colour block (red = max, blue = 0). The Y half is re-encoded.
/// A texture the mod leaves unchanged keeps the PS3 disc's own bytes; a changed texture of another size or format is decoded, resized to
/// the PS3 texture's size and encoded in the PS3 format, so the converted pack keeps the vanilla PS3 sizes (and memory budget).
/// Geometry (.srdi, $VTX) and shaders are not converted here: their PS3 and PS4 layouts differ.
/// </summary>
public static class Ps3Convert
{
    // ------------------------------------------------------------------------------------------------
    // Packs (STPK big-endian on PS3, KPTS little-endian on PS4)
    // ------------------------------------------------------------------------------------------------

    public sealed class PackEntry
    {
        public required string Name { get; init; }
        public required int Offset { get; init; }
        public required int Size { get; init; }
    }

    public sealed class Pack
    {
        public required byte[] Data { get; init; }
        public required bool BigEndian { get; init; }
        public required List<PackEntry> Entries { get; init; }
        public PackEntry? Find(string name) => Entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
        public byte[] Bytes(PackEntry e) => Data.AsSpan(e.Offset, e.Size).ToArray();
    }

    public static Pack? ParsePack(byte[] d)
    {
        if (d.Length < 0x10) return null;
        bool be;
        if (d[0] == 'S' && d[1] == 'T' && d[2] == 'P' && d[3] == 'K') be = true;
        else if (d[0] == 'K' && d[1] == 'P' && d[2] == 'T' && d[3] == 'S') be = false;
        else return null;
        uint U32(int o) => be ? BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(o)) : BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o));
        int count = (int)U32(8);
        if (count < 0 || 0x10 + 0x30L * count > d.Length) return null;
        var list = new List<PackEntry>(count);
        for (int k = 0; k < count; k++)
        {
            int o = 0x10 + 0x30 * k;
            int off = (int)U32(o), size = (int)U32(o + 4);
            if (off < 0 || size < 0 || (long)off + size > d.Length) return null;
            int z = Array.IndexOf(d, (byte)0, o + 16, 32);
            string name = Encoding.ASCII.GetString(d, o + 16, (z >= 0 ? z : o + 48) - (o + 16));
            list.Add(new PackEntry { Name = name, Offset = off, Size = size });
        }
        return new Pack { Data = d, BigEndian = be, Entries = list };
    }

    public static bool IsPs4Pack(byte[] decompressed) => decompressed.Length >= 4 && decompressed[0] == 'K' && decompressed[1] == 'P';

    /// <summary>"007_goku_01p_PS3_texture.srdv" -> "007_goku_01p_PS4_texture.srdv" (names without a platform tag stay as they are).</summary>
    public static string ToPs4Name(string ps3Name) => ps3Name.Replace("_PS3", "_PS4", StringComparison.Ordinal).Replace("_ps3", "_ps4", StringComparison.Ordinal);

    // ------------------------------------------------------------------------------------------------
    // SRD texture records
    // ------------------------------------------------------------------------------------------------

    public sealed record Tex(string Name, int Width, int Height, int Pitch, int Format, int Mips, int Offset, int Size)
    {
        /// <summary>The $TXR byte 4. On PS3 an uncompressed (0x01) texture with bit 0 clear is RSX-swizzled (the pixels in Z order, x bits
        /// first; the minimap, 512x512); with bit 0 set it is linear rows (the 256x220 select cards).</summary>
        public int Layout { get; init; }
        public bool Ps3Swizzled => Format == 0x01 && (Layout & 1) == 0 && Width > 0 && Height > 0 &&
                                   (Width & (Width - 1)) == 0 && (Height & (Height - 1)) == 0;
    }

    /// <summary>The index of pixel (x, y) in an RSX-swizzled w x h image (powers of two): x and y bits interleaved, x first, the longer
    /// side's extra bits on top.</summary>
    public static int RsxSwizzle(int x, int y, int w, int h)
    {
        int i = 0, bit = 0, xb = 0, yb = 0;
        while ((1 << xb) < w || (1 << yb) < h)
        {
            if ((1 << xb) < w) { i |= ((x >> xb) & 1) << bit; xb++; bit++; }
            if ((1 << yb) < h) { i |= ((y >> yb) & 1) << bit; yb++; bit++; }
        }
        return i;
    }

    /// <summary>A linear 4-byte-per-pixel level put in RSX swizzle order (or back, <paramref name="unswizzle"/>).</summary>
    public static byte[] SwizzleLevel(byte[] lin, int w, int h, bool unswizzle = false)
    {
        var o = new byte[lin.Length];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int s = RsxSwizzle(x, y, w, h) * 4, l = (y * w + x) * 4;
                if (unswizzle) Buffer.BlockCopy(lin, s, o, l, 4); else Buffer.BlockCopy(lin, l, o, s, 4);
            }
        return o;
    }

    public static Dictionary<string, Tex> ReadTextures(byte[] srd, bool bigEndian)
    {
        var map = new Dictionary<string, Tex>(StringComparer.Ordinal);
        foreach (var (tag, _, ds, dl, ss, sl) in Blocks(srd, 0, srd.Length))
        {
            if (tag != "$TXR" || dl < 16) continue;
            var t = srd.AsSpan(ds, 16);
            ushort U16(ReadOnlySpan<byte> s, int o) => bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(s.Slice(o)) : BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(o));
            uint U32(ReadOnlySpan<byte> s, int o) => bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(s.Slice(o)) : BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(o));
            int w = U16(t, 6), h = U16(t, 8), pitch = U16(t, 10), fmt = t[12], mips = t[13];
            foreach (var (ctag, _, cds, cdl, _, _) in Blocks(srd, ss, ss + sl))
            {
                if (ctag != "$RSI" || cdl < 33) continue;
                var r = srd.AsSpan(cds, cdl);
                uint off = U32(r, 16), size = U32(r, 20);
                int z = r.Slice(32).IndexOf((byte)0);
                string name = Encoding.ASCII.GetString(r.Slice(32, z < 0 ? r.Length - 32 : z));
                if ((off >> 28) != 4) break;   // not in the .srdv
                map[name] = new Tex(name, w, h, pitch, fmt, mips, (int)(off & 0x0FFFFFFF), (int)size) { Layout = t[4] };
                break;
            }
        }
        return map;
    }

    private static IEnumerable<(string Tag, int Pos, int DataStart, int DataLen, int SubStart, int SubLen)> Blocks(byte[] d, int start, int end)
    {
        int p = start;
        while (p + 16 <= end && d[p] == '$')
        {
            string tag = Encoding.ASCII.GetString(d, p, 4);
            int dl = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p + 4));
            int sl = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p + 8));
            int ds = p + 16, ss = ds + ((dl + 15) & ~15);
            if (dl < 0 || sl < 0 || ss + (long)sl > end) yield break;
            yield return (tag, p, ds, dl, ss, sl);
            p = ss + ((sl + 15) & ~15);
        }
    }

    // ------------------------------------------------------------------------------------------------
    // Texture conversion
    // ------------------------------------------------------------------------------------------------

    // 0x01: uncompressed 32-bit colour, one pixel per element (PS4: B,G,R,A in 8x8 tiles; PS3: A,R,G,B, linear rows)
    private static int BlockBytes(int fmt) => fmt switch { 0x01 => 4, 0x0f => 8, 0x11 => 16, 0x13 => 16, 0x14 => 16, _ => 0 };

    /// <summary>
    /// The mip levels of a PS4 texture as row-major block arrays (undoing the tiling). Most textures are 8x8-element tiles in row order;
    /// a texture whose record is the size of its power-of-two padded surface instead (and not the size of its 8x8 tiles), e.g. the
    /// 205x176 select card in a 256x256 record, is in Morton (Z) order over that padded surface.
    /// </summary>
    private static List<byte[]> Ps4Levels(Tex t, ReadOnlySpan<byte> srdv, out int used)
    {
        int eb = BlockBytes(t.Format);
        int mips = Math.Max(1, t.Mips);
        static int Pow2(int v) { int p = 1; while (p < v) p <<= 1; return p; }
        (int ew, int eh) Dims(int lv)
        {
            int lw = Math.Max(1, t.Width >> lv), lh = Math.Max(1, t.Height >> lv);
            return t.Format == 0x01 ? (lw, lh) : ((lw + 3) / 4, (lh + 3) / 4);
        }
        long tiledTotal = 0, mortonTotal = 0;
        for (int lv = 0; lv < mips; lv++)
        {
            var (ew, eh) = Dims(lv);
            tiledTotal += (long)((ew + 7) / 8) * ((eh + 7) / 8) * 64 * eb;
            mortonTotal += (long)Pow2(ew) * Pow2(eh) * eb;
        }
        bool morton = t.Size != tiledTotal && t.Size == mortonTotal;

        var levels = new List<byte[]>();
        int pos = t.Offset;
        used = 0;
        for (int lv = 0; lv < mips; lv++)
        {
            var (ew, eh) = Dims(lv);
            var lin = new byte[ew * eh * eb];
            int levelBytes;
            if (morton)
            {
                int pw = Pow2(ew), ph = Pow2(eh);
                levelBytes = pw * ph * eb;
                if (pos + levelBytes > srdv.Length) throw new InvalidDataException($"texture {t.Name}: level {lv} runs past the .srdv");
                for (int i = 0; i < pw * ph; i++)
                {
                    // de-interleave: y takes the even bits, x the odd ones, while both sides still have bits; the rest go to the longer side
                    int x = 0, y = 0, xb = 0, yb = 0, bit = 0;
                    while ((1 << xb) < pw || (1 << yb) < ph)
                    {
                        if ((1 << yb) < ph) { y |= ((i >> bit) & 1) << yb; yb++; bit++; }
                        if ((1 << xb) < pw) { x |= ((i >> bit) & 1) << xb; xb++; bit++; }
                    }
                    if (x >= ew || y >= eh) continue;
                    srdv.Slice(pos + i * eb, eb).CopyTo(lin.AsSpan((y * ew + x) * eb, eb));
                }
            }
            else
            {
                int tx = (ew + 7) / 8, ty = (eh + 7) / 8;
                levelBytes = tx * ty * 64 * eb;
                if (pos + levelBytes > srdv.Length) throw new InvalidDataException($"texture {t.Name}: level {lv} runs past the .srdv");
                for (int i = 0; i < tx * ty * 64; i++)
                {
                    int tile = i >> 6, inTile = i & 63;
                    int mx = 0, my = 0;
                    for (int b = 0; b < 3; b++) { mx |= ((inTile >> (2 * b)) & 1) << b; my |= ((inTile >> (2 * b + 1)) & 1) << b; }
                    int x = (tile % tx) * 8 + mx, y = (tile / tx) * 8 + my;
                    if (x >= ew || y >= eh) continue;
                    srdv.Slice(pos + i * eb, eb).CopyTo(lin.AsSpan((y * ew + x) * eb, eb));
                }
            }
            levels.Add(lin);
            pos += levelBytes;
            used += levelBytes;
        }
        return levels;
    }

    /// <summary>Converts one changed PS4 texture into the bytes of the PS3 texture record `t3` (same size as t3.Size).</summary>
    public static byte[] ConvertTexture(Tex t4, ReadOnlySpan<byte> srdv4, Tex t3)
    {
        bool sameShape = t4.Width == t3.Width && t4.Height == t3.Height && t4.Mips == t3.Mips;
        bool directFmt = (t4.Format == t3.Format && (t3.Format == 0x01 || t3.Format == 0x0f || t3.Format == 0x11)) || (t4.Format == 0x14 && t3.Format == 0x13);
        var levels4 = Ps4Levels(t4, srdv4, out _);
        var outp = new MemoryStream(t3.Size);
        if (sameShape && directFmt)
        {
            foreach (var lin in levels4)
            {
                if (t4.Format == 0x14) outp.Write(Bc5ToPs3Normal(lin));
                else if (t4.Format == 0x01) { var b = new byte[lin.Length]; for (int i = 0; i + 4 <= lin.Length; i += 4) { b[i] = lin[i + 3]; b[i + 1] = lin[i + 2]; b[i + 2] = lin[i + 1]; b[i + 3] = lin[i]; } outp.Write(b); }
                else outp.Write(lin);
            }
        }
        else
        {
            // Decode the top level, fit it to the PS3 texture's size, and build the PS3 mip chain in the PS3 format.
            var rgba = DecodeLevel(levels4[0], t4.Format, t4.Width, t4.Height);
            var cur = t4.Width == t3.Width && t4.Height == t3.Height ? rgba : Resize(rgba, t4.Width, t4.Height, t3.Width, t3.Height);
            int w = t3.Width, h = t3.Height;
            for (int lv = 0; lv < Math.Max(1, t3.Mips); lv++)
            {
                outp.Write(EncodeLevel(cur, w, h, t3.Format));
                int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
                cur = Resize(cur, w, h, nw, nh);
                w = nw;
                h = nh;
            }
        }
        var bytes = outp.ToArray();
        if (t3.Ps3Swizzled)
        {
            // each level of an RSX-swizzled uncompressed texture in Z order (the levels follow each other, 4 bytes a pixel)
            var sw = new byte[bytes.Length];
            int pos = 0, w = t3.Width, h = t3.Height;
            for (int lv = 0; lv < Math.Max(1, t3.Mips) && pos < bytes.Length; lv++)
            {
                int n = w * h * 4;
                if (pos + n > bytes.Length) break;
                SwizzleLevel(bytes.AsSpan(pos, n).ToArray(), w, h).CopyTo(sw, pos);
                pos += n; w = Math.Max(1, w / 2); h = Math.Max(1, h / 2);
            }
            if (pos < bytes.Length) Array.Copy(bytes, pos, sw, pos, bytes.Length - pos);
            bytes = sw;
        }
        if (bytes.Length != t3.Size)
            throw new InvalidDataException($"texture {t3.Name}: converted to {bytes.Length} B, the PS3 record holds {t3.Size} B");
        return bytes;
    }

    private static byte[] Bc5ToPs3Normal(byte[] bc5)
    {
        var o = new byte[bc5.Length];
        var y = new byte[16];
        for (int b = 0; b + 16 <= bc5.Length; b += 16)
        {
            Buffer.BlockCopy(bc5, b, o, b, 8);              // X: the BC4 block is the DXT5 alpha block as it is
            DecodeBc4(bc5, b + 8, y);
            EncodeGreenColorBlock(y, o, b + 8);             // Y: green of the colour block, red = max, blue = 0
        }
        return o;
    }

    // ------------------------------------------------------------------------------------------------
    // BC decode / encode (RGBA8 in memory)
    // ------------------------------------------------------------------------------------------------

    private static byte[] DecodeLevel(byte[] lin, int fmt, int w, int h)
    {
        if (fmt == 0x01)   // PS4 B,G,R,A -> R,G,B,A
        {
            var o = new byte[w * h * 4];
            for (int i = 0; i < w * h; i++) { o[i * 4] = lin[i * 4 + 2]; o[i * 4 + 1] = lin[i * 4 + 1]; o[i * 4 + 2] = lin[i * 4]; o[i * 4 + 3] = lin[i * 4 + 3]; }
            return o;
        }
        int eb = BlockBytes(fmt), ew = (w + 3) / 4, eh = (h + 3) / 4;
        var rgba = new byte[w * h * 4];
        var blk = new byte[64];
        var a = new byte[16];
        var c = new byte[16];
        for (int by = 0; by < eh; by++)
        for (int bx = 0; bx < ew; bx++)
        {
            int src = (by * ew + bx) * eb;
            switch (fmt)
            {
                case 0x0f: DecodeBc1(lin, src, blk); break;
                case 0x11: DecodeBc1(lin, src + 8, blk); DecodeBc4(lin, src, a); for (int i = 0; i < 16; i++) blk[i * 4 + 3] = a[i]; break;
                case 0x14:   // BC5: X, Y -> R, G (B rebuilt from X/Y, A = 255)
                case 0x13:   // PS3 normal: X in alpha, Y in green
                    DecodeBc4(lin, src, a);
                    if (fmt == 0x14) DecodeBc4(lin, src + 8, c);
                    else { DecodeBc1(lin, src + 8, blk); for (int i = 0; i < 16; i++) c[i] = blk[i * 4 + 1]; }
                    for (int i = 0; i < 16; i++)
                    {
                        double nx = a[i] / 127.5 - 1, ny = c[i] / 127.5 - 1;
                        double nz = Math.Sqrt(Math.Max(0, 1 - nx * nx - ny * ny));
                        blk[i * 4] = a[i]; blk[i * 4 + 1] = c[i]; blk[i * 4 + 2] = (byte)Math.Clamp((nz + 1) * 127.5, 0, 255); blk[i * 4 + 3] = 255;
                    }
                    break;
                default: throw new NotSupportedException($"texture format 0x{fmt:x2}");
            }
            for (int py = 0; py < 4; py++)
            for (int px = 0; px < 4; px++)
            {
                int x = bx * 4 + px, yy = by * 4 + py;
                if (x < w && yy < h) Buffer.BlockCopy(blk, (py * 4 + px) * 4, rgba, (yy * w + x) * 4, 4);
            }
        }
        return rgba;
    }

    /// <summary>The top level of a PS3 texture record as R,G,B,A (0x01 A,R,G,B linear; DXT1/DXT5 linear blocks).</summary>
    public static byte[] DecodePs3Texture(Tex t, ReadOnlySpan<byte> srdv)
    {
        if (t.Format == 0x01)
        {
            byte[] src = srdv.Slice(t.Offset, t.Width * t.Height * 4).ToArray();
            if (t.Ps3Swizzled) src = SwizzleLevel(src, t.Width, t.Height, unswizzle: true);
            srdv = src;
            t = t with { Offset = 0 };
            var o = new byte[t.Width * t.Height * 4];
            for (int i = 0; i < t.Width * t.Height; i++)
            { o[i * 4] = srdv[t.Offset + i * 4 + 1]; o[i * 4 + 1] = srdv[t.Offset + i * 4 + 2]; o[i * 4 + 2] = srdv[t.Offset + i * 4 + 3]; o[i * 4 + 3] = srdv[t.Offset + i * 4]; }
            return o;
        }
        int eb = BlockBytes(t.Format);
        if (eb == 0) throw new NotSupportedException($"texture format 0x{t.Format:x2}");
        int bytes = (t.Width + 3) / 4 * ((t.Height + 3) / 4) * eb;
        return DecodeLevel(srdv.Slice(t.Offset, bytes).ToArray(), t.Format, t.Width, t.Height);
    }

    /// <summary>An R,G,B,A image resized to nw x nh and encoded as one PS3 texture level (0x01 A,R,G,B linear, 0x0f DXT1, 0x11 DXT5).</summary>
    public static byte[] EncodePs3Image(byte[] rgba, int w, int h, int nw, int nh, int fmt) =>
        EncodeLevel(w == nw && h == nh ? (byte[])rgba.Clone() : Resize(rgba, w, h, nw, nh), nw, nh, fmt);

    private static byte[] EncodeLevel(byte[] rgba, int w, int h, int fmt)
    {
        if (fmt == 0x01)   // PS3 A,R,G,B, linear
        {
            var o = new byte[w * h * 4];
            for (int i = 0; i < w * h; i++) { o[i * 4] = rgba[i * 4 + 3]; o[i * 4 + 1] = rgba[i * 4]; o[i * 4 + 2] = rgba[i * 4 + 1]; o[i * 4 + 3] = rgba[i * 4 + 2]; }
            return o;
        }
        int eb = BlockBytes(fmt), ew = (w + 3) / 4, eh = (h + 3) / 4;
        var outp = new byte[ew * eh * eb];
        var blk = new byte[64];
        var ch = new byte[16];
        for (int by = 0; by < eh; by++)
        for (int bx = 0; bx < ew; bx++)
        {
            for (int py = 0; py < 4; py++)
            for (int px = 0; px < 4; px++)
            {
                int x = Math.Min(w - 1, bx * 4 + px), y = Math.Min(h - 1, by * 4 + py);
                Buffer.BlockCopy(rgba, (y * w + x) * 4, blk, (py * 4 + px) * 4, 4);
            }
            int dst = (by * ew + bx) * eb;
            switch (fmt)
            {
                case 0x0f: EncodeBc1(blk, outp, dst); break;
                case 0x11:
                    for (int i = 0; i < 16; i++) ch[i] = blk[i * 4 + 3];
                    EncodeBc4(ch, outp, dst);
                    EncodeBc1(blk, outp, dst + 8);
                    break;
                case 0x13:
                    for (int i = 0; i < 16; i++) ch[i] = blk[i * 4];
                    EncodeBc4(ch, outp, dst);
                    for (int i = 0; i < 16; i++) ch[i] = blk[i * 4 + 1];
                    EncodeGreenColorBlock(ch, outp, dst + 8);
                    break;
                default: throw new NotSupportedException($"texture format 0x{fmt:x2}");
            }
        }
        return outp;
    }

    private static void Rgb565(ushort c, out int r, out int g, out int b)
    {
        r = (c >> 11) & 31; g = (c >> 5) & 63; b = c & 31;
        r = (r << 3) | (r >> 2); g = (g << 2) | (g >> 4); b = (b << 3) | (b >> 2);
    }

    private static void DecodeBc1(byte[] s, int o, byte[] blk)
    {
        ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(s.AsSpan(o)), c1 = BinaryPrimitives.ReadUInt16LittleEndian(s.AsSpan(o + 2));
        Rgb565(c0, out int r0, out int g0, out int b0);
        Rgb565(c1, out int r1, out int g1, out int b1);
        Span<int> pr = stackalloc int[16];
        pr[0] = r0; pr[1] = g0; pr[2] = b0; pr[3] = 255; pr[4] = r1; pr[5] = g1; pr[6] = b1; pr[7] = 255;
        if (c0 > c1)
        {
            pr[8] = (2 * r0 + r1) / 3; pr[9] = (2 * g0 + g1) / 3; pr[10] = (2 * b0 + b1) / 3; pr[11] = 255;
            pr[12] = (r0 + 2 * r1) / 3; pr[13] = (g0 + 2 * g1) / 3; pr[14] = (b0 + 2 * b1) / 3; pr[15] = 255;
        }
        else
        {
            pr[8] = (r0 + r1) / 2; pr[9] = (g0 + g1) / 2; pr[10] = (b0 + b1) / 2; pr[11] = 255;
            pr[12] = 0; pr[13] = 0; pr[14] = 0; pr[15] = 0;
        }
        uint bits = BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(o + 4));
        for (int i = 0; i < 16; i++)
        {
            int k = (int)((bits >> (2 * i)) & 3) * 4;
            blk[i * 4] = (byte)pr[k]; blk[i * 4 + 1] = (byte)pr[k + 1]; blk[i * 4 + 2] = (byte)pr[k + 2]; blk[i * 4 + 3] = (byte)pr[k + 3];
        }
    }

    private static void DecodeBc4(byte[] s, int o, byte[] outv)
    {
        int a0 = s[o], a1 = s[o + 1];
        Span<int> pal = stackalloc int[8];
        pal[0] = a0; pal[1] = a1;
        if (a0 > a1) for (int i = 1; i <= 6; i++) pal[i + 1] = ((7 - i) * a0 + i * a1) / 7;
        else { for (int i = 1; i <= 4; i++) pal[i + 1] = ((5 - i) * a0 + i * a1) / 5; pal[6] = 0; pal[7] = 255; }
        ulong bits = 0;
        for (int i = 0; i < 6; i++) bits |= (ulong)s[o + 2 + i] << (8 * i);
        for (int i = 0; i < 16; i++) outv[i] = (byte)pal[(int)((bits >> (3 * i)) & 7)];
    }

    private static void EncodeBc4(byte[] v, byte[] o, int at)
    {
        int lo = 255, hi = 0;
        for (int i = 0; i < 16; i++) { lo = Math.Min(lo, v[i]); hi = Math.Max(hi, v[i]); }
        o[at] = (byte)hi; o[at + 1] = (byte)lo;
        ulong bits = 0;
        if (hi != lo)
        {
            Span<int> pal = stackalloc int[8];
            pal[0] = hi; pal[1] = lo;
            for (int i = 1; i <= 6; i++) pal[i + 1] = ((7 - i) * hi + i * lo) / 7;
            for (int i = 0; i < 16; i++)
            {
                int best = 0, bd = int.MaxValue;
                for (int k = 0; k < 8; k++) { int d = Math.Abs(pal[k] - v[i]); if (d < bd) { bd = d; best = k; } }
                bits |= (ulong)best << (3 * i);
            }
        }
        for (int i = 0; i < 6; i++) o[at + 2 + i] = (byte)(bits >> (8 * i));
    }

    private static ushort To565(int r, int g, int b) => (ushort)(((r * 31 + 127) / 255 << 11) | ((g * 63 + 127) / 255 << 5) | ((b * 31 + 127) / 255));

    private static void EncodeBc1(byte[] blk, byte[] o, int at)
    {
        // Endpoints: the two pixels farthest apart along the block's main axis (bounding box diagonal), 4-colour mode.
        int rmin = 255, gmin = 255, bmin = 255, rmax = 0, gmax = 0, bmax = 0;
        for (int i = 0; i < 16; i++)
        {
            int r = blk[i * 4], g = blk[i * 4 + 1], b = blk[i * 4 + 2];
            rmin = Math.Min(rmin, r); gmin = Math.Min(gmin, g); bmin = Math.Min(bmin, b);
            rmax = Math.Max(rmax, r); gmax = Math.Max(gmax, g); bmax = Math.Max(bmax, b);
        }
        ushort c0 = To565(rmax, gmax, bmax), c1 = To565(rmin, gmin, bmin);
        if (c0 < c1) (c0, c1) = (c1, c0);
        if (c0 == c1)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(o.AsSpan(at), c0);
            BinaryPrimitives.WriteUInt16LittleEndian(o.AsSpan(at + 2), c1);
            BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(at + 4), 0);
            return;
        }
        Rgb565(c0, out int r0, out int g0, out int b0);
        Rgb565(c1, out int r1, out int g1, out int b1);
        Span<int> pal = stackalloc int[12];
        pal[0] = r0; pal[1] = g0; pal[2] = b0; pal[3] = r1; pal[4] = g1; pal[5] = b1;
        pal[6] = (2 * r0 + r1) / 3; pal[7] = (2 * g0 + g1) / 3; pal[8] = (2 * b0 + b1) / 3;
        pal[9] = (r0 + 2 * r1) / 3; pal[10] = (g0 + 2 * g1) / 3; pal[11] = (b0 + 2 * b1) / 3;
        uint bits = 0;
        for (int i = 0; i < 16; i++)
        {
            int best = 0, bd = int.MaxValue;
            for (int k = 0; k < 4; k++)
            {
                int dr = pal[k * 3] - blk[i * 4], dg = pal[k * 3 + 1] - blk[i * 4 + 1], db = pal[k * 3 + 2] - blk[i * 4 + 2];
                int d = dr * dr + dg * dg + db * db;
                if (d < bd) { bd = d; best = k; }
            }
            bits |= (uint)best << (2 * i);
        }
        BinaryPrimitives.WriteUInt16LittleEndian(o.AsSpan(at), c0);
        BinaryPrimitives.WriteUInt16LittleEndian(o.AsSpan(at + 2), c1);
        BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(at + 4), bits);
    }

    /// <summary>The PS3 normal-map colour block: red = 31, blue = 0, green endpoints spanning the block's Y values (4-colour mode).</summary>
    private static void EncodeGreenColorBlock(byte[] y, byte[] o, int at)
    {
        int lo = 255, hi = 0;
        for (int i = 0; i < 16; i++) { lo = Math.Min(lo, y[i]); hi = Math.Max(hi, y[i]); }
        int g0 = (hi * 63 + 127) / 255, g1 = (lo * 63 + 127) / 255;
        if (g0 == g1) { if (g0 < 63) g0++; else g1--; }   // c0 > c1 keeps the 4-colour mode
        ushort c0 = (ushort)((31 << 11) | (g0 << 5)), c1 = (ushort)((31 << 11) | (g1 << 5));
        int e0 = (g0 << 2) | (g0 >> 4), e1 = (g1 << 2) | (g1 >> 4);
        Span<int> pal = stackalloc int[4];
        pal[0] = e0; pal[1] = e1; pal[2] = (2 * e0 + e1) / 3; pal[3] = (e0 + 2 * e1) / 3;
        uint bits = 0;
        for (int i = 0; i < 16; i++)
        {
            int best = 0, bd = int.MaxValue;
            for (int k = 0; k < 4; k++) { int d = Math.Abs(pal[k] - y[i]); if (d < bd) { bd = d; best = k; } }
            bits |= (uint)best << (2 * i);
        }
        BinaryPrimitives.WriteUInt16LittleEndian(o.AsSpan(at), c0);
        BinaryPrimitives.WriteUInt16LittleEndian(o.AsSpan(at + 2), c1);
        BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(at + 4), bits);
    }

    private static byte[] Resize(byte[] src, int w, int h, int nw, int nh)
    {
        if (w == nw && h == nh) return src;
        var dst = new byte[nw * nh * 4];
        for (int y = 0; y < nh; y++)
        {
            int y0 = y * h / nh, y1 = Math.Max(y0 + 1, (y + 1) * h / nh);
            for (int x = 0; x < nw; x++)
            {
                int x0 = x * w / nw, x1 = Math.Max(x0 + 1, (x + 1) * w / nw);
                int r = 0, g = 0, b = 0, a = 0, n = 0;
                for (int yy = y0; yy < y1 && yy < h; yy++)
                for (int xx = x0; xx < x1 && xx < w; xx++)
                {
                    int i = (yy * w + xx) * 4;
                    r += src[i]; g += src[i + 1]; b += src[i + 2]; a += src[i + 3]; n++;
                }
                int d = (y * nw + x) * 4;
                if (n == 0) n = 1;
                dst[d] = (byte)(r / n); dst[d + 1] = (byte)(g / n); dst[d + 2] = (byte)(b / n); dst[d + 3] = (byte)(a / n);
            }
        }
        return dst;
    }

    // ------------------------------------------------------------------------------------------------
    // Whole packs
    // ------------------------------------------------------------------------------------------------

    public sealed record PackResult(byte[] Ps3Decompressed, int TexturesConverted, int TexturesKept, List<string> Notes);

    /// <summary>
    /// Builds the PS3 version of a "_v" pack (textures in .srdv files) from a PS4 mod's "_v" pack.
    /// ps4ModV/ps4VanV/ps3VanV: decompressed "_v" packs; ps4ModM: the PS4 "_m" pack whose .srd files describe the mod's .srdv (the mod's
    /// own "_m" when it ships one, else the vanilla PS4 one); ps4VanM/ps3VanM: the vanilla "_m" packs of both discs.
    /// </summary>
    public static PackResult ConvertTexturePack(byte[] ps4ModV, byte[] ps4VanV, byte[] ps4ModM, byte[] ps4VanM, byte[] ps3VanV, byte[] ps3VanM)
    {
        var notes = new List<string>();
        var mv = ParsePack(ps4ModV) ?? throw new InvalidDataException("the mod's file is not a PS4 pack");
        var vv = ParsePack(ps4VanV) ?? throw new InvalidDataException("the vanilla PS4 file is not a pack");
        var mm = ParsePack(ps4ModM) ?? throw new InvalidDataException("the PS4 _m pack is not a pack");
        var vm = ParsePack(ps4VanM) ?? throw new InvalidDataException("the vanilla PS4 _m pack is not a pack");
        var v3 = ParsePack(ps3VanV) ?? throw new InvalidDataException("the PS3 file is not a pack");
        var m3 = ParsePack(ps3VanM) ?? throw new InvalidDataException("the PS3 _m pack is not a pack");
        var outp = (byte[])ps3VanV.Clone();
        int converted = 0, kept = 0;

        // Entries this converter does not handle (nested packs, other data) that the mod changed: they stay vanilla, say so.
        foreach (var em in mv.Entries.Where(e => e.Size > 0 && !IsSrdvName(e.Name)))
        {
            var ev = vv.Find(em.Name);
            if (ev == null || !mv.Bytes(em).AsSpan().SequenceEqual(vv.Bytes(ev)))
                notes.Add($"{em.Name}: changed by the mod but not a texture file, not converted (kept vanilla)");
        }

        foreach (var e3 in v3.Entries.Where(e => e.Size > 0 && IsSrdvName(e.Name)))
        {
            string n4 = ToPs4Name(e3.Name);
            var em = mv.Find(n4);
            var ev = vv.Find(n4);
            if (em == null || ev == null) { notes.Add($"{e3.Name}: not in the PS4 pack, kept"); continue; }
            var srdvMod = mv.Bytes(em);
            var srdvVan = vv.Bytes(ev);
            if (srdvMod.AsSpan().SequenceEqual(srdvVan)) continue;   // this file of the pack is unchanged

            string stem3 = ToTableName(e3.Name), stem4 = ToTableName(n4);
            var s3e = m3.Find(stem3);
            var smE = mm.Find(stem4);
            var svE = vm.Find(stem4);
            if (s3e == null || smE == null || svE == null) { notes.Add($"{e3.Name}: no texture table ({stem3}), kept"); continue; }
            var t3 = ReadTextures(m3.Bytes(s3e), bigEndian: true);
            var tm = ReadTextures(mm.Bytes(smE), bigEndian: false);
            var tv = ReadTextures(vm.Bytes(svE), bigEndian: false);

            var covered = new List<(int Start, int End)>();
            foreach (var (name, x3) in t3)
            {
                if (!tm.TryGetValue(name, out var xm)) { notes.Add($"{name}: not in the mod's texture table, kept"); kept++; continue; }
                covered.Add((xm.Offset, xm.Offset + xm.Size));
                if (tv.TryGetValue(name, out var xv) && xv.Size == xm.Size && xm.Offset + xm.Size <= srdvMod.Length && xv.Offset + xv.Size <= srdvVan.Length &&
                    srdvMod.AsSpan(xm.Offset, xm.Size).SequenceEqual(srdvVan.AsSpan(xv.Offset, xv.Size)))
                {
                    kept++;   // unchanged texture: the PS3 disc's own bytes stay
                    continue;
                }
                try
                {
                    var bytes = ConvertTexture(xm, srdvMod, x3);
                    bytes.CopyTo(outp, e3.Offset + x3.Offset);
                    converted++;
                    if (xm.Width != x3.Width || xm.Height != x3.Height)
                        notes.Add($"{name}: {xm.Width}x{xm.Height} resized to the PS3 size {x3.Width}x{x3.Height}");
                }
                catch (Exception ex)
                {
                    notes.Add($"{name}: kept vanilla ({ex.Message})");
                    kept++;
                }
            }
            // Bytes of the .srdv outside every texture (vertex data of some packs) that the mod changed are not converted: say so.
            covered.Sort();
            long other = 0;
            for (int i = 0, c = 0; i < Math.Min(srdvMod.Length, srdvVan.Length); i++)
            {
                while (c < covered.Count && covered[c].End <= i) c++;
                if (c < covered.Count && covered[c].Start <= i) { i = covered[c].End - 1; continue; }
                if (srdvMod[i] != srdvVan[i]) other++;
            }
            if (other > 0) notes.Add($"{e3.Name}: {other:N0} changed bytes outside the textures (geometry) were not converted");
        }
        return new PackResult(outp, converted, kept, notes);
    }

    /// <summary>
    /// Compresses a PS3 pack the way the vanilla file is cut ($CMP blocks of 0x3c00 bytes): every block whose bytes did not change keeps
    /// the vanilla compressed block as it is (Huffman+LZ, smaller than this tool's LZ), changed blocks are LZ-compressed.
    /// </summary>
    // ------------------------------------------------------------------------------------------------
    // Nested packs (battle_character: effect packs op_ef_* and the battle HUD images inside the fighter's _m/_v packs)
    // ------------------------------------------------------------------------------------------------

    public sealed record NestedResult(byte[]? Ps3M, byte[]? Ps3V, int Textures, int DataFiles, List<string> Notes);

    /// <summary>
    /// Converts a "_m"/"_v" pack pair whose entries are packs in packs (any depth). Textures (.srdv in a _v pack, described by the .srd of
    /// the same name in the matching _m pack) go through <see cref="ConvertTexturePack"/> level by level. Other files the mod changed
    /// (effect descriptions .efd2r: colors, sizes) have the same layout on both platforms with every 32-bit word byte-swapped: each word the mod
    /// changed is written swapped, but only where the PS3 file's word is the swapped PS4 original (else the file is kept, with a note).
    /// Inputs are decompressed; a result is null when that pack did not change.
    /// </summary>
    public static NestedResult ConvertNestedPair(byte[] ps4ModM, byte[] ps4VanM, byte[] ps3VanM, byte[]? ps4ModV, byte[]? ps4VanV, byte[]? ps3VanV)
    {
        var notes = new List<string>();
        int tex = 0, data = 0;
        byte[]? newM = ConvertDataTree(ps4ModM, ps4VanM, ps3VanM, "", notes, ref data);
        byte[]? newV = null;
        if (ps4ModV != null && ps4VanV != null && ps3VanV != null)
            newV = ConvertTextureTree(ps4ModV, ps4VanV, ps3VanV, ps4ModM, ps4VanM, ps3VanM, "", notes, ref tex);
        return new NestedResult(newM, newV, tex, data, notes);
    }

    /// <summary>Pack tables keep 32 characters of a name, so a long one loses the end of its extension ("..._US_v.pa", "..._010.s").</summary>
    private const int CutNameLength = 31;

    static string ToMName(string vName)
    {
        if (vName.EndsWith("_v.pak", StringComparison.OrdinalIgnoreCase)) return vName[..^"_v.pak".Length] + "_m.pak";
        if (vName.Length >= CutNameLength)
            foreach (string cut in new[] { "_v.pa", "_v.p", "_v.", "_v" })
                if (vName.EndsWith(cut, StringComparison.OrdinalIgnoreCase))
                    return vName[..^cut.Length] + "_m" + cut[2..];
        return vName;
    }

    /// <summary>A texture file of a "_v" pack, also when its ".srdv" was cut.</summary>
    static bool IsSrdvName(string name) =>
        name.EndsWith(".srdv", StringComparison.OrdinalIgnoreCase) ||
        (name.Length >= CutNameLength && (name.EndsWith(".srd", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".sr", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".s", StringComparison.OrdinalIgnoreCase)));

    /// <summary>The .srd of the "_m" pack that describes it: X.srdv -> X.srd; a cut name is the same in both packs.</summary>
    static string ToTableName(string srdvName) => srdvName.EndsWith(".srdv", StringComparison.OrdinalIgnoreCase) ? srdvName[..^1] : srdvName;

    static byte[]? ConvertDataTree(byte[] mod4, byte[] van4, byte[] van3, string path, List<string> notes, ref int data)
    {
        var pm = ParsePack(mod4); var pv = ParsePack(van4); var p3 = ParsePack(van3);
        if (pm == null || pv == null || p3 == null || pm.BigEndian || !p3.BigEndian) return null;
        var replace = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var e3 in p3.Entries)
        {
            string n4 = ToPs4Name(e3.Name);
            var em = pm.Find(n4); var ev = pv.Find(n4);
            if (em == null || ev == null) continue;
            byte[] bm = pm.Bytes(em), bv = pv.Bytes(ev);
            if (bm.AsSpan().SequenceEqual(bv)) continue;
            byte[] b3 = p3.Bytes(e3);
            if (ParsePack(bm) != null && ParsePack(b3) != null)
            {
                var child = ConvertDataTree(bm, bv, b3, path + e3.Name + "/", notes, ref data);
                if (child != null) replace[e3.Name] = child;
                continue;
            }
            if (e3.Name.EndsWith(".srd", StringComparison.OrdinalIgnoreCase))
            {
                // a scene without geometry of its own (a stage's positioning nodes): its changed blocks, by name where the trees differ
                try
                {
                    var sr = Ps3ModelConvert.ConvertScene(bm, Array.Empty<byte>(), bv, Array.Empty<byte>(), b3, Array.Empty<byte>());
                    foreach (var n in sr?.Notes ?? new List<string>()) notes.Add($"{path}{e3.Name}: {n}");
                    if (sr != null && sr.Meshes == 0) { replace[e3.Name] = sr.Ps3Srd; data++; }
                    else if (sr != null) notes.Add($"{path}{e3.Name}: has geometry, not converted here (kept)");
                }
                catch (Exception ex) { notes.Add($"{path}{e3.Name}: not converted ({ex.Message})"); }
                continue;
            }
            if (e3.Name.EndsWith(".srdi", StringComparison.OrdinalIgnoreCase))
            {
                notes.Add($"{path}{e3.Name}: changed by the mod (geometry), not converted (kept)");
                continue;
            }
            var swapped = SwapPatch(bm, bv, b3) ?? (bm.Length == bv.Length && bv.Length == b3.Length ? Ps3ModelConvert.ConvertByFieldKinds(bv, bm, b3) : null);
            if (swapped == null) { notes.Add($"{path}{e3.Name}: changed by the mod, but not a word-for-word match of the PS3 file, kept"); continue; }
            replace[e3.Name] = swapped;
            data++;
        }
        return replace.Count == 0 ? null : Ps3ModelConvert.RebuildPs3Pack(van3, replace);
    }

    /// <summary>The PS3 file with every 32-bit word the mod changed written byte-swapped; null when the files do not line up.</summary>
    static byte[]? SwapPatch(byte[] mod4, byte[] van4, byte[] van3)
    {
        if (mod4.Length != van4.Length || van4.Length != van3.Length) return null;
        var outp = (byte[])van3.Clone();
        for (int w = 0; w + 4 <= van4.Length; w += 4)
        {
            if (mod4.AsSpan(w, 4).SequenceEqual(van4.AsSpan(w, 4))) continue;
            if (van3[w] != van4[w + 3] || van3[w + 1] != van4[w + 2] || van3[w + 2] != van4[w + 1] || van3[w + 3] != van4[w]) return null;
            outp[w] = mod4[w + 3]; outp[w + 1] = mod4[w + 2]; outp[w + 2] = mod4[w + 1]; outp[w + 3] = mod4[w];
        }
        int tail = van4.Length & ~3;
        if (!mod4.AsSpan(tail).SequenceEqual(van4.AsSpan(tail))) return null;
        return outp;
    }

    static byte[]? ConvertTextureTree(byte[] mod4V, byte[] van4V, byte[] van3V, byte[] mod4M, byte[] van4M, byte[] van3M, string path, List<string> notes, ref int tex)
    {
        var pm = ParsePack(mod4V); var pv = ParsePack(van4V); var p3 = ParsePack(van3V);
        if (pm == null || pv == null || p3 == null || pm.BigEndian || !p3.BigEndian) return null;
        byte[] level = van3V;
        bool any = false;
        if (pm.Entries.Any(e => IsSrdvName(e.Name)))
        {
            var r = ConvertTexturePack(mod4V, van4V, mod4M, van4M, van3V, van3M);
            foreach (var n in r.Notes.Where(n => !n.Contains(".pak:", StringComparison.OrdinalIgnoreCase))) notes.Add(path + n);
            if (r.TexturesConverted > 0) { level = r.Ps3Decompressed; tex += r.TexturesConverted; any = true; }
        }
        var replace = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var lp = ParsePack(level)!;
        var mm = ParsePack(mod4M); var mv = ParsePack(van4M); var m3 = ParsePack(van3M);
        foreach (var e3 in lp.Entries)
        {
            string n4 = ToPs4Name(e3.Name);
            var em = pm.Find(n4); var ev = pv.Find(n4);
            if (em == null || ev == null) continue;
            byte[] bm = pm.Bytes(em), bv = pv.Bytes(ev), b3 = lp.Bytes(e3);
            if (bm.AsSpan().SequenceEqual(bv) || ParsePack(bm) == null || ParsePack(b3) == null) continue;
            // the matching _m level: the nested pack of the _m name, else this _m level itself
            string mName = ToMName(e3.Name);
            var cm = mm?.Find(ToPs4Name(mName)); var cv = mv?.Find(ToPs4Name(mName)); var c3 = m3?.Find(mName);
            byte[] subM4 = cm != null ? mm!.Bytes(cm) : mod4M, subV4 = cv != null ? mv!.Bytes(cv) : van4M, sub3 = c3 != null ? m3!.Bytes(c3) : van3M;
            var child = ConvertTextureTree(bm, bv, b3, subM4, subV4, sub3, path + e3.Name + "/", notes, ref tex);
            if (child != null) replace[e3.Name] = child;
        }
        if (replace.Count > 0) { level = Ps3ModelConvert.RebuildPs3Pack(level, replace); any = true; }
        return any ? level : null;
    }

    public static byte[] CompressLike(byte[] data, byte[] vanillaCompressed)
    {
        var vanillaBlocks = new List<(int RawStart, int RawLen, int Pos, int Len)>();
        if (SrdPack.IsCmp(vanillaCompressed))
        {
            int p = 0x20, raw = 0;
            while (p + 16 <= vanillaCompressed.Length && vanillaCompressed[p] == '$' && vanillaCompressed[p + 1] == 'C')
            {
                int a = (int)BinaryPrimitives.ReadUInt32BigEndian(vanillaCompressed.AsSpan(p + 4));
                int b = (int)BinaryPrimitives.ReadUInt32BigEndian(vanillaCompressed.AsSpan(p + 8));
                if (b <= 0) break;
                vanillaBlocks.Add((raw, a, p, b));
                raw += a;
                p += b;
            }
        }
        byte[] vanillaRaw = SrdPack.Unwrap(vanillaCompressed);
        bool sameCut = vanillaBlocks.Count > 0 && vanillaRaw.Length == data.Length && vanillaBlocks.All(v => v.RawLen == 0x3c00 || v.RawStart + v.RawLen == data.Length);
        byte[] fresh = SrdPack.Compress(data);
        if (!sameCut) return fresh;

        // Re-assemble: fresh's blocks (same 0x3c00 cut) for changed ranges, vanilla blocks for unchanged ones.
        var freshBlocks = new List<(int Pos, int Len)>();
        {
            int p = 0x20;
            while (p + 16 <= fresh.Length && fresh[p] == '$' && fresh[p + 1] == 'C')
            {
                int b = (int)BinaryPrimitives.ReadUInt32BigEndian(fresh.AsSpan(p + 8));
                freshBlocks.Add((p, b));
                p += b;
            }
        }
        if (freshBlocks.Count != vanillaBlocks.Count) return fresh;
        var body = new MemoryStream();
        int maxBlock = 0;
        for (int i = 0; i < vanillaBlocks.Count; i++)
        {
            var v = vanillaBlocks[i];
            bool same = data.AsSpan(v.RawStart, v.RawLen).SequenceEqual(vanillaRaw.AsSpan(v.RawStart, v.RawLen));
            var (pos, len) = same ? (v.Pos, v.Len) : freshBlocks[i];
            body.Write(same ? vanillaCompressed : fresh, pos, len);
            maxBlock = Math.Max(maxBlock, len);
        }
        var outp = new byte[0x20 + body.Length];
        Array.Copy(vanillaCompressed, outp, 0x20);
        uint comp = (uint)(body.Length + 0x20 - 0x14);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(4), comp);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(20), comp);
        if (BinaryPrimitives.ReadUInt32BigEndian(outp.AsSpan(24)) < maxBlock) BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(24), (uint)maxBlock);
        body.ToArray().CopyTo(outp, 0x20);
        return outp;
    }
}
