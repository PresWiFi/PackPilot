using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PackPilot.Core;
using PackPilot.Core.Mac;
using PackPilot.Core.Windows;

namespace PackPilot.Mac;

public partial class MainWindow : Window
{
    Project? _project;
    CancellationTokenSource? _cts;
    bool _busy;

    public MainWindow()
    {
        InitializeComponent();
        OutputBox.Text = Settings.Get("OutputFolder") is { Length: > 0 } o ? o : Settings.DefaultOutput;
        ConvertDmgBox.IsChecked = Settings.Get("ConvertDmg") != "false";
        RemoveAfterBox.IsChecked = Settings.Get("RemoveAfterTest") != "false";
        ConvertDmgBox.IsCheckedChanged += (_, _) => Settings.Set("ConvertDmg", ConvertDmgBox.IsChecked == true ? "true" : "false");
        RemoveAfterBox.IsCheckedChanged += (_, _) => Settings.Set("RemoveAfterTest", RemoveAfterBox.IsChecked == true ? "true" : "false");
        foreach (var tb in new[] { NameBox, VersionBox, PublisherBox, DescriptionBox, MinOsBox })
            tb.TextChanged += (_, _) => OnFormChanged();
        IgnoreVersionBox.IsCheckedChanged += (_, _) => OnFormChanged();
        FrequencyBox.ItemsSource = MacScript.Frequencies.Select(f => f.Label).ToList();
        FrequencyBox.SelectedIndex = 0;
        foreach (var box in new[] { RunAsBox, RetriesBox, FrequencyBox }) box.SelectionChanged += (_, _) => OnFormChanged();
        HideNotificationsBox.IsCheckedChanged += (_, _) => OnFormChanged();
        DeliverBox.SelectionChanged += (_, _) => { OnFormChanged(); if (!_loading && _project != null) LoadForm(); };
        PackageIdBox.TextChanged += (_, _) => OnFormChanged();
        foreach (var tb in new[] { InstallArgsBox, DisplayNameBox, DetectFileBox, DetectMinVersionBox, UninstallFileBox, UninstallArgsBox, ProductCodeBox, SilentArgsBox })
            tb.TextChanged += (_, _) => OnFormChanged();
        IncludeFolderBox.IsCheckedChanged += (_, _) => OnFormChanged();
        WinDetectionBox.SelectionChanged += (_, _) => { UpdateWinDetectionPanels(); OnFormChanged(); };
        ScriptMinOsBox.TextChanged += (_, _) => OnFormChanged();
        GitHubRunnerBox.ItemsSource = WindowsRunner.Runners;
        GitHubRunnerBox.SelectedItem = Settings.Get("GitHubRunner") is { } gr && WindowsRunner.Runners.Contains(gr) ? gr : WindowsRunner.DefaultRunner;
        GitHubRepoBox.Text = Settings.Get("GitHubRepo") ?? "";
        Opened += async (_, _) => { if (await Keychain.GetAsync() is { } tok) GitHubTokenBox.Text = tok; };
        AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = e.Data.Contains(DataFormats.Files) ? DragDropEffects.Copy : DragDropEffects.None);
        AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            var path = e.Data.GetFiles()?.Select(f => f.TryGetLocalPath()).FirstOrDefault(p => p != null);
            if (path != null) await ImportAsync(path);
        });
        DragDrop.SetAllowDrop(this, true);

        Log($"PackPilot for Mac {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)} ready.");
        if (!Shell.IsMac) Log("This build only works on macOS.");
        else if (!File.Exists(DmgConverter.SingleScript)) Log($"DMG converter script missing: {DmgConverter.SingleScript}");
    }

    // ── Log and busy state ────────────────────────────────────────────────────
    void Log(string text)
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => Log(text)); return; }
        LogBox.Text += $"{DateTime.Now:HH:mm:ss}  {text}\n";
        LogBox.CaretIndex = LogBox.Text.Length;
    }

    void SetBusy(bool busy, string status = "Ready.")
    {
        _busy = busy;
        StatusText.Text = status;
        OpenButton.IsEnabled = ConvertFolderButton.IsEnabled = OpenProjectButton.IsEnabled = DropZone.IsEnabled = !busy;
        FormPanel.IsEnabled = ActionPanel.IsEnabled = !busy && _project != null;
        CancelButton.IsVisible = busy && _cts != null;
    }

    void OnCancel(object? sender, RoutedEventArgs e) => _cts?.Cancel();

    Task Error(string title, Exception ex)
    {
        Log($"{title}: {ex.Message}");
        return Dialogs.Show(this, title, ex.Message);
    }

    // ── Import ────────────────────────────────────────────────────────────────
    async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose an installer or script",
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Installers and scripts") { Patterns = new[] { "*.pkg", "*.mpkg", "*.dmg", "*.exe", "*.msi", "*.ps1" }.Concat(MacScript.Extensions.Select(e => "*" + e)).ToArray() },
            },
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) await ImportAsync(path);
    }

    string OutputRoot => string.IsNullOrWhiteSpace(OutputBox.Text) ? Settings.DefaultOutput : OutputBox.Text.Trim();

    async Task ImportAsync(string path)
    {
        if (_busy) return;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        bool windows = ext is ".exe" or ".msi" or ".ps1";
        if (!windows && ext is not (".pkg" or ".mpkg" or ".dmg") && !MacScript.IsScript(path))
        {
            await Dialogs.Show(this, "PackPilot", "PackPilot takes .pkg and .dmg files and shell scripts (.sh, .zsh, .bash, .command) for Mac, and .exe, .msi and .ps1 files for Windows.");
            return;
        }
        _cts = new CancellationTokenSource();
        SetBusy(true, $"Reading {Path.GetFileName(path)}...");
        try
        {
            var source = path;
            string? convertedFrom = null;
            byte[]? logo = null;
            if (ext == ".dmg")
            {
                logo = await MacIcon.FromDmgAsync(path);
                if (ConvertDmgBox.IsChecked == true)
                {
                    var pkg = await ConvertDmgAsync(path, _cts.Token);
                    if (pkg == null) return;
                    if (pkg != path) { convertedFrom = path; source = pkg; }
                }
            }
            var app = await Task.Run(() => InstallerAnalyzer.Analyze(source));
            if (convertedFrom != null)
            {
                // The converted package is unsigned and has no title: name and publisher come from the app in the DMG.
                var first = app.MacApps.FirstOrDefault();
                if (first != null && first.Path.EndsWith(".app")) app.Name = Path.GetFileNameWithoutExtension(first.Path);
                try
                {
                    var dmgInfo = await Task.Run(() => MacPackage.Read(convertedFrom));
                    if (dmgInfo.Signature.Organization.Length > 0) app.Publisher = dmgInfo.Signature.Organization;
                    if (dmgInfo.MinimumOs.Length > 0) app.MacMinimumOs = dmgInfo.MinimumOs;
                }
                catch { }
                app.AnalyzerNotes = $"Converted from {Path.GetFileName(convertedFrom)} with Convert-DmgToIntunePkg.sh: an unsigned component package that installs the app to /Applications; the app keeps its own code signature. " + app.AnalyzerNotes;
            }
            if (logo == null && !app.IsMacScript && app.MacApps.FirstOrDefault()?.Path is { } appPath && Directory.Exists(appPath)) logo = await MacIcon.FromAppAsync(appPath);
            if (windows) logo = await MacIcon.FromWindowsInstallerAsync(app);

            _project = new Project { App = app, OutputRoot = OutputRoot, Logo = logo };
            _project.Logged = Log;
            _project.Note($"Imported {path} ({Util.FormatSize(app.SourceSize)}, SHA-256 {app.SourceSha256}).");
            if (convertedFrom != null) _project.Note($"Converted it to {source}.");
            _project.Note($"Identified it as {app.EngineLabel} (confidence {app.Confidence}).");
            if (!app.IsMacScript) _project.Note($"Signature: {app.Signature}.");
            if (!string.IsNullOrEmpty(app.ProductCode)) _project.Note($"MSI product code {app.ProductCode}, version {app.Version}.");
            if (app.MacApps.Count > 0) _project.Note("Bundles for detection: " + string.Join(", ", app.MacApps.Select(b => $"{b.Id} {b.Version}")) + ".");
            if (app.Mac != null) foreach (var w in app.Mac.Warnings) _project.Note("Check: " + w);
            if (app.IsMacScript) foreach (var w in MacScript.Warnings(File.ReadAllBytes(source))) _project.Note("Check: " + w);
            else if (windows) Log("Windows app: check the install arguments and detection, then build and test it on a GitHub Windows runner.");
            else if (app.MacApps.Count == 0) Log("No app bundle found: enter the bundle ID and version under Detection before you build.");
            LoadForm();
        }
        catch (OperationCanceledException) { Log("Cancelled."); }
        catch (Exception ex) { await Error("Could not read the file", ex); }
        finally { _cts = null; SetBusy(false); RefreshStatus(); }
    }

    /// <summary>Runs Convert-DmgToIntunePkg.sh. Returns the .pkg, the DMG itself if the user chose to keep it, or null to stop.</summary>
    async Task<string?> ConvertDmgAsync(string dmg, CancellationToken ct)
    {
        var folder = Path.Combine(OutputRoot, "Converted");
        Directory.CreateDirectory(folder);
        var pkg = Path.Combine(folder, Path.GetFileNameWithoutExtension(dmg) + ".pkg");
        if (File.Exists(pkg))
        {
            var answer = await Dialogs.Show(this, "Converted package exists", $"{pkg} already exists.", "Convert again", "Use it", "Cancel");
            if (answer == "Use it") return pkg;
            if (answer != "Convert again") return null;
            File.Delete(pkg);
        }
        SetBusy(true, $"Converting {Path.GetFileName(dmg)} to a .pkg...");
        Log($"Converting {dmg} with Convert-DmgToIntunePkg.sh...");
        var r = await DmgConverter.ConvertAsync(dmg, pkg, null, l => Log("  " + l), ct);
        if (!r.Ok && r.Apps.Count > 1)
        {
            var pick = await Dialogs.Choose(this, "Pick the app", "The disk image holds more than one app. Which one should the package install?", r.Apps);
            if (pick == null) return null;
            pkg = Path.Combine(folder, Path.GetFileNameWithoutExtension(pick) + ".pkg");
            if (File.Exists(pkg)) File.Delete(pkg);
            r = await DmgConverter.ConvertAsync(dmg, pkg, pick, l => Log("  " + l), ct);
        }
        if (r.Ok) return pkg;
        var last = string.Join("\n", r.Output.Split('\n').Where(l => l.StartsWith("ERROR")).DefaultIfEmpty(r.Output.Split('\n').LastOrDefault() ?? ""));
        var choice = await Dialogs.Show(this, "Could not convert the DMG",
            last + "\n\nYou can upload the DMG itself instead (Intune macOS app (DMG): Intune copies the .app to /Applications).",
            "Use the DMG as is", "Cancel");
        return choice == "Use the DMG as is" ? dmg : null;
    }

    async void OnConvertFolder(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Folder with .dmg files (searched recursively)" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } folder) return;
        _cts = new CancellationTokenSource();
        SetBusy(true, $"Converting the DMGs in {folder}...");
        try
        {
            Log($"Converting every .dmg under {folder} with Convert-DmgDirectoryToIntunePkg.sh. Each .pkg goes beside its .dmg; existing ones are skipped.");
            var code = await DmgConverter.ConvertFolderAsync(folder, l => Log("  " + l), _cts.Token);
            Log(code == 0 ? "Folder converted." : "Some DMGs could not be converted; see the log above.");
            Shell.Open(folder);
        }
        catch (OperationCanceledException) { Log("Stopped."); }
        catch (Exception ex) { await Error("Folder conversion failed", ex); }
        finally { _cts = null; SetBusy(false); }
    }

    async void OnOpenProject(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open a PackPilot project (project.json)",
            FileTypeFilter = new[] { new FilePickerFileType("PackPilot project") { Patterns = new[] { "project.json" } } },
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        try
        {
            var p = Project.Load(path);
            p.Logged = Log;
            _project = p;
            LoadForm();
            Log($"Opened {path}.");
        }
        catch (Exception ex) { await Error("Could not open the project", ex); }
        finally { SetBusy(false); RefreshStatus(); }
    }

    // ── Form ──────────────────────────────────────────────────────────────────
    bool _loading;

    void LoadForm()
    {
        if (_project == null) return;
        _loading = true;
        try
        {
            var a = _project.App;
            DropTitle.Text = a.SetupFileName;
            DropSub.Text = a.SourcePath;
            NameBox.Text = a.Name; VersionBox.Text = a.Version; PublisherBox.Text = a.Publisher; DescriptionBox.Text = a.Description;
            MinOsBox.Text = a.MacMinimumOs;
            IgnoreVersionBox.IsChecked = a.MacIgnoreVersion;
            bool script = a.IsMacScript, shellScript = a.IsShellScriptUpload;
            bool win = !a.ForMac;
            ScriptCard.IsVisible = script;
            DetectionCard.IsVisible = !script && !win;
            WindowsCard.IsVisible = win;
            if (win) LoadWindowsFields(a);
            TestButton.Content = win ? "2   Test on a GitHub Windows runner" : "2   Test on this Mac";
            GitHubPanel.IsVisible = win;
            PublisherPanel.IsVisible = LogoPanel.IsVisible = !shellScript;
            DeliverBox.SelectedIndex = a.MacScriptAsApp ? 1 : 0;
            ScriptAppPanel.IsVisible = a.IsScriptApp;
            ShellScriptPanel.IsVisible = shellScript;
            if (script && a.MacScriptPackageId.Length == 0) a.MacScriptPackageId = MacScript.DefaultPackageId(a.Name);
            if (script && a.MacMinimumOs.Length == 0) a.MacMinimumOs = "12.0";
            PackageIdBox.Text = a.MacScriptPackageId;
            ScriptMinOsBox.Text = a.MacMinimumOs;
            InfoHeading.Text = shellScript ? "Script information" : "App information";
            VersionLabel.Text = shellScript ? "Version (for your records; Intune scripts have none)" : "Version";
            RunAsBox.SelectedIndex = a.MacScriptRunAsUser ? 1 : 0;
            RetriesBox.SelectedIndex = Math.Clamp(a.MacScriptRetries, 0, 3);
            FrequencyBox.SelectedIndex = Math.Max(0, Array.FindIndex(MacScript.Frequencies, f => f.Iso == a.MacScriptFrequency));
            HideNotificationsBox.IsChecked = a.MacScriptHideNotifications;
            RemoveAfterBox.IsVisible = !shellScript && !win;
            RemoveAfterBox.Content = a.IsScriptApp ? "Forget the receipt after the test" : "Remove the app after the test";
            TestHint.Text = win
                ? "Runs the Windows Sandbox test on a fresh GitHub-hosted Windows machine: detect, install as SYSTEM, detect, uninstall, detect. The package goes to a draft release in your repository for the test and is deleted afterwards."
                : a.IsScriptApp
                ? "Installs the .pkg here as Intune would (asks for your password), which runs the script, then checks the receipt Intune detects. The script's changes stay."
                : script
                ? "Runs the script here as Intune would (as root asks for your password) and checks that it exits with 0. It makes its real changes to this Mac."
                : "Installs it here as Intune would (asks for your password), then checks signature, Gatekeeper and detection.";
            AppRows.Children.Clear();
            foreach (var b in a.MacApps) AddRow(b.Id, b.Version, b.Path);
            if (a.MacApps.Count == 0) AddRow("", "", "");
            if (_project.FolderName != null) OutputBox.Text = _project.OutputRoot;
            OutputBox.IsEnabled = OutputButton.IsEnabled = _project.FolderName == null;
            var m = a.Mac;
            FoundText.Text = win ? string.Join("\n", new[]
            {
                $"{a.EngineLabel} (confidence {a.Confidence}) · {Util.FormatSize(a.SourceSize)}",
                $"Signature: {a.Signature}",
                $"Architecture: {a.Architecture}. {a.ArchitectureNote}",
                a.AnalyzerNotes.Length > 0 ? a.AnalyzerNotes : null,
            }.Where(x => x != null)) : script ? string.Join("\n", new[]
            {
                $"{a.EngineLabel} · {Util.FormatSize(a.SourceSize)}",
                a.MacScriptInterpreter.Length > 0 ? $"Interpreter: #!{a.MacScriptInterpreter}" : null,
                a.AnalyzerNotes.Length > 0 ? a.AnalyzerNotes : "Nothing to fix.",
            }.Where(x => x != null)) : string.Join("\n", new[]
            {
                $"{a.EngineLabel} · {Util.FormatSize(a.SourceSize)}",
                $"Signature: {a.Signature}",
                m == null ? null : $"Notarization ticket stapled: {(m.NotarizationStapled ? "yes" : "no")}",
                m != null && m.Architectures.Length > 0 ? $"Architectures: {m.Architectures}" : null,
                m != null && m.Components.Count > 0 ? $"Components installed by default: {m.Components.Count}" : null,
                m != null && m.Scripts.Count > 0 ? $"Install scripts: {string.Join(", ", m.Scripts)}" : null,
                m != null && m.ReadError.Length > 0 ? "Could not read the contents: " + m.ReadError : null,
                a.AnalyzerNotes.Length > 0 ? a.AnalyzerNotes : null,
            }.Where(x => x != null));
            ShowLogo();
        }
        finally { _loading = false; }
        SetBusy(false);
        RefreshStatus();
    }

    void AddRow(string id, string version, string path)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,8,*,8,2*,8,Auto") };
        var idBox = new TextBox { Text = id, Watermark = "com.vendor.app" };
        var vBox = new TextBox { Text = version, Watermark = "1.2.3" };
        var pBox = new TextBox { Text = path, Watermark = "/Applications/App.app" };
        var remove = new Button { Content = "Remove" };
        Grid.SetColumn(idBox, 0); Grid.SetColumn(vBox, 2); Grid.SetColumn(pBox, 4); Grid.SetColumn(remove, 6);
        grid.Children.AddRange(new Control[] { idBox, vBox, pBox, remove });
        foreach (var tb in new[] { idBox, vBox, pBox }) tb.TextChanged += (_, _) => OnFormChanged();
        remove.Click += (_, _) => { AppRows.Children.Remove(grid); OnFormChanged(); };
        AppRows.Children.Add(grid);
    }

    void OnAddBundle(object? sender, RoutedEventArgs e) => AddRow("", "", "");

    List<MacBundle> ReadRows() => AppRows.Children.OfType<Grid>()
        .Select(g => g.Children.OfType<TextBox>().Select(t => (t.Text ?? "").Trim()).ToArray())
        .Where(v => v[0].Length > 0)
        .Select(v => new MacBundle(v[0], v[1], v[2])).ToList();

    void ReadForm()
    {
        if (_project == null) return;
        var a = _project.App;
        a.Name = NameBox.Text?.Trim() ?? ""; a.Version = VersionBox.Text?.Trim() ?? "";
        a.Publisher = PublisherBox.Text?.Trim() ?? ""; a.Description = DescriptionBox.Text?.Trim() ?? "";
        a.MacMinimumOs = MinOsBox.Text?.Trim() ?? "";
        a.MacIgnoreVersion = IgnoreVersionBox.IsChecked == true;
        a.MacApps = ReadRows();
        if (!a.ForMac)
        {
            a.InstallArgs = InstallArgsBox.Text?.Trim() ?? "";
            a.IncludeSourceFolder = IncludeFolderBox.IsChecked == true;
            if (WinDetectionBox.SelectedItem is ComboBoxItem { Tag: string tag }) a.Detection = Enum.Parse<DetectionMethod>(tag);
            a.DisplayNamePattern = DisplayNameBox.Text?.Trim() ?? ""; a.DetectFilePath = DetectFileBox.Text?.Trim() ?? ""; a.DetectMinVersion = DetectMinVersionBox.Text?.Trim() ?? "";
            a.UninstallFile = UninstallFileBox.Text?.Trim() ?? ""; a.UninstallArgs = UninstallArgsBox.Text?.Trim() ?? "";
            a.ProductCode = ProductCodeBox.Text?.Trim() ?? ""; a.UninstallSilentArgs = SilentArgsBox.Text?.Trim() ?? "";
        }
        if (a.IsMacScript)
        {
            a.MacScriptAsApp = DeliverBox.SelectedIndex == 1;
            a.MacScriptPackageId = PackageIdBox.Text?.Trim() ?? "";
            if (a.MacScriptAsApp) a.MacMinimumOs = ScriptMinOsBox.Text?.Trim() ?? "";
            a.MacScriptRunAsUser = RunAsBox.SelectedIndex == 1;
            a.MacScriptRetries = Math.Max(0, RetriesBox.SelectedIndex);
            a.MacScriptFrequency = MacScript.Frequencies[Math.Max(0, FrequencyBox.SelectedIndex)].Iso;
            a.MacScriptHideNotifications = HideNotificationsBox.IsChecked == true;
        }
        if (_project.FolderName == null) _project.OutputRoot = OutputRoot;
    }

    void LoadWindowsFields(AppDefinition a)
    {
        InstallArgsBox.Text = a.InstallArgs;
        InstallArgsPanel.IsVisible = a.Kind != InstallerKind.PowerShell;
        IncludeFolderBox.IsChecked = a.IncludeSourceFolder;
        WinDetectionBox.SelectedItem = WinDetectionBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == a.Detection.ToString());
        DisplayNameBox.Text = a.DisplayNamePattern; DetectFileBox.Text = a.DetectFilePath; DetectMinVersionBox.Text = a.DetectMinVersion;
        UninstallFileBox.Text = a.UninstallFile; UninstallArgsBox.Text = a.UninstallArgs;
        ProductCodeBox.Text = a.ProductCode; SilentArgsBox.Text = a.UninstallSilentArgs;
        UpdateWinDetectionPanels();
    }

    void UpdateWinDetectionPanels()
    {
        var tag = (WinDetectionBox.SelectedItem as ComboBoxItem)?.Tag as string;
        // Uninstall can look the name up even when detection uses something else, so EXEs always show it.
        WinNamePanel.IsVisible = tag == "Registry" || _project?.App.Kind == InstallerKind.Exe;
        WinFilePanel.IsVisible = tag == "File";
        WinVersionPanel.IsVisible = tag != "Marker";
    }

    void OnFormChanged()
    {
        if (_loading || _project == null) return;
        ReadForm();
        RefreshStatus();
    }

    void RefreshStatus()
    {
        var p = _project;
        if (p == null) return;
        bool script = p.App.IsMacScript;
        BuildStatus.Text = p.Package == null ? (p.App.IsScriptApp ? "Build a .pkg that runs the script, then encrypt it for Intune." : script ? "Check the script and write the copy Intune gets (LF line endings)." : "Encrypt and verify the package for Intune.")
            : p.PackageStale ? "Settings changed since the last build: build again."
            : $"{Path.GetFileName(p.PackageFile)}, {Util.FormatSize(p.Package.PackageSize)}, verified {p.Package.BuiltAt:HH:mm}.";
        if (!p.App.ForMac)
        {
            RawInstallText.Text = $"Runs: {p.App.RawInstallCommand}";
            WinDetectionSummary.Text = p.App.DetectionSummary + (p.App.Detection == DetectionMethod.Registry ? " (Deploy/Detect.ps1)" : "");
            UninstallSummary.Text = p.App.RawUninstallCommand;
        }
        var t = p.LastTest;
        if (t == null) { VerdictText.Text = "Not tested."; VerdictBorder.Background = new SolidColorBrush(Color.Parse("#F1F5F9")); }
        else
        {
            bool current = t.PackageSha256 == p.Package?.PackageSha256 && !p.PackageStale;
            VerdictText.Text = $"{t.Verdict} · {t.RunAt}\n{t.Where}" + (current ? "" : "\nThis result is for an earlier build.");
            VerdictBorder.Background = new SolidColorBrush(Color.Parse(t.Verdict == "PASS" ? "#DCFCE7" : t.Verdict.StartsWith("PASS") ? "#FEF3C7" : "#FEE2E2"));
        }
        var u = p.Uploads.LastOrDefault();
        UploadStatus.Text = u == null ? $"Creates or updates a {(p.App.IsShellScriptUpload ? "macOS shell script" : p.App.ForMac ? "macOS app" : "Windows app (Win32)")} in Intune and can assign it."
            : $"Uploaded {u.At:yyyy-MM-dd HH:mm} to {u.Cloud} ({u.Assignment}).";
    }

    // ── Logo ──────────────────────────────────────────────────────────────────
    void ShowLogo()
    {
        if (_project?.Logo is { } png)
        {
            try { LogoImage.Source = new Bitmap(new MemoryStream(png)); return; } catch { }
        }
        LogoImage.Source = null;
    }

    async void OnChooseLogo(object? sender, RoutedEventArgs e)
    {
        if (_project == null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a logo (PNG, JPEG, ICNS, ICO, or an EXE/MSI for its icon)",
            FileTypeFilter = new[] { new FilePickerFileType("Images") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.icns", "*.heic", "*.ico", "*.exe", "*.msi" } } },
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var png = ext == ".app" ? await MacIcon.FromAppAsync(path)
            : ext is ".exe" or ".msi" ? await MacIcon.FromWindowsFileAsync(path)
            : await MacIcon.ToPngAsync(path);
        if (png == null) { await Dialogs.Show(this, "Logo", "Could not read that image."); return; }
        _project.Logo = png;
        ShowLogo();
        if (_project.FolderName != null) { PackageBuilder.Finish(_project); }
        Log("Logo set.");
    }

    void OnRemoveLogo(object? sender, RoutedEventArgs e)
    {
        if (_project == null) return;
        _project.Logo = null;
        ShowLogo();
    }

    async void OnChooseOutput(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Output folder" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } folder) return;
        OutputBox.Text = folder;
        Settings.Set("OutputFolder", folder);
        OnFormChanged();
    }

    // ── Build, test, upload ───────────────────────────────────────────────────
    async Task<bool> BuildAsync()
    {
        var p = _project!;
        ReadForm();
        var errors = PackageBuilder.Validate(p.App);
        if (errors.Count > 0) { await Dialogs.Show(this, "Check the settings", string.Join("\n", errors)); return false; }
        Settings.Set("OutputFolder", p.OutputRoot);
        SetBusy(true, "Building...");
        try
        {
            if (p.App.IsScriptApp && !await BuildScriptPkgAsync(p)) return false;
            await Task.Run(() => PackageBuilder.Build(p));
            Log($"Built {p.PackageFile}.");
            return true;
        }
        catch (Exception ex) { await Error("Build failed", ex); return false; }
        finally { SetBusy(false); LoadForm(); }
    }

    /// <summary>Builds the .pkg that runs the script, with Apple's pkgbuild.</summary>
    async Task<bool> BuildScriptPkgAsync(Project p)
    {
        if (!Shell.IsMac) { await Dialogs.Show(this, "Build", "Building the .pkg needs pkgbuild, which only runs on macOS."); return false; }
        p.FolderName ??= $"{p.App.AppId}_{Util.SafeId(p.App.Version)}";
        Directory.CreateDirectory(p.PackageDir);
        if (File.Exists(p.ScriptPkgFile)) File.Delete(p.ScriptPkgFile);
        var staging = Directory.CreateTempSubdirectory("packpilot-pkg-").FullName;
        try
        {
            var args = MacScript.StagePackage(p, staging, p.ScriptPkgFile);
            Log($"Building {Path.GetFileName(p.ScriptPkgFile)} with pkgbuild ({p.App.MacScriptPackageId} {p.App.Version})...");
            var r = await Shell.RunAsync("/usr/bin/pkgbuild", args, l => Log("  " + l));
            if (r.Code != 0 || !File.Exists(p.ScriptPkgFile)) { await Dialogs.Show(this, "pkgbuild failed", r.Output); return false; }
            p.Note($"Built {Path.GetFileName(p.ScriptPkgFile)} with pkgbuild: identifier {p.App.MacScriptPackageId}, version {p.App.Version}, " +
                   $"postinstall = {p.App.SetupFileName} (LF line endings), marker file in {MacScript.MarkerFolder}.");
            return true;
        }
        finally { try { Directory.Delete(staging, true); } catch { } }
    }

    async void OnBuild(object? sender, RoutedEventArgs e)
    {
        if (_project != null) await BuildAsync();
    }

    async void OnTest(object? sender, RoutedEventArgs e)
    {
        var p = _project;
        if (p == null) return;
        if (!Shell.IsMac) { await Dialogs.Show(this, "Test on this Mac", "The test only runs on macOS."); return; }
        ReadForm();
        if (!p.App.ForMac) { await TestOnWindowsRunnerAsync(p); return; }
        if (p.App.IsMacScript) { await TestScriptAsync(p); return; }
        bool remove = RemoveAfterBox.IsChecked == true;
        var what = p.App.Kind == InstallerKind.MacPkg ? $"runs installer -pkg on {p.App.SetupFileName} as root" : $"copies the apps in {p.App.SetupFileName} to /Applications";
        if (await Dialogs.Show(this, "Test on this Mac",
                $"PackPilot {what}, like Intune would, then checks the signature, Gatekeeper and detection.\n\n" +
                "macOS asks for your password to install." +
                (remove ? " Afterwards PackPilot removes the app bundles it installed and forgets the package receipt (another password prompt). Files that install scripts put elsewhere stay."
                        : " The app stays installed afterwards.") +
                "\n\nIf the app is already on this Mac, the result is less useful: remove it first, or test on another Mac.",
                "Install and test", "Cancel") != "Install and test") return;
        if (p.PackageStale)
        {
            Log("Settings changed since the last build (or no build yet): building first.");
            if (!await BuildAsync()) return;
        }
        _cts = new CancellationTokenSource();
        SetBusy(true, "Testing on this Mac...");
        try
        {
            var result = await new LocalTest(p, Log).RunAsync(remove, _cts.Token);
            p.Tests.Add(result);
            p.Note($"Test {result.RunId} on {result.Where}: {result.Verdict}. " + string.Join("; ", result.Steps.Select(s => $"{s.Step} {(s.Ok ? "pass" : s.Warning ? "warning" : "FAIL")}")));
            DeploymentKit.Write(p);
            PackageBuilder.Finish(p);
            if (result.Verdict == "PASS") Log("Test passed.");
            else
            {
                var problems = result.Steps.Where(s => !s.Ok).Select(s => $"• {(s.Warning ? "Warning: " : "")}{s.Step}: {s.Detail.Split('\n')[0]}");
                await Dialogs.Show(this, $"Test {(result.Verdict.StartsWith("PASS") ? "passed with warnings" : "failed")}",
                    string.Join("\n\n", problems) + "\n\nDetails are in the report and in " + result.ResultsFolder);
            }
        }
        catch (OperationCanceledException) { Log("Test cancelled."); }
        catch (Exception ex) { await Error("Test failed", ex); }
        finally { _cts = null; SetBusy(false); RefreshStatus(); }
    }

    async Task TestOnWindowsRunnerAsync(Project p)
    {
        var repo = GitHubRepoBox.Text?.Trim() ?? "";
        var token = GitHubTokenBox.Text?.Trim() ?? "";
        var image = GitHubRunnerBox.SelectedItem as string ?? WindowsRunner.DefaultRunner;
        if (repo.Count(c => c == '/') != 1 || token.Length == 0)
        {
            await Dialogs.Show(this, "Test on a GitHub Windows runner",
                "Enter a GitHub repository (owner/name) and a token under the Test button first.\n\n" +
                "Use a private repository: the package is uploaded there for the length of the test. Create a fine-grained token for that repository only, with Contents, Actions and Workflows set to read and write.");
            return;
        }
        if (await Dialogs.Show(this, "Test on a GitHub Windows runner",
                $"PackPilot uploads the package to a draft release in {repo}, runs the Windows Sandbox test on a fresh {image} machine, downloads the results and deletes the release. Run logs stay in the repository's Actions history.\n\n" +
                "It uses the repository's free Actions minutes (Windows counts 2x; a test takes about 3-10 minutes). It only costs money if you've set an Actions spending limit above $0.\n\n" +
                "The runner is Windows Server" + (image.Contains("11") ? " (here: Windows 11 on ARM, x64 installers run emulated)" : "") + " with software preinstalled, so it's close to, but not the same as, a clean Windows 10/11 PC.",
                "Run the test", "Cancel") != "Run the test") return;
        Settings.Set("GitHubRepo", repo);
        Settings.Set("GitHubRunner", image);
        if (RememberTokenBox.IsChecked == true) await Keychain.SetAsync(token); else await Keychain.DeleteAsync();
        if (p.PackageStale)
        {
            Log("Settings changed since the last build (or no build yet): building first.");
            if (!await BuildAsync()) return;
        }
        _cts = new CancellationTokenSource();
        SetBusy(true, $"Testing on a GitHub {image} runner...");
        try
        {
            var result = await new WindowsRunner(repo, token).RunAsync(p, image, l => Log("  " + l), _cts.Token);
            p.Tests.Add(result);
            p.Note($"Test {result.RunId} on {result.Where}: {result.Verdict}. " + string.Join("; ", result.Steps.Select(s => $"{s.Step} {(s.Ok ? "pass" : "FAIL")}")));
            DeploymentKit.Write(p);
            PackageBuilder.Finish(p);
            RefreshStatus();
            if (result.Verdict == "PASS") Log("Test passed.");
            // What the install added to Programs and Features can fix detection and uninstall, as in PackPilot for Windows.
            var changes = result.Learned == null ? new List<string>() : PreviewLearned(p, result.Learned);
            if (changes.Count > 0)
            {
                if (await Dialogs.Show(this, "Use what the test learned?",
                        $"The test saw the app install as \"{result.Learned!.DisplayName}\" {result.Learned.DisplayVersion}.\n\nUse that for detection and uninstall?\n\n  " +
                        string.Join("\n  ", changes) + "\n\nPackPilot rebuilds the package. Test again afterwards to confirm.", "Use it", "Not now") == "Use it")
                {
                    var applied = Sandbox.ApplyLearned(p.App, result.Learned);
                    p.Note("Applied what the test learned: " + string.Join("; ", applied) + ".");
                    LoadForm();
                    await BuildAsync();
                }
            }
            else if (result.Verdict != "PASS")
                await Dialogs.Show(this, $"Test {(result.Verdict.StartsWith("PASS") ? "passed with warnings" : "failed")}",
                    string.Join("\n\n", result.Steps.Where(s => !s.Ok).Select(s => $"• {s.Step}: {s.Detail.Split('\n')[0]}")
                        .Concat(Sandbox.FailureHints(p.App, result).Select(h => "Hint: " + h))) +
                    "\n\nDetails are in the report and in " + result.ResultsFolder);
        }
        catch (OperationCanceledException) { Log("Stopped waiting. The run may still finish on GitHub; delete its draft release there if it's left over."); }
        catch (Exception ex) { await Error("Test failed", ex); }
        finally { _cts = null; SetBusy(false); RefreshStatus(); }
    }

    static List<string> PreviewLearned(Project p, LearnedValues learned)
    {
        var copy = System.Text.Json.JsonSerializer.Deserialize<AppDefinition>(System.Text.Json.JsonSerializer.Serialize(p.App, Project.JsonOpts), Project.JsonOpts)!;
        return Sandbox.ApplyLearned(copy, learned);
    }

    async Task TestScriptAsync(Project p)
    {
        var a = p.App;
        var who = a.MacScriptRunAsUser && !a.IsScriptApp ? $"as you ({Environment.UserName})" : "as root (macOS asks for your password)";
        bool forget = a.IsScriptApp && RemoveAfterBox.IsChecked == true;
        if (await Dialogs.Show(this, "Test on this Mac",
                (a.IsScriptApp
                    ? $"PackPilot installs {Path.GetFileName(p.ScriptPkgFile)} with installer -pkg, which runs {a.SetupFileName} as root (macOS asks for your password), " +
                      $"then checks the receipt {a.MacScriptPackageId} that Intune detects." +
                      (forget ? " Afterwards it forgets the receipt and removes the marker file (another password prompt), so you can test again." : "") + "\n\n"
                    : $"PackPilot runs {a.SetupFileName} on this Mac {who}, like Intune would, and checks that it exits with 0.\n\n") +
                "The script makes its real changes to this Mac, and PackPilot can't undo them. Test on a Mac you can reset if you're not sure what it does.",
                "Run the script", "Cancel") != "Run the script") return;
        if (p.PackageStale)
        {
            Log("Settings changed since the last build (or no build yet): building first.");
            if (!await BuildAsync()) return;
        }
        _cts = new CancellationTokenSource();
        SetBusy(true, "Running the script...");
        try
        {
            var result = await new ScriptTest(p, Log).RunAsync(forget, _cts.Token);
            p.Tests.Add(result);
            p.Note($"Test {result.RunId} on {result.Where}: {result.Verdict}. " + string.Join("; ", result.Steps.Select(s => $"{s.Step} {(s.Ok ? "pass" : s.Warning ? "warning" : "FAIL")}")));
            PackageBuilder.Finish(p);
            if (result.Verdict == "PASS") Log("Test passed.");
            else
                await Dialogs.Show(this, "Test failed",
                    string.Join("\n\n", result.Steps.Where(s => !s.Ok).Select(s => $"• {s.Step}: {s.Detail.Split('\n')[0]}")) +
                    "\n\nThe script's output is in the report and in " + result.ResultsFolder);
        }
        catch (OperationCanceledException) { Log("Test cancelled."); }
        catch (Exception ex) { await Error("Test failed", ex); }
        finally { _cts = null; SetBusy(false); RefreshStatus(); }
    }

    async void OnUpload(object? sender, RoutedEventArgs e)
    {
        var p = _project;
        if (p == null) return;
        ReadForm();
        if (p.PackageStale)
        {
            Log("Settings changed since the last build (or no build yet): building first.");
            if (!await BuildAsync()) return;
        }
        await new UploadWindow(p).ShowDialog(this);
        RefreshStatus();
    }

    void OnOpenReport(object? sender, RoutedEventArgs e) { if (_project != null && File.Exists(_project.ReportPath)) Shell.Open(_project.ReportPath); else Log("Build first."); }
    void OnOpenGuide(object? sender, RoutedEventArgs e)
    {
        var f = _project == null ? null : Path.Combine(_project.DeployDir, "DEPLOYMENT.md");
        if (f != null && File.Exists(f)) Shell.Open(f); else Log("Build first.");
    }
    void OnShowFolder(object? sender, RoutedEventArgs e)
    {
        if (_project == null) return;
        if (Directory.Exists(_project.Folder)) Shell.Open(_project.Folder); else Shell.Reveal(_project.App.SourcePath);
    }
}
