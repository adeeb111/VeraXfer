using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Links;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

internal static class Ui
{
    /// <summary>Clipboard text, or null when another app is holding the clipboard (never an error dialog).</summary>
    public static string? TryClipboardText()
    {
        try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
        catch (System.Runtime.InteropServices.ExternalException) { return null; }
    }

    /// <summary>Copies text; false when the clipboard is busy.</summary>
    public static bool TrySetClipboard(string text)
    {
        try { Clipboard.SetText(text); return true; }
        catch (System.Runtime.InteropServices.ExternalException) { return false; }
    }

    public static Button Button(string text, bool primary = false, int width = 110, string? icon = null)
    {
        var b = new PillButton { Text = text, Kind = primary ? PillKind.Primary : PillKind.Secondary, IconGlyph = icon, Margin = new Padding(0, 0, 8, 0) };
        b.Width = Math.Max(width, b.PreferredWidthFor());
        return b;
    }

    public static Label Heading(string text) => new()
    {
        Text = text, Font = Theme.Title, ForeColor = Theme.Text, AutoSize = true, Margin = new Padding(0, 12, 0, 6),
    };

    public static Label Note(string text) => new()
    {
        Text = text, Font = Theme.Small, ForeColor = Theme.Muted, AutoSize = true, MaximumSize = new Size(760, 0), Margin = new Padding(0, 0, 0, 8),
    };

    public static ListView List(params (string title, int width)[] columns)
    {
        var lv = new ListView
        {
            View = View.Details, FullRowSelect = true, HideSelection = false, BorderStyle = BorderStyle.None,
            Font = Theme.Body, BackColor = Theme.Surface, ForeColor = Theme.Text, OwnerDraw = true,
        };
        foreach (var (title, width) in columns) lv.Columns.Add(title, width);
        // Flat headers in the theme; rows keep the native drawing (selection, focus, accessibility).
        lv.DrawColumnHeader += (_, e) =>
        {
            using (var bg = new SolidBrush(Theme.Surface)) e.Graphics.FillRectangle(bg, e.Bounds);
            using (var line = new Pen(Theme.Border)) e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            TextRenderer.DrawText(e.Graphics, e.Header?.Text ?? "", Theme.BodyStrong, new Rectangle(e.Bounds.X + 8, e.Bounds.Y, e.Bounds.Width - 10, e.Bounds.Height),
                Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        };
        lv.DrawItem += (_, e) => e.DrawDefault = true;
        lv.DrawSubItem += (_, e) => e.DrawDefault = true;
        return lv;
    }

    /// <summary>A rounded card holding one control that fills it (lists, trees).</summary>
    public static CardPanel Card(Control inner)
    {
        var card = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(16, 12, 18, 18) };
        inner.Dock = DockStyle.Fill;
        card.Controls.Add(inner);
        return card;
    }

    public static FlowLayoutPanel Row() => new() { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = new Padding(0, 4, 0, 4) };
}

/// <summary>Links with their speed lanes, metered consent, speed limit and Compare links.</summary>
internal sealed class NetworkView : Panel
{
    private readonly JobManager _manager;
    private readonly FlowLayoutPanel _links = new() { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true };
    private readonly Dictionary<string, SparklineControl> _lanes = new();
    private readonly NumericUpDown _limit = new() { Minimum = 0, Maximum = 100000, DecimalPlaces = 1, Increment = 1, Width = 90 };
    private readonly NumericUpDown _uploadLimit = new() { Minimum = 0, Maximum = 100000, DecimalPlaces = 1, Increment = 1, Width = 90 };
    private readonly TextBox _compareUrl = new() { Width = 460, PlaceholderText = "A large file URL to test each link with" };
    private readonly Label _compareResult = new() { AutoSize = true, Font = Theme.Numbers, ForeColor = Theme.Text };

    public NetworkView(JobManager manager)
    {
        _manager = manager;
        AutoScroll = true;
        BackColor = Theme.Background;
        var stack = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Top };

        stack.Controls.Add(Ui.Heading("Links"));
        stack.Controls.Add(Ui.Note("Auto uses every allowed link and drops any that add no measurable speed. Mobile and tethered links are metered: VeraXfer never uses them until you allow it."));
        stack.Controls.Add(_links);

        stack.Controls.Add(Ui.Heading("Speed limits"));
        stack.Controls.Add(Ui.Note("Leave room for calls and games. 0 = no limit."));
        var limitRow = Ui.Row();
        _limit.Value = (decimal)(_manager.Limiter.LimitMbps ?? 0);
        _uploadLimit.Value = (decimal)(_manager.UploadLimiter.LimitMbps ?? 0);
        var apply = Ui.Button("Apply");
        apply.Click += (_, _) =>
        {
            /* Applies at once to everything running, all transfers together. */
            _manager.Limiter.LimitMbps = _limit.Value > 0 ? (double)_limit.Value : null;
            _manager.UploadLimiter.LimitMbps = _uploadLimit.Value > 0 ? (double)_uploadLimit.Value : null;
            _manager.SaveSettings();
        };
        Label Icon(string glyph, string tip)
        {
            var l = new Label { Text = glyph, Font = Theme.Icon, AutoSize = true, ForeColor = Theme.Muted, Padding = new Padding(0, 6, 4, 0) };
            new ToolTip().SetToolTip(l, tip);
            return l;
        }
        Label Unit() => new() { Text = "Mbps", AutoSize = true, Padding = new Padding(4, 6, 16, 0) };
        limitRow.Controls.AddRange(new Control[]
        {
            Icon(Glyph.Download, "Download limit"), _limit, Unit(),
            Icon(Glyph.Upload, "Upload limit"), _uploadLimit, Unit(), apply,
        });
        stack.Controls.Add(limitRow);

        stack.Controls.Add(Ui.Heading("Compare links"));
        stack.Controls.Add(Ui.Note("Downloads the same file over each allowed link for 5 seconds and shows which path is actually faster. Uses data, so it only runs when you ask."));
        var cmpRow = Ui.Row();
        var run = Ui.Button("Compare", primary: true);
        CancellationTokenSource? comparing = null;
        run.Click += async (_, _) =>
        {
            /* The same button stops a comparison that is running. */
            if (comparing != null) { comparing.Cancel(); return; }
            if (!Uri.TryCreate(_compareUrl.Text.Trim(), UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            { _compareResult.Text = "Enter an http or https address."; return; }
            var allowed = _manager.Links.AllowedLinks();
            comparing = new CancellationTokenSource();
            run.Text = "Stop";
            _compareResult.Text = $"Testing {allowed.Count} link{(allowed.Count == 1 ? "" : "s")}, about {allowed.Count * 5} s…";
            try
            {
                var results = await LinkComparer.CompareAsync(u, allowed, TimeSpan.FromSeconds(5), comparing.Token);
                _compareResult.Text = results.Count == 0 ? "No allowed links found." : string.Join("\n", results.Select(r =>
                    $"{r.Link.Name,-28} {Units.Speed(r.BytesPerSecond),11}   {(r.FirstByte is { } fb ? $"first byte {fb.TotalMilliseconds,5:0} ms" : "failed")}   {Short(r.Error)}"));
            }
            catch (OperationCanceledException) { _compareResult.Text = "Stopped."; }
            finally { comparing.Dispose(); comparing = null; run.Text = "Compare"; }
        };
        cmpRow.Controls.AddRange(new Control[] { _compareUrl, new Label { Width = 8 }, run });
        stack.Controls.Add(cmpRow);
        stack.Controls.Add(_compareResult);

        Controls.Add(stack);
        Resize += (_, _) =>
        {
            foreach (Control c in _links.Controls) if (c is Panel) c.Width = RowWidth;
            foreach (Control c in stack.Controls) if (c is Label l && l.Font == Theme.Small) l.MaximumSize = new Size(RowWidth, 0);
        };
        _manager.Links.LinksChanged += (_, _) => { if (IsHandleCreated) BeginInvoke(new Action(RebuildLinks)); };
        RebuildLinks();
    }

    private int RowWidth => Math.Clamp(ClientSize.Width - 30, 480, 900);

    private static string Short(string? text) => text is { Length: > 80 } ? text[..80] + "…" : text ?? "";

    private void RebuildLinks()
    {
        _links.SuspendLayout();
        /* Removed rows are disposed, not left holding window handles. */
        var old = _links.Controls.Cast<Control>().ToList();
        _links.Controls.Clear();
        foreach (var c in old) c.Dispose();
        _lanes.Clear();
        var links = _manager.Links.Discover();
        if (links.Count == 0) _links.Controls.Add(Ui.Note("No network links with a gateway were found."));
        foreach (var link in links)
        {
            var row = new CardPanel { Width = RowWidth, Height = 70, Margin = new Padding(0, 0, 0, 4) };
            var name = new Label { Text = link.Name, Font = Theme.Title, Location = new Point(24, 12), AutoSize = true, BackColor = Theme.Surface };
            var info = new Label
            {
                Text = $"{link.Kind} · {link.LocalV4?.ToString() ?? link.LocalV6?.ToString()}{(link.LooksMetered ? " · metered" : "")}",
                Font = Theme.Small, ForeColor = Theme.Muted, Location = new Point(24, 34), AutoSize = true, BackColor = Theme.Surface,
            };
            row.Controls.Add(name);
            row.Controls.Add(info);
            if (link.LooksMetered)
            {
                var allow = new CheckBox { Text = "Allow", Checked = _manager.Links.IsAllowed(link), Location = new Point(RowWidth - 360, 22), AutoSize = true, BackColor = Theme.Surface, Anchor = AnchorStyles.Top | AnchorStyles.Right };
                var id = link.Id;
                allow.CheckedChanged += (_, _) => { _manager.Links.AllowMetered(id, allow.Checked); _manager.SaveSettings(); };
                row.Controls.Add(allow);
            }
            /* This link's own download limit (0 = none), on top of the overall one. */
            var linkId = link.Id;
            var own = new NumericUpDown
            {
                Minimum = 0, Maximum = 100000, DecimalPlaces = 1, Width = 70, Location = new Point(RowWidth - 474, 20), Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Value = (decimal)(_manager.Settings.LinkLimitsMbps.TryGetValue(linkId, out var cap) ? cap : 0),
            };
            new ToolTip().SetToolTip(own, $"Download limit for {link.Name} only, in Mbps. 0 = no limit of its own.");
            own.ValueChanged += (_, _) => { _manager.SetLinkLimit(linkId, own.Value > 0 ? (double)own.Value : null); _manager.SaveSettings(); };
            row.Controls.Add(own);
            row.Controls.Add(new Label { Text = "Mbps", AutoSize = true, Location = new Point(RowWidth - 400, 23), BackColor = Theme.Surface, ForeColor = Theme.Muted, Anchor = AnchorStyles.Top | AnchorStyles.Right });
            var lane = new SparklineControl { Location = new Point(RowWidth - 300, 17), Size = new Size(270, 30), Anchor = AnchorStyles.Top | AnchorStyles.Right };
            _lanes[link.Id] = lane;
            row.Controls.Add(lane);
            _links.Controls.Add(row);
        }
        _links.ResumeLayout();
    }

    /// <summary>Called once a second: adds one column per lane (only the new column is drawn).</summary>
    public void Tick()
    {
        var perLink = new Dictionary<string, double>();
        foreach (var job in _manager.Jobs)
        {
            var d = job.Downloader;
            if (d == null) continue;
            lock (d.PerLinkSpeed)
                foreach (var (id, meter) in d.PerLinkSpeed)
                    perLink[id] = perLink.GetValueOrDefault(id) + meter.Current;
        }
        foreach (var (id, lane) in _lanes) lane.Push(perLink.GetValueOrDefault(id));
    }
}

/// <summary>Saved servers, credentials and verification policy.</summary>
internal sealed class DestinationsView : Panel
{
    private readonly JobManager _manager;
    private readonly ListView _list = Ui.List(("Name", 160), ("Protocol", 80), ("Server", 220), ("Folder", 180), ("Sign-in", 150), ("Jump host", 120), ("Minimum check", 110));
    private readonly Label _status = Ui.Note("");

    public DestinationsView(JobManager manager)
    {
        _manager = manager;
        BackColor = Theme.Background;
        var buttons = Ui.Row();
        var add = Ui.Button("Add server", primary: true);
        var edit = Ui.Button("Edit");
        var remove = Ui.Button("Remove");
        var test = Ui.Button("Server Doctor", width: 140, icon: Glyph.Shield);
        new ToolTip().SetToolTip(test, "Check everything a transfer needs from this server: reach, sign-in, security, folder, space, verification.");
        var forget = Ui.Button("Forget password", width: 140);
        forget.Click += (_, _) =>
        {
            if (Selected() is not { } p || _manager.Secrets is not SecretBroker broker) return;
            broker.Forget(p.SecretKey);
            broker.Forget(p.JumpSecretKey);
            p.RememberSecret = false;
            _manager.SaveSettings();
            _status.Text = $"Forgot the password for {p.Name}. VeraXfer will ask next time.";
            Reload();
        };
        add.Click += (_, _) => Edit(null);
        edit.Click += (_, _) => { if (Selected() is { } p) Edit(p); };
        _list.DoubleClick += (_, _) => { if (Selected() is { } p) Edit(p); };
        remove.Click += (_, _) =>
        {
            if (Selected() is not { } p) return;
            if (MessageBox.Show(this, $"Remove {p.Name}? Its saved password is deleted too.", "Remove server",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            _manager.Settings.Destinations.Remove(p);
            _manager.Secrets.Set(p.SecretKey, null);
            _manager.Secrets.Set(p.JumpSecretKey, null);
            _manager.SaveSettings();
            Reload();
        };
        test.Click += (_, _) => { if (Selected() is { } sp) { using var dlg = new ServerDoctorDialog(_manager, sp); dlg.ShowDialog(this); } };
        var recipes = Ui.Button("Recipes", width: 110, icon: Glyph.List);
        new ToolTip().SetToolTip(recipes, "Saved ways to handle a download: folder, SHA-256 rule, servers, backup.");
        recipes.Click += (_, _) => { using (var dlg = new RecipesDialog(_manager)) dlg.ShowDialog(this); Reload(); };
        var import = Ui.Button("Import", width: 100, icon: Glyph.Import);
        new ToolTip().SetToolTip(import, "Add the servers saved in FileZilla, WinSCP or PuTTY. Passwords aren't imported.");
        import.Click += (_, _) =>
        {
            using var dlg = new ImportSitesDialog(_manager);
            if (dlg.ShowDialog(this) == DialogResult.OK) { _status.Text = $"Added {dlg.Added} server{(dlg.Added == 1 ? "" : "s")}."; Reload(); }
        };
        var devices = Ui.Button("Devices", width: 120, icon: Glyph.More);
        new ToolTip().SetToolTip(devices, "Tools for groups of servers and network devices.");
        devices.Click += (_, _) =>
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Send to many…", null, (_, _) => { using var dlg = new SendManyDialog(_manager); if (dlg.ShowDialog(this) == DialogResult.OK) _status.Text = "Added to Transfers."; });
            menu.Items.Add("Check devices…", null, (_, _) => { using var dlg = new FleetCheckDialog(_manager); dlg.ShowDialog(this); });
            menu.Items.Add("Run script…", null, (_, _) => { using var dlg = new ScriptRunDialog(_manager); dlg.ShowDialog(this); });
            menu.Items.Add("Config backups…", null, (_, _) => { using var dlg = new BackupsDialog(_manager); dlg.ShowDialog(this); });
            menu.Items.Add("Import lab devices…", null, (_, _) =>
            {
                using var dlg = new DeviceImportDialog(_manager);
                if (dlg.ShowDialog(this) == DialogResult.OK) { _status.Text = $"Added {dlg.Added} device{(dlg.Added == 1 ? "" : "s")}."; Reload(); }
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Lab server…", null, (_, _) => { using var dlg = new LabServerDialog(); dlg.ShowDialog(this); });
            menu.Show(devices, new Point(0, devices.Height));
        };
        buttons.Controls.AddRange(new Control[] { add, edit, remove, test, forget, recipes, import, devices });

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        top.Controls.Add(Ui.Note("Servers VeraXfer can deliver to and browse. Passwords are asked for when needed and kept only for the session, unless you tick Remember (then encrypted for your Windows account). Host keys are checked strictly: a changed key stops the connection."));
        top.Controls.Add(buttons);
        top.Controls.Add(_status);
        Controls.Add(Ui.Card(_list));
        Controls.Add(top);
        Reload();
    }

    private DestinationProfile? Selected() =>
        _list.SelectedItems.Count == 0 ? null : _list.SelectedItems[0].Tag as DestinationProfile;

    public void Reload()
    {
        var selected = Selected();
        _list.Items.Clear();
        foreach (var p in _manager.Settings.Destinations)
        {
            var item = new ListViewItem(new[]
            {
                p.Name, p.Protocol.ToString().ToUpperInvariant() + (p.Protocol == DeliveryProtocol.Ftp ? " (unencrypted)" : p.AllowLegacySsh ? " (older algorithms)" : ""),
                p.Protocol == DeliveryProtocol.Share ? "(this PC's network)" : $"{p.Username}@{p.Host}:{p.Port}", p.RemoteFolder,
                p.Auth switch
                {
                    AuthMethod.Agent => "SSH agent",
                    /* What is actually stored, not only what was ticked. */
                    AuthMethod.PrivateKey => Saved(p) ? "Key, passphrase saved" : "Key file",
                    _ => Saved(p) ? "Password saved" : "Asks each time",
                },
                string.IsNullOrEmpty(p.JumpHost) ? "" : p.JumpHost!,
                p.MinimumCheck switch { RemoteCheckLevel.Verified => "Verified", RemoteCheckLevel.SizeOnly => "Size only", _ => "Not checked" },
            }) { Tag = p, Selected = ReferenceEquals(p, selected) };
            _list.Items.Add(item);
        }
    }

    private bool Saved(DestinationProfile p) => _manager.Secrets is SecretBroker b && b.IsSaved(p.SecretKey);

    private void Edit(DestinationProfile? existing)
    {
        using var dlg = new DestinationDialog(_manager, existing);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (existing == null) _manager.Settings.Destinations.Add(dlg.Profile);
        _manager.SaveSettings();
        Reload();
    }

}

/// <summary>Local and remote browsing; upload and download between them.</summary>
internal sealed partial class ExplorerView : Panel
{
    private readonly JobManager _manager;
    private readonly TextBox _localPath = new() { Width = 360 };
    private readonly ListView _local = Ui.List(("Name", 240), ("Size", 90), ("Modified", 130));
    private readonly ComboBox _server = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly TextBox _remotePath = new() { Width = 240 };
    private readonly ListView _remote = Ui.List(("Name", 240), ("Size", 90), ("Modified", 130), ("Permissions", 100));
    private readonly Label _status = Ui.Note("");
    private IDeliveryTarget? _target;

    public ExplorerView(JobManager manager)
    {
        _manager = manager;
        BackColor = Theme.Background;
        _localPath.Text = _manager.Settings.DefaultFolder;

        var split = new SplitContainer { Dock = DockStyle.Fill, BackColor = Theme.Background };
        split.SizeChanged += (_, _) =>
        {
            // Set only once the control has a real size; an early value throws.
            if (split.Width > 400) try { split.SplitterDistance = split.Width / 2; } catch (InvalidOperationException) { }
        };
        // Left: this PC
        var localTop = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        var up = Ui.Button("Up", width: 50);
        up.Click += (_, _) => { var parent = Directory.GetParent(_localPath.Text); if (parent != null) LoadLocal(parent.FullName); };
        _localPath.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) LoadLocal(_localPath.Text); };
        localTop.Controls.AddRange(new Control[] { new Label { Text = "This PC", Font = Theme.Title, AutoSize = true, Padding = new Padding(0, 6, 8, 0) }, _localPath, up });
        var localCard = Ui.Card(_local);
        _local.DoubleClick += (_, _) =>
        {
            if (_local.SelectedItems.Count == 1 && _local.SelectedItems[0].Tag is DirectoryInfo dir) LoadLocal(dir.FullName);
        };
        split.Panel1.Controls.Add(localCard);
        split.Panel1.Controls.Add(localTop);

        // Right: a saved server
        var remoteTop = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        var connect = Ui.Button("Open", width: 64);
        var rup = Ui.Button("Up", width: 50);
        connect.Click += async (_, _) => await ConnectAsync();
        rup.Click += async (_, _) => await LoadRemoteAsync(RemotePath.Folder(_remotePath.Text));
        _remotePath.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) await LoadRemoteAsync(_remotePath.Text); };
        remoteTop.Controls.AddRange(new Control[] { _server, connect, _remotePath, rup });
        var remoteCard = Ui.Card(_remote);
        _remote.DoubleClick += async (_, _) =>
        {
            if (_remote.SelectedItems.Count == 1 && _remote.SelectedItems[0].Tag is RemoteEntry { IsDirectory: true } e) await LoadRemoteAsync(e.FullPath);
        };
        split.Panel2.Controls.Add(remoteCard);
        split.Panel2.Controls.Add(remoteTop);

        var actions = Ui.Row();
        actions.Dock = DockStyle.Bottom;
        var uploadBtn = Ui.Button("Upload →", primary: true);
        var downloadBtn = Ui.Button("← Download");
        uploadBtn.Click += async (_, _) => await UploadAsync(_local.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<FileSystemInfo>().ToList());
        downloadBtn.Click += async (_, _) => await DownloadAsync(_remote.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<RemoteEntry>().ToList());
        SetUpDragAndDrop();
        var compareBtn = Ui.Button("Compare", width: 100, icon: Glyph.List);
        new ToolTip().SetToolTip(compareBtn, "Compare the two open folders: what's missing or different on either side. Nothing is deleted.");
        compareBtn.Click += async (_, _) => await CompareAsync();
        var syncBtn = Ui.Button("Sync", width: 90, icon: Glyph.Sync);
        new ToolTip().SetToolTip(syncBtn, "Make the server folder match this PC's folder, subfolders too. You see a preview first.");
        syncBtn.Click += (_, _) => OpenSync();
        var editBtn = Ui.Button("Edit", width: 80, icon: Glyph.Edit);
        new ToolTip().SetToolTip(editBtn, "Open the selected server file in an editor; each save is uploaded and verified.");
        editBtn.Click += async (_, _) => await EditAsync();
        var termBtn = Ui.Button("Terminal", width: 110, icon: Glyph.Terminal);
        new ToolTip().SetToolTip(termBtn, "Open an SSH terminal on this server (Windows' own ssh).");
        termBtn.Click += (_, _) => OpenTerminal();
        actions.Controls.AddRange(new Control[] { uploadBtn, downloadBtn, compareBtn, syncBtn, editBtn, termBtn, _status });

        SetUpFileManager(remoteTop);
        Controls.Add(split);
        Controls.Add(actions);
        VisibleChanged += (_, _) => { if (Visible) ReloadServers(); };
        LoadLocal(_localPath.Text);
    }

    public void ReloadServers()
    {
        var current = _server.SelectedItem as DestinationProfile;
        _server.Items.Clear();
        foreach (var p in _manager.Settings.Destinations) _server.Items.Add(p);
        if (current != null && _server.Items.Contains(current)) _server.SelectedItem = current;
        else if (_server.Items.Count > 0) _server.SelectedIndex = 0;
    }

    private void LoadLocal(string path)
    {
        try
        {
            var dir = new DirectoryInfo(path);
            _localItems = dir.GetFileSystemInfos().ToList();
            RenderLocal();
            _localPath.Text = dir.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _status.Text = ex.Message;
        }
    }

    private async Task ConnectAsync()
    {
        if (_server.SelectedItem is not DestinationProfile p || _manager.TargetFactory == null) return;
        if (_target != null) await _target.DisposeAsync();
        _status.Text = $"Connecting to {p.Name}…";
        try
        {
            _target = _manager.TargetFactory(p);
            await _target.PreflightAsync(0, CancellationToken.None);
            await LoadRemoteAsync(p.RemoteFolder);
            _status.Text = $"Connected to {p.Name}";
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
            _target = null;
        }
        RenderTabs();
    }

    private async Task LoadRemoteAsync(string folder)
    {
        if (_target == null) { _status.Text = "Click Open to connect to the server first."; return; }
        try
        {
            var entries = await _target.ListAsync(folder, CancellationToken.None);
            _remoteItems = entries;
            RenderRemote();
            _remotePath.Text = folder;
            if (entries.Count >= RemoteLimits.MaxListing) _status.Text = $"Showing the first {RemoteLimits.MaxListing:N0} items in this folder.";
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async Task CompareAsync()
    {
        if (_target == null || _server.SelectedItem is not DestinationProfile p) { _status.Text = "Open a server first."; return; }
        var folder = string.IsNullOrWhiteSpace(_remotePath.Text) ? p.RemoteFolder : _remotePath.Text;
        try
        {
            var remote = await _target.ListAsync(folder, CancellationToken.None);
            using var dlg = new CompareDialog(_manager, _target, Clone(p, folder), _localPath.Text, remote);
            dlg.ShowDialog(this);
        }
        /* Any server error (SSH, FTP, network) is shown, like the folder listing does. */
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private void OpenSync()
    {
        if (_target == null || _server.SelectedItem is not DestinationProfile p) { _status.Text = "Open a server first."; return; }
        var folder = string.IsNullOrWhiteSpace(_remotePath.Text) ? p.RemoteFolder : _remotePath.Text;
        using var dlg = new SyncDialog(_manager, _target, p, _localPath.Text, folder);
        dlg.ShowDialog(this);
        RefreshWhenDone(folder);
    }

    private async Task EditAsync()
    {
        if (_target == null || _server.SelectedItem is not DestinationProfile p) { _status.Text = "Open a server first."; return; }
        if (_remote.SelectedItems.Count != 1 || _remote.SelectedItems[0].Tag is not RemoteEntry e) { _status.Text = "Select one server file to edit."; return; }
        try { _status.Text = await RemoteEdit.OpenAsync(this, _manager, p, _target, e); }
        /* Any server error (SSH, FTP, network) or a refused name is shown, like the folder listing does. */
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private void OpenTerminal()
    {
        if (_server.SelectedItem is not DestinationProfile p) { _status.Text = "Choose a server first."; return; }
        if (!TerminalCommand.Supports(p)) { _status.Text = "A terminal is only for SFTP and SCP servers."; return; }
        try
        {
            var args = TerminalCommand.SshArguments(p);
            /* Windows Terminal when it is installed, else the classic console. One argument per item, no shell. */
            var wt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");
            var psi = File.Exists(wt) ? new System.Diagnostics.ProcessStartInfo(wt) : new System.Diagnostics.ProcessStartInfo("ssh.exe");
            psi.UseShellExecute = false;
            if (File.Exists(wt)) { psi.ArgumentList.Add("--title"); psi.ArgumentList.Add(p.Name); psi.ArgumentList.Add("ssh.exe"); }
            foreach (var a in args) psi.ArgumentList.Add(a);
            System.Diagnostics.Process.Start(psi);
            var known = _manager.HostKeys.Known(p.Host, p.Port);
            _status.Text = known == null ? "Terminal opened." : $"Terminal opened. If ssh asks about the key, it should be {known}.";
        }
        catch (Exception ex) when (ex is ArgumentException or System.ComponentModel.Win32Exception) { _status.Text = "Couldn't open a terminal: " + ex.Message; }
    }

    /* The server's settings travel with it (security choices, device check, proxy): the same from Explorer as from Transfers. */
    private static DestinationProfile Clone(DestinationProfile p, string folder) => JobManager.WithFolder(p, folder);
}

/// <summary>Transfer records, verification and receipts.</summary>
internal sealed class HistoryView : Panel
{
    private readonly JobManager _manager;
    private readonly ListView _list = Ui.List(("Finished", 130), ("File", 220), ("Size", 110), ("Result", 110), ("Check", 150), ("Delivered to", 220), ("Source", 260));
    private readonly Label _count = new() { AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, Padding = new Padding(8, 10, 0, 0) };

    public HistoryView(JobManager manager)
    {
        _manager = manager;
        BackColor = Theme.Background;
        var buttons = Ui.Row();
        buttons.Dock = DockStyle.Top;
        var receipt = Ui.Button("File Passport", width: 140, icon: Glyph.Shield);
        new ToolTip().SetToolTip(receipt, "Save a receipt signed with this PC's key. Anyone can check it with vxcli verify-receipt.");
        var timeline = Ui.Button("Time Machine", width: 130, icon: Glyph.History);
        new ToolTip().SetToolTip(timeline, "Speed over time and what happened, with a diagnostic report to send.");
        timeline.Click += (_, _) => { if (Selected() is { } t) { using var dlg = new TimelineDialog(t); dlg.ShowDialog(this); } };
        _list.DoubleClick += (_, _) => { if (Selected() is { } t) { using var dlg = new TimelineDialog(t); dlg.ShowDialog(this); } };
        var check = Ui.Button("Check for update", width: 150, icon: Glyph.Shield);
        new ToolTip().SetToolTip(check, "Newer version and known security issues. Runs only when you click; GitHub release files get both checks.");
        check.Click += (_, _) => { if (Selected() is { } c) { using var dlg = new SoftwareCheckDialog(_manager, c); dlg.ShowDialog(this); } };
        var online = Ui.Button("Check online", width: 130, icon: Glyph.Globe);
        new ToolTip().SetToolTip(online, "Look the selected files up in online services (hash only, after you press Start). Reports only.");
        online.Click += (_, _) =>
        {
            var chosen = _list.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<TransferRecord>().ToList();
            if (chosen.Count == 0) return;
            using var dlg = new OnlineCheckDialog(_manager, chosen);
            dlg.ShowDialog(this);
        };
        var copy = Ui.Button("Copy SHA-256", width: 120);
        var open = Ui.Button("Show file", width: 100);
        receipt.Click += (_, _) => ExportReceipt();
        copy.Click += (_, _) => { if (Selected()?.Sha256 is { } s) Ui.TrySetClipboard(s); };
        open.Click += (_, _) =>
        {
            if (Selected()?.LocalPath is { } p && File.Exists(p)) Shell.Reveal(p);
        };
        var report = Ui.Button("Delivery report", width: 150, icon: Glyph.List);
        new ToolTip().SetToolTip(report, "Where this file went and how each copy was checked, as a page or a spreadsheet file.");
        report.Click += (_, _) => { if (Selected() is { } rr) SaveReport(rr); };
        var delete = Ui.Button("Delete", width: 96, icon: Glyph.Delete);
        new ToolTip().SetToolTip(delete, "Delete the selected records from History. Downloaded files are not touched.");
        delete.Click += (_, _) => DeleteSelected();
        var menu = new ContextMenuStrip();
        menu.Items.Add("Delete from History", null, (_, _) => DeleteSelected());
        menu.Items.Add("Clear History…", null, (_, _) => ClearAll());
        _list.ContextMenuStrip = menu;
        _list.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) { DeleteSelected(); e.Handled = true; } };
        buttons.Controls.AddRange(new Control[] { receipt, timeline, check, online, copy, open, report, delete, _count });
        /* Buttons work on the selected row: off until one is chosen. */
        void Enable()
        {
            var r = Selected();
            receipt.Enabled = r != null;
            timeline.Enabled = r != null;
            online.Enabled = r != null;
            check.Enabled = r != null && r.Source.StartsWith("http", StringComparison.OrdinalIgnoreCase);
            copy.Enabled = r?.Sha256 != null;
            open.Enabled = r?.LocalPath is { } lp && File.Exists(lp);
            delete.Enabled = r != null;
            report.Enabled = r is { Deliveries.Count: > 0 };
        }
        _list.SelectedIndexChanged += (_, _) => Enable();
        Enable();
        Controls.Add(Ui.Card(_list));
        Controls.Add(buttons);
        _manager.History.Changed += (_, _) => { if (IsHandleCreated) BeginInvoke(new Action(Reload)); };
        Reload();
    }

    private TransferRecord? Selected() => _list.SelectedItems.Count == 0 ? null : _list.SelectedItems[0].Tag as TransferRecord;

    private void SaveReport(TransferRecord r)
    {
        using var dlg = new SaveFileDialog
        {
            FileName = $"{Path.GetFileNameWithoutExtension(r.FileName)}.delivery-report",
            Filter = "Readable page (*.html)|*.html|Spreadsheet (*.csv)|*.csv",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var html = dlg.FilterIndex == 1;
            File.WriteAllText(dlg.FileName, html ? DeliveryReport.Html(r) : DeliveryReport.Csv(r));
            if (html) Shell.Open(dlg.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MessageBox.Show(this, "The report couldn't be saved: " + ex.Message, "Delivery report"); }
    }

    private void DeleteSelected()
    {
        var chosen = _list.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<TransferRecord>().ToList();
        if (chosen.Count == 0) return;
        var what = chosen.Count == 1 ? chosen[0].FileName : $"{chosen.Count} records";
        if (MessageBox.Show(this, $"Delete {what} from History?\n\nThe downloaded files stay where they are. A File Passport already saved stays valid.",
                "History", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        Try(() => _manager.History.Remove(chosen.Select(r => r.Id)));
    }

    private void ClearAll()
    {
        var count = _manager.History.All.Count;
        if (count == 0) return;
        if (MessageBox.Show(this, $"Delete all {count} records from History?\n\nThe downloaded files stay where they are. This can't be undone.",
                "History", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        Try(() => _manager.History.Clear());
    }

    private void Try(Func<int> action)
    {
        try { action(); }
        /* History could not be saved (disk full, file locked): nothing was deleted, and saying so is enough. */
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MessageBox.Show(this, "History couldn't be saved: " + ex.Message, "History"); }
    }

    public void Reload()
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        var all = _manager.History.All;
        _count.Text = all.Count > 1000 ? $"Latest 1,000 of {all.Count:N0}" : "";
        foreach (var r in all.Take(1000))
        {
            var delivered = string.Join(", ", r.Deliveries.Select(d => $"{d.Destination} ({d.Outcome.Split(':')[0]})"));
            _list.Items.Add(new ListViewItem(new[]
            {
                r.Finished.ToString("yyyy-MM-dd HH:mm"), r.FileName,
                r.Received is { } got && got < r.Size ? $"{TransferRow.Format(got)} of {TransferRow.Format(r.Size)}" : TransferRow.Format(r.Size), r.State,
                r.Verification + (r.TimeSaved != null ? " · " + r.TimeSaved : ""), delivered, r.Source,
            }) { Tag = r, ToolTipText = r.Error ?? r.Doctor ?? "" });
        }
        _list.EndUpdate();
    }

    private void ExportReceipt()
    {
        if (Selected() is not { } r) return;
        using var dlg = new SaveFileDialog
        {
            FileName = $"{r.FileName}.passport",
            Filter = "File Passport, readable page (*.html)|*.html|Signed receipt, data only (*.json)|*.json",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            /* Signed with this PC's key, so anyone can check nothing in it was changed. The page
               carries the signed data inside it, so it checks the same way. */
            var signed = Receipts.Sign(r, SigningKey.Get());
            var html = dlg.FilterIndex == 1;
            File.WriteAllText(dlg.FileName, html ? Receipts.PassportHtml(signed) : signed);
            if (html) Shell.Open(dlg.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            MessageBox.Show(this, $"Could not save the receipt: {ex.Message}", "VeraXfer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
