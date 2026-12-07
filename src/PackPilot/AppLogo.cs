using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PackPilot.Core;

namespace PackPilot;

/// <summary>Makes the PNG that goes to Intune as the app logo, from an installer's icon or an image file.</summary>
static class AppLogo
{
    const int Size = 256;

    /// <summary>The installer's own icon: an EXE's file icon, or an MSI's Add/Remove Programs icon. Null when there is none.</summary>
    public static byte[]? FromInstaller(AppDefinition a) => a.Kind switch
    {
        InstallerKind.Exe => FromIconFile(a.SourcePath),
        InstallerKind.Msi => InstallerAnalyzer.ReadMsiIcon(a.SourcePath) is { } bytes ? FromIconBytes(bytes) : null,
        InstallerKind.MacDmg => PackPilot.Core.Mac.MacPackage.ReadDmgIcon(a.SourcePath) is { } png ? FromImageBytes(png) : null,
        _ => null,
    };

    static byte[] FromImageBytes(byte[] data)
    {
        using var ms = new MemoryStream(data);
        return Encode(BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0]);
    }

    /// <summary>A logo from a file the user picked: PNG, JPG, BMP, ICO, or an EXE/MSI to take its icon.</summary>
    public static byte[]? FromFile(string path)
    {
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".exe" or ".dll" or ".ico": return FromIconFile(path);
            case ".msi": return InstallerAnalyzer.ReadMsiIcon(path) is { } bytes ? FromIconBytes(bytes) : null;
            case ".icns": return PackPilot.Core.Mac.MacPackage.LargestPng(File.ReadAllBytes(path)) is { } png ? FromImageBytes(png) : null;
            case ".dmg": return PackPilot.Core.Mac.MacPackage.ReadDmgIcon(path) is { } dpng ? FromImageBytes(dpng) : null;
            default:
                using (var fs = File.OpenRead(path))
                {
                    var frame = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                    return Encode(frame);
                }
        }
    }

    public static BitmapImage? ToImage(byte[]? png)
    {
        if (png is not { Length: > 0 }) return null;
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.StreamSource = new MemoryStream(png);
        img.EndInit();
        img.Freeze();
        return img;
    }

    /// <summary>MSI Icon table data is an .ico or a PE file; Windows extracts icons from either, given the right extension.</summary>
    static byte[]? FromIconBytes(byte[] bytes)
    {
        var ext = bytes.Length > 1 && bytes[0] == 'M' && bytes[1] == 'Z' ? ".exe" : ".ico";
        var tmp = Path.Combine(Path.GetTempPath(), $"PackPilot-icon-{Guid.NewGuid():N}{ext}");
        try { File.WriteAllBytes(tmp, bytes); return FromIconFile(tmp); }
        finally { try { File.Delete(tmp); } catch { } }
    }

    /// <summary>The first icon in an EXE, DLL or ICO at 256 px (Windows picks the closest size the file has).</summary>
    static byte[]? FromIconFile(string path)
    {
        var icons = new IntPtr[1];
        var ids = new uint[1];
        var n = PrivateExtractIcons(path, 0, Size, Size, icons, ids, 1, 0);
        if (n == 0 || n == uint.MaxValue || icons[0] == IntPtr.Zero) return null;
        try
        {
            var src = Imaging.CreateBitmapSourceFromHIcon(icons[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            return Encode(src);
        }
        finally { DestroyIcon(icons[0]); }
    }

    /// <summary>PNG, scaled down to at most 256 px on the long side.</summary>
    static byte[] Encode(BitmapSource src)
    {
        var longSide = Math.Max(src.PixelWidth, src.PixelHeight);
        if (longSide > Size)
        {
            var scale = (double)Size / longSide;
            src = new TransformedBitmap(src, new ScaleTransform(scale, scale));
        }
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint PrivateExtractIcons(string file, int index, int cx, int cy, IntPtr[] icons, uint[] ids, uint count, uint flags);

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr icon);
}
