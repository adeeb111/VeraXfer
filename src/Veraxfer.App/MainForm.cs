using System.Drawing;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Veraxfer.App.Controls;
using Veraxfer.Delivery;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>
/// Five sections, no more: Transfers, Explorer, Network, Destinations, History.
/// One 10 Hz timer refreshes rows only while something is active and the window is visible.
/// </summary>
internal sealed partial class MainForm : Form
{
    private readonly JobManager _manager;
    private readonly SecretBroker _broker;
    private readonly Panel _nav = new() { Dock = DockStyle.Left, Width = 212, BackColor = Theme.Sidebar };
    private readonly Panel _content = new() { Dock = DockStyle.Fill, BackColor = Theme.Background, Padding = new Padding(28, 4, 28, 24) };
    private readonly Panel _header = new() { Dock = DockStyle.Top, Height = 76, BackColor = Theme.Background };
    private readonly Label _title = new() { AutoSize = true, Font = Theme.PageTitle, ForeColor = Theme.Text, Location = new Point(28, 22) };
    private readonly Label _totals = new() { AutoSize = true, Font = Theme.Numbers, ForeColor = Theme.Muted };
    private readonly SegmentedToggle _units = new("MB/s", "Mbps");
    private readonly FlowLayoutPanel _actions = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
    private readonly Panel _transfersHost = new() { BackColor = Theme.Background };
    private readonly Panel _banner = new() { Dock = DockStyle.Top, Height = 40, BackColor = Theme.NavSelected, Visible = false, Padding = new Padding(12, 6, 12, 6) };
    private readonly Label _bannerText = new() { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly FlowLayoutPanel _transfers = new()
    {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = Theme.Background,
    };
    private readonly CategoryTabs _tabs = new() { Dock = DockStyle.Top };
    private readonly Label _empty = new()
    {
        Text = "No transfers yet. Add a download, drop a file here to upload it, or copy a link.",
        ForeColor = Theme.Muted, AutoSize = true, Margin = new Padding(4, 12, 0, 0),
    };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };
    private readonly Dictionary<string, NavItem> _navButtons = new();
    private readonly Dictionary<string, Control> _sections = new();
    private readonly NetworkView _network;
    private readonly ExplorerView _explorer;
    private readonly DestinationsView _destinations;
    private readonly HistoryView _history;
    private readonly CertificatesView _certificates;
    private readonly System.Windows.Forms.Timer _politeTimer = new() { Interval = 1000 };
    /* Config backups that are due run in the background; checked every 10 minutes and once soon after start. */
    private readonly System.Windows.Forms.Timer _backupTimer = new() { Interval = 2 * 60 * 1000 };
    private bool _backupRunning;
    private DateTime _lastAdapterRead;
    private readonly System.Windows.Forms.Timer _certTimer = new() { Interval = 6 * 60 * 60 * 1000 };
    private readonly CancellationTokenSource _pipeCts = new();
    private readonly List<TransferJob> _pausedBySleep = new();
    private ClipboardWatcher? _clipboard;
    private string? _bannerUrl;
    private string? _lastClipboard;
    private string _section = "Transfers";
    private int _tick;

    public MainForm()
    {
        Text = "VeraXfer";
        Font = Theme.Body;
        BackColor = Theme.Background;
        MinimumSize = new Size(900, 560);
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
        Size = new Size(Math.Min(1140, (int)(area.Width * 0.92)), Math.Min(720, (int)(area.Height * 0.92)));
        StartPosition = FormStartPosition.CenterScreen;
        AllowDrop = true;
        Theme.ApplyChrome(this, Theme.Background);

        _manager = new JobManager();
        // Passwords: this session's memory, then the encrypted store only for servers set to Remember, then ask.
        _store = new DpapiSecretStore { AskMasterPassword = AskMasterPassword };
        _broker = new SecretBroker(_store) { Ask = AskSecret };
        _manager.Secrets = _broker;
        _manager.HostKeys.ApproveNewHost = ApproveHost;
        _manager.TargetFactory = DeliveryTargets.Factory(_manager.Secrets, _manager.HostKeys, _manager.UploadLimiter, _manager.Limiter);
        _manager.ReadSignature = CodeSignature.Read;
        /* Unfinished transfers are saved as they change and come back next time (restored once the window exists). */
        _manager.KeepQueue = true;

        _network = new NetworkView(_manager);
        _explorer = new ExplorerView(_manager);
        _destinations = new DestinationsView(_manager);
        _history = new HistoryView(_manager);
        _certificates = new CertificatesView(_manager);

        BuildNav();
        BuildHeader();
        BuildSections();

        var right = new Panel { Dock = DockStyle.Fill };
        right.Controls.Add(_content);
        right.Controls.Add(_header);
        Controls.Add(right);
                Controls.Add(_nav);

        _manager.JobAdded += (_, job) => { if (IsHandleCreated) BeginInvoke(new Action(() => AddRow(job))); };
        _manager.JobChanged += (_, job) => { if (IsHandleCreated && _passportFor.ContainsKey(job.Id)) BeginInvoke(new Action(() => WritePassportIfDone(job))); };
        _transfers.Resize += (_, _) => { foreach (Control c in _transfers.Controls) if (c is TransferRow) c.Width = RowWidth; };
        _timer.Tick += (_, _) => OnTick();
        /* Runs while minimised too: polite mode matters most when the window is out of sight. */
        _politeTimer.Tick += (_, _) => PoliteTick();
        _politeTimer.Start();
        _backupTimer.Tick += async (_, _) => { _backupTimer.Interval = 10 * 60 * 1000; await RunDueBackupsAsync(); };
        _backupTimer.Start();
        _timer.Start();

        /* Files to upload, or links from a browser to download. While dragging, an outline says which. */
        DragEnter += (_, e) => OnDragIn(e);
        _drop.DragEnter += (_, e) => OnDragIn(e);
        _drop.DragOver += (_, e) => e.Effect = DropKind(e.Data) != null ? DragDropEffects.Copy : DragDropEffects.None;
        _drop.DragLeave += (_, _) => _drop.Visible = false;
        _drop.DragDrop += (_, e) => { _drop.Visible = false; OnDrop(e.Data); };
        DragDrop += (_, e) => { _drop.Visible = false; OnDrop(e.Data); };
        Controls.Add(_drop);

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Load += (_, _) =>
        {
            _manager.RestoreQueue();
            /* Certificate reminders: shortly after start, then every 6 hours. */
            _certTimer.Tick += async (_, _) => { await RemindCertificatesAsync(); await CheckReleasesAsync(); };
            _certTimer.Start();
            BeginInvoke(new Action(async () => { await Task.Delay(TimeSpan.FromSeconds(20)); await RemindCertificatesAsync(); await CheckReleasesAsync(); }));
            StartWatchFolders();
            _ = Task.Run(() => PipeServerAsync(_pipeCts.Token));
            _clipboard = new ClipboardWatcher();
            _clipboard.Changed += (_, _) => OnClipboard();
            /* A damaged settings or history file is reported once, never silently reset. */
            if (StoreNotices.Take() is { Count: > 0 } notices)
                BeginInvoke(new Action(() => MessageBox.Show(this, string.Join("\n\n", notices), "VeraXfer",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning)));
        };

        RestorePlacement();
        UpdateEmpty();
    }

    /// <summary>
    /// Size, position, maximised and the last section come back as they were. A position that no
    /// longer fits any screen (a monitor was unplugged) falls back to centred on the main screen.
    /// </summary>
    private void RestorePlacement()
    {
        var w = _manager.Settings.Window;
        var section = w?.Section is { } s && _sections.ContainsKey(s) ? s : "Transfers";
        if (w != null && w.Width >= MinimumSize.Width && w.Height >= MinimumSize.Height)
        {
            var bounds = new Rectangle(w.X, w.Y, w.Width, w.Height);
            /* At least the title bar must be visible on some screen. */
            var title = new Rectangle(bounds.X, bounds.Y, bounds.Width, 40);
            if (Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(title)))
            {
                StartPosition = FormStartPosition.Manual;
                Bounds = bounds;
                if (w.Maximized) WindowState = FormWindowState.Maximized;
            }
        }
        ShowSection(section);
    }

    private void SavePlacement()
    {
        var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        _manager.Settings.Window = new WindowPlacement
        {
            X = b.X, Y = b.Y, Width = b.Width, Height = b.Height,
            Maximized = WindowState == FormWindowState.Maximized, Section = _section,
        };
        try { _manager.SaveSettings(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private int RowWidth => Math.Max(300, _transfers.ClientSize.Width - 8);

    private static readonly (string Name, string Glyph)[] NavSections =
    {
        ("Transfers", Glyph.Download), ("Explorer", Glyph.Folder), ("Network", Glyph.Globe),
        ("Destinations", Glyph.Cloud), ("History", Glyph.History), ("Certificates", "\uEB95"),
    };

    private void BuildNav()
    {
        _nav.Controls.Add(new LogoMark { Location = new Point(22, 22) });
        _nav.Controls.Add(new Label
        {
            Text = "VeraXfer", Font = Theme.Brand, ForeColor = Color.White, BackColor = Theme.Sidebar, Location = new Point(58, 22), AutoSize = true,
        });
        var y = 84;
        foreach (var (name, glyph) in NavSections)
        {
            var b = NavButton(name, glyph, y);
            b.Click += (_, _) => ShowSection(name);
            _navButtons[name] = b;
            y += 44;
        }
        var settings = NavButton("Settings", Glyph.Settings, 0);
        settings.Dock = DockStyle.Bottom;
        settings.Click += (_, _) =>
        {
            using var dlg = new SettingsDialog(_manager, _store);
            dlg.ShowDialog(this);
            ApplyUnits();
            if (dlg.WatchFoldersChanged) StartWatchFolders();
        };
        _nav.Controls.Add(new Panel { Dock = DockStyle.Bottom, Height = 12, BackColor = Theme.Sidebar });
    }

    private NavItem NavButton(string name, string glyph, int y)
    {
        var b = new NavItem { Text = name, Glyph = glyph, Location = new Point(0, y), Width = _nav.Width };
        _nav.Controls.Add(b);
        return b;
    }

    private void BuildHeader()
    {
        var add = Ui.Button("Add download", primary: true, width: 130, icon: Glyph.Download);
        var upload = Ui.Button("Upload files", width: 110, icon: Glyph.Upload);
        var manifest = Ui.Button("Import list", width: 100, icon: Glyph.Import);
        add.Click += (_, _) => AddDownload(null);
        upload.Click += (_, _) =>
        {
            using var dlg = new OpenFileDialog { Multiselect = true, Title = "Choose files to upload" };
            if (dlg.ShowDialog(this) == DialogResult.OK) UploadFiles(dlg.FileNames);
        };
        manifest.Click += (_, _) => ImportManifest();
        var store = Ui.Button("Store", width: 80, icon: Glyph.Cloud);
        new ToolTip().SetToolTip(store, "Get a Microsoft Store app or a winget package (Windows' own package manager).");
        store.Click += (_, _) =>
        {
            using var dlg = new StoreDialog(_manager);
            if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Files.Count == 0) return;
            /* The files are in History; offer to send them on to servers like any upload. */
            if (_manager.Settings.Destinations.Count > 0 && MessageBox.Show(this,
                    $"Got {dlg.Files.Count} file{(dlg.Files.Count == 1 ? "" : "s")}. Deliver {(dlg.Files.Count == 1 ? "it" : "them")} to a server too?",
                    "VeraXfer", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                UploadFiles(dlg.Files);
            else ShowSection("History");
        };
        var sums = Ui.Button("Checksums", width: 110, icon: Glyph.Shield);
        var sumsMenu = new ContextMenuStrip();
        sumsMenu.Items.Add("Make a SHA256SUMS list for a folder…", null, async (_, _) => await ChecksumDialog.MakeAsync(this));
        sumsMenu.Items.Add("Check a SHA256SUMS list…", null, async (_, _) => await ChecksumDialog.CheckAsync(this));
        sums.Click += (_, _) => sumsMenu.Show(sums, new Point(0, sums.Height));
        _actions.Controls.AddRange(new Control[] { add, upload, manifest, store, sums });
        _units.SelectedIndex = _manager.Settings.SpeedInBits ? 1 : 0;
        Units.Bits = _manager.Settings.SpeedInBits;
        _units.SelectionChanged += (_, _) =>
        {
            _manager.Settings.SpeedInBits = _units.SelectedIndex == 1;
            _manager.SaveSettings();
            ApplyUnits();
        };
        _header.Controls.AddRange(new Control[] { _title, _totals, _units, _actions });
        _header.Resize += (_, _) => LayoutHeader();
    }

    private void LayoutHeader()
    {
        // Right to left: actions, unit switch, live total. Never over the title: the total hides first,
        // then the action buttons fold to icons.
        var titleW = _title.Left + TextRenderer.MeasureText(_title.Text, _title.Font).Width + 20;
        var full = _actions.Controls.OfType<PillButton>().Sum(b => b.PreferredWidthFor() + b.Margin.Horizontal);
        var compact = _header.Width - 20 - full - 16 - _units.Width < titleW;
        foreach (var b in _actions.Controls.OfType<PillButton>()) b.Compact = compact;
        _actions.PerformLayout();
        _actions.Size = _actions.PreferredSize;          /* sized from its buttons now, never a stale wider box */
        _actions.Location = new Point(_header.Width - _actions.Width - 20, 22);
        var titleRight = _title.Left + TextRenderer.MeasureText(_title.Text, _title.Font).Width + 20;
        _units.Location = new Point(Math.Max(titleRight, _actions.Left - _units.Width - 16), 23);
        _units.BringToFront();
        _totals.Location = new Point(_units.Left - _totals.PreferredWidth - 14, 30);
        _totals.Visible = _section == "Transfers" && _totals.Left > titleRight;
    }

    /// <summary>Switch every speed on screen between MB/s and Mbps at once.</summary>
    private void ApplyUnits()
    {
        Units.Bits = _manager.Settings.SpeedInBits;
        if (_units.SelectedIndex != (Units.Bits ? 1 : 0)) _units.SelectedIndex = Units.Bits ? 1 : 0;
        foreach (Control c in _transfers.Controls) if (c is TransferRow row) row.UpdateFromJob();
        _network.Tick();
    }

    private void BuildSections()
    {
        var useBanner = Ui.Button("Download", primary: true, width: 100);
        var dismiss = Ui.Button("Dismiss", width: 80);
        useBanner.Dock = DockStyle.Right;
        dismiss.Dock = DockStyle.Right;
        useBanner.Click += (_, _) => { var u = _bannerUrl; HideBanner(); if (u != null) AddDownload(u); };
        dismiss.Click += (_, _) => HideBanner();
        /* Docked right in reverse: Dismiss is added first so the primary Download sits rightmost. */
        _banner.Controls.Add(_bannerText);
        _banner.Controls.Add(dismiss);
        _banner.Controls.Add(useBanner);

        _transfers.Controls.Add(_empty);
        _transfersHost.Controls.Add(_transfers);
        _transfersHost.Controls.Add(_tabs);
        _transfersHost.Controls.Add(_banner);
        _tabs.FilterChanged += (_, _) => ApplyFilter();

        _sections["Transfers"] = _transfersHost;
        _sections["Explorer"] = _explorer;
        _sections["Network"] = _network;
        _sections["Destinations"] = _destinations;
        _sections["History"] = _history;
        _sections["Certificates"] = _certificates;
        foreach (var c in _sections.Values) { c.Dock = DockStyle.Fill; c.Visible = false; _content.Controls.Add(c); }
    }

    private void ShowSection(string section)
    {
        _section = section;
        _title.Text = section;
        foreach (var (name, b) in _navButtons) b.Selected = name == section;
        foreach (var (name, c) in _sections) c.Visible = name == section; /* instant switch, no animation */
        _actions.Visible = section == "Transfers";
        _totals.Visible = section == "Transfers";
        _units.Visible = section is "Transfers" or "Network";
        if (section == "Destinations") _destinations.Reload();
        if (section == "History") _history.Reload();
        LayoutHeader();
    }

    // ---- adding work -------------------------------------------------------------------

    private void AddDownload(string? url)
    {
        using var dlg = new AddDownloadDialog(_manager, url);
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Request == null) return;
        if (dlg.Expanded is { } range)
        {
            /* A number range: tick which of the links to get. A typed SHA-256 can't belong to all of them. */
            using var pick = new LinksDialog(range, $"{range.Count} links from the range");
            if (pick.ShowDialog(this) != DialogResult.OK) return;
            foreach (var u in pick.Chosen) _manager.AddDownload(WithDefaults(dlg.Request with { Url = u, ExpectedSha256 = null }));
            ShowSection("Transfers");
            return;
        }
        /* A GitHub repository or release page: pick the files from the release instead of downloading the page. */
        if (GitHubReleases.TryParse(dlg.Request.Url.ToString(), out var owner, out var repo, out var tag, out var asset) && asset == null)
        {
            using var pick = new ReleaseDialog(owner, repo, tag);
            if (pick.ShowDialog(this) != DialogResult.OK) return;
            foreach (var a in pick.Chosen)
                _manager.AddDownload(WithDefaults(dlg.Request with
                {
                    Url = a.Url, FileName = a.Name,
                    ExpectedSha256 = a.Sha256 ?? (pick.Chosen.Count == 1 ? dlg.Request.ExpectedSha256 : null),
                    ExpectedSha256Source = a.Sha256 != null ? Engine.Verify.HashSource.Release : dlg.Request.ExpectedSha256Source,
                }));
            ShowSection("Transfers");
            return;
        }
        _manager.AddDownload(WithDefaults(dlg.Request));
        ShowSection("Transfers");
    }

    private DownloadRequest WithDefaults(DownloadRequest r) => r with
    {
        OutputFolder = string.IsNullOrWhiteSpace(r.OutputFolder) ? _manager.Settings.DefaultFolder : r.OutputFolder,
        AutoFindHash = _manager.Settings.AutoFindHashes,
    };

    /// <summary>A URL from the browser extension or the command line: start right away.</summary>
    private readonly DropOverlay _drop = new() { Dock = DockStyle.Fill, Visible = false, AllowDrop = true };

    /// <summary>"upload" for files, "download" for links, null for anything else.</summary>
    private static string? DropKind(IDataObject? data)
    {
        if (data == null) return null;
        if (data.GetDataPresent(DataFormats.FileDrop)) return "upload";
        return DroppedLinks(data).Count > 0 ? "download" : null;
    }

    /// <summary>http(s) links in what was dropped: a browser gives the link as text and as a URL; text can hold several.</summary>
    private static List<string> DroppedLinks(IDataObject data)
    {
        var text = data.GetData(DataFormats.UnicodeText) as string ?? data.GetData("UniformResourceLocatorW") as string ?? data.GetData(DataFormats.Text) as string ?? "";
        return text.Split(new[] { '\r', '\n', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => Uri.TryCreate(t, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps))
            .Distinct().Take(LinkList.MaxLinks).ToList();
    }

    private void OnDragIn(DragEventArgs e)
    {
        var kind = DropKind(e.Data);
        e.Effect = kind != null ? DragDropEffects.Copy : DragDropEffects.None;
        if (kind == null) return;
        _drop.Text = kind == "upload" ? "Drop to upload" : "Drop to download";
        _drop.Visible = true;
        _drop.BringToFront();
    }

    private void OnDrop(IDataObject? data)
    {
        if (data == null) return;
        if (data.GetData(DataFormats.FileDrop) is string[] files) { UploadFiles(files); return; }
        var links = DroppedLinks(data);
        if (links.Count == 1) { QueueUrl(links[0], null, null, null); return; }
        if (links.Count == 0) return;
        using var pick = new LinksDialog(links.Select(l => new Uri(l)), $"{links.Count} links");
        if (pick.ShowDialog(this) == DialogResult.OK) foreach (var u in pick.Chosen) QueueUrl(u.ToString(), null, null, null);
    }

    /// <summary>The "Download all links" bookmark copied a list: show it to tick from. Nothing starts on its own.</summary>
    public void ShowLinksFromClipboard()
    {
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        var links = LinkList.Parse(Ui.TryClipboardText());
        if (links == null)
        {
            MessageBox.Show(this, "No link list was found. Click the VeraXfer bookmark on the page again.", "VeraXfer");
            return;
        }
        using var pick = new LinksDialog(links, $"{links.Count} links on the page");
        if (pick.ShowDialog(this) != DialogResult.OK) return;
        foreach (var u in pick.Chosen) QueueUrl(u.ToString(), null, null, null);
    }

    /// <summary>Set by "Refresh address": the next link from the browser or the clipboard continues this download.</summary>
    private TransferJob? _awaitingRefresh;
    private DateTime _awaitingSince;

    private static bool SameFileName(TransferJob job, Uri fresh, string? browserName)
    {
        var want = job.Downloader?.FinalPath is { } fp ? Path.GetFileName(fp) : job.Request?.FileName ?? Engine.Download.LinkList.NameOf(job.Request!.Url);
        var got = browserName is { Length: > 0 } b ? Path.GetFileName(b) : Engine.Download.LinkList.NameOf(fresh);
        return string.Equals(want, got, StringComparison.OrdinalIgnoreCase)
               || string.Equals(Engine.Download.LinkList.NameOf(job.Request!.Url), Engine.Download.LinkList.NameOf(fresh), StringComparison.OrdinalIgnoreCase);
    }

    internal void AwaitRefresh(TransferJob job)
    {
        _awaitingRefresh = job;
        _awaitingSince = DateTime.UtcNow;
        MessageBox.Show(this, "Click the download link again in your browser (or copy it).\n\nVeraXfer gives the fresh address to this download and carries on from where it stopped.",
            "Refresh address", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    public void QueueUrl(string url, string? referrer, string? cookie, string? userAgent, string? fileName = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            if (IsHandleCreated) BeginInvoke(new Action(() => MessageBox.Show(this, "That link could not be downloaded: only http and https addresses work.", "VeraXfer")));
            return;
        }
        /* "Refresh address" is waiting: this link carries that download on (the downloader checks it's the same file). */
        /* Only within 5 minutes, and only a link to a file of the same name: anything else is a new download. */
        if (_awaitingRefresh is { } waiting && !waiting.Removed && DateTime.UtcNow - _awaitingSince < TimeSpan.FromMinutes(5)
            && SameFileName(waiting, uri, fileName))
        {
            _awaitingRefresh = null;
            var fresh = uri;
            if (IsHandleCreated) BeginInvoke(new Action(async () =>
            {
                /* Pausing takes a moment: wait for it rather than drop the fresh link. */
                for (var i = 0; i < 20 && !_manager.UseNewLink(waiting, fresh, cookie); i++) await Task.Delay(500);
                if (waiting.Request?.Url != fresh) MessageBox.Show(this, "That download couldn't take the new address. Try Refresh address again.", "VeraXfer");
                ShowSection("Transfers");
            }));
            return;
        }
        /* The same file whose link ran out: continue that download with the fresh link instead of starting another. */
        var expired = _manager.Jobs.FirstOrDefault(j => j.LinkExpired && j.Request != null
            && TransferRecord.Redact(j.Request.Url) == TransferRecord.Redact(uri));
        if (expired != null)
        {
            if (IsHandleCreated) BeginInvoke(new Action(() => { _manager.UseNewLink(expired, uri, cookie); ShowSection("Transfers"); }));
            else Load += (_, _) => _manager.UseNewLink(expired, uri, cookie);
            return;
        }
        void Add() => _manager.AddDownload(WithBrowserRecipe(new DownloadRequest
        {
            Url = uri,
            OutputFolder = _manager.Settings.DefaultFolder,
            FileName = string.IsNullOrWhiteSpace(fileName) ? null : Path.GetFileName(fileName),
            Referrer = Uri.TryCreate(referrer, UriKind.Absolute, out var r) ? r : null,
            CookieHeader = cookie,
            UserAgent = userAgent,
            AutoFindHash = _manager.Settings.AutoFindHashes,
        }));
        if (IsHandleCreated) BeginInvoke(new Action(() => { Add(); BringToFront(); Activate(); ShowSection("Transfers"); }));
        else Load += (_, _) => Add();
    }

    /// <summary>The recipe chosen in Settings for browser downloads, if it still exists.</summary>
    private DownloadRequest WithBrowserRecipe(DownloadRequest r) =>
        _manager.FindRecipe(_manager.Settings.BrowserRecipe) is { } recipe ? recipe.ApplyTo(r) : r;

    private void UploadFiles(IEnumerable<string> files)
    {
        var all = files.ToList();
        var list = all.Where(File.Exists).ToList();
        /* Folders are not uploaded (yet): say so instead of doing nothing. */
        if (list.Count < all.Count)
            MessageBox.Show(this, list.Count == 0 ? "Folders cannot be uploaded yet. Drop files instead." : "Folders were skipped; only the files are uploaded.",
                "VeraXfer", MessageBoxButtons.OK, MessageBoxIcon.Information);
        if (list.Count == 0) return;
        if (_manager.Settings.Destinations.Count == 0)
        {
            MessageBox.Show(this, "Add a server under Destinations first.", "VeraXfer", MessageBoxButtons.OK, MessageBoxIcon.Information);
            ShowSection("Destinations");
            return;
        }
        using var pick = new PickDestinationsDialog(_manager);
        if (pick.ShowDialog(this) != DialogResult.OK || pick.Selected.Count == 0) return;
        if (AfterCommands.Ask(this, pick.Selected) is not { } runAfter) return;
        foreach (var f in list) _manager.AddUpload(f, pick.Selected, runAfterCommands: runAfter);
        ShowSection("Transfers");
    }

    private void ImportManifest()
    {
        using var dlg = new OpenFileDialog
        {
            Filter = "Transfer list or Metalink (*.csv;*.json;*.meta4;*.metalink)|*.csv;*.json;*.meta4;*.metalink",
            Title = "Import a list of URLs, hashes and destinations",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            if (Metalink.IsMetalink(dlg.FileName))
            {
                ImportMetalink(dlg.FileName);
                return;
            }
            var skipped = new List<string>();
            var entries = ManifestParser.Parse(dlg.FileName, skipped);
            /* An entry naming a recipe that does not exist is skipped: guessing could deliver it somewhere wrong. */
            var noRecipe = entries.Where(e => e.Recipe != null && _manager.FindRecipe(e.Recipe) == null).ToList();
            foreach (var e in noRecipe) skipped.Add($"{e.Url.Host}: no recipe named {e.Recipe}");
            entries = entries.Except(noRecipe).ToList();
            var unknown = entries.SelectMany(e => e.Destinations.Concat(_manager.FindRecipe(e.Recipe)?.Destinations ?? new()))
                .Where(n => _manager.Destination(n) == null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var e in entries)
            {
                var request = new DownloadRequest
                {
                    Url = e.Url, OutputFolder = _manager.Settings.DefaultFolder, ExpectedSha256 = e.Sha256,
                    ExpectedSha256Source = Engine.Verify.HashSource.Manifest, DeliverTo = e.Destinations,
                    AutoFindHash = _manager.Settings.AutoFindHashes,
                };
                _manager.AddDownload(_manager.FindRecipe(e.Recipe) is { } recipe ? recipe.ApplyTo(request) : request);
            }
            var note = unknown.Count > 0 ? $"\n\nUnknown destinations skipped: {string.Join(", ", unknown)}" : "";
            if (skipped.Count > 0)
                note += $"\n\n{skipped.Count} not imported:\n" + string.Join("\n", skipped.Take(10)) + (skipped.Count > 10 ? "\n…" : "");
            MessageBox.Show(this, $"Added {entries.Count} transfer{(entries.Count == 1 ? "" : "s")}.{note}", "VeraXfer");
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException)
        {
            MessageBox.Show(this, $"Could not read that list: {ex.Message}", "VeraXfer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>Each file of a Metalink becomes one download, with its SHA-256 and its mirrors.</summary>
    private void ImportMetalink(string path)
    {
        if (new FileInfo(path).Length > Metalink.MaxBytes) throw new InvalidDataException("The Metalink is larger than 5 MB.");
        var skipped = new List<string>();
        var files = Metalink.Parse(File.ReadAllText(path), skipped);
        foreach (var f in files)
            _manager.AddDownload(new DownloadRequest
            {
                Url = f.Urls[0], Mirrors = f.Urls.Skip(1).ToList(), FileName = f.Name.Length > 0 ? f.Name : null,
                OutputFolder = _manager.Settings.DefaultFolder, ExpectedSha256 = f.Sha256,
                ExpectedSha256Source = Engine.Verify.HashSource.Manifest, AutoFindHash = _manager.Settings.AutoFindHashes,
            });
        var noHash = files.Count(f => f.Sha256 == null && f.Urls.Count > 1);
        var note = (noHash > 0 ? $"\n\n{noHash} file{(noHash == 1 ? " has" : "s have")} no SHA-256, so only the first address is used for {(noHash == 1 ? "it" : "them")}." : "")
                   + (skipped.Count > 0 ? $"\n\n{skipped.Count} not imported:\n" + string.Join("\n", skipped.Take(10)) : "");
        MessageBox.Show(this, $"Added {files.Count} download{(files.Count == 1 ? "" : "s")} from the Metalink.{note}", "VeraXfer");
        ShowSection("Transfers");
    }

    private void AddRow(TransferJob job)
    {
        var row = new TransferRow(_manager, job) { Width = RowWidth, Margin = new Padding(0, 0, 0, 6) };
        row.RefreshRequested += (_, _) => AwaitRefresh(row.Job);
        row.DoctorRequested += (_, _) =>
        {
            if (job.Downloader == null) return;
            using var dlg = new DoctorDialog(job);
            dlg.ShowDialog(this);
        };
        row.InspectRequested += (_, _) => OpenInspector(job);
        row.Removed += (_, _) => BeginInvoke(new Action(UpdateEmpty));
        _transfers.Controls.Add(row);
        _transfers.Controls.SetChildIndex(row, 0); /* newest first */
        ApplyFilter();
    }

    private readonly Dictionary<Guid, InspectorForm> _inspectors = new();

    /// <summary>One live "What's happening" window per transfer; asking again brings it forward.</summary>
    private void OpenInspector(TransferJob job)
    {
        if (_inspectors.TryGetValue(job.Id, out var open) && !open.IsDisposed) { open.Activate(); return; }
        var f = new InspectorForm(job, _manager);
        f.FormClosed += (_, _) => _inspectors.Remove(job.Id);
        _inspectors[job.Id] = f;
        f.Show(this);
    }

    private void UpdateEmpty()
    {
        var rows = _transfers.Controls.OfType<TransferRow>().ToList();
        _empty.Visible = !rows.Any(r => r.Visible);
        _empty.Text = rows.Count == 0
            ? "No transfers yet. Add a download, drop a file here to upload it, or copy a link."
            : "Nothing here with this filter.";
    }

    private static bool IsActive(TransferJob j) => j.State is JobState.Running or JobState.Delivering or JobState.Queued or JobState.Paused;
    private static bool IsFailed(TransferJob j) => j.State is JobState.Failed or JobState.VerificationFailed or JobState.PartlyDelivered;

    /// <summary>Shows the rows of the chosen tab and state; updates the counts on the tabs.</summary>
    private void ApplyFilter()
    {
        var rows = _transfers.Controls.OfType<TransferRow>().ToList();
        var jobs = rows.Select(r => r.Job).ToList();
        _tabs.SetCounts(jobs.GroupBy(j => j.Category).ToDictionary(g => g.Key, g => g.Count()), jobs.Count,
            jobs.Count(IsActive), jobs.Count(j => j.State == JobState.Completed), jobs.Count(IsFailed));
        _transfers.SuspendLayout();
        foreach (var row in rows)
        {
            var j = row.Job;
            var show = (_tabs.Category == null || j.Category == _tabs.Category) && _tabs.State switch
            {
                CategoryTabs.StateFilter.Active => IsActive(j),
                CategoryTabs.StateFilter.Done => j.State == JobState.Completed,
                CategoryTabs.StateFilter.Failed => IsFailed(j),
                _ => true,
            };
            if (row.Visible != show) row.Visible = show;
        }
        _transfers.ResumeLayout();
        UpdateEmpty();
    }

    private bool _signingIn;
    private readonly HashSet<SignInRequiredException> _signInAsked = new();

    /// <summary>A download stopped because its site asks for a sign-in: ask once, then retry with it (for that site only).</summary>
    private void AskSignInIfNeeded(IReadOnlyList<TransferJob> jobs)
    {
        var job = jobs.FirstOrDefault(j => j.State == JobState.Failed && j.Downloader?.SignInChallenge is { } c && !_signInAsked.Contains(c));
        if (job?.Downloader?.SignInChallenge is not { } challenge) return;
        _signInAsked.Add(challenge);
        _signingIn = true;
        try
        {
            using var dlg = new WebSignInDialog(challenge);
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var site = challenge.Origin.GetLeftPart(UriPartial.Authority);
            if (dlg.UseWindows)
            {
                if (!_manager.Settings.WindowsSignInSites.Contains(site, StringComparer.OrdinalIgnoreCase)) _manager.Settings.WindowsSignInSites.Add(site);
                _manager.SaveSettings();
                _manager.SignInAndRetry(job, WebSignIn.Windows(challenge.Origin));
                return;
            }
            if (dlg.Remember)
            {
                /* Kept only because you ticked Remember: user and password together, encrypted. */
                if (_manager.Secrets is SecretBroker broker) broker.Keep(WebSignIn.SecretKey(challenge.Origin), dlg.User + "\n" + dlg.Password, remember: true);
                if (!_manager.Settings.RememberedSignInSites.Contains(site, StringComparer.OrdinalIgnoreCase)) _manager.Settings.RememberedSignInSites.Add(site);
                _manager.SaveSettings();
            }
            else if (challenge.Rejected && _manager.Settings.RememberedSignInSites.Remove(site))
            {
                /* A remembered sign-in that was refused is forgotten, so it isn't sent again. */
                _manager.Secrets.Set(WebSignIn.SecretKey(challenge.Origin), null);
                _manager.SaveSettings();
            }
            _manager.SignInAndRetry(job, WebSignIn.Password(challenge.Origin, challenge.Schemes, dlg.User, dlg.Password));
        }
        finally { _signingIn = false; }
    }

    /// <summary>Finished transfers leave the list after the time set in Settings; History keeps them.</summary>
    private void ClearFinished()
    {
        if (_manager.Settings.ClearFinishedAfterHours is not { } hours) return;
        var cutoff = DateTime.Now.AddHours(-hours);
        foreach (var row in _transfers.Controls.OfType<TransferRow>().ToList())
        {
            if (row.Job.State != JobState.Completed || row.Job.FinishedAt is not { } at || at > cutoff) continue;
            _manager.Remove(row.Job);
            _transfers.Controls.Remove(row);
            row.Dispose();
        }
        UpdateEmpty();
    }

    // ---- clipboard banner --------------------------------------------------------------

    private void OnClipboard()
    {
        if (!_manager.Settings.WatchClipboard) return;
        try
        {
            if (Ui.TryClipboardText() is not { } raw) return;
            var text = raw.Trim();
            if (text == _lastClipboard || text.Length > 2048) return;
            _lastClipboard = text;
            if (!Uri.TryCreate(text, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https")) return;
            // Only links that look like files, so copying ordinary page links stays quiet.
            var page = !Path.HasExtension(u.AbsolutePath) || u.AbsolutePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                       || u.AbsolutePath.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) || u.AbsolutePath.EndsWith(".php", StringComparison.OrdinalIgnoreCase);
            /* A cloud share link has no file extension but is a file. */
            if (page && CloudLinks.ToDirect(u) == null) return;
            /* Already in the list: no second offer. */
            if (_manager.Jobs.Any(j => j.Request?.Url == u)) return;
            _bannerUrl = text;
            _bannerText.Text = $"Download {Uri.UnescapeDataString(Path.GetFileName(u.AbsolutePath))} from {u.Host}?";
            _banner.Visible = true;
            _bannerShownAt = DateTime.UtcNow;
        }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    /// <summary>
    /// A Windows notification when a watched certificate or CRL is 30, 7 or 1 days from expiry (each
    /// once). Clicking it opens the calendar.
    /// </summary>
    private async Task RemindCertificatesAsync()
    {
        var w = _manager.Settings.Certificates;
        List<Engine.Verify.CertEntry> entries;
        try { entries = await CertificatesView.CollectAsync(_manager, CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        var now = DateTime.Now;
        var due = new List<string>();
        foreach (var e in entries.Where(e => e.Expires != DateTime.MaxValue))
        {
            if (Engine.Verify.CertificateCalendar.DueReminder(e, now, w.Reminded) is not { } at) continue;
            /* This threshold and the wider ones are done: no "30 days" note after a "7 days" one. */
            foreach (var t in Engine.Verify.CertificateCalendar.RemindAt.Where(t => t >= at)) w.Reminded.Add($"{e.Key}|{t}");
            var left = e.DaysLeft(now);
            due.Add(left < 0 ? $"{e.Name}: expired" : $"{e.Name}: {left} day{(left == 1 ? "" : "s")} left");
        }
        if (due.Count == 0 || IsDisposed) return;
        _manager.SaveSettings();
        var icon = new NotifyIcon { Icon = Icon ?? SystemIcons.Information, Visible = true, Text = "VeraXfer" };
        icon.BalloonTipClicked += (_, _) => { ShowSection("Certificates"); Activate(); };
        icon.BalloonTipClosed += (_, _) => icon.Dispose();
        icon.ShowBalloonTip(10_000, due.Count == 1 ? "A certificate expires soon" : $"{due.Count} certificates expire soon",
            string.Join("\n", due.Take(4)) + (due.Count > 4 ? "\n…" : ""), ToolTipIcon.Warning);
        _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => { if (!IsDisposed) BeginInvoke(new Action(icon.Dispose)); }, TaskScheduler.Default);
    }

    private void HideBanner() { _banner.Visible = false; _bannerUrl = null; }

    /// <summary>The offer goes away by itself after a minute.</summary>
    private DateTime _bannerShownAt;

    // ---- sleep / wake ------------------------------------------------------------------

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        /* Unplugged or plugged in: the "pause on battery" setting decides (a download you start on battery runs). */
        if (e.Mode == PowerModes.StatusChange)
            _manager.PowerChanged(SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline);
        if (e.Mode == PowerModes.Suspend)
        {
            _store.Lock();
            // Pausing flushes data and checkpoints; transfers continue after wake.
            foreach (var j in _manager.Jobs.Where(j => j.State is JobState.Running or JobState.Delivering))
            {
                _pausedBySleep.Add(j);
                j.Pause();
            }
        }
        else if (e.Mode == PowerModes.Resume)
        {
            var jobs = _pausedBySleep.ToList();
            _pausedBySleep.Clear();
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5)); /* let the network come back */
                foreach (var j in jobs) _manager.Resume(j);
            });
        }
    }

    // ---- refresh -----------------------------------------------------------------------

    private async Task RunDueBackupsAsync()
    {
        if (_backupRunning) return;
        _backupRunning = true;
        try
        {
            foreach (var plan in _manager.Settings.Backups.Where(p => p.Due(DateTime.Now)).ToList())
            {
                var results = await BackupRunner.RunAsync(_manager, plan);
                var failed = results.Count(r => r.Outcome == Veraxfer.Engine.Delivery.BackupOutcome.Failed);
                var changed = results.Count(r => r.Outcome == Veraxfer.Engine.Delivery.BackupOutcome.Saved);
                if ((failed == 0 && changed == 0) || IsDisposed) continue;
                /* Only news is shown: a config changed, or a device couldn't be read. */
                var icon = new NotifyIcon { Icon = Icon ?? SystemIcons.Information, Visible = true, Text = "VeraXfer" };
                icon.BalloonTipClosed += (_, _) => icon.Dispose();
                icon.ShowBalloonTip(10_000, $"Config backup: {plan.Name}",
                    (changed > 0 ? $"{changed} changed" : "") + (changed > 0 && failed > 0 ? " · " : "") + (failed > 0 ? $"{failed} couldn't be read" : ""),
                    failed > 0 ? ToolTipIcon.Warning : ToolTipIcon.Info);
                _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => { if (!IsDisposed) BeginInvoke(new Action(icon.Dispose)); }, TaskScheduler.Default);
            }
        }
        finally { _backupRunning = false; }
    }

    private void PoliteTick()
    {
        if (!_manager.Settings.PoliteNetwork && !_manager.Polite.Yielding) { _adapterBytes.Clear(); return; }
        var now = DateTime.UtcNow;
        var delta = AdapterDelta();
        if (_lastAdapterRead != default) _manager.PoliteTick(delta, (now - _lastAdapterRead).TotalSeconds);
        _lastAdapterRead = now;
    }

    private readonly Dictionary<string, long> _adapterBytes = new();

    /// <summary>
    /// Bytes in and out since the last call, over the connected adapters (loopback and tunnels left out). Each
    /// adapter is compared with itself, so one that appears (its counter counts since Windows started) or
    /// resets adds nothing instead of a huge jump.
    /// </summary>
    private long AdapterDelta()
    {
        long delta = 0;
        var seen = new HashSet<string>();
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up
                    || nic.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                        or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                var stats = nic.GetIPStatistics();
                var total = stats.BytesReceived + stats.BytesSent;
                seen.Add(nic.Id);
                if (_adapterBytes.TryGetValue(nic.Id, out var last) && total >= last) delta += total - last;
                _adapterBytes[nic.Id] = total;
            }
        }
        catch (System.Net.NetworkInformation.NetworkInformationException) { }
        foreach (var gone in _adapterBytes.Keys.Where(k => !seen.Contains(k)).ToList()) _adapterBytes.Remove(gone);
        return delta;
    }

    private void OnTick()
    {
        // Nothing is painted while minimised; idle transfers are not refreshed.
        if (WindowState == FormWindowState.Minimized)
        {
            if (++_tick % 10 == 0) UpdateTaskbar();
            if (_tick % 100 == 0) _store.LockIfIdle();
            return;
        }
        _tick++;
        if (_banner.Visible && DateTime.UtcNow - _bannerShownAt > TimeSpan.FromMinutes(1)) HideBanner();
        if (_tick % 100 == 0) _store.LockIfIdle();
        var jobs = _manager.Jobs;
        var anyActive = jobs.Any(j => j.State is JobState.Running or JobState.Delivering);

        if (_section == "Transfers")
        {
            foreach (Control c in _transfers.Controls)
            {
                if (c is not TransferRow row) continue;
                var active = row.Job.State is JobState.Running or JobState.Delivering or JobState.Queued;
                if (active || _tick % 10 == 0) row.UpdateFromJob();
            }
            /* Counts and filters twice a second: a finished file may move tab once its content is read. */
            if (_tick % 5 == 0) ApplyFilter();
        }
        if (_tick % 600 == 0) ClearFinished();
        if (_tick % 5 == 0 && !_signingIn) AskSignInIfNeeded(jobs);

        if (_tick % 5 == 0)
        {
            var total = jobs.Where(j => j.Downloader?.State == DownloadState.Downloading).Sum(j => j.Downloader!.Speed.Current);
            var sending = jobs.Any(j => j.State == JobState.Delivering);
            _totals.Text = total > 0 ? $"{Units.Speed(total).Trim()}  ({(Units.Bits ? Units.MBps(total) : Units.Mbps(total))})"
                         : sending ? "Sending…" : anyActive ? "Starting…" : "";
            LayoutHeader();
            UpdateTaskbar();
        }
        if (_tick % 10 == 0 && _section == "Network") _network.Tick();
    }

    private void UpdateTaskbar()
    {
        /* Downloads and deliveries both count, so the bar stays while anything is moving. */
        var parts = _manager.Jobs.Select(j =>
            j.State == JobState.Running && j.Downloader?.Length is > 0 ? (done: j.Downloader.BytesDone, total: j.Downloader.Length.Value)
            : j.State == JobState.Delivering && j.TotalBytes is > 0 && j.Deliveries.Count > 0
                ? (done: j.Deliveries.Min(r => r.Succeeded ? j.TotalBytes.Value : r.BytesSent), total: j.TotalBytes.Value)
                : (done: 0L, total: 0L)).Where(p => p.total > 0).ToList();
        if (parts.Count == 0) { TaskbarProgress.Set(Handle, null); return; }
        var done = parts.Sum(p => p.done);
        var total = parts.Sum(p => p.total);
        TaskbarProgress.Set(Handle, total > 0 ? (double)done / total : null);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        var busy = _manager.Jobs.Count(j => j.State is JobState.Delivering);
        var downloading = _manager.Jobs.Count(j => j.State is JobState.Running);
        if ((busy > 0 || downloading > 0) && MessageBox.Show(this,
                (busy > 0 ? $"{busy} delivery still running: closing stops it (the destination keeps its current file).\n" : "") +
                (downloading > 0 ? $"{downloading} download{(downloading == 1 ? "" : "s")} running: paused, Resume continues next time.\n" : "") +
                "\nClose anyway?",
                "VeraXfer", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        SavePlacement();
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _pipeCts.Cancel();
        _clipboard?.Dispose();
        // Pausing flushes and checkpoints, so everything resumes next time. Give it up to 3 s.
        var running = _manager.Jobs.Select(j => j.Running).OfType<Task>().ToArray();
        _manager.Dispose();
        try { Task.WaitAll(running, TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
        base.OnFormClosed(e);
    }
}

/// <summary>Choose one or more saved servers for an upload.</summary>
internal sealed class PickDestinationsDialog : FormDialog
{
    private readonly JobManager _manager;
    private readonly CheckedListBox _list;
    public List<DestinationProfile> Selected { get; } = new();

    public PickDestinationsDialog(JobManager manager) : base("Send to", 460, 300)
    {
        _manager = manager;
        Ok.Text = "Send";
        _list = Field("Destinations", new CheckedListBox { Height = 160, CheckOnClick = true, BorderStyle = BorderStyle.FixedSingle });
        foreach (var d in manager.Settings.Destinations) _list.Items.Add(d.Name, manager.Settings.Destinations.Count == 1);
    }

    protected override bool Validate(out string message)
    {
        message = "";
        Selected.Clear();
        foreach (string name in _list.CheckedItems) if (_manager.Destination(name) is { } d) Selected.Add(d);
        if (Selected.Count == 0) { message = "Choose at least one destination."; return false; }
        return true;
    }
}
