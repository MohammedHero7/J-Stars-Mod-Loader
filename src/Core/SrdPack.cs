using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace JStarsModLoader.Core;

/// <summary>
/// Reader/writer for J-Stars Victory VS+ (PS4) resource packs:
///   $CMP  - compressed container ($CL0 LZ, $CLH Huffman+LZ, $CH0 Huffman, $CR0 stored blocks)
///   KPTS  - "STPK" archive (header + 0x30-byte entries + aligned payloads), may be nested
///   $CFH  - SRD block stream ($TXR texture blocks with $RSI resource sub-blocks pointing into a paired .srdv)
/// Used to append extra, uniquely named textures (Add-on Stage Select previews and Character Select portraits)
/// to vanilla scene packs without touching any existing texture.
/// </summary>
public static class SrdPack
{
    // ---------------------------------------------------------------------------------------------
    // $CMP container
    // ---------------------------------------------------------------------------------------------

    public static bool IsCmp(byte[] data) =>
        data.Length >= 0x20 && data[0] == (byte)'$' && data[1] == (byte)'C' && data[2] == (byte)'M' && data[3] == (byte)'P';

    /// <summary>Returns the decompressed payload of a $CMP container, or the input unchanged if it is not compressed.</summary>
    public static byte[] Unwrap(byte[] data) => IsCmp(data) ? Decompress(data) : data;

    public static byte[] Decompress(byte[] buf)
    {
        if (!IsCmp(buf)) throw new InvalidDataException("Not a $CMP container.");
        int decSize = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(16, 4));
        var output = new MemoryStream(Math.Max(decSize, 16));
        int p = 0x20;
        while (p + 16 <= buf.Length && buf[p] == (byte)'$' && buf[p + 1] == (byte)'C')
        {
            var (block, consumed) = DecodeBlock(buf, p);
            output.Write(block, 0, block.Length);
            if (consumed <= 0) throw new InvalidDataException($"Invalid $CMP block size at 0x{p:x}.");
            p += consumed;
        }
        byte[] result = output.ToArray();
        if (result.Length < decSize)
            throw new InvalidDataException($"$CMP decompressed {result.Length} bytes, expected {decSize}.");
        if (result.Length > decSize) Array.Resize(ref result, decSize);
        return result;
    }

    /// <summary>
    /// A $CMP container made exactly <paramref name="target"/> bytes long without changing what it decompresses to: blocks that decompress
    /// to nothing ("$CL0" with an output length of 0, filled with LZ tokens that copy nothing) are put before its first block, and the
    /// container's compressed size grows by as much. Used for a stage add-on: every version of a
    /// switched entry is served at one size (the archive's row has one size), so none ends in plain zeros a reader would take for a block.
    /// </summary>
    public static byte[] PadCmpTo(byte[] raw, long target)
    {
        // The game decompresses a large pack in place (the compressed bytes at the end of the output buffer, the output written from its
        // start): the compressed data that is left must never stand closer to the end than the output that is left (the disc's files have no
        // excess at any block). Bytes added at the end move every block towards the output and broke a stage (2026-12-11), so the padding
        // goes first, right after the container's header: blocks that decompress to nothing, read (and passed) before any output is written.
        if (raw.Length == target) return raw;
        if (!IsCmp(raw)) throw new InvalidDataException("not a $CMP container");
        if (raw.Length > target) throw new InvalidDataException("the container is larger than the size asked for");
        long d = target - raw.Length;
        var ms = new MemoryStream((int)target);
        ms.Write(raw, 0, 0x20);
        if (d < 16)
        {
            // too little room for a block: the first LZ block grows by d LZ tokens that copy nothing (inserted at the end of its tokens)
            int p = 0x20;
            while (p + 16 <= raw.Length && raw[p] == (byte)'$' && raw[p + 1] == (byte)'C' && raw[p + 2] != (byte)'L')
                p += (int)BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(p + 8));
            if (p + 16 > raw.Length || raw[p + 2] != (byte)'L' || raw[p + 3] != (byte)'0') throw new InvalidDataException("no LZ block to pad by " + d + " B");
            int bl = (int)BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(p + 8));
            ms.Write(raw, 0x20, p + bl - 0x20);
            ms.Write(new byte[d]);
            ms.Write(raw, p + bl, raw.Length - (p + bl));
            var o = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(o.AsSpan(p + 8), (uint)(bl + d));
            FixCmpSizes(o, d);
            return o;
        }
        uint maxBlk = raw.Length >= 28 ? BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(24)) : 0;
        long cap = maxBlk >= 0x100 ? Math.Min(maxBlk, 0x3c10u) : 0x3c10;
        long left = d;
        var hdr = new byte[16];
        Encoding.ASCII.GetBytes("$CL0").CopyTo(hdr, 0);
        while (left > 0)
        {
            long blk = left <= cap ? left : (left - cap < 16 ? left - 16 : cap);
            BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(4), 0);
            BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(8), (uint)blk);
            ms.Write(hdr);
            ms.Write(new byte[blk - 16]);
            left -= blk;
        }
        ms.Write(raw, 0x20, raw.Length - 0x20);
        var outp = ms.ToArray();
        FixCmpSizes(outp, d);
        return outp;
    }

    private static void FixCmpSizes(byte[] o, long d)
    {
        BinaryPrimitives.WriteUInt32BigEndian(o.AsSpan(4), BinaryPrimitives.ReadUInt32BigEndian(o.AsSpan(4)) + (uint)d);
        BinaryPrimitives.WriteUInt32BigEndian(o.AsSpan(20), BinaryPrimitives.ReadUInt32BigEndian(o.AsSpan(20)) + (uint)d);
    }

    /// <summary>Decodes only the first block of a $CMP container (enough to read the payload's magic).</summary>
    public static byte[] DecompressFirstBlock(byte[] buf)
    {
        if (!IsCmp(buf) || buf.Length < 0x30) throw new InvalidDataException("Not a $CMP container.");
        return DecodeBlock(buf, 0x20).Data;
    }

    private static (byte[] Data, int Consumed) DecodeBlock(byte[] buf, int p)
    {
        string tag = Encoding.ASCII.GetString(buf, p, 4);
        uint a = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(p + 4, 4));
        uint b = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(p + 8, 4));
        switch (tag)
        {
            case "$CL0":
                return (Lz(buf, p + 16, p + (int)b, (int)a), (int)b);
            case "$CLH":
            {
                byte[] inner = Huffman(buf, p + 16);
                if (inner.Length < 16 || inner[0] != (byte)'$' || inner[1] != (byte)'C' || inner[2] != (byte)'L' || inner[3] != (byte)'0')
                    throw new InvalidDataException("$CLH block does not wrap a $CL0 stream.");
                return (Lz(inner, 16, inner.Length, (int)a), (int)b);
            }
            case "$CR0":
                return (buf.AsSpan(p + 16, (int)b - 16).ToArray(), (int)b);
            case "$CH0":
            {
                uint nrec = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(p + 12, 4));
                if (nrec == 1)
                {
                    var fill = new byte[a];
                    Array.Fill(fill, buf[p + 16 + 3]);
                    return (fill, (int)b);
                }
                return (Huffman(buf, p), (int)b);
            }
            default:
                throw new InvalidDataException($"Unknown $CMP block '{tag}' at 0x{p:x}.");
        }
    }

    private static byte[] Lz(byte[] src, int start, int end, int expected)
    {
        var o = new byte[expected];
        int n = 0, i = start;
        while (i < end)
        {
            int t = src[i];
            if ((t & 1) == 0)
            {
                int c = t >> 1;
                if (n + c > expected) throw new InvalidDataException("LZ literal overrun.");
                Buffer.BlockCopy(src, i + 1, o, n, c);
                n += c;
                i += 1 + c;
            }
            else
            {
                int len = (t >> 1) & 0x1f;
                int dist = ((t >> 6) << 8) | src[i + 1];
                i += 2;
                if (dist <= 0 || dist > n || n + len > expected) throw new InvalidDataException("LZ match out of range.");
                for (int k = 0; k < len; k++, n++) o[n] = o[n - dist];
            }
        }
        if (n != expected) throw new InvalidDataException($"LZ produced {n} bytes, expected {expected}.");
        return o;
    }

    private static byte[] Huffman(byte[] buf, int p)
    {
        // buf[p:] = '$CH0', outSize, compSize, nrec, nrec*4 table, MSB-first bitstream
        int outSize = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(p + 4, 4));
        int comp = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(p + 8, 4));
        int nrec = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(p + 12, 4));
        int t = p + 16;
        var table = new Dictionary<long, byte>(nrec);
        for (int i = 0; i < nrec; i++)
        {
            int r = t + 4 * i;
            long code = buf[r] | (buf[r + 1] << 8);
            long len = buf[r + 2] >> 3;
            table[(len << 32) | code] = buf[r + 3];
        }
        int s = t + 4 * nrec;
        int end = p + comp;
        var o = new byte[outSize];
        int n = 0;
        long cur = 0, ln = 0;
        for (int q = s; q < end; q++)
        {
            int by = buf[q];
            for (int k = 7; k >= 0; k--)
            {
                cur = (cur << 1) | (uint)((by >> k) & 1);
                ln++;
                if (table.TryGetValue((ln << 32) | cur, out byte v))
                {
                    o[n++] = v;
                    cur = 0;
                    ln = 0;
                    if (n == outSize) return o;
                }
                if (ln > 32) throw new InvalidDataException("Huffman code too long.");
            }
        }
        throw new InvalidDataException("Huffman stream underrun.");
    }

    /// <summary>Wraps data in a $CMP container using stored ($CR0) blocks (accepted by the game loader).</summary>
    public static byte[] WrapStored(byte[] data)
    {
        const int BL = 0x3c00;
        var body = new MemoryStream();
        Span<byte> hdr = stackalloc byte[16];
        for (int i = 0; i < data.Length; i += BL)
        {
            int len = Math.Min(BL, data.Length - i);
            Encoding.ASCII.GetBytes("$CR0").CopyTo(hdr);
            BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(4), BL);
            BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(8), BL + 16);
            BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(12), 0);
            body.Write(hdr);
            body.Write(data, i, len);
            if (len < BL) body.Write(new byte[BL - len]);
        }
        uint comp = (uint)(body.Length + 0x20 - 0x14);
        var outp = new byte[0x20 + body.Length];
        Encoding.ASCII.GetBytes("$CMP").CopyTo(outp, 0);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(4), comp);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(12), 0);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(16), (uint)data.Length);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(20), comp);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(24), 0x3c10);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(28), 0xf0000);
        body.ToArray().CopyTo(outp, 0x20);
        return outp;
    }

    /// <summary>
    /// Compresses data into a $CMP container of independent 0x3c00-byte $CL0 (LZ) blocks, falling back to
    /// stored $CR0 for a full block that does not shrink. The game reads packs into fixed-size buffers sized
    /// for the vanilla files, so merged packs must stay compressed (stored/padded output overflowed them).
    /// </summary>
    public static byte[] Compress(byte[] data)
    {
        const int BL = 0x3c00;
        var body = new MemoryStream(data.Length / 2 + 64);
        int maxBlock = 0;
        for (int i = 0; i < data.Length; i += BL)
        {
            int len = Math.Min(BL, data.Length - i);
            byte[] lz = LzCompress(data, i, len);
            byte[] hdr = new byte[16];
            if (lz.Length >= len && len == BL)
            {
                Encoding.ASCII.GetBytes("$CR0").CopyTo(hdr, 0);
                BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(4), (uint)len);
                BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(8), (uint)(len + 16));
                body.Write(hdr);
                body.Write(data, i, len);
                maxBlock = Math.Max(maxBlock, len + 16);
            }
            else
            {
                Encoding.ASCII.GetBytes("$CL0").CopyTo(hdr, 0);
                BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(4), (uint)len);
                BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(8), (uint)(lz.Length + 16));
                body.Write(hdr);
                body.Write(lz);
                maxBlock = Math.Max(maxBlock, lz.Length + 16);
            }
        }
        uint comp = (uint)(body.Length + 0x20 - 0x14);
        var outp = new byte[0x20 + body.Length];
        Encoding.ASCII.GetBytes("$CMP").CopyTo(outp, 0);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(4), comp);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(16), (uint)data.Length);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(20), comp);
        if (data.Length > BL)
        {
            BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(24), (uint)maxBlock);
            BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(28), 0xf0000);
        }
        body.ToArray().CopyTo(outp, 0x20);
        return outp;
    }

    // $CL0 token format: even byte t -> (t>>1) literals follow (max 127);
    // odd byte t + next byte b -> copy (t>>1)&0x1f bytes from distance ((t>>6)<<8)|b (max 1023).
    private static byte[] LzCompress(byte[] src, int start, int len)
    {
        const int MaxDist = 0x3ff, MaxLen = 31, MinLen = 3, MaxLit = 127, HashSize = 1 << 12, MaxChain = 48;
        var outp = new MemoryStream(len + len / 64 + 16);
        var head = new int[HashSize];
        Array.Fill(head, -1);
        var prev = new int[len];
        int end = start + len;
        int litStart = 0, litCount = 0;

        void FlushLiterals()
        {
            while (litCount > 0)
            {
                int c = Math.Min(litCount, MaxLit);
                outp.WriteByte((byte)(c << 1));
                outp.Write(src, start + litStart, c);
                litStart += c;
                litCount -= c;
            }
        }
        int Hash(int pos) => ((src[pos] << 8) ^ (src[pos + 1] << 4) ^ src[pos + 2]) & (HashSize - 1);
        void Insert(int rel)
        {
            if (start + rel + 2 >= end) return;
            int h = Hash(start + rel);
            prev[rel] = head[h];
            head[h] = rel;
        }

        int r = 0;
        while (r < len)
        {
            int bestLen = 0, bestDist = 0;
            if (start + r + 2 < end)
            {
                int cand = head[Hash(start + r)];
                int chain = 0;
                int limit = Math.Min(MaxLen, len - r);
                while (cand >= 0 && r - cand <= MaxDist && chain++ < MaxChain)
                {
                    int l = 0;
                    while (l < limit && src[start + cand + l] == src[start + r + l]) l++;
                    if (l > bestLen) { bestLen = l; bestDist = r - cand; if (l == limit) break; }
                    cand = prev[cand];
                }
            }
            if (bestLen >= MinLen)
            {
                if (litCount == 0) litStart = r;
                FlushLiterals();
                outp.WriteByte((byte)(1 | (bestLen << 1) | ((bestDist >> 8) << 6)));
                outp.WriteByte((byte)(bestDist & 0xff));
                for (int k = 0; k < bestLen; k++) Insert(r + k);
                r += bestLen;
                litStart = r;
            }
            else
            {
                if (litCount == 0) litStart = r;
                litCount++;
                Insert(r);
                r++;
            }
        }
        FlushLiterals();
        return outp.ToArray();
    }

    // ---------------------------------------------------------------------------------------------
    // KPTS ("STPK") archive
    // ---------------------------------------------------------------------------------------------

    public sealed class StpkEntry
    {
        public required byte[] RawHeader { get; init; } // original 0x30-byte entry (offset/size rewritten on save)
        public required string Name { get; init; }
        public required byte[] Data { get; set; }
    }

    public sealed class Stpk
    {
        public required byte[] Header { get; init; } // first 0x10 bytes
        public required List<StpkEntry> Entries { get; init; }
        public required int FirstOffset { get; init; }
        public int Align => (int)BinaryPrimitives.ReadUInt32LittleEndian(Header.AsSpan(12, 4));

        public int IndexOf(Func<string, bool> predicate)
        {
            for (int i = 0; i < Entries.Count; i++)
                if (predicate(Entries[i].Name)) return i;
            return -1;
        }
    }

    public static bool IsStpk(byte[] data) =>
        data.Length >= 0x10 && data[0] == (byte)'K' && data[1] == (byte)'P' && data[2] == (byte)'T' && data[3] == (byte)'S';

    public static Stpk ParseStpk(byte[] d)
    {
        if (!IsStpk(d)) throw new InvalidDataException("Not a KPTS (STPK) archive.");
        int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(8, 4));
        if (count < 0 || 0x10 + 0x30L * count > d.Length) throw new InvalidDataException("Corrupt STPK entry count.");
        var entries = new List<StpkEntry>(count);
        int first = int.MaxValue;
        for (int k = 0; k < count; k++)
        {
            int o = 0x10 + 0x30 * k;
            int off = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o, 4));
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o + 4, 4));
            if (off < 0 || size < 0 || (long)off + size > d.Length) throw new InvalidDataException("Corrupt STPK entry bounds.");
            int z = Array.IndexOf(d, (byte)0, o + 16, 32);
            int nameLen = z >= 0 ? z - (o + 16) : 32;
            string name = Encoding.ASCII.GetString(d, o + 16, nameLen);
            entries.Add(new StpkEntry
            {
                RawHeader = d.AsSpan(o, 0x30).ToArray(),
                Name = name,
                Data = d.AsSpan(off, size).ToArray(),
            });
            if (k == 0) first = off;
        }
        if (first == int.MaxValue) first = AlignUp(0x10 + 0x30 * count, 0x10);
        return new Stpk { Header = d.AsSpan(0, 0x10).ToArray(), Entries = entries, FirstOffset = first };
    }

    public static byte[] WriteStpk(Stpk pk)
    {
        int count = pk.Entries.Count;
        int align = pk.Align >= 0x10 ? pk.Align : 0x10;
        int first = Math.Max(pk.FirstOffset, AlignUp(0x10 + 0x30 * count, 0x10));
        var outp = new MemoryStream();
        var table = new byte[0x10 + 0x30 * count];
        Buffer.BlockCopy(pk.Header, 0, table, 0, 0x10);
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(8), (uint)count);
        outp.Write(table);
        PadTo(outp, first);
        long off = first;
        for (int k = 0; k < count; k++)
        {
            var e = pk.Entries[k];
            PadTo(outp, off);
            var hdr = (byte[])e.RawHeader.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0), (uint)off);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4), (uint)e.Data.Length);
            Buffer.BlockCopy(hdr, 0, table, 0x10 + 0x30 * k, 0x30);
            outp.Write(e.Data);
            if (e.Data.Length > 0) off = AlignUp(off + e.Data.Length, align);
        }
        if (align >= 0x1000) PadTo(outp, AlignUp(outp.Length, align));
        byte[] result = outp.ToArray();
        Buffer.BlockCopy(table, 0, result, 0, table.Length);
        return result;
    }

    private static void PadTo(Stream s, long target)
    {
        if (s.Length < target)
        {
            s.Position = s.Length;
            s.Write(new byte[target - s.Length]);
        }
        s.Position = s.Length;
    }

    private static long AlignUp(long x, int a) => (x + a - 1) / a * a;
    private static int AlignUp(int x, int a) => (x + a - 1) / a * a;

    // ---------------------------------------------------------------------------------------------
    // SRD block stream ($CFH / $RSF / $TXR{$RSI,$CT0} / ... / $CT0)
    // ---------------------------------------------------------------------------------------------

    private readonly record struct Block(int Pos, string Tag, int DataLen, int SubLen)
    {
        public int DataStart => Pos + 16;
        public int SubStart => Pos + 16 + AlignUp(DataLen, 16);
        public int End => SubStart + AlignUp(SubLen, 16);
    }

    private static List<Block> Blocks(byte[] d, int start, int end)
    {
        var list = new List<Block>();
        int p = start;
        while (p + 16 <= end && d[p] == (byte)'$')
        {
            string tag = Encoding.ASCII.GetString(d, p, 4);
            int ln = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p + 4, 4));
            int sub = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p + 8, 4));
            var b = new Block(p, tag, ln, sub);
            if (b.End > end || ln < 0 || sub < 0) throw new InvalidDataException($"Corrupt SRD block '{tag}' at 0x{p:x}.");
            list.Add(b);
            p = b.End;
        }
        return list;
    }

    public static bool IsSrd(byte[] d) =>
        d.Length >= 16 && d[0] == (byte)'$' && d[1] == (byte)'C' && d[2] == (byte)'F' && d[3] == (byte)'H';

    /// <summary>Texture names defined by $TXR/$RSI blocks of an SRD.</summary>
    public static List<string> TextureNames(byte[] srd)
    {
        var names = new List<string>();
        foreach (var b in Blocks(srd, 0, srd.Length))
        {
            if (b.Tag != "$TXR") continue;
            var rsi = FirstRsi(srd, b);
            if (rsi is { } r) names.Add(RsiName(srd, r));
        }
        return names;
    }

    private static Block? FirstRsi(byte[] srd, Block txr)
    {
        foreach (var s in Blocks(srd, txr.SubStart, txr.SubStart + txr.SubLen))
            if (s.Tag == "$RSI") return s;
        return null;
    }

    private static string RsiName(byte[] srd, Block rsi)
    {
        int nameOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(srd.AsSpan(rsi.DataStart + 12, 4));
        int start = rsi.DataStart + nameOff;
        int end = rsi.DataStart + rsi.DataLen;
        if (nameOff <= 0 || start >= end) return "";
        int z = Array.IndexOf(srd, (byte)0, start, end - start);
        return Encoding.ASCII.GetString(srd, start, (z < 0 ? end : z) - start);
    }

    /// <summary>Returns a copy of the SRD with every $TXR block removed ($CFH/$RSF/... and the $CT0 terminator kept).</summary>
    public static byte[] StripTextures(byte[] srd)
    {
        var outp = new MemoryStream();
        foreach (var b in Blocks(srd, 0, srd.Length))
        {
            if (b.Tag == "$TXR") continue;
            outp.Write(srd, b.Pos, b.End - b.Pos);
        }
        return outp.ToArray();
    }

    /// <summary>$TXR header (16 bytes) and the single .srdv resource (offset, size) of a texture, or null.</summary>
    public static (byte[] Header, int Offset, int Size)? TextureResource(byte[] srd, string name)
    {
        foreach (var b in Blocks(srd, 0, srd.Length))
        {
            if (b.Tag != "$TXR") continue;
            if (FirstRsi(srd, b) is not { } r || !string.Equals(RsiName(srd, r), name, StringComparison.OrdinalIgnoreCase)) continue;
            if (srd[r.DataStart + 3] != 1 || b.DataLen < 16) return null;
            uint addr = BinaryPrimitives.ReadUInt32LittleEndian(srd.AsSpan(r.DataStart + 0x10, 4));
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(srd.AsSpan(r.DataStart + 0x14, 4));
            if ((addr & 0xF0000000u) != 0x40000000u) return null;
            return (srd.AsSpan(b.DataStart, 16).ToArray(), (int)(addr & 0x0FFFFFFFu), size);
        }
        return null;
    }

    public static bool HasTexture(byte[] srd, string name) =>
        TextureNames(srd).Exists(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Copies texture <paramref name="sourceName"/> (its $TXR header and pixel data) from a source SRD/SRDV pair
    /// and appends it to the destination pair under <paramref name="newName"/>. Existing textures are untouched.
    /// If a texture named <paramref name="newName"/> already exists in the destination it is replaced in-place by name
    /// (its old pixel data simply becomes unreferenced).
    /// </summary>
    public static (byte[] Srd, byte[] Srdv) CopyTexture(byte[] srcSrd, byte[] srcSrdv, string sourceName,
                                                        byte[] dstSrd, byte[] dstSrdv, string newName,
                                                        byte[]? rsiTemplateSrd = null)
    {
        Block? srcTxr = null;
        Block srcRsi = default;
        foreach (var b in Blocks(srcSrd, 0, srcSrd.Length))
        {
            if (b.Tag != "$TXR") continue;
            var r = FirstRsi(srcSrd, b);
            if (r is { } rr && string.Equals(RsiName(srcSrd, rr), sourceName, StringComparison.OrdinalIgnoreCase))
            {
                srcTxr = b;
                srcRsi = rr;
                break;
            }
        }
        if (srcTxr is not { } txr) throw new InvalidDataException($"Texture '{sourceName}' not found in source SRD.");

        // --- Rebuild $RSI with new name and resources relocated into the destination .srdv ---
        byte[] rsiData = srcSrd.AsSpan(srcRsi.DataStart, srcRsi.DataLen).ToArray();
        int resCount = rsiData.Length > 3 ? rsiData[3] : 0;
        int nameOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(rsiData.AsSpan(12, 4));
        if (resCount <= 0 || nameOff < 0x10 + 16 * resCount || nameOff > rsiData.Length)
            throw new InvalidDataException($"Unsupported $RSI layout for '{sourceName}'.");

        // Use the destination pack's own $RSI header conventions (resource kind byte, flags, per-resource
        // alignment word). Textures copied from a different pack type (e.g. a 256 icon pack: header 00 05 08 01)
        // are otherwise not registered by the destination's texture set and lookups for them fail.
        byte[]? template = null;
        byte[] templSrd = rsiTemplateSrd ?? dstSrd;
        foreach (var b in Blocks(templSrd, 0, templSrd.Length))
        {
            if (b.Tag != "$TXR") continue;
            if (FirstRsi(templSrd, b) is { } tr && tr.DataLen >= 0x20)
            {
                template = templSrd.AsSpan(tr.DataStart, Math.Min(tr.DataLen, 0x20)).ToArray();
                break;
            }
        }
        if (template != null)
        {
            Buffer.BlockCopy(template, 0, rsiData, 0, 3); // keep our own resource count (byte 3)
            Buffer.BlockCopy(template, 4, rsiData, 4, 8);
            for (int i = 0; i < resCount; i++)
                Buffer.BlockCopy(template, 0x18, rsiData, 0x10 + 16 * i + 8, 8);
        }

        var newSrdv = new MemoryStream();
        newSrdv.Write(dstSrdv);
        for (int i = 0; i < resCount; i++)
        {
            int ro = 0x10 + 16 * i;
            uint addr = BinaryPrimitives.ReadUInt32LittleEndian(rsiData.AsSpan(ro, 4));
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(rsiData.AsSpan(ro + 4, 4));
            uint flags = addr & 0xF0000000u;
            if (flags != 0x40000000u)
                throw new InvalidDataException($"Texture '{sourceName}' resource {i} is not stored in the .srdv (addr=0x{addr:x8}).");
            int srcOff = (int)(addr & 0x0FFFFFFFu);
            if (srcOff < 0 || size < 0 || (long)srcOff + size > srcSrdv.Length)
                throw new InvalidDataException($"Texture '{sourceName}' resource {i} lies outside the source .srdv.");
            long dstOff = AlignUp(newSrdv.Length, 0x1000);
            PadTo(newSrdv, dstOff);
            newSrdv.Write(srcSrdv, srcOff, size);
            if (dstOff > 0x0FFFFFFF) throw new InvalidDataException("Destination .srdv grew too large.");
            BinaryPrimitives.WriteUInt32LittleEndian(rsiData.AsSpan(ro, 4), flags | (uint)dstOff);
        }
        PadTo(newSrdv, AlignUp(newSrdv.Length, 0x100));

        byte[] nameBytes = Encoding.ASCII.GetBytes(newName);
        int newRsiLen = nameOff + nameBytes.Length + 1;
        var newRsiData = new byte[newRsiLen];
        Buffer.BlockCopy(rsiData, 0, newRsiData, 0, nameOff);
        Buffer.BlockCopy(nameBytes, 0, newRsiData, nameOff, nameBytes.Length);

        var rsiBlock = new MemoryStream();
        rsiBlock.Write(BlockHeader("$RSI", newRsiLen, 0, ReadBlockUnk(srcSrd, srcRsi.Pos)));
        rsiBlock.Write(newRsiData);
        PadTo(rsiBlock, 16 + AlignUp(newRsiLen, 16));

        // Remaining TXR sub-blocks after the $RSI (normally a single $CT0 terminator) are copied verbatim.
        var subs = new MemoryStream();
        subs.Write(rsiBlock.ToArray());
        foreach (var s in Blocks(srcSrd, txr.SubStart, txr.SubStart + txr.SubLen))
        {
            if (s.Pos == srcRsi.Pos) continue;
            subs.Write(srcSrd, s.Pos, s.End - s.Pos);
        }
        byte[] subBytes = subs.ToArray();

        var txrBlock = new MemoryStream();
        txrBlock.Write(BlockHeader("$TXR", txr.DataLen, subBytes.Length, ReadBlockUnk(srcSrd, txr.Pos)));
        txrBlock.Write(srcSrd, txr.DataStart, AlignUp(txr.DataLen, 16));
        txrBlock.Write(subBytes);
        byte[] newTxr = txrBlock.ToArray();

        // --- Splice into destination SRD: replace same-named texture, else insert before trailing $CT0 ---
        var dstBlocks = Blocks(dstSrd, 0, dstSrd.Length);
        int insertAt = dstSrd.Length, removeEnd = dstSrd.Length;
        bool replaced = false;
        foreach (var b in dstBlocks)
        {
            if (b.Tag != "$TXR") continue;
            var r = FirstRsi(dstSrd, b);
            if (r is { } rr && string.Equals(RsiName(dstSrd, rr), newName, StringComparison.OrdinalIgnoreCase))
            {
                insertAt = b.Pos;
                removeEnd = b.End;
                replaced = true;
                break;
            }
        }
        if (!replaced)
        {
            if (dstBlocks.Count > 0 && dstBlocks[^1].Tag == "$CT0")
                insertAt = removeEnd = dstBlocks[^1].Pos;
            else if (dstBlocks.Count > 0)
                insertAt = removeEnd = dstBlocks[^1].End;
        }

        var outSrd = new MemoryStream();
        outSrd.Write(dstSrd, 0, insertAt);
        outSrd.Write(newTxr);
        outSrd.Write(dstSrd, removeEnd, dstSrd.Length - removeEnd);
        return (outSrd.ToArray(), newSrdv.ToArray());
    }

    private static uint ReadBlockUnk(byte[] d, int pos) => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(pos + 12, 4));

    private static byte[] BlockHeader(string tag, int len, int sub, uint unk)
    {
        var h = new byte[16];
        Encoding.ASCII.GetBytes(tag).CopyTo(h, 0);
        BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(4), (uint)len);
        BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(8), (uint)sub);
        BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(12), unk);
        return h;
    }

    // ---------------------------------------------------------------------------------------------
    // Pack-pair helpers (_m.pak = SRD metadata, _v.pak = SRDV texture data, possibly nested STPKs)
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// A located SRD inside an _m pack together with its parallel SRDV inside the matching _v pack.
    /// Path = entry indices from the outer STPK down to the SRD/SRDV payload (same indices in both packs).
    /// </summary>
    public sealed record SrdLocation(int[] Path, byte[] Srd, byte[] Srdv);

    /// <summary>Finds the SRD (and its SRDV) containing a texture named <paramref name="textureName"/>.</summary>
    public static SrdLocation? FindTexture(byte[] mPack, byte[] vPack, string textureName)
    {
        byte[] m = Unwrap(mPack);
        byte[] v = Unwrap(vPack);
        return FindIn(m, v, textureName, new List<int>());
    }

    private static SrdLocation? FindIn(byte[] m, byte[] v, string textureName, List<int> path)
    {
        if (IsSrd(m))
        {
            return HasTexture(m, textureName) ? new SrdLocation(path.ToArray(), m, v) : null;
        }
        if (!IsStpk(m) || !IsStpk(v)) return null;
        var pm = ParseStpk(m);
        var pv = ParseStpk(v);
        if (pm.Entries.Count != pv.Entries.Count) return null;
        for (int i = 0; i < pm.Entries.Count; i++)
        {
            path.Add(i);
            var hit = FindIn(Unwrap(pm.Entries[i].Data), Unwrap(pv.Entries[i].Data), textureName, path);
            path.RemoveAt(path.Count - 1);
            if (hit != null) return hit;
        }
        return null;
    }

    /// <summary>Replaces the SRD/SRDV at <paramref name="path"/> inside the _m/_v packs and re-serializes them.</summary>
    public static (byte[] MPack, byte[] VPack) ReplaceAt(byte[] mPack, byte[] vPack, int[] path, byte[] newSrd, byte[] newSrdv)
    {
        return (Rebuild(mPack, path, 0, newSrd), Rebuild(vPack, path, 0, newSrdv));
    }

    private static byte[] Rebuild(byte[] container, int[] path, int depth, byte[] leaf)
    {
        bool wasCmp = IsCmp(container);
        byte[] raw = Unwrap(container);
        byte[] result;
        if (depth == path.Length)
        {
            result = leaf;
        }
        else
        {
            var pk = ParseStpk(raw);
            var e = pk.Entries[path[depth]];
            e.Data = Rebuild(e.Data, path, depth + 1, leaf);
            result = WriteStpk(pk);
        }
        return wasCmp ? Compress(result) : result;
    }
}
