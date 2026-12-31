using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Links;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

internal static class Ui
{
    /// <summary>A menu made for one click: freed once it closes, so right-clicking all day doesn't pile up windows.</summary>
    public static ContextMenuStrip OneShot()
    {
        var menu = new ContextMenuStrip();
        /* After the click handler has run: Closed comes before ItemClicked's action finishes on some paths. */
        menu.Closed += (_, _) => SynchronizationContext.Current?.Post(_ => menu.Dispose(), null);
        return menu;
    }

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

    /// <summary>Said where a copy didn't happen.</summary>
    public const string ClipboardBusy = "Another app is using the clipboard. Try again.";

    /// <summary>
    /// Buttons that work on the chosen row are off until one is chosen. Returns the same check, to call after the list has
    /// been filled again: Windows doesn't say that the chosen row went with the others.
    /// </summary>
    public static Action OnSelection(ListView list, params Control[] buttons)
    {
        void Set()
        {
            var chosen = list.SelectedItems.Count > 0;
            foreach (var b in buttons) b.Enabled = chosen;
        }
        list.SelectedIndexChanged += (_, _) => Set();
        Set();
        return Set;
    }

    public static Button Button(string text, bool primary = false, int width = 110, string? icon = null)
    {
        var b = new PillButton { Text = text, Kind = primary ? PillKind.Primary : PillKind.Secondary, IconGlyph = icon, Margin = new Padding(0, 0, 8, 0) };
        b.Width = Math.Max(width, b.PreferredWidthFor());
        return b;
    }

    /// <summary>A bar at the bottom is as tall as its buttons really are at this screen's scale, so they never touch the edge.</summary>
    public static void FitsButtons(this FlowLayoutPanel bar) => bar.Layout += (_, _) =>
    {
        var tallest = bar.Controls.Cast<Control>().Select(c => c.Height + c.Margin.Vertical).DefaultIfEmpty(0).Max();
        var wanted = tallest + bar.Padding.Top + Math.Max(bar.Padding.Bottom, bar.LogicalToDeviceUnits(4));
        if (bar.Height < wanted) bar.Height = wanted;
    };

    public static Label Heading(string text) => new()
    {
        Text = text, Font = Theme.Title, ForeColor = Theme.Text, AutoSize = true, Margin = new Padding(0, 12, 0, 6),
    };

    public static Label Note(string text)
    {
        var l = new Label { Text = text, Font = Theme.Small, ForeColor = Theme.Muted, AutoSize = true, Margin = new Padding(0, 0, 0, 8) };
        l.MaximumSize = new Size(l.LogicalToDeviceUnits(760), 0);
        /* Wraps inside a window narrower than the note. A parent that sizes itself to its contents has no width of its own to follow. */
        void Fit()
        {
            if (l.Parent is not { AutoSize: false } p) return;
            var room = p.ClientSize.Width - p.Padding.Horizontal - l.Margin.Horizontal;
            if (room > 100) l.MaximumSize = new Size(Math.Min(l.LogicalToDeviceUnits(760), room), 0);
        }
        /* Follows only its current parent: moved or removed, it lets go of the old one, so a rebuilt list leaves no handlers behind. */
        Control? following = null;
        void Resized(object? sender, EventArgs e) => Fit();
        void Follow(Control? parent)
        {
            if (following != null) following.ClientSizeChanged -= Resized;
            following = parent;
            if (following != null) following.ClientSizeChanged += Resized;
        }
        l.ParentChanged += (_, _) => { Follow(l.Parent); Fit(); };
        l.Disposed += (_, _) => Follow(null);
        return l;
    }

    /// <summary>
    /// Runs this on the control's thread from any thread. Does nothing once the window is gone (closing, or closed
    /// between the check and the call), so a late answer from the network never throws on a dead window.
    /// </summary>
    public static void Post(Control c, Action a)
    {
        if (c.IsDisposed || c.Disposing || !c.IsHandleCreated) return;
        try { c.BeginInvoke(a); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
    }

    /// <summary>Sizes a window given for 100% to this screen's scale, never larger than the screen.</summary>
    public static void SizeTo(Form f, int width, int height)
    {
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        f.ClientSize = new Size(Math.Min(f.LogicalToDeviceUnits(width), area.Width - 40), Math.Min(f.LogicalToDeviceUnits(height), area.Height - 80));
    }

    /// <summary>Rows a little taller than Windows' default, so lists breathe like the rest of the app.</summary>
    private static readonly ImageList RowHeight = new() { ImageSize = new Size(1, 30) };

    public static ListView List(params (string title, int width)[] columns)
    {
        var lv = new ListView
        {
            View = View.Details, FullRowSelect = true, HideSelection = false, BorderStyle = BorderStyle.None,
            Font = Theme.Body, BackColor = Theme.Surface, ForeColor = Theme.Text, OwnerDraw = true, SmallImageList = RowHeight,
        };
        /* Widths are for 100%; they grow with the text at 125% and 150%. */
        foreach (var (title, width) in columns) lv.Columns.Add(title, lv.LogicalToDeviceUnits(width));
        /* Flat headers in the theme. */
        lv.DrawColumnHeader += (_, e) =>
        {
            using (var bg = new SolidBrush(Theme.SurfaceSunken)) e.Graphics.FillRectangle(bg, e.Bounds);
            using (var line = new Pen(Theme.Border)) e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            var alignRight = e.Header?.TextAlign == HorizontalAlignment.Right;
            TextRenderer.DrawText(e.Graphics, e.Header?.Text ?? "", Theme.Tiny, new Rectangle(e.Bounds.X + 10, e.Bounds.Y, e.Bounds.Width - 18, e.Bounds.Height),
                Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | (alignRight ? TextFormatFlags.Right : TextFormatFlags.Left));
        };
        /* Rows: our colours for selection and hover; folders get an icon and weight. Keyboard, selection and screen
           readers stay the ListView's own. */
        lv.DrawItem += (_, e) => e.DrawDefault = false;
        lv.DrawSubItem += (_, e) =>
        {
            if (e.Item == null || e.SubItem == null) { e.DrawDefault = true; return; }
            var g = e.Graphics;
            var selected = e.Item.Selected;
            /* Windows hands column 0 the whole row's width; its own column is what the text may use. */
            var cell = e.ColumnIndex == 0 ? new Rectangle(e.Bounds.X, e.Bounds.Y, lv.Columns[0].Width, e.Bounds.Height) : e.Bounds;
            var back = selected ? (lv.Focused ? Theme.RowSelected : Color.FromArgb(244, 245, 250)) : Theme.Surface;
            using (var b = new SolidBrush(back)) g.FillRectangle(b, cell);
            using (var line = new Pen(Theme.RowLine)) g.DrawLine(line, cell.Left, cell.Bottom - 1, cell.Right, cell.Bottom - 1);
            var folder = e.Item.Tag is DirectoryInfo or RemoteEntry { IsDirectory: true };
            var x = cell.X + 10;
            if (e.ColumnIndex == 0 && lv.CheckBoxes)
            {
                /* Ticked lists (clean up, send to many, links…) must show what is ticked: drawn like Windows does. */
                var state = e.Item.Checked ? System.Windows.Forms.VisualStyles.CheckBoxState.CheckedNormal : System.Windows.Forms.VisualStyles.CheckBoxState.UncheckedNormal;
                var size = CheckBoxRenderer.GetGlyphSize(g, state);
                CheckBoxRenderer.DrawCheckBox(g, new Point(cell.X + 6, cell.Y + (cell.Height - size.Height) / 2), state);
                x = cell.X + 6 + size.Width + 8;
            }
            if (e.ColumnIndex == 0 && (folder || e.Item.Tag is FileInfo or RemoteEntry))
            {
                TextRenderer.DrawText(g, folder ? "\uE8B7" : "\uE7C3", Theme.IconSmall, new Rectangle(x - 2, cell.Y, 18, cell.Height),
                    folder ? Color.FromArgb(139, 140, 249) : Color.FromArgb(148, 163, 184), TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
                x += 22;
            }
            var right = lv.Columns[e.ColumnIndex].TextAlign == HorizontalAlignment.Right;
            /* A cell's own colour (certificate expiry, check results) wins; otherwise secondary columns are muted. */
            var colour = e.ColumnIndex == 0 ? e.Item.ForeColor
                : !e.Item.UseItemStyleForSubItems && e.SubItem.ForeColor != lv.ForeColor ? e.SubItem.ForeColor
                : e.Item.ForeColor == Theme.Text ? Theme.Muted : e.Item.ForeColor;
            TextRenderer.DrawText(g, e.SubItem.Text, folder && e.ColumnIndex == 0 ? Theme.BodyStrong : Theme.Body,
                new Rectangle(x, cell.Y, Math.Max(0, cell.Right - x - 8), cell.Height), colour,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine
                | (right ? TextFormatFlags.Right : TextFormatFlags.Left));
        };
        /* The tick changes before Windows repaints the row; make sure it does. */
        lv.ItemChecked += (_, e) => lv.Invalidate(e.Item.Bounds);
        lv.GotFocus += (_, _) => lv.Invalidate();
        lv.LostFocus += (_, _) => lv.Invalidate();
        return lv;
    }

    /// <summary>The upright scroll bar comes with more rows: the last column makes room for it, so no second bar comes along.</summary>
    public static ListView MakesRoom(this ListView lv, bool fill = false)
    {
        var wanted = lv.Columns[^1].Width;
        lv.ClientSizeChanged += (_, _) =>
        {
            var last = lv.Columns[^1];
            var room = lv.ClientSize.Width - lv.Columns.Cast<ColumnHeader>().Sum(c => c.Width) + last.Width;
            if (room >= wanted / 2) last.Width = fill ? room : Math.Min(wanted, room);
        };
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

    /// <summary>A tooltip that goes away with its control (a ToolTip made per control and never disposed keeps a window alive).</summary>
    public static void Tip(Control c, string text)
    {
        var tip = new ToolTip();
        tip.SetToolTip(c, text);
        c.Disposed += (_, _) => tip.Dispose();
    }

    /// <summary>A row of buttons that wraps onto a second line when the view is narrower than the row, so none is cut off.</summary>
    public static FlowLayoutPanel WrapRow(Control host)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true, Margin = new Padding(0, 4, 0, 4),
        };
        void Fit() => row.MaximumSize = new Size(Math.Max(200, host.ClientSize.Width - host.Padding.Horizontal - 8), 0);
        host.Resize += (_, _) => Fit();
        Fit();
        return row;
    }
}

/// <summary>Links with their speed lanes, metered consent, speed limit and Compare links.</summary>
internal sealed class NetworkView : Panel
{
    private readonly JobManager _manager;
    private readonly FlowLayoutPanel _links = new() { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true };
    private readonly Dictionary<string, SparklineControl> _lanes = new();
    private readonly NumericUpDown _limit = new() { Minimum = 0, Maximum = 100000, DecimalPlaces = 1, Increment = 1, Width = 90 };
    private readonly NumericUpDown _uploadLimit = new() { Minimum = 0, Maximum = 100000, DecimalPlaces = 1, Increment = 1, Width = 90 };
    private readonly TextField _compareUrl = new() { Width = 460, PlaceholderText = "A large file URL to test each link with" };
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
            Ui.Tip(l, tip);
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
        _manager.Links.LinksChanged += (_, _) => Ui.Post(this, RebuildLinks);
        RebuildLinks();
    }

    /* Pixels at 100% scale, grown with this screen's scale. */
    private int P(int v) => LogicalToDeviceUnits(v);
    private int RowWidth => Math.Clamp(ClientSize.Width - P(30), P(480), P(900));

    private static string Short(string? text) => text is { Length: > 80 } ? text[..80] + "…" : text ?? "";

    private int _linksRead;

    /// <summary>Reads the links off the window's thread (adapters can take seconds to answer), then rebuilds the rows.</summary>
    private async void RebuildLinks()
    {
        var mine = ++_linksRead;
        IReadOnlyList<LinkInfo> links;
        try { links = await Task.Run(() => _manager.Links.Discover()); }
        catch (System.Net.NetworkInformation.NetworkInformationException) { return; }
        /* A newer read or a closed view wins. */
        if (mine != _linksRead || IsDisposed) return;
        _links.SuspendLayout();
        /* Removed rows are disposed, not left holding window handles (or their tooltips). */
        var old = _links.Controls.Cast<Control>().ToList();
        _links.Controls.Clear();
        foreach (var c in old) c.Dispose();
        _lanes.Clear();
        if (links.Count == 0) _links.Controls.Add(Ui.Note("No network links with a gateway were found."));
        foreach (var link in links)
        {
            var row = new CardPanel { Width = RowWidth, Height = P(70), Margin = new Padding(0, 0, 0, 4) };
            var name = new Label { Text = link.Name, Font = Theme.Title, Location = new Point(P(24), P(12)), AutoSize = true, BackColor = Theme.Surface };
            var info = new Label
            {
                Text = $"{link.Kind} · {link.LocalV4?.ToString() ?? link.LocalV6?.ToString()}{(link.LooksMetered ? " · metered" : "")}",
                Font = Theme.Small, ForeColor = Theme.Muted, Location = new Point(P(24), P(34)), AutoSize = true, BackColor = Theme.Surface,
            };
            row.Controls.Add(name);
            row.Controls.Add(info);
            if (link.LooksMetered)
            {
                var allow = new CheckBox { Text = "Allow", Checked = _manager.Links.IsAllowed(link), Location = new Point(RowWidth - P(360), P(22)), AutoSize = true, BackColor = Theme.Surface, Anchor = AnchorStyles.Top | AnchorStyles.Right };
                var id = link.Id;
                allow.CheckedChanged += (_, _) => { _manager.Links.AllowMetered(id, allow.Checked); _manager.SaveSettings(); };
                row.Controls.Add(allow);
            }
            /* This link's own download limit (0 = none), on top of the overall one. */
            var linkId = link.Id;
            var own = new NumericUpDown
            {
                Minimum = 0, Maximum = 100000, DecimalPlaces = 1, Width = P(70), Location = new Point(RowWidth - P(474), P(20)), Anchor = AnchorStyles.Top | AnchorStyles.Right,
                AccessibleName = $"Download limit for {link.Name} in Mbps, 0 for none",
                Value = (decimal)(_manager.Settings.LinkLimitsMbps.TryGetValue(linkId, out var cap) ? cap : 0),
            };
            Ui.Tip(own, $"Download limit for {link.Name} only, in Mbps. 0 = no limit of its own.");
            own.ValueChanged += (_, _) => { _manager.SetLinkLimit(linkId, own.Value > 0 ? (double)own.Value : null); _manager.SaveSettings(); };
            row.Controls.Add(own);
            var limit = new Label { Text = "Limit", AutoSize = true, BackColor = Theme.Surface, ForeColor = Theme.Muted, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            limit.Location = new Point(own.Left - limit.PreferredSize.Width - P(6), P(23));
            row.Controls.Add(limit);
            row.Controls.Add(new Label { Text = "Mbps", AutoSize = true, Location = new Point(RowWidth - P(400), P(23)), BackColor = Theme.Surface, ForeColor = Theme.Muted, Anchor = AnchorStyles.Top | AnchorStyles.Right });
            var lane = new SparklineControl { Location = new Point(RowWidth - P(300), P(17)), Size = new Size(P(270), P(30)), Anchor = AnchorStyles.Top | AnchorStyles.Right };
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
    /// <summary>"Lab server…" in the Devices menu: the window shows it in Explorer's bottom panel.</summary>
    public event EventHandler? LabServerRequested;
    /// <summary>"Deployment Studio…" in the Devices menu.</summary>
    public event EventHandler? DeploymentRequested;
    private readonly ListView _list = Ui.List(("Name", 160), ("Protocol", 80), ("Server", 220), ("Folder", 180), ("Sign-in", 150), ("Jump host", 120), ("Minimum check", 110));
    private readonly Label _status = Ui.Note("");
    /* Shown in the empty list, so it never looks like a list that failed to load. */
    private readonly Action _enable;
    private readonly Label _empty = new() { Text = "No servers yet. Press Add server to set one up.", AutoSize = true, ForeColor = Theme.Muted, BackColor = Theme.Surface, Font = Theme.Body };

    public DestinationsView(JobManager manager)
    {
        _manager = manager;
        _list.Controls.Add(_empty);
        _list.Resize += (_, _) => PlaceEmpty();
        BackColor = Theme.Background;
        var buttons = Ui.WrapRow(this);
        var add = Ui.Button("Add server", primary: true);
        var edit = Ui.Button("Edit");
        var remove = Ui.Button("Remove");
        var test = Ui.Button("Server Doctor", width: 140, icon: Glyph.Shield);
        Ui.Tip(test, "Check everything a transfer needs from this server: reach, sign-in, security, folder, space, verification.");
        var forget = Ui.Button("Forget password", width: 140);
        forget.Click += (_, _) =>
        {
            if (Selected() is not { } p || _manager.Secrets is not SecretBroker broker) return;
            if (MessageBox.Show(this, $"Forget the saved password for {p.Name}? You'll have to type it again.", "Forget password",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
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
            if (MessageBox.Show(this, $"Remove {p.Name}? Its saved password is deleted too." + UsedBy(p.Name), "Remove server",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            _manager.Settings.Destinations.Remove(p);
            _manager.Secrets.Set(p.SecretKey, null);
            _manager.Secrets.Set(p.JumpSecretKey, null);
            _manager.SaveSettings();
            Reload();
        };
        test.Click += (_, _) => { if (Selected() is { } sp) { using var dlg = new ServerDoctorDialog(_manager, sp); dlg.ShowDialog(this); } };
        var recipes = Ui.Button("Recipes", width: 110, icon: Glyph.List);
        Ui.Tip(recipes, "Saved ways to handle a download: folder, SHA-256 rule, servers, backup.");
        recipes.Click += (_, _) => { using (var dlg = new RecipesDialog(_manager)) dlg.ShowDialog(this); Reload(); };
        var import = Ui.Button("Import", width: 100, icon: Glyph.Import);
        Ui.Tip(import, "Add the servers saved in FileZilla, WinSCP or PuTTY. Passwords aren't imported.");
        import.Click += (_, _) =>
        {
            using var dlg = new ImportSitesDialog(_manager);
            if (dlg.ShowDialog(this) == DialogResult.OK) { _status.Text = $"Added {dlg.Added} server{(dlg.Added == 1 ? "" : "s")}."; Reload(); }
        };
        var devices = Ui.Button("Devices", width: 120, icon: Glyph.More);
        Ui.Tip(devices, "Tools for groups of servers and network devices.");
        devices.Click += (_, _) =>
        {
            var menu = Ui.OneShot();
            menu.Items.Add("Deployment Studio…", null, (_, _) => DeploymentRequested?.Invoke(this, EventArgs.Empty));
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
            menu.Items.Add("Lab server…", null, (_, _) => LabServerRequested?.Invoke(this, EventArgs.Empty));
            menu.Show(devices, new Point(0, devices.Height));
        };
        buttons.Controls.AddRange(new Control[] { add, edit, remove, test, forget, recipes, import, devices });
        _enable = Ui.OnSelection(_list, edit, remove, test, forget);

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
                p.Name, (p.Protocol == DeliveryProtocol.RemotePc ? "Remote PC" : p.Protocol.ToString().ToUpperInvariant()) + (p.Protocol == DeliveryProtocol.Ftp ? " (unencrypted)" : p.AllowLegacySsh ? " (older algorithms)" : ""),
                p.Place, p.RemoteFolder,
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
        _empty.Visible = _list.Items.Count == 0;
        PlaceEmpty();
        _enable();
    }

    private void PlaceEmpty() =>
        _empty.Location = new Point(Math.Max(0, (_list.ClientSize.Width - _empty.Width) / 2), _list.LogicalToDeviceUnits(90));

    private bool Saved(DestinationProfile p) => _manager.Secrets is SecretBroker b && b.IsSaved(p.SecretKey);

    /// <summary>Recipes that send to it: without it they send nothing there, so that is said before it goes.</summary>
    private string UsedBy(string server)
    {
        var used = _manager.Settings.Recipes.Where(r => r.Destinations.Contains(server, StringComparer.OrdinalIgnoreCase)).Select(r => r.Name).ToList();
        return used.Count == 0 ? "" : $"\n\nThese recipes send to it and won't any more: {string.Join(", ", used)}.";
    }

    private void Edit(DestinationProfile? existing)
    {
        var oldName = existing?.Name;
        using var dlg = new DestinationDialog(_manager, existing);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (oldName != null && oldName != dlg.Profile.Name) _manager.ServerWasRenamed(oldName, dlg.Profile.Name);
        if (existing == null) _manager.Settings.Destinations.Add(dlg.Profile);
        _manager.SaveSettings();
        Reload();
    }

}

/// <summary>Local and remote browsing; upload and download between them.</summary>
internal sealed partial class ExplorerView : Panel
{
    private readonly JobManager _manager;
    private readonly LabServerPanel _lab;
    private readonly TextField _localPath = new() { AccessibleName = "Folder on this PC" };
    private readonly ListView _local = Ui.List(("Name", 240), ("Size", 92), ("Modified", 96));
    private readonly TextField _remotePath = new() { AccessibleName = "Folder on the server" };
    private readonly Label _remoteHint = new() { Text = "Type a server above and press Connect, or pick one from Saved.", AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Theme.Muted, BackColor = Theme.Surface, Font = Theme.Small };
    private readonly ListView _remote = Ui.List(("Name", 240), ("Size", 92), ("Modified", 96), ("Rights", 92));
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Fill, ForeColor = Theme.Muted, Font = Theme.Small, TextAlign = ContentAlignment.MiddleRight, AutoEllipsis = true, BackColor = Theme.Surface };
    private readonly Label _localFooter = new() { AutoSize = false, Dock = DockStyle.Bottom, Height = 30, ForeColor = Theme.Muted, Font = Theme.Small, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(12, 0, 12, 0), BackColor = Theme.Surface };
    private readonly Label _remoteFooter = new() { AutoSize = false, Dock = DockStyle.Bottom, Height = 30, ForeColor = Theme.Muted, Font = Theme.Small, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(12, 0, 12, 0), BackColor = Theme.Surface };
    private readonly Label _remoteName = new() { AutoSize = false, Font = Theme.BodyStrong, ForeColor = Theme.Text, BackColor = Theme.Surface, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Text = "Server" };
    private IDeliveryTarget? _target;
    /// <summary>The server the open tab shows: a saved one, or one typed into quick connect.</summary>
    private DestinationProfile? _profile;

    /// <summary>Quick connect, shown in the window's top bar while Explorer is open.</summary>
    public Control HeaderBar => _quick;

    /// <summary>Set by the window, so the queue in the bottom panel can open "What's happening" and the Doctor.</summary>
    public TransferHandlers? Handlers { get; set; }

    public ExplorerView(JobManager manager, LabServerPanel lab)
    {
        _manager = manager;
        _lab = lab;
        BackColor = Theme.Background;
        _localPath.Text = _manager.Settings.DefaultFolder;
        _quick = BuildQuickConnect();

        /* Two equal panes with the move buttons between them. */
        var localPane = Pane(BuildLocalHeader(), _local, _localFooter);
        var remotePane = Pane(BuildRemoteHeader(), _remote, _remoteFooter);
        var middle = BuildMiddle();
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = Theme.Background, Padding = new Padding(0, 8, 0, 8) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, P(76)));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        localPane.Margin = remotePane.Margin = new Padding(0);
        middle.Margin = new Padding(0);
        grid.Controls.Add(localPane, 0, 0);
        grid.Controls.Add(middle, 1, 0);
        grid.Controls.Add(remotePane, 2, 0);

        _localFooter.Height = _remoteFooter.Height = P(30);
        _local.DoubleClick += (_, _) =>
        {
            if (_local.SelectedItems.Count == 1 && _local.SelectedItems[0].Tag is DirectoryInfo dir) LoadLocal(dir.FullName);
        };
        _remote.DoubleClick += async (_, _) =>
        {
            if (_remote.SelectedItems.Count == 1 && _remote.SelectedItems[0].Tag is RemoteEntry { IsDirectory: true } e) await LoadRemoteAsync(e.FullPath);
        };
        _local.Columns[1].TextAlign = _remote.Columns[1].TextAlign = HorizontalAlignment.Right;
        /* ClientSizeChanged too: a scrollbar appearing narrows the list without a Resize. */
        _local.ClientSizeChanged += (_, _) => FitColumns(_local);
        _remote.ClientSizeChanged += (_, _) => FitColumns(_remote);
        _remote.Controls.Add(_remoteHint);
        SetUpDragAndDrop();
        SetUpFileManager();

        Controls.Add(grid);
        Controls.Add(_tabStrip);
        Controls.Add(BuildDock());
        VisibleChanged += (_, _) => { if (Visible) RenderTabs(); };
        LoadLocal(_localPath.Text);
    }

    /// <summary>Pixels at 100% scale, grown with this screen's scale.</summary>
    private int P(int v) => LogicalToDeviceUnits(v);

    /// <summary>Name takes what is left; Size, Modified and Rights keep fixed widths, so they are never cut off.</summary>
    private static void FitColumns(ListView list)
    {
        if (list.Columns.Count == 0 || list.ClientSize.Width < 100) return;
        var fixedW = 0;
        for (var i = 1; i < list.Columns.Count; i++) fixedW += list.Columns[i].Width;
        var name = Math.Max(120, list.ClientSize.Width - fixedW - 4);
        if (list.Columns[0].Width != name) list.Columns[0].Width = name;
    }

    /// <summary>A white pane with a hairline border: header row, list, footer.</summary>
    private static Panel Pane(Control header, ListView list, Label footer)
    {
        var pane = new BorderPanel { Dock = DockStyle.Fill, Padding = new Padding(4) };
        list.Dock = DockStyle.Fill;
        header.Dock = DockStyle.Top;
        pane.Controls.Add(list);
        pane.Controls.Add(footer);
        pane.Controls.Add(header);
        return pane;
    }

    private Panel BuildLocalHeader()
    {
        var head = new Panel { Height = P(54), BackColor = Theme.Surface };
        var title = new Label { Text = Glyph.Pc, Font = Theme.Icon, ForeColor = Theme.Muted, AutoSize = false, Size = new Size(P(22), P(38)), TextAlign = ContentAlignment.MiddleCenter, BackColor = Theme.Surface };
        var name = new Label { Text = "This PC", Font = Theme.BodyStrong, ForeColor = Theme.Text, AutoSize = true, BackColor = Theme.Surface };
        var up = IconButton(Glyph.Up, "Up one folder (Backspace)");
        up.Click += (_, _) => LocalUp();
        _localPath.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; LoadLocal(_localPath.Text); } };
        var path = new RoundedInput(_localPath);
        var filter = new RoundedInput(_localFilter) { Width = P(110) };
        head.Controls.AddRange(new Control[] { title, name, up, path, filter });
        head.Resize += (_, _) =>
        {
            title.Location = new Point(P(10), P(8));
            name.Location = new Point(P(34), P(18));
            up.Location = new Point(name.Right + P(10), P(8));
            var fw = head.Width < P(470) ? P(84) : P(110);
            filter.SetBounds(head.Width - fw - P(10), P(8), fw, P(38));
            path.SetBounds(up.Right + P(6), P(8), Math.Max(P(60), filter.Left - up.Right - P(12)), P(38));
        };
        return head;
    }

    private Panel BuildRemoteHeader()
    {
        var head = new Panel { Height = P(54), BackColor = Theme.Surface };
        var icon = new Label { Text = Glyph.Server, Font = Theme.Icon, ForeColor = Theme.Accent, AutoSize = false, Size = new Size(P(22), P(38)), TextAlign = ContentAlignment.MiddleCenter, BackColor = Theme.Surface };
        var up = IconButton(Glyph.Up, "Up one folder (Backspace)");
        up.Click += async (_, _) => await LoadRemoteAsync(RemotePath.Folder(RemoteFolder));
        _remotePath.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await LoadRemoteAsync(_remotePath.Text); } };
        var path = new RoundedInput(_remotePath);
        var star = IconButton(Glyph.Star, "Bookmarks on this server");
        star.Click += (_, _) => ShowBookmarks(star);
        var filter = new RoundedInput(_remoteFilter) { Width = P(110) };
        head.Controls.AddRange(new Control[] { icon, _remoteName, up, path, star, filter });
        void Lay()
        {
            icon.Location = new Point(P(10), P(8));
            var nameW = Math.Min(P(140), TextRenderer.MeasureText(_remoteName.Text, _remoteName.Font).Width + 4);
            _remoteName.SetBounds(P(34), P(8), nameW, P(38));
            up.Location = new Point(_remoteName.Right + P(8), P(8));
            var fw = head.Width < P(470) ? P(84) : P(110);
            filter.SetBounds(head.Width - fw - P(10), P(8), fw, P(38));
            star.Location = new Point(filter.Left - star.Width - P(6), P(8));
            path.SetBounds(up.Right + P(6), P(8), Math.Max(P(60), star.Left - up.Right - P(12)), P(38));
        }
        head.Resize += (_, _) => Lay();
        _remoteName.TextChanged += (_, _) => Lay();
        return head;
    }

    private static PillButton IconButton(string glyph, string tip)
    {
        var b = new PillButton { Text = tip, IconGlyph = glyph, Compact = true, BackColor = Theme.Surface };
        b.Width = b.Height = b.LogicalToDeviceUnits(38);
        return b;
    }

    /// <summary>Between the panes: the two directions big, then Compare, Sync, Terminal and More.</summary>
    private Panel BuildMiddle()
    {
        var col = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Background };
        var upload = new PillButton { Kind = PillKind.Primary, Text = "Upload to server", IconGlyph = "", Height = 48, Width = 48, Compact = true };
        var download = new PillButton { Text = "Download to this PC", IconGlyph = "", Height = 48, Width = 48, Compact = true };
        upload.Width = download.Width = 48;
        var upLabel = Caption("UPLOAD");
        var downLabel = Caption("DOWNLOAD");
        upload.Click += async (_, _) => await UploadAsync(_local.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<FileSystemInfo>().ToList());
        download.Click += async (_, _) => await DownloadAsync(_remote.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<RemoteEntry>().ToList());
        var compare = IconButton(Glyph.Compare, "Compare the two folders: what's missing or different on either side. Nothing is deleted.");
        compare.Click += async (_, _) => await CompareAsync();
        var sync = IconButton(Glyph.Sync, "Sync: make the server folder match this PC's folder. You see a preview first.");
        sync.Click += (_, _) => OpenSync();
        var term = IconButton(Glyph.Terminal, "Terminal: SSH to this server (Windows' own ssh)");
        term.Click += (_, _) => OpenTerminal();
        var more = IconButton(Glyph.More, "More: edit a server file, clean up backups");
        more.Click += (_, _) =>
        {
            var menu = Ui.OneShot();
            /* Also here: on a short window the column has no room for their own buttons. */
            menu.Items.Add("Compare the two folders", null, async (_, _) => await CompareAsync());
            menu.Items.Add("Sync this PC's folder to the server…", null, (_, _) => OpenSync());
            menu.Items.Add("Open a terminal (SSH)", null, (_, _) => OpenTerminal());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Edit the selected server file", null, async (_, _) => await EditAsync());
            menu.Items.Add("Clean up backups here…", null, (_, _) =>
            {
                if (_target == null) { _status.Text = "Open a server first."; return; }
                using var dlg = new CleanupDialog(_target, RemoteFolder);
                dlg.ShowDialog(this);
            });
            menu.Show(more, new Point(more.Width, 0));
        };
        var line = new Panel { Size = new Size(P(28), 1), BackColor = Theme.Border };
        var stack = new Control[] { upload, upLabel, download, downLabel, line, compare, sync, term, more };
        foreach (var c in stack) { c.BackColor = c == line ? Theme.Border : Theme.Background; col.Controls.Add(c); }
        col.Resize += (_, _) =>
        {
            /* Three layouts, roomiest first, so nothing is ever drawn below the visible area (or reachable by Tab
               while out of sight). Compare, Sync and Terminal are also in More, so the smallest keeps them reachable. */
            int[][] layouts =
            {
                new[] { 48, 18, 48, 18, 1, 38, 38, 38, 38 },
                new[] { 40, 0, 40, 0, 0, 34, 34, 34, 34 },
                new[] { 34, 0, 34, 0, 0, 0, 0, 0, 34 },
            };
            int[][] spacing =
            {
                new[] { 4, 14, 4, 14, 14, 8, 8, 8, 0 },
                new[] { 6, 0, 10, 0, 0, 6, 6, 6, 0 },
                new[] { 6, 0, 10, 0, 0, 0, 0, 0, 0 },
            };
            /* Sizes at 100%, grown with this screen's scale. */
            var pick = 0;
            while (pick < layouts.Length - 1 && P(layouts[pick].Sum() + spacing[pick].Sum() + 16) > col.Height) pick++;
            var heights = layouts[pick].Select(h => h == 1 ? 1 : P(h)).ToArray();
            var gaps = spacing[pick].Select(P).ToArray();
            var y = Math.Max(P(8), (col.Height - heights.Sum() - gaps.Sum()) / 2);
            for (var i = 0; i < stack.Length; i++)
            {
                var c = stack[i];
                /* Asked of the layout, not of Visible: that says no for every button while Explorer itself is still hidden. */
                c.Visible = heights[i] > 0;
                if (heights[i] <= 0) continue;
                /* The buttons are square: their width follows the layout's height. */
                var w = c is Label ? col.Width : c is PillButton ? heights[i] : c.Width;
                c.SetBounds((col.Width - w) / 2, y, w, heights[i]);
                y += heights[i] + gaps[i];
            }
        };
        return col;
    }

    private static Label Caption(string text) => new()
    {
        Text = text, Font = Theme.Tiny, ForeColor = Theme.Muted, AutoSize = false, TextAlign = ContentAlignment.TopCenter,
    };

    private int _localRead;
    /// <summary>The folder the left pane really shows (the box may hold something typed but not opened).</summary>
    private string? _localShown;

    /* What every action works on: the folder on screen, never a path typed in the box and not opened. */
    private string LocalFolder => _localShown ?? _localPath.Text;
    private string RemoteFolder => !string.IsNullOrWhiteSpace(_remoteShown) ? _remoteShown : _profile?.RemoteFolder is { Length: > 0 } start ? start : "/";

    /// <summary>
    /// Lists a folder on this PC off the window's thread (a network drive or a folder of 50,000 files can take a while);
    /// the newest request wins if several are made before one finishes.
    /// </summary>
    private async void LoadLocal(string path)
    {
        var mine = ++_localRead;
        try
        {
            var (full, items) = await Task.Run(() =>
            {
                var dir = new DirectoryInfo(path);
                return (dir.FullName, dir.GetFileSystemInfos().ToList());
            });
            if (mine != _localRead || IsDisposed) return;
            _localItems = items;
            _localShown = full;
            _localPath.Text = full;
            RenderLocal();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            if (mine != _localRead || IsDisposed) return;
            _status.Text = ex.Message;
            /* The box goes back to the folder actually shown, as on the server's side. */
            if (_localShown != null) _localPath.Text = _localShown;
        }
    }

    private async Task ConnectAsync() { if (_profile != null) await ConnectAsync(_profile); }

    /// <summary>Opens this server in the current tab (a reconnect when the tab already had one).</summary>
    private bool _connecting;

    private async Task ConnectAsync(DestinationProfile p)
    {
        if (_manager.TargetFactory == null) return;
        /* One connect at a time: Enter in another box or a Saved pick while connecting is ignored, not a second race. */
        if (_connecting) { _status.Text = "Still connecting…"; return; }
        _connecting = true;
        _qcGo.Enabled = false;
        /* The tab this connect belongs to. If you switch or close tabs meanwhile, the result goes to that tab only. */
        var tab = _tabs[_tab];
        var old = tab.Target;
        tab.Target = null;
        tab.Caps = null;
        tab.Problem = null;
        tab.Profile = p;
        _target = null;
        _profile = p;
        _remoteName.Text = p.Name;
        _status.Text = $"Connecting to {p.Name}…";
        /* What the last server showed goes now: its files must never stand under this one's name. */
        _remoteRead++;
        _remoteItems = Array.Empty<RemoteEntry>();
        _remoteShown = null;
        _remotePath.Text = p.RemoteFolder;
        RenderRemote();
        /* The tab and the line above say this server from now on, not the one before. */
        RenderTabs();
        IDeliveryTarget? target = null;
        try
        {
            /* The old connection closes once whatever still uses it has finished. */
            if (old != null) _ = DisposeWhenFreeAsync(old);
            target = _manager.TargetFactory(p);
            target.Browsing = true;
            var caps = await target.PreflightAsync(0, CancellationToken.None);
            if (!_tabs.Contains(tab) || tab.Profile != p)
            {
                /* The tab was closed or pointed elsewhere while this connected: nobody wants this connection. */
                await target.DisposeAsync();
                return;
            }
            tab.Target = target;
            tab.Caps = caps;
            tab.Folder = p.RemoteFolder;
            if (_tabs[_tab] == tab)
            {
                _target = target;
                await LoadRemoteAsync(p.RemoteFolder);
                /* When the folder could not be read, that is what the line says. */
                if (_target == target && _remoteShown != null) _status.Text = $"Connected to {p.Name}";
            }
        }
        catch (Exception ex)
        {
            /* Any server error (SSH, FTP, network, refused key) is shown; the half-open connection is closed. */
            if (target != null && tab.Target != target) await target.DisposeAsync();
            if (tab.Target == null && tab.Profile == p) tab.Problem = $"Couldn't connect to {p.Name}.\n{ex.Message}";
            if (_tabs[_tab] == tab) { _status.Text = tab.Problem == null ? ex.Message : ""; RemoteFooter(); }
        }
        finally
        {
            _connecting = false;
            _qcGo.Enabled = true;
        }
        /* Every tab's name and dot are redrawn, also when this one finished connecting in the background. */
        RenderTabs();
    }

    private int _remoteRead;
    /// <summary>The server folder the right pane really shows (the box may hold something typed but not opened).</summary>
    private string? _remoteShown;

    private async Task LoadRemoteAsync(string folder)
    {
        if (_target is not { } target) { _status.Text = "Type a server above and press Enter, or pick one from Saved."; return; }
        using var use = InUse(target);
        /* The listing belongs to this tab, this connection and this request: if you switch tabs, close one or open
           another folder before it arrives, it is dropped instead of showing one server's files in another's tab. */
        var tab = _tabs.Count > _tab ? _tabs[_tab] : null;
        var mine = ++_remoteRead;
        bool Current() => mine == _remoteRead && _target == target && (_tabs.Count > _tab ? _tabs[_tab] : null) == tab && !IsDisposed;
        try
        {
            var entries = await target.ListAsync(folder, CancellationToken.None);
            if (!Current()) return;
            _remoteItems = entries;
            _remoteShown = folder;
            RenderRemote();
            _remotePath.Text = folder;
            if (entries.Count >= RemoteLimits.MaxListing) _status.Text = $"Showing the first {RemoteLimits.MaxListing:N0} items in this folder.";
        }
        catch (Exception ex)
        {
            if (!Current()) return;
            _status.Text = ex.Message;
            /* The box goes back to the folder actually shown, so the next upload or new folder never lands in a typo. */
            if (_remoteShown != null) _remotePath.Text = _remoteShown;
        }
    }

    private async Task CompareAsync()
    {
        if (_target is not { } target || _profile is not { } p) { _status.Text = "Open a server first."; return; }
        using var use = InUse(target);
        var folder = RemoteFolder;
        var local = LocalFolder;
        try
        {
            /* This server for the whole compare, even if you switch tabs while it lists. */
            var remote = await target.ListAsync(folder, CancellationToken.None);
            if (IsDisposed) return;
            using var dlg = new CompareDialog(_manager, target, Clone(p, folder), local, remote);
            dlg.ShowDialog(this);
        }
        /* Any server error (SSH, FTP, network) is shown, like the folder listing does. */
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private void OpenSync()
    {
        if (_target is not { } target || _profile is not { } p) { _status.Text = "Open a server first."; return; }
        using var use = InUse(target);
        var folder = RemoteFolder;
        using var dlg = new SyncDialog(_manager, target, p, LocalFolder, folder);
        dlg.ShowDialog(this);
        RefreshWhenDone(folder, target);
    }

    private async Task EditAsync()
    {
        if (_target is not { } target || _profile is not { } p) { _status.Text = "Open a server first."; return; }
        if (_remote.SelectedItems.Count != 1 || _remote.SelectedItems[0].Tag is not RemoteEntry e) { _status.Text = "Select one server file to edit."; return; }
        using var use = InUse(target);
        var folder = RemotePath.Folder(e.FullPath);
        try { _status.Text = await RemoteEdit.OpenAsync(this, _manager, p, target, e, sent => Ui.Post(this, () => RefreshWhenDone(folder, target, new[] { sent }))); }
        /* Any server error (SSH, FTP, network) or a refused name is shown, like the folder listing does. */
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private void OpenTerminal()
    {
        if (_profile is not { } p) { _status.Text = "Open a server first."; return; }
        if (!TerminalCommand.Supports(p)) { _status.Text = "A terminal is only for SFTP and SCP servers."; return; }
        try
        {
            var args = TerminalCommand.SshArguments(p);
            /* Windows Terminal when it is installed, else the classic console. One argument per item, no shell. */
            var wt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");
            /* Windows' own ssh by its full path: a bare name would also be looked for in the current folder (often Downloads). */
            var ssh = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
            if (!File.Exists(ssh)) { _status.Text = "Windows' SSH client isn't installed (Settings › Optional features › OpenSSH Client)."; return; }
            var psi = File.Exists(wt) ? new System.Diagnostics.ProcessStartInfo(wt) : new System.Diagnostics.ProcessStartInfo(ssh);
            psi.UseShellExecute = false;
            if (File.Exists(wt)) { psi.ArgumentList.Add("--title"); psi.ArgumentList.Add(TerminalCommand.Title(p.Name)); psi.ArgumentList.Add(ssh); }
            foreach (var a in args) psi.ArgumentList.Add(a);
            System.Diagnostics.Process.Start(psi);
            var known = _manager.HostKeys.Known(p.KeyHost, p.Port);
            _status.Text = known == null ? "Terminal opened." : $"Terminal opened. If ssh asks about the key, it should be {known}.";
        }
        catch (Exception ex) when (ex is ArgumentException or System.ComponentModel.Win32Exception) { _status.Text = "Couldn't open a terminal: " + ex.Message; }
    }

    /* The server's settings travel with it (security choices, device check, proxy): the same from Explorer as from Transfers. */
    private static DestinationProfile Clone(DestinationProfile p, string folder) => JobManager.WithFolder(p, folder);
}

/// <summary>A white panel with a rounded hairline border; children sit inside its padding, clear of the corners.</summary>
internal sealed class BorderPanel : Panel
{
    public BorderPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Surface;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Background);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var path = Theme.Rounded(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 10);
        using (var b = new SolidBrush(Theme.Surface)) g.FillPath(b, path);
        using var p = new Pen(Theme.Border);
        g.DrawPath(p, path);
    }
}

/// <summary>Transfer records, verification and receipts.</summary>
internal sealed class HistoryView : Panel
{
    private readonly JobManager _manager;
    private readonly ListView _list = Ui.List(("Finished", 145), ("File", 190), ("Size", 90), ("Result", 125), ("Check", 230), ("Delivered to", 210), ("Source", 240)).MakesRoom(fill: true);
    private readonly Label _count = new() { AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, Padding = new Padding(8, 10, 0, 0) };

    /* What stopped the chosen transfer, whole, and what a button here did. */
    private readonly Label _said = Ui.Note("");
    private Action? _enable;

    /// <summary>The person wants this transfer as a flow.</summary>
    public event EventHandler<TransferRecord>? SaveAsFlowRequested;

    public HistoryView(JobManager manager)
    {
        _manager = manager;
        BackColor = Theme.Background;
        var buttons = Ui.WrapRow(this);
        buttons.Dock = DockStyle.Top;
        var receipt = Ui.Button("File Passport", width: 140, icon: Glyph.Shield);
        Ui.Tip(receipt, "Save a receipt signed with this PC's key. Anyone can check it with veraxfer verify-receipt.");
        var timeline = Ui.Button("Time Machine", width: 130, icon: Glyph.History);
        Ui.Tip(timeline, "Speed over time and what happened, with a diagnostic report to send.");
        timeline.Click += (_, _) => { if (Selected() is { } t) { using var dlg = new TimelineDialog(t); dlg.ShowDialog(this); } };
        _list.DoubleClick += (_, _) => { if (Selected() is { } t) { using var dlg = new TimelineDialog(t); dlg.ShowDialog(this); } };
        var check = Ui.Button("Check for update", width: 150, icon: Glyph.Shield);
        Ui.Tip(check, "Newer version and known security issues. Runs only when you click; GitHub release files get both checks.");
        check.Click += (_, _) => { if (Selected() is { } c) { using var dlg = new SoftwareCheckDialog(_manager, c); dlg.ShowDialog(this); } };
        var online = Ui.Button("Check online", width: 130, icon: Glyph.Globe);
        Ui.Tip(online, "Look the selected files up in online services (hash only, after you press Start). Reports only.");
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
        copy.Click += (_, _) => { if (Selected()?.Sha256 is { } s) _said.Text = Ui.TrySetClipboard(s) ? "SHA-256 copied." : Ui.ClipboardBusy; };
        /* Looked for when pressed, off the window's thread: a sleeping share would freeze the list for seconds. */
        open.Click += async (_, _) =>
        {
            if (Selected()?.LocalPath is not { } p) return;
            if (await Task.Run(() => File.Exists(p))) Shell.Reveal(p);
            else if (!IsDisposed) _said.Text = $"{Path.GetFileName(p)} isn't there any more. It was moved or deleted, or its drive isn't connected.";
        };
        var report = Ui.Button("Delivery report", width: 150, icon: Glyph.List);
        Ui.Tip(report, "Where this file went and how each copy was checked, as a page or a spreadsheet file.");
        report.Click += (_, _) => { if (Selected() is { } rr) SaveReport(rr); };
        var delete = Ui.Button("Delete", width: 96, icon: Glyph.Delete);
        Ui.Tip(delete, "Delete the selected records from History. Downloaded files are not touched.");
        delete.Click += (_, _) => DeleteSelected();
        var flow = Ui.Button("Save as flow", width: 130, icon: Glyph.Flow);
        Ui.Tip(flow, "Make a flow that does this transfer again.");
        flow.Click += (_, _) => { if (Selected() is { } f) SaveAsFlowRequested?.Invoke(this, f); };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Delete from History", null, (_, _) => DeleteSelected());
        menu.Items.Add("Clear History…", null, (_, _) => ClearAll());
        _list.ContextMenuStrip = menu;
        _list.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) { DeleteSelected(); e.Handled = true; } };
        buttons.Controls.AddRange(new Control[] { receipt, timeline, check, online, copy, open, report, flow, delete, _count });
        /* Buttons work on the selected row: off until one is chosen. */
        void Enable()
        {
            var r = Selected();
            receipt.Enabled = r != null;
            timeline.Enabled = r != null;
            online.Enabled = r != null;
            check.Enabled = r != null && r.Source.StartsWith("http", StringComparison.OrdinalIgnoreCase);
            copy.Enabled = r?.Sha256 != null;
            open.Enabled = r?.LocalPath != null;
            delete.Enabled = r != null;
            flow.Enabled = r != null && Engine.Flows.FlowTemplates.FromTransfer(r) != null;
            report.Enabled = r is { Deliveries.Count: > 0 };
            _said.Text = r?.Error ?? "";
        }
        _enable = Enable;
        _list.SelectedIndexChanged += (_, _) => Enable();
        Enable();
        _list.ShowItemToolTips = true;
        _said.Dock = DockStyle.Top;
        _said.UseMnemonic = false;
        Controls.Add(Ui.Card(_list));
        Controls.Add(_said);
        Controls.Add(buttons);
        _manager.History.Changed += (_, _) => Ui.Post(this, Reload);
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
                "History", MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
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

    /// <summary>The same words as in Transfers.</summary>
    private static string Said(string state) => state switch
    {
        nameof(JobState.Completed) => "Done",
        nameof(JobState.VerificationFailed) => "Check failed",
        nameof(JobState.PartlyDelivered) => "Partly sent",
        _ => state,
    };

    public void Reload()
    {
        /* A transfer finishing reloads the list: what you had selected stays selected. */
        var chosen = _list.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<TransferRecord>().Select(r => r.Id).ToHashSet();
        var focused = (_list.FocusedItem?.Tag as TransferRecord)?.Id;
        _list.BeginUpdate();
        _list.Items.Clear();
        var all = _manager.History.All;
        _count.Text = all.Count > 1000 ? $"Latest 1,000 of {all.Count:N0}" : "";
        foreach (var r in all.Take(1000))
        {
            var delivered = string.Join(", ", r.Deliveries.Select(d => $"{d.Destination} ({d.Outcome.Split(':')[0]})"));
            var row = _list.Items.Add(new ListViewItem(new[]
            {
                r.Finished.ToString("yyyy-MM-dd HH:mm"), r.FileName,
                r.Received is { } got && got < r.Size ? $"{TransferRow.Format(got)} of {TransferRow.Format(r.Size)}" : TransferRow.Format(r.Size), Said(r.State),
                r.Verification + (r.TimeSaved != null ? " · " + r.TimeSaved : ""), delivered, r.Source,
            }) { Tag = r, ToolTipText = r.Error ?? r.Doctor ?? "" });
            if (chosen.Contains(r.Id)) row.Selected = true;
        }
        if (focused is { } f && _list.Items.Cast<ListViewItem>().FirstOrDefault(i => (i.Tag as TransferRecord)?.Id == f) is { } item)
        {
            item.Focused = true;
            item.EnsureVisible();
        }
        _list.EndUpdate();
        if (_list.SelectedItems.Count == 0) _enable?.Invoke();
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
