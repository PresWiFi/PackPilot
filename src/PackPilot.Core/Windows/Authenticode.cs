using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;

namespace PackPilot.Core.Windows;

/// <summary>
/// Checks an Authenticode signature on any OS, with results worded like Get-AuthenticodeSignature
/// ("Valid: CN=...", "NotSigned", "HashMismatch: ...", "NotTrusted: ..."), so the rest of PackPilot treats them the same.
/// When the chain only fails because this computer lacks the root certificate (common on macOS for Microsoft's
/// code-signing roots), the result starts with "not checked" instead of claiming the file is untrusted.
/// </summary>
public static class Authenticode
{
    const string TimestampOid = "1.3.6.1.4.1.311.3.3.1", CounterSignatureOid = "1.2.840.113549.1.9.6", CodeSigningOid = "1.3.6.1.5.5.7.3.3";

    public static string Check(string path)
    {
        try
        {
            if (Cfb.IsCfb(path))
            {
                using var msi = new MsiDatabase(path);
                var sig = msi.DigitalSignature();
                if (sig == null) return "NotSigned";
                return Verify(sig, alg => msi.ContentHash(alg), msi.HasSignatureEx ? "the MSI has an extended signature (MsiDigitalSignatureEx), which PackPilot can't check outside Windows" : null);
            }
            var pe = PeFile.Load(path);
            var blob = pe.SignatureBlob();
            return blob == null ? "NotSigned" : Verify(blob, pe.ImageHash, null);
        }
        catch (Exception ex) { return $"not checked ({ex.Message})"; }
    }

    static string Verify(byte[] blob, Func<HashAlgorithmName, byte[]> hashFile, string? cantVerifyHash)
    {
        var cms = new SignedCms();
        cms.Decode(blob);
        if (cms.SignerInfos.Count == 0) return "NotSigned";
        var signer = cms.SignerInfos[0];
        var cert = signer.Certificate;
        var subject = cert?.Subject ?? "unknown signer";

        // SpcIndirectDataContent ::= SEQUENCE { data SEQUENCE {...}, messageDigest DigestInfo SEQUENCE { alg, digest OCTET STRING } }
        var r = new AsnReader(cms.ContentInfo.Content, AsnEncodingRules.BER).ReadSequence();
        r.ReadEncodedValue();
        var di = r.ReadSequence();
        var algSeq = di.ReadSequence();
        var oid = algSeq.ReadObjectIdentifier();
        var expected = di.ReadOctetString();
        HashAlgorithmName? alg = oid switch
        {
            "1.3.14.3.2.26" => HashAlgorithmName.SHA1,
            "2.16.840.1.101.3.4.2.1" => HashAlgorithmName.SHA256,
            "2.16.840.1.101.3.4.2.2" => HashAlgorithmName.SHA384,
            "2.16.840.1.101.3.4.2.3" => HashAlgorithmName.SHA512,
            _ => null,
        };
        if (cantVerifyHash != null) return $"not checked (signed by {subject}; {cantVerifyHash})";
        if (alg == null) return $"not checked (signed by {subject} with an unknown digest {oid})";
        if (!hashFile(alg.Value).AsSpan().SequenceEqual(expected)) return $"HashMismatch: {subject}";

        try { signer.CheckSignature(true); }
        catch (CryptographicException) { return $"HashMismatch: {subject}"; }
        if (cert == null) return "NotTrusted: no signer certificate";

        bool timestamped = signer.UnsignedAttributes.Cast<CryptographicAttributeObject>()
            .Any(a => a.Oid.Value is TimestampOid or CounterSignatureOid);
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ExtraStore.AddRange(cms.Certificates);
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(CodeSigningOid));
        // A timestamped signature stays valid after the certificate expires, as on Windows.
        if (timestamped) chain.ChainPolicy.VerificationFlags |= X509VerificationFlags.IgnoreNotTimeValid;
        if (chain.Build(cert)) return $"Valid: {subject}";
        var problems = chain.ChainStatus.Select(s => s.Status)
            .Where(s => s != X509ChainStatusFlags.NoError && !(timestamped && s is X509ChainStatusFlags.NotTimeValid or X509ChainStatusFlags.NotTimeNested))
            .Distinct().ToList();
        if (problems.Count == 0) return $"Valid: {subject}";
        if (problems.All(s => s is X509ChainStatusFlags.UntrustedRoot or X509ChainStatusFlags.PartialChain))
            return $"not checked (signed by {subject}; the signature is intact, but this computer doesn't have the root certificate to confirm the issuer)";
        return $"NotTrusted: {subject} ({string.Join(", ", problems)})";
    }
}
