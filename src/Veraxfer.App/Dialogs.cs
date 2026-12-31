using Veraxfer.App.Controls;
using System.Drawing;
using Veraxfer.Engine.Agents;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>Small form helper: label + control rows, OK/Cancel at the bottom, inline errors.</summary>
internal abstract class FormDialog : Form
{
    protected readonly TableLayoutPanel Grid = new() { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true, Padding = new Padding(22, 18, 22, 10), BackColor = Theme.Surface };
    protected readonly Label Error = new() { AutoSize = true, ForeColor = Theme.Failure, Font = Theme.Small };
    protected readonly Button Ok = Ui.Button("Save", primary: true, width: 100);

    protected FormDialog(string title, int width, int height)
    {
        Text = title;
        Font = Theme.Body;
        BackColor = Theme.Surface;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        /* Never taller than the screen; the fields scroll inside. */
        var screen = Screen.PrimaryScreen?.WorkingArea.Height ?? 900;
        /* Sized for this screen's scale: labels and fields grow with the text at 125% and 150%. */
        ClientSize = new Size(LogicalToDeviceUnits(width), Math.Min(LogicalToDeviceUnits(height + 40), screen - 80));
        Theme.ApplyChrome(this, Theme.Surface);
        /* Rows are added in the constructor: lay the grid out once, when it opens, not again after each row. */
        Grid.SuspendLayout();
        Grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, LabelWidth));
        Grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var cancel = Ui.Button("Cancel", width: 90);
        cancel.DialogResult = DialogResult.Cancel;
        Ok.Click += (_, _) => { Error.Text = ""; if (Validate(out var message)) DialogResult = DialogResult.OK; else Error.Text = message; };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 56, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(16, 10, 16, 10), BackColor = Theme.Background };
        bottom.FitsButtons();
        bottom.Controls.AddRange(new Control[] { cancel, Ok, Error });
        /* A long reason goes on to a second line beside the buttons. */
        Error.MaximumSize = new Size(ClientSize.Width - cancel.Width - Ok.Width - LogicalToDeviceUnits(70), 0);
        AcceptButton = Ok;
        CancelButton = cancel;
        Controls.Add(Grid);
        Controls.Add(bottom);
    }

    protected override void OnLoad(EventArgs e)
    {
        Grid.ResumeLayout(true);
        base.OnLoad(e);
    }

    protected T Field<T>(string label, T control) where T : Control
    {
        Grid.Controls.Add(new Label { Text = label, AutoSize = true, ForeColor = Theme.Muted, Padding = new Padding(0, 11, 0, 0), BackColor = Theme.Surface });
        control.Width = Math.Max(control.Width, 300);
        if (control is TextField tb)
        {
            /* Fits the field column, inside the dialog's padding. */
            tb.Width = Math.Min(tb.Width, FieldWidth - 28);
            Grid.Controls.Add(new RoundedInput(tb) { Width = tb.Width + 28, Margin = new Padding(0, 3, 0, 5) });
        }
        else
        {
            var room = FieldWidth - control.Margin.Horizontal;
            if (control is ComboBox) control.Width = Math.Min(LogicalToDeviceUnits(control.Width), room);
            Grid.Controls.Add(control);
            /* A long label goes on to a second line. Windows wraps it but keeps the box one line tall, so the height is set here. */
            if (control is CheckBox { AutoSize: true } && control.PreferredSize.Width > room)
            {
                var text = TextRenderer.MeasureText(control.Text, control.Font, new Size(room - LogicalToDeviceUnits(22), 0), TextFormatFlags.WordBreak);
                control.AutoSize = false;
                control.Size = new Size(room, text.Height + LogicalToDeviceUnits(6));
            }
        }
        return control;
    }

    /// <summary>Room for a field: dialog width minus padding, the label column and a scrollbar.</summary>
    protected int LabelWidth => LogicalToDeviceUnits(150);
    protected int FieldWidth => ClientSize.Width - Grid.Padding.Horizontal - LabelWidth - SystemInformation.VerticalScrollBarWidth;

    /// <summary>A folder box with a Browse button, so nobody has to type a path.</summary>
    protected TextBox FolderField(string label, string text)
    {
        var browse = Ui.Button("", width: 36, icon: Glyph.Folder);
        browse.Margin = new Padding(0, 5, 0, 0);
        /* What the button really takes at this screen's scale, and the gap beside it. */
        var tb = new TextField { Text = text, Width = FieldWidth - 28 - browse.Width - 12 };
        Grid.Controls.Add(new Label { Text = label, AutoSize = true, ForeColor = Theme.Muted, Padding = new Padding(0, 11, 0, 0), BackColor = Theme.Surface });
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0), BackColor = Theme.Surface };
        row.Controls.Add(new RoundedInput(tb) { Width = tb.Width + 28, Margin = new Padding(0, 3, 4, 5) });
        browse.AccessibleName = $"Choose a folder for {label}";
        Ui.Tip(browse, "Choose a folder");
        browse.Click += (_, _) =>
        {
            using var pick = new FolderBrowserDialog { SelectedPath = Directory.Exists(tb.Text) ? tb.Text : "", UseDescriptionForTitle = true, Description = label };
            if (pick.ShowDialog(this) == DialogResult.OK) tb.Text = pick.SelectedPath;
        };
        row.Controls.Add(browse);
        Grid.Controls.Add(row);
        return tb;
    }

    protected abstract bool Validate(out string message);
}

internal sealed class DestinationDialog : FormDialog
{
    private readonly JobManager _manager;
    private readonly DestinationProfile? _existing;
    private readonly TextBox _name, _host, _user, _password, _key, _folder, _jumpHost, _jumpUser, _jumpPassword;
    private readonly ComboBox _protocol, _auth, _check, _link;
    private readonly NumericUpDown _port, _jumpPort;
    private readonly CheckBox _backup, _remember, _remoteHash, _legacySsh, _ftpActive, _changedBlocks, _afterNoAsk;
    private readonly ComboBox _deviceCheck, _deviceHash, _proxy;
    private readonly TextBox _proxyHost, _afterCommand;
    private readonly NumericUpDown _proxyPort;

    public DestinationProfile Profile { get; private set; } = new();
    /// <summary>The network links, once read (null until then: a server saved before that keeps its link).</summary>
    private IReadOnlyList<Veraxfer.Engine.Links.LinkInfo>? _links;

    public DestinationDialog(JobManager manager, DestinationProfile? existing) : base(existing == null ? "Add server" : "Edit server", 560, 600)
    {
        _manager = manager;
        _existing = existing;
        var p = existing ?? new DestinationProfile();

        _name = Field("Name", new TextField { Text = p.Name });
        _protocol = Field("Protocol", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList });
        /* Shown as people write them (SFTP, not "Sftp"); the index is the enum value. */
        _protocol.Items.AddRange(new object[] { "SFTP", "SCP", "FTP", "FTPS", "Network share or folder", "WebDAV (https)", "S3-compatible storage", "One of my PCs" });
        _protocol.SelectedIndex = (int)p.Protocol;
        _host = Field("Server", new TextField { Text = p.Host });
        _port = Field("Port", new NumericUpDown { Minimum = 1, Maximum = 65535, Value = Math.Clamp(p.Port, 1, 65535), Width = 100 });
        _protocol.SelectedIndexChanged += (_, _) =>
        {
            /* Only a default port follows the protocol; a custom port (2222, say) is kept. */
            var proto = (DeliveryProtocol)_protocol.SelectedIndex;
            if (_port.Value is 21 or 22 or 443)
                _port.Value = proto switch { DeliveryProtocol.Ftp or DeliveryProtocol.Ftps => 21, DeliveryProtocol.WebDav or DeliveryProtocol.S3 => 443, _ => 22 };
            ShowFieldsFor(proto);
        };
        _user = Field("User name", new TextField { Text = p.Username });
        _auth = Field("Sign in with", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList });
        _auth.Items.AddRange(new object[] { "Password", "Key file", "SSH agent (key stays in the agent)" });
        _auth.SelectedIndex = (int)p.Auth;
        var saved = existing != null && manager.Secrets is SecretBroker b0 && b0.IsSaved(p.SecretKey);
        _password = Field("Password / passphrase", new TextField
        {
            UseSystemPasswordChar = true,
            PlaceholderText = saved ? "(saved on this PC)" : "Asked for if empty",
        });
        _remember = Field("", new CheckBox
        {
            Text = Os.Remember, Checked = p.RememberSecret, AutoSize = true,
        });
        _auth.SelectedIndexChanged += (_, _) =>
        {
            var agent = _auth.SelectedIndex == (int)AuthMethod.Agent;
            _password.Enabled = _remember.Enabled = !agent;
            if (_key != null) _key.Enabled = _auth.SelectedIndex == (int)AuthMethod.PrivateKey;
        };
        _key = Field("Private key file", new TextField { Text = p.KeyPath ?? "", PlaceholderText = "Only for key sign-in" });
        _folder = Field("Remote folder", new TextField { Text = p.RemoteFolder });
        _jumpHost = Field("Jump host (optional)", new TextField { Text = p.JumpHost ?? "", PlaceholderText = "bastion.example.com" });
        _jumpPort = Field("Jump port", new NumericUpDown { Minimum = 1, Maximum = 65535, Value = Math.Clamp(p.JumpPort, 1, 65535), Width = 100 });
        _jumpUser = Field("Jump user", new TextField { Text = p.JumpUser ?? "", PlaceholderText = "Same as user name" });
        _jumpPassword = Field("Jump password", new TextField { UseSystemPasswordChar = true, PlaceholderText = "Same as above if empty" });
        _check = Field("Minimum check", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList });
        _check.Items.AddRange(new object[] { "Not checked", "Size only", "Verified" });
        _check.SelectedIndex = (int)p.MinimumCheck;
        _link = Field("Network link", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList });
        _link.Items.Add("Auto");
        _link.SelectedIndex = 0;
        /* Read off the window's thread once it is open: adapters can take seconds to answer. */
        Load += async (_, _) => await LoadLinksAsync(p.LinkId);
        /* Short labels (they fit the column); the details are in the tooltips. */
        _backup = Field("", new CheckBox { Text = "Keep a backup of the replaced file", Checked = p.KeepBackup, AutoSize = true });
        _remoteHash = Field("", new CheckBox { Text = "Verify with sha256sum on the server", Checked = p.AllowRemoteHashCommand, AutoSize = true });
        _legacySsh = Field("", new CheckBox { Text = "Allow older SSH algorithms", Checked = p.AllowLegacySsh, AutoSize = true });
        _ftpActive = Field("", new CheckBox { Text = "FTP active mode (old servers only)", Checked = p.FtpActive, AutoSize = true });
        _changedBlocks = Field("", new CheckBox { Text = "Send only changed blocks when the file is there", Checked = p.SendChangedBlocks, AutoSize = true });
        _deviceCheck = Field("Device check", new ComboBox { DropDownStyle = ComboBoxStyle.DropDown, Width = 300 });
        _deviceCheck.Items.Add("");
        foreach (var preset in DeviceCheck.Presets) _deviceCheck.Items.Add(preset.Command);
        _deviceCheck.Text = p.DeviceCheckCommand ?? "";
        _deviceHash = Field("Device check gives", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 });
        _deviceHash.Items.AddRange(new object[] { "SHA-256", "SHA-512" });
        _deviceHash.SelectedIndex = Math.Clamp((int)p.DeviceCheckHash, 0, 1);
        _deviceCheck.SelectedIndexChanged += (_, _) =>
        {
            if (DeviceCheck.Presets.FirstOrDefault(x => x.Command == _deviceCheck.Text) is { } chosen) _deviceHash.SelectedIndex = (int)chosen.Hash;
        };
        _proxy = Field("Proxy", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 });
        _proxy.Items.AddRange(new object[] { "None", "SOCKS5", "HTTP" });
        _proxy.SelectedIndex = (int)p.Proxy;
        _proxyHost = Field("Proxy server", new TextField { Text = p.ProxyHost ?? "", PlaceholderText = "proxy.example.com" });
        _proxyPort = Field("Proxy port", new NumericUpDown { Minimum = 1, Maximum = 65535, Value = Math.Clamp(p.ProxyPort, 1, 65535), Width = 100 });
        _proxy.SelectedIndexChanged += (_, _) => _proxyHost.Enabled = _proxyPort.Enabled = _proxy.SelectedIndex > 0;
        _proxyHost.Enabled = _proxyPort.Enabled = p.Proxy != ProxyKind.None;
        _afterCommand = Field("After delivery, run", new TextField { Text = p.AfterCommand ?? "", PlaceholderText = "Optional, e.g. systemctl reload myapp" });
        _afterNoAsk = Field("", new CheckBox { Text = "Run it without asking (watch folders, recipes)", Checked = p.AfterCommandNoAsk, AutoSize = true });
        var tips = new ToolTip();
        tips.SetToolTip(_deviceCheck, "For routers and switches: the device's own checksum command. {path} is the file on the device. Empty: the usual check.");
        tips.SetToolTip(_changedBlocks, "Compares 4 MB blocks with the server's copy and sends only the different ones. Needs a shell on the server.");
        tips.SetToolTip(_afterCommand, "Runs only after the file is verified and in place. {path} and {name} are filled in, quoted. Output goes in History.");
        tips.SetToolTip(_remoteHash, "Off: VeraXfer reads the file back to check it instead.");
        tips.SetToolTip(_legacySsh, "Only for old equipment that offers nothing newer. Weaker.");
        _key.Enabled = p.Auth == AuthMethod.PrivateKey;
        _password.Enabled = _remember.Enabled = p.Auth != AuthMethod.Agent;
        ShowFieldsFor(p.Protocol);
    }

    /// <summary>What each kind of destination needs: a share needs only its folder; S3 calls the user and password its keys.</summary>
    private void ShowFieldsFor(DeliveryProtocol proto)
    {
        var share = proto is DeliveryProtocol.Share or DeliveryProtocol.RemotePc;
        var http = proto is DeliveryProtocol.WebDav or DeliveryProtocol.S3;
        _host.Enabled = _port.Enabled = _user.Enabled = _password.Enabled = _remember.Enabled = !share;
        _auth.Enabled = !share && !http;
        if (http || share) _auth.SelectedIndex = (int)AuthMethod.Password;
        _jumpHost.Enabled = _jumpPort.Enabled = _jumpUser.Enabled = _jumpPassword.Enabled = proto is DeliveryProtocol.Sftp or DeliveryProtocol.Scp;
        _remoteHash.Enabled = proto is DeliveryProtocol.Sftp or DeliveryProtocol.Scp or DeliveryProtocol.Ftp or DeliveryProtocol.Ftps;
        _legacySsh.Enabled = proto is DeliveryProtocol.Sftp or DeliveryProtocol.Scp;
        var ssh = proto is DeliveryProtocol.Sftp or DeliveryProtocol.Scp;
        _deviceCheck.Enabled = _deviceHash.Enabled = _changedBlocks.Enabled = _afterCommand.Enabled = _afterNoAsk.Enabled = ssh;
        _ftpActive.Enabled = proto is DeliveryProtocol.Ftp or DeliveryProtocol.Ftps;
        _proxy.Enabled = ssh || proto is DeliveryProtocol.Ftp or DeliveryProtocol.Ftps;
        _folder.PlaceholderText = proto switch
        {
            DeliveryProtocol.Share => @"\\server\share\folder  or  D:\Releases",
            DeliveryProtocol.S3 => "/bucket/folder",
            DeliveryProtocol.RemotePc => "/C:/Users/me/Downloads",
            DeliveryProtocol.WebDav => "/remote.php/dav/files/me/folder",
            _ => "/home/me/folder",
        };
        _user.PlaceholderText = proto == DeliveryProtocol.S3 ? "Access key ID" : "";
        _password.PlaceholderText = proto == DeliveryProtocol.S3 ? "Secret access key" : _password.PlaceholderText;
    }

    private async Task LoadLinksAsync(string? chosen)
    {
        IReadOnlyList<Veraxfer.Engine.Links.LinkInfo> links;
        try { links = await Task.Run(() => _manager.Links.Discover()); }
        catch (System.Net.NetworkInformation.NetworkInformationException) { links = Array.Empty<Veraxfer.Engine.Links.LinkInfo>(); }
        if (IsDisposed) return;
        foreach (var l in links) _link.Items.Add(l.Name);
        _links = links;
        _link.SelectedItem = links.FirstOrDefault(l => l.Id == chosen)?.Name ?? "Auto";
    }

    protected override bool Validate(out string message)
    {
        message = "";
        if (string.IsNullOrWhiteSpace(_name.Text)) { message = "Give the server a name."; return false; }
        /* Lists of servers are written with ; between the names. */
        if (_name.Text.Contains(';')) { message = "A server's name can't have a ; in it."; return false; }
        /* Names are unique (renames too): two servers with one name would share a saved password. */
        if (_manager.Destination(_name.Text.Trim()) is { } other && !ReferenceEquals(other, _existing)) { message = "A server with that name already exists."; return false; }
        var proto = (DeliveryProtocol)_protocol.SelectedIndex;
        if ((proto == DeliveryProtocol.RemotePc) != (_existing?.Protocol == DeliveryProtocol.RemotePc))
        { message = _existing?.Protocol == DeliveryProtocol.RemotePc ? "This is one of your PCs: its protocol can't be changed." : "Add your PCs under Remote: they then show here by themselves."; return false; }
        if (proto == DeliveryProtocol.RemotePc)
        {
            if (!_folder.Text.StartsWith('/') || _folder.Text.Any(char.IsControl)) { message = "Enter a folder like /C:/Users/me/Downloads."; return false; }
        }
        else if (proto == DeliveryProtocol.Share)
        {
            var f = _folder.Text.Trim();
            if (!(f.StartsWith(@"\\", StringComparison.Ordinal) || f.StartsWith("//", StringComparison.Ordinal) || (f.Length > 2 && f[1] == ':' && f[2] is '\\' or '/')) || f.Any(char.IsControl))
            { message = @"Enter a folder like \\server\share\folder or D:\Releases."; return false; }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(_host.Text) || string.IsNullOrWhiteSpace(_user.Text)) { message = "Server and user name are required."; return false; }
            if (!_folder.Text.StartsWith('/')) { message = "Remote folder must start with /."; return false; }
            if (proto == DeliveryProtocol.S3 && _folder.Text.Trim('/').Length == 0) { message = "S3 needs a bucket: /bucket or /bucket/folder."; return false; }
            if (_host.Text.Contains("://", StringComparison.Ordinal) || _host.Text.Contains('/')) { message = "Server is just the name (files.example.com), without https:// or a path."; return false; }
        }
        var auth = (AuthMethod)_auth.SelectedIndex;
        if (auth == AuthMethod.PrivateKey && !File.Exists(_key.Text)) { message = "Private key file not found."; return false; }
        if (!string.IsNullOrWhiteSpace(_deviceCheck.Text))
        {
            try { DeviceCheck.Command(_deviceCheck.Text.Trim(), "/tmp/x"); }
            catch (ArgumentException ex) { message = ex.Message; return false; }
        }
        if (_proxy.SelectedIndex > 0 && (string.IsNullOrWhiteSpace(_proxyHost.Text) || _proxyHost.Text.Contains("://", StringComparison.Ordinal) || _proxyHost.Text.Any(char.IsWhiteSpace)))
        { message = "Proxy server is just a name, like proxy.example.com."; return false; }
        if (_afterCommand.Text.Any(char.IsControl)) { message = "The after-delivery command must be one line."; return false; }
        if (auth != AuthMethod.Password && proto is DeliveryProtocol.Ftp or DeliveryProtocol.Ftps) { message = "FTP servers sign in with a password."; return false; }

        // Plain FTP: one explicit confirmation per server, default answer No.
        var ftpAccepted = _existing?.PlainFtpAccepted == true && _existing.Protocol == DeliveryProtocol.Ftp;
        if (proto == DeliveryProtocol.Ftp && !ftpAccepted)
        {
            var ok = MessageBox.Show(this,
                "Plain FTP sends your password and the file unencrypted. Anyone on the network path can read or change them.\n\n" +
                "Use SFTP or FTPS if the server supports it. Use plain FTP for this server anyway?",
                "Unencrypted connection", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
            if (!ok) { message = "Pick SFTP or FTPS, or confirm plain FTP."; return false; }
            ftpAccepted = true;
        }

        /* Every question is asked before anything changes: Cancel after a "No" leaves the server exactly as it was. */
        if (_legacySsh.Checked && _existing?.AllowLegacySsh != true && proto is DeliveryProtocol.Sftp or DeliveryProtocol.Scp)
        {
            var ok = MessageBox.Show(this,
                "Older SSH algorithms (SHA-1 key exchange, CBC ciphers, SHA-1 signatures) are weaker and can be attacked.\n\n" +
                "Allow them for this server only, because it offers nothing newer?",
                "Weaker SSH for this server", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
            if (!ok) { message = "Older SSH algorithms were not allowed."; return false; }
        }
        var p = _existing ?? new DestinationProfile();
        var oldKeys = (p.SecretKey, p.JumpSecretKey);
        p.Name = _name.Text.Trim();
        /* A renamed server keeps its saved password (secrets are filed under the name). */
        if (_existing != null && _manager.Secrets is SecretBroker moving && oldKeys.SecretKey != p.SecretKey)
            foreach (var (from, to) in new[] { (oldKeys.SecretKey, p.SecretKey), (oldKeys.JumpSecretKey, p.JumpSecretKey) })
                if (moving.Get(from) is { } value) { moving.Keep(to, value, moving.IsSaved(from)); moving.Forget(from); }
        p.Protocol = proto;
        p.PlainFtpAccepted = proto == DeliveryProtocol.Ftp && ftpAccepted;
        if (proto != DeliveryProtocol.RemotePc) p.Host = _host.Text.Trim();
        p.Port = (int)_port.Value;
        p.Username = _user.Text.Trim();
        p.Auth = auth;
        p.KeyPath = string.IsNullOrWhiteSpace(_key.Text) ? null : _key.Text.Trim();
        p.RemoteFolder = proto == DeliveryProtocol.Share ? Veraxfer.Delivery.FolderTarget.Normal(_folder.Text.Trim()) : _folder.Text.Trim();
        if (proto == DeliveryProtocol.Share) { p.Host = ""; p.Username = ""; }
        p.JumpHost = string.IsNullOrWhiteSpace(_jumpHost.Text) ? null : _jumpHost.Text.Trim();
        p.JumpPort = (int)_jumpPort.Value;
        p.JumpUser = string.IsNullOrWhiteSpace(_jumpUser.Text) ? null : _jumpUser.Text.Trim();
        p.MinimumCheck = (RemoteCheckLevel)_check.SelectedIndex;
        if (_links != null) p.LinkId = _links.FirstOrDefault(l => l.Name == (string)_link.SelectedItem!)?.Id;
        p.KeepBackup = _backup.Checked;
        var sshProto = proto is DeliveryProtocol.Sftp or DeliveryProtocol.Scp;
        p.DeviceCheckCommand = sshProto && !string.IsNullOrWhiteSpace(_deviceCheck.Text) ? _deviceCheck.Text.Trim() : null;
        p.DeviceCheckHash = (DeviceHash)_deviceHash.SelectedIndex;
        p.FtpActive = _ftpActive.Checked && proto is DeliveryProtocol.Ftp or DeliveryProtocol.Ftps;
        p.SendChangedBlocks = sshProto && _changedBlocks.Checked;
        p.Proxy = (ProxyKind)_proxy.SelectedIndex;
        p.ProxyHost = p.Proxy == ProxyKind.None ? null : _proxyHost.Text.Trim();
        p.ProxyPort = (int)_proxyPort.Value;
        p.AfterCommand = sshProto && !string.IsNullOrWhiteSpace(_afterCommand.Text) ? _afterCommand.Text.Trim() : null;
        p.AfterCommandNoAsk = p.AfterCommand != null && _afterNoAsk.Checked;
        p.AllowRemoteHashCommand = _remoteHash.Checked;
        p.AllowLegacySsh = _legacySsh.Checked && proto is DeliveryProtocol.Sftp or DeliveryProtocol.Scp;
        p.RememberSecret = auth != AuthMethod.Agent && _remember.Checked;
        if (_manager.Secrets is SecretBroker broker)
        {
            // Typed now: kept for this session, and on disk only if Remember is ticked. Unticking removes the saved copy.
            foreach (var (key, box) in new[] { (p.SecretKey, _password), (p.JumpSecretKey, _jumpPassword) })
            {
                if (box.Text.Length > 0) broker.Keep(key, box.Text, p.RememberSecret);
                /* Ticked now, typed earlier when it was asked for: that one is saved. */
                else if (p.RememberSecret && !broker.IsSaved(key) && broker.Get(key) is { Length: > 0 } typed) broker.Keep(key, typed, remember: true);
                else if (!p.RememberSecret && broker.IsSaved(key)) broker.Keep(key, broker.Get(key), remember: false);
            }
        }
        Profile = p;
        return true;
    }
}

/// <summary>URL, save folder, optional trusted SHA-256 and optional delivery destinations.</summary>
internal sealed class AddDownloadDialog : FormDialog
{
    private readonly TextBox _url, _folder, _sha;
    private readonly CheckedListBox _deliver;
    private const string ByKind = "The one set for this kind of file";
    private readonly ComboBox _recipe;
    private readonly CheckBox _scheduled;

    public DownloadRequest? Request { get; private set; }
    /// <summary>The links a number range like file_[001-120].pdf stands for; null when there is no range.</summary>
    public List<Uri>? Expanded { get; private set; }

    public AddDownloadDialog(JobManager manager, string? url = null) : base("Add download", 600, 470)
    {
        Ok.Text = "Download";
        _url = Field("URL", new TextField { Width = 400, Text = url ?? "", PlaceholderText = "Ranges work too: https://site/file_[001-120].pdf" });
        if (url == null && Ui.TryClipboardText() is { } copied && Uri.TryCreate(copied.Trim(), UriKind.Absolute, out var clip)
            && (clip.Scheme == Uri.UriSchemeHttp || clip.Scheme == Uri.UriSchemeHttps))
            _url.Text = clip.ToString();
        _folder = FolderField("Save to", manager.Settings.DefaultFolder);
        _sha = Field("SHA-256 (optional)", new TextField { PlaceholderText = "Paste the publisher's SHA-256", Width = 400 });
        _deliver = new CheckedListBox { Height = 90, CheckOnClick = true, BorderStyle = BorderStyle.FixedSingle };
        foreach (var d in manager.Settings.Destinations) _deliver.Items.Add(d.Name);
        _deliver.Enabled = manager.Settings.Destinations.Count > 0;
        /* No servers yet: a plain line, not a list with a box that looks like it could be ticked. */
        if (_deliver.Enabled) Field("Then deliver to", _deliver);
        else Field("Then deliver to", new Label { Text = "Add a server under Servers first.", AutoSize = true, ForeColor = Theme.Muted, Padding = new Padding(0, 11, 0, 0), BackColor = Theme.Surface });
        _scheduled = Field("", new CheckBox
        {
            AutoSize = true, Enabled = manager.Settings.ScheduleFrom != null,
            Text = manager.Settings.ScheduleFrom != null ? $"Download in scheduled hours only ({manager.Settings.ScheduleText})" : "Download in scheduled hours only (set them in Settings)",
        });
        _recipe = Field("Recipe", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 400 });
        /* Recipes set per kind of file are a choice you can see here, so "None" really is none. */
        if (manager.Settings.CategoryRecipes.Count > 0) _recipe.Items.Add(ByKind);
        _recipe.Items.Add("None");
        foreach (var r in manager.Settings.Recipes) _recipe.Items.Add(r);
        _recipe.SelectedIndex = 0;
        _recipe.Enabled = manager.Settings.Recipes.Count > 0;
        /* Picking a recipe fills in its folder and ticks its servers; you can still change them. */
        var ticked = new List<int>();
        (string Before, string Now)? filled = null;
        _recipe.SelectedIndexChanged += (_, _) =>
        {
            /* What the one before filled in goes first; what you chose yourself stays. */
            foreach (var i in ticked) _deliver.SetItemChecked(i, false);
            ticked.Clear();
            if (filled != null && _folder.Text == filled.Value.Now) _folder.Text = filled.Value.Before;
            filled = null;
            if (_recipe.SelectedItem is not Recipe r) return;
            if (!string.IsNullOrWhiteSpace(r.Folder)) { filled = (_folder.Text, r.Folder); _folder.Text = r.Folder; }
            for (var i = 0; i < _deliver.Items.Count; i++)
                if (!_deliver.GetItemChecked(i) && r.Destinations.Contains(_deliver.Items[i]?.ToString() ?? "", StringComparer.OrdinalIgnoreCase)) { _deliver.SetItemChecked(i, true); ticked.Add(i); }
        };
    }

    protected override bool Validate(out string message)
    {
        message = "";
        Expanded = null;
        try
        {
            if (UrlPattern.Expand(_url.Text.Trim()) is { } many)
            {
                Expanded = many.Select(m => Uri.TryCreate(m, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps) ? u : null)
                    .OfType<Uri>().ToList();
                if (Expanded.Count == 0) { message = "Enter an http or https address."; return false; }
            }
        }
        catch (ArgumentException ex) { message = ex.Message; return false; }
        var first = Expanded?[0].ToString() ?? _url.Text.Trim();
        if (!Uri.TryCreate(first, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            message = "Enter an http or https address.";
            return false;
        }
        if (!Directory.Exists(_folder.Text.Trim()))
        {
            message = "That folder does not exist.";
            return false;
        }
        var sha = _sha.Text.Trim();
        if (sha.Length > 0 && (sha.Length != 64 || !sha.All(Uri.IsHexDigit)))
        {
            message = "A SHA-256 is 64 hexadecimal characters.";
            return false;
        }
        Request = new DownloadRequest
        {
            Url = uri,
            OutputFolder = _folder.Text.Trim(),
            ExpectedSha256 = sha.Length > 0 ? sha : null,
            DeliverTo = _deliver.Enabled ? _deliver.CheckedItems.Cast<string>().ToList() : null,
            WaitForSchedule = _scheduled.Checked,
            AsAsked = _recipe.SelectedItem is "None",
        };
        if (_recipe.SelectedItem is Recipe recipe)
        {
            /* The folder and servers on screen are what you chose; the recipe adds its hash rule and backup choice. */
            Request = Request with { RequireSha256 = recipe.RequireSha256, KeepBackup = recipe.KeepBackup, Recipe = recipe.Name };
        }
        return true;
    }
}

internal sealed class SettingsDialog : FormDialog
{
    private readonly JobManager _manager;
    private readonly TextBox _folder;
    private readonly NumericUpDown _jobs;
    private readonly CheckBox _clipboard, _hashes, _wired, _polite, _battery, _online, _scheduleOn, _releases;
    private readonly NumericUpDown _releaseDays;
    private readonly DateTimePicker _from, _to;
    private readonly Label _browser;

    private readonly ComboBox _units, _proxy, _browserRecipe, _clearAfter, _agents;
    private static readonly (string Label, int? Hours)[] ClearChoices = { ("Never", null), ("After 1 hour", 1), ("After 1 day", 24), ("After 1 week", 168) };
    private readonly TextBox _proxyAddress;

    private readonly DpapiSecretStore _store;
    /// <summary>True when the watch folders were edited: the main window restarts them.</summary>
    public bool WatchFoldersChanged { get; private set; }
    private readonly Label _masterState = new() { AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, MaximumSize = new Size(360, 0) };

    public SettingsDialog(JobManager manager, DpapiSecretStore store) : base("Settings", 580, 720)
    {
        _manager = manager;
        _store = store;
        var s = manager.Settings;
        _folder = FolderField("Default folder", s.DefaultFolder);
        _jobs = Field("Transfers at once", new NumericUpDown { Minimum = 1, Maximum = 10, Value = Math.Clamp(s.MaxConcurrentJobs, 1, 10), Width = 80 });
        _clipboard = Field("", new CheckBox { Text = "Offer to download links I copy (read on this PC only, never sent)", Checked = s.WatchClipboard, AutoSize = true });
        Ui.Tip(_clipboard, "While VeraXfer runs, copied text is checked here for a download link. It is not stored or sent anywhere.");
        _hashes = Field("", new CheckBox { Text = "Look for a .sha256 file next to each download", Checked = s.AutoFindHashes, AutoSize = true });
        _wired = Field("When", new CheckBox { Text = "A cable is plugged in: don't use Wi-Fi or mobile", Checked = s.PreferWired, AutoSize = true });
        _polite = Field("", new CheckBox { Text = "Polite: make room when other apps use the network", Checked = s.PoliteNetwork, AutoSize = true });
        Ui.Tip(_polite, "VeraXfer slows down during your calls and browsing, then speeds back up. Your own limit still applies.");
        _battery = Field("", new CheckBox { Text = "On battery: pause transfers, continue on power", Checked = s.PauseOnBattery, AutoSize = true });
        _online = Field("", new CheckBox { Text = "The network comes back: continue stopped downloads", Checked = s.ResumeWhenOnline, AutoSize = true });
        Ui.Tip(_online, $"Up to {JobManager.MaxAutoRetries} times in a row, only for downloads that stopped because the network went away.");
        var scheduleRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Theme.Surface, Margin = new Padding(0, 3, 0, 3) };
        _scheduleOn = new CheckBox { Text = "From", AutoSize = true, Checked = s.ScheduleFrom != null, Margin = new Padding(0, 6, 4, 0) };
        _from = new DateTimePicker { Format = DateTimePickerFormat.Custom, CustomFormat = "HH:mm", ShowUpDown = true, Width = 70, Value = DateTime.Today + (s.ScheduleFrom ?? TimeSpan.FromHours(1)) };
        _to = new DateTimePicker { Format = DateTimePickerFormat.Custom, CustomFormat = "HH:mm", ShowUpDown = true, Width = 70, Value = DateTime.Today + (s.ScheduleTo ?? TimeSpan.FromHours(7)) };
        scheduleRow.Controls.AddRange(new Control[] { _scheduleOn, _from, new Label { Text = "to", AutoSize = true, Margin = new Padding(6, 6, 6, 0) }, _to });
        Field("Scheduled hours", scheduleRow);
        Ui.Tip(_scheduleOn, "Downloads you mark \"scheduled hours only\" wait for these hours, pause when they end and continue the next time.");
        _clearAfter = Field("Finished transfers", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 });
        _clearAfter.Items.AddRange(ClearChoices.Select(c => (object)c.Label).ToArray());
        _clearAfter.SelectedIndex = Math.Max(0, Array.FindIndex(ClearChoices, c => c.Hours == s.ClearFinishedAfterHours));
        Ui.Tip(_clearAfter, "When finished transfers leave the Transfers list. History keeps them either way.");
        _units = Field("Show speeds in", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 360 });
        _units.Items.AddRange(new object[] { "MB/s - megabytes, how file sizes are measured", "Mbps - megabits, how internet plans are sold" });
        _units.SelectedIndex = s.SpeedInBits ? 1 : 0;
        _proxy = Field("Web proxy", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 360 });
        _proxy.Items.AddRange(new object[] { Os.Say("Windows settings (recommended)", "This PC's settings (recommended)"), "No proxy", "This proxy:" });
        _proxy.SelectedIndex = (int)s.Proxy;
        _proxyAddress = Field("", new TextField { Text = s.ProxyAddress ?? "", PlaceholderText = "http://proxy.example.com:8080" });
        _proxyAddress.Enabled = s.Proxy == Veraxfer.Engine.Links.ProxyMode.Manual;
        _proxy.SelectedIndexChanged += (_, _) => _proxyAddress.Enabled = _proxy.SelectedIndex == (int)Veraxfer.Engine.Links.ProxyMode.Manual;
        Ui.Tip(_proxy, Os.Say("For web downloads. Proxies that ask for a sign-in get your Windows account, like your browser.", "For web downloads."));
        var masterRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Theme.Surface, Margin = new Padding(0, 3, 0, 3) };
        var setUp = Ui.Button("Set up", width: 90, icon: Glyph.Lock);
        var turnOff = Ui.Button("Turn off", width: 90);
        var lockNow = Ui.Button("Lock now", width: 90);
        masterRow.Controls.AddRange(new Control[] { setUp, turnOff, lockNow });
        Field("Master password", masterRow);
        Field("", _masterState);
        void Refresh()
        {
            setUp.Text = _store.HasMasterPassword ? "Change" : "Set up";
            turnOff.Visible = lockNow.Visible = _store.HasMasterPassword;
            lockNow.Enabled = !_store.IsLocked;
            _masterState.Text = !_store.HasMasterPassword ? Os.Say("Off. Saved passwords are protected by your Windows sign-in.", "Off. Saved passwords are encrypted; other users can't open them.")
                : _store.IsLocked ? "On · locked." : "On · unlocked. Locks after 15 min unused or on sleep.";
        }
        setUp.Click += (_, _) => { ChangeMaster(); Refresh(); };
        turnOff.Click += (_, _) => { TurnOffMaster(); Refresh(); };
        lockNow.Click += (_, _) => { _store.Lock(); Refresh(); };
        Refresh();
        var keyRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Theme.Surface, Margin = new Padding(0, 3, 0, 3) };
        var copyKey = Ui.Button("Copy my key", width: 120, icon: Glyph.Shield);
        var exportKey = Ui.Button("Export…", width: 90);
        var importKey = Ui.Button("Import…", width: 90);
        keyRow.Controls.AddRange(new Control[] { copyKey, exportKey, importKey });
        Field("Receipt key", keyRow);
        var keyNote = Field("", new Label { AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, MaximumSize = new Size(360, 0) });
        void ShowKey()
        {
            try { keyNote.Text = $"Key ID {Receipts.KeyId(SigningKey.Get())}. Signs the receipts you save from History."; }
            catch (System.Security.Cryptography.CryptographicException) { keyNote.Text = "The saved key could not be read. Import a key file, or remove signing.key to make a new one."; }
        }
        copyKey.Click += (_, _) =>
        {
            try
            {
                keyNote.Text = Ui.TrySetClipboard(Receipts.PublicKeyText(SigningKey.Get()))
                    ? "Copied. Send it to whoever checks your receipts (it is public, not secret)." : Ui.ClipboardBusy;
            }
            catch (System.Security.Cryptography.CryptographicException) { ShowKey(); }
        };
        exportKey.Click += (_, _) => ExportKey();
        importKey.Click += (_, _) => { ImportKey(); ShowKey(); };
        ShowKey();
        _browserRecipe = Field("Browser downloads", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 360 });
        _browserRecipe.Items.Add("No recipe");
        foreach (var r in s.Recipes) _browserRecipe.Items.Add(r);
        _browserRecipe.SelectedIndex = Math.Max(0, s.Recipes.FindIndex(r => string.Equals(r.Name, s.BrowserRecipe, StringComparison.OrdinalIgnoreCase)) + 1);
        Ui.Tip(_browserRecipe, "Recipe used for downloads sent from the browser. Make recipes under Servers › Recipes.");
        var releaseRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Theme.Surface, Margin = new Padding(0, 3, 0, 3) };
        _releases = new CheckBox { Text = "Look for newer versions every", AutoSize = true, Checked = s.WatchReleases, Margin = new Padding(0, 6, 4, 0) };
        _releaseDays = new NumericUpDown { Minimum = 1, Maximum = 90, Value = Math.Clamp(s.ReleaseCheckDays, 1, 90), Width = 56 };
        releaseRow.Controls.AddRange(new Control[] { _releases, _releaseDays, new Label { Text = "days", AutoSize = true, Margin = new Padding(6, 6, 0, 0) } });
        Field("Software updates", releaseRow);
        Ui.Tip(_releases, "Checks software you downloaded (GitHub releases and program files) and tells you what's new. It never downloads anything.");
        var watch = Field("Watch folders", Ui.Button("Watch folders…", width: 150, icon: Glyph.Folder));
        watch.Click += (_, _) =>
        {
            using var dlg = new WatchFoldersDialog(_manager);
            if (dlg.ShowDialog(this) == DialogResult.OK) WatchFoldersChanged = true;
        };
        _agents = Field("AI apps and agents", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 360 });
        _agents.Items.AddRange(new object[] { "Off", "Look only: transfers, servers, history", "Look and act: download and send" });
        _agents.SelectedIndex = (int)s.Agents.Level;
        Ui.Tip(_agents, "For AI apps on this PC (Claude, VS Code and others that use MCP). They reach VeraXfer only through this PC, never the network.");
        var agentWarn = Field("", new Label { AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, MaximumSize = new Size(360, 0) });
        var agentSetup = Field("", Ui.Button("Copy setup for an AI app", width: 220, icon: Glyph.Copy));
        void AgentText() =>
            agentWarn.Text = AppDoorHost.NotOpen is { } why && _agents.SelectedIndex != (int)AgentLevel.Off ? "Not available yet: " + why + "."
                : _agents.SelectedIndex == (int)AgentLevel.Act ? "Each download or transfer they start asks you first, on AppDoor's card. Files are sent only from your default folder."
                : "They see your transfers, servers and history, and change nothing.";
        _agents.SelectedIndexChanged += (_, _) => AgentText();
        AgentText();
        agentSetup.Click += (_, _) =>
        {
            agentWarn.Text = !Ui.TrySetClipboard(AppDoorHost.SetupText()) ? Ui.ClipboardBusy : "Copied. Paste it into your AI app's MCP settings (for Claude: claude_desktop_config.json), then restart that app.";
        };
        var privacy = new LinkLabel { Text = "What VeraXfer keeps and sends", AutoSize = true, LinkColor = Theme.Accent, Margin = new Padding(0, 6, 0, 3) };
        privacy.LinkClicked += (_, _) => Shell.OpenUrl(new Uri("https://veraxfer.com/privacy.html"));
        Field("Privacy", privacy);
        var connect = Field("Browser", Ui.Button("Connect browser", width: 150));
        _browser = Field("", new Label { AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, MaximumSize = new Size(360, 0) });
        UpdateBrowserText();
        var bookmark = Field("Links on a page", Ui.Button("Copy bookmark", width: 150, icon: Glyph.Copy));
        Ui.Tip(bookmark, "Add it as a bookmark. Click it on any page to pick links to download. Works without the extension.");
        bookmark.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(LinkList.Bookmark);
                _browser.Text = "Bookmark copied. Make a new bookmark and paste it as the address.";
            }
            catch (System.Runtime.InteropServices.ExternalException) { _browser.Text = "The clipboard is busy. Try again."; }
        };
        Field("", new Label
        {
            AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, MaximumSize = new Size(360, 0), Padding = new Padding(0, 10, 0, 0),
            Text = "Barlow typeface, (c) The Barlow Project Authors, SIL Open Font License 1.1.",
        });
        connect.Click += (_, _) =>
        {
            try
            {
                NativeHost.Register();
                UpdateBrowserText();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                _browser.Text = "Could not connect the browser: VeraXfer could not write its browser settings. Try again, or run it from a folder you can write to.";
                Program.Log(ex);
            }
        };
    }

    private string? Ask(string prompt, string title, string note, string ok)
    {
        using var dlg = new SecretPrompt(prompt, title, note, ok);
        return dlg.ShowDialog(this) == DialogResult.OK ? dlg.Secret : null;
    }

    private void ChangeMaster()
    {
        if (_store.HasMasterPassword && _store.IsLocked)
        {
            var current = Ask("Current master password", "Change master password", "", "Next");
            if (current == null) return;
            if (!_store.Unlock(current)) { Warn("That is not the master password."); return; }
        }
        var first = Ask("New master password (at least 8 characters)", "Master password",
            "If you forget it, saved passwords cannot be recovered. You would type them again.", "Next");
        if (first == null) return;
        if (first.Length < 8) { Warn("Use at least 8 characters."); return; }
        var again = Ask("Type it again", "Master password", "", "Save");
        if (again == null) return;
        if (again != first) { Warn("The two did not match. Nothing was changed."); return; }
        _store.SetMasterPassword(first);
    }

    private void TurnOffMaster()
    {
        var current = Ask("Master password", "Turn off master password", Os.Say("Saved passwords stay, protected by your Windows sign-in only.", "Saved passwords stay, encrypted for your account only."), "Turn off");
        if (current == null) return;
        if (!_store.RemoveMasterPassword(current)) Warn("That is not the master password.");
    }

    private void ExportKey()
    {
        var first = Ask("Password for the key file (at least 8 characters)", "Export receipt key",
            "Import this file on your other PC so both sign as you. Anyone with the file and the password can sign as you.", "Next");
        if (first == null) return;
        if (first.Length < 8) { Warn("Use at least 8 characters."); return; }
        var again = Ask("Type it again", "Export receipt key", "", "Export");
        if (again == null) return;
        if (again != first) { Warn("The two did not match. Nothing was exported."); return; }
        using var save = new SaveFileDialog { FileName = "VeraXfer receipt key.vxkey", Filter = "VeraXfer key (*.vxkey)|*.vxkey" };
        if (save.ShowDialog(this) != DialogResult.OK) return;
        try { File.WriteAllText(save.FileName, Receipts.Export(SigningKey.Get(), first)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Warn($"Could not export the key: {ex.Message}");
        }
    }

    private void ImportKey()
    {
        using var open = new OpenFileDialog { Filter = "VeraXfer key (*.vxkey)|*.vxkey", Title = "Import receipt key" };
        if (open.ShowDialog(this) != DialogResult.OK) return;
        if (SigningKey.Exists && MessageBox.Show(this,
                "Replace this PC's receipt key? Receipts you already sent still check against the old key.",
                "Import receipt key", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var password = Ask("Password of the key file", "Import receipt key", "", "Import");
        if (password == null) return;
        try { SigningKey.Replace(Receipts.Import(File.ReadAllText(open.FileName), password)); }
        catch (System.Security.Cryptography.CryptographicException) { Warn("Wrong password, or not a VeraXfer key file. Nothing was changed."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Warn($"Could not read the key file: {ex.Message}"); }
    }

    private void Warn(string text) => MessageBox.Show(this, text, "VeraXfer", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    private void UpdateBrowserText()
    {
        var problems = NativeHost.PolicyProblems();
        if (problems.Count > 0) { _browser.Text = string.Join("\n", problems); return; }
        _browser.Text = NativeHost.IsRegistered()
            ? "Connected. In Chrome or Edge, open Extensions, turn on Developer mode, press Load unpacked and pick:\n" + NativeHost.ExtensionFolder
            : "Not connected yet. Click Connect browser (no admin needed).";
    }

    protected override bool Validate(out string message)
    {
        message = "";
        if (!Directory.Exists(_folder.Text)) { message = "That folder does not exist."; return false; }
        if (_scheduleOn.Checked && _from.Value.Hour == _to.Value.Hour && _from.Value.Minute == _to.Value.Minute)
        {
            message = "The scheduled hours need different start and end times.";
            return false;
        }
        /* Every check before any change: Cancel after a refused proxy address leaves the settings as they were. */
        var mode = (Veraxfer.Engine.Links.ProxyMode)_proxy.SelectedIndex;
        if (mode == Veraxfer.Engine.Links.ProxyMode.Manual && !Veraxfer.Engine.Links.NetworkProxy.TryParse(_proxyAddress.Text, out _, out var problem))
        {
            message = problem;
            return false;
        }
        var s = _manager.Settings;
        s.DefaultFolder = _folder.Text;
        s.MaxConcurrentJobs = (int)_jobs.Value;
        s.WatchClipboard = _clipboard.Checked;
        s.AutoFindHashes = _hashes.Checked;
        s.PreferWired = _wired.Checked;
        s.PoliteNetwork = _polite.Checked;
        s.ClearFinishedAfterHours = ClearChoices[Math.Max(0, _clearAfter.SelectedIndex)].Hours;
        s.ScheduleFrom = _scheduleOn.Checked ? new TimeSpan(_from.Value.Hour, _from.Value.Minute, 0) : null;
        s.ScheduleTo = _scheduleOn.Checked ? new TimeSpan(_to.Value.Hour, _to.Value.Minute, 0) : null;
        s.PauseOnBattery = _battery.Checked;
        s.ResumeWhenOnline = _online.Checked;
        s.SpeedInBits = _units.SelectedIndex == 1;
        s.BrowserRecipe = _browserRecipe.SelectedItem is Recipe recipe ? recipe.Name : null;
        s.WatchReleases = _releases.Checked;
        s.Agents.Level = (AgentLevel)Math.Max(0, _agents.SelectedIndex);
        s.ReleaseCheckDays = (int)_releaseDays.Value;
        s.Proxy = mode;
        s.ProxyAddress = string.IsNullOrWhiteSpace(_proxyAddress.Text) ? null : _proxyAddress.Text.Trim();
        /* New connections use it straight away. */
        _manager.ApplyProxy();
        _manager.SaveSettings();
        return true;
    }
}

/// <summary>Transfer Doctor detail: the verdict, the connection waterfall and per-link speeds.</summary>
internal sealed class DoctorDialog : Form
{
    public DoctorDialog(TransferJob job)
    {
        Text = "Transfer Doctor";
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        Ui.SizeTo(this, 580, 480);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;

        var d = job.Downloader!;
        var verdict = job.CurrentVerdict();
        var stack = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(16), AutoScroll = true };
        stack.Controls.Add(Ui.Heading(verdict?.ToString() ?? "No problems found"));
        stack.Controls.Add(Ui.Note(verdict?.Confidence switch
        {
            Engine.Doctor.Confidence.Tested => "Tested: VeraXfer changed one thing during this transfer and measured the result.",
            Engine.Doctor.Confidence.Inferred => "Inferred: read from measurements taken during the transfer; the cause itself was not tested.",
            Engine.Doctor.Confidence.Suspected => "Suspected: a weak signal points this way; it cannot prove the cause.",
            _ => "The transfer looks healthy, so the Doctor stays quiet.",
        }));

        stack.Controls.Add(Ui.Heading("Connection"));
        var t = d.FirstConnection;
        stack.Controls.Add(new WaterfallControl(new (string, TimeSpan?)[]
        {
            ("DNS lookup", t?.Dns),
            ("TCP connect", t?.TcpConnect),
            /* Without connection timings the only number is the whole wait, so it is labelled that way. */
            (t != null ? "TLS and server response" : "Time to first byte",
             d.FirstByte is { } fb && t != null ? fb - (t.Dns ?? TimeSpan.Zero) - (t.TcpConnect ?? TimeSpan.Zero) : d.FirstByte),
        }) { Width = 510, Height = 84 });
        if (t?.RemoteAddress != null) stack.Controls.Add(Ui.Note($"Server address: {t.RemoteAddress}"));

        stack.Controls.Add(Ui.Heading("Links"));
        lock (d.PerLinkSpeed)
            foreach (var (id, meter) in d.PerLinkSpeed)
                stack.Controls.Add(Ui.Note($"{d.LinkNames.GetValueOrDefault(id, id)}: {Units.Speed(meter.Current).Trim()} now" +
                                           (d.LinkLatencyMs.TryGetValue(id, out var rtt) ? $" · round trip {rtt:0} ms" : "") +
                                           (d.DroppedLinks.Contains(id) ? " · dropped (added nothing)" : "")));
        stack.Controls.Add(Ui.Note($"Connections used: {d.Segments.Count(s => s.active)} · disk busy {d.DiskShare:P0} of the time" +
                                   (d.DiskBytesPerSecond is { } disk ? $" · disk about {disk / 1e6:0} MB/s" : "")));

        stack.Controls.Add(Ui.Heading("Checks"));
        stack.Controls.Add(Ui.Note(d.CanResume switch
        {
            true => "Pieces: the server sends parts of the file, so several connections and links can share it.",
            false => "Pieces: the server sends the file in one piece only, so one connection carries it.",
            _ => "Pieces: not asked yet.",
        }));
        var host = (job.Request?.Url ?? new Uri("http://localhost")).IdnHost;
        var mtuButton = Ui.Button("Test packet size (MTU)", width: 190);
        var mtuResult = Ui.Note("For transfers that stall at the same point. Sends a few pings to " + host + ".");
        mtuButton.Click += async (_, _) =>
        {
            mtuButton.Enabled = false;
            mtuResult.Text = "Testing…";
            string text;
            try { text = (await Engine.Doctor.MtuProbe.FindAsync(host, CancellationToken.None)).Text; }
            catch (Exception ex) when (ex is System.Net.NetworkInformation.PingException or InvalidOperationException) { text = "The test could not run: " + ex.Message; }
            /* The window may have been closed while testing. */
            if (!mtuResult.IsDisposed) mtuResult.Text = text;
            if (!mtuButton.IsDisposed) mtuButton.Enabled = true;
        };
        stack.Controls.Add(mtuButton);
        stack.Controls.Add(mtuResult);
        Controls.Add(stack);
    }
}

/// <summary>Browser-style timing bars. Drawn once, no animation.</summary>
internal sealed class WaterfallControl : Control
{
    private readonly (string label, TimeSpan? time)[] _rows;

    public WaterfallControl((string, TimeSpan?)[] rows)
    {
        _rows = rows;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        BackColor = Theme.Surface;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var total = _rows.Sum(r => r.time?.TotalMilliseconds ?? 0);
        var x0 = 190f;
        var width = Width - x0 - 70;
        var offset = 0.0;
        using var bar = new SolidBrush(Theme.Accent);
        using var text = new SolidBrush(Theme.Text);
        using var muted = new SolidBrush(Theme.Muted);
        for (var i = 0; i < _rows.Length; i++)
        {
            var y = 6 + i * 26;
            g.DrawString(_rows[i].label, Theme.Small, muted, 0, y);
            var ms = _rows[i].time?.TotalMilliseconds;
            if (ms is not > 0 || total <= 0) { g.DrawString("—", Theme.Small, muted, x0, y); continue; }
            var start = x0 + (float)(offset / total * width);
            var w = Math.Max(2f, (float)(ms.Value / total * width));
            g.FillRectangle(bar, start, y + 2, w, 12);
            g.DrawString($"{ms:0} ms", Theme.Small, text, start + w + 6, y);
            offset += ms.Value;
        }
    }
}

/// <summary>Per-link throughput over the last 60 s. Each Push adds one column; nothing loops.</summary>
internal sealed class SparklineControl : Control
{
    private readonly double[] _values = new double[60];
    private int _count;

    public SparklineControl()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        BackColor = Theme.Surface;
    }

    public void Push(double bytesPerSecond)
    {
        Array.Copy(_values, 1, _values, 0, _values.Length - 1);
        _values[^1] = bytesPerSecond;
        _count = Math.Min(_values.Length, _count + 1);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var max = Math.Max(1, _values.Max());
        var step = (Width - 96f) / (_values.Length - 1);
        var pts = _values.Select((v, i) => new PointF(i * step, Height - 4 - (float)(v / max) * (Height - 8))).ToArray();
        using var pen = new Pen(Theme.Accent, 1.5f);
        if (_count > 1) g.DrawLines(pen, pts);
        using var text = new SolidBrush(Theme.Text);
        g.DrawString(Units.Speed(_values[^1]), Theme.Numbers, text, Width - 92, Height / 2f - 8);
    }
}

/// <summary>Asks for one password or passphrase when a transfer needs it. Nothing typed here is written to disk.</summary>
internal sealed class SecretPrompt : Form
{
    private readonly TextField _box = new() { Width = 360, Font = Theme.Body };
    /* Taken from the box as the dialog closes with OK; the box itself is emptied straight after. */
    private string _secret = "";
    public string Secret => _secret;

    public SecretPrompt(string prompt, string title = "VeraXfer needs a password",
        string note = "Used for this session only. To keep it, edit the server and tick Remember.", string okText = "Connect", bool hidden = true)
    {
        /* Off only for something that is no secret (an address): dots would hide a typing mistake. */
        _box.UseSystemPasswordChar = hidden;
        _box.AccessibleName = prompt;
        Text = title;
        Font = Theme.Body;
        BackColor = Theme.Surface;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        TopMost = true;
        int P(int v) => LogicalToDeviceUnits(v);
        Ui.SizeTo(this, 440, 196);
        Theme.ApplyChrome(this, Theme.Surface);
        var label = new Label { Text = prompt, AutoSize = false, Location = new Point(P(24), P(20)), Size = new Size(P(392), P(44)), ForeColor = Theme.Text, Font = Theme.BodyStrong };
        var noteLabel = new Label { Text = note, AutoSize = false, Location = new Point(P(24), P(100)), Size = new Size(P(392), P(40)), ForeColor = Theme.Muted, Font = Theme.Small };
        var wrap = new RoundedInput(_box) { Location = new Point(P(24), P(64)), Width = P(392) };
        var ok = Ui.Button(okText, primary: true, width: 100);
        var cancel = Ui.Button("Cancel", width: 90);
        ok.DialogResult = DialogResult.OK;
        cancel.DialogResult = DialogResult.Cancel;
        ok.Location = new Point(ClientSize.Width - P(24) - ok.Width, P(146));
        cancel.Location = new Point(ok.Left - P(8) - cancel.Width, P(146));
        Controls.AddRange(new Control[] { label, wrap, noteLabel, ok, cancel });
        AcceptButton = ok;
        CancelButton = cancel;
        Shown += (_, _) => _box.Focus();
        /* FormClosing runs before ShowDialog returns and before FormClosed: the answer is kept, then the box emptied. */
        FormClosing += (_, _) => { _secret = DialogResult == DialogResult.OK ? _box.Text : ""; _box.Clear(); };
    }
}
