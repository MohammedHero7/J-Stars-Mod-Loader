using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace JStarsModLoader.Core;

/// <summary>
/// Converts PS4 model geometry (an "_m" pack's model .srd and the "_i" pack's .srdi) to the PS3 format, using the PS3 disc's own .srd as
/// the template. Measured on vanilla Goku (both models, 46 meshes) by converting the PS4 files and comparing with the PS3 ones:
///   * A mesh is a $VTX block (+ $RSI child naming its vertex and index buffer in the .srdi). The vertex buffer is split in streams
///     (list at u16 @0x12: u32 offset, u8 stride): stream 0 position/normal/tangent/... as float4, stream 1 bone weights (float4) and bone
///     indices (u32 x4), stream 2 UV sets: float2 on PS3, half2 on PS4. Attribute records start at 0x20 (8 bytes: semantic, set, ...,
///     u16 name offset, u8 offset, u8 stream; count = byte 6 - 1), position is implicit at offset 0 of stream 0.
///   * PS4 may carry extra attribute sets (Goku's hair: two more float4); the PS3 attribute is the last PS4 one of the same semantic.
///   * The mesh's bone list (count = byte 0x18, u16 name offsets at u16 @0x16) is what the bone indices index; the PS4 order is kept and a
///     name the PS3 mesh lacks is appended to its strings (the PS3 skeleton has every bone).
///   * Index buffers are the same u16 values; the .srdi is vertex buffer then index buffer per mesh, each 16-aligned.
/// With those rules the converted vanilla files equal the PS3 disc's: the .srd byte for byte, the .srdi except UVs within half precision.
/// $MAT parameter changes (colour tints) are carried over by finding the vanilla values in the PS3 material; any other changed block is
/// refused, so a converted model never mixes in data this converter does not understand.
/// </summary>
public static class Ps3ModelConvert
{
    /// <summary>Largest bone list of a stock fighter mesh (the skinning work of the game is known to take it).</summary>
    private const int MaxBones = 59;

    // ------------------------------------------------------------------------------------------------
    // SRD block tree (headers big-endian on both platforms)
    // ------------------------------------------------------------------------------------------------

    public sealed class Block
    {
        public required string Tag { get; init; }
        public required byte[] Data { get; set; }
        public required uint Unk { get; init; }
        public List<Block> Children { get; } = new();
    }

    public static List<Block> Parse(byte[] d) => Parse(d, 0, d.Length);

    private static List<Block> Parse(byte[] d, int start, int end)
    {
        var list = new List<Block>();
        int p = start;
        while (p + 16 <= end && d[p] == '$')
        {
            string tag = Encoding.ASCII.GetString(d, p, 4);
            int dl = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p + 4));
            int sl = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p + 8));
            uint unk = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p + 12));
            int ds = p + 16, ss = ds + ((dl + 15) & ~15);
            if (dl < 0 || sl < 0 || ss + (long)sl > end) throw new InvalidDataException($"bad SRD block {tag} at 0x{p:x}");
            var b = new Block { Tag = tag, Data = d.AsSpan(ds, dl).ToArray(), Unk = unk };
            if (sl > 0) b.Children.AddRange(Parse(d, ss, ss + sl));
            list.Add(b);
            p = ss + ((sl + 15) & ~15);
        }
        return list;
    }

    public static byte[] Write(List<Block> blocks)
    {
        var ms = new MemoryStream();
        foreach (var b in blocks) WriteBlock(ms, b);
        return ms.ToArray();
    }

    private static void WriteBlock(MemoryStream ms, Block b)
    {
        byte[] sub = b.Children.Count > 0 ? Write(b.Children) : Array.Empty<byte>();
        Span<byte> h = stackalloc byte[16];
        Encoding.ASCII.GetBytes(b.Tag).CopyTo(h);
        BinaryPrimitives.WriteUInt32BigEndian(h.Slice(4), (uint)b.Data.Length);
        BinaryPrimitives.WriteUInt32BigEndian(h.Slice(8), (uint)sub.Length);
        BinaryPrimitives.WriteUInt32BigEndian(h.Slice(12), b.Unk);
        ms.Write(h);
        ms.Write(b.Data);
        Pad16(ms);
        ms.Write(sub);
        Pad16(ms);
    }

    private static void Pad16(MemoryStream ms) { while (ms.Length % 16 != 0) ms.WriteByte(0); }

    // ------------------------------------------------------------------------------------------------
    // STPK pack writer (PS3, big-endian)
    // ------------------------------------------------------------------------------------------------

    /// <summary>Rewrites a PS3 pack with some entries' bytes replaced (by name); offsets follow the pack's own alignment.</summary>
    public static byte[] RebuildPs3Pack(byte[] ps3Pack, IReadOnlyDictionary<string, byte[]> replace)
    {
        var pk = Ps3Convert.ParsePack(ps3Pack) ?? throw new InvalidDataException("not a pack");
        if (!pk.BigEndian) throw new InvalidDataException("not a PS3 pack");
        uint align = BinaryPrimitives.ReadUInt32BigEndian(ps3Pack.AsSpan(12));
        if (align == 0) align = 0x10;
        int count = pk.Entries.Count;
        long pos = AlignUp(0x10 + 0x30L * count, align);
        var datas = pk.Entries.Select(e => replace.TryGetValue(e.Name, out var r) ? r : pk.Bytes(e)).ToList();
        var offsets = new long[count];
        long vanillaEnd = AlignUp(0x10 + 0x30L * count, align);
        foreach (var e in pk.Entries) if (e.Size > 0) vanillaEnd = Math.Max(vanillaEnd, AlignUp(e.Offset + (long)e.Size, align));
        long tail = Math.Max(0, ps3Pack.Length - vanillaEnd);   // the vanilla packs carry zero padding after the last entry: kept as long
        for (int i = 0; i < count; i++)
        {
            offsets[i] = pos;
            if (datas[i].Length > 0) pos = AlignUp(pos + datas[i].Length, align);
        }
        var outp = new byte[pos + tail];
        Array.Copy(ps3Pack, outp, 0x10);
        for (int i = 0; i < count; i++)
        {
            int o = 0x10 + 0x30 * i;
            Array.Copy(ps3Pack, o, outp, o, 0x30);   // keeps the name and the two unknown words
            BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(o), (uint)offsets[i]);
            BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(o + 4), (uint)datas[i].Length);
            datas[i].CopyTo(outp, offsets[i]);
        }
        return outp;
    }

    /// <summary>
    /// A PS3 pack with entries added after its own (name, bytes; the two unknown words copied from the last entry). The game looks rows up by
    /// index, so the new rows get the indexes count, count + 1, ...
    /// </summary>
    public static byte[] AppendPs3Pack(byte[] ps3Pack, IReadOnlyList<(string Name, byte[] Data)> add)
    {
        var pk = Ps3Convert.ParsePack(ps3Pack) ?? throw new InvalidDataException("not a pack");
        if (!pk.BigEndian) throw new InvalidDataException("not a PS3 pack");
        if (add.Count == 0) return ps3Pack;
        uint align = BinaryPrimitives.ReadUInt32BigEndian(ps3Pack.AsSpan(12));
        if (align == 0) align = 0x10;
        int old = pk.Entries.Count, count = old + add.Count;
        var datas = pk.Entries.Select(e => pk.Bytes(e)).Concat(add.Select(a => a.Data)).ToList();
        long pos = AlignUp(0x10 + 0x30L * count, align);
        var offsets = new long[count];
        for (int i = 0; i < count; i++)
        {
            offsets[i] = pos;
            if (datas[i].Length > 0) pos = AlignUp(pos + datas[i].Length, align);
        }
        var outp = new byte[pos];
        Array.Copy(ps3Pack, outp, 0x10);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(8), (uint)count);
        for (int i = 0; i < count; i++)
        {
            int o = 0x10 + 0x30 * i;
            if (i < old) Array.Copy(ps3Pack, o, outp, o, 0x30);
            else
            {
                if (old > 0) Array.Copy(ps3Pack, 0x10 + 0x30 * (old - 1) + 8, outp, o + 8, 8);   // the two unknown words, as the last row's
                var name = Encoding.ASCII.GetBytes(add[i - old].Name);
                if (name.Length > 31) throw new InvalidDataException($"pack entry name '{add[i - old].Name}' is longer than 31 characters");
                Array.Clear(outp, o + 16, 32);
                name.CopyTo(outp, o + 16);
            }
            BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(o), (uint)offsets[i]);
            BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(o + 4), (uint)datas[i].Length);
            datas[i].CopyTo(outp, offsets[i]);
        }
        return outp;
    }

    private static long AlignUp(long v, long a) => (v + a - 1) / a * a;

    // ------------------------------------------------------------------------------------------------
    // Meshes
    // ------------------------------------------------------------------------------------------------

    private readonly record struct Stream(uint Offset, int Stride);
    private readonly record struct Attr(int Semantic, int Stream, int Offset, int Size);

    private static ushort U16(byte[] d, int o, bool be) => be ? BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(o)) : BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o));
    private static uint U32(byte[] d, int o, bool be) => be ? BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(o)) : BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o));

    private static List<Stream> Streams(byte[] v, bool be)
    {
        int n = v[0x0f], lo = U16(v, 0x12, be);
        var s = new List<Stream>(n);
        for (int i = 0; i < n; i++) s.Add(new Stream(U32(v, lo + 8 * i, be), v[lo + 8 * i + 4]));
        return s;
    }

    private static List<Attr> Attrs(byte[] v, List<Stream> st)
    {
        int nrec = v[6] - 1;
        var recs = new List<(int Sem, int Stream, int Off)> { (0, 0, 0) };
        for (int i = 0; i < nrec; i++) recs.Add((v[0x20 + 8 * i], v[0x20 + 8 * i + 7], v[0x20 + 8 * i + 6]));
        var outp = new List<Attr>();
        foreach (var (sem, si, off) in recs)
        {
            if (si >= st.Count) throw new InvalidDataException($"attribute {sem} names stream {si}, the mesh has {st.Count}");
            int end = recs.Where(r => r.Stream == si && r.Off > off).Select(r => r.Off).DefaultIfEmpty(st[si].Stride).Min();
            outp.Add(new Attr(sem, si, off, end - off));
        }
        return outp;
    }

    private static List<string> BoneNames(byte[] v, bool be)
    {
        int cnt = v[0x18], lo = U16(v, 0x16, be);
        var names = new List<string>(cnt);
        for (int i = 0; i < cnt; i++)
        {
            int o = U16(v, lo + 2 * i, be);
            int z = Array.IndexOf(v, (byte)0, o);
            names.Add(Encoding.ASCII.GetString(v, o, (z < 0 ? v.Length : z) - o));
        }
        return names;
    }

    private static float HalfToFloat(ushort h) => (float)BitConverter.UInt16BitsToHalf(h);

    public sealed record ModelResult(byte[] Ps3Srd, byte[] Ps3Srdi, int Meshes, List<string> Notes);

    /// <summary>
    /// ps4Srd/ps4Srdi: the PS4 model (mod or vanilla); ps4VanSrd: the vanilla PS4 model (to see what the mod changed outside the meshes);
    /// ps3VanSrd: the PS3 disc's model, the template.
    /// </summary>
    public static ModelResult ConvertModel(byte[] ps4Srd, byte[] ps4Srdi, byte[] ps4VanSrd, byte[] ps3VanSrd)
    {
        var notes = new List<string>();
        var t4 = Parse(ps4Srd);
        var t4v = Parse(ps4VanSrd);
        var t3 = Parse(ps3VanSrd);
        if (t4.Count != t3.Count || t4.Count != t4v.Count || !t4.Select(b => b.Tag).SequenceEqual(t3.Select(b => b.Tag)))
            throw new InvalidDataException("the PS4 and PS3 models have different block lists (another model, not a mesh injection)");

        var srdi = new MemoryStream();
        int meshes = 0;
        for (int i = 0; i < t3.Count; i++)
        {
            var b4 = t4[i]; var b3 = t3[i]; var bv = t4v[i];
            if (b3.Tag == "$VTX")
            {
                ConvertMesh(b4, b3, ps4Srdi, srdi, meshes, notes);
                meshes++;
                continue;
            }
            if (SameBlock(b4, bv)) continue;   // unchanged by the mod: the PS3 block stays
            if (b3.Tag == "$MAT")
            {
                TransferChangedValues(bv, b4, b3, notes);
                continue;
            }
            throw new InvalidDataException($"the mod changes a {b3.Tag} block, which this converter does not handle");
        }
        return new ModelResult(Write(t3), srdi.ToArray(), meshes, notes);
    }

    private static bool SameBlock(Block a, Block b) =>
        a.Tag == b.Tag && a.Data.AsSpan().SequenceEqual(b.Data) && a.Children.Count == b.Children.Count &&
        a.Children.Zip(b.Children).All(p => SameBlock(p.First, p.Second));

    /// <summary>The vanilla copies of a mesh on both platforms (a stage scene): each attribute's conversion is learnt from them.</summary>
    private sealed record LearnPair(Block Van4Mesh, byte[] Van4Data, byte[] Van3Data);

    private enum AttrConv { Swap32, Copy, HalfToFloat, Half4ToCmp, Float3ToCmp }

    private static void ConvertAttr(AttrConv k, byte[] src, int so, int size4, byte[] dst, int dof, int size3)
    {
        switch (k)
        {
            case AttrConv.Copy: Array.Copy(src, so, dst, dof, Math.Min(size4, size3)); break;
            case AttrConv.Swap32:
                for (int p = 0; p + 4 <= Math.Min(size4, size3); p += 4)
                    BinaryPrimitives.WriteUInt32BigEndian(dst.AsSpan(dof + p), BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(so + p)));
                break;
            case AttrConv.HalfToFloat:
                for (int p = 0; p + 2 <= size4 && 2 * p + 4 <= size3; p += 2)
                    BinaryPrimitives.WriteSingleBigEndian(dst.AsSpan(dof + 2 * p), HalfToFloat(BinaryPrimitives.ReadUInt16LittleEndian(src.AsSpan(so + p))));
                break;
            case AttrConv.Half4ToCmp:
            case AttrConv.Float3ToCmp:
            {
                float F(int i) => k == AttrConv.Half4ToCmp ? HalfToFloat(BinaryPrimitives.ReadUInt16LittleEndian(src.AsSpan(so + 2 * i)))
                                                           : BinaryPrimitives.ReadSingleLittleEndian(src.AsSpan(so + 4 * i));
                // RSX CELL_GCM_VERTEX_CMP: x 11 bits, y 11 bits, z 10 bits, signed normalized, x in the low bits
                uint x = (uint)Math.Clamp((int)MathF.Round(F(0) * 1023f), -1023, 1023) & 0x7FFu;
                uint y = (uint)Math.Clamp((int)MathF.Round(F(1) * 1023f), -1023, 1023) & 0x7FFu;
                uint z = (uint)Math.Clamp((int)MathF.Round(F(2) * 511f), -511, 511) & 0x3FFu;
                BinaryPrimitives.WriteUInt32BigEndian(dst.AsSpan(dof), x | (y << 11) | (z << 22));
                break;
            }
        }
    }

    private static bool CmpClose(uint a, uint b)
    {
        int Sx(uint v, int sh, int bits) { int m = (int)((v >> sh) & ((1u << bits) - 1)); return m >= 1 << (bits - 1) ? m - (1 << bits) : m; }
        return Math.Abs(Sx(a, 0, 11) - Sx(b, 0, 11)) <= 2 && Math.Abs(Sx(a, 11, 11) - Sx(b, 11, 11)) <= 2 && Math.Abs(Sx(a, 22, 10) - Sx(b, 22, 10)) <= 2;
    }

    private static void ConvertMesh(Block v4b, Block v3b, byte[] srdi4, MemoryStream srdi3, int index, List<string> notes, LearnPair? learn = null)
    {
        byte[] v4 = v4b.Data;
        byte[] v3 = (byte[])v3b.Data.Clone();
        var rsi4 = v4b.Children.First(c => c.Tag == "$RSI").Data;
        var rsi3Block = v3b.Children.First(c => c.Tag == "$RSI");
        byte[] rsi3 = (byte[])rsi3Block.Data.Clone();
        byte[] v3van = v3b.Data;          // the PS3 mesh as on the disc (its vertices: the learning samples)
        byte[] rsi3van = rsi3Block.Data;

        int n = (int)U32(v4, 8, false);
        // A mod that shrinks a mesh (a 3-vertex placeholder that hides it) leaves the PS3 game's per-mesh vertex work (the mouth blend
        // shapes are morphed in place) sized for the vanilla count, which then writes past the buffer into the next meshes. The PS3 mesh
        // keeps at least its vanilla vertex count: the extra vertices copy the last one and no index uses them.
        int nVan = (int)U32(v3b.Data, 8, true);
        int nOut = Math.Max(n, nVan);
        if (nOut > n) notes.Add($"mesh {index}: {n} vertices padded to the PS3 count {nOut}");
        var st4 = Streams(v4, false);
        var st3 = Streams(v3, true);
        if (st4.Count != st3.Count) throw new InvalidDataException($"mesh {index}: {st4.Count} vertex streams on PS4, {st3.Count} on PS3");
        var at4 = Attrs(v4, st4);
        var at3 = Attrs(v3, st3);

        // Bone list: the PS4 order, names the PS3 mesh lacks appended to its strings.
        var names4 = BoneNames(v4, false);
        var names3 = BoneNames(v3, true);
        if (!names4.SequenceEqual(names3))
        {
            if (names4.Count > MaxBones)
                throw new InvalidDataException($"mesh {index}: the PS4 mesh binds {names4.Count} bones, more than the {MaxBones} any stock mesh uses");
            var strings = new List<byte>(v3);
            int lo = U16(v3, 0x16, true);
            if (names4.Count > names3.Count)
            {
                // No room in place: a new offset list goes after the strings and the header points at it.
                if (strings.Count % 2 != 0) strings.Add(0);
                lo = strings.Count;
                strings.AddRange(new byte[2 * names4.Count]);
                notes.Add($"mesh {index}: bone list grown from {names3.Count} to {names4.Count}");
            }
            var offs = new int[names4.Count];
            for (int k = 0; k < names4.Count; k++)
            {
                int at = FindString(v3, names4[k]);
                if (at < 0)
                {
                    at = strings.Count;
                    strings.AddRange(Encoding.ASCII.GetBytes(names4[k]));
                    strings.Add(0);
                }
                if (at > 0xFFFF) throw new InvalidDataException($"mesh {index}: the bone names do not fit");
                offs[k] = at;
            }
            v3 = strings.ToArray();
            for (int k = 0; k < offs.Length; k++) BinaryPrimitives.WriteUInt16BigEndian(v3.AsSpan(lo + 2 * k), (ushort)offs[k]);
            BinaryPrimitives.WriteUInt16BigEndian(v3.AsSpan(0x16), (ushort)lo);
            v3[0x18] = (byte)names4.Count;
        }

        // Bounds (centre, 3x3 axes, half extents: 15 floats at u16 @0x14) follow the PS4 mesh, so a part that grew is not culled early.
        int bo4 = U16(v4, 0x14, false), bo3 = U16(v3, 0x14, true);
        if (bo4 > 0 && bo3 > 0 && bo4 + 60 <= v4.Length && bo3 + 60 <= v3.Length)
            for (int k = 0; k < 15; k++)
                BinaryPrimitives.WriteUInt32BigEndian(v3.AsSpan(bo3 + 4 * k), BinaryPrimitives.ReadUInt32LittleEndian(v4.AsSpan(bo4 + 4 * k)));

        // Vertex buffer, stream by stream, attribute by attribute.
        uint vo4 = U32(rsi4, 16, false) & 0x0FFFFFFF, io4 = U32(rsi4, 32, false) & 0x0FFFFFFF, is4 = U32(rsi4, 36, false);
        var vb = new MemoryStream();
        var offs3 = new List<uint>();
        for (int si = 0; si < st3.Count; si++)
        {
            offs3.Add((uint)vb.Length);
            int w3 = st3[si].Stride, w4 = st4[si].Stride;
            uint so4 = st4[si].Offset;
            var outp = new byte[(long)nOut * w3];
            foreach (var a3 in at3.Where(a => a.Stream == si))
            {
                // the k-th PS3 attribute of a semantic takes the k-th PS4 one (a stage mesh has two UV sets, a tangent in the second slot)
                int occ = at3.Where(a => a.Stream == si && a.Semantic == a3.Semantic).TakeWhile(a => a != a3).Count();
                var cand = at4.Where(a => a.Semantic == a3.Semantic && a.Stream == si).ToList();
                if (cand.Count == 0) throw new InvalidDataException($"mesh {index}: PS3 attribute {a3.Semantic} (stream {si}) has no PS4 source");
                var a4 = at3.Count(a => a.Stream == si && a.Semantic == a3.Semantic) > 1 && occ < cand.Count ? cand[occ] : cand[^1];
                if (vo4 + so4 + (long)n * w4 > srdi4.Length) throw new InvalidDataException($"mesh {index}: stream {si} runs past the .srdi");
                AttrConv conv = a3.Size == a4.Size ? AttrConv.Swap32 : a3.Size == 2 * a4.Size ? AttrConv.HalfToFloat :
                                a4.Size == 8 && a3.Size == 4 ? AttrConv.Half4ToCmp : a4.Size == 12 && a3.Size == 4 ? AttrConv.Float3ToCmp :
                                throw new InvalidDataException($"mesh {index}: attribute {a3.Semantic}: PS4 {a4.Size} B, PS3 {a3.Size} B");
                if (learn != null) conv = LearnConv(conv, a4, a3, si, occ, learn, v3van, rsi3van, index, notes);
                for (int v = 0; v < nOut; v++)
                {
                    int src = (int)(vo4 + so4 + (long)Math.Min(v, n - 1) * w4 + a4.Offset), dst = v * w3 + a3.Offset;
                    ConvertAttr(conv, srdi4, src, a4.Size, outp, dst, a3.Size);
                }
            }
            vb.Write(outp);
        }
        var ib = new byte[is4];
        for (int p = 0; p + 2 <= is4; p += 2)
            BinaryPrimitives.WriteUInt16BigEndian(ib.AsSpan(p), BinaryPrimitives.ReadUInt16LittleEndian(srdi4.AsSpan((int)io4 + p)));

        while (srdi3.Length % 16 != 0) srdi3.WriteByte(0);
        long vbo = srdi3.Length;
        vb.WriteTo(srdi3);
        while (srdi3.Length % 16 != 0) srdi3.WriteByte(0);
        long ibo = srdi3.Length;
        srdi3.Write(ib);

        BinaryPrimitives.WriteUInt32BigEndian(v3.AsSpan(8), (uint)nOut);
        int lo3 = U16(v3, 0x12, true);
        for (int si = 0; si < offs3.Count; si++) BinaryPrimitives.WriteUInt32BigEndian(v3.AsSpan(lo3 + 8 * si), offs3[si]);
        // the resource's file kind (top bits: 0x2 the .srdi of a fighter model, 0x4 the .srdv of a stage scene) stays the PS3 mesh's own
        uint kind = BinaryPrimitives.ReadUInt32BigEndian(rsi3.AsSpan(16)) & 0xF0000000u;
        if (kind == 0) kind = 0x20000000u;
        BinaryPrimitives.WriteUInt32BigEndian(rsi3.AsSpan(16), kind | (uint)vbo);
        BinaryPrimitives.WriteUInt32BigEndian(rsi3.AsSpan(20), (uint)vb.Length);
        BinaryPrimitives.WriteUInt32BigEndian(rsi3.AsSpan(32), kind | (uint)ibo);
        BinaryPrimitives.WriteUInt32BigEndian(rsi3.AsSpan(36), (uint)ib.Length);
        v3b.Data = v3;
        rsi3Block.Data = rsi3;
    }

    // ------------------------------------------------------------------------------------------------
    // Stage scenes (map/battle_map: the meshes' geometry in the .srdv next to the textures, collision in $COL)
    // ------------------------------------------------------------------------------------------------

    public sealed record SceneResult(byte[] Ps3Srd, byte[] Ps3Srdv, int Meshes, int Blocks, List<string> Notes);

    /// <summary>
    /// A stage scene (.srd + .srdv) a PS4 mod changed, on the PS3 scene as the template (the same block tree): every mesh whose block or
    /// geometry the mod changed is converted (Ps3 layout, big-endian) and appended to the PS3 .srdv, its resource pointed there (the PS3
    /// .srdv's own bytes, textures among them, stay where they are); changed $MAT values are carried over by name; changed collision ($COL)
    /// and other data blocks of the vanilla size are converted field by field, each field's kind (32-bit, two 16-bit, bytes) read from how
    /// the vanilla PS4 and PS3 blocks differ. Null when nothing could be carried over.
    /// </summary>
    public static SceneResult? ConvertScene(byte[] mod4Srd, byte[] mod4Srdv, byte[] van4Srd, byte[] van4Srdv, byte[] van3Srd, byte[] van3Srdv)
    {
        var notes = new List<string>();
        var t4 = Parse(mod4Srd); var t4v = Parse(van4Srd); var t3 = Parse(van3Srd);
        if (!t4.Select(b => b.Tag).SequenceEqual(t3.Select(b => b.Tag)) && t4.Select(b => b.Tag).SequenceEqual(t4v.Select(b => b.Tag)))
            return ConvertSceneByName(t4, t4v, t3, mod4Srdv, van4Srdv, van3Srdv);
        var outv = new MemoryStream();
        outv.Write(van3Srdv);
        int meshes = 0, blocks = 0;
        void Walk(List<Block> l4, List<Block> lv, List<Block> l3, string path)
        {
            if (l4.Count != l3.Count || l4.Count != lv.Count || !l4.Select(b => b.Tag).SequenceEqual(l3.Select(b => b.Tag)) ||
                !l4.Select(b => b.Tag).SequenceEqual(lv.Select(b => b.Tag)))
                throw new InvalidDataException($"{path}: the PS4 and PS3 scenes have different block lists (another scene, not an edit of the stage)");
            for (int i = 0; i < l3.Count; i++)
            {
                var b4 = l4[i]; var bv = lv[i]; var b3 = l3[i];
                if (b3.Tag == "$VTX")
                {
                    if (!MeshChanged(b4, bv, mod4Srdv, van4Srdv)) continue;
                    // a mesh the mod hid (every vertex at one point) is hidden in place: no copy of it is added (a stage's graphics pool
                    // is a fixed size: battle map_V is 42 MB, and a stage mod may hide a thousand meshes)
                    var pt = CollapsedPoint(b4, mod4Srdv);
                    if (pt != null) { CollapseMesh(b3, outv, pt); meshes++; continue; }
                    ConvertMesh(b4, b3, mod4Srdv, outv, meshes, notes, new LearnPair(bv, van4Srdv, van3Srdv));
                    meshes++;
                    continue;
                }
                if (SameBlock(b4, bv)) continue;
                if (b3.Tag == "$MAT") { TransferChangedValues(bv, b4, b3, notes); blocks++; continue; }
                if (!b4.Data.AsSpan().SequenceEqual(bv.Data))
                {
                    if (b4.Data.Length != bv.Data.Length || bv.Data.Length != b3.Data.Length)
                        notes.Add($"{path}{b3.Tag}: changed by the mod to another size, kept (not converted)");
                    else { b3.Data = ConvertByFieldKinds(bv.Data, b4.Data, b3.Data); blocks++; }
                }
                if (b4.Children.Count > 0) Walk(b4.Children, bv.Children, b3.Children, path + b3.Tag + "/");
            }
        }
        Walk(t4, t4v, t3, "");
        if (meshes == 0 && blocks == 0) return null;
        return new SceneResult(Write(t3), outv.ToArray(), meshes, blocks, notes);
    }

    /// <summary>
    /// A scene that is built differently on the two platforms (the PS3 stage's object layer has more objects than the PS4 one): the blocks
    /// the mod changed are matched to the PS3 ones by tag and name. A mesh the mod collapsed to one point (how a stage mod hides an object)
    /// is collapsed on PS3 too; when the mod collapsed every mesh of the scene, every PS3 mesh is (the PS3-only ones as well). Other changed
    /// meshes are converted as in ConvertScene; changed nodes and data blocks of the same size field by field.
    /// </summary>
    private static SceneResult? ConvertSceneByName(List<Block> t4, List<Block> t4v, List<Block> t3, byte[] mod4Srdv, byte[] van4Srdv, byte[] van3Srdv)
    {
        var notes = new List<string>();
        var by3 = new Dictionary<(string, string), Block>();
        foreach (var b in t3) by3.TryAdd((b.Tag, BlockName(b, true)), b);
        var outv = new MemoryStream();
        outv.Write(van3Srdv);
        int meshes = 0, blocks = 0, vtx4 = 0, collapsedN = 0;
        float[]? point = null;
        var done = new HashSet<Block>();
        for (int i = 0; i < t4.Count; i++)
        {
            var b4 = t4[i]; var bv = t4v[i];
            if (b4.Tag == "$VTX")
            {
                vtx4++;
                if (!MeshChanged(b4, bv, mod4Srdv, van4Srdv)) continue;
                by3.TryGetValue(("$VTX", BlockName(b4, false)), out var b3);
                var pt = CollapsedPoint(b4, mod4Srdv);
                if (pt != null)
                {
                    collapsedN++; point = pt;
                    if (b3 != null && done.Add(b3)) { CollapseMesh(b3, outv, pt); meshes++; }
                    continue;
                }
                if (b3 == null) { notes.Add($"mesh '{BlockName(b4, false)}': changed by the mod, no PS3 mesh of that name, not converted"); continue; }
                ConvertMesh(b4, b3, mod4Srdv, outv, meshes, notes, new LearnPair(bv, van4Srdv, van3Srdv));
                done.Add(b3); meshes++;
                continue;
            }
            if (SameBlock(b4, bv)) continue;
            if (!by3.TryGetValue((b4.Tag, BlockName(b4, false)), out var d3) || d3.Data.Length != bv.Data.Length || b4.Data.Length != bv.Data.Length)
            {
                notes.Add($"{b4.Tag} '{BlockName(b4, false)}': changed by the mod, no PS3 block of that name and size, not converted");
                continue;
            }
            if (!b4.Data.AsSpan().SequenceEqual(bv.Data)) { d3.Data = ConvertByFieldKinds(bv.Data, b4.Data, d3.Data); blocks++; }
        }
        if (point != null && collapsedN == vtx4 && vtx4 > 0)
        {
            foreach (var b3 in t3.Where(b => b.Tag == "$VTX" && !done.Contains(b))) { CollapseMesh(b3, outv, point); meshes++; }
            notes.Add($"the mod hides every object of this scene: all {t3.Count(b => b.Tag == "$VTX")} PS3 meshes hidden too");
        }
        if (meshes == 0 && blocks == 0) return null;
        return new SceneResult(Write(t3), outv.ToArray(), meshes, blocks, notes);
    }

    /// <summary>A block's name: the string its $RSI points at (u32 @0x0C), else its $RSI's last string.</summary>
    private static string BlockName(Block b, bool be)
    {
        var rsi = b.Children.FirstOrDefault(c => c.Tag == "$RSI")?.Data;
        if (rsi == null) return "";
        if (rsi.Length > 0x10)
        {
            int at = (int)U32(rsi, 12, be);
            if (at > 0 && at < rsi.Length)
            {
                int z = Array.IndexOf(rsi, (byte)0, at);
                string s = Encoding.ASCII.GetString(rsi, at, (z < 0 ? rsi.Length : z) - at);
                if (s.Length > 0 && s.All(ch => ch >= 0x20 && ch < 0x7f)) return s;
            }
        }
        return Encoding.ASCII.GetString(rsi).Split('\0').LastOrDefault(x => x.Length > 1 && x.All(ch => ch >= 0x20 && ch < 0x7f)) ?? "";
    }

    /// <summary>The point every vertex of a PS4 mesh sits at, when the mod collapsed the mesh (all positions equal); else null.</summary>
    private static float[]? CollapsedPoint(Block b4, byte[] srdv4)
    {
        var rsi = b4.Children.FirstOrDefault(c => c.Tag == "$RSI")?.Data;
        if (rsi == null || rsi.Length < 24) return null;
        byte[] v = b4.Data;
        int n = (int)U32(v, 8, false);
        var st = Streams(v, false);
        if (n <= 1 || st.Count == 0) return null;
        uint vo = (U32(rsi, 16, false) & 0x0FFFFFFF) + st[0].Offset;
        if (vo + (long)n * st[0].Stride > srdv4.Length) return null;
        var p0 = srdv4.AsSpan((int)vo, 12);
        for (int k = 1; k < n; k++)
            if (!srdv4.AsSpan((int)(vo + (long)k * st[0].Stride), 12).SequenceEqual(p0)) return null;
        return new[] { BinaryPrimitives.ReadSingleLittleEndian(p0), BinaryPrimitives.ReadSingleLittleEndian(p0[4..]), BinaryPrimitives.ReadSingleLittleEndian(p0[8..]) };
    }

    /// <summary>Every vertex position of a PS3 mesh (in the .srdv being built) set to one point: the mesh is drawn as nothing.</summary>
    private static void CollapseMesh(Block b3, MemoryStream srdv3, float[] pt)
    {
        var rsi = b3.Children.FirstOrDefault(c => c.Tag == "$RSI")?.Data;
        if (rsi == null || rsi.Length < 24) return;
        byte[] v = b3.Data;
        int n = (int)U32(v, 8, true);
        var st = Streams(v, true);
        if (n <= 0 || st.Count == 0) return;
        uint vo = (U32(rsi, 16, true) & 0x0FFFFFFF) + st[0].Offset;
        var buf = srdv3.GetBuffer();
        if (vo + (long)n * st[0].Stride > srdv3.Length) return;
        for (int k = 0; k < n; k++)
        {
            int o = (int)(vo + (long)k * st[0].Stride);
            BinaryPrimitives.WriteSingleBigEndian(buf.AsSpan(o), pt[0]);
            BinaryPrimitives.WriteSingleBigEndian(buf.AsSpan(o + 4), pt[1]);
            BinaryPrimitives.WriteSingleBigEndian(buf.AsSpan(o + 8), pt[2]);
        }
    }

    /// <summary>True when the mod changed the mesh (its description, or its vertex or index bytes, each read at its own place in its .srdv).</summary>
    private static bool MeshChanged(Block b4, Block bv, byte[] mod4Srdv, byte[] van4Srdv)
    {
        var rm = b4.Children.FirstOrDefault(c => c.Tag == "$RSI")?.Data;
        var rv = bv.Children.FirstOrDefault(c => c.Tag == "$RSI")?.Data;
        if (rm == null || rv == null || rm.Length < 40 || rv.Length < 40) return !SameBlock(b4, bv);
        if (!b4.Data.AsSpan().SequenceEqual(bv.Data)) return true;
        foreach (int f in new[] { 16, 32 })
        {
            uint om = U32(rm, f, false) & 0x0FFFFFFF, sm = U32(rm, f + 4, false), ov = U32(rv, f, false) & 0x0FFFFFFF, sv = U32(rv, f + 4, false);
            if (sm != sv) return true;
            if (om + (long)sm > mod4Srdv.Length || ov + (long)sv > van4Srdv.Length) return true;
            if (!mod4Srdv.AsSpan((int)om, (int)sm).SequenceEqual(van4Srdv.AsSpan((int)ov, (int)sv))) return true;
        }
        return false;
    }

    /// <summary>
    /// A PS4 data block converted to PS3 field by field: each 32-bit word is a 32-bit value (byte-swapped), two 16-bit values (each swapped) or
    /// bytes (as they are), as the vanilla PS4 and PS3 blocks show at that word; a word both leave at zero is taken as a 32-bit value; a word
    /// that fits none of these keeps the PS3 block's bytes unless the mod changed it (then it is byte-swapped as a 32-bit value).
    /// </summary>
    public static byte[] ConvertByFieldKinds(byte[] van4, byte[] mod4, byte[] van3)
    {
        var o = (byte[])van3.Clone();
        for (int w = 0; w + 4 <= van4.Length; w += 4)
        {
            if (mod4.AsSpan(w, 4).SequenceEqual(van4.AsSpan(w, 4))) continue;   // unchanged: the PS3 bytes stay
            byte a0 = van4[w], a1 = van4[w + 1], a2 = van4[w + 2], a3 = van4[w + 3];
            byte c0 = van3[w], c1 = van3[w + 1], c2 = van3[w + 2], c3 = van3[w + 3];
            bool zero = a0 == 0 && a1 == 0 && a2 == 0 && a3 == 0 && c0 == 0 && c1 == 0 && c2 == 0 && c3 == 0;
            bool s32 = c0 == a3 && c1 == a2 && c2 == a1 && c3 == a0;
            bool h0swap = c0 == a1 && c1 == a0, h0same = c0 == a0 && c1 == a1;
            bool h1swap = c2 == a3 && c3 == a2, h1same = c2 == a2 && c3 == a3;
            byte m0 = mod4[w], m1 = mod4[w + 1], m2 = mod4[w + 2], m3 = mod4[w + 3];
            if (zero || s32 || !((h0swap || h0same) && (h1swap || h1same)))
            {
                o[w] = m3; o[w + 1] = m2; o[w + 2] = m1; o[w + 3] = m0;
                continue;
            }
            if (h0swap) { o[w] = m1; o[w + 1] = m0; } else { o[w] = m0; o[w + 1] = m1; }
            if (h1swap) { o[w + 2] = m3; o[w + 3] = m2; } else { o[w + 2] = m2; o[w + 3] = m3; }
        }
        return o;
    }

    /// <summary>
    /// The conversion of one attribute as the vanilla copies of the mesh show it: the first of the candidates (for its sizes) that turns the
    /// vanilla PS4 vertices into the vanilla PS3 ones (a packed normal within rounding); the size rule's guess when none fits or no sample.
    /// </summary>
    private static AttrConv LearnConv(AttrConv guess, Attr a4, Attr a3, int si, int occ, LearnPair lp, byte[] v3van, byte[] rsi3van, int index, List<string> notes)
    {
        try
        {
            byte[] vv4 = lp.Van4Mesh.Data;
            var rsiV4 = lp.Van4Mesh.Children.First(c => c.Tag == "$RSI").Data;
            var stV4 = Streams(vv4, false); var stV3 = Streams(v3van, true);
            var atV4 = Attrs(vv4, stV4); var atV3 = Attrs(v3van, stV3);
            var l4 = atV4.Where(a => a.Semantic == a4.Semantic && a.Stream == si).ToList();
            var l3 = atV3.Where(a => a.Semantic == a3.Semantic && a.Stream == si).ToList();
            var b4 = l3.Count > 1 && occ < l4.Count ? l4[occ] : l4.LastOrDefault();
            var b3 = occ < l3.Count ? l3[occ] : default;
            if (b4.Size != a4.Size || b3.Size != a3.Size) return guess;
            int n = Math.Min((int)U32(vv4, 8, false), (int)U32(v3van, 8, true));
            if (b4 == default || b3 == default || n <= 0) return guess;
            uint o4 = (U32(rsiV4, 16, false) & 0x0FFFFFFF) + stV4[si].Offset, o3 = (U32(rsi3van, 16, true) & 0x0FFFFFFF) + stV3[si].Offset;
            var cands = a4.Size == a3.Size ? new[] { AttrConv.Swap32, AttrConv.Copy }
                      : a3.Size == 2 * a4.Size ? new[] { AttrConv.HalfToFloat }
                      : a4.Size == 8 && a3.Size == 4 ? new[] { AttrConv.Half4ToCmp }
                      : a4.Size == 12 && a3.Size == 4 ? new[] { AttrConv.Float3ToCmp } : new[] { guess };
            var tmp = new byte[a3.Size];
            foreach (var c in cands)
            {
                bool ok = true;
                for (int v = 0; v < Math.Min(n, 16) && ok; v++)
                {
                    int s4 = (int)(o4 + (long)v * stV4[si].Stride + b4.Offset), s3 = (int)(o3 + (long)v * stV3[si].Stride + b3.Offset);
                    if (s4 + a4.Size > lp.Van4Data.Length || s3 + a3.Size > lp.Van3Data.Length) return guess;
                    ConvertAttr(c, lp.Van4Data, s4, a4.Size, tmp, 0, a3.Size);
                    ok = c is AttrConv.Half4ToCmp or AttrConv.Float3ToCmp
                        ? CmpClose(BinaryPrimitives.ReadUInt32BigEndian(tmp), BinaryPrimitives.ReadUInt32BigEndian(lp.Van3Data.AsSpan(s3)))
                        : c == AttrConv.HalfToFloat ? ApproxFloats(tmp, lp.Van3Data, s3, a3.Size)
                        : tmp.AsSpan().SequenceEqual(lp.Van3Data.AsSpan(s3, a3.Size));
                }
                if (ok) return c;
            }
            notes.Add($"mesh {index}: attribute {a3.Semantic}: no conversion matches the vanilla mesh, {guess} used");
        }
        catch { }
        return guess;
    }

    private static bool ApproxFloats(byte[] a, byte[] b, int bo, int size)
    {
        for (int p = 0; p + 4 <= size; p += 4)
        {
            float x = BinaryPrimitives.ReadSingleBigEndian(a.AsSpan(p)), y = BinaryPrimitives.ReadSingleBigEndian(b.AsSpan(bo + p));
            if (MathF.Abs(x - y) > MathF.Max(2e-3f, MathF.Abs(y) * 2e-3f)) return false;   // a half keeps 11 bits
        }
        return true;
    }

    private static int FindString(byte[] d, string s)
    {
        var pat = Encoding.ASCII.GetBytes(s + "\0");
        for (int i = 0; i + pat.Length <= d.Length; i++)
            if ((i == 0 || d[i - 1] == 0) && d.AsSpan(i, pat.Length).SequenceEqual(pat)) return i;
        return -1;
    }

    /// <summary>
    /// A changed $MAT: every changed 4-byte value of its children (the shader parameters) is found in the PS3 material by its vanilla
    /// neighbourhood (the vanilla PS4 words around it, byte-swapped) and written there; a value that cannot be placed is reported.
    /// </summary>
    private static void TransferChangedValues(Block van4, Block mod4, Block ps3, List<string> notes)
    {
        var pairs = new List<(byte[] Van, byte[] Mod, Block Ps3)>();
        if (!van4.Data.AsSpan().SequenceEqual(mod4.Data)) pairs.Add((van4.Data, mod4.Data, ps3));
        for (int c = 0; c < Math.Min(van4.Children.Count, Math.Min(mod4.Children.Count, ps3.Children.Count)); c++)
            if (!van4.Children[c].Data.AsSpan().SequenceEqual(mod4.Children[c].Data))
                pairs.Add((van4.Children[c].Data, mod4.Children[c].Data, ps3.Children[c]));

        string matName = ExtractName(van4);
        foreach (var (van, mod, p3) in pairs)
        {
            if (van.Length != mod.Length) { notes.Add($"material {matName}: changed in size, kept vanilla"); continue; }
            if (TransferByParameterName(van, mod, p3, matName, notes)) continue;
            var data3 = (byte[])p3.Data.Clone();
            int placed = 0, failed = 0;
            for (int w = 0; w + 4 <= van.Length; w += 4)
            {
                if (van.AsSpan(w, 4).SequenceEqual(mod.AsSpan(w, 4))) continue;
                // A run of changed words and two vanilla words of context on each side.
                int runEnd = w;
                while (runEnd + 4 <= van.Length && !van.AsSpan(runEnd, 4).SequenceEqual(mod.AsSpan(runEnd, 4))) runEnd += 4;
                int ctxStart = Math.Max(0, w - 8), ctxEnd = Math.Min(van.Length & ~3, runEnd + 8);
                var pattern = new byte[ctxEnd - ctxStart];
                for (int k = 0; k < pattern.Length; k += 4)
                    for (int b = 0; b < 4; b++) pattern[k + b] = van[ctxStart + k + 3 - b];
                int hit = -1, hits = 0;
                for (int at = 0; at + pattern.Length <= data3.Length; at += 4)
                    if (data3.AsSpan(at, pattern.Length).SequenceEqual(pattern)) { hit = at; hits++; }
                if (hits == 1)
                {
                    for (int k = w; k < runEnd; k += 4)
                    {
                        int dst = hit + (k - ctxStart);
                        for (int b = 0; b < 4; b++) data3[dst + b] = mod[k + 3 - b];
                    }
                    placed += (runEnd - w) / 4;
                }
                else failed += (runEnd - w) / 4;
                w = runEnd - 4;
            }
            p3.Data = data3;
            notes.Add(failed == 0 ? $"material {matName}: {placed} parameter value(s) carried over"
                                  : $"material {matName}: {placed} value(s) carried over, {failed} could not be placed (kept vanilla)");
        }
    }

    /// <summary>
    /// A material's $RSI: a 16-byte head (u16 parameter count @4), then one 16-byte row per parameter (u32 name offset, u32 data offset,
    /// u32 data size, u16 0xffff, u16 0), the values, and the names. Float parameters have the same size on both platforms (references are
    /// 8 bytes on PS4, 4 on PS3), so a changed value is written into the PS3 parameter of the same name. false = not this layout.
    /// </summary>
    private static bool TransferByParameterName(byte[] van, byte[] mod, Block p3, string matName, List<string> notes)
    {
        var params4 = MatParams(van, false);
        var params3 = MatParams(p3.Data, true);
        if (params4 == null || params3 == null) return false;
        var data3 = (byte[])p3.Data.Clone();
        int placed = 0, failed = 0;
        var changedNames = new SortedSet<string>(StringComparer.Ordinal);
        for (int w = 0; w + 4 <= van.Length; w += 4)
        {
            if (van.AsSpan(w, 4).SequenceEqual(mod.AsSpan(w, 4))) continue;
            var p4 = params4.FirstOrDefault(p => p.Offset <= w && w < p.Offset + p.Size);
            if (p4.Name == null) { failed++; continue; }
            var q = params3.FirstOrDefault(p => p.Name == p4.Name);
            if (q.Name == null || q.Size != p4.Size) { failed++; continue; }
            int dst = q.Offset + (w - p4.Offset);
            for (int b = 0; b < 4; b++) data3[dst + b] = mod[w + 3 - b];
            placed++;
            changedNames.Add(p4.Name);
        }
        p3.Data = data3;
        notes.Add(failed == 0 ? $"material {matName}: {placed} value(s) carried over ({string.Join(", ", changedNames)})"
                              : $"material {matName}: {placed} value(s) carried over, {failed} could not be placed (kept vanilla)");
        return true;
    }

    private static List<(string Name, int Offset, int Size)>? MatParams(byte[] r, bool be)
    {
        if (r.Length < 0x20) return null;
        int count = U16(r, 4, be);
        if (count <= 0 || 0x10 + 16L * count > r.Length) return null;
        var list = new List<(string, int, int)>(count);
        for (int i = 0; i < count; i++)
        {
            int o = 0x10 + 16 * i;
            int name = (int)U32(r, o, be), off = (int)U32(r, o + 4, be), size = (int)U32(r, o + 8, be);
            if (U16(r, o + 12, be) != 0xFFFF || name <= 0 || name >= r.Length || off < 0 || size < 0 || (long)off + size > r.Length) return null;
            int z = Array.IndexOf(r, (byte)0, name);
            list.Add((Encoding.ASCII.GetString(r, name, (z < 0 ? r.Length : z) - name), off, size));
        }
        return list;
    }

    private static string ExtractName(Block b)
    {
        // A PS4 material's $RSI names it at u32 @0x0C (the start of its strings).
        var rsi = b.Children.FirstOrDefault(c => c.Tag == "$RSI");
        if (rsi != null && rsi.Data.Length > 0x10)
        {
            int at = (int)U32(rsi.Data, 12, false);
            if (at > 0 && at < rsi.Data.Length)
            {
                int z = Array.IndexOf(rsi.Data, (byte)0, at);
                string s = Encoding.ASCII.GetString(rsi.Data, at, (z < 0 ? rsi.Data.Length : z) - at);
                if (s.Length > 0 && s.All(ch => ch >= 0x20 && ch < 0x7f)) return s;
            }
        }
        foreach (var c in b.Children.Where(c => c.Tag == "$RSI"))
            foreach (var s in Encoding.ASCII.GetString(c.Data).Split('\0'))
                if (s.StartsWith("M_", StringComparison.Ordinal) || s.StartsWith("SKIN", StringComparison.Ordinal)) return s;
        return "?";
    }
}
