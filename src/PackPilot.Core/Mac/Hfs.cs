using System.Buffers.Binary;
using System.Text;

namespace PackPilot.Core.Mac;

/// <summary>A file or folder on an HFS+ volume. Paths start at the volume root, e.g. "Firefox.app/Contents/Info.plist".</summary>
public record HfsEntry(uint Id, uint ParentId, string Name, bool IsFolder, bool IsSymlink, bool IsCompressed, long Size, (uint Start, uint Count)[] Extents);

/// <summary>
/// Read-only HFS+ / HFSX reader: walks the catalog B-tree's leaf nodes to list every file and folder, and reads a file's
/// data fork through its extents. Enough to read app bundles in a disk image; it ignores journals, hard links, the
/// extents overflow file (files in more than 8 pieces) and HFS compression (reported, not decompressed).
/// </summary>
public sealed class Hfs
{
    const uint RootFolderId = 2;
    readonly PartitionStream _disk;
    readonly uint _blockSize;
    readonly Dictionary<uint, HfsEntry> _folders = new();
    readonly Dictionary<uint, List<HfsEntry>> _children = new();

    public static bool IsHfs(PartitionStream disk)
    {
        if (disk.Length < 1536) return false;
        var sig = disk.ReadAt(1024, 2);
        return (sig[0] == 'H' && sig[1] == '+') || (sig[0] == 'H' && sig[1] == 'X');
    }

    public Hfs(PartitionStream disk)
    {
        _disk = disk;
        var vh = disk.ReadAt(1024, 512);
        if (!(vh[0] == 'H' && (vh[1] == '+' || vh[1] == 'X'))) throw new InvalidDataException("Not an HFS+ volume.");
        _blockSize = BinaryPrimitives.ReadUInt32BigEndian(vh.AsSpan(40));
        if (_blockSize is < 512 or > 1024 * 1024) throw new InvalidDataException("HFS+ block size is invalid.");
        var catalog = ReadFork(vh.AsSpan(272, 80), "catalog");
        ReadCatalog(catalog);
    }

    byte[] ReadFork(ReadOnlySpan<byte> fork, string what)
    {
        long size = (long)BinaryPrimitives.ReadUInt64BigEndian(fork);
        if (size > 512L * 1024 * 1024) throw new InvalidDataException($"The HFS+ {what} file is too large.");
        var extents = Extents(fork[16..]);
        long covered = extents.Sum(e => (long)e.Count * _blockSize);
        if (covered < size) throw new NotSupportedException($"The HFS+ {what} file is fragmented beyond 8 extents.");
        var data = new byte[size];
        long pos = 0;
        foreach (var (start, count) in extents)
        {
            if (pos >= size) break;
            int n = (int)Math.Min((long)count * _blockSize, size - pos);
            _disk.ReadAt((long)start * _blockSize, data.AsSpan((int)pos, n));
            pos += n;
        }
        return data;
    }

    static (uint Start, uint Count)[] Extents(ReadOnlySpan<byte> e)
    {
        var list = new List<(uint, uint)>();
        for (int i = 0; i < 8; i++)
        {
            uint start = BinaryPrimitives.ReadUInt32BigEndian(e[(i * 8)..]), count = BinaryPrimitives.ReadUInt32BigEndian(e[(i * 8 + 4)..]);
            if (count == 0) break;
            list.Add((start, count));
        }
        return list.ToArray();
    }

    void ReadCatalog(byte[] cat)
    {
        if (cat.Length < 512) throw new InvalidDataException("The HFS+ catalog is empty.");
        int nodeSize = BinaryPrimitives.ReadUInt16BigEndian(cat.AsSpan(32));
        uint node = BinaryPrimitives.ReadUInt32BigEndian(cat.AsSpan(24));   // first leaf
        if (nodeSize < 512) throw new InvalidDataException("HFS+ catalog node size is invalid.");
        var seen = new HashSet<uint>();
        while (node != 0 && seen.Add(node))
        {
            if ((long)(node + 1) * nodeSize > cat.Length) throw new InvalidDataException("HFS+ catalog node is out of range.");
            var n = cat.AsSpan((int)(node * nodeSize), nodeSize);
            uint next = BinaryPrimitives.ReadUInt32BigEndian(n);
            if ((sbyte)n[8] != -1) break;   // not a leaf node
            int records = BinaryPrimitives.ReadUInt16BigEndian(n[10..]);
            for (int i = 0; i < records; i++)
            {
                int off = BinaryPrimitives.ReadUInt16BigEndian(n[(nodeSize - 2 * (i + 1))..]);
                Record(n[off..]);
            }
            node = next;
        }
    }

    void Record(ReadOnlySpan<byte> r)
    {
        int keyLen = BinaryPrimitives.ReadUInt16BigEndian(r);
        uint parent = BinaryPrimitives.ReadUInt32BigEndian(r[2..]);
        int nameLen = BinaryPrimitives.ReadUInt16BigEndian(r[6..]);
        var name = Encoding.BigEndianUnicode.GetString(r.Slice(8, nameLen * 2)).Normalize(NormalizationForm.FormC);
        var d = r[(2 + keyLen + ((2 + keyLen) & 1))..];
        short type = BinaryPrimitives.ReadInt16BigEndian(d);
        HfsEntry? e = null;
        if (type == 1)
        {
            e = new HfsEntry(BinaryPrimitives.ReadUInt32BigEndian(d[8..]), parent, name, true, false, false, 0, []);
            _folders[e.Id] = e;
        }
        else if (type == 2)
        {
            var mode = BinaryPrimitives.ReadUInt16BigEndian(d[42..]);
            byte ownerFlags = d[41];
            e = new HfsEntry(BinaryPrimitives.ReadUInt32BigEndian(d[8..]), parent, name, false, (mode & 0xF000) == 0xA000, (ownerFlags & 0x20) != 0,
                (long)BinaryPrimitives.ReadUInt64BigEndian(d[88..]), Extents(d[(88 + 16)..]));
        }
        if (e == null) return;
        if (!_children.TryGetValue(parent, out var list)) _children[parent] = list = new();
        list.Add(e);
    }

    public IReadOnlyList<HfsEntry> Children(uint folderId) => _children.TryGetValue(folderId, out var l) ? l : [];
    public IReadOnlyList<HfsEntry> RootItems => Children(RootFolderId);

    /// <summary>The entry at a path below <paramref name="folder"/> (e.g. "Contents/Info.plist"), or null.</summary>
    public HfsEntry? Find(HfsEntry folder, string path)
    {
        var cur = folder;
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!cur.IsFolder) return null;
            cur = Children(cur.Id).FirstOrDefault(c => c.Name == part);
            if (cur == null) return null;
        }
        return cur;
    }

    /// <summary>Bytes of a file's data fork, from <paramref name="offset"/>.</summary>
    public byte[] Read(HfsEntry f, long offset = 0, int? length = null)
    {
        if (f.IsFolder) throw new InvalidOperationException($"{f.Name} is a folder.");
        if (f.IsCompressed && f.Size == 0) throw new NotSupportedException($"{f.Name} is HFS-compressed, which PackPilot can't read.");
        long len = Math.Min(length ?? f.Size, Math.Max(0, f.Size - offset));
        if (len > 64 * 1024 * 1024) throw new InvalidDataException($"{f.Name} is too large to read.");
        var buf = new byte[len];
        long done = 0, fileStart = 0;
        foreach (var (start, count) in f.Extents)
        {
            long extLen = (long)count * _blockSize;
            long from = Math.Max(offset + done, fileStart);
            if (from < fileStart + extLen && done < len)
            {
                int n = (int)Math.Min(fileStart + extLen - from, len - done);
                _disk.ReadAt((long)start * _blockSize + (from - fileStart), buf.AsSpan((int)done, n));
                done += n;
            }
            fileStart += extLen;
        }
        if (done < len) throw new NotSupportedException($"{f.Name} is fragmented beyond 8 extents.");
        return buf;
    }
}
