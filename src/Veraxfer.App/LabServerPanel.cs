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
        var settings = new Panel { Dock = DockStyle.Left, Width = 440, BackColor = Theme.Surface, Padding = new Padding(14, 10, 14, 8) };
        settings.Paint += (_, e) => { using var p = new Pen(Theme.Border); e.Graphics.DrawLine(p, settings.Width - 1, 0, settings.Width - 1, settings.Height); };
        var copyDhcp = new PillButton { Text = "Copy DHCP lines", Height = 30, IconGlyph = Glyph.Copy, BackColor = Theme.Surface };
        copyDhcp.Width = copyDhcp.PreferredWidthFor();
        _tips.SetToolTip(copyDhcp, "Options 66 and 67 for the selected file, for zero-touch provisioning.");
        copyDhcp.Click += (_, _) => { if (Ztp() is { } lines && Ui.TrySetClipboard(lines)) _status.Text = "DHCP lines copied."; };
        _start.Click += async (_, _) => { if (_server == null) StartServer(); else await StopAsync("Stopped."); };
        foreach (var c in new Control[] { _tftp, _http }) c.BackColor = Theme.Surface;
        var serveOn = Caption("SERVE ON");
        var protocol = Caption("PROTOCOL");
        var stops = Caption("STOPS AFTER");
        settings.Controls.AddRange(new Control[]
        {
            _state, _start, serveOn, _adapter, protocol, _tftp, _tftpPort, _http, _httpPort, stops, _duration, copyDhcp, _status,
        });
        settings.Resize += (_, _) =>
        {
            var w = settings.Width - 28;
            _state.Location = new Point(14, 14);
            _start.Location = new Point(14 + w - _start.Width, 8);
            Place(serveOn, 14, 52); _adapter.SetBounds(100, 48, w - 86, 28);
            Place(protocol, 14, 86); _tftp.Location = new Point(100, 83); _tftpPort.Location = new Point(158, 82);
            _http.Location = new Point(236, 83); _httpPort.Location = new Point(296, 82);
            Place(stops, 14, 120); _duration.Location = new Point(100, 116);
            copyDhcp.Location = new Point(14 + w - copyDhcp.Width, 115);
            _status.SetBounds(14, 150, w, 34);
        };

        /* Middle: the files it serves. */
        var files = new Panel { Dock = DockStyle.Left, Width = 300, BackColor = Theme.Surface, Padding = new Padding(12, 8, 12, 6) };
        files.Paint += (_, e) => { using var p = new Pen(Theme.Border); e.Graphics.DrawLine(p, files.Width - 1, 0, files.Width - 1, files.Height); };
        var filesHead = new Panel { Dock = DockStyle.Top, Height = 30, BackColor = Theme.Surface };
        var add = new LinkLabel { Text = "Add…", AutoSize = true, LinkColor = Theme.AccentHover, LinkBehavior = LinkBehavior.HoverUnderline, Font = Theme.BodyStrong, BackColor = Theme.Surface };
        var remove = new LinkLabel { Text = "Remove", AutoSize = true, LinkColor = Theme.Muted, LinkBehavior = LinkBehavior.HoverUnderline, Font = Theme.BodyStrong, BackColor = Theme.Surface };
        add.LinkClicked += async (_, _) => await AddFilesAsync();
        remove.LinkClicked += (_, _) =>
        {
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
        var logHead = new Panel { Dock = DockStyle.Top, Height = 30, BackColor = Theme.Surface };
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
    }

    private static Label Caption(string text) => new() { Text = text, AutoSize = true, Font = Theme.Tiny, ForeColor = Theme.Muted, BackColor = Theme.Surface };

    private static void Place(Control c, int x, int y) => c.Location = new Point(x, y);

    private void CountFiles() => _filesTitle.Text = $"SERVING {_shared.Count} FILE{(_shared.Count == 1 ? "" : "S")}";

    private void LoadAdapters()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
            foreach (var a in nic.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork))
                _adapter.Items.Add(new AdapterChoice(nic.Name, a.Address));
        if (_adapter.Items.Count > 0) _adapter.SelectedIndex = 0;
    }

    private sealed record AdapterChoice(string Name, IPAddress Address)
    {
        public override string ToString() => $"{Address}  ({Name})";
    }

    private async Task AddFilesAsync()
    {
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
        if (_status.Text == "Reading the files…") _status.Text = _server == null ? "Ready. Press Start." : "Added. Devices can fetch it now.";
    }

    private void StartServer()
    {
        if (_adapter.SelectedItem is not AdapterChoice adapter) { _status.Text = "No network adapter is connected."; return; }
        try
        {
            _server = FileServer.Start(_shared, new ServeOptions
            {
                Address = adapter.Address,
                Tftp = _tftp.Checked, TftpPort = (int)_tftpPort.Value,
                Http = _http.Checked, HttpPort = (int)_httpPort.Value,
                Duration = Durations[_duration.SelectedIndex].Length,
            });
        }
        catch (ArgumentException ex) { _status.Text = ex.Message; return; }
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
        foreach (var c in new Control[] { _adapter, _tftp, _tftpPort, _http, _httpPort, _duration }) c.Enabled = false;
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
        _status.Text = $"{string.Join("   ", ways)}\nWindows Firewall may ask once to allow it.";
    }

    public async Task StopAsync(string message)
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
        foreach (var c in new Control[] { _adapter, _tftp, _tftpPort, _http, _httpPort, _duration }) c.Enabled = true;
        _status.Text = message;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private SharedFile? SelectedFile() =>
        _files.SelectedItems.Count > 0 ? _files.SelectedItems[0].Tag as SharedFile : _shared.FirstOrDefault();

    /// <summary>Options 66 and 67 for the chosen file: HTTP when only HTTP is on, else TFTP.</summary>
    private string? Ztp()
    {
        if (SelectedFile() is not { } f || _adapter.SelectedItem is not AdapterChoice a) { _status.Text = "Add a file first."; return null; }
        var http = _http.Checked && !_tftp.Checked;
        return ZtpHints.DhcpdLines(a.Address, f.Name, http, (int)_httpPort.Value);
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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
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
