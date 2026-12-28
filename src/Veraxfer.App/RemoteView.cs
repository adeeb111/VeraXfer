using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Remote;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>
/// Remote control, both ways. Your other PCs: one window with all of them live, to type, paste and send files. This PC:
/// off every time VeraXfer opens; you turn it on for a limited time, allow each PC yourself, and a bar stays on screen
/// while somebody is connected.
/// </summary>
internal sealed class RemoteView : Panel
{
    private static readonly (string Label, int Minutes)[] Lengths = { ("30 minutes", 30), ("2 hours", 120), ("8 hours", 480) };

    private readonly JobManager _manager;
    private readonly RemoteLink _link = new();
    private readonly RemoteLink _desk;
    private readonly RemoteTransfers _transfers;
    private static readonly string Dropped = Path.Combine(AppPaths.Root, "dropped");
    private readonly Button _open = Ui.Button("Control other PCs", primary: true, width: 180, icon: Glyph.Remote);
    private readonly Label _deskNote = Ui.Note("");
    private bool _opening;
    private readonly StatusPill _state = new() { BackColor = Theme.Background, Margin = new Padding(0, 8, 12, 0) };
    private readonly ComboBox _length = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120, AccessibleName = "Turns off after", Margin = new Padding(0, 6, 8, 0) };
    private readonly Button _switch = Ui.Button("Turn on", width: 120, icon: Glyph.Play);
    private readonly Label _note = Ui.Note("");
    private readonly TextField _address = new() { ReadOnly = true, Width = 420, BorderStyle = BorderStyle.FixedSingle, Font = Theme.Mono, BackColor = Theme.Surface, AccessibleName = "Name and addresses of this PC", Margin = new Padding(0, 6, 8, 0) };
    private readonly Button _copy = Ui.Button("Copy", width: 90, icon: Glyph.Copy);
    private readonly FlowLayoutPanel _addressRow = Ui.Row();
    private readonly ComboBox _network = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240, AccessibleName = "Network to let PCs in from", Margin = new Padding(0, 6, 8, 0) };
    private readonly CheckBox _control = new() { Text = "Let PCs use what you allowed (off: they can only look)", Checked = true, AutoSize = true, Margin = new Padding(0, 6, 0, 8) };
    private readonly ListView _devices = Ui.List(("PC", 200), ("May use", 340), ("Last connected", 150));
    private readonly Button _back = Ui.Button("Let back in", width: 130, icon: Glyph.Check);
    private readonly Action _enable;
    private RemoteBar? _bar;
    private RemoteViewer? _shown;
    private RemoteAskForm? _ask;

    /// <summary>On or off, or somebody came or left: the status bar follows.</summary>
    public event EventHandler? StateChanged;
    public bool On => _link.On || _link.Starting;

    public string? Summary => !_link.On ? null : _link.Viewer is { } v ? $"Remote control · {v.Name} connected" : $"Remote control on until {_link.Until:HH:mm}";

    /// <summary>A PC, or a server behind one, to open in Explorer.</summary>
    public event EventHandler<Veraxfer.Engine.Delivery.DestinationProfile>? BrowseRequested;

    /// <param name="desk">The link to the window for your other PCs. Transfers use it too, so it may start without the window.</param>
    public RemoteView(JobManager manager, RemoteLink desk)
    {
        _manager = manager;
        _desk = desk;
        _ = Handle;
        _transfers = new RemoteTransfers(manager, desk, Dropped)
        {
            OnWindow = OnWindow,
            Pick = PickHere,
            Copied = () => Clipboard.ContainsFileDropList() ? Clipboard.GetFileDropList().OfType<string>().ToList() : Array.Empty<string>(),
            Browse = p => BrowseRequested?.Invoke(this, p),
        };
        _transfers.Said += (_, words) => OnWindow(() => _deskNote.Text = words);
        _open.Click += (_, _) => OpenDesk();
        BackColor = Theme.Background;
        foreach (var (label, _) in Lengths) _length.Items.Add(label);
        _length.SelectedIndex = 0;
        FillNetworks();
        _network.DropDown += (_, _) => FillNetworks();
        _switch.Click += (_, _) => { if (On) _link.Stop(); else TurnOn(); };
        _copy.Click += (_, _) => _note.Text = Ui.TrySetClipboard(_address.Text) ? "Address copied." : Ui.ClipboardBusy;
        _control.CheckedChanged += (_, _) => _link.AllowControl(_control.Checked);

        var forget = Ui.Button("Forget PC", width: 130, icon: Glyph.Delete);
        forget.Click += (_, _) =>
        {
            if (_devices.SelectedItems.Count == 0 || _devices.SelectedItems[0].Tag is not RemoteDevice d) { _note.Text = "Choose a PC in the list first."; return; }
            if (MessageBox.Show(this, $"Forget {d.Name}? It can't connect until you allow it here again.", "Forget PC",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            _link.Forget(d.Id);
        };
        var change = Ui.Button("What it may use", width: 150, icon: Glyph.Eye);
        change.Click += (_, _) =>
        {
            if (_devices.SelectedItems.Count == 0 || _devices.SelectedItems[0].Tag is not RemoteDevice d) { _note.Text = "Choose a PC in the list first."; return; }
            using var f = new RemoteRightsForm(d);
            if (f.ShowDialog(this) == DialogResult.OK) _link.Change(d.Id, f.May);
        };
        _back.Click += (_, _) =>
        {
            /* With one stopped PC there is nothing to choose. */
            var stopped = _link.Devices.Where(d => d.Stopped).ToList();
            var chosen = _devices.SelectedItems.Count > 0 ? _devices.SelectedItems[0].Tag as RemoteDevice : null;
            if ((chosen is { Stopped: true } ? chosen : stopped.Count == 1 ? stopped[0] : null) is not { } d) { _note.Text = "Choose the stopped PC in the list first."; return; }
            _link.LetBack(d.Id);
        };
        _enable = Ui.OnSelection(_devices, change, forget);
        var first = Ui.Row();
        first.Controls.AddRange(new Control[] { _state, new Label { Text = "Off after", AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(0, 10, 6, 0) }, _length, new Label { Text = "On", AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(0, 10, 6, 0) }, _network, _switch });
        _addressRow.Controls.AddRange(new Control[] { _address, _copy });
        var buttons = Ui.Row();
        buttons.Controls.AddRange(new Control[] { _back, change, forget });

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        top.Controls.Add(Ui.Heading("Your other PCs"));
        top.Controls.Add(Ui.Note("All of them live in one window, with the routers and switches behind them. Type, paste, and send anything: files, folders, captures, images."));
        top.Controls.Add(_open);
        top.Controls.Add(_deskNote);
        top.Controls.Add(Ui.Heading("This PC"));
        top.Controls.Add(Ui.Note("Let another PC see and use this one. You allow each PC here first. Both have VeraXfer, on the same network or VPN."));
        top.Controls.Add(first);
        top.Controls.Add(_addressRow);
        top.Controls.Add(_control);
        top.Controls.Add(_note);
        top.Controls.Add(buttons);
        Controls.Add(Ui.Card(_devices));
        Controls.Add(top);

        _desk.Changed += (_, _) => OnWindow(ShowDesk);
        _link.Changed += (_, _) => OnWindow(ShowState);
        _link.Asked += (_, a) => OnWindow(() => AskAbout(a));
        _link.AskEnded += (_, id) => OnWindow(() => { if (_ask?.AskId == id) CloseAsk(); });
        ShowState();
    }

    private void OnWindow(Action act)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        try { BeginInvoke(act); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
    }

    private void TurnOn()
    {
        /* The link answers through this window, so the window has to exist. */
        _ = Handle;
        _control.Checked = true;
        _link.StartHere(Program, Path.Combine(AppPaths.Root, "remote-devices.json"), Lengths[_length.SelectedIndex].Minutes, _manager.Settings.DefaultFolder, (_network.SelectedItem as RemoteNetwork)?.Address ?? "all");
    }

    private void FillNetworks()
    {
        var was = (_network.SelectedItem as RemoteNetwork)?.Address;
        var all = RemoteLink.Networks();
        _network.Items.Clear();
        foreach (var n in all) _network.Items.Add(n);
        /* The one with the way out; all of them only when you choose so. */
        _network.SelectedIndex = Math.Max(0, all.ToList().FindIndex(n => n.Address == was));
    }

    private static string Program => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "VeraXfer.exe");

    private void OpenDesk()
    {
        _ = Handle;
        _opening = true;
        if (_desk.On) ShowDesk();
        else StartDesk(_desk);
    }

    public static void StartDesk(RemoteLink desk) => desk.StartDesk(Program, Path.Combine(AppPaths.Root, "remote-pcs.bin"), Dropped);

    public void TidyAtStart() => _transfers.TidyAtStart();

    /// <summary>Asked for in the other window, so the question has to come up in front of that one.</summary>
    private static IReadOnlyList<string> PickHere(bool folder)
    {
        using var front = new Form { TopMost = true, ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.CenterScreen, Size = new Size(1, 1), Opacity = 0 };
        front.Show();
        front.Activate();
        if (folder)
        {
            using var pick = new FolderBrowserDialog { UseDescriptionForTitle = true, Description = "Send this folder" };
            return pick.ShowDialog(front) == DialogResult.OK ? new[] { pick.SelectedPath } : Array.Empty<string>();
        }
        using var open = new OpenFileDialog { Multiselect = true, Title = "Send files" };
        return open.ShowDialog(front) == DialogResult.OK ? open.FileNames : Array.Empty<string>();
    }

    private void ShowDesk()
    {
        _deskNote.Text = _desk.Starting ? "Opening…" : _desk.Why;
        if (!_desk.On || !_opening) return;
        _opening = false;
        try
        {
            /* Edge without tabs or an address bar looks like a window of its own; any other browser works too. */
            var edge = new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles }
                .Select(f => Path.Combine(Environment.GetFolderPath(f), "Microsoft", "Edge", "Application", "msedge.exe")).FirstOrDefault(File.Exists);
            using var p = edge != null
                ? System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(edge, new[] { "--app=" + _desk.Address }) { UseShellExecute = false })
                : System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_desk.Address) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception ex) { _deskNote.Text = "The window couldn't be opened: " + ex.Message; }
    }

    private void ShowState()
    {
        var viewer = _link.Viewer;
        if (_link.On) _state.Set(viewer != null ? "Connected" : "On", Theme.Success, Theme.SuccessTint, null);
        else if (_link.Starting) _state.Set("Starting", Theme.Warning, Theme.WarningTint, null);
        else _state.Set("Off", Theme.Muted, Theme.CellEmpty, null);
        _switch.Text = On ? "Turn off" : "Turn on";
        ((PillButton)_switch).IconGlyph = On ? Glyph.Stop : Glyph.Play;
        _length.Enabled = _network.Enabled = !On;
        _addressRow.Visible = _control.Visible = _link.On;
        _address.Text = _link.Address;
        _note.Text = _link.On ? viewer != null ? $"{viewer.Name} is connected. Off at {_link.Until:HH:mm}.{(_link.LastFile.Length > 0 ? " Received " + _link.LastFile + "." : "")}" : _link.Devices.FirstOrDefault(d => d.Stopped) is { } kept ? $"{kept.Name} was stopped and can't connect until you press \"Let back in\". Off at {_link.Until:HH:mm}."
                : $"On your other PC choose \"Control other PCs\" and add this one. If Windows asks about the network, allow it. Off at {_link.Until:HH:mm}."
            : _link.Starting ? "Starting…" : _link.Why;

        var chosen = _devices.SelectedItems.Count > 0 ? (_devices.SelectedItems[0].Tag as RemoteDevice)?.Id : null;
        _devices.BeginUpdate();
        _devices.Items.Clear();
        foreach (var d in _link.Devices) _devices.Items.Add(new ListViewItem(new[] { d.Name, d.Stopped ? "Stopped by you, can't connect" : d.May.InWords, d.LastSeen.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.CurrentCulture) }) { Tag = d, Selected = d.Id == chosen });
        _devices.EndUpdate();
        _enable();
        _back.Visible = _link.On && _link.Devices.Any(d => d.Stopped);

        if (_bar != null && viewer != _shown) { _bar.Close(); _bar.Dispose(); _bar = null; }
        _shown = viewer;
        if (viewer != null && _bar == null)
        {
            _bar = new RemoteBar(viewer);
            _bar.StopClicked += (_, _) => _link.Disconnect();
            _bar.Show();
        }
        if (!_link.On) CloseAsk();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void AskAbout(RemoteAsk a)
    {
        CloseAsk();
        _ask = new RemoteAskForm(a);
        _ask.Answered += (_, answer) => { _link.Answer(a.Id, answer); CloseAsk(); };
        _ask.Show();
        _ask.Activate();
    }

    private void CloseAsk()
    {
        if (_ask is not { } f) return;
        _ask = null;
        f.Close();
        f.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CloseAsk();
            _bar?.Dispose();
            _link.Dispose();
            _transfers.Dispose();
            _desk.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>"May this PC connect?" with the code it shows. Closing it, or not answering for a minute, means no.</summary>
internal sealed class RemoteAskForm : Form
{
    public string AskId { get; }
    /// <summary>What it may use; null when it isn't allowed.</summary>
    public event EventHandler<RemoteRights?>? Answered;

    public RemoteAskForm(RemoteAsk a)
    {
        AskId = a.Id;
        Text = "VeraXfer: remote control";
        Font = Theme.Body;
        BackColor = Theme.Surface;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        TopMost = true;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(24, 16, 24, 20);
        Theme.ApplyChrome(this, Theme.Surface);

        var stack = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill };
        stack.Controls.Add(new Label { Text = $"{a.Name} wants to connect", Font = Theme.PageTitle, AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 0, 0, 6) });
        stack.Controls.Add(new Label { Text = $"From {a.From}. Allow it only if your other PC shows this same code:", ForeColor = Theme.Muted, AutoSize = true });
        stack.Controls.Add(new Label { Text = a.Code.Length == 6 ? a.Code[..3] + " " + a.Code[3..] : a.Code, Font = Theme.Big, AutoSize = true, Margin = new Padding(0, 8, 0, 12) });
        var no = Ui.Button("Don't allow", width: 120);
        var allow = Ui.Button("Allow", width: 110);
        var choose = new RightsPicker(RemoteRights.Usual);
        stack.Controls.Add(choose);
        no.Click += (_, _) => Answer(null);
        allow.Click += (_, _) => Answer(choose.May);
        var row = Ui.Row();
        row.Controls.AddRange(new Control[] { no, allow });
        stack.Controls.Add(row);
        Controls.Add(stack);
        /* A stray Enter or Esc must never let anybody in. */
        CancelButton = no;
        ActiveControl = no;
        FormClosing += (_, e) => { if (e.CloseReason == CloseReason.UserClosing) Answer(null); };
    }

    private bool _answered;

    /// <summary>One answer per question: the close that follows an answer is not a second "no".</summary>
    private void Answer(RemoteRights? may)
    {
        if (_answered) return;
        _answered = true;
        Answered?.Invoke(this, may);
    }
}

/// <summary>The ticks for what a PC may use here. Seeing the screen is what allowing it means.</summary>
internal sealed class RightsPicker : FlowLayoutPanel
{
    private static readonly string[] FileWords = { "No files", "Only the downloads folder", "All files (as good as full control)" }, FileKeys = { "none", "folder", "all" };
    private static readonly string[] NetworkWords = { "Nothing behind this PC", "Routers: SSH, Telnet, FTP on private addresses", "Any address and port" }, NetworkKeys = { "none", "devices", "any" };
    private readonly CheckBox _control = Tick("Mouse and keyboard"), _paste = Tick("Paste into this PC"), _copy = Tick("Copy from this PC"), _unwatched = Tick("Transfers go on with the screen closed"), _screens = Tick("All my screens, not just the main one");
    private readonly ComboBox _files = Pick(FileWords), _network = Pick(NetworkWords);

    private static CheckBox Tick(string words) => new() { Text = words, AutoSize = true, Margin = new Padding(0, 3, 0, 3) };
    private static ComboBox Pick(string[] words)
    {
        var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 340, Margin = new Padding(0, 4, 0, 4) };
        c.Items.AddRange(words);
        return c;
    }

    public RightsPicker(RemoteRights may)
    {
        FlowDirection = FlowDirection.TopDown;
        WrapContents = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Margin = new Padding(0, 0, 0, 12);
        _control.Checked = may.Control;
        _paste.Checked = may.Paste;
        _copy.Checked = may.Copy;
        _unwatched.Checked = may.Unwatched;
        _screens.Checked = may.Screens;
        _files.AccessibleName = "Files";
        _network.AccessibleName = "Routers and servers behind this PC";
        _files.SelectedIndex = Math.Max(0, Array.IndexOf(FileKeys, may.Files));
        _network.SelectedIndex = Math.Max(0, Array.IndexOf(NetworkKeys, may.Network));
        var plain = new Label { Text = "With mouse and keyboard it can do anything you can do here.", ForeColor = Theme.Muted, AutoSize = true, Margin = new Padding(0, 6, 0, 0) };
        Controls.AddRange(new Control[] { _control, _paste, _copy, _screens, _files, _network, _unwatched, plain });
        /* The clipboard is worked with the keyboard there. */
        void Follow() { _paste.Enabled = _copy.Enabled = plain.Visible = _control.Checked; }
        _control.CheckedChanged += (_, _) => Follow();
        Follow();
    }

    public RemoteRights May => new(_control.Checked, _control.Checked && _paste.Checked, _control.Checked && _copy.Checked, FileKeys[_files.SelectedIndex], _unwatched.Checked, NetworkKeys[_network.SelectedIndex], _screens.Checked);
}

/// <summary>Changes what a PC may use. It is cut off and comes back with the new choice.</summary>
internal sealed class RemoteRightsForm : Form
{
    private readonly RightsPicker _pick;
    public RemoteRights May => _pick.May;

    public RemoteRightsForm(RemoteDevice d)
    {
        Text = "What it may use";
        Font = Theme.Body;
        BackColor = Theme.Surface;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(24, 16, 24, 20);
        Theme.ApplyChrome(this, Theme.Surface);
        var stack = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill };
        stack.Controls.Add(new Label { Text = d.Name, Font = Theme.PageTitle, AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 0, 0, 8) });
        stack.Controls.Add(_pick = new RightsPicker(d.May));
        var cancel = Ui.Button("Cancel", width: 110);
        var save = Ui.Button("Save", primary: true, width: 110);
        cancel.DialogResult = DialogResult.Cancel;
        save.DialogResult = DialogResult.OK;
        var row = Ui.Row();
        row.Controls.AddRange(new Control[] { cancel, save });
        stack.Controls.Add(row);
        Controls.Add(stack);
        CancelButton = cancel;
    }
}

/// <summary>On top of everything while somebody is connected: who, and one button to end it. There is no way to hide it.</summary>
internal sealed class RemoteBar : Form
{
    public event EventHandler? StopClicked;

    public RemoteBar(RemoteViewer v)
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Theme.Sidebar;
        Font = Theme.Body;
        StartPosition = FormStartPosition.Manual;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14, 6, 8, 6);
        AccessibleName = "Remote control is connected";
        var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Dock = DockStyle.Fill, BackColor = Theme.Sidebar };
        row.Controls.Add(new Label { Text = Glyph.Eye, Font = Theme.Icon, ForeColor = Color.White, AutoSize = true, Margin = new Padding(0, 8, 6, 0) });
        row.Controls.Add(new Label { Text = (v.Screen ? $"{v.Name} {(v.Control ? "can see and control" : "can see")} this PC" : $"{v.Name} is transferring files") + (v.Router.Length > 0 ? $" · terminal to {v.Router}" : ""), ForeColor = Color.White, AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 8, 14, 0) });
        var stop = Ui.Button("Stop", width: 80, icon: Glyph.Stop);
        stop.BackColor = Theme.Sidebar;
        stop.Click += (_, _) => StopClicked?.Invoke(this, EventArgs.Empty);
        row.Controls.Add(stop);
        Controls.Add(row);
    }

    /* Never takes the keyboard away from what is being done. */
    protected override bool ShowWithoutActivation => true;

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + 8);
    }
}
