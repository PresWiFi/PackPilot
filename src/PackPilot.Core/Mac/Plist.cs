using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace PackPilot.Core.Mac;

/// <summary>
/// Reads Apple property lists, XML or binary ("bplist00"), into plain .NET values:
/// Dictionary&lt;string, object?&gt;, List&lt;object?&gt;, string, long, double, bool, byte[], DateTime.
/// </summary>
public static class Plist
{
    public static object? Parse(byte[] data)
    {
        if (data.Length >= 8 && Encoding.ASCII.GetString(data, 0, 8) == "bplist00") return new Binary(data).Root();
        var doc = XDocument.Parse(Encoding.UTF8.GetString(data).TrimStart('﻿'), LoadOptions.None);
        var first = doc.Root?.Elements().FirstOrDefault();
        return first == null ? null : Xml(first);
    }

    public static Dictionary<string, object?> ParseDict(byte[] data) =>
        Parse(data) as Dictionary<string, object?> ?? throw new InvalidDataException("The property list is not a dictionary.");

    public static string Str(this Dictionary<string, object?> d, string key) => d.TryGetValue(key, out var v) && v is string s ? s : "";

    static object? Xml(XElement e) => e.Name.LocalName switch
    {
        "dict" => XmlDict(e),
        "array" => e.Elements().Select(Xml).ToList(),
        "string" => e.Value,
        "integer" => long.Parse(e.Value.Trim(), CultureInfo.InvariantCulture),
        "real" => double.Parse(e.Value.Trim(), CultureInfo.InvariantCulture),
        "true" => true,
        "false" => false,
        "data" => Convert.FromBase64String(new string(e.Value.Where(c => !char.IsWhiteSpace(c)).ToArray())),
        "date" => DateTime.Parse(e.Value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal),
        _ => null,
    };

    static Dictionary<string, object?> XmlDict(XElement e)
    {
        var d = new Dictionary<string, object?>();
        var items = e.Elements().ToList();
        for (int i = 0; i + 1 < items.Count; i += 2)
            if (items[i].Name.LocalName == "key") d[items[i].Value] = Xml(items[i + 1]);
        return d;
    }

    sealed class Binary
    {
        readonly byte[] _b;
        readonly int _offSize, _refSize;
        readonly long _count, _top, _table;
        int _depth;

        public Binary(byte[] b)
        {
            _b = b;
            var t = b.AsSpan(b.Length - 32);
            _offSize = t[6]; _refSize = t[7];
            _count = (long)BinaryPrimitives.ReadUInt64BigEndian(t[8..]);
            _top = (long)BinaryPrimitives.ReadUInt64BigEndian(t[16..]);
            _table = (long)BinaryPrimitives.ReadUInt64BigEndian(t[24..]);
            if (_offSize is < 1 or > 8 || _refSize is < 1 or > 8 || _table >= b.Length) throw new InvalidDataException("Damaged binary property list.");
        }

        public object? Root() => Obj(_top);

        long Int(long pos, int size)
        {
            long v = 0;
            for (int i = 0; i < size; i++) v = (v << 8) | _b[pos + i];
            return v;
        }

        object? Obj(long index)
        {
            if (index < 0 || index >= _count || ++_depth > 64) throw new InvalidDataException("Damaged binary property list.");
            try
            {
                long pos = Int(_table + index * _offSize, _offSize);
                byte marker = _b[pos];
                int type = marker >> 4, info = marker & 0xF;
                long Len(ref long p)
                {
                    if (info != 0xF) return info;
                    int sz = 1 << (_b[p] & 0xF);
                    long n = Int(p + 1, sz);
                    p += 1 + sz;
                    return n;
                }
                long p = pos + 1;
                switch (type)
                {
                    case 0x0: return info switch { 0x8 => false, 0x9 => true, _ => null };
                    case 0x1: return Int(p, 1 << info);
                    case 0x2: return info == 2 ? BitConverter.Int32BitsToSingle((int)Int(p, 4)) : BitConverter.Int64BitsToDouble(Int(p, 8));
                    case 0x3: return new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(BitConverter.Int64BitsToDouble(Int(p, 8)));
                    case 0x4: { var n = Len(ref p); return _b.AsSpan((int)p, (int)n).ToArray(); }
                    case 0x5: { var n = Len(ref p); return Encoding.ASCII.GetString(_b, (int)p, (int)n); }
                    case 0x6: { var n = Len(ref p); return Encoding.BigEndianUnicode.GetString(_b, (int)p, (int)n * 2); }
                    case 0xA:
                    {
                        var n = Len(ref p);
                        var list = new List<object?>();
                        for (long i = 0; i < n; i++) list.Add(Obj(Int(p + i * _refSize, _refSize)));
                        return list;
                    }
                    case 0xD:
                    {
                        var n = Len(ref p);
                        var d = new Dictionary<string, object?>();
                        for (long i = 0; i < n; i++)
                        {
                            var key = Obj(Int(p + i * _refSize, _refSize)) as string ?? "";
                            d[key] = Obj(Int(p + (n + i) * _refSize, _refSize));
                        }
                        return d;
                    }
                    default: return null;
                }
            }
            finally { _depth--; }
        }
    }
}
