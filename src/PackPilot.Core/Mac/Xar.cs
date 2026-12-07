using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace PackPilot.Core.Mac;

/// <summary>One file in a xar archive. Path uses '/' between folders.</summary>
public record XarEntry(string Path, string Type, long Offset, long Length, long Size, string Encoding);

/// <summary>
/// Reads xar archives, the container format of macOS flat installer packages (.pkg).
///   header (big-endian): "xar!", header size u16, version u16, TOC compressed length u64, TOC length u64, checksum algorithm u32
///   then the zlib-compressed XML table of contents, then the heap. Heap offsets in the TOC are relative to the heap start.
/// The heap starts with the TOC checksum and, when signed, the RSA signature over that checksum.
/// </summary>
public sealed class Xar : IDisposable
{
    readonly FileStream _fs;
    public XElement Toc { get; }
    public byte[] CompressedToc { get; }
    public long HeapStart { get; }
    /// <summary>1 = SHA-1, 2 = MD5, 3 = named in the TOC's checksum style (sha256, sha512).</summary>
    public uint ChecksumAlgorithm { get; }
    public List<XarEntry> Entries { get; } = new();

    public Xar(string path)
    {
        _fs = File.OpenRead(path);
        try
        {
            var h = new byte[28];
            _fs.ReadExactly(h);
            if (h[0] != 'x' || h[1] != 'a' || h[2] != 'r' || h[3] != '!') throw new InvalidDataException("Not a xar archive (no 'xar!' header).");
            int headerSize = U16(h, 4);
            long tocCompressed = (long)U64(h, 8);
            ChecksumAlgorithm = U32(h, 24);
            if (tocCompressed <= 0 || tocCompressed > 64 * 1024 * 1024) throw new InvalidDataException("The xar table of contents has an invalid size.");
            _fs.Position = headerSize;
            CompressedToc = new byte[tocCompressed];
            _fs.ReadExactly(CompressedToc);
            using (var z = new ZLibStream(new MemoryStream(CompressedToc), CompressionMode.Decompress))
                Toc = XElement.Load(z).Element("toc") ?? throw new InvalidDataException("The xar table of contents has no <toc>.");
            HeapStart = headerSize + tocCompressed;
            Walk(Toc, "");
        }
        catch { _fs.Dispose(); throw; }
    }

    void Walk(XElement parent, string prefix)
    {
        foreach (var f in parent.Elements("file"))
        {
            var path = prefix + (string?)f.Element("name");
            var data = f.Element("data");
            Entries.Add(new XarEntry(path, (string?)f.Element("type") ?? "file",
                Num(data?.Element("offset")), Num(data?.Element("length")), Num(data?.Element("size")),
                (string?)data?.Element("encoding")?.Attribute("style") ?? "application/octet-stream"));
            Walk(f, path + "/");
        }
    }

    public XarEntry? Find(string path) => Entries.FirstOrDefault(e => e.Type == "file" && e.Path == path);

    /// <summary>A file's contents, decoded. Files larger than <paramref name="maxSize"/> are refused (payloads are not needed).</summary>
    public byte[] Read(XarEntry e, long maxSize = 16 * 1024 * 1024)
    {
        if (e.Size > maxSize || e.Length > maxSize) throw new InvalidDataException($"{e.Path} is too large to read ({e.Size} bytes).");
        var raw = ReadHeap(e.Offset, (int)e.Length);
        if (e.Encoding.Contains("gzip"))   // xar's "gzip" is zlib
        {
            using var z = new ZLibStream(new MemoryStream(raw), CompressionMode.Decompress);
            using var ms = new MemoryStream();
            z.CopyTo(ms);
            return ms.ToArray();
        }
        if (e.Encoding.Contains("bzip2") || e.Encoding.Contains("lzma") || e.Encoding.Contains("xz"))
            throw new NotSupportedException($"{e.Path} uses {e.Encoding}, which PackPilot can't decompress.");
        return raw;
    }

    public byte[] ReadHeap(long offset, int length)
    {
        var buf = new byte[length];
        _fs.Position = HeapStart + offset;
        _fs.ReadExactly(buf);
        return buf;
    }

    /// <summary>Bytes after the last heap item: where a stapled notarization ticket goes.</summary>
    public byte[] Trailer(int max = 4)
    {
        long end = 0;
        foreach (var d in Toc.Descendants().Where(x => x.Element("offset") != null && x.Element("size") != null))
        {
            // <data> has length (stored size); checksum/signature use size.
            var len = Num(d.Element("length") ?? d.Element("size"));
            end = Math.Max(end, Num(d.Element("offset")) + len);
        }
        var start = HeapStart + end;
        if (start >= _fs.Length) return Array.Empty<byte>();
        var buf = new byte[(int)Math.Min(max, _fs.Length - start)];
        _fs.Position = start;
        _fs.ReadExactly(buf);
        return buf;
    }

    public HashAlgorithmName? ChecksumHash => ChecksumAlgorithm switch
    {
        1 => HashAlgorithmName.SHA1,
        2 => HashAlgorithmName.MD5,
        3 => ((string?)Toc.Element("checksum")?.Attribute("style"))?.ToLowerInvariant() switch
        {
            "sha256" => HashAlgorithmName.SHA256,
            "sha512" => HashAlgorithmName.SHA512,
            "sha1" => HashAlgorithmName.SHA1,
            _ => null,
        },
        _ => null,
    };

    static long Num(XElement? e) => long.TryParse((string?)e, out var n) ? n : 0;
    static int U16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
    static uint U32(byte[] b, int o) => (uint)((b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]);
    static ulong U64(byte[] b, int o) => ((ulong)U32(b, o) << 32) | U32(b, o + 4);

    public void Dispose() => _fs.Dispose();
}
