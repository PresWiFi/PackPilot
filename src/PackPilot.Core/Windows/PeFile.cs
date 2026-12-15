using System.Buffers.Binary;
using System.Text;

namespace PackPilot.Core.Windows;

/// <summary>
/// Reads a Windows PE file (.exe/.dll) on any OS: version resource, icon and the Authenticode signature block.
/// FileVersionInfo only reads native version resources on Windows, so the Mac app uses this.
/// </summary>
public sealed class PeFile
{
    readonly byte[] _b;
    readonly int _pe, _opt, _optSize, _sections, _sectionCount;
    readonly bool _pe32Plus;

    public PeFile(byte[] bytes)
    {
        _b = bytes;
        if (_b.Length < 0x40 || _b[0] != 'M' || _b[1] != 'Z') throw new InvalidDataException("Not a PE file.");
        _pe = BinaryPrimitives.ReadInt32LittleEndian(_b.AsSpan(0x3C));
        if (_pe <= 0 || _pe + 24 > _b.Length || BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(_pe)) != 0x4550) throw new InvalidDataException("Not a PE file.");
        _sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(_b.AsSpan(_pe + 6));
        _optSize = BinaryPrimitives.ReadUInt16LittleEndian(_b.AsSpan(_pe + 20));
        _opt = _pe + 24;
        _pe32Plus = BinaryPrimitives.ReadUInt16LittleEndian(_b.AsSpan(_opt)) == 0x20B;
        _sections = _opt + _optSize;
    }

    public static PeFile Load(string path) => new(File.ReadAllBytes(path));

    int DataDirOffset(int index) => _opt + (_pe32Plus ? 112 : 96) + index * 8;
    public int ChecksumOffset => _opt + 64;
    public int CertTableDirOffset => DataDirOffset(4);

    (uint Rva, uint Size) DataDir(int index)
    {
        int o = DataDirOffset(index);
        return o + 8 > _b.Length ? (0, 0) : (BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(o)), BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(o + 4)));
    }

    int RvaToOffset(uint rva)
    {
        for (int i = 0; i < _sectionCount; i++)
        {
            int s = _sections + i * 40;
            if (s + 40 > _b.Length) break;
            uint va = BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(s + 12));
            uint vsize = BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(s + 8));
            uint raw = BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(s + 20));
            uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(s + 16));
            if (rva >= va && rva < va + Math.Max(vsize, rawSize)) return (int)(rva - va + raw);
        }
        return -1;
    }

    // ── Resources ─────────────────────────────────────────────────────────────
    /// <summary>Resource data entries: (type, name id or -1, data bytes). Language level flattened.</summary>
    List<(int Type, int Id, byte[] Data)> Resources()
    {
        var list = new List<(int, int, byte[])>();
        var (rva, size) = DataDir(2);
        if (rva == 0) return list;
        int root = RvaToOffset(rva);
        if (root < 0) return list;
        IEnumerable<(int Id, int Off, bool Dir)> Entries(int dir)
        {
            if (dir + 16 > _b.Length) yield break;
            int named = BinaryPrimitives.ReadUInt16LittleEndian(_b.AsSpan(dir + 12)), ids = BinaryPrimitives.ReadUInt16LittleEndian(_b.AsSpan(dir + 14));
            for (int i = 0; i < Math.Min(named + ids, 4096); i++)
            {
                int e = dir + 16 + i * 8;
                if (e + 8 > _b.Length) yield break;
                uint name = BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(e)), off = BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(e + 4));
                yield return ((name & 0x80000000) != 0 ? -1 : (int)name, root + (int)(off & 0x7FFFFFFF), (off & 0x80000000) != 0);
            }
        }
        foreach (var t in Entries(root).Where(x => x.Dir))
            foreach (var n in Entries(t.Off).Where(x => x.Dir))
                foreach (var l in Entries(n.Off).Where(x => !x.Dir))
                {
                    if (l.Off + 16 > _b.Length) continue;
                    uint dataRva = BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(l.Off));
                    int dataSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(l.Off + 4));
                    int off = RvaToOffset(dataRva);
                    if (off < 0 || dataSize <= 0 || off + dataSize > _b.Length) continue;
                    list.Add((t.Id, n.Id, _b.AsSpan(off, dataSize).ToArray()));
                }
        return list;
    }

    /// <summary>StringFileInfo values (ProductName, CompanyName, ProductVersion, FileVersion, FileDescription...).</summary>
    public Dictionary<string, string> VersionStrings()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var res = Resources().FirstOrDefault(r => r.Type == 16);
        if (res.Data == null) return result;
        var d = res.Data;
        // VS_VERSIONINFO → children: StringFileInfo → StringTable(s) → String(key, value). All blocks are 32-bit aligned.
        void Block(int start, int end, int depth, bool inStrings)
        {
            int pos = start;
            while (pos + 6 <= end && depth < 5)
            {
                int len = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(pos));
                int valLen = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(pos + 2));
                int type = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(pos + 4));
                if (len < 6 || pos + len > end) break;
                int keyStart = pos + 6, keyEnd = keyStart;
                while (keyEnd + 1 < pos + len && (d[keyEnd] != 0 || d[keyEnd + 1] != 0)) keyEnd += 2;
                var key = Encoding.Unicode.GetString(d, keyStart, keyEnd - keyStart);
                int valStart = Align(keyEnd + 2);
                if (depth == 0)
                    Block(Align(valStart + valLen), pos + len, 1, false);
                else if (depth == 1 && key == "StringFileInfo")
                    Block(valStart, pos + len, 2, true);
                else if (depth == 2 && inStrings)
                    Block(valStart, pos + len, 3, true);
                else if (depth == 3 && inStrings)
                {
                    // Some tools write wType 0 or a wrong wValueLength for strings, so read to the end of the block.
                    int chars = Math.Max(0, (pos + len - valStart) / 2);
                    var value = chars > 0 ? Encoding.Unicode.GetString(d, valStart, chars * 2).Split('\0')[0].Trim() : "";
                    if (!result.ContainsKey(key)) result[key] = value;
                }
                pos = Align(pos + len);
            }
        }
        Block(0, d.Length, 0, false);
        return result;
    }

    static int Align(int x) => (x + 3) & ~3;

    /// <summary>The largest icon group as .ico file bytes, or null.</summary>
    public byte[]? Icon()
    {
        var res = Resources();
        var icons = res.Where(r => r.Type == 3 && r.Id >= 0).GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First().Data);
        byte[]? best = null; long bestScore = -1;
        foreach (var g in res.Where(r => r.Type == 14))
        {
            var d = g.Data;
            if (d.Length < 6) continue;
            int count = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(4));
            var parts = new List<(byte[] Entry, byte[] Image)>();
            long score = 0;
            for (int i = 0; i < count && 6 + i * 14 + 14 <= d.Length; i++)
            {
                var e = d.AsSpan(6 + i * 14, 14);
                int id = BinaryPrimitives.ReadUInt16LittleEndian(e.Slice(12));
                if (!icons.TryGetValue(id, out var img)) continue;
                parts.Add((e.Slice(0, 12).ToArray(), img));
                int w = e[0] == 0 ? 256 : e[0];
                score = Math.Max(score, w * 100L + BinaryPrimitives.ReadUInt16LittleEndian(e.Slice(6)));
            }
            if (parts.Count == 0 || score <= bestScore) continue;
            using var ms = new MemoryStream();
            var hdr = new byte[6];
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(4), (ushort)parts.Count);
            ms.Write(hdr);
            int offset = 6 + parts.Count * 16;
            foreach (var (entry, img) in parts)
            {
                var dirEntry = new byte[16];
                entry.AsSpan(0, 8).CopyTo(dirEntry);
                BinaryPrimitives.WriteUInt32LittleEndian(dirEntry.AsSpan(8), (uint)img.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(dirEntry.AsSpan(12), (uint)offset);
                ms.Write(dirEntry);
                offset += img.Length;
            }
            foreach (var (_, img) in parts) ms.Write(img);
            best = ms.ToArray(); bestScore = score;
        }
        return best;
    }

    // ── Authenticode ──────────────────────────────────────────────────────────
    /// <summary>The PKCS#7 SignedData from the certificate table (WIN_CERTIFICATE type 2), or null when unsigned.</summary>
    public byte[]? SignatureBlob()
    {
        int o = CertTableDirOffset;
        if (o + 8 > _b.Length) return null;
        uint off = BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(o)), size = BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(o + 4));
        if (off == 0 || size < 8 || off + size > _b.Length) return null;
        int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan((int)off));
        int type = BinaryPrimitives.ReadUInt16LittleEndian(_b.AsSpan((int)off + 6));
        if (type != 2 || len < 8 || off + len > _b.Length) return null;
        return _b.AsSpan((int)off + 8, len - 8).ToArray();
    }

    /// <summary>
    /// The Authenticode image hash: the whole file except the checksum field, the certificate table directory entry
    /// and the certificate table itself (which sits at the end of the file).
    /// </summary>
    public byte[] ImageHash(System.Security.Cryptography.HashAlgorithmName alg)
    {
        using var h = System.Security.Cryptography.IncrementalHash.CreateHash(alg);
        int cs = ChecksumOffset, cd = CertTableDirOffset;
        uint certOff = BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(cd));
        int end = certOff > 0 && certOff <= _b.Length ? (int)certOff : _b.Length;
        h.AppendData(_b, 0, cs);
        h.AppendData(_b, cs + 4, cd - (cs + 4));
        h.AppendData(_b, cd + 8, end - (cd + 8));
        return h.GetHashAndReset();
    }
}
