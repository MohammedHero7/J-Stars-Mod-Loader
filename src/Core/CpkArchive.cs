using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace JStarsModLoader.Core;

public sealed class CpkFileEntry
{
    public required string CpkFileName { get; init; }
    public required string CpkShortName { get; init; }
    public required string CpkFullPath { get; init; }
    public required int RowIndex { get; init; }
    public required string DirName { get; init; }
    public required string FileName { get; init; }
    public required uint FileSize { get; init; }
    public required uint ExtractSize { get; init; }
    public required long AbsoluteOffset { get; init; }
    public required uint Id { get; init; }
    public required int FileNameStringOffset { get; init; }
    public required int FileNameColumnOffsetInRow { get; init; }

    public string RelativePath => string.IsNullOrEmpty(DirName) ? FileName : $"{DirName}/{FileName}";
    public string NormalizedKey => RelativePath.Replace('\\', '/').ToLowerInvariant();
}

public sealed class CpkHeaderInfo
{
    public required string FilePath { get; init; }
    public required string FileName { get; init; }
    public required long FileLength { get; init; }
    public required long TocOffset { get; init; }
    public required long TocSize { get; init; }
    public required long ContentOffset { get; init; }
    public required long ContentSize { get; init; }
    public required long ItocOffset { get; init; }
    public required long ItocSize { get; init; }
    public required long EtocOffset { get; init; }
    public required long EtocSize { get; init; }
    public required uint Files { get; init; }
    public required ushort Align { get; init; }
    public required bool TocEncrypted { get; init; }
}

public sealed class CpkTocTable
{
    public required CpkHeaderInfo Header { get; init; }
    public required byte[] RawTocChunk { get; init; }
    public required bool Encrypted { get; init; }
    public required int RowsOffset { get; init; }
    public required int StringsOffset { get; init; }
    public required int TableNameOffset { get; init; }
    public required int RowLength { get; init; }
    public required int FileNameColOffsetInRow { get; init; }
    public required List<CpkFileEntry> Entries { get; init; }
}

public static class CpkArchive
{
    public static void CriUtfXor(Span<byte> data)
    {
        uint m = 0x655f;
        for (int i = 0; i < data.Length; i++)
        {
            data[i] ^= (byte)(m & 0xff);
            m = (m * 0x4115) & 0xffff;
        }
    }

    public static CpkHeaderInfo ReadHeader(string cpkPath)
    {
        long fileLen = new FileInfo(cpkPath).Length;
        byte[] hdrChunk = new byte[0x800];
        using (var fs = new FileStream(cpkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            int read = fs.Read(hdrChunk, 0, hdrChunk.Length);
            if (read < 0x40 || hdrChunk[0] != (byte)'C' || hdrChunk[1] != (byte)'P' ||
                hdrChunk[2] != (byte)'K' || hdrChunk[3] != (byte)' ')
            {
                throw new InvalidDataException($"Not a valid CriWare CPK file: {cpkPath}");
            }
        }

        ulong payloadLen = BinaryPrimitives.ReadUInt64LittleEndian(hdrChunk.AsSpan(8, 8));
        int utfLen = (int)Math.Min((long)payloadLen, hdrChunk.Length - 16);
        byte[] utf = hdrChunk.AsSpan(16, utfLen).ToArray();
        bool enc = !IsUtfMagic(utf);
        if (enc) CriUtfXor(utf);
        if (!IsUtfMagic(utf)) throw new InvalidDataException($"Unable to decode CPK header @UTF in {cpkPath}");

        var table = ParseUtf(utf);
        if (table.Rows.Count == 0) throw new InvalidDataException($"Empty CPK header table in {cpkPath}");
        var row = table.Rows[0];

        return new CpkHeaderInfo
        {
            FilePath = cpkPath,
            FileName = Path.GetFileName(cpkPath),
            FileLength = fileLen,
            TocOffset = GetLong(row, "TocOffset"),
            TocSize = GetLong(row, "TocSize"),
            ContentOffset = GetLong(row, "ContentOffset"),
            ContentSize = GetLong(row, "ContentSize"),
            ItocOffset = GetLong(row, "ItocOffset"),
            ItocSize = GetLong(row, "ItocSize"),
            EtocOffset = GetLong(row, "EtocOffset"),
            EtocSize = GetLong(row, "EtocSize"),
            Files = (uint)GetLong(row, "Files"),
            Align = (ushort)GetLong(row, "Align"),
            TocEncrypted = enc,
        };
    }

    public static byte[] ReadRawTocChunk(string cpkPath, CpkHeaderInfo? header = null)
    {
        header ??= ReadHeader(cpkPath);
        if (header.TocOffset <= 0 || header.TocSize <= 16 || header.TocOffset + header.TocSize > header.FileLength)
            throw new InvalidDataException($"Invalid TOC bounds in {cpkPath}");

        byte[] raw = new byte[header.TocSize];
        using var fs = new FileStream(cpkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        fs.Seek(header.TocOffset, SeekOrigin.Begin);
        fs.ReadExactly(raw, 0, raw.Length);
        return raw;
    }

    public static CpkTocTable ParseToc(string cpkPath, byte[]? rawTocOverride = null, string? shortName = null)
    {
        var header = ReadHeader(cpkPath);
        byte[] rawToc = rawTocOverride ?? ReadRawTocChunk(cpkPath, header);
        if (rawToc.Length < 32 || rawToc[0] != (byte)'T' || rawToc[1] != (byte)'O' ||
            rawToc[2] != (byte)'C' || rawToc[3] != (byte)' ')
        {
            throw new InvalidDataException($"Invalid TOC chunk signature in {cpkPath}");
        }

        byte[] utf = rawToc.AsSpan(16).ToArray();
        bool enc = !IsUtfMagic(utf);
        if (enc) CriUtfXor(utf);
        if (!IsUtfMagic(utf)) throw new InvalidDataException($"Unable to decode TOC @UTF in {cpkPath}");

        var parsed = ParseUtf(utf);
        long baseOffset = Math.Min(header.TocOffset, header.ContentOffset);
        string resolvedShort = shortName ?? header.FileName
            .Replace("partition_op_", "", StringComparison.OrdinalIgnoreCase)
            .Replace("_ps4.cpk", "", StringComparison.OrdinalIgnoreCase);

        var entries = new List<CpkFileEntry>(parsed.Rows.Count);
        for (int i = 0; i < parsed.Rows.Count; i++)
        {
            var r = parsed.Rows[i];
            string dir = GetString(r, "DirName");
            string file = GetString(r, "FileName");
            uint fsize = (uint)GetLong(r, "FileSize");
            uint esize = (uint)GetLong(r, "ExtractSize");
            long foff = GetLong(r, "FileOffset");
            uint id = (uint)GetLong(r, "ID");
            int fnStrOff = parsed.RowStringOffsets[i].TryGetValue("FileName", out int so) ? so : -1;

            entries.Add(new CpkFileEntry
            {
                CpkFileName = header.FileName,
                CpkShortName = resolvedShort,
                CpkFullPath = cpkPath,
                RowIndex = i,
                DirName = dir,
                FileName = file,
                FileSize = fsize,
                ExtractSize = esize,
                AbsoluteOffset = baseOffset + foff,
                Id = id,
                FileNameStringOffset = fnStrOff,
                FileNameColumnOffsetInRow = parsed.FileNameColOffsetInRow,
            });
        }

        return new CpkTocTable
        {
            Header = header,
            RawTocChunk = rawToc,
            Encrypted = enc,
            RowsOffset = parsed.RowsOffset,
            StringsOffset = parsed.StringsOffset,
            TableNameOffset = parsed.TableNameOffset,
            RowLength = parsed.RowLength,
            FileNameColOffsetInRow = parsed.FileNameColOffsetInRow,
            Entries = entries,
        };
    }

    /// <summary>
    /// Creates a new TOC chunk with exact same byte length and file count, masking specified entries
    /// so criFsBinder_Find returns not-found and eboot.bin automatically loads the loose file from /app0/data/PS4/.
    /// Always operates on the original vanilla TOC chunk so edits never drift.
    /// </summary>
    public static byte[] BuildMaskedTocChunk(byte[] vanillaRawToc, string cpkPath, ISet<string> normalizedPathsToMask, out int maskedCount)
    {
        var toc = ParseToc(cpkPath, vanillaRawToc);
        byte[] result = new byte[vanillaRawToc.Length];
        Buffer.BlockCopy(vanillaRawToc, 0, result, 0, vanillaRawToc.Length);

        if (normalizedPathsToMask.Count == 0)
        {
            maskedCount = 0;
            return result;
        }

        byte[] utf = result.AsSpan(16).ToArray();
        if (toc.Encrypted) CriUtfXor(utf);

        // Count string offset references across all rows to protect shared strings
        var strRefCount = new Dictionary<int, int>();
        foreach (var e in toc.Entries)
        {
            if (e.FileNameStringOffset >= 0)
            {
                strRefCount[e.FileNameStringOffset] = strRefCount.GetValueOrDefault(e.FileNameStringOffset) + 1;
            }
        }

        // Layout inside utf: [0..3]="@UTF", [4..7]=tableSize, [8..]=buf
        const int bufBase = 8;
        int masked = 0;

        foreach (var e in toc.Entries)
        {
            if (!normalizedPathsToMask.Contains(e.NormalizedKey))
                continue;

            int refCount = e.FileNameStringOffset >= 0 ? strRefCount.GetValueOrDefault(e.FileNameStringOffset) : 99;
            if (refCount == 1 && e.FileNameStringOffset > 0)
            {
                // Unshared filename string: flip its last character in-place (preserves uniqueness, length, and valid ASCII)
                int strStart = bufBase + toc.StringsOffset + e.FileNameStringOffset;
                int strEnd = Array.IndexOf(utf, (byte)0, strStart);
                if (strEnd > strStart)
                {
                    int lastIdx = strEnd - 1;
                    utf[lastIdx] = utf[lastIdx] == (byte)'~' ? (byte)'!' : (byte)'~';
                    masked++;
                    continue;
                }
            }

            // Shared filename string (e.g., 6 tips entries in progress CPK):
            // Redirect only this row's 4-byte FileName string offset to "<NULL>" (0) or tableNameOffset ("CpkTocInfo")
            if (toc.FileNameColOffsetInRow < 0)
                throw new InvalidOperationException($"Cannot mask shared FileName row in {cpkPath}: FileName column is not per-row.");

            int rowFieldPos = bufBase + toc.RowsOffset + e.RowIndex * toc.RowLength + toc.FileNameColOffsetInRow;
            uint redirectOff = e.FileName.EndsWith("_m.pak", StringComparison.OrdinalIgnoreCase)
                ? (uint)toc.TableNameOffset
                : 0u;
            BinaryPrimitives.WriteUInt32BigEndian(utf.AsSpan(rowFieldPos, 4), redirectOff);
            masked++;
        }

        if (toc.Encrypted) CriUtfXor(utf);
        Buffer.BlockCopy(utf, 0, result, 16, utf.Length);
        maskedCount = masked;
        return result;
    }

    public static void WriteTocChunkInPlace(string cpkPath, long tocOffset, byte[] newTocChunk, long expectedCpkSize)
    {
        var fi = new FileInfo(cpkPath);
        if (fi.Length != expectedCpkSize)
            throw new InvalidOperationException($"{Path.GetFileName(cpkPath)} size is {fi.Length:N0}, expected {expectedCpkSize:N0}.");

        using (var fs = new FileStream(cpkPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            fs.Seek(tocOffset, SeekOrigin.Begin);
            fs.Write(newTocChunk, 0, newTocChunk.Length);
            fs.Flush(true);
        }

        if (new FileInfo(cpkPath).Length != expectedCpkSize)
            throw new IOException($"CPK file size unexpectedly changed while writing TOC for {cpkPath}!");
    }

    public static void ExtractEntry(CpkFileEntry entry, string destinationPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        using var src = new FileStream(entry.CpkFullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        src.Seek(entry.AbsoluteOffset, SeekOrigin.Begin);

        byte[] buffer = new byte[Math.Min(1024 * 1024, Math.Max(4096, (int)entry.FileSize))];
        long remaining = entry.FileSize;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int got = src.Read(buffer, 0, toRead);
            if (got <= 0) throw new EndOfStreamException($"Unexpected EOF reading {entry.RelativePath} from {entry.CpkFileName}");
            dst.Write(buffer, 0, got);
            remaining -= got;
        }
    }

    public static byte[] ReadEntryBytes(CpkFileEntry entry, int maxBytes = int.MaxValue)
    {
        int len = (int)Math.Min(entry.FileSize, maxBytes);
        byte[] data = new byte[len];
        using var src = new FileStream(entry.CpkFullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        src.Seek(entry.AbsoluteOffset, SeekOrigin.Begin);
        src.ReadExactly(data, 0, len);
        return data;
    }

    public static string InspectFileHeader(CpkFileEntry entry)
    {
        if (entry.FileSize == 0) return "Empty (0 bytes)";
        byte[] hdr = ReadEntryBytes(entry, 48);
        if (hdr.Length >= 20 && hdr[0] == '$' && hdr[1] == 'C' && hdr[2] == 'M' && hdr[3] == 'P')
        {
            uint decompSize = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(16, 4));
            string chunkTag = hdr.Length >= 36 ? Encoding.ASCII.GetString(hdr, 32, 4) : "????";
            return $"$CMP Archive (Uncompressed: {decompSize:N0} B, First chunk: {chunkTag})";
        }
        if (hdr.Length >= 4 && hdr[0] == 'A' && hdr[1] == 'F' && hdr[2] == 'S' && hdr[3] == '2')
            return "CriWare AFS2 Audio Bank (.awb)";
        if (hdr.Length >= 4 && hdr[0] == '@' && hdr[1] == 'U' && hdr[2] == 'T' && hdr[3] == 'F')
            return "CriWare @UTF Cue Sheet (.acb)";
        if (hdr.Length >= 4 && hdr[0] == 0x89 && hdr[1] == 'P' && hdr[2] == 'N' && hdr[3] == 'G')
            return "PNG Image";
        if (hdr.Length >= 8 && Encoding.ASCII.GetString(hdr, 0, 8) == "CRILAYLA")
            return "CRILAYLA Compressed";
        return $"Raw / Binary (Magic: {Convert.ToHexString(hdr.AsSpan(0, Math.Min(4, hdr.Length)))})";
    }

    private static bool IsUtfMagic(ReadOnlySpan<byte> span) =>
        span.Length >= 8 && span[0] == (byte)'@' && span[1] == (byte)'U' && span[2] == (byte)'T' && span[3] == (byte)'F';

    private static long GetLong(Dictionary<string, object?> row, string key)
    {
        if (!row.TryGetValue(key, out var val) || val == null) return 0;
        return Convert.ToInt64(val);
    }

    private static string GetString(Dictionary<string, object?> row, string key)
    {
        if (!row.TryGetValue(key, out var val) || val == null) return "";
        return val.ToString() ?? "";
    }

    private sealed class UtfTable
    {
        public int RowsOffset;
        public int StringsOffset;
        public int TableNameOffset;
        public int RowLength;
        public int FileNameColOffsetInRow = -1;
        public List<Dictionary<string, object?>> Rows = new();
        public List<Dictionary<string, int>> RowStringOffsets = new();
    }

    private static UtfTable ParseUtf(byte[] utf)
    {
        int tableSize = (int)BinaryPrimitives.ReadUInt32BigEndian(utf.AsSpan(4, 4));
        int bufLen = Math.Min(tableSize, utf.Length - 8);
        var buf = utf.AsSpan(8, bufLen);

        int rowsOff = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(0, 4));
        int stringsOff = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(4, 4));
        int dataOff = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(8, 4));
        int tableNameOff = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(12, 4));
        int numCols = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(16, 2));
        int rowLen = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(18, 2));
        int numRows = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(20, 4));

        string ReadCString(int relOff)
        {
            int start = 8 + stringsOff + relOff;
            int limit = 8 + bufLen;
            int end = start;
            while (end < limit && utf[end] != 0) end++;
            return Encoding.UTF8.GetString(utf, start, end - start);
        }

        var cols = new List<(string Name, int Type, int Storage, object? ConstVal, int ConstStrOff)>(numCols);
        int pos = 24;
        for (int c = 0; c < numCols; c++)
        {
            byte flags = buf[pos++];
            int nameOff = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(pos, 4));
            pos += 4;
            string colName = ReadCString(nameOff);
            int ctype = flags & 0x0f;
            int storage = flags & 0xf0;
            object? constVal = null;
            int constStrOff = -1;

            if (storage == 0x30)
            {
                (constVal, constStrOff, pos) = ReadValue(buf, pos, ctype, dataOff, ReadCString);
            }
            cols.Add((colName, ctype, storage, constVal, constStrOff));
        }

        int fnColOff = -1;
        {
            int curRowOff = 0;
            foreach (var col in cols)
            {
                if (col.Storage == 0x50)
                {
                    if (col.Name == "FileName") fnColOff = curRowOff;
                    curRowOff += ValueSize(col.Type);
                }
            }
        }

        var result = new UtfTable
        {
            RowsOffset = rowsOff,
            StringsOffset = stringsOff,
            TableNameOffset = tableNameOff,
            RowLength = rowLen,
            FileNameColOffsetInRow = fnColOff,
        };

        for (int r = 0; r < numRows; r++)
        {
            int rp = rowsOff + r * rowLen;
            var row = new Dictionary<string, object?>(numCols, StringComparer.Ordinal);
            var strOffs = new Dictionary<string, int>(2, StringComparer.Ordinal);
            foreach (var col in cols)
            {
                if (col.Storage == 0x30)
                {
                    row[col.Name] = col.ConstVal;
                    if (col.ConstStrOff >= 0) strOffs[col.Name] = col.ConstStrOff;
                }
                else if (col.Storage == 0x50)
                {
                    var (val, strOff, nextRp) = ReadValue(buf, rp, col.Type, dataOff, ReadCString);
                    rp = nextRp;
                    row[col.Name] = val;
                    if (strOff >= 0) strOffs[col.Name] = strOff;
                }
                else
                {
                    row[col.Name] = null;
                }
            }
            result.Rows.Add(row);
            result.RowStringOffsets.Add(strOffs);
        }

        return result;
    }

    private static int ValueSize(int ctype) => ctype switch
    {
        0 or 1 => 1,
        2 or 3 => 2,
        4 or 5 or 8 or 10 => 4,
        6 or 7 or 11 => 8,
        _ => throw new InvalidDataException($"Unknown @UTF column type: {ctype}")
    };

    private static (object? Value, int StrOff, int NextPos) ReadValue(
        ReadOnlySpan<byte> buf, int pos, int ctype, int dataOff, Func<int, string> readCString)
    {
        switch (ctype)
        {
            case 0: return (buf[pos], -1, pos + 1);
            case 1: return ((sbyte)buf[pos], -1, pos + 1);
            case 2: return (BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(pos, 2)), -1, pos + 2);
            case 3: return (BinaryPrimitives.ReadInt16BigEndian(buf.Slice(pos, 2)), -1, pos + 2);
            case 4: return (BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(pos, 4)), -1, pos + 4);
            case 5: return (BinaryPrimitives.ReadInt32BigEndian(buf.Slice(pos, 4)), -1, pos + 4);
            case 6: return (BinaryPrimitives.ReadUInt64BigEndian(buf.Slice(pos, 8)), -1, pos + 8);
            case 7: return (BinaryPrimitives.ReadInt64BigEndian(buf.Slice(pos, 8)), -1, pos + 8);
            case 8: return (BinaryPrimitives.ReadSingleBigEndian(buf.Slice(pos, 4)), -1, pos + 4);
            case 10:
                int so = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(pos, 4));
                return (readCString(so), so, pos + 4);
            case 11:
                int dOff = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(pos, 4));
                int dLen = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(pos + 4, 4));
                return (buf.Slice(dataOff + dOff, dLen).ToArray(), -1, pos + 8);
            default:
                throw new InvalidDataException($"Unknown @UTF column type: {ctype}");
        }
    }
}
