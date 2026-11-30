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
internal sealed class MainForm : Form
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

        _network = new NetworkView(_manager);
        _explorer = new ExplorerView(_manager);
        _destinations = new DestinationsView(_manager);
        _history = new HistoryView(_manager);

        BuildNav();
        BuildHeader();
        BuildSections();

        var right = new Panel { Dock = DockStyle.Fill };
        right.Controls.Add(_content);
        right.Controls.Add(_header);
        Controls.Add(right);
                Controls.Add(_nav);

        _manager.JobAdded += (_, job) => { if (IsHandleCreated) BeginInvoke(new Action(() => AddRow(job))); };
        _transfers.Resize += (_, _) => { foreach (Control c in _transfers.Controls) if (c is TransferRow) c.Width = RowWidth; };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();

        DragEnter += (_, e) => e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += (_, e) => { if (e.Data?.GetData(DataFormats.FileDrop) is string[] files) UploadFiles(files); };

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Load += (_, _) =>
        {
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
        ("Destinations", Glyph.Cloud), ("History", Glyph.History),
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
        _actions.Controls.AddRange(new Control[] { add, upload, manifest });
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
        _transfersHost.Controls.Add(_banner);

        _sections["Transfers"] = _transfersHost;
        _sections["Explorer"] = _explorer;
        _sections["Network"] = _network;
        _sections["Destinations"] = _destinations;
        _sections["History"] = _history;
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
        _manager.AddDownload(WithDefaults(dlg.Request));
        ShowSection("Transfers");
    }

    private DownloadRequest WithDefaults(DownloadRequest r) => new()
    {
        Url = r.Url, OutputFolder = string.IsNullOrWhiteSpace(r.OutputFolder) ? _manager.Settings.DefaultFolder : r.OutputFolder,
        FileName = r.FileName, CookieHeader = r.CookieHeader, Referrer = r.Referrer, UserAgent = r.UserAgent,
        ExpectedSha256 = r.ExpectedSha256, AutoFindHash = _manager.Settings.AutoFindHashes, DeliverTo = r.DeliverTo,
    };

    /// <summary>A URL from the browser extension or the command line: start right away.</summary>
    public void QueueUrl(string url, string? referrer, string? cookie, string? userAgent, string? fileName = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            if (IsHandleCreated) BeginInvoke(new Action(() => MessageBox.Show(this, "That link could not be downloaded: only http and https addresses work.", "VeraXfer")));
            return;
        }
        void Add() => _manager.AddDownload(new DownloadRequest
        {
            Url = uri,
            OutputFolder = _manager.Settings.DefaultFolder,
            FileName = string.IsNullOrWhiteSpace(fileName) ? null : Path.GetFileName(fileName),
            Referrer = Uri.TryCreate(referrer, UriKind.Absolute, out var r) ? r : null,
            CookieHeader = cookie,
            UserAgent = userAgent,
            AutoFindHash = _manager.Settings.AutoFindHashes,
        });
        if (IsHandleCreated) BeginInvoke(new Action(() => { Add(); BringToFront(); Activate(); ShowSection("Transfers"); }));
        else Load += (_, _) => Add();
    }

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
        foreach (var f in list) _manager.AddUpload(f, pick.Selected);
        ShowSection("Transfers");
    }

    private void ImportManifest()
    {
        using var dlg = new OpenFileDialog { Filter = "Transfer list (*.csv;*.json)|*.csv;*.json", Title = "Import a list of URLs, hashes and destinations" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var skipped = new List<string>();
            var entries = ManifestParser.Parse(dlg.FileName, skipped);
            var unknown = entries.SelectMany(e => e.Destinations).Where(n => _manager.Destination(n) == null).Distinct().ToList();
            foreach (var e in entries)
                _manager.AddDownload(new DownloadRequest
                {
                    Url = e.Url, OutputFolder = _manager.Settings.DefaultFolder, ExpectedSha256 = e.Sha256,
                    ExpectedSha256Source = Engine.Verify.HashSource.Manifest, DeliverTo = e.Destinations,
                    AutoFindHash = _manager.Settings.AutoFindHashes,
                });
            var note = unknown.Count > 0 ? $"\n\nUnknown destinations skipped: {string.Join(", ", unknown)}" : "";
            if (skipped.Count > 0)
                note += $"\n\n{skipped.Count} not imported:\n" + string.Join("\n", skipped.Take(10)) + (skipped.Count > 10 ? "\n…" : "");
            MessageBox.Show(this, $"Added {entries.Count} transfer{(entries.Count == 1 ? "" : "s")}.{note}", "VeraXfer");
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"Could not read that list: {ex.Message}", "VeraXfer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void AddRow(TransferJob job)
    {
        var row = new TransferRow(_manager, job) { Width = RowWidth, Margin = new Padding(0, 0, 0, 6) };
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
        UpdateEmpty();
    }

    private readonly Dictionary<Guid, InspectorForm> _inspectors = new();

    /// <summary>One live "What's happening" window per transfer; asking again brings it forward.</summary>
    private void OpenInspector(TransferJob job)
    {
        if (job.Downloader == null) return;
        if (_inspectors.TryGetValue(job.Id, out var open) && !open.IsDisposed) { open.Activate(); return; }
        var f = new InspectorForm(job);
        f.FormClosed += (_, _) => _inspectors.Remove(job.Id);
        _inspectors[job.Id] = f;
        f.Show(this);
    }

    private void UpdateEmpty() => _empty.Visible = !_transfers.Controls.OfType<TransferRow>().Any();

    // ---- secrets -----------------------------------------------------------------------

    /// <summary>Asked on the UI thread when a transfer needs a password nobody saved. Kept in memory for this session only.</summary>
    private readonly DpapiSecretStore _store;

    private string? AskMasterPassword()
    {
        string? Ask()
        {
            using var dlg = new SecretPrompt("Master password", "Unlock saved passwords",
                "Unlocks your saved passwords until 15 minutes unused, sleep or Lock.", "Unlock");
            return dlg.ShowDialog(this) == DialogResult.OK ? dlg.Secret : null;
        }
        if (IsDisposed) return null;
        return InvokeRequired ? (string?)Invoke(new Func<string?>(Ask)) : Ask();
    }

    private string? AskSecret(string key, string prompt)
    {
        string? Ask()
        {
            using var dlg = new SecretPrompt(prompt);
            return dlg.ShowDialog(this) == DialogResult.OK ? dlg.Secret : null;
        }
        if (IsDisposed) return null;
        return InvokeRequired ? (string?)Invoke(new Func<string?>(Ask)) : Ask();
    }

    // ---- host keys ---------------------------------------------------------------------

    private bool ApproveHost(string host, string fingerprint)
    {
        bool Ask() => MessageBox.Show(this,
            $"First connection to {host}.\n\nServer key fingerprint:\n{fingerprint}\n\nTrust this server? If you are not sure, check the fingerprint with the server's administrator.",
            "VeraXfer — new server key", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        return InvokeRequired ? (bool)Invoke(new Func<bool>(Ask)) : Ask();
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
            if (!Path.HasExtension(u.AbsolutePath) || u.AbsolutePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                || u.AbsolutePath.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) || u.AbsolutePath.EndsWith(".php", StringComparison.OrdinalIgnoreCase)) return;
            /* Already in the list: no second offer. */
            if (_manager.Jobs.Any(j => j.Request?.Url == u)) return;
            _bannerUrl = text;
            _bannerText.Text = $"Download {Uri.UnescapeDataString(Path.GetFileName(u.AbsolutePath))} from {u.Host}?";
            _banner.Visible = true;
            _bannerShownAt = DateTime.UtcNow;
        }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    private void HideBanner() { _banner.Visible = false; _bannerUrl = null; }

    /// <summary>The offer goes away by itself after a minute.</summary>
    private DateTime _bannerShownAt;

    // ---- browser handoff pipe ----------------------------------------------------------

    /// <summary>Largest hand-off accepted: a URL plus its cookies fits easily.</summary>
    private const int MaxHandoffBytes = 64 * 1024;

    /// <summary>
    /// Accepts hand-offs from the browser connector and from a second VeraXfer start. Several
    /// connections can wait at once, so one client that connects and never sends cannot block
    /// the others; each gets 5 seconds and 64 KB.
    /// </summary>
    private async Task PipeServerAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(Program.PipeName, PipeDirection.In, Program.PipeInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct);
                var connected = server;
                server = null;
                _ = Task.Run(() => ServeHandoffAsync(connected, ct), ct);
            }
            catch (OperationCanceledException) { server?.Dispose(); return; }
            catch (IOException)
            {
                /* All instances busy: wait for one to finish. */
                server?.Dispose();
                try { await Task.Delay(500, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task ServeHandoffAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        await using var _ = server;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var buffer = new byte[MaxHandoffBytes + 1];
        var total = 0;
        try
        {
            while (total < buffer.Length)
            {
                var read = await server.ReadAsync(buffer.AsMemory(total), timeout.Token);
                if (read == 0) break;
                total += read;
            }
        }
        catch (OperationCanceledException) { return; }
        catch (IOException) { return; }
        /* Too big or cut off: ignored, never partly acted on. */
        if (total > MaxHandoffBytes) return;
        string text;
        try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(buffer, 0, total); }
        catch (DecoderFallbackException) { return; }
        HandleHandoff(text);
    }

    private void HandleHandoff(string text)
    {
        var nl = text.IndexOf('\n');
        var kind = nl < 0 ? text.Trim() : text[..nl].Trim();
        var body = nl < 0 ? "" : text[(nl + 1)..];
        switch (kind)
        {
            case "show":
                BeginInvoke(new Action(() => { if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal; Activate(); }));
                break;
            case "url":
                QueueUrl(body.Trim(), null, null, null);
                break;
            case "json":
                using (var doc = JsonDocument.Parse(body))
                {
                    var r = doc.RootElement;
                    string? S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    QueueUrl(S("url") ?? "", S("referrer"), S("cookie"), S("userAgent"), S("filename"));
                }
                break;
        }
    }

    // ---- sleep / wake ------------------------------------------------------------------

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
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
        }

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
