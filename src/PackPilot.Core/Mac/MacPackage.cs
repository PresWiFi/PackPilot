using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;

namespace PackPilot.Core.Mac;

/// <summary>An app bundle the package installs: what Intune checks to decide the app is installed.</summary>
public record MacBundle(string Id, string Version, string Path);

/// <summary>The signature PackPilot checked: the installer's (.pkg) or the app's code signature (.dmg).</summary>
public class MacSignature
{
    public bool Signed { get; set; }
    /// <summary>True when the signature's cryptographic integrity was checked (the .pkg table of contents). App code signatures are not.</summary>
    public bool IntegrityChecked { get; set; }
    /// <summary>The signature matches the signed data, so it hasn't been changed since signing.</summary>
    public bool Intact { get; set; }
    public string Signer { get; set; } = "";
    public string Organization { get; set; } = "";
    public string TeamId { get; set; } = "";
    /// <summary>"Developer ID Installer" or "Developer ID Application" when the certificate carries Apple's marker for it.</summary>
    public string DeveloperIdKind { get; set; } = "";
    /// <summary>The certificate chains to Apple Root CA.</summary>
    public bool ChainsToApple { get; set; }
    public DateTime? Expires { get; set; }
    public bool Expired => Expires is { } e && e < DateTime.UtcNow;
    public string Problem { get; set; } = "";

    public string Summary =>
        !Signed ? "not signed" :
        Signer.Length == 0 ? "ad-hoc signed (no certificate)" :
        $"{Signer}" + (ChainsToApple ? ", chains to Apple Root CA" : ", NOT issued by Apple") +
        (IntegrityChecked ? (Intact ? ", signature verified" : ", SIGNATURE DOES NOT MATCH") : "") +
        (Expires is { } e ? $", certificate {(Expired ? "expired" : "valid until")} {e:yyyy-MM-dd}" : "");
}

/// <summary>What PackPilot reads from a macOS installer package (.pkg) or disk image (.dmg).</summary>
public class MacInfo
{
    /// <summary>"pkg" or "dmg".</summary>
    public string Format { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>The apps Intune should look for, primary app first. For a .pkg, only apps that install by default.</summary>
    public List<MacBundle> Apps { get; set; } = new();
    /// <summary>Component packages (identifier → install location) that install by default (.pkg).</summary>
    public List<string> Components { get; set; } = new();
    public List<string> Scripts { get; set; } = new();
    /// <summary>macOS version, e.g. "12.0"; empty when the package doesn't say.</summary>
    public string MinimumOs { get; set; } = "";
    public string Architectures { get; set; } = "";
    public MacSignature Signature { get; set; } = new();
    public bool NotarizationStapled { get; set; }
    /// <summary>Things to check before uploading, in plain words.</summary>
    public List<string> Warnings { get; set; } = new();
    /// <summary>Why the contents couldn't be read (the bundle ID and version then have to be entered by hand).</summary>
    public string ReadError { get; set; } = "";

    public string Version => Apps.FirstOrDefault()?.Version ?? "";
}

public static class MacPackage
{
    /// <summary>SHA-256 of Apple Root CA (2006, valid to 2035), the anchor of Developer ID certificates.</summary>
    public const string AppleRootCaSha256 = "B0B1730ECBC7FF4505142C49F1295E6EDA6BCAED7E2C68C5BE91B5A11001F024";

    const string DeveloperIdInstallerOid = "1.2.840.113635.100.6.1.14";
    const string DeveloperIdApplicationOid = "1.2.840.113635.100.6.1.13";
    static readonly XNamespace Ds = "http://www.w3.org/2000/09/xmldsig#";

    public static MacInfo Read(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pkg" or ".mpkg" => ReadPkg(path),
        ".dmg" => ReadDmg(path),
        _ => throw new NotSupportedException("Not a .pkg or .dmg file."),
    };

    // ── .pkg ──────────────────────────────────────────────────────────────────
    public static MacInfo ReadPkg(string path)
    {
        using var xar = new Xar(path);
        var info = new MacInfo { Format = "pkg" };

        // Component packages: identifier -> PackageInfo. A product archive has one per folder; a component package has one at the top.
        var components = new Dictionary<string, XElement>();
        foreach (var e in xar.Entries.Where(e => e.Type == "file" && (e.Path == "PackageInfo" || e.Path.EndsWith("/PackageInfo"))))
        {
            var pi = XElement.Parse(Encoding.UTF8.GetString(xar.Read(e)));
            components[(string?)pi.Attribute("identifier") ?? ""] = pi;
        }

        var dist = xar.Find("Distribution") is { } d ? XElement.Parse(Encoding.UTF8.GetString(xar.Read(d))) : null;
        IEnumerable<string> installed;
        if (dist != null)
        {
            info.Title = ((string?)dist.Element("title") ?? "").Trim();
            info.Architectures = (string?)dist.Element("options")?.Attribute("hostArchitectures") ?? "";
            info.MinimumOs = (string?)dist.Descendants("allowed-os-versions").Elements("os-version").FirstOrDefault()?.Attribute("min") ?? "";
            installed = DefaultComponents(dist, components.Keys);
        }
        else installed = components.Keys;

        var candidates = new List<MacBundle>();
        foreach (var id in installed)
        {
            if (!components.TryGetValue(id, out var pi)) continue;
            var location = (string?)pi.Attribute("install-location") ?? "/";
            info.Components.Add($"{id} → {location}");
            foreach (var s in pi.Element("scripts")?.Elements() ?? [])
                info.Scripts.Add($"{s.Name.LocalName} ({id})");

            // Distribution lists the bundles it checks (bundle-version); PackageInfo lists every bundle in the payload.
            var bundles = dist?.Elements("pkg-ref").Where(r => (string?)r.Attribute("id") == id)
                              .SelectMany(r => r.Descendants("bundle")).Where(b => b.Attribute("path") != null).ToList();
            if (bundles is not { Count: > 0 }) bundles = pi.Elements("bundle").ToList();
            foreach (var b in bundles)
            {
                var rel = ((string?)b.Attribute("path") ?? "").TrimStart('.', '/');
                candidates.Add(new MacBundle((string?)b.Attribute("id") ?? "",
                    (string?)b.Attribute("CFBundleShortVersionString") ?? (string?)b.Attribute("CFBundleVersion") ?? "",
                    location.TrimEnd('/') + "/" + rel));
            }
        }

        // Apps only, not apps inside other apps; prefer the ones in /Applications (what users see, and what Intune lists).
        var apps = candidates.Where(b => b.Path.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && b.Id.Length > 0)
                             .Where(b => !candidates.Any(o => o != b && o.Path.EndsWith(".app") && b.Path.StartsWith(o.Path + "/")))
                             .DistinctBy(b => b.Id).ToList();
        var inApplications = apps.Where(b => b.Path.StartsWith("/Applications/")).ToList();
        info.Apps.AddRange(inApplications.Count > 0 ? inApplications : apps);
        if (info.Title.Length == 0 && info.Apps.Count > 0) info.Title = Path.GetFileNameWithoutExtension(info.Apps[0].Path);

        info.Signature = CheckPkgSignature(xar);
        var trailer = xar.Trailer();
        info.NotarizationStapled = trailer.Length == 4 && Encoding.ASCII.GetString(trailer) == "t8lr";

        if (info.Apps.Count == 0)
            info.Warnings.Add("No app bundles found. Intune needs at least one bundle ID to detect the install; enter it by hand.");
        SignatureWarnings(info, "Developer ID Installer");
        if (info.Scripts.Count > 0)
            info.Warnings.Add($"The package runs scripts during install ({string.Join(", ", info.Scripts)}).");
        return info;
    }

    /// <summary>Component IDs a default install puts on the Mac: those whose choice isn't switched off by default.</summary>
    static List<string> DefaultComponents(XElement dist, IEnumerable<string> known)
    {
        var off = new HashSet<string>();
        foreach (var choice in dist.Elements("choice"))
        {
            // selected / start_selected can be JavaScript; only a literal "false" means off.
            bool isOff = (string?)choice.Attribute("start_selected") == "false" || (string?)choice.Attribute("selected") == "false";
            if (!isOff) continue;
            foreach (var r in choice.Elements("pkg-ref")) off.Add((string?)r.Attribute("id") ?? "");
        }
        var referenced = dist.Elements("choice").SelectMany(c => c.Elements("pkg-ref")).Select(r => (string?)r.Attribute("id") ?? "").ToHashSet();
        return known.Where(id => !off.Contains(id) && (referenced.Count == 0 || referenced.Contains(id))).ToList();
    }

    /// <summary>
    /// The xar RSA signature: the TOC checksum (stored at the start of the heap) signed with the first certificate's key.
    /// Checks the checksum, the signature, the chain to Apple Root CA and the Developer ID Installer marker.
    /// </summary>
    public static MacSignature CheckPkgSignature(Xar xar)
    {
        var result = new MacSignature();
        var sigEl = xar.Toc.Element("signature");
        if (sigEl == null) return result;
        result.Signed = true;
        result.IntegrityChecked = true;

        var certs = sigEl.Descendants(Ds + "X509Certificate").Select(c => new X509Certificate2(Convert.FromBase64String(c.Value.Trim()))).ToList();
        if (certs.Count == 0) { result.Problem = "The signature has no certificate."; return result; }
        var leaf = certs[0];

        var ckEl = xar.Toc.Element("checksum");
        var hash = xar.ChecksumHash;
        if (ckEl == null || hash == null) result.Problem = "Unknown checksum type.";
        else
        {
            var stored = xar.ReadHeap(long.Parse((string)ckEl.Element("offset")!), int.Parse((string)ckEl.Element("size")!));
            var actual = hash.Value.Name switch
            {
                "SHA1" => SHA1.HashData(xar.CompressedToc),
                "SHA256" => SHA256.HashData(xar.CompressedToc),
                "SHA512" => SHA512.HashData(xar.CompressedToc),
                _ => MD5.HashData(xar.CompressedToc),
            };
            var sig = xar.ReadHeap(long.Parse((string)sigEl.Element("offset")!), int.Parse((string)sigEl.Element("size")!));
            using var rsa = leaf.GetRSAPublicKey();
            if (!stored.SequenceEqual(actual)) result.Problem = "The table of contents checksum is wrong.";
            else if (rsa == null) result.Problem = "The certificate has no RSA key.";
            else if (!rsa.VerifyHash(stored, sig, hash.Value, RSASignaturePadding.Pkcs1)) result.Problem = "The RSA signature does not verify.";
            else result.Intact = true;
        }
        CheckCertificate(result, leaf, certs);
        return result;
    }

    // ── .dmg ──────────────────────────────────────────────────────────────────
    public static MacInfo ReadDmg(string path)
    {
        var info = new MacInfo { Format = "dmg", Title = Path.GetFileNameWithoutExtension(path) };
        using var img = new Udif(path);
        var hfs = OpenVolume(img, out var error);
        if (hfs == null)
        {
            info.ReadError = error;
            info.Warnings.Add(info.ReadError + " Enter the bundle ID and version by hand (from the app's Info.plist).");
            return info;
        }

        var pkgs = hfs.RootItems.Where(e => !e.IsSymlink && (e.Name.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".mpkg", StringComparison.OrdinalIgnoreCase))).ToList();
        var minOs = new List<string>();
        bool first = true;
        foreach (var app in hfs.RootItems.Where(e => e.IsFolder && e.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            var plistFile = hfs.Find(app, "Contents/Info.plist");
            if (plistFile == null) { info.Warnings.Add($"{app.Name} has no Contents/Info.plist."); continue; }
            Dictionary<string, object?> pl;
            try { pl = Plist.ParseDict(hfs.Read(plistFile)); }
            catch (Exception ex) { info.Warnings.Add($"Could not read {app.Name}'s Info.plist: {ex.Message}"); continue; }
            var id = pl.Str("CFBundleIdentifier");
            var version = pl.Str("CFBundleShortVersionString");
            if (version.Length == 0) version = pl.Str("CFBundleVersion");
            info.Apps.Add(new MacBundle(id, version, "/Applications/" + app.Name));
            if (pl.Str("LSMinimumSystemVersion") is { Length: > 0 } m) minOs.Add(m);

            // The first app's executable: architectures and who signed it.
            if (!first) continue;
            first = false;
            var name = pl.Str("CFBundleDisplayName");
            if (name.Length == 0) name = pl.Str("CFBundleName");
            if (name.Length > 0) info.Title = name;
            info.NotarizationStapled = hfs.Find(app, "Contents/CodeResources") is { IsFolder: false };
            var exeName = pl.Str("CFBundleExecutable");
            var exe = exeName.Length > 0 ? hfs.Find(app, "Contents/MacOS/" + exeName) : null;
            if (exe == null) { info.Warnings.Add($"{app.Name}'s executable was not found, so its signature wasn't checked."); continue; }
            try
            {
                var mo = MachO.Read((off, len) => hfs.Read(exe, off, len), exe.Size);
                info.Architectures = string.Join(",", mo.Architectures);
                info.Signature = AppSignature(mo);
            }
            catch (Exception ex) { info.Warnings.Add($"Could not read {app.Name}'s signature: {ex.Message}"); }
        }
        info.MinimumOs = minOs.OrderByDescending(v => Version.TryParse(Pad(v), out var x) ? x : new Version(0, 0)).FirstOrDefault() ?? "";

        if (pkgs.Count > 0)
            info.Warnings.Add($"The disk image contains {string.Join(", ", pkgs.Select(p => p.Name))}. Intune's DMG app type only copies .app bundles to /Applications; " +
                              "upload the .pkg itself instead (copy it out of the disk image on a Mac).");
        if (info.Apps.Count == 0)
            info.Warnings.Add("No .app bundles at the top of the disk image. Intune's DMG app type needs at least one.");
        else
            SignatureWarnings(info, "Developer ID Application");
        return info;
    }

    static Hfs? OpenVolume(Udif img, out string error)
    {
        error = "";
        var candidates = img.Partitions.Where(p => p.Name.Contains("Apple_HFS") || p.Name.Contains("Apple_HFSX")).ToList();
        if (candidates.Count == 0) candidates = img.Partitions.Where(p => p.SectorCount > 64).ToList();
        foreach (var p in candidates)
        {
            if (Udif.Unsupported(p) is { } what) { error = $"The disk image is compressed with {what}, which PackPilot can't read."; continue; }
            var stream = img.Open(p);
            if (Hfs.IsHfs(stream)) return new Hfs(stream);
        }
        if (error.Length == 0)
            error = img.Partitions.Any(p => p.Name.Contains("APFS") || p.Name.Contains("7C3457EF", StringComparison.OrdinalIgnoreCase))
                ? "The disk image holds an APFS volume, which PackPilot can't read."
                : "The disk image has no HFS+ volume PackPilot can read.";
        return null;
    }

    /// <summary>
    /// The first app's icon as PNG: the largest PNG image (up to 512 px) in its .icns file. Null when there is none.
    /// .icns: "icns", total length, then entries of type (4 bytes), length (4, including the header) and data.
    /// </summary>
    public static byte[]? ReadDmgIcon(string path)
    {
        try
        {
            using var img = new Udif(path);
            var hfs = OpenVolume(img, out _);
            var app = hfs?.RootItems.Where(e => e.IsFolder && e.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (hfs == null || app == null || hfs.Find(app, "Contents/Info.plist") is not { } plistFile) return null;
            var pl = Plist.ParseDict(hfs.Read(plistFile));
            var name = pl.Str("CFBundleIconFile");
            if (name.Length == 0) name = pl.Str("CFBundleIconName");
            if (name.Length == 0) return null;
            if (!name.EndsWith(".icns", StringComparison.OrdinalIgnoreCase)) name += ".icns";
            if (hfs.Find(app, "Contents/Resources/" + name) is not { IsFolder: false } icnsFile || icnsFile.Size > 16 * 1024 * 1024) return null;
            return LargestPng(hfs.Read(icnsFile));
        }
        catch { return null; }
    }

    // Icon types holding PNGs, by pixel size: ic07 128, ic08 256, ic13 256 (128@2x), ic09 512, ic14 512 (256@2x), ic10 1024.
    static readonly Dictionary<string, int> IcnsSizes = new() { ["ic07"] = 128, ["ic08"] = 256, ["ic13"] = 256, ["ic09"] = 512, ["ic14"] = 512, ["ic10"] = 1024 };

    public static byte[]? LargestPng(byte[] icns)
    {
        if (icns.Length < 8 || Encoding.ASCII.GetString(icns, 0, 4) != "icns") return null;
        byte[]? best = null; int bestSize = 0;
        for (int pos = 8; pos + 8 <= icns.Length;)
        {
            var type = Encoding.ASCII.GetString(icns, pos, 4);
            int len = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(icns.AsSpan(pos + 4));
            if (len < 8 || pos + len > icns.Length) break;
            var isPng = len > 16 && icns[pos + 8] == 0x89 && icns[pos + 9] == (byte)'P' && icns[pos + 10] == (byte)'N' && icns[pos + 11] == (byte)'G';
            int size = IcnsSizes.GetValueOrDefault(type, 0);
            // Prefer the largest up to 512 px; 1024 px only when nothing smaller exists.
            int rank = size > 512 ? 1 : size;
            if (isPng && rank > bestSize) { bestSize = rank; best = icns.AsSpan(pos + 8, len - 8).ToArray(); }
            pos += len;
        }
        return best;
    }

    static string Pad(string v) => v.Count(c => c == '.') == 0 ? v + ".0" : v;

    static MacSignature AppSignature(MachOInfo mo)
    {
        var s = new MacSignature { Signed = mo.HasCodeSignature };
        if (!mo.HasCodeSignature || mo.Certificates.Count == 0) return s;
        // The signing certificate: the one that issued nothing else in the set.
        var leaf = mo.Certificates.FirstOrDefault(c => c.Extensions.Any(e => e.Oid?.Value == DeveloperIdApplicationOid))
                   ?? mo.Certificates.FirstOrDefault(c => !mo.Certificates.Any(o => o != c && o.Issuer == c.Subject))
                   ?? mo.Certificates[0];
        CheckCertificate(s, leaf, mo.Certificates);
        return s;
    }

    static void SignatureWarnings(MacInfo info, string expectedKind)
    {
        var s = info.Signature;
        var what = info.Format == "pkg" ? "package" : "app";
        if (!s.Signed) { info.Warnings.Add($"The {what} is not signed. macOS blocks unsigned software from outside the App Store."); return; }
        if (s.Signer.Length == 0) { info.Warnings.Add($"The {what} is only ad-hoc signed (no Developer ID). Gatekeeper will block it."); return; }
        if (s.IntegrityChecked && !s.Intact) info.Warnings.Add("The signature does not match the package: it was changed after signing. " + s.Problem);
        if (!s.ChainsToApple) info.Warnings.Add("The signing certificate was not issued by Apple. " + s.Problem);
        else if (s.DeveloperIdKind != expectedKind) info.Warnings.Add($"Signed, but not with a {expectedKind} certificate ({s.Signer}).");
        if (s.Expired) info.Warnings.Add($"The signing certificate expired on {s.Expires:yyyy-MM-dd}. Signatures with a secure timestamp stay valid; if installs fail, ask the vendor for a current build.");
        if (!info.NotarizationStapled)
            info.Warnings.Add($"No notarization ticket is stapled to the {what}. macOS can still find the ticket online, but offline Macs may refuse it.");
    }

    /// <summary>Signer details, Developer ID marker and the chain to Apple Root CA (pinned by fingerprint; expiry reported separately).</summary>
    static void CheckCertificate(MacSignature result, X509Certificate2 leaf, List<X509Certificate2> certs)
    {
        result.Signer = leaf.GetNameInfo(X509NameType.SimpleName, false);
        var parts = leaf.Subject.Split(',').Select(p => p.Trim()).ToList();
        result.TeamId = parts.FirstOrDefault(p => p.StartsWith("OU="))?[3..] ?? "";
        result.Organization = parts.FirstOrDefault(p => p.StartsWith("O="))?[2..].Trim('"') ?? "";
        result.Expires = leaf.NotAfter.ToUniversalTime();
        result.DeveloperIdKind = leaf.Extensions.Any(e => e.Oid?.Value == DeveloperIdInstallerOid) ? "Developer ID Installer"
                               : leaf.Extensions.Any(e => e.Oid?.Value == DeveloperIdApplicationOid) ? "Developer ID Application" : "";

        var root = certs.FirstOrDefault(c => c.GetCertHashString(HashAlgorithmName.SHA256) == AppleRootCaSha256);
        if (root == null) { result.Problem = (result.Problem + " The signature doesn't include Apple Root CA.").Trim(); return; }
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.ExtraStore.AddRange(certs.Where(c => c != leaf).ToArray());
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.IgnoreNotTimeValid;
        result.ChainsToApple = chain.Build(leaf) || OnlyAppleCriticalExtensions(chain, leaf);
        if (!result.ChainsToApple)
            result.Problem = (result.Problem + " " + string.Join("; ", chain.ChainStatus.Select(s => s.StatusInformation.Trim()))).Trim();
    }

    /// <summary>
    /// Apple marks its Developer ID extensions critical, and generic X.509 validation rejects critical extensions it
    /// doesn't know. Accept a chain that reached the pinned root when that is the only complaint, and only for
    /// Apple extensions (1.2.840.113635.*) on the signing certificate.
    /// </summary>
    static bool OnlyAppleCriticalExtensions(X509Chain chain, X509Certificate2 leaf)
    {
        var elements = chain.ChainElements;
        if (elements.Count < 2 || elements[^1].Certificate.GetCertHashString(HashAlgorithmName.SHA256) != AppleRootCaSha256) return false;
        for (int i = 0; i < elements.Count; i++)
            foreach (var s in elements[i].ChainElementStatus)
                if (s.Status != X509ChainStatusFlags.NoError && !(i == 0 && s.Status == X509ChainStatusFlags.HasNotSupportedCriticalExtension))
                    return false;
        var standard = new HashSet<string> { "2.5.29.15", "2.5.29.19", "2.5.29.37", "2.5.29.32", "2.5.29.35", "2.5.29.14", "2.5.29.31", "1.3.6.1.5.5.7.1.1" };
        return leaf.Extensions.Where(e => e.Critical && !standard.Contains(e.Oid?.Value ?? ""))
                              .All(e => (e.Oid?.Value ?? "").StartsWith("1.2.840.113635."));
    }
}
