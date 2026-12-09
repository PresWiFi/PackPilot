namespace PackPilot.Mac;

/// <summary>App logos for Intune, made with macOS's own tools (hdiutil to open a DMG, sips to turn .icns into PNG).</summary>
public static class MacIcon
{
    /// <summary>Any image sips can read (PNG, JPEG, HEIC, ICNS...) as a PNG of at most 512 px.</summary>
    public static async Task<byte[]?> ToPngAsync(string image)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"packpilot-logo-{Guid.NewGuid():N}.png");
        try
        {
            var r = await Shell.RunAsync("/usr/bin/sips", new[] { "-s", "format", "png", "-Z", "512", image, "--out", tmp }, null, default, 60);
            return r.Code == 0 && File.Exists(tmp) ? await File.ReadAllBytesAsync(tmp) : null;
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    /// <summary>The icon of an .app bundle.</summary>
    public static async Task<byte[]?> FromAppAsync(string app)
    {
        var plist = Path.Combine(app, "Contents", "Info.plist");
        var r = await Shell.RunAsync("/usr/libexec/PlistBuddy", new[] { "-c", "Print :CFBundleIconFile", plist });
        var name = r.Code == 0 ? r.Output.Trim() : "";
        if (name.Length == 0) return null;
        if (!name.EndsWith(".icns")) name += ".icns";
        var icns = Path.Combine(app, "Contents", "Resources", name);
        return File.Exists(icns) ? await ToPngAsync(icns) : null;
    }

    /// <summary>The icon of the first app in a disk image (mounted read-only for a moment).</summary>
    public static async Task<byte[]?> FromDmgAsync(string dmg)
    {
        var mount = Directory.CreateTempSubdirectory("packpilot-icon-").FullName;
        var m = await Shell.RunAsync("/usr/bin/hdiutil", new[] { "attach", "-nobrowse", "-readonly", "-noautoopen", "-mountpoint", mount, dmg }, null, default, 600);
        try
        {
            if (m.Code != 0) return null;
            var app = Directory.GetDirectories(mount, "*.app").OrderBy(x => x).FirstOrDefault();
            return app == null ? null : await FromAppAsync(app);
        }
        finally
        {
            if (m.Code == 0) await Shell.RunAsync("/usr/bin/hdiutil", new[] { "detach", mount, "-force" }, null, default, 120);
            try { Directory.Delete(mount); } catch { }
        }
    }
}
