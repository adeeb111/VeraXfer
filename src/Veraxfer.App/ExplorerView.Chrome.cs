using System.Drawing;
using System.Drawing.Drawing2D;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App;

/// <summary>
/// Explorer's frame: quick connect in the top bar (type an address, press Enter; change it and press Enter again to
/// switch), the server tabs, and the bottom panel with the queue, the lab server and a log of what happened.
/// </summary>
internal sealed partial class ExplorerView
{
    private readonly QuickConnectBar _quick;
    private readonly ComboBox _qcProtocol = new() { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, AccessibleName = "Protocol" };
    private readonly TextBox _qcUser = new() { AccessibleName = "User name" };
    private readonly TextBox _qcHost = new() { AccessibleName = "Server address", PlaceholderText = "IP or name" };
    private readonly TextBox _qcPort = new() { AccessibleName = "Port", Text = "22" };
    private readonly TextBox _qcPassword = new() { AccessibleName = "Password", UseSystemPasswordChar = true, PlaceholderText = "asked if empty" };
    private readonly PillButton _qcGo = new() { Kind = PillKind.Primary, Text = "Connect", Height = 34 };
    private readonly ToolTip _qcTips = new();

    private static readonly (string Label, DeliveryProtocol Protocol, int Port)[] QuickProtocols =
    {
        ("SFTP", DeliveryProtocol.Sftp, 22), ("SCP", DeliveryProtocol.Scp, 22), ("FTPS", DeliveryProtocol.Ftps, 21), ("FTP", DeliveryProtocol.Ftp, 21),
    };

    private QuickConnectBar BuildQuickConnect()
    {
        foreach (var (label, _, _) in QuickProtocols) _qcProtocol.Items.Add(label);
        _qcProtocol.SelectedIndex = 0;
        _qcProtocol.SelectedIndexChanged += (_, _) =>
        {
            /* A default port follows the protocol; a port you typed stays. */
            if (QuickProtocols.Any(q => q.Port.ToString() == _qcPort.Text.Trim()) || _qcPort.Text.Trim().Length == 0)
                _qcPort.Text = QuickProtocols[_qcProtocol.SelectedIndex].Port.ToString();
        };
        foreach (var box in new[] { _qcUser, _qcHost, _qcPort, _qcPassword })
            box.KeyDown += async (_, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;
                await QuickConnectAsync();
            };
        _qcPort.KeyPress += (_, e) => { if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar)) e.Handled = true; };
        _qcGo.Click += async (_, _) => await QuickConnectAsync();
        _qcTips.SetToolTip(_qcHost, "Change the address and press Enter to switch this tab to another server.");
        _qcTips.SetToolTip(_qcPassword, "Kept for this session only, never saved. Saved servers set to Remember fill it themselves.");

        var saved = new PillButton { Text = "Saved", IconGlyph = Glyph.Star, Height = 38, BackColor = Theme.Surface };
        saved.Width = saved.PreferredWidthFor();
        saved.Click += (_, _) => SavedMenu().Show(saved, new Point(0, saved.Height));
        var lab = new PillButton { Text = "Lab server", IconGlyph = Glyph.Server, Height = 38, BackColor = Theme.Surface };
        lab.Width = lab.PreferredWidthFor();
        lab.Click += (_, _) => ShowLab();
        _lab.StateChanged += (_, _) => { lab.IconGlyph = _lab.Running ? "" : Glyph.Server; lab.Invalidate(); };
        _qcTips.SetToolTip(lab, "Serve files to devices over TFTP or HTTP");

        return new QuickConnectBar(new (string, Control, int)[]
        {
            ("", _qcProtocol, 82), ("USER", _qcUser, 150), ("HOST", _qcHost, 0), ("PORT", _qcPort, 90), ("PASSWORD", _qcPassword, 190),
        }, _qcGo, new Control[] { saved, lab });
    }

    /// <summary>Saved servers to open in this tab, newest settings each time.</summary>
    private ContextMenuStrip SavedMenu()
    {
        var menu = new ContextMenuStrip();
        foreach (var p in _manager.Settings.Destinations.Where(d => QuickProtocols.Any(q => q.Protocol == d.Protocol) || d.Protocol is DeliveryProtocol.WebDav or DeliveryProtocol.Share or DeliveryProtocol.S3))
        {
            var item = new ToolStripMenuItem($"{p.Name}    {p.Username}@{p.Host}");
            item.Click += async (_, _) => { FillQuickConnect(p); await ConnectAsync(p); };
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new ToolStripMenuItem("No saved servers yet: add them under Servers") { Enabled = false });
        return menu;
    }

    /// <summary>Shows a server's address in quick connect (never its password).</summary>
    private void FillQuickConnect(DestinationProfile? p)
    {
        _qcPassword.Clear();
        if (p == null) return;
        var i = Array.FindIndex(QuickProtocols, q => q.Protocol == p.Protocol);
        if (i >= 0) _qcProtocol.SelectedIndex = i;
        _qcUser.Text = p.Username;
        _qcHost.Text = p.Host;
        _qcPort.Text = p.Port.ToString();
    }

    /// <summary>
    /// Connects this tab to what is typed. A saved server with the same address and user is used as it is (its folder,
    /// checks and Remember choice); anything else is a one-off server for this session. The typed password is handed to
    /// this session's memory and the box is cleared; it is never written anywhere.
    /// </summary>
    private async Task QuickConnectAsync()
    {
        var host = _qcHost.Text.Trim();
        var user = _qcUser.Text.Trim();
        if (host.Length == 0) { _status.Text = "Type the server's IP or name."; _qcHost.Focus(); return; }
        if (host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || host.Contains('/'))
        { _status.Text = "That isn't a server address: use an IP or a name, like 10.0.0.25 or lab-pe1."; return; }
        var (_, protocol, defaultPort) = QuickProtocols[Math.Max(0, _qcProtocol.SelectedIndex)];
        var port = int.TryParse(_qcPort.Text.Trim(), out var n) && n is > 0 and < 65536 ? n : defaultPort;
        _qcPort.Text = port.ToString();

        var profile = _manager.Settings.Destinations.FirstOrDefault(d => d.Protocol == protocol && d.Port == port
            && string.Equals(d.Host, host, StringComparison.OrdinalIgnoreCase) && string.Equals(d.Username, user, StringComparison.Ordinal));
        if (profile == null)
        {
            profile = new DestinationProfile
            {
                Name = user.Length > 0 ? $"{user}@{host}" : host,
                Protocol = protocol, Host = host, Port = port, Username = user, RemoteFolder = "/",
            };
            if (protocol == DeliveryProtocol.Ftp)
            {
                if (MessageBox.Show(this, "Plain FTP sends the password and the files unencrypted. Connect anyway?", "Plain FTP",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                profile.PlainFtpAccepted = true;
            }
        }
        if (_qcPassword.Text.Length > 0)
        {
            /* Session memory only: the broker writes to disk only for servers set to Remember. */
            _manager.Secrets.Set(profile.SecretKey, _qcPassword.Text);
            _qcPassword.Clear();
        }
        await ConnectAsync(profile);
    }

    // ---- bottom panel: Queue · Lab server · Log ------------------------------------------------

    private const int DockOpenHeight = 236, DockClosedHeight = 42;
    private readonly Panel _dock = new() { Dock = DockStyle.Bottom, Height = DockOpenHeight, BackColor = Theme.Background, Padding = new Padding(0, 0, 0, 2) };
    private readonly Panel _dockBody = new() { Dock = DockStyle.Fill, BackColor = Theme.Surface, Padding = new Padding(0, 0, 0, 0) };
    private readonly ListBox _logList = new() { BorderStyle = BorderStyle.None, Dock = DockStyle.Fill, Font = Theme.Small, IntegralHeight = false, BackColor = Theme.Surface, ForeColor = Theme.Text };
    private TransferTable? _queue;
    private readonly List<PillButton> _dockTabs = new();
    private readonly Panel _dockHead = new() { Dock = DockStyle.Top, Height = 38, BackColor = Theme.Surface };
    private readonly PillButton _dockToggle = new() { Kind = PillKind.Ghost, Text = "Hide the bottom panel", IconGlyph = Glyph.ChevronDown, Height = 30, Compact = true, BackColor = Theme.Surface };
    private int _dockTab;
    private bool _dockOpen = true;

    private Panel BuildDock()
    {
        var card = new BorderPanel { Dock = DockStyle.Fill, Padding = new Padding(4) };
        var head = _dockHead;
        var line = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Theme.Border };
        var toggle = _dockToggle;
        toggle.Width = 30;
        toggle.Click += (_, _) => SetDockOpen(!_dockOpen, toggle);
        var names = new[] { "Queue", "Lab server", "Log" };
        for (var i = 0; i < names.Length; i++)
        {
            var index = i;
            var b = new PillButton { Kind = PillKind.Ghost, Text = names[i], Height = 30, BackColor = Theme.Surface };
            b.Width = b.PreferredWidthFor() - 6;
            b.Click += (_, _) => { ShowDockTab(index); if (!_dockOpen) SetDockOpen(true, toggle); };
            _dockTabs.Add(b);
            head.Controls.Add(b);
        }
        head.Controls.Add(toggle);
        _status.Dock = DockStyle.None;
        head.Controls.Add(_status);
        head.Resize += (_, _) => LayoutDockHead();

        _queue = new TransferTable(_manager)
        {
            Dock = DockStyle.Fill, EmptyTitle = "Nothing waiting",
            EmptyHint = "Uploads and downloads you start here, or in Transfers, show up in this list until they finish.",
        };
        _queue.ToggleRequested += (_, job) => { TransferActions.TogglePause(_manager, job); RenderQueue(); };
        _queue.OpenRequested += (_, job) => Handlers?.Inspect(job);
        _queue.MenuRequested += (_, m) =>
        {
            if (Handlers is { } h) TransferActions.Menu(this, _manager, m.Job, h with { Changed = () => { h.Changed(); RenderQueue(); } }).Show(_queue, m.At);
        };
        _lab.Dock = DockStyle.Fill;
        _lab.StateChanged += (_, _) => { _dockTabs[1].IconGlyph = _lab.Running ? "" : null; _dockTabs[1].Width = _dockTabs[1].PreferredWidthFor() - 6; head.PerformLayout(); _dockTabs[1].Invalidate(); };
        _status.TextChanged += (_, _) =>
        {
            if (_status.Text.Length == 0) return;
            _logList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}   {_status.Text}");
            while (_logList.Items.Count > 500) _logList.Items.RemoveAt(_logList.Items.Count - 1);
        };

        card.Controls.Add(_dockBody);
        card.Controls.Add(line);
        card.Controls.Add(head);
        _dock.Controls.Add(card);
        _manager.JobAdded += (_, _) => { if (IsHandleCreated) BeginInvoke(new Action(RenderQueue)); };
        _queueTimer.Tick += (_, _) => { if (Visible && _dockOpen && _dockTab == 0) RenderQueue(); };
        _queueTimer.Start();
        ShowDockTab(0);
        return _dock;
    }

    private readonly System.Windows.Forms.Timer _queueTimer = new() { Interval = 500 };

    /// <summary>Tabs sized to their words (counts change), the latest message after them, the fold button at the end.</summary>
    private void LayoutDockHead()
    {
        var x = 6;
        foreach (var b in _dockTabs)
        {
            b.Width = b.PreferredWidthFor() - 6;
            b.Location = new Point(x, 4);
            b.Invalidate();
            x = b.Right + 2;
        }
        _dockToggle.Location = new Point(_dockHead.Width - _dockToggle.Width - 6, 4);
        _status.SetBounds(x + 12, 0, Math.Max(0, _dockToggle.Left - x - 24), _dockHead.Height);
    }

    /// <summary>The transfers still to finish, nearest first: what Explorer has sent or fetched lands here too.</summary>
    private void RenderQueue()
    {
        if (_queue == null) return;
        var rows = _manager.Jobs.Where(j => !j.Removed && j.State is JobState.Queued or JobState.Running or JobState.Delivering or JobState.Paused)
            .OrderBy(j => j.State is JobState.Running or JobState.Delivering ? 0 : 1).ThenBy(j => j.Added).ToList();
        _queue.SetRows(rows, filtered: false);
        var text = rows.Count > 0 ? $"Queue {rows.Count}" : "Queue";
        if (_dockTabs[0].Text != text) { _dockTabs[0].Text = text; LayoutDockHead(); }
    }

    private void ShowDockTab(int index)
    {
        _dockTab = index;
        for (var i = 0; i < _dockTabs.Count; i++)
        {
            _dockTabs[i].Kind = i == index ? PillKind.Secondary : PillKind.Ghost;
            _dockTabs[i].Invalidate();
        }
        _dockBody.Controls.Clear();
        _dockBody.Controls.Add(index switch { 0 => _queue!, 1 => _lab, _ => _logList });
        if (index == 0) RenderQueue();
    }

    private void SetDockOpen(bool open, PillButton toggle)
    {
        _dockOpen = open;
        _dock.Height = open ? DockOpenHeight : DockClosedHeight;
        toggle.IconGlyph = open ? Glyph.ChevronDown : Glyph.ChevronUp;
        toggle.Text = open ? "Hide the bottom panel" : "Show the bottom panel";
        toggle.Invalidate();
    }

    /// <summary>Opens the bottom panel on the lab server.</summary>
    public void ShowLab()
    {
        ShowDockTab(1);
        if (!_dockOpen) SetDockOpen(true, _dockToggle);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _queueTimer.Dispose(); _qcTips.Dispose(); _filterTips.Dispose(); }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Quick connect as one field split into parts (protocol, user, host, port, password) and the Connect button at its end,
/// then extra buttons. The real text boxes sit inside, so typing, paste and screen readers are native; the frame lights
/// up while any part has focus.
/// </summary>
internal sealed class QuickConnectBar : Panel
{
    private readonly (string Caption, Control Box, int Width)[] _parts;
    private readonly PillButton _go;
    private readonly Control[] _extras;
    private readonly List<int> _dividers = new();
    private RectangleF _frame;

    public QuickConnectBar((string Caption, Control Box, int Width)[] parts, PillButton go, Control[] extras)
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Surface;
        _parts = parts;
        _go = go;
        _extras = extras;
        foreach (var (_, box, _) in parts)
        {
            if (box is TextBox t) { t.BorderStyle = BorderStyle.None; t.Font = Theme.BodyStrong; }
            box.BackColor = Theme.Surface;
            box.ForeColor = Theme.Text;
            box.GotFocus += (_, _) => Invalidate();
            box.LostFocus += (_, _) => Invalidate();
            Controls.Add(box);
        }
        Controls.Add(go);
        Controls.AddRange(extras);
        AccessibleRole = AccessibleRole.Grouping;
        AccessibleName = "Quick connect";
    }

    private const int GoW = 104, MinHost = 140;
    private float _scale = 1f;

    private int PartWidth(int width, int flex) => width > 0 ? (int)(width * _scale) : flex;

    /// <summary>
    /// Narrow windows: the extra buttons fold to icons first, then user, port and password shrink (never below 60%),
    /// so the address always has room and nothing overlaps.
    /// </summary>
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        foreach (var c in _extras.OfType<PillButton>()) c.Compact = Width < 1000;
        foreach (var c in _extras.OfType<PillButton>()) if (!c.Compact) c.Width = c.PreferredWidthFor();
        var extrasW = _extras.Sum(c => c.Width + 8);
        _frame = new RectangleF(1, 2, Math.Max(200, Width - extrasW - 4), Height - 4);
        var x = (int)_frame.Right;
        foreach (var c in _extras) { c.Location = new Point(x + 8, (Height - c.Height) / 2); x = c.Right; }

        _go.SetBounds((int)_frame.Right - GoW - 3, (int)_frame.Top + 3, GoW, (int)_frame.Height - 6);
        var fixedW = _parts.Where(p => p.Width > 0).Sum(p => p.Width);
        _scale = Math.Clamp(((int)_frame.Width - GoW - 8 - MinHost) / (float)fixedW, 0.6f, 1f);
        var flex = Math.Max(90, (int)_frame.Width - _parts.Where(p => p.Width > 0).Sum(p => PartWidth(p.Width, 0)) - GoW - 8);
        var px = (int)_frame.Left;
        _dividers.Clear();
        _captionX.Clear();
        foreach (var (caption, box, width) in _parts)
        {
            var w = PartWidth(width, flex);
            var capW = caption.Length > 0 ? TextRenderer.MeasureText(caption, Theme.Tiny).Width + 6 : 0;
            var boxH = box is ComboBox ? box.Height : box.PreferredSize.Height;
            _captionX.Add(px + 10);
            box.SetBounds(px + 10 + capW, (Height - boxH) / 2, Math.Max(20, w - 20 - capW), boxH);
            px += w;
            _dividers.Add(px);
        }
        Invalidate();
    }

    private readonly List<int> _captionX = new();

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var focused = _parts.Any(p => p.Box.ContainsFocus);
        using (var path = Theme.Rounded(_frame, 10))
        {
            if (focused)
            {
                using var halo = Theme.Rounded(new RectangleF(_frame.X - 1, _frame.Y - 1, _frame.Width + 2, _frame.Height + 2), 11);
                using var hp = new Pen(Color.FromArgb(70, Theme.Accent), 3f);
                g.DrawPath(hp, halo);
            }
            using var p = new Pen(focused ? Theme.Accent : Color.FromArgb(201, 203, 251), 1.2f);
            g.DrawPath(p, path);
        }
        using (var div = new Pen(Theme.Border))
            foreach (var x in _dividers.Take(_dividers.Count - 1)) g.DrawLine(div, x, _frame.Top + 8, x, _frame.Bottom - 8);
        for (var i = 0; i < _parts.Length && i < _captionX.Count; i++)
            if (_parts[i].Caption.Length > 0)
                TextRenderer.DrawText(g, _parts[i].Caption, Theme.Tiny, new Rectangle(_captionX[i], 0, 80, Height), Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }
}

/// <summary>Open servers as tabs: a dot (green when connected), the name, its address, and a close cross. Middle-click closes too.</summary>
internal sealed class ServerTabStrip : Control
{
    private List<(string Name, string Host, bool Connected)> _tabs = new();
    private int _selected;
    private readonly List<(RectangleF Tab, RectangleF Close)> _areas = new();
    private RectangleF _add;
    private int _hover = -1;
    private bool _hoverClose, _hoverAdd;

    public string Info { get => _info; set { if (_info == value) return; _info = value; Invalidate(); } }
    private string _info = "";
    public event EventHandler<int>? TabClicked;
    public event EventHandler<int>? CloseClicked;
    public event EventHandler? NewClicked;

    public ServerTabStrip()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Height = 40;
        BackColor = Theme.Background;
        AccessibleRole = AccessibleRole.PageTabList;
        AccessibleName = "Open servers";
    }

    public void SetTabs(List<(string Name, string Host, bool Connected)> tabs, int selected)
    {
        _tabs = tabs;
        _selected = selected;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        _areas.Clear();
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        var x = 0f;
        for (var i = 0; i < _tabs.Count; i++)
        {
            var (name, host, connected) = _tabs[i];
            var nameW = Math.Min(160, TextRenderer.MeasureText(name, Theme.BodyStrong).Width);
            var hostW = host.Length > 0 && host != name ? Math.Min(130, TextRenderer.MeasureText(host, Theme.Small).Width + 6) : 0;
            var w = 14 + 12 + nameW + hostW + 30;
            var tab = new RectangleF(x, 6, w, 32);
            var on = i == _selected;
            if (on || _hover == i)
            {
                using var path = Theme.Rounded(tab, 8);
                using var b = new SolidBrush(on ? Theme.Surface : Color.FromArgb(232, 235, 244));
                g.FillPath(b, path);
                if (on) { using var p = new Pen(Theme.Border); g.DrawPath(p, path); }
            }
            using (var dot = new SolidBrush(connected ? Color.FromArgb(34, 197, 94) : Color.FromArgb(148, 163, 184)))
                g.FillEllipse(dot, x + 12, tab.Y + 13, 7, 7);
            TextRenderer.DrawText(g, name, Theme.BodyStrong, new Rectangle((int)x + 25, (int)tab.Y, nameW + 2, 32), on ? Theme.Text : Color.FromArgb(51, 65, 85), flags);
            if (hostW > 0)
                TextRenderer.DrawText(g, host, Theme.Small, new Rectangle((int)x + 27 + nameW, (int)tab.Y, hostW, 32), Theme.Muted, flags);
            var close = new RectangleF(tab.Right - 26, tab.Y + 6, 20, 20);
            if (_hover == i && _hoverClose)
            {
                using var path = Theme.Rounded(close, 5);
                using var b = new SolidBrush(Theme.CellEmpty);
                g.FillPath(b, path);
            }
            TextRenderer.DrawText(g, Glyph.Cancel, Theme.IconSmall, Rectangle.Round(close), Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            _areas.Add((tab, close));
            x += w + 4;
        }
        _add = new RectangleF(x + 2, 9, 26, 26);
        if (_hoverAdd)
        {
            using var path = Theme.Rounded(_add, 7);
            using var b = new SolidBrush(Color.FromArgb(232, 235, 244));
            g.FillPath(b, path);
        }
        TextRenderer.DrawText(g, Glyph.Add, Theme.IconSmall, Rectangle.Round(_add), Theme.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        if (_info.Length > 0)
        {
            var left = (int)_add.Right + 16;
            TextRenderer.DrawText(g, _info, Theme.Small, new Rectangle(left, 6, Math.Max(0, Width - left - 4), 32), Theme.Muted, flags | TextFormatFlags.Right);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hover = _areas.FindIndex(a => a.Tab.Contains(e.Location));
        var close = hover >= 0 && _areas[hover].Close.Contains(e.Location);
        var add = _add.Contains(e.Location);
        Cursor = hover >= 0 || add ? Cursors.Hand : Cursors.Default;
        if (hover != _hover || close != _hoverClose || add != _hoverAdd) { _hover = hover; _hoverClose = close; _hoverAdd = add; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1; _hoverClose = _hoverAdd = false;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_add.Contains(e.Location) && e.Button == MouseButtons.Left) { NewClicked?.Invoke(this, EventArgs.Empty); return; }
        var i = _areas.FindIndex(a => a.Tab.Contains(e.Location));
        if (i < 0) return;
        if (e.Button == MouseButtons.Middle || (e.Button == MouseButtons.Left && _areas[i].Close.Contains(e.Location))) CloseClicked?.Invoke(this, i);
        else if (e.Button == MouseButtons.Left) TabClicked?.Invoke(this, i);
    }
}
