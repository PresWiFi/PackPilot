using System.Buffers.Binary;
using System.Text;

namespace PackPilot.Core.Windows;

/// <summary>A directory entry in a compound file: a storage (folder) or a stream (file).</summary>
public record CfbEntry(int Id, string Name, byte[] RawName, int Type, int Left, int Right, int Child, byte[] Clsid, uint Start, long Size)
{
    public bool IsStream => Type == 2;
    public bool IsStorage => Type is 1 or 5;
}

/// <summary>
/// Reads an OLE compound file (MS-CFB), the container format of .msi files, on any OS.
/// Header: 512 bytes; FAT sectors via the DIFAT; directory of 128-byte entries; streams under 4 KB live in the mini stream.
/// </summary>
public sealed class Cfb : IDisposable
{
    static readonly byte[] Magic = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };
    const uint EndOfChain = 0xFFFFFFFE, FreeSect = 0xFFFFFFFF;

    readonly Stream _s;
    readonly int _sectorSize, _miniSectorSize;
    readonly uint _miniCutoff;
    readonly uint[] _fat, _miniFat;
    readonly byte[] _miniStream;
    public IReadOnlyList<CfbEntry> Entries { get; }
    public CfbEntry Root => Entries[0];

    public static bool IsCfb(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            var b = new byte[8];
            return f.Read(b, 0, 8) == 8 && b.AsSpan().SequenceEqual(Magic);
        }
        catch { return false; }
    }

    public Cfb(string path) : this(File.OpenRead(path)) { }

    public Cfb(Stream s)
    {
        _s = s;
        var h = ReadAt(0, 512);
        if (!h.AsSpan(0, 8).SequenceEqual(Magic)) throw new InvalidDataException("Not a compound file (no OLE signature).");
        _sectorSize = 1 << BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(30));
        _miniSectorSize = 1 << BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(32));
        if (_sectorSize is not (512 or 4096)) throw new InvalidDataException($"Unexpected sector size {_sectorSize}.");
        uint fatSectors = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(44));
        uint dirStart = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(48));
        _miniCutoff = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(56));
        uint miniFatStart = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(60));
        uint difatStart = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(68));
        uint difatCount = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(72));

        // DIFAT: 109 entries in the header, then chained DIFAT sectors.
        var fatList = new List<uint>();
        for (int i = 0; i < 109; i++)
        {
            var v = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(76 + i * 4));
            if (v != FreeSect) fatList.Add(v);
        }
        var next = difatStart;
        for (uint n = 0; n < difatCount && next < EndOfChain; n++)
        {
            var d = ReadSector(next);
            int per = _sectorSize / 4 - 1;
            for (int i = 0; i < per; i++)
            {
                var v = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(i * 4));
                if (v != FreeSect) fatList.Add(v);
            }
            next = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(per * 4));
        }
        if (fatList.Count > fatSectors) fatList = fatList.Take((int)fatSectors).ToList();
        _fat = new uint[fatList.Count * (_sectorSize / 4)];
        for (int i = 0; i < fatList.Count; i++)
        {
            var sec = ReadSector(fatList[i]);
            for (int j = 0; j < _sectorSize / 4; j++) _fat[i * (_sectorSize / 4) + j] = BinaryPrimitives.ReadUInt32LittleEndian(sec.AsSpan(j * 4));
        }

        var dir = ReadChain(dirStart, -1);
        var entries = new List<CfbEntry>();
        for (int i = 0; i + 128 <= dir.Length; i += 128)
        {
            var e = dir.AsSpan(i, 128);
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(e.Slice(64));
            var raw = nameLen >= 2 ? e.Slice(0, Math.Min(nameLen, 64) - 2).ToArray() : Array.Empty<byte>();
            long size = _sectorSize == 512 ? BinaryPrimitives.ReadUInt32LittleEndian(e.Slice(120)) : (long)BinaryPrimitives.ReadUInt64LittleEndian(e.Slice(120));
            entries.Add(new CfbEntry(i / 128, Encoding.Unicode.GetString(raw), raw, e[66],
                BinaryPrimitives.ReadInt32LittleEndian(e.Slice(68)), BinaryPrimitives.ReadInt32LittleEndian(e.Slice(72)),
                BinaryPrimitives.ReadInt32LittleEndian(e.Slice(76)), e.Slice(80, 16).ToArray(),
                BinaryPrimitives.ReadUInt32LittleEndian(e.Slice(116)), size));
        }
        if (entries.Count == 0 || entries[0].Type != 5) throw new InvalidDataException("The compound file has no root entry.");
        Entries = entries;

        _miniStream = Root.Size > 0 ? ReadChain(Root.Start, Root.Size) : Array.Empty<byte>();
        var mf = miniFatStart < EndOfChain ? ReadChain(miniFatStart, -1) : Array.Empty<byte>();
        _miniFat = new uint[mf.Length / 4];
        for (int i = 0; i < _miniFat.Length; i++) _miniFat[i] = BinaryPrimitives.ReadUInt32LittleEndian(mf.AsSpan(i * 4));
    }

    /// <summary>The children of a storage (red-black tree walked in order).</summary>
    public List<CfbEntry> Children(CfbEntry storage)
    {
        var list = new List<CfbEntry>();
        var seen = new HashSet<int>();
        void Walk(int id)
        {
            if (id < 0 || id >= Entries.Count || !seen.Add(id)) return;
            var e = Entries[id];
            Walk(e.Left);
            list.Add(e);
            Walk(e.Right);
        }
        Walk(storage.Child);
        return list;
    }

    public CfbEntry? Find(string name, CfbEntry? storage = null) =>
        Children(storage ?? Root).FirstOrDefault(e => e.Name == name);

    public byte[] Read(CfbEntry e)
    {
        if (!e.IsStream || e.Size == 0) return Array.Empty<byte>();
        if (e.Size > 512L * 1024 * 1024) throw new InvalidDataException($"Stream {e.Name} is too large ({e.Size} bytes).");
        if (e.Size < _miniCutoff)
        {
            var buf = new byte[e.Size];
            int pos = 0;
            uint sec = e.Start;
            for (int guard = 0; pos < buf.Length && sec < EndOfChain && guard < _miniFat.Length + 1; guard++)
            {
                long off = (long)sec * _miniSectorSize;
                int n = (int)Math.Min(_miniSectorSize, buf.Length - pos);
                if (off + n > _miniStream.Length) throw new InvalidDataException("Mini stream entry out of range.");
                Buffer.BlockCopy(_miniStream, (int)off, buf, pos, n);
                pos += n;
                sec = sec < _miniFat.Length ? _miniFat[sec] : EndOfChain;
            }
            return buf;
        }
        return ReadChain(e.Start, e.Size);
    }

    byte[] ReadChain(uint start, long size)
    {
        using var ms = new MemoryStream();
        var sec = start;
        for (int guard = 0; sec < EndOfChain && guard <= _fat.Length; guard++)
        {
            ms.Write(ReadSector(sec));
            if (size >= 0 && ms.Length >= size) break;
            sec = sec < _fat.Length ? _fat[sec] : EndOfChain;
        }
        var all = ms.ToArray();
        return size >= 0 && all.Length > size ? all[..(int)size] : all;
    }

    byte[] ReadSector(uint sec) => ReadAt((long)(sec + 1) * _sectorSize, _sectorSize);

    byte[] ReadAt(long offset, int count)
    {
        var buf = new byte[count];
        _s.Position = offset;
        int read = 0;
        while (read < count)
        {
            int n = _s.Read(buf, read, count - read);
            if (n == 0) break;
            read += n;
        }
        return buf;
    }

    public void Dispose() => _s.Dispose();
}
