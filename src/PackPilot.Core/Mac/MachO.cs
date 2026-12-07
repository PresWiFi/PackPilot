using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Security.Cryptography.X509Certificates;

namespace PackPilot.Core.Mac;

/// <summary>What an app's main executable says about itself.</summary>
public record MachOInfo(List<string> Architectures, bool HasCodeSignature, List<X509Certificate2> Certificates);

/// <summary>
/// Reads a Mach-O executable (thin or universal): its CPU architectures and the certificates in its code signature
/// (LC_CODE_SIGNATURE → SuperBlob → CMS blob → certificates). It does not verify the signature over the code itself.
/// </summary>
public static class MachO
{
    const uint FatMagic = 0xCAFEBABE, FatMagic64 = 0xCAFEBABF, Magic64 = 0xFEEDFACF, Magic32 = 0xFEEDFACE;
    const uint LcCodeSignature = 0x1D;
    const uint CsSuperBlob = 0xFADE0CC0, CsBlobWrapper = 0xFADE0B01, CsSlotSignature = 0x10000;

    /// <param name="read">Reads <c>length</c> bytes at an offset in the file.</param>
    public static MachOInfo Read(Func<long, int, byte[]> read, long fileSize)
    {
        var head = read(0, (int)Math.Min(4096, fileSize));
        var slices = new List<(long Offset, long Size)>();
        var arches = new List<string>();
        uint magicBe = BinaryPrimitives.ReadUInt32BigEndian(head);
        if (magicBe is FatMagic or FatMagic64)
        {
            int n = (int)BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4));
            if (n is < 1 or > 16) throw new InvalidDataException("Not a Mach-O universal binary.");
            int entry = magicBe == FatMagic ? 20 : 32;
            for (int i = 0; i < n; i++)
            {
                var a = head.AsSpan(8 + i * entry);
                arches.Add(Cpu(BinaryPrimitives.ReadUInt32BigEndian(a)));
                slices.Add(magicBe == FatMagic
                    ? (BinaryPrimitives.ReadUInt32BigEndian(a[8..]), BinaryPrimitives.ReadUInt32BigEndian(a[12..]))
                    : ((long)BinaryPrimitives.ReadUInt64BigEndian(a[8..]), (long)BinaryPrimitives.ReadUInt64BigEndian(a[16..])));
            }
        }
        else slices.Add((0, fileSize));

        // The code signature of the first slice (every slice is signed by the same identity).
        var (sliceOff, _) = slices[0];
        var mh = read(sliceOff, 4096);
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(mh);
        if (magic is not (Magic64 or Magic32)) throw new InvalidDataException("Not a Mach-O executable.");
        if (arches.Count == 0) arches.Add(Cpu(BinaryPrimitives.ReadUInt32LittleEndian(mh.AsSpan(4))));
        int ncmds = (int)BinaryPrimitives.ReadUInt32LittleEndian(mh.AsSpan(16));
        int sizeofcmds = (int)BinaryPrimitives.ReadUInt32LittleEndian(mh.AsSpan(20));
        int hdr = magic == Magic64 ? 32 : 28;
        if (hdr + sizeofcmds > mh.Length) mh = read(sliceOff, hdr + sizeofcmds);
        int p = hdr;
        for (int i = 0; i < ncmds && p + 8 <= mh.Length; i++)
        {
            uint cmd = BinaryPrimitives.ReadUInt32LittleEndian(mh.AsSpan(p));
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(mh.AsSpan(p + 4));
            if (cmd == LcCodeSignature)
            {
                uint dataoff = BinaryPrimitives.ReadUInt32LittleEndian(mh.AsSpan(p + 8));
                int datasize = (int)BinaryPrimitives.ReadUInt32LittleEndian(mh.AsSpan(p + 12));
                if (datasize is <= 0 or > 16 * 1024 * 1024) break;
                var blob = read(sliceOff + dataoff, datasize);
                return new MachOInfo(arches, true, Certificates(blob));
            }
            if (size < 8) break;
            p += size;
        }
        return new MachOInfo(arches, false, []);
    }

    static string Cpu(uint type) => type switch
    {
        0x01000007 => "x86_64",
        0x0100000C => "arm64",
        7 => "i386",
        _ => $"cpu 0x{type:X}",
    };

    /// <summary>Certificates in the CMS signature slot. Ad-hoc signatures have none.</summary>
    static List<X509Certificate2> Certificates(byte[] superBlob)
    {
        var certs = new List<X509Certificate2>();
        if (superBlob.Length < 12 || BinaryPrimitives.ReadUInt32BigEndian(superBlob) != CsSuperBlob) return certs;
        int count = (int)BinaryPrimitives.ReadUInt32BigEndian(superBlob.AsSpan(8));
        for (int i = 0; i < count && 12 + 8 * (i + 1) <= superBlob.Length; i++)
        {
            uint type = BinaryPrimitives.ReadUInt32BigEndian(superBlob.AsSpan(12 + 8 * i));
            int off = (int)BinaryPrimitives.ReadUInt32BigEndian(superBlob.AsSpan(16 + 8 * i));
            if (type != CsSlotSignature || off + 8 > superBlob.Length) continue;
            if (BinaryPrimitives.ReadUInt32BigEndian(superBlob.AsSpan(off)) != CsBlobWrapper) continue;
            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(superBlob.AsSpan(off + 4));
            if (len <= 8 || off + len > superBlob.Length) continue;
            certs.AddRange(CmsCertificates(superBlob.AsMemory(off + 8, len - 8)));
        }
        return certs;
    }

    /// <summary>ContentInfo { contentType, [0] SignedData { version, digestAlgorithms, encapContentInfo, [0] IMPLICIT certificates, ... } }.</summary>
    public static List<X509Certificate2> CmsCertificates(ReadOnlyMemory<byte> der)
    {
        var list = new List<X509Certificate2>();
        if (der.Length == 0) return list;
        var ci = new AsnReader(der, AsnEncodingRules.BER).ReadSequence();
        ci.ReadObjectIdentifier();
        var sd = ci.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0)).ReadSequence();
        sd.ReadInteger();
        sd.ReadSetOf();
        sd.ReadSequence();
        if (sd.HasData && sd.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 0)))
        {
            var set = sd.ReadSetOf(true, new Asn1Tag(TagClass.ContextSpecific, 0));
            while (set.HasData) list.Add(new X509Certificate2(set.ReadEncodedValue().ToArray()));
        }
        return list;
    }
}
