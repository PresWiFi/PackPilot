using System.Buffers.Binary;
using System.Text;

namespace PackPilot.Core.Windows;

/// <summary>
/// Reads an .msi's tables without msi.dll, so PackPilot can read MSIs on a Mac.
/// Layout (as documented by Wine's msi implementation): table streams have compressed names prefixed with U+4840;
/// strings live in _StringPool/_StringData; each table is stored column by column; _Tables and _Columns describe the rest.
/// </summary>
public sealed class MsiDatabase : IDisposable
{
    const int TypeString = 0x0800, TypeValid = 0x0100, TypeNullable = 0x1000;

    record Column(string Name, int Number, int Type)
    {
        public bool IsString => (Type & TypeString) != 0 && !IsBinary;
        public bool IsBinary => (Type & ~TypeNullable) == (TypeString | TypeValid);
    }

    readonly Cfb _cfb;
    readonly Dictionary<string, CfbEntry> _streams = new(StringComparer.Ordinal);
    readonly List<string?> _strings = new() { null };
    readonly int _strRef;
    readonly Dictionary<string, List<Column>> _columns = new(StringComparer.Ordinal);

    static MsiDatabase() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public MsiDatabase(string path)
    {
        _cfb = new Cfb(path);
        foreach (var e in _cfb.Children(_cfb.Root).Where(e => e.IsStream)) _streams[DecodeName(e.Name)] = e;

        // String pool: 4-byte header (code page, high bit = 3-byte string references), then (length, refcount) pairs.
        var pool = ReadStream("!_StringPool") ?? throw new InvalidDataException("The MSI has no string pool.");
        var data = ReadStream("!_StringData") ?? Array.Empty<byte>();
        uint header = pool.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(pool) : 0;
        _strRef = (header & 0x80000000) != 0 ? 3 : 2;
        int codePage = (int)(header & 0xFFFF);
        Encoding enc;
        try { enc = codePage == 0 ? Encoding.GetEncoding(1252) : Encoding.GetEncoding(codePage); }
        catch { enc = Encoding.UTF8; }
        int offset = 0;
        for (int i = 4; i + 4 <= pool.Length; i += 4)
        {
            int len = BinaryPrimitives.ReadUInt16LittleEndian(pool.AsSpan(i));
            int refs = BinaryPrimitives.ReadUInt16LittleEndian(pool.AsSpan(i + 2));
            if (len == 0 && refs != 0 && i + 8 <= pool.Length)
            {
                // Over 64 KB: the next entry holds the real length (low word first).
                i += 4;
                len = BinaryPrimitives.ReadUInt16LittleEndian(pool.AsSpan(i)) | (BinaryPrimitives.ReadUInt16LittleEndian(pool.AsSpan(i + 2)) << 16);
            }
            if (len == 0) { _strings.Add(refs == 0 ? null : ""); continue; }
            if (offset + len > data.Length) break;
            _strings.Add(enc.GetString(data, offset, len));
            offset += len;
        }

        // _Columns: Table (string), Number (i2), Name (string), Type (i2).
        // String columns carry a width (here 64); a string-typed column with width 0 is a binary stream column.
        var cols = new List<Column> { new("Table", 1, TypeString | TypeValid | 64), new("Number", 2, 2), new("Name", 3, TypeString | TypeValid | 64), new("Type", 4, 2) };
        foreach (var row in ReadRows("_Columns", cols))
        {
            var table = row[0] as string ?? "";
            if (table.Length == 0) continue;
            if (!_columns.TryGetValue(table, out var list)) _columns[table] = list = new List<Column>();
            list.Add(new Column(row[2] as string ?? "", Convert.ToInt32(row[1] ?? 0) & 0x7FFF, Convert.ToInt32(row[3] ?? 0) & 0xFFFF));
        }
        foreach (var l in _columns.Values) l.Sort((a, b) => a.Number.CompareTo(b.Number));
    }

    public bool HasTable(string name) => _columns.ContainsKey(name);

    /// <summary>Rows of a table as name → value (string, int or null). Binary columns hold the name of their stream.</summary>
    public List<Dictionary<string, object?>> Table(string name)
    {
        if (!_columns.TryGetValue(name, out var cols)) return new();
        return ReadRows(name, cols).Select(r =>
        {
            var d = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (int i = 0; i < cols.Count; i++) d[cols[i].Name] = r[i];
            return d;
        }).ToList();
    }

    public Dictionary<string, string> Properties() =>
        Table("Property").Where(r => r.GetValueOrDefault("Property") is string)
            .GroupBy(r => (string)r["Property"]!).ToDictionary(g => g.Key, g => g.First().GetValueOrDefault("Value") as string ?? "");

    /// <summary>A binary column's data: stored in a stream named "Table.Key".</summary>
    public byte[]? Binary(string table, string key) => ReadStream($"{table}.{key}");

    /// <summary>Summary Information property 7 (Template), e.g. "x64;1033".</summary>
    public string Template() => SummaryString(7);

    public string SummaryString(int pid)
    {
        if (_cfb.Find("\u0005SummaryInformation") is not { } e) return "";
        var b = _cfb.Read(e);
        if (b.Length < 48) return "";
        int sectionOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(44));
        if (sectionOffset + 8 > b.Length) return "";
        int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(sectionOffset + 4));
        for (int i = 0; i < count && sectionOffset + 8 + i * 8 + 8 <= b.Length; i++)
        {
            int id = (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(sectionOffset + 8 + i * 8));
            int off = sectionOffset + (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(sectionOffset + 12 + i * 8));
            if (id != pid || off + 8 > b.Length) continue;
            int type = (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(off));
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(off + 4));
            if (type != 30 || off + 8 + len > b.Length) return "";
            return Encoding.Latin1.GetString(b, off + 8, len).TrimEnd('\0');
        }
        return "";
    }

    /// <summary>The Authenticode signature stream, or null when the MSI isn't signed.</summary>
    public byte[]? DigitalSignature() => _cfb.Find("\u0005DigitalSignature") is { } e ? _cfb.Read(e) : null;

    public bool HasSignatureEx => _cfb.Find("\u0005MsiDigitalSignatureEx") != null;

    /// <summary>
    /// The Authenticode hash of an MSI: every stream's content in name order (raw UTF-16 names compared bytewise),
    /// storages recursively, each storage followed by its CLSID; the signature streams themselves are left out.
    /// </summary>
    public byte[] ContentHash(System.Security.Cryptography.HashAlgorithmName alg)
    {
        using var h = System.Security.Cryptography.IncrementalHash.CreateHash(alg);
        void Dir(CfbEntry storage, bool root)
        {
            var kids = _cfb.Children(storage);
            kids.Sort((a, b) =>
            {
                int n = Math.Min(a.RawName.Length, b.RawName.Length);
                int c = a.RawName.AsSpan(0, n).SequenceCompareTo(b.RawName.AsSpan(0, n));
                return c != 0 ? c : a.RawName.Length.CompareTo(b.RawName.Length);
            });
            foreach (var k in kids)
            {
                if (root && k.Name is "\u0005DigitalSignature" or "\u0005MsiDigitalSignatureEx") continue;
                if (k.IsStream) h.AppendData(_cfb.Read(k));
                else if (k.IsStorage) Dir(k, false);
            }
            h.AppendData(storage.Clsid);
        }
        Dir(_cfb.Root, true);
        return h.GetHashAndReset();
    }

    byte[]? ReadStream(string decodedName) => _streams.TryGetValue(decodedName, out var e) ? _cfb.Read(e) : null;

    List<object?[]> ReadRows(string table, List<Column> cols)
    {
        var rows = new List<object?[]>();
        var b = ReadStream("!" + table);
        if (b == null || b.Length == 0) return rows;
        var widths = cols.Select(c => c.IsBinary ? 2 : c.IsString ? _strRef : (c.Type & 0xFF) <= 2 ? 2 : 4).ToArray();
        int rowSize = widths.Sum();
        if (rowSize == 0) return rows;
        int count = b.Length / rowSize;
        for (int r = 0; r < count; r++) rows.Add(new object?[cols.Count]);
        int pos = 0;
        for (int c = 0; c < cols.Count; c++)
        {
            for (int r = 0; r < count; r++)
            {
                int w = widths[c];
                object? v;
                if (cols[c].IsString)
                {
                    int id = w == 3 ? b[pos] | (b[pos + 1] << 8) | (b[pos + 2] << 16) : BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(pos));
                    v = id > 0 && id < _strings.Count ? _strings[id] : null;
                }
                else if (cols[c].IsBinary) v = null;
                else if (w == 2)
                {
                    int raw = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(pos));
                    v = raw == 0 ? null : raw - 0x8000;
                }
                else
                {
                    uint raw = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(pos));
                    v = raw == 0 ? null : (int)(raw - 0x80000000);
                }
                rows[r][c] = v;
                pos += w;
            }
        }
        return rows;
    }

    /// <summary>Stream names pack two characters of [0-9A-Za-z._] into one code point; tables start with U+4840 ("!").</summary>
    public static string DecodeName(string name)
    {
        const string mime = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz._";
        var sb = new StringBuilder();
        foreach (char ch in name)
        {
            if (ch == 0x4840) sb.Append('!');
            else if (ch >= 0x4800 && ch < 0x4840) sb.Append(mime[ch - 0x4800]);
            else if (ch >= 0x3800 && ch < 0x4800)
            {
                int v = ch - 0x3800;
                sb.Append(mime[v & 0x3F]).Append(mime[(v >> 6) & 0x3F]);
            }
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    public void Dispose() => _cfb.Dispose();
}
