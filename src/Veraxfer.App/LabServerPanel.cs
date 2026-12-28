using System.Drawing;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Serve;

namespace Veraxfer.App;

/// <summary>
/// Lab server: lets routers and switches fetch chosen files over TFTP or HTTP. Off until Start; listens on one
/// adapter; stops by itself after the chosen time, from its Stop button, from the status bar, or when VeraXfer closes.
/// Read-only; every fetch is listed with its SHA-256. Lives in Explorer's bottom panel, so it can run while you work.
/// </summary>
internal sealed class LabServerPanel : Panel
{
    private readonly ListView _files = Ui.List(("File", 170), ("Size", 70));
    private readonly ListView _log = Ui.List(("Time", 70), ("From", 110), ("How", 50), ("File", 170), ("Sent", 80), ("Result", 110));
    private readonly ComboBox _adapter = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Serve on adapter" };
    private readonly CheckBox _tftp = new() { Text = "TFTP", Checked = true, AutoSize = true };
    private readonly NumericUpDown _tftpPort = new() { Minimum = 1, Maximum = 65535, Value = 69, Width = 64, AccessibleName = "TFTP port" };
    private readonly CheckBox _http = new() { Text = "HTTP", Checked = true, AutoSize = true };
    private readonly NumericUpDown _httpPort = new() { Minimum = 1, Maximum = 65535, Value = 8080, Width = 70, AccessibleName = "HTTP port" };
    private readonly TextField _onlyFrom = new() { PlaceholderText = "any device · or 192.168.50.21, 192.168.50.0/28", AccessibleName = "Only these devices may fetch" };
    private readonly ComboBox _duration = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110, AccessibleName = "Stops after" };
    private readonly PillButton _start = new() { Kind = PillKind.Primary, Text = "Start", IconGlyph = Glyph.Play, Height = 34, Width = 96 };
    private readonly StatusPill _state = new();
    private readonly Label _status = new() { AutoSize = false, ForeColor = Theme.Muted, BackColor = Theme.Surface, Font = Theme.Small, AutoEllipsis = true };
    private readonly Label _filesTitle = new() { AutoSize = true, Font = Theme.Tiny, ForeColor = Theme.Muted, BackColor = Theme.Surface, Text = "SERVING 0 FILES" };
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 1000 };
    private readonly List<SharedFile> _shared = new();
    private readonly List<ServedFetch> _fetches = new();
    private readonly ToolTip _tips = new();
    private FileServer? _server;
    private LinkLabel _add = null!;
    private LinkLabel _remove = null!;
    private bool _busy;
    private AdapterChoice? _servingOn;

    /// <summary>Raised when it starts or stops, so the status bar and tab dot follow at once.</summary>
    public event EventHandler? StateChanged;

    private static readonly (string Label, TimeSpan Length)[] Durations =
    {
        ("15 minutes", TimeSpan.FromMinutes(15)), ("1 hour", TimeSpan.FromHours(1)), ("4 hours", TimeSpan.FromHours(4)), ("8 hours", TimeSpan.FromHours(8)),
    };

    public bool Running => _server != null;

    /// <summary>One line for the status bar: what it serves, where, and how long it has left.</summary>
    public string Summary
    {
        get
        {
            if (_server == null || _servingOn == null) return "";
            var ways = new List<string>();
            if (_server.TftpPort > 0) ways.Add($"TFTP {_servingOn.Address}:{_server.TftpPort}");
            if (_server.HttpPort > 0) ways.Add($"HTTP :{_server.HttpPort}");
            var left = _server.StopsAt - DateTime.Now;
            var time = left.TotalMinutes < 60 ? $"{Math.Max(0, (int)left.TotalMinutes)} min left" : $"{(int)left.TotalHours}h {left.Minutes:00}m left";
            return $"Lab server · {string.Join(" + ", ways)} · {time}";
        }
    }

    public LabServerPanel()
    {
        BackColor = Theme.Surface;
        Font = Theme.Body;
        _log.ShowItemToolTips = true;
        foreach (var (label, _) in Durations) _duration.Items.Add(label);
        _duration.SelectedIndex = 1;
        LoadAdapters();
        _state.BackColor = Theme.Surface;
        _state.Set("Off", Theme.Muted, Theme.RowLine, null);

        /* Left: how it serves. */
        var settings = new Panel { Dock = DockStyle.Left, Width = LogicalToDeviceUnits(440), BackColor = Theme.Surface, AutoScroll = true };
        _start.Size = new Size(Math.Max(LogicalToDeviceUnits(96), _start.PreferredWidthFor()), LogicalToDeviceUnits(34));
        settings.Paint += (_, e) => { using var p = new Pen(Theme.Border); e.Graphics.DrawLine(p, settings.Width - 1, 0, settings.Width - 1, settings.Height); };
        var copyDhcp = new PillButton { Text = "Copy DHCP lines", Height = LogicalToDeviceUnits(30), IconGlyph = Glyph.Copy, BackColor = Theme.Surface };
        copyDhcp.Width = copyDhcp.PreferredWidthFor();
        _tips.SetToolTip(copyDhcp, "Options 66 and 67 for the selected file, for zero-touch provisioning.");
        copyDhcp.Click += (_, _) => { if (Ztp() is { } lines) _status.Text = Ui.TrySetClipboard(lines) ? "DHCP lines copied." : Ui.ClipboardBusy; };
        _start.Click += async (_, _) =>
        {
            /* One start or stop at a time: a second click while stopping never starts a new server. */
            if (_busy) return;
            if (_server == null) StartServer();
            else await StopAsync("Stopped.");
        };
        foreach (var c in new Control[] { _tftp, _http }) c.BackColor = Theme.Surface;
        var serveOn = Caption("SERVE ON");
        var protocol = Caption("PROTOCOL");
        var stops = Caption("STOPS AFTER");
        var onlyFrom = Caption("ONLY FROM");
        _tips.SetToolTip(_onlyFrom, "Leave empty to let any device on this network fetch. Addresses or ranges, separated by commas.");
        settings.Controls.AddRange(new Control[]
        {
            _state, _start, serveOn, _adapter, protocol, _tftp, _tftpPort, _http, _httpPort, stops, _duration, copyDhcp, onlyFrom, _onlyFrom, _status,
        });
        void LaySettings()
        {
            /* Laid out from the controls' real sizes at this screen's scaling, row by row, so nothing overlaps at 125% or 150%. */
            int P(int v) => (int)Math.Round(v * DeviceDpi / 96f);
            var left = P(14);
            var w = settings.ClientSize.Width - 2 * left;
            /* A short panel scrolls: everything is placed from where it is scrolled to. */
            var top = settings.AutoScrollPosition.Y;
            var col = left + new Control[] { serveOn, protocol, stops, onlyFrom }.Max(c => c.PreferredSize.Width) + P(12);
            var right = left + w;
            _state.Location = new Point(left, top + P(14));
            _start.Location = new Point(right - _start.Width, top + P(8));
            var y = Math.Max(_state.Bottom, _start.Bottom) + P(8);
            void Row(Control caption, int height) => caption.Location = new Point(left, y + (height - caption.PreferredSize.Height) / 2);

            Row(serveOn, _adapter.Height);
            _adapter.SetBounds(col, y, Math.Max(P(80), right - col), _adapter.Height);
            y = _adapter.Bottom + P(8);

            var h = new[] { _tftp.Height, _tftpPort.Height, _http.Height, _httpPort.Height }.Max();
            Row(protocol, h);
            var x = col;
            foreach (var (c, gap) in new (Control, int)[] { (_tftp, 4), (_tftpPort, 18), (_http, 4), (_httpPort, 0) })
            {
                c.Location = new Point(x, y + (h - c.Height) / 2);
                x = c.Right + P(gap);
            }
            y += h + P(8);

            h = Math.Max(_duration.Height, copyDhcp.Height);
            Row(stops, h);
            _duration.Location = new Point(col, y + (h - _duration.Height) / 2);
            copyDhcp.Location = new Point(Math.Max(_duration.Right + P(12), right - copyDhcp.Width), y + (h - copyDhcp.Height) / 2);
            y += h + P(8);

            Row(onlyFrom, _onlyFrom.Height);
            _onlyFrom.SetBounds(col, y, Math.Max(P(80), right - col), _onlyFrom.Height);
            y = _onlyFrom.Bottom + P(6);

            var need = TextRenderer.MeasureText(_status.Text.Length > 0 ? _status.Text : "X", _status.Font, new Size(Math.Max(1, w), 0), TextFormatFlags.WordBreak).Height;
            _status.SetBounds(left, y, w, Math.Max(P(34), need + P(4)));
        }
        settings.ClientSizeChanged += (_, _) => LaySettings();
        _status.TextChanged += (_, _) => LaySettings();

        /* Middle: the files it serves. */
        var files = new Panel { Dock = DockStyle.Left, Width = LogicalToDeviceUnits(300), BackColor = Theme.Surface, Padding = new Padding(12, 8, 12, 6) };
        files.Paint += (_, e) => { using var p = new Pen(Theme.Border); e.Graphics.DrawLine(p, files.Width - 1, 0, files.Width - 1, files.Height); };
        var filesHead = new Panel { Dock = DockStyle.Top, Height = LogicalToDeviceUnits(30), BackColor = Theme.Surface };
        _add = new LinkLabel { Text = "Add…", AutoSize = true, LinkColor = Theme.AccentHover, LinkBehavior = LinkBehavior.HoverUnderline, Font = Theme.BodyStrong, BackColor = Theme.Surface };
        _remove = new LinkLabel { Text = "Remove", AutoSize = true, LinkColor = Theme.Muted, LinkBehavior = LinkBehavior.HoverUnderline, Font = Theme.BodyStrong, BackColor = Theme.Surface };
        var add = _add;
        var remove = _remove;
        add.LinkClicked += async (_, _) => await AddFilesAsync();
        remove.LinkClicked += (_, _) =>
        {
            /* The list is fixed while serving: what you see is exactly what devices can fetch. */
            if (_server != null) return;
            foreach (var item in _files.SelectedItems.Cast<ListViewItem>().ToList()) { _shared.Remove((SharedFile)item.Tag!); _files.Items.Remove(item); }
            CountFiles();
        };
        filesHead.Controls.AddRange(new Control[] { _filesTitle, add, remove });
        filesHead.Resize += (_, _) =>
        {
            _filesTitle.Location = new Point(0, 8);
            remove.Location = new Point(filesHead.Width - remove.Width, 5);
            add.Location = new Point(remove.Left - add.Width - 8, 5);
        };
        _files.Dock = DockStyle.Fill;
        files.Controls.Add(_files);
        files.Controls.Add(filesHead);

        /* Right: who fetched what. */
        var log = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface, Padding = new Padding(12, 8, 12, 6) };
        var logHead = new Panel { Dock = DockStyle.Top, Height = LogicalToDeviceUnits(30), BackColor = Theme.Surface };
        var saveLog = new LinkLabel { Text = "Save log", AutoSize = true, LinkColor = Theme.AccentHover, LinkBehavior = LinkBehavior.HoverUnderline, Font = Theme.BodyStrong, BackColor = Theme.Surface };
        saveLog.LinkClicked += (_, _) => SaveLog();
        var fetches = Caption("FETCHES");
        logHead.Controls.AddRange(new Control[] { fetches, saveLog });
        logHead.Resize += (_, _) => { fetches.Location = new Point(0, 8); saveLog.Location = new Point(logHead.Width - saveLog.Width, 5); };
        _log.Dock = DockStyle.Fill;
        log.Controls.Add(_log);
        log.Controls.Add(logHead);

        Controls.Add(log);
        Controls.Add(files);
        Controls.Add(settings);

        _files.SelectedIndexChanged += (_, _) => ShowZtp();
        _adapter.SelectedIndexChanged += (_, _) => ShowZtp();
        _clock.Tick += async (_, _) =>
        {
            if (_server == null) return;
            if (!_server.Running) { await StopAsync("Stopped: time was up."); return; }
            ShowRunning();
        };
        _status.Text = "Devices on your network can fetch these files while it runs. Read-only.";
        VisibleChanged += (_, _) => { if (Visible) LoadAdapters(); };
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
    }

    private static Label Caption(string text) => new() { Text = text, AutoSize = true, Font = Theme.Tiny, ForeColor = Theme.Muted, BackColor = Theme.Surface };

    private void CountFiles() => _filesTitle.Text = $"SERVING {_shared.Count} FILE{(_shared.Count == 1 ? "" : "S")}";

    /// <summary>
    /// The adapters that are up now, read again whenever the panel is shown or the network changes (a lab cable
    /// plugged in later shows up). Nothing is picked for you while more than one could be meant: choose the lab one.
    /// </summary>
    private int _loadingAdapters;

    private async void LoadAdapters()
    {
        if (_server != null) return;
        /* Reading the adapters can take seconds (VPN clients, many virtual adapters): done off the window's thread. */
        var mine = Interlocked.Increment(ref _loadingAdapters);
        List<AdapterChoice> found;
        try
        {
            found = await Task.Run(() => NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(nic => nic.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => new AdapterChoice(nic.Name, a.Address, a.PrefixLength)))
                .ToList());
        }
        catch (NetworkInformationException) { return; }
        /* A newer read, a started server or a closed panel wins. */
        if (mine != _loadingAdapters || _server != null || IsDisposed) return;
        var previous = (_adapter.SelectedItem as AdapterChoice)?.Address;
        _adapter.Items.Clear();
        foreach (var c in found) _adapter.Items.Add(c);
        var keep = _adapter.Items.Cast<AdapterChoice>().ToList().FindIndex(c => c.Address.Equals(previous));
        if (keep >= 0) _adapter.SelectedIndex = keep;
        else if (_adapter.Items.Count == 1) _adapter.SelectedIndex = 0;
    }

    private sealed record AdapterChoice(string Name, IPAddress Address, int PrefixLength)
    {
        public override string ToString() => $"{Address}  ({Name})";

        /// <summary>This adapter's own network, e.g. 192.168.50.0/24: who "any device on this network" really is.</summary>
        public IPNetwork Subnet()
        {
            var bytes = Address.GetAddressBytes();
            for (var bit = PrefixLength; bit < 32; bit++) bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
            return new IPNetwork(new IPAddress(bytes), PrefixLength);
        }
    }

    private async Task AddFilesAsync()
    {
        if (_server != null) { _status.Text = "Stop the server to change the list."; return; }
        using var open = new OpenFileDialog { Multiselect = true, Title = "Files to serve" };
        if (open.ShowDialog(this) != DialogResult.OK) return;
        _status.Text = "Reading the files…";
        foreach (var path in open.FileNames)
        {
            if (_shared.Count >= FileServer.MaxFiles) break;
            try
            {
                var f = await Task.Run(() => SharedFile.From(path));
                if (!FileServer.SafeName(f.Name)) { _status.Text = $"{f.Name} can't be served: rename it first."; continue; }
                if (_shared.Any(s => s.Name.Equals(f.Name, StringComparison.OrdinalIgnoreCase))) { _status.Text = $"A file called {f.Name} is already in the list."; continue; }
                _shared.Add(f);
                _files.Items.Add(new ListViewItem(new[] { f.Name, TransferRow.Format(f.Size) }) { Tag = f, ToolTipText = "SHA-256 " + f.Sha256 });
                CountFiles();
                ShowZtp();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _status.Text = ex.Message; }
        }
        if (_status.Text == "Reading the files…") _status.Text = "Ready. Press Start.";
    }

    private void StartServer()
    {
        if (_adapter.SelectedItem is not AdapterChoice adapter)
        {
            _status.Text = _adapter.Items.Count == 0 ? "No network adapter is connected." : "Choose the adapter your lab devices are on.";
            return;
        }
        try
        {
            _server = FileServer.Start(_shared, new ServeOptions
            {
                Address = adapter.Address,
                Tftp = _tftp.Checked, TftpPort = (int)_tftpPort.Value,
                Http = _http.Checked, HttpPort = (int)_httpPort.Value,
                Duration = Durations[_duration.SelectedIndex].Length,
                /* Empty "Only from" means the adapter's own network, never the whole routed world beyond it. */
                AllowedClients = ServeOptions.ParseClients(_onlyFrom.Text) is { Count: > 0 } only ? only : new List<IPNetwork> { adapter.Subnet() },
            });
        }
        catch (ArgumentException ex) { _status.Text = ex.Message; return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _status.Text = "A file can't be opened for serving (another program may be writing it): " + ex.Message; return; }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        { _status.Text = "That port is already used by another program. Choose another port."; return; }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AccessDenied)
        { _status.Text = "Windows refused that port. Try a port above 1024, like 6969 for TFTP."; return; }
        catch (SocketException ex) { _status.Text = ex.Message; return; }
        _servingOn = adapter;
        _server.Fetched += f => { if (IsHandleCreated) BeginInvoke(() => AddLog(f)); };
        _start.Text = "Stop";
        _start.IconGlyph = Glyph.Stop;
        _start.Kind = PillKind.Danger;
        _start.Invalidate();
        foreach (var c in new Control[] { _adapter, _tftp, _tftpPort, _http, _httpPort, _duration, _onlyFrom, _add, _remove }) c.Enabled = false;
        _clock.Start();
        ShowRunning();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ShowRunning()
    {
        if (_server == null || _servingOn == null) return;
        var ip = _servingOn.Address;
        var ways = new List<string>();
        if (_server.TftpPort > 0) ways.Add(_server.TftpPort == 69 ? $"tftp://{ip}/<file>" : $"tftp://{ip}:{_server.TftpPort}/<file>");
        if (_server.HttpPort > 0) ways.Add($"http://{ip}:{_server.HttpPort}/<file>");
        var left = _server.StopsAt - DateTime.Now;
        _state.Set($"Running · {(int)left.TotalHours}h {left.Minutes:00}m left", Theme.Success, Theme.SuccessTint, null);
        var who = _onlyFrom.Text.Trim().Length > 0 ? $"Only {_onlyFrom.Text.Trim()}" : $"Devices on {_servingOn.Subnet()} only";
        _status.Text = $"{string.Join("   ", ways)}\n{who} · Windows Firewall may ask once to allow it.";
    }

    public async Task StopAsync(string message)
    {
        if (_busy) return;
        _busy = true;
        _start.Enabled = false;
        try { await StopCoreAsync(message); }
        finally
        {
            _busy = false;
            if (!IsDisposed) _start.Enabled = true;
        }
    }

    private async Task StopCoreAsync(string message)
    {
        _clock.Stop();
        var server = _server;
        _server = null;
        _servingOn = null;
        if (server != null) await server.DisposeAsync();
        if (IsDisposed) return;
        _start.Text = "Start";
        _start.IconGlyph = Glyph.Play;
        _start.Kind = PillKind.Primary;
        _start.Invalidate();
        _state.Set("Off", Theme.Muted, Theme.RowLine, null);
        foreach (var c in new Control[] { _adapter, _tftp, _tftpPort, _http, _httpPort, _duration, _onlyFrom, _add, _remove }) c.Enabled = true;
        _status.Text = message;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private SharedFile? SelectedFile() =>
        _files.SelectedItems.Count > 0 ? _files.SelectedItems[0].Tag as SharedFile : _shared.FirstOrDefault();

    /// <summary>Options 66 and 67 for the chosen file: HTTP when only HTTP is on, else TFTP.</summary>
    private string? Ztp()
    {
        if (SelectedFile() is not { } f) { _status.Text = "Add a file first."; return null; }
        if (_adapter.SelectedItem is not AdapterChoice a) { _status.Text = "Choose the adapter to serve on first."; return null; }
        var http = _http.Checked && !_tftp.Checked;
        try { return ZtpHints.DhcpdLines(a.Address, f.Name, http, (int)_httpPort.Value); }
        catch (ArgumentException ex) { _status.Text = ex.Message; return null; }
    }

    private void ShowZtp()
    {
        if (_server != null || SelectedFile() is not { } f || _adapter.SelectedItem is not AdapterChoice a) return;
        var http = _http.Checked && !_tftp.Checked;
        _status.Text = $"DHCP 66: {ZtpHints.Option66(a.Address)} · 67: {ZtpHints.Option67(a.Address, f.Name, http, (int)_httpPort.Value)}";
    }

    private void SaveLog()
    {
        if (_fetches.Count == 0) { _status.Text = "No fetches yet."; return; }
        using var save = new SaveFileDialog { FileName = $"lab server {DateTime.Now:yyyy-MM-dd HHmm}.csv", Filter = "CSV (*.csv)|*.csv" };
        if (save.ShowDialog(this) != DialogResult.OK) return;
        var sb = new System.Text.StringBuilder("time,client,protocol,file,bytes,complete,sha256,problem\n");
        foreach (var f in _fetches)
            sb.AppendLine(string.Join(",", new[] { f.Time.ToString("s"), f.Client, f.Protocol, f.Name, f.Bytes.ToString(), f.Complete ? "yes" : "no", f.Sha256, f.Problem ?? "" }
                .Select(DeliveryReport.Cell)));
        try { File.WriteAllText(save.FileName, sb.ToString()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _status.Text = ex.Message; }
    }

    private void AddLog(ServedFetch f)
    {
        if (IsDisposed) return;
        _fetches.Add(f);
        if (_fetches.Count > 5000) _fetches.RemoveAt(0);
        var result = f.Problem ?? (f.Complete ? "Sent in full" : "Stopped early");
        var item = new ListViewItem(new[] { f.Time.ToString("HH:mm:ss"), f.Client, f.Protocol, f.Name, TransferRow.Format(f.Bytes), result })
        {
            ToolTipText = f.Sha256.Length > 0 ? "SHA-256 " + f.Sha256 : "",
            ForeColor = f.Problem != null ? Theme.Failure : f.Complete ? Theme.Text : Theme.Muted,
        };
        _log.Items.Insert(0, item);
        while (_log.Items.Count > 1000) _log.Items.RemoveAt(_log.Items.Count - 1);
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(LoadAdapters));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            _clock.Dispose();
            _tips.Dispose();
            /* Closing VeraXfer stops serving: never left listening in the background. */
            var server = _server;
            _server = null;
            if (server != null) _ = server.DisposeAsync().AsTask();
        }
        base.Dispose(disposing);
    }
}
