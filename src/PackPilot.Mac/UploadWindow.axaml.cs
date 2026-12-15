using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PackPilot.Core;
using PackPilot.Core.Intune;
using PackPilot.Core.Mac;

namespace PackPilot.Mac;

/// <summary>Signs in to a tenant in the chosen cloud and uploads (and optionally assigns) the current package.</summary>
public partial class UploadWindow : Window
{
    readonly Project _p;
    GraphSession? _session;
    IntuneUploader? _uploader;
    CancellationTokenSource? _cts;
    string? _portalUrl;
    bool _busy;
    readonly ObservableCollection<GroupInfo> _selectedGroups = new();

    // One signed-in session per app run, reused while cloud, tenant and client stay the same.
    static GraphSession? _lastSession;

    public UploadWindow() : this(new Project()) { }

    public UploadWindow(Project p)
    {
        InitializeComponent();
        _p = p;
        SelectedGroupList.ItemsSource = _selectedGroups;
        CloudBox.ItemsSource = Cloud.All;
        CloudBox.SelectedItem = Cloud.ById(Settings.Get("IntuneCloud"));
        TenantBox.Text = Settings.Get("IntuneTenant") ?? "";
        ClientIdBox.Text = Settings.Get("IntuneClientId") is { Length: > 0 } c ? c : Cloud.DefaultClientId;

        var a = p.App;
        Heading.Text = a.IsShellScriptUpload ? $"Upload {a.Name} to Intune" : $"Upload {a.Name} {a.Version} to Intune";
        AppSummary.Text = a.IsShellScriptUpload
            ? $"macOS shell script · {a.SetupFileName} ({Util.FormatSize(a.SourceSize)}) · runs as {(a.MacScriptRunAsUser ? "signed-in user" : "root")} · {MacScript.FrequencyLabel(a.MacScriptFrequency).ToLowerInvariant()}"
            : $"{IntuneUploader.AppTypeLabel(a)} · {a.SetupFileName} ({Util.FormatSize(a.SourceSize)}) · detection: {a.DetectionSummary} · logo: {(p.Logo != null ? "yes" : "none")}";
        if (a.IsShellScriptUpload)
        {
            AppHeading.Text = "2  Script";
            CreateNewRadio.Content = "Create a new script";
            UpdateRadio.Content = "Update an existing script";
            // Scripts have no intent: assigned means it runs on those Macs.
            IntentLabel.Text = "Assign";
            IntentBox.Items.Clear();
            IntentBox.Items.Add(new ComboBoxItem { Tag = "None", Content = "Don't assign" });
            IntentBox.Items.Add(new ComboBoxItem { Tag = "Required", Content = "Assign (runs on the targeted Macs)" });
            IntentBox.SelectedIndex = 0;
        }
        var t = p.LastTest;
        string? warn = t == null || t.PackageSha256 != p.Package?.PackageSha256 ? (a.ForMac ? $"This {(a.IsShellScriptUpload ? "script" : "build")} has not been tested on a Mac." : "This Windows app has not been tested (Windows Sandbox needs a Windows PC). Assign it to a pilot group first.")
            : t.Verdict != "PASS" ? $"The last test of this build was {t.Verdict}." : null;
        if (warn != null) { Warning.Text = warn + " You can still upload it; assign it to a pilot group first."; Warning.IsVisible = true; }
        Closing += OnClosing;
        if (_lastSession is { SignedIn: true } s) Opened += (_, _) => Adopt(s);
    }

    void OnCloudChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (CloudBox.SelectedItem is Cloud c) CloudNote.Text = c.Note;
    }

    void Log(string text)
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => Log(text)); return; }
        LogBox.Text += $"{DateTime.Now:HH:mm:ss}  {text}\n";
        LogBox.CaretIndex = LogBox.Text.Length;
    }

    void SetBusy(bool busy)
    {
        _busy = busy;
        bool signedIn = _session?.SignedIn == true;
        SignInButton.IsEnabled = !busy;
        UploadButton.IsEnabled = !busy && signedIn;
        AppCard.IsEnabled = AssignCard.IsEnabled = !busy && signedIn;
        CloudBox.IsEnabled = TenantBox.IsEnabled = ClientIdBox.IsEnabled = !busy;
        CloseButton.Content = busy ? "Cancel" : "Close";
    }

    // ── Sign in ───────────────────────────────────────────────────────────────
    async void OnSignIn(object? sender, RoutedEventArgs e)
    {
        if (CloudBox.SelectedItem is not Cloud cloud) return;
        _cts = new CancellationTokenSource();
        SetBusy(true);
        try
        {
            if (_session != null) await _session.SignOutAsync();
            var session = new GraphSession(cloud, TenantBox.Text, ClientIdBox.Text, cloud.MacScopes);
            Log($"Signing in to {cloud.Name}{(string.IsNullOrWhiteSpace(TenantBox.Text) ? "" : $" ({TenantBox.Text.Trim()})")}. Finish in your browser.");
            await session.SignInAsync(_cts.Token);
            Settings.Set("IntuneCloud", cloud.Id);
            Settings.Set("IntuneTenant", TenantBox.Text?.Trim() ?? "");
            Settings.Set("IntuneClientId", ClientIdBox.Text?.Trim() ?? "");
            _lastSession = session;
            Adopt(session);
        }
        catch (OperationCanceledException) { Log("Sign-in cancelled."); }
        catch (Exception ex)
        {
            Log("Sign-in failed: " + ex.Message);
            var consent = ex.Message.Contains("AADSTS65001") || ex.Message.Contains("consent", StringComparison.OrdinalIgnoreCase);
            await Dialogs.Show(this, "Sign-in failed", ex.Message + (consent
                ? "\n\nAn administrator has to consent to the permissions once. Sign in with a Global Administrator or Privileged Role Administrator account and accept the consent prompt (tick 'Consent on behalf of your organization')."
                : ""));
        }
        finally { SetBusy(false); }
    }

    async void Adopt(GraphSession s)
    {
        _session = s;
        _uploader = new IntuneUploader(s.Cloud, s.GetTokenAsync);
        CloudBox.SelectedItem = s.Cloud;
        SignInStatus.Text = $"Signed in as {s.UserName} · {s.Cloud.Name} · tenant {s.TenantId}";
        SignInButton.Content = "Switch account";
        SetBusy(false);
        await LoadExistingAsync();
    }

    record ExistingItem(string Id, string Text)
    {
        public override string ToString() => Text;
    }

    async Task LoadExistingAsync()
    {
        ExistingBox.ItemsSource = null;
        UpdateRadio.IsEnabled = false;
        CreateNewRadio.IsChecked = true;
        var label = IntuneUploader.AppTypeLabel(_p.App);
        bool script = _p.App.IsShellScriptUpload;
        try
        {
            var apps = script
                ? await _uploader!.FindScriptsAsync(_p.App.Name, CancellationToken.None)
                : await _uploader!.FindAppsAsync(_p.App.Name, CancellationToken.None, "#microsoft.graph." + IntuneUploader.AppType(_p.App));
            // The app this project uploaded last time comes first.
            var mine = _p.Uploads.LastOrDefault(u => u.Tenant == _session!.TenantId)?.AppId;
            var items = apps.OrderByDescending(a => a.Id == mine).ThenByDescending(a => a.LastModified)
                .Select(a => new ExistingItem(a.Id, $"{a.DisplayName} {a.DisplayVersion} · changed {a.LastModified:yyyy-MM-dd}{(a.Id == mine ? " · uploaded from this project" : "")}"))
                .ToList();
            ExistingBox.ItemsSource = items;
            if (items.Count > 0)
            {
                UpdateRadio.IsEnabled = true;
                ExistingBox.SelectedIndex = 0;
                UpdateRadio.IsChecked = true;
                var noun = script ? $"{label}{(items.Count == 1 ? "" : "s")}" : $"{label} app{(items.Count == 1 ? "" : "s")}";
                ExistingHint.Text = $"{items.Count} {noun} named \"{_p.App.Name}\" already in this tenant. Updating keeps its assignments and replaces its {(script ? "script" : "file")} and settings.";
            }
            else ExistingHint.Text = $"No {label}{(script ? "" : " app")} named \"{_p.App.Name}\" in this tenant yet.";
        }
        catch (Exception ex) { ExistingHint.Text = "Could not check for existing apps: " + ex.Message; }
    }

    // ── Assignment ────────────────────────────────────────────────────────────
    static string TagOf(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    void OnAssignChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (GroupPanel == null || TargetBox == null) return;
        bool assign = TagOf(IntentBox) != "None";
        TargetBox.IsEnabled = assign;
        GroupPanel.IsVisible = assign && TagOf(TargetBox) == "Group";
    }

    void OnGroupSearchKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnSearchGroups(sender, e);
    }

    async void OnSearchGroups(object? sender, RoutedEventArgs e)
    {
        var text = GroupSearchBox.Text?.Trim() ?? "";
        if (_uploader == null || text.Length == 0) return;
        try
        {
            var groups = await _uploader.SearchGroupsAsync(text, CancellationToken.None);
            GroupList.ItemsSource = groups;
            if (groups.Count == 0) Log($"No groups start with \"{text}\".");
        }
        catch (Exception ex) { Log("Group search failed: " + ex.Message); }
    }

    void OnAddGroups(object? sender, RoutedEventArgs e)
    {
        foreach (var g in GroupList.SelectedItems?.OfType<GroupInfo>().ToList() ?? new())
            if (!_selectedGroups.Any(s => s.Id == g.Id)) _selectedGroups.Add(g);
        GroupList.SelectedItems?.Clear();
        SelectedGroupsLabel.Text = $"Selected ({_selectedGroups.Count})";
    }

    void OnRemoveGroups(object? sender, RoutedEventArgs e)
    {
        foreach (var g in SelectedGroupList.SelectedItems?.OfType<GroupInfo>().ToList() ?? new()) _selectedGroups.Remove(g);
        SelectedGroupsLabel.Text = $"Selected ({_selectedGroups.Count})";
    }

    UploadOptions ReadOptions()
    {
        var o = new UploadOptions
        {
            Intent = Enum.Parse<AssignIntent>(TagOf(IntentBox)),
            Target = Enum.Parse<AssignTarget>(TagOf(TargetBox)),
        };
        if (UpdateRadio.IsChecked == true && ExistingBox.SelectedItem is ExistingItem item) o.ExistingAppId = item.Id;
        if (o.Intent != AssignIntent.None && o.Target == AssignTarget.Group) o.Groups = _selectedGroups.ToList();
        return o;
    }

    // ── Upload ────────────────────────────────────────────────────────────────
    async void OnUpload(object? sender, RoutedEventArgs e)
    {
        if (_uploader == null || _session == null) return;
        var o = ReadOptions();
        if (o.Intent != AssignIntent.None && o.Target == AssignTarget.Group && o.Groups.Count == 0)
        {
            await Dialogs.Show(this, "Assignment", "Search for groups and add them to the selected list, or choose \"Don't assign\".");
            return;
        }
        var everyone = o.Target == AssignTarget.AllDevices ? "ALL devices" : "ALL users";
        if (o.Intent == AssignIntent.Required && o.Target != AssignTarget.Group && (_p.App.IsShellScriptUpload
                ? await Dialogs.Show(this, "Broad assignment", $"Run this script on the Macs of {everyone}?", "Assign it", "Cancel") != "Assign it"
                : await Dialogs.Show(this, "Broad assignment",
                    $"Make this app required for {everyone}? It installs everywhere without asking.",
                    "Make it required", "Cancel") != "Make it required"))
            return;

        _cts = new CancellationTokenSource();
        SetBusy(true);
        Progress.Value = 0;
        OpenPortalButton.IsVisible = false;
        try
        {
            var result = await _uploader.UploadAsync(_p, o, Log,
                frac => Dispatcher.UIThread.Post(() => Progress.Value = frac),
                _cts.Token);
            var appId = result.AppId;
            Progress.Value = 1;
            _portalUrl = _p.App.IsShellScriptUpload ? _session.Cloud.ScriptPortalUrl() : _session.Cloud.AppPortalUrl(appId);
            _p.Uploads.Add(new UploadRecord
            {
                At = DateTime.Now, Cloud = _session.Cloud.Name, Tenant = _session.TenantId ?? _session.Tenant, User = _session.UserName ?? "",
                AppId = appId, UpdatedExisting = o.ExistingAppId != null, Assignment = result.Assignment,
                PortalUrl = _portalUrl, PackageSha256 = _p.Package?.PackageSha256 ?? "",
            });
            _p.Note($"Uploaded to Intune ({_session.Cloud.Name}, tenant {_session.TenantId}, as {_session.UserName}): " +
                    $"{(o.ExistingAppId != null ? "updated" : "created")} {(_p.App.IsShellScriptUpload ? "script" : "app")} {appId}; {result.Assignment}.");
            PackageBuilder.Finish(_p);
            Log(_p.App.IsShellScriptUpload ? "Done. Macs pick up the script at their next Intune check-in." : "Done. Intune can take a few minutes to show the new content as available.");
            if (_portalUrl != null) OpenPortalButton.IsVisible = true;
            UploadButton.Content = "Upload again";
            await LoadExistingAsync();
            if (result.AssignFailures.Count > 0)
                await Dialogs.Show(this, "Assignment incomplete",
                    $"It was uploaded, but it could not be assigned to: {string.Join(", ", result.AssignFailures)}. See the log for details; assign those in the Intune admin center.");
        }
        catch (OperationCanceledException) { Log("Upload cancelled. If it was already created, it stays in Intune without content; delete it or upload again to it."); }
        catch (Exception ex)
        {
            Log("Upload failed: " + ex.Message);
            _p.Note("Intune upload failed: " + ex.Message);
            PackageBuilder.Finish(_p);
            await Dialogs.Show(this, "Upload failed", ex.Message);
        }
        finally { SetBusy(false); }
    }

    void OnOpenPortal(object? sender, RoutedEventArgs e)
    {
        if (_portalUrl != null) Shell.Open(_portalUrl);
    }

    void OnClose(object? sender, RoutedEventArgs e)
    {
        if (_busy) { _cts?.Cancel(); return; }
        Close();
    }

    void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_busy) { e.Cancel = true; _cts?.Cancel(); Log("Cancelling..."); }
    }
}
