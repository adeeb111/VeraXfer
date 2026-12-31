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
    private readonly Panel _nav = new() { Dock = DockStyle.Left, Width = 68, BackColor = Theme.Sidebar };
    private readonly Panel _content = new() { Dock = DockStyle.Fill, BackColor = Theme.Background, Padding = new Padding(12, 12, 14, 10) };
    private readonly TopBar _header = new() { Dock = DockStyle.Top, Height = 64 };
    private readonly Label _title = new() { AutoSize = true, Font = Theme.PageTitle, ForeColor = Theme.Text, BackColor = Theme.Surface };
    private readonly SegmentedToggle _units = new("MB/s", "Mbps");
    /* The engineering tools share one place in the menu; here they are all in view, one click apart. */
    private static readonly string[] Tools = { "Network", "Certificates", "Remote", "Terminal" };
    private readonly SegmentedToggle _tools = new(108, "Open ", Tools);
    private readonly TextField _paste = new() { PlaceholderText = "Paste a link and press Enter", AccessibleName = "Paste a link to download" };
    private readonly RoundedInput _pasteBox;
    private readonly PillButton _add = new() { Kind = PillKind.Primary, Text = "Add", IconGlyph = Glyph.Add, Height = 38, Width = 92, AccessibleName = "Add: download, upload, send to many, import" };
    private readonly SpeedGraph _graph = new();
    private readonly Panel _transfersHost = new() { BackColor = Theme.Background };
    private readonly Panel _banner = new() { Dock = DockStyle.Top, Height = 44, BackColor = Theme.Background, Visible = false, Padding = new Padding(4, 0, 4, 8) };
    private readonly Label _bannerText = new() { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly CardPanel _listCard = new() { Dock = DockStyle.Fill, Radius = 12, Padding = new Padding(8, 6, 12, 14) };
    private readonly CategoryTabs _tabs = new() { Dock = DockStyle.Top };
    private readonly TransferTable _table;
    /* Closed details leave this in their place, so the way back is always in view. */
    private readonly PillButton _showDetails = new() { Text = "Show details", IconGlyph = Glyph.ChevronLeft, Compact = true, Kind = PillKind.Ghost };
    private bool _detailsClosed;
    private readonly CardPanel _detailsCard = new() { Dock = DockStyle.Right, Width = 356, Radius = 12, Padding = new Padding(8, 6, 12, 14) };
    private readonly TransferDetails _details;
    private readonly AppStatusBar _statusBar = new();
    private readonly LabServerPanel _lab = new();
    /* Bytes sent per upload a second ago, for its speed (deliveries have no meter of their own). */
    private readonly Dictionary<Guid, (long Bytes, DateTime At, double Speed)> _sent = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };
    private readonly Dictionary<string, RailItem> _navButtons = new();
    private readonly Dictionary<string, Control> _sections = new();
    private readonly NetworkView _network;
    private readonly ExplorerView _explorer;
    private readonly DestinationsView _destinations;
    private readonly HistoryView _history;
    private readonly CertificatesView _certificates;
    private readonly RemoteView _remote;
    private readonly FlowsView _flows;
    /* The Terminal is made the first time it is opened: nothing of it runs before. */
    private readonly Panel _terminalHost = new();
    private readonly Veraxfer.Engine.Remote.RemoteLink _deskLink = new();
    private readonly System.Windows.Forms.Timer _politeTimer = new() { Interval = 1000 };
    /* Config backups that are due run in the background; checked every 10 minutes and once soon after start. */
    private readonly System.Windows.Forms.Timer _backupTimer = new() { Interval = 2 * 60 * 1000 };
    private bool _backupRunning;
    private DateTime _lastAdapterRead;
    private readonly System.Windows.Forms.Timer _certTimer = new() { Interval = 6 * 60 * 60 * 1000 };
    private readonly CancellationTokenSource _pipeCts = new();
    private readonly List<TransferJob> _pausedBySleep = new();
    private readonly List<NotifyIcon> _balloons = new();
    private static readonly byte[] QueueEntropy = System.Text.Encoding.UTF8.GetBytes("VeraXfer.queue.v1");
    private ClipboardWatcher? _clipboard;
    private string? _bannerUrl;
    private string? _lastClipboard;
    private string _section = "Transfers";
    private int _tick;
    private string _adapterText = "";
    private string _diskText = "";
    private volatile bool _readingSystem;

    public MainForm()
    {
        Text = "VeraXfer";
        Font = Theme.Body;
        BackColor = Theme.Background;
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
        MinimumSize = new Size(Math.Min(LogicalToDeviceUnits(980), area.Width), Math.Min(LogicalToDeviceUnits(600), area.Height));
        Size = new Size(Math.Min(LogicalToDeviceUnits(1440), (int)(area.Width * 0.92)), Math.Min(LogicalToDeviceUnits(900), (int)(area.Height * 0.92)));
        StartPosition = FormStartPosition.CenterScreen;
        AllowDrop = true;
        Theme.ApplyChrome(this, Theme.Surface);

        _manager = new JobManager();
        /* Passwords: this session's memory, then the encrypted store only for servers set to Remember, then ask. */
        _store = new DpapiSecretStore { AskMasterPassword = AskMasterPassword, OnWindowThread = () => IsHandleCreated && !InvokeRequired };
        /* Download addresses with a signed token or a password are kept in the queue encrypted for this Windows user. */
        QueueStore.Protect = url => Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(
            System.Text.Encoding.UTF8.GetBytes(url), QueueEntropy, System.Security.Cryptography.DataProtectionScope.CurrentUser));
        QueueStore.Unprotect = text => System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
            Convert.FromBase64String(text), QueueEntropy, System.Security.Cryptography.DataProtectionScope.CurrentUser));
        _broker = new SecretBroker(_store) { Ask = AskSecret };
        _manager.Secrets = _broker;
        _manager.HostKeys.ApproveNewHost = ApproveHost;
        var gateway = new Veraxfer.Engine.Remote.RemoteGateway(_deskLink, () => RemoteView.StartDesk(_deskLink));
        _manager.TargetFactory = DeliveryTargets.Factory(_manager.Secrets, _manager.HostKeys, _manager.UploadLimiter, _manager.Limiter, gateway);
        _manager.ReadSignature = CodeSignature.Read;
        /* Unfinished transfers are saved as they change and come back next time (restored once the window exists). */
        _manager.KeepQueue = true;

        _pasteBox = new RoundedInput(_paste) { Width = 460 };
        _table = new TransferTable(_manager) { Dock = DockStyle.Fill };
        _details = new TransferDetails(_manager) { Dock = DockStyle.Fill };
        _network = new NetworkView(_manager);
        _explorer = new ExplorerView(_manager, _lab);
        _destinations = new DestinationsView(_manager);
        _destinations.LabServerRequested += (_, _) => ShowLab();
        _destinations.DeploymentRequested += (_, _) => OpenDeploymentStudio(null);
        _history = new HistoryView(_manager);
        _certificates = new CertificatesView(_manager);
        _remote = new RemoteView(_manager, _deskLink);
        _flows = new FlowsView(_manager);
        _flows.WaitingChanged += (_, _) => _navButtons["Flows"].Waiting = _flows.Waiting;
        _history.SaveAsFlowRequested += (_, record) => { if (_flows.AddFrom(record)) ShowSection("Flows"); };
        _remote.BrowseRequested += (_, p) =>
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Show();
            Activate();
            ShowSection("Explorer");
            _explorer.OpenServer(p);
        };

        BuildNav();
        BuildHeader();
        BuildSections();

        var right = new Panel { Dock = DockStyle.Fill };
        right.Controls.Add(_content);
        right.Controls.Add(_header);
        Controls.Add(right);
        Controls.Add(_statusBar);
        Controls.Add(_nav);

        _statusBar.StopLabClicked += async (_, _) => await _lab.StopAsync("Stopped.");
        _lab.StateChanged += (_, _) => UpdateStatusBar();
        _remote.StateChanged += (_, _) => UpdateStatusBar();
        _statusBar.LabClicked += (_, _) => ShowLab();
        /* From transfer threads: never throws back into a transfer, even while the window closes. */
        _manager.JobAdded += (_, job) => PostToWindow(() => AddRow(job));
        _manager.JobChanged += (_, job) => { if (_passportFor.ContainsKey(job.Id)) PostToWindow(() => WritePassportIfDone(job)); };
        _timer.Tick += (_, _) => OnTick();
        /* Runs while minimised too: polite mode matters most when the window is out of sight. */
        _politeTimer.Tick += (_, _) => PoliteTick();
        _politeTimer.Start();
        _backupTimer.Tick += async (_, _) => { _backupTimer.Interval = 10 * 60 * 1000; await RunDueBackupsAsync(); };
        _backupTimer.Start();
        _timer.Start();

        /* Files to upload, or links from a browser to download. While dragging, an outline says which. */
        DragEnter += (_, e) => OnDragIn(e);
        /* Leaving the window (or Esc) always takes the overlay away, wherever the drag came in. */
        DragLeave += (_, _) => { if (!ClientRectangle.Contains(PointToClient(Cursor.Position))) _drop.Visible = false; };
        _drop.DragEnter += (_, e) => OnDragIn(e);
        _drop.DragOver += (_, e) => e.Effect = DropKind(e.Data) != null ? DragDropEffects.Copy : DragDropEffects.None;
        _drop.DragLeave += (_, _) => _drop.Visible = false;
        _drop.DragDrop += (_, e) => { _drop.Visible = false; OnDrop(e.Data); };
        DragDrop += (_, e) => { _drop.Visible = false; OnDrop(e.Data); };
        Controls.Add(_drop);

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        /* Locking Windows locks saved passwords too: laptops with Modern Standby may never send "suspend". */
        SystemEvents.SessionSwitch += OnSessionSwitch;
        Load += (_, _) =>
        {
            _manager.RestoreQueue();
            _remote.TidyAtStart();
            RemoteEdit.CleanLeftovers(_manager.Jobs.Select(j => j.LocalPath));
            NativeHost.RepairIfMoved();
            /* Certificate reminders: shortly after start, then every 6 hours. */
            _certTimer.Tick += async (_, _) => { await RemindCertificatesAsync(); await CheckReleasesAsync(); };
            _certTimer.Start();
            BeginInvoke(new Action(async () => { await Task.Delay(TimeSpan.FromSeconds(20)); await RemindCertificatesAsync(); await CheckReleasesAsync(); }));
            StartWatchFolders();
            _ = Task.Run(() => PipeServerAsync(_pipeCts.Token));
            StartAgents();
            /* Ask's page is unpacked in the background, so the first Ask opens at once (once per MindBot version; seconds, mostly the virus scanner) */
            Ask.AskWindow.Warm();
            _clipboard = new ClipboardWatcher();
            _clipboard.Changed += (_, _) => OnClipboard();
            /* A damaged settings or history file is reported once, never silently reset. */
            if (StoreNotices.Take() is { Count: > 0 } notices)
                BeginInvoke(new Action(() => MessageBox.Show(this, string.Join("\n\n", notices), "VeraXfer",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning)));
            UpdateStatusBar();
        };

        RestorePlacement();
        ApplyFilter();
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
            Maximized = WindowState == FormWindowState.Maximized, Section = _section, DetailsClosed = _detailsClosed,
        };
        try { _manager.SaveSettings(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static readonly (string Name, string Label, string Glyph)[] NavSections =
    {
        ("Transfers", "Transfers", Glyph.Download), ("Explorer", "Explorer", Glyph.Folder), ("Destinations", "Servers", Glyph.Cloud),
        ("Flows", "Flows", Glyph.Flow), ("History", "History", Glyph.History), ("Tools", "Tools", Glyph.Tools),
    };

    private void BuildNav()
    {
        /* Sized for the display's scale, so the labels never clip at 125% or 150%. */
        int Px(int v) => LogicalToDeviceUnits(v);
        _nav.Width = Px(68);
        _header.Height = Px(64);
        _statusBar.Height = Px(30);
        _nav.Controls.Add(new LogoMark { Location = new Point(Px(20), Px(16)) });
        var y = Px(62);
        foreach (var (name, label, glyph) in NavSections)
        {
            var b = new RailItem { Text = label, Glyph = glyph, Location = new Point(0, y), Size = new Size(Px(68), Px(58)), AccessibleName = name == "Destinations" ? "Servers (destinations)" : name };
            /* Tools opens the one used last. */
            b.Click += (_, _) => ShowSection(name == "Tools" ? Tools[_tools.SelectedIndex] : name);
            _navButtons[name] = b;
            _nav.Controls.Add(b);
            y += Px(60);
        }
        var settings = new RailItem { Text = "Settings", Glyph = Glyph.Settings, Dock = DockStyle.Bottom, Height = Px(58) };
        settings.Click += (_, _) =>
        {
            using var dlg = new SettingsDialog(_manager, _store);
            dlg.ShowDialog(this);
            AppDoorHost.Sync();
            ApplyUnits();
            if (dlg.WatchFoldersChanged) StartWatchFolders();
        };
        _nav.Controls.Add(settings);
        var ask = new RailItem { Text = "Ask", Glyph = Glyph.Chat, Dock = DockStyle.Bottom, Height = Px(58), AccessibleName = "Ask VeraXfer" };
        ask.Click += (_, _) =>
        {
            if (OperatingSystem.IsWindows()) Ask.AskWindow.Open(_manager, this);
            else MessageBox.Show(this, "Ask isn't in the Linux version yet.", "VeraXfer", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        _nav.Controls.Add(ask);
        _nav.Controls.Add(new Panel { Dock = DockStyle.Bottom, Height = 10, BackColor = Theme.Sidebar });
        /* On a short window or at 150%, the sections share the room above Settings instead of running under it. */
        void Lay()
        {
            var top = Px(62);
            /* Down to whichever of Ask and Settings is higher, so neither is ever covered. */
            var room = Math.Max(0, Math.Min(ask.Top, settings.Top) - 10 - top);
            var step = Math.Clamp(room / NavSections.Length, Px(34), Px(60));
            var height = Math.Min(Px(58), step - Px(2));
            var at = top;
            foreach (var (name, _, _) in NavSections)
            {
                _navButtons[name].SetBounds(0, at, Px(68), height);
                at += step;
            }
        }
        _nav.Resize += (_, _) => Lay();
        _nav.DpiChangedAfterParent += (_, _) => { _nav.Width = Px(68); settings.Height = Px(58); Lay(); };
    }

    private void BuildHeader()
    {
        _paste.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            PasteGo();
        };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Download a link…", null, (_, _) => AddDownload(null));
        /* Both need parts only Windows has (Edge's WebView2, winget). */
        if (OperatingSystem.IsWindows()) menu.Items.Add("Download from a website…", null, (_, _) => OpenBrowser());
        menu.Items.Add("Upload files…", null, (_, _) =>
        {
            using var dlg = new OpenFileDialog { Multiselect = true, Title = "Choose files to upload" };
            if (dlg.ShowDialog(this) == DialogResult.OK) UploadFiles(dlg.FileNames);
        });
        menu.Items.Add("Send to many…", null, (_, _) => { using var dlg = new SendManyDialog(_manager); dlg.ShowDialog(this); });
        menu.Items.Add("Import a list…", null, (_, _) => ImportManifest());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Deployment Studio…", null, (_, _) => OpenDeploymentStudio(null));
        if (OperatingSystem.IsWindows()) menu.Items.Add("Microsoft Store or winget…", null, (_, _) => OpenStore());
        var sums = new ToolStripMenuItem("Checksums");
        sums.DropDownItems.Add("Make a SHA256SUMS list for a folder…", null, async (_, _) => await ChecksumDialog.MakeAsync(this));
        sums.DropDownItems.Add("Check a SHA256SUMS list…", null, async (_, _) => await ChecksumDialog.CheckAsync(this));
        menu.Items.Add(sums);
        _add.Click += (_, _) => menu.Show(_add, new Point(0, _add.Height));

        _graph.Click += (_, _) =>
        {
            _manager.Settings.SpeedInBits = !_manager.Settings.SpeedInBits;
            _manager.SaveSettings();
            ApplyUnits();
        };
        Ui.Tip(_graph, "Total speed, last minute. Click to switch MB/s and Mbps.");
        _units.SelectedIndex = _manager.Settings.SpeedInBits ? 1 : 0;
        Units.Bits = _manager.Settings.SpeedInBits;
        _units.SelectionChanged += (_, _) =>
        {
            _manager.Settings.SpeedInBits = _units.SelectedIndex == 1;
            _manager.SaveSettings();
            ApplyUnits();
        };
        _tools.BackColor = Theme.Surface;
        _tools.SelectionChanged += (_, _) => { if (_section != Tools[_tools.SelectedIndex]) ShowSection(Tools[_tools.SelectedIndex]); };
        _units.BackColor = Theme.Surface;
        _header.Controls.AddRange(new Control[] { _title, _pasteBox, _add, _graph, _tools, _units, _explorer.HeaderBar });
        _header.Resize += (_, _) => LayoutHeader();
        /* The graph takes its real size only once it is on a screen. */
        _graph.SizeChanged += (_, _) => LayoutHeader();
    }

    /// <summary>A link (or several) typed or pasted in the box: the usual Add download window, filled in.</summary>
    private void PasteGo()
    {
        _userAddedAt = DateTime.UtcNow;
        var text = _paste.Text.Trim();
        _paste.Clear();
        var links = text.Split(new[] { ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => Uri.TryCreate(t, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps))
            .Distinct().Take(LinkList.MaxLinks).ToList();
        if (links.Count > 1)
        {
            using var pick = new LinksDialog(links.Select(l => new Uri(l)), $"{links.Count} links");
            if (pick.ShowDialog(this) == DialogResult.OK) foreach (var u in pick.Chosen) QueueUrl(u.ToString(), null, null, null);
            return;
        }
        AddDownload(links.Count == 1 ? links[0] : text.Length > 0 ? text : null);
    }

    /// <summary>A website in VeraXfer's own window, for files behind a sign-in or a button. A download there comes here.</summary>
    private void OpenBrowser()
    {
        var address = Veraxfer.Engine.Web.BrowserAddress.Read(_paste.Text);
        if (address != null) _paste.Clear();
        try
        {
            Browser.BrowserWindow.Open(_manager, address, (f, started) =>
            {
                _userAddedAt = DateTime.UtcNow;
                QueueUrl(f.Url.AbsoluteUri, f.Referrer?.AbsoluteUri, f.Cookies, f.UserAgent, f.Name, started);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "The website window couldn't open: " + ex.Message, "VeraXfer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OpenStore()
    {
        using var dlg = new StoreDialog(_manager);
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Files.Count == 0) return;
        /* The files are in History; offer to send them on to servers like any upload. */
        if (_manager.Settings.Destinations.Count > 0 && MessageBox.Show(this,
                $"Got {dlg.Files.Count} file{(dlg.Files.Count == 1 ? "" : "s")}. Deliver {(dlg.Files.Count == 1 ? "it" : "them")} to a server too?",
                "VeraXfer", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
            UploadFiles(dlg.Files);
        else ShowSection("History");
    }

    /// <summary>Moved to a screen with another scale: header, status bar and rail are sized for it again.</summary>
    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        _header.Height = LogicalToDeviceUnits(64);
        _statusBar.Height = LogicalToDeviceUnits(30);
        LayoutHeader();
    }

    /// <summary>
    /// Title on the left; what the section needs next to it. Transfers: the paste box, Add and the speed graph (the graph
    /// goes first when the window is narrow). Explorer: quick connect. Network: the unit switch.
    /// </summary>
    private void LayoutHeader()
    {
        int P(int v) => LogicalToDeviceUnits(v);
        var w = _header.Width;
        var titleW = TextRenderer.MeasureText(_title.Text, _title.Font).Width;
        _title.Location = new Point(P(20), (_header.Height - _title.Height) / 2);
        var x = P(20) + titleW + P(18);
        var boxH = P(38);
        var mid = (_header.Height - boxH) / 2;
        var transfers = _section == "Transfers";
        _pasteBox.Visible = _add.Visible = transfers;
        /* The graph only when the paste box and Add still get their minimum beside it (sizes at this screen's scale). */
        _graph.Visible = transfers && w - x - _graph.Width - P(20) - P(24) - _add.Width - P(8) >= P(160);
        _tools.Visible = Tools.Contains(_section);
        if (_tools.Visible) _tools.Location = new Point(x, (_header.Height - _tools.Height) / 2);
        _units.Visible = _section == "Network";
        _explorer.HeaderBar.Visible = _section == "Explorer";
        if (transfers)
        {
            var right = _graph.Visible ? w - _graph.Width - P(20) : w - P(20);
            var room = right - P(24) - _add.Width - P(8) - x;
            _pasteBox.SetBounds(x, mid, Math.Clamp(room, P(160), P(560)), boxH);
            _add.Location = new Point(_pasteBox.Right + P(8), mid);
            _graph.Location = new Point(w - _graph.Width - P(20), (_header.Height - _graph.Height) / 2);
        }
        if (_units.Visible) _units.Location = new Point(w - _units.Width - P(20), (_header.Height - _units.Height) / 2);
        if (_explorer.HeaderBar.Visible) _explorer.HeaderBar.SetBounds(x, mid - P(2), Math.Max(P(200), w - x - P(16)), P(42));
    }

    /// <summary>Switch every speed on screen between MB/s and Mbps at once.</summary>
    private void ApplyUnits()
    {
        Units.Bits = _manager.Settings.SpeedInBits;
        if (_units.SelectedIndex != (Units.Bits ? 1 : 0)) _units.SelectedIndex = Units.Bits ? 1 : 0;
        _table.Invalidate();
        _details.Invalidate();
        _graph.Invalidate();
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

        var handlers = new TransferHandlers(OpenInspector, OpenDoctor, AwaitRefresh, ApplyFilter);
        _details.Handlers = handlers;
        _explorer.Handlers = handlers;
        _table.SelectionChanged += (_, _) => _details.Refresh(_table.Selected);
        _table.OpenRequested += (_, job) => OpenInspector(job);
        _table.ToggleRequested += (_, job) => { TransferActions.Toggle(_manager, job, handlers); ApplyFilter(); };
        _table.MenuRequested += (_, m) =>
        {
            var menu = TransferActions.Menu(this, _manager, m.Job, handlers);
            if (m.Job.State == JobState.Completed && m.Job.LocalPath is { } path && File.Exists(path))
                menu.Items.Insert(2, new ToolStripMenuItem("Deploy to devices…", null, (_, _) => OpenDeploymentStudio(path)));
            menu.Show(_table, m.At);
        };
        _table.ShowAllRequested += (_, _) => _tabs.ShowAll();
        _tabs.FilterChanged += (_, _) => ApplyFilter();
        /* Files and links can be dropped straight onto the list, as its empty state says. */
        _table.AllowDrop = true;
        _table.DragEnter += (_, e) => OnDragIn(e);
        _table.DragLeave += (_, _) => { if (!_drop.ClientRectangle.Contains(_drop.PointToClient(Cursor.Position))) _drop.Visible = false; };

        _listCard.Controls.Add(_table);
        _listCard.Controls.Add(_tabs);
        _detailsCard.Controls.Add(_details);
        _showDetails.SetBounds(0, LogicalToDeviceUnits(6), LogicalToDeviceUnits(34), LogicalToDeviceUnits(34));
        var strip = new Panel { Dock = DockStyle.Right, Width = LogicalToDeviceUnits(36), BackColor = Theme.Background, Visible = false };
        strip.Controls.Add(_showDetails);
        _transfersHost.Controls.Add(_listCard);
        _transfersHost.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 6, BackColor = Theme.Background });
        _transfersHost.Controls.Add(_detailsCard);
        _transfersHost.Controls.Add(strip);
        _transfersHost.Controls.Add(_banner);
        _detailsCard.Width = LogicalToDeviceUnits(356);
        /* Narrow windows give the list the room: the details panel folds away below 1000 px (at 100% scale). Its button stays,
           and there it opens the panel only until it is closed or the window grows, without changing the choice kept for a wide one. */
        var openNarrow = false;
        bool Roomy() => _transfersHost.Width >= LogicalToDeviceUnits(1000);
        void LayDetails()
        {
            if (Roomy()) openNarrow = false;
            var open = Roomy() ? !_detailsClosed : openNarrow;
            _detailsCard.Visible = open;
            strip.Visible = !open;
        }
        _detailsClosed = _manager.Settings.Window?.DetailsClosed == true;
        _transfersHost.Resize += (_, _) => LayDetails();
        _details.CloseRequested += (_, _) => { if (Roomy()) _detailsClosed = true; openNarrow = false; LayDetails(); _showDetails.Focus(); };
        _showDetails.Click += (_, _) => { if (Roomy()) _detailsClosed = false; else openNarrow = true; LayDetails(); _details.Refresh(_table.Selected); _table.Focus(); };

        _sections["Transfers"] = _transfersHost;
        _sections["Explorer"] = _explorer;
        _sections["Network"] = _network;
        _sections["Destinations"] = _destinations;
        _sections["History"] = _history;
        _sections["Certificates"] = _certificates;
        _sections["Remote"] = _remote;
        _sections["Terminal"] = _terminalHost;
        _sections["Flows"] = _flows;
        foreach (var c in _sections.Values) { c.Dock = DockStyle.Fill; c.Visible = false; _content.Controls.Add(c); }
    }

    private void ShowSection(string section)
    {
        _section = section;
        var tool = Array.IndexOf(Tools, section);
        if (tool >= 0) _tools.SelectedIndex = tool;
        _title.Text = tool >= 0 ? "Tools" : section == "Destinations" ? "Servers" : section;
        foreach (var (name, b) in _navButtons) b.Selected = name == (tool >= 0 ? "Tools" : section);
        if (section == "Terminal" && _terminalHost.Controls.Count == 0) _terminalHost.Controls.Add(new Terminal.TerminalView(_manager, OnWindowAsync));
        foreach (var (name, c) in _sections) c.Visible = name == section; /* instant switch, no animation */
        if (section == "Destinations") _destinations.Reload();
        if (section == "History") _history.Reload();
        LayoutHeader();
    }

    private DeploymentStudio? _studio;

    /// <summary>One Deployment Studio window; asking again brings it forward (with the new file, when it is idle).</summary>
    private void OpenDeploymentStudio(string? file)
    {
        if (_studio is { IsDisposed: false })
        {
            _studio.Activate();
            if (file != null && !_studio.Take(file))
                MessageBox.Show(_studio, $"A deployment is running. Choose {Path.GetFileName(file)} when it has finished.", "Deployment Studio", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _studio = new DeploymentStudio(_manager, file);
        _studio.Show(this);
    }

    /// <summary>The lab server lives in Explorer's bottom panel; the status bar and Servers menu bring it up.</summary>
    private void ShowLab()
    {
        ShowSection("Explorer");
        _explorer.ShowLab();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_section == "Transfers" && keyData == (Keys.Control | Keys.L)) { _paste.Focus(); return true; }
        if (_section == "Transfers" && keyData == (Keys.Control | Keys.F)) { _tabs.FocusSearch(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ---- adding work -------------------------------------------------------------------

    private void AddDownload(string? url)
    {
        _userAddedAt = DateTime.UtcNow;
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
        /* In Explorer files go onto the server's list, which takes them itself: no cover over it, and nothing dropped beside it. */
        if (kind == "upload" && _section == "Explorer") { e.Effect = DragDropEffects.None; _drop.Visible = false; return; }
        _drop.Text = kind == "upload" ? "Drop to upload" : "Drop to download";
        _drop.Visible = true;
        _drop.BringToFront();
    }

    /// <summary>
    /// What was dropped is copied out at once and handled just after the drop ends: questions and pickers open then,
    /// so File Explorer or the browser isn't frozen waiting for the drag to finish.
    /// </summary>
    private void OnDrop(IDataObject? data)
    {
        _drop.Visible = false;
        if (data == null) return;
        var files = data.GetData(DataFormats.FileDrop) as string[];
        var links = files == null ? DroppedLinks(data) : new List<string>();
        BeginInvoke(new Action(() => HandleDrop(files, links)));
    }

    private void HandleDrop(string[]? files, List<string> links)
    {
        _userAddedAt = DateTime.UtcNow;
        if (files != null) { UploadFiles(files); return; }
        if (links.Count == 1) { QueueUrl(links[0], null, null, null); return; }
        if (links.Count == 0) return;
        using var pick = new LinksDialog(links.Select(l => new Uri(l)), $"{links.Count} links");
        if (pick.ShowDialog(this) == DialogResult.OK) foreach (var u in pick.Chosen) QueueUrl(u.ToString(), null, null, null);
    }

    /* When you last added something yourself: those transfers get selected, background ones don't. */
    private DateTime _userAddedAt;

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

    /// <summary>Set by "Refresh link": the next link from the browser or the clipboard continues this download.</summary>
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
        MessageBox.Show(this, "Click the download link again in your browser (or copy it).\n\nVeraXfer gives the fresh link to this download and carries on from where it stopped.",
            "Refresh link", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>A URL from the browser extension or the command line: start right away. Called on the window's thread.</summary>
    public void QueueUrl(string url, string? referrer, string? cookie, string? userAgent, string? fileName = null, Action<TransferJob>? started = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            if (IsHandleCreated) BeginInvoke(new Action(() => MessageBox.Show(this, "That link could not be downloaded: only http and https addresses work.", "VeraXfer")));
            return;
        }
        /* "Refresh link" is waiting: this link carries that download on (the downloader checks it's the same file). */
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
                if (waiting.Request?.Url != fresh) MessageBox.Show(this, "That download couldn't take the new link. Try Refresh link again.", "VeraXfer");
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
        TransferJob Add() => _manager.AddDownload(WithBrowserRecipe(new DownloadRequest
        {
            Url = uri,
            OutputFolder = _manager.Settings.DefaultFolder,
            FileName = string.IsNullOrWhiteSpace(fileName) ? null : Path.GetFileName(fileName),
            Referrer = Uri.TryCreate(referrer, UriKind.Absolute, out var r) ? r : null,
            CookieHeader = cookie,
            UserAgent = userAgent,
            AutoFindHash = _manager.Settings.AutoFindHashes,
        }));
        if (IsHandleCreated) BeginInvoke(new Action(() =>
        {
            var job = Add();
            ShowSection("Transfers");
            /* From VeraXfer's own browser window: that window stays in front. */
            if (started != null) { started(job); return; }
            BringToFront();
            Activate();
        }));
        else Load += (_, _) => Add();
    }

    /// <summary>The recipe chosen in Settings for browser downloads, if it still exists.</summary>
    private DownloadRequest WithBrowserRecipe(DownloadRequest r) =>
        _manager.FindRecipe(_manager.Settings.BrowserRecipe) is { } recipe ? recipe.ApplyTo(r) : r;

    private void UploadFiles(IEnumerable<string> files)
    {
        _userAddedAt = DateTime.UtcNow;
        var all = files.ToList();
        var list = all.Where(File.Exists).ToList();
        /* Folders are not uploaded (yet): say so instead of doing nothing. */
        if (list.Count < all.Count)
            MessageBox.Show(this, list.Count == 0 ? "Folders cannot be uploaded yet. Drop files instead." : "Folders were skipped; only the files are uploaded.",
                "VeraXfer", MessageBoxButtons.OK, MessageBoxIcon.Information);
        if (list.Count == 0) return;
        if (_manager.Settings.Destinations.Count == 0)
        {
            MessageBox.Show(this, "Add a server under Servers first.", "VeraXfer", MessageBoxButtons.OK, MessageBoxIcon.Information);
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
        _userAddedAt = DateTime.UtcNow;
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
        ApplyFilter();
        /* A transfer you just added is the one you want to look at; one added in the background (watch folder, browser)
           doesn't take the details panel away from what you were reading. */
        if (_table.Selected == null || DateTime.UtcNow - _userAddedAt < TimeSpan.FromSeconds(30)) _table.SelectJob(job);
    }

    private void OpenDoctor(TransferJob job)
    {
        if (job.Downloader == null) return;
        using var dlg = new DoctorDialog(job);
        dlg.ShowDialog(this);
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


    /// <summary>Puts the transfers of the chosen kind, state and search in the table, newest first, and updates the counts.</summary>
    private void ApplyFilter()
    {
        var jobs = _manager.Jobs.Where(j => !j.Removed).OrderByDescending(j => j.Added).ToList();
        var search = _tabs.SearchText;
        _tabs.SetCounts(TransferFilter.Count(jobs.Select(j => (j.Category, j.State, j.DisplayName)), _tabs.Category, _tabs.State, search));
        var rows = jobs.Where(j => TransferFilter.Shows(j.Category, j.State, j.DisplayName, _tabs.Category, _tabs.State, search)).ToList();
        /* Failed, check failed and partly sent each stand together; newest first within each. */
        if (_tabs.State == TransferStateFilter.Attention) rows = rows.OrderBy(j => TransferFilter.TroubleOrder(j.State)).ToList();
        _table.SetRows(rows, filtered: jobs.Count > 0);
        _details.Refresh(_table.Selected);
    }

    /// <summary>Speed of an upload over the last second, smoothed (see TrackUploads).</summary>
    private double UploadSpeedOf(TransferJob job) => _sent.TryGetValue(job.Id, out var s) ? s.Speed : 0;

    /// <summary>Once a second: bytes sent per upload since the last look. Returns the total upload speed.</summary>
    private double TrackUploads(IReadOnlyList<TransferJob> jobs)
    {
        var now = DateTime.UtcNow;
        var total = 0d;
        var seen = new HashSet<Guid>();
        foreach (var j in jobs.Where(j => j.State == JobState.Delivering))
        {
            seen.Add(j.Id);
            var sent = j.Deliveries.Sum(r => r.BytesSent);
            if (_sent.TryGetValue(j.Id, out var last))
            {
                var dt = (now - last.At).TotalSeconds;
                var v = dt > 0 ? Math.Max(0, (sent - last.Bytes) / dt) : 0;
                var smooth = last.Speed * 0.6 + v * 0.4;
                _sent[j.Id] = (sent, now, smooth);
                total += smooth;
            }
            else _sent[j.Id] = (sent, now, 0);
        }
        foreach (var gone in _sent.Keys.Where(k => !seen.Contains(k)).ToList()) _sent.Remove(gone);
        return total;
    }

    /// <summary>The bottom strip: counts, free space where downloads go, the adapter, and the lab server while it runs.</summary>
    private void UpdateStatusBar()
    {
        var jobs = _manager.Jobs.Where(j => !j.Removed).ToList();
        var parts = new List<string>
        {
            $"{jobs.Count} transfer{(jobs.Count == 1 ? "" : "s")} · {jobs.Count(j => j.State is JobState.Running or JobState.Delivering)} running · {jobs.Count(j => j.State == JobState.Queued)} queued",
        };
        if (_remote.Summary is { } remote) parts.Insert(0, remote);
        if (_diskText.Length > 0) parts.Add(_diskText);
        /* Free space and the adapter are read away from the window: a sleeping network drive or a slow adapter list
           can take seconds, and the window must not stop while it does. */
        if (!_readingSystem && (_adapterText.Length == 0 || _tick % 50 == 0))
        {
            _readingSystem = true;
            var folder = _manager.Settings.DefaultFolder;
            var withAdapter = _tick % 100 == 0 || _adapterText.Length == 0;
            _ = Task.Run(() =>
            {
                try
                {
                    var disk = "";
                    try
                    {
                        var root = Path.GetPathRoot(folder);
                        if (!string.IsNullOrEmpty(root) && new DriveInfo(root) is { IsReady: true } drive)
                            disk = $"{root.TrimEnd('\\')} {TransferRow.Format(drive.AvailableFreeSpace)} free";
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
                    string? adapter = null;
                    if (withAdapter)
                    {
                        var link = _manager.Links.Discover().FirstOrDefault();
                        adapter = link == null ? "No network" : link.SpeedBps switch
                        {
                            >= 1_000_000_000 => $"{link.Name} · {link.SpeedBps / 1e9:0.#} Gb/s",
                            > 0 => $"{link.Name} · {link.SpeedBps / 1e6:0} Mb/s",
                            _ => link.Name,
                        };
                    }
                    Ui.Post(this, () =>
                    {
                        _diskText = disk;
                        if (adapter != null) _adapterText = adapter;
                    });
                }
                catch (System.Net.NetworkInformation.NetworkInformationException) { }
                /* Whatever happens, the next tick may read again: a failed read never stops the status bar for good. */
                finally { _readingSystem = false; }
            });
        }
        if (_adapterText.Length > 0) parts.Add(_adapterText);
        _statusBar.Set(string.Join("     ", parts), _lab.Running ? _lab.Summary : null);
    }

    private bool _signingIn;
    private readonly HashSet<SignInRequiredException> _signInAsked = new();

    /// <summary>A download stopped because its site asks for a sign-in: ask once, then retry with it (for that site only).</summary>
    private void AskSignInIfNeeded(IReadOnlyList<TransferJob> jobs)
    {
        /* Not over another question (a dialog or message box disables this window) or in the middle of a drag: asked on a later tick. */
        if (!CanFocus || MouseButtons != MouseButtons.None || Application.OpenForms.Cast<Form>().Any(f => f.Modal)) return;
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
        foreach (var job in _manager.Jobs.Where(j => j.State == JobState.Completed && j.FinishedAt is { } at && at <= cutoff).ToList())
            _manager.Remove(job);
        ApplyFilter();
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
        _balloons.Add(icon);
        icon.BalloonTipClicked += (_, _) => { ShowSection("Certificates"); Activate(); };
        icon.BalloonTipClosed += (_, _) => icon.Dispose();
        icon.ShowBalloonTip(10_000, due.Count == 1 ? "A certificate expires soon" : $"{due.Count} certificates expire soon",
            string.Join("\n", due.Take(4)) + (due.Count > 4 ? "\n…" : ""), ToolTipIcon.Warning);
        _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => Ui.Post(this, icon.Dispose), TaskScheduler.Default);
    }

    private void HideBanner() { _banner.Visible = false; _bannerUrl = null; }

    /// <summary>The offer goes away by itself after a minute.</summary>
    private DateTime _bannerShownAt;

    // ---- sleep / wake ------------------------------------------------------------------

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect) _store.Lock();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        /* Unplugged or plugged in: the "pause on battery" setting decides (a download you start on battery runs). */
        if (e.Mode == PowerModes.StatusChange)
            _manager.PowerChanged(SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline);
        if (e.Mode == PowerModes.Suspend)
        {
            _store.Lock();
            /* Nothing queued starts while the PC goes to sleep. Pausing flushes data and checkpoints; transfers continue after wake. */
            _manager.Hold(true);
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
                _manager.ResumeAfterSleep(jobs, SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline);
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
                _balloons.Add(icon);
                icon.BalloonTipClosed += (_, _) => icon.Dispose();
                icon.ShowBalloonTip(10_000, $"Config backup: {plan.Name}",
                    (changed > 0 ? $"{changed} changed" : "") + (changed > 0 && failed > 0 ? " · " : "") + (failed > 0 ? $"{failed} couldn't be read" : ""),
                    failed > 0 ? ToolTipIcon.Warning : ToolTipIcon.Info);
                _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => Ui.Post(this, icon.Dispose), TaskScheduler.Default);
            }
        }
        finally { _backupRunning = false; }
    }

    private bool _politeReading;

    /// <summary>Once a second: the adapters' counters are read off the window's thread (VPN clients can make that slow).</summary>
    private async void PoliteTick()
    {
        if (!_manager.Settings.PoliteNetwork && !_manager.Polite.Yielding) { lock (_adapterBytes) _adapterBytes.Clear(); return; }
        if (_politeReading) return;
        _politeReading = true;
        try
        {
            var now = DateTime.UtcNow;
            var delta = await Task.Run(AdapterDelta);
            if (_lastAdapterRead != default) _manager.PoliteTick(delta, (now - _lastAdapterRead).TotalSeconds);
            _lastAdapterRead = now;
        }
        catch (System.Net.NetworkInformation.NetworkInformationException) { }
        finally { _politeReading = false; }
    }

    private readonly Dictionary<string, long> _adapterBytes = new();

    /// <summary>
    /// Bytes in and out since the last call, over the connected adapters (loopback and tunnels left out). Each
    /// adapter is compared with itself, so one that appears (its counter counts since Windows started) or
    /// resets adds nothing instead of a huge jump.
    /// </summary>
    private long AdapterDelta()
    {
        lock (_adapterBytes) return AdapterDeltaLocked();
    }

    private long AdapterDeltaLocked()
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
        /* Nothing is painted while minimised; idle transfers are not refreshed. */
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
            /* Rows whose figures changed repaint 5 times a second; counts, filters and the details panel twice a second, only when changed. */
            if (anyActive && _tick % 2 == 0) _table.RefreshRows();
            if (_tick % 5 == 0) ApplyFilter();
        }
        if (_tick % 600 == 0) ClearFinished();
        if (_tick % 5 == 0 && !_signingIn) AskSignInIfNeeded(jobs);

        if (_tick % 10 == 0)
        {
            var up = TrackUploads(jobs);
            ShownSpeed.Take(jobs, UploadSpeedOf);
            _graph.Push(ShownSpeed.Down, up);
            UpdateStatusBar();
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
        /* Windows shutting down or signing out (or Task Manager) is never held up by a question: everything pauses and saves. */
        if (e.CloseReason is CloseReason.WindowsShutDown or CloseReason.TaskManagerClosing)
        {
            SavePlacement();
            base.OnFormClosing(e);
            return;
        }
        var busy = _manager.Jobs.Count(j => j.State is JobState.Delivering);
        var downloading = _manager.Jobs.Count(j => j.State is JobState.Running);
        var unsent = RemoteEdit.Unsent();
        var deploying = _studio is { IsDisposed: false, Busy: true };
        var fromSite = Browser.BrowserWindow.Saving;
        if ((busy > 0 || downloading > 0 || unsent.Count > 0 || _flows.Running > 0 || deploying || fromSite) && MessageBox.Show(this,
                (busy > 0 ? $"{busy} delivery still running: closing stops it (the destination keeps its current file).\n" : "") +
                (deploying ? "Deployment Studio is working on devices: closing cuts that off, and its report is lost.\n" : "") +
                (fromSite ? "The website window is still saving a file: closing loses it.\n" : "") +
                (_flows.Running > 0 ? "A flow or its roll back is running: it stops here. Go on or Roll back continues it next time.\n" : "") +
                (downloading > 0 ? $"{downloading} download{(downloading == 1 ? "" : "s")} running: paused, Resume continues next time.\n" : "") +
                (unsent.Count > 0 ? $"Your last save of {string.Join(", ", unsent)} hasn't been sent to the server yet.\n" : "") +
                "\nClose anyway?",
                "VeraXfer", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        SavePlacement();
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        /* Anything waiting for an answer from this window stops waiting. */
        _windowGone.Set();
        /* First: a tick after the window is gone would ask for a window that no longer exists. */
        foreach (var t in new[] { _timer, _politeTimer, _backupTimer, _certTimer }) { t.Stop(); t.Dispose(); }
        /* The lab server stops with the app, whichever bottom tab was showing. */
        _lab.Dispose();
        _flows.StopAll();
        /* So does remote control: nobody stays connected to a PC whose VeraXfer is closed. */
        _remote.Dispose();
        foreach (var w in _folderWatches) w.Dispose();
        /* A reminder still showing would otherwise leave its icon in the tray until the mouse passes over it. */
        foreach (var b in _balloons.ToList()) b.Dispose();
        _balloons.Clear();
        _folderWatches.Clear();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _pipeCts.Cancel();
        AppDoorHost.Close();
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

/// <summary>The white bar over each section: title on the left, the section's own tools beside it, a hairline under it.</summary>
internal sealed class TopBar : Panel
{
    public TopBar()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Surface;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        using var line = new Pen(Theme.Border);
        e.Graphics.DrawLine(line, 0, Height - 1, Width, Height - 1);
    }
}
