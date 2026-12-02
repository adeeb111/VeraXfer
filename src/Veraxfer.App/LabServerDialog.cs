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
/// adapter; stops by itself, or when this window closes. Read-only; every fetch is listed with its SHA-256.
/// </summary>
internal sealed class LabServerDialog : Form
{
    private readonly ListView _files = Ui.List(("File", 260), ("Size", 100), ("SHA-256", 300));
    private readonly ListView _log = Ui.List(("Time", 80), ("From", 120), ("How", 60), ("File", 200), ("Sent", 100), ("Result", 140));
    private readonly ComboBox _adapter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
    private readonly CheckBox _tftp = new() { Text = "TFTP", Checked = true, AutoSize = true, Margin = new Padding(0, 6, 4, 0) };
    private readonly NumericUpDown _tftpPort = new() { Minimum = 1, Maximum = 65535, Value = 69, Width = 80 };
    private readonly CheckBox _http = new() { Text = "HTTP", Checked = true, AutoSize = true, Margin = new Padding(12, 6, 4, 0) };
    private readonly NumericUpDown _httpPort = new() { Minimum = 1, Maximum = 65535, Value = 8080, Width = 80 };
    private readonly ComboBox _duration = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
    private readonly Button _start = Ui.Button("Start", primary: true, width: 110, icon: Glyph.Play);
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Top, Height = 44, ForeColor = Theme.Muted, BackColor = Theme.Surface };
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 1000 };
    private readonly List<SharedFile> _shared = new();
    private readonly List<ServedFetch> _fetches = new();
    private readonly Label _ztp = new() { AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(12, 7, 8, 0) };
    private FileServer? _server;

    private static readonly (string Label, TimeSpan Length)[] Durations =
    {
        ("15 minutes", TimeSpan.FromMinutes(15)), ("1 hour", TimeSpan.FromHours(1)), ("4 hours", TimeSpan.FromHours(4)), ("8 hours", TimeSpan.FromHours(8)),
    };

    public LabServerDialog()
    {
        Text = "Lab server";
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(820, 600);
        MinimizeBox = true;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Surface);

        _log.ShowItemToolTips = true;
        foreach (var (label, _) in Durations) _duration.Items.Add(label);
        _duration.SelectedIndex = 1;
        LoadAdapters();

        var add = Ui.Button("Add files…", width: 120, icon: Glyph.Add);
        var remove = Ui.Button("Remove", width: 100, icon: Glyph.Delete);
        add.Click += async (_, _) => await AddFilesAsync();
        remove.Click += (_, _) =>
        {
            foreach (var item in _files.SelectedItems.Cast<ListViewItem>().ToList()) { _shared.Remove((SharedFile)item.Tag!); _files.Items.Remove(item); }
        };
        var copyDhcp = Ui.Button("Copy DHCP lines", width: 150, icon: Glyph.Copy);
        new ToolTip().SetToolTip(copyDhcp, "Options 66 and 67 for the selected file, for zero-touch provisioning.");
        copyDhcp.Click += (_, _) =>
        {
            if (Ztp() is { } lines) { Ui.TrySetClipboard(lines); _status.Text = "DHCP lines copied."; }
        };
        var saveLog = Ui.Button("Save log", width: 110);
        saveLog.Click += (_, _) => SaveLog();
        _files.SelectedIndexChanged += (_, _) => ShowZtp();
        _adapter.SelectedIndexChanged += (_, _) => ShowZtp();
        var fileRow = Row(add, remove, copyDhcp, saveLog, _ztp);

        var where = Row(new Label { Text = "Adapter", AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(0, 6, 6, 0) }, _adapter,
            new Label { Text = "Stops after", AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(12, 6, 6, 0) }, _duration);
        var how = Row(_tftp, _tftpPort, _http, _httpPort, _start);
        _start.Click += async (_, _) => { if (_server == null) StartServer(); else await StopAsync("Stopped."); };
        _clock.Tick += async (_, _) =>
        {
            if (_server == null) return;
            if (!_server.Running) { await StopAsync("Stopped: time was up."); return; }
            ShowRunning();
        };

        var filesCard = Ui.Card(_files);
        filesCard.Dock = DockStyle.Top;
        filesCard.Height = 170;
        var logCard = Ui.Card(_log);
        Controls.Add(logCard);
        Controls.Add(_status);
        Controls.Add(how);
        Controls.Add(where);
        Controls.Add(filesCard);
        Controls.Add(fileRow);
        Controls.Add(new Label
        {
            Dock = DockStyle.Top, Height = 40, ForeColor = Theme.Muted, BackColor = Theme.Surface,
            Text = "Devices on your network can fetch these files while it runs. Read-only. It stops by itself, or when you close this window.",
        });
        _status.Text = "Off.";
        FormClosing += async (_, _) => await StopAsync("Stopped.");
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(0, 6, 0, 6), BackColor = Theme.Surface };
        row.Controls.AddRange(controls);
        return row;
    }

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
                _files.Items.Add(new ListViewItem(new[] { f.Name, TransferRow.Format(f.Size), f.Sha256 }) { Tag = f });
                ShowZtp();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _status.Text = ex.Message; }
        }
        if (_server == null && _status.Text == "Reading the files…") _status.Text = "Off.";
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
        _server.Fetched += f => BeginInvoke(() => AddLog(f));
        _start.Text = "Stop";
        foreach (var c in new Control[] { _adapter, _tftp, _tftpPort, _http, _httpPort, _duration }) c.Enabled = false;
        _clock.Start();
        ShowRunning();
    }

    private void ShowRunning()
    {
        if (_server == null) return;
        var ip = ((AdapterChoice)_adapter.SelectedItem!).Address;
        var ways = new List<string>();
        if (_server.TftpPort > 0) ways.Add(_server.TftpPort == 69 ? $"tftp://{ip}/<file>" : $"tftp://{ip}:{_server.TftpPort}/<file>");
        if (_server.HttpPort > 0) ways.Add($"http://{ip}:{_server.HttpPort}/<file>");
        var left = _server.StopsAt - DateTime.Now;
        _status.Text = $"On · {string.Join("   ", ways)}\nStops in {(int)left.TotalHours}h {left.Minutes:00}m. Windows Firewall may ask once to allow it.";
    }

    private async Task StopAsync(string message)
    {
        _clock.Stop();
        var server = _server;
        _server = null;
        if (server != null) await server.DisposeAsync();
        if (IsDisposed) return;
        _start.Text = "Start";
        foreach (var c in new Control[] { _adapter, _tftp, _tftpPort, _http, _httpPort, _duration }) c.Enabled = true;
        _status.Text = message;
    }

    private SharedFile? SelectedFile() =>
        _files.SelectedItems.Count > 0 ? _files.SelectedItems[0].Tag as SharedFile : _shared.FirstOrDefault();

    /// <summary>Options 66 and 67 for the chosen file: HTTP when only HTTP is on, else TFTP.</summary>
    private string? Ztp()
    {
        if (SelectedFile() is not { } f || _adapter.SelectedItem is not AdapterChoice a) return null;
        var http = _http.Checked && !_tftp.Checked;
        return ZtpHints.DhcpdLines(a.Address, f.Name, http, (int)_httpPort.Value);
    }

    private void ShowZtp()
    {
        if (SelectedFile() is not { } f || _adapter.SelectedItem is not AdapterChoice a) { _ztp.Text = ""; return; }
        var http = _http.Checked && !_tftp.Checked;
        _ztp.Text = $"DHCP 66: {ZtpHints.Option66(a.Address)} · 67: {ZtpHints.Option67(a.Address, f.Name, http, (int)_httpPort.Value)}";
    }

    private void SaveLog()
    {
        if (_fetches.Count == 0) { _status.Text = "No fetches yet."; return; }
        using var save = new SaveFileDialog { FileName = $"lab server {DateTime.Now:yyyy-MM-dd HHmm}.csv", Filter = "CSV (*.csv)|*.csv" };
        if (save.ShowDialog(this) != DialogResult.OK) return;
        var sb = new System.Text.StringBuilder("time,client,protocol,file,bytes,complete,sha256,problem\n");
        foreach (var f in _fetches)
            sb.AppendLine(string.Join(",", new[] { f.Time.ToString("s"), f.Client, f.Protocol, f.Name, f.Bytes.ToString(), f.Complete ? "yes" : "no", f.Sha256, f.Problem ?? "" }
                .Select(Veraxfer.Engine.Delivery.DeliveryReport.Cell)));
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
            ForeColor = f.Complete ? Theme.Text : Theme.Muted,
        };
        _log.Items.Insert(0, item);
        while (_log.Items.Count > 1000) _log.Items.RemoveAt(_log.Items.Count - 1);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _clock.Dispose();
        base.Dispose(disposing);
    }
}
