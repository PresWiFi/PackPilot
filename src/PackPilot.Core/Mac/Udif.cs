using System.Buffers.Binary;
using System.IO.Compression;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.Xz;

namespace PackPilot.Core.Mac;

/// <summary>One partition in a disk image, e.g. "disk image (Apple_HFS : 4)".</summary>
public record UdifPartition(string Name, long FirstSector, long SectorCount, IReadOnlyList<UdifChunk> Chunks);

/// <summary>A run of sectors stored one way: raw, zero, or compressed.</summary>
public record UdifChunk(uint Type, long Sector, long SectorCount, long FileOffset, long Length);

/// <summary>
/// Reads Apple disk images (UDIF .dmg): the "koly" trailer, the XML property list with one "blkx" table per partition,
/// and the chunks those tables point to. Supports raw, zlib (UDZO), bzip2 (UDBZ), xz/LZMA (ULMO) and ADC chunks.
/// LZFSE (ULFO) is not supported.
/// </summary>
public sealed class Udif : IDisposable
{
    public const uint Zero = 0, Raw = 1, Ignore = 2, Adc = 0x80000004, Zlib = 0x80000005, Bzip2 = 0x80000006,
                      Lzfse = 0x80000007, Lzma = 0x80000008, Comment = 0x7FFFFFFE, End = 0xFFFFFFFF;

    readonly FileStream _fs;
    public List<UdifPartition> Partitions { get; } = new();

    public Udif(string path)
    {
        _fs = File.OpenRead(path);
        try
        {
            if (_fs.Length < 512) throw new InvalidDataException("Too small to be a disk image.");
            var k = new byte[512];
            _fs.Position = _fs.Length - 512;
            _fs.ReadExactly(k);
            if (k[0] != 'k' || k[1] != 'o' || k[2] != 'l' || k[3] != 'y')
                throw new InvalidDataException("Not a UDIF disk image (no 'koly' trailer). Read-write or sparse images can't be uploaded to Intune either.");
            long dataFork = (long)BinaryPrimitives.ReadUInt64BigEndian(k.AsSpan(24));
            long xmlOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(k.AsSpan(216));
            long xmlLength = (long)BinaryPrimitives.ReadUInt64BigEndian(k.AsSpan(224));
            if (xmlLength <= 0 || xmlLength > 64 * 1024 * 1024 || xmlOffset + xmlLength > _fs.Length)
                throw new InvalidDataException("The disk image has no partition table (XML property list).");
            var xml = new byte[xmlLength];
            _fs.Position = xmlOffset;
            _fs.ReadExactly(xml);

            var plist = Plist.ParseDict(xml);
            var blkx = (plist.GetValueOrDefault("resource-fork") as Dictionary<string, object?>)?.GetValueOrDefault("blkx") as List<object?>
                       ?? throw new InvalidDataException("The disk image has no blkx table.");
            foreach (var entry in blkx.OfType<Dictionary<string, object?>>())
            {
                if (entry.GetValueOrDefault("Data") is not byte[] mish || mish.Length < 204 || mish[0] != 'm') continue;
                long first = (long)BinaryPrimitives.ReadUInt64BigEndian(mish.AsSpan(8));
                long count = (long)BinaryPrimitives.ReadUInt64BigEndian(mish.AsSpan(16));
                long dataOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(mish.AsSpan(24));
                int n = (int)BinaryPrimitives.ReadUInt32BigEndian(mish.AsSpan(200));
                var chunks = new List<UdifChunk>();
                for (int i = 0; i < n && 204 + 40 * (i + 1) <= mish.Length; i++)
                {
                    var c = mish.AsSpan(204 + 40 * i);
                    var type = BinaryPrimitives.ReadUInt32BigEndian(c);
                    if (type is Comment or End) continue;
                    chunks.Add(new UdifChunk(type,
                        (long)BinaryPrimitives.ReadUInt64BigEndian(c[8..]), (long)BinaryPrimitives.ReadUInt64BigEndian(c[16..]),
                        dataFork + dataOffset + (long)BinaryPrimitives.ReadUInt64BigEndian(c[24..]), (long)BinaryPrimitives.ReadUInt64BigEndian(c[32..])));
                }
                var name = entry.Str("Name");
                if (name.Length == 0) name = entry.Str("CFName");
                Partitions.Add(new UdifPartition(name, first, count, chunks.OrderBy(c => c.Sector).ToList()));
            }
        }
        catch { _fs.Dispose(); throw; }
    }

    /// <summary>Chunk types the image uses that PackPilot can't decompress, with a readable name.</summary>
    public static string? Unsupported(UdifPartition p) =>
        p.Chunks.Any(c => c.Type == Lzfse) ? "LZFSE (ULFO)" :
        p.Chunks.FirstOrDefault(c => c.Type is not (Zero or Raw or Ignore or Adc or Zlib or Bzip2 or Lzma)) is { } u ? $"type 0x{u.Type:X8}" : null;

    public PartitionStream Open(UdifPartition p) => new(this, p);

    internal byte[] ReadChunk(UdifChunk c)
    {
        long size = c.SectorCount * 512;
        if (size > 256L * 1024 * 1024) throw new InvalidDataException("A disk image chunk is unreasonably large.");
        var output = new byte[size];
        if (c.Type is Zero or Ignore) return output;
        var input = new byte[c.Length];
        _fs.Position = c.FileOffset;
        _fs.ReadExactly(input);
        if (c.Type == Raw) { input.AsSpan(0, (int)Math.Min(size, input.Length)).CopyTo(output); return output; }
        if (c.Type == Adc) { AdcDecode(input, output); return output; }
        using var ms = new MemoryStream(input);
        using Stream z = c.Type switch
        {
            Zlib => new ZLibStream(ms, CompressionMode.Decompress),
            Bzip2 => BZip2Stream.Create(ms, SharpCompress.Compressors.CompressionMode.Decompress, false),
            Lzma => new XZStream(ms),
            _ => throw new NotSupportedException($"Disk image chunk type 0x{c.Type:X8} is not supported."),
        };
        int read = 0;
        while (read < output.Length)
        {
            int n = z.Read(output, read, output.Length - read);
            if (n == 0) break;
            read += n;
        }
        return output;
    }

    /// <summary>Apple Data Compression: literal runs and back-references with 2- or 3-byte codes.</summary>
    static void AdcDecode(byte[] input, byte[] output)
    {
        int i = 0, o = 0;
        while (i < input.Length && o < output.Length)
        {
            byte b = input[i];
            if ((b & 0x80) != 0)
            {
                int len = (b & 0x7F) + 1;
                for (int k = 0; k < len && i + 1 + k < input.Length && o < output.Length; k++) output[o++] = input[i + 1 + k];
                i += len + 1;
                continue;
            }
            int count, offset;
            if ((b & 0x40) != 0) { count = (b & 0x3F) + 4; offset = (input[i + 1] << 8) | input[i + 2]; i += 3; }
            else { count = ((b & 0x3F) >> 2) + 3; offset = ((b & 0x3) << 8) | input[i + 1]; i += 2; }
            int from = o - offset - 1;
            if (from < 0) throw new InvalidDataException("Damaged ADC data.");
            for (int k = 0; k < count && o < output.Length; k++) output[o++] = output[from + k];
        }
    }

    public void Dispose() => _fs.Dispose();
}

/// <summary>Random access to one partition's bytes, decompressing chunks as needed (the last few are kept).</summary>
public sealed class PartitionStream
{
    readonly Udif _img;
    readonly UdifPartition _p;
    readonly Dictionary<UdifChunk, byte[]> _cache = new();
    readonly Queue<UdifChunk> _order = new();

    internal PartitionStream(Udif img, UdifPartition p) { _img = img; _p = p; }

    public long Length => _p.SectorCount * 512;

    public void ReadAt(long offset, Span<byte> dest)
    {
        while (dest.Length > 0)
        {
            long sector = offset / 512;
            var chunk = Find(sector) ?? throw new InvalidDataException($"Sector {sector} is outside the partition.");
            var data = Get(chunk);
            long within = offset - chunk.Sector * 512;
            int n = (int)Math.Min(dest.Length, data.Length - within);
            if (n <= 0) throw new InvalidDataException("Damaged disk image chunk table.");
            data.AsSpan((int)within, n).CopyTo(dest);
            dest = dest[n..];
            offset += n;
        }
    }

    public byte[] ReadAt(long offset, int length)
    {
        var buf = new byte[length];
        ReadAt(offset, buf);
        return buf;
    }

    UdifChunk? Find(long sector)
    {
        int lo = 0, hi = _p.Chunks.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            var c = _p.Chunks[mid];
            if (sector < c.Sector) hi = mid - 1;
            else if (sector >= c.Sector + c.SectorCount) lo = mid + 1;
            else return c;
        }
        return null;
    }

    byte[] Get(UdifChunk c)
    {
        if (_cache.TryGetValue(c, out var hit)) return hit;
        var data = _img.ReadChunk(c);
        _cache[c] = data;
        _order.Enqueue(c);
        if (_order.Count > 16) _cache.Remove(_order.Dequeue());
        return data;
    }
}
