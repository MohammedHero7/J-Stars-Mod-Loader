using System;
using System.Buffers.Binary;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace JStarsModLoader.Core;

/// <summary>
/// Minimal PS4 texture codec for SRD $TXR textures (16-byte TXR header + one .srdv resource):
///   header: u16 @4 = layout (0 = 8x8-element micro tiles in row-major tile order, 2 = full Z-order over a
///           power-of-two grid), u16 @6 = width, u16 @8 = height, byte @12 = format
///           (0x01 = BGRA8, 0x0f = DXT1/BC1, 0x11 = DXT5/BC3). Elements are pixels or 4x4 BC blocks.
/// Used to turn an Add-on's icon into the exact vanilla Character Select portrait format (256x220 BGRA8, layout 0).
/// </summary>
public static class Ps4Texture
{
    public const int PortraitWidth = 256;
    public const int PortraitHeight = 220;

    public static (int Width, int Height, int Format, int Layout) ReadHeader(byte[] txr16) =>
        (BinaryPrimitives.ReadUInt16LittleEndian(txr16.AsSpan(6)),
         BinaryPrimitives.ReadUInt16LittleEndian(txr16.AsSpan(8)),
         txr16[12],
         BinaryPrimitives.ReadUInt16LittleEndian(txr16.AsSpan(4)));

    /// <summary>Decodes a texture to tightly packed BGRA8 (width*height*4).</summary>
    public static byte[] DecodeToBgra(byte[] txr16, byte[] data, out int width, out int height)
    {
        var (w, h, fmt, layout) = ReadHeader(txr16);
        width = w;
        height = h;
        int elemBytes, elemPx;
        switch (fmt)
        {
            case 0x01: elemBytes = 4; elemPx = 1; break;
            case 0x0f: elemBytes = 8; elemPx = 4; break;
            case 0x11: elemBytes = 16; elemPx = 4; break;
            default: throw new NotSupportedException($"texture format 0x{fmt:x2} is not supported");
        }
        int ew = (w + elemPx - 1) / elemPx, eh = (h + elemPx - 1) / elemPx;
        int count = data.Length / elemBytes;
        // The header word @4 is not the tiling mode (standing art uses 2 with plain micro tiles). Detect by size:
        // 8x8-element micro tiles in row-major order fill exactly ceil(ew/8)*ceil(eh/8) tiles; otherwise fall back
        // to Z-order over a power-of-two grid (layout some third-party tools write for small icons).
        int microTileBytes = ((ew + 7) / 8) * ((eh + 7) / 8) * 64 * elemBytes;
        layout = data.Length == microTileBytes ? 0 : 2;
        var outp = new byte[w * h * 4];
        var block = new byte[64]; // 4x4 BGRA
        for (int i = 0; i < count; i++)
        {
            var (x, y) = ElementPosition(i, ew, layout);
            if (x >= ew || y >= eh) continue;
            int src = i * elemBytes;
            if (elemPx == 1)
            {
                int dst = (y * w + x) * 4;
                Buffer.BlockCopy(data, src, outp, dst, 4);
                continue;
            }
            if (fmt == 0x0f) DecodeBc1(data, src, block, alphaFromColor: true);
            else DecodeBc3(data, src, block);
            for (int py = 0; py < 4; py++)
            {
                int yy = y * 4 + py;
                if (yy >= h) break;
                for (int px = 0; px < 4; px++)
                {
                    int xx = x * 4 + px;
                    if (xx >= w) break;
                    Buffer.BlockCopy(block, (py * 4 + px) * 4, outp, (yy * w + xx) * 4, 4);
                }
            }
        }
        return outp;
    }

    private static (int X, int Y) ElementPosition(int index, int elemWidth, int layout)
    {
        if (layout == 0)
        {
            int tilesX = (elemWidth + 7) / 8;
            int tile = index >> 6, inTile = index & 63;
            var (mx, my) = Deinterleave(inTile);
            return ((tile % tilesX) * 8 + mx, (tile / tilesX) * 8 + my);
        }
        if (layout == 2) return Deinterleave(index);
        throw new NotSupportedException($"texture layout {layout} is not supported");
    }

    private static (int X, int Y) Deinterleave(int i)
    {
        int x = 0, y = 0;
        for (int b = 0; b < 15; b++)
        {
            x |= ((i >> (2 * b)) & 1) << b;
            y |= ((i >> (2 * b + 1)) & 1) << b;
        }
        return (x, y);
    }

    /// <summary>Encodes BGRA8 as the vanilla portrait layout (format 0x01, layout 0, height padded to 8).</summary>
    public static byte[] EncodeBgraLayout0(byte[] bgra, int w, int h)
    {
        int tilesX = (w + 7) / 8, tilesY = (h + 7) / 8;
        var outp = new byte[tilesX * tilesY * 64 * 4];
        for (int t = 0; t < tilesX * tilesY; t++)
        {
            int ox = (t % tilesX) * 8, oy = (t / tilesX) * 8;
            for (int i = 0; i < 64; i++)
            {
                var (mx, my) = Deinterleave(i);
                int x = Math.Min(ox + mx, w - 1), y = Math.Min(oy + my, h - 1);
                Buffer.BlockCopy(bgra, (y * w + x) * 4, outp, (t * 64 + i) * 4, 4);
            }
        }
        return outp;
    }

    /// <summary>Scales BGRA8 to exactly nw x nh (bilinear; box-averaged when shrinking).</summary>
    public static byte[] Resize(byte[] src, int w, int h, int nw, int nh)
    {
        if (w == nw && h == nh) return (byte[])src.Clone();
        var dst = new byte[nw * nh * 4];
        double sx = (double)w / nw, sy = (double)h / nh;
        int ssx = Math.Max(1, (int)Math.Ceiling(sx)), ssy = Math.Max(1, (int)Math.Ceiling(sy));
        for (int y = 0; y < nh; y++)
        {
            for (int x = 0; x < nw; x++)
            {
                double r = 0, g = 0, b = 0, a = 0;
                for (int jy = 0; jy < ssy; jy++)
                {
                    for (int jx = 0; jx < ssx; jx++)
                    {
                        double fx = (x + (jx + 0.5) / ssx) * sx - 0.5, fy = (y + (jy + 0.5) / ssy) * sy - 0.5;
                        int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
                        double tx = fx - x0, ty = fy - y0;
                        for (int k = 0; k < 4; k++)
                        {
                            int cx = Math.Clamp(x0 + (k & 1), 0, w - 1), cy = Math.Clamp(y0 + (k >> 1), 0, h - 1);
                            double wgt = ((k & 1) != 0 ? tx : 1 - tx) * ((k >> 1) != 0 ? ty : 1 - ty);
                            int o = (cy * w + cx) * 4;
                            b += src[o] * wgt; g += src[o + 1] * wgt; r += src[o + 2] * wgt; a += src[o + 3] * wgt;
                        }
                    }
                }
                double n = ssx * ssy;
                int d = (y * nw + x) * 4;
                dst[d] = (byte)Math.Clamp(Math.Round(b / n), 0, 255);
                dst[d + 1] = (byte)Math.Clamp(Math.Round(g / n), 0, 255);
                dst[d + 2] = (byte)Math.Clamp(Math.Round(r / n), 0, 255);
                dst[d + 3] = (byte)Math.Clamp(Math.Round(a / n), 0, 255);
            }
        }
        return dst;
    }

    /// <summary>Crops away fully transparent border rows/columns (alpha &lt;= 8). Returns the input if nothing is opaque.</summary>
    public static byte[] CropToOpaque(byte[] bgra, int w, int h, out int nw, out int nh)
    {
        int x0 = w, y0 = h, x1 = -1, y1 = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (bgra[(y * w + x) * 4 + 3] > 8)
                {
                    if (x < x0) x0 = x;
                    if (x > x1) x1 = x;
                    if (y < y0) y0 = y;
                    if (y > y1) y1 = y;
                }
        if (x1 < 0) { nw = w; nh = h; return bgra; }
        return Crop(bgra, w, x0, y0, x1 - x0 + 1, y1 - y0 + 1, out nw, out nh);
    }

    public static byte[] Crop(byte[] bgra, int w, int x0, int y0, int cw, int ch, out int nw, out int nh)
    {
        var outp = new byte[cw * ch * 4];
        for (int y = 0; y < ch; y++)
            Buffer.BlockCopy(bgra, ((y0 + y) * w + x0) * 4, outp, y * cw * 4, cw * 4);
        nw = cw;
        nh = ch;
        return outp;
    }

    /// <summary>Scales to fill exactly nw x nh, cropping the excess (centered) instead of stretching.</summary>
    public static byte[] CoverResize(byte[] bgra, int w, int h, int nw, int nh)
    {
        double target = (double)nw / nh, aspect = (double)w / h;
        int cw = w, ch = h, cx = 0, cy = 0;
        if (aspect > target) { cw = Math.Max(1, (int)Math.Round(h * target)); cx = (w - cw) / 2; }
        else if (aspect < target) { ch = Math.Max(1, (int)Math.Round(w / target)); cy = (h - ch) / 2; }
        byte[] cropped = (cw == w && ch == h) ? bgra : Crop(bgra, w, cx, cy, cw, ch, out _, out _);
        var outp = Resize(cropped, cw, ch, nw, nh);
        for (int i = 3; i < outp.Length; i += 4) outp[i] = 255; // portraits are opaque
        return outp;
    }

    /// <summary>
    /// Builds a Character Select style portrait (head and shoulders, nw x nh, opaque) from full-body standing art
    /// with a transparent background: finds the figure, centers on the head, and composites over a dark gradient.
    /// </summary>
    public static byte[] PortraitFromStandingArt(byte[] bgra, int w, int h, int nw, int nh)
    {
        int x0 = w, y0 = h, x1 = -1, y1 = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (bgra[(y * w + x) * 4 + 3] > 8)
                {
                    if (x < x0) x0 = x;
                    if (x > x1) x1 = x;
                    if (y < y0) y0 = y;
                    if (y > y1) y1 = y;
                }
        if (x1 < 0) return CoverResize(bgra, w, h, nw, nh);
        int bh = y1 - y0 + 1;

        // Head center = centroid of the figure's top 18%.
        long sum = 0, n = 0;
        int headRows = Math.Max(1, (int)(bh * 0.18));
        for (int y = y0; y < y0 + headRows; y++)
            for (int x = 0; x < w; x++)
                if (bgra[(y * w + x) * 4 + 3] > 8) { sum += x; n++; }
        int cx = n > 0 ? (int)(sum / n) : (x0 + x1) / 2;

        double aspect = (double)nw / nh;
        int cw = Math.Min(w, Math.Max(16, (int)Math.Round(bh * 0.55)));
        int ch = Math.Min(h, Math.Max(16, (int)Math.Round(cw / aspect)));
        cw = Math.Min(cw, (int)Math.Round(ch * aspect));
        int left = Math.Clamp(cx - cw / 2, 0, w - cw);
        int top = Math.Clamp(y0 - (int)(ch * 0.04), 0, h - ch);
        byte[] crop = Crop(bgra, w, left, top, cw, ch, out _, out _);

        // Composite over a dark vertical gradient (portrait tiles are opaque).
        for (int y = 0; y < ch; y++)
        {
            double g = ch > 1 ? (double)y / (ch - 1) : 0;
            double bgB = 85 * (1 - g) + 35 * g, bgG = 45 * (1 - g) + 18 * g, bgR = 70 * (1 - g) + 25 * g;
            for (int x = 0; x < cw; x++)
            {
                int o = (y * cw + x) * 4;
                double a = crop[o + 3] / 255.0;
                crop[o] = (byte)Math.Round(crop[o] * a + bgB * (1 - a));
                crop[o + 1] = (byte)Math.Round(crop[o + 1] * a + bgG * (1 - a));
                crop[o + 2] = (byte)Math.Round(crop[o + 2] * a + bgR * (1 - a));
                crop[o + 3] = 255;
            }
        }
        return Resize(crop, cw, ch, nw, nh);
    }

    /// <summary>Loads an image file (PNG/JPG/BMP) as BGRA8.</summary>
    public static byte[] LoadImageBgra(string path, out int width, out int height)
    {
        using var fs = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource frame = decoder.Frames[0];
        if (frame.Format != PixelFormats.Bgra32) frame = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        width = frame.PixelWidth;
        height = frame.PixelHeight;
        var pixels = new byte[width * height * 4];
        frame.CopyPixels(pixels, width * 4, 0);
        return pixels;
    }

    // ------------------------------------------------------------------ BC1 / BC3
    private static void DecodeBc1(byte[] d, int o, byte[] outBlock, bool alphaFromColor)
    {
        ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o));
        ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o + 2));
        Span<int> pal = stackalloc int[16]; // 4 colors x (b,g,r,a)
        Rgb565(c0, pal.Slice(0, 4));
        Rgb565(c1, pal.Slice(4, 4));
        if (c0 > c1 || !alphaFromColor)
        {
            for (int k = 0; k < 3; k++)
            {
                pal[8 + k] = (2 * pal[k] + pal[4 + k]) / 3;
                pal[12 + k] = (pal[k] + 2 * pal[4 + k]) / 3;
            }
            pal[11] = 255;
            pal[15] = 255;
        }
        else
        {
            for (int k = 0; k < 3; k++) pal[8 + k] = (pal[k] + pal[4 + k]) / 2;
            pal[11] = 255;
            pal[12] = pal[13] = pal[14] = 0;
            pal[15] = 0;
        }
        uint idx = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o + 4));
        for (int p = 0; p < 16; p++)
        {
            int c = (int)((idx >> (2 * p)) & 3);
            outBlock[p * 4] = (byte)pal[c * 4];
            outBlock[p * 4 + 1] = (byte)pal[c * 4 + 1];
            outBlock[p * 4 + 2] = (byte)pal[c * 4 + 2];
            outBlock[p * 4 + 3] = (byte)pal[c * 4 + 3];
        }
    }

    private static void Rgb565(ushort c, Span<int> bgra)
    {
        int r = (c >> 11) & 31, g = (c >> 5) & 63, b = c & 31;
        bgra[0] = (b << 3) | (b >> 2);
        bgra[1] = (g << 2) | (g >> 4);
        bgra[2] = (r << 3) | (r >> 2);
        bgra[3] = 255;
    }

    private static void DecodeBc3(byte[] d, int o, byte[] outBlock)
    {
        DecodeBc1(d, o + 8, outBlock, alphaFromColor: false);
        int a0 = d[o], a1 = d[o + 1];
        Span<int> ap = stackalloc int[8];
        ap[0] = a0;
        ap[1] = a1;
        if (a0 > a1)
        {
            for (int k = 1; k < 7; k++) ap[k + 1] = ((7 - k) * a0 + k * a1) / 7;
        }
        else
        {
            for (int k = 1; k < 5; k++) ap[k + 1] = ((5 - k) * a0 + k * a1) / 5;
            ap[6] = 0;
            ap[7] = 255;
        }
        ulong bits = 0;
        for (int k = 0; k < 6; k++) bits |= (ulong)d[o + 2 + k] << (8 * k);
        for (int p = 0; p < 16; p++) outBlock[p * 4 + 3] = (byte)ap[(int)((bits >> (3 * p)) & 7)];
    }
}
