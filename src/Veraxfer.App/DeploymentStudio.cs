using System.Drawing;
using System.Drawing.Drawing2D;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>
/// Deployment Studio: one image to a group of devices in one workflow. Left: the plan (file, devices, the steps you
/// want, how it rolls out). Right: the steps as a strip, every device's progress, and the selected device's log.
/// Nothing is undone on its own: Roll back is a button, per device, after you choose it.
/// </summary>
internal sealed class DeploymentStudio : Form
{
    private readonly JobManager _manager;
    private readonly TextField _file = new() { PlaceholderText = "Image or file to deploy", AccessibleName = "File to deploy" };
    private readonly TextField _expected = new() { PlaceholderText = "Expected SHA-256 (from the vendor), optional", AccessibleName = "Expected SHA-256", Font = Theme.Mono };
    private readonly Label _signature = new() { AutoSize = false, Height = 18, ForeColor = Theme.Muted, Font = Theme.Small };
    private readonly ComboBox _group = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Device group" };
    private readonly CheckedListBox _devices = new() { CheckOnClick = true, BorderStyle = BorderStyle.None, IntegralHeight = false, AccessibleName = "Devices" };
    private readonly (CheckBox On, ComboBox Command)[] _steps;
    private readonly TextField _rollback = new() { PlaceholderText = "optional, e.g. request system software rollback", AccessibleName = "Rollback command" };
    private readonly NumericUpDown _canary = new() { Minimum = 0, Maximum = 32, Value = 1, Width = 56, AccessibleName = "Canary devices" };
    private readonly NumericUpDown _atOnce = new() { Minimum = 1, Maximum = 32, Value = 4, Width = 56, AccessibleName = "Devices at once" };
    private readonly NumericUpDown _limit = new() { Minimum = 1, Maximum = 120, Value = 20, Width = 56, AccessibleName = "Time limit per command, minutes" };
    private readonly CheckBox _stopOnFailure = new() { Text = "Stop on the first failure", Checked = true, AutoSize = true };
    private readonly CheckBox _askAfterCanary = new() { Text = "Ask me before the rest", Checked = true, AutoSize = true };
    private readonly PipelineStrip _strip = new() { Dock = DockStyle.Top };
    private readonly ListView _table = Ui.List(("Device", 150), ("Step", 110), ("Progress", 90), ("Note", 360));
    private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, Font = Theme.Mono, BackColor = Theme.SurfaceSunken, Dock = DockStyle.Fill };
    private readonly PillButton _deploy = new() { Kind = PillKind.Primary, Text = "Deploy", IconGlyph = Glyph.Upload, Height = 38 };
    private readonly PillButton _stop = new() { Kind = PillKind.Secondary, Text = "Stop", IconGlyph = Glyph.Stop, Height = 38, Enabled = false };
    private readonly PillButton _rollbackBtn = new() { Kind = PillKind.Secondary, Text = "Roll back selected", IconGlyph = Glyph.Refresh, Height = 38, Enabled = false };
    private readonly PillButton _report = new() { Kind = PillKind.Secondary, Text = "Save signed report", IconGlyph = Glyph.Shield, Height = 38, Enabled = false };
    private readonly Label _summary = new() { AutoSize = false, Font = Theme.BodyStrong, ForeColor = Theme.Text, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly Dictionary<DeviceDeployment, ListViewItem> _rows = new();
    private DeploymentRun? _run;
    private DeploymentPlan? _plan;
    private CancellationTokenSource? _cts;

    private static readonly string[] StepNames = { "Health check", "Back up config", "Install", "Test" };

    public DeploymentStudio(JobManager manager, string? file = null)
    {
        _manager = manager;
        Text = "Deployment Studio";
        Font = Theme.Body;
        BackColor = Theme.Background;
        StartPosition = FormStartPosition.CenterParent;
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Ui.SizeTo(this, 1180, 780);
        MinimumSize = new Size(Math.Min(LogicalToDeviceUnits(980), area.Width), Math.Min(LogicalToDeviceUnits(640), area.Height));
        Theme.ApplyChrome(this, Theme.Background);

        var last = manager.Settings.LastDeployment;
        _steps = new (CheckBox, ComboBox)[]
        {
            Step(StepNames[0], last?.HealthCommand ?? "show version", last == null || last.HealthCommand != null, "show version", "show chassis alarms", "show system alarms"),
            Step(StepNames[1], last?.BackupCommand ?? ConfigBackup.Presets[0].Command, last == null || last.BackupCommand != null, ConfigBackup.Presets.Select(p => p.Command).ToArray()),
            Step(StepNames[2], last?.InstallCommand ?? "request system software add {path}", last?.InstallCommand != null, "request system software add {path}", "admin software install {path}"),
            Step(StepNames[3], last?.TestCommand ?? "show version", last?.TestCommand != null, "show version", "show system alarms"),
        };
        _rollback.Text = last?.RollbackCommand ?? "";
        if (last != null)
        {
            _canary.Value = Math.Clamp(last.Canary, 0, 32);
            _atOnce.Value = Math.Clamp(last.AtOnce, 1, 32);
            _stopOnFailure.Checked = last.StopOnFailure;
            _limit.Value = Math.Clamp(last.CommandTimeoutSeconds / 60, 1, 120);
        }
        _file.Text = file ?? "";
        /* Reading a signature can go online (revocation) and take seconds: done after typing pauses, off the window's thread. */
        _sigDelay.Tick += async (_, _) => { _sigDelay.Stop(); await ShowSignatureAsync(); };
        _file.TextChanged += (_, _) => { _sigDelay.Stop(); _sigDelay.Start(); };
        _sigDelay.Start();
        FormClosed += (_, _) => { _sigDelay.Dispose(); _cts?.Cancel(); };

        foreach (var p in manager.Settings.Destinations) _devices.Items.Add(new DeviceItem(p));
        _group.Items.Add("(tick devices below)");
        foreach (var g in manager.Settings.DeviceGroups) _group.Items.Add(g);
        _group.SelectedIndex = 0;
        _group.SelectedIndexChanged += (_, _) =>
        {
            if (_group.SelectedItem is not DeviceGroup g) return;
            for (var i = 0; i < _devices.Items.Count; i++)
                _devices.SetItemChecked(i, g.Servers.Contains(((DeviceItem)_devices.Items[i]).Profile.Name, StringComparer.OrdinalIgnoreCase));
        };
        _devices.ItemCheck += (_, _) => BeginInvoke(new Action(UpdateStrip));

        Controls.Add(BuildRight());
        Controls.Add(new Panel { Dock = DockStyle.Left, Width = 12, BackColor = Theme.Background });
        Controls.Add(BuildPlan());
        Padding = new Padding(14);

        /* A second click while the first still reads the signature would ask, and deploy, twice. */
        var starting = false;
        _deploy.Click += async (_, _) =>
        {
            if (starting) return;
            starting = true;
            try { await DeployAsync(); }
            finally { starting = false; }
        };
        _stop.Click += (_, _) => _cts?.Cancel();
        _rollbackBtn.Click += async (_, _) => await RollBackAsync();
        _report.Click += (_, _) => SaveReport();
        _table.SelectedIndexChanged += (_, _) => { ShowLog(); _rollbackBtn.Enabled = _cts == null && !_rollingBack && Selected() is { Changed: true }; };
        foreach (var (on, cmd) in _steps) { on.CheckedChanged += (_, _) => { cmd.Enabled = on.Checked; UpdateStrip(); }; cmd.Enabled = on.Checked; }
        _canary.ValueChanged += (_, _) => UpdateStrip();
        UpdateStrip();
        FormClosing += (_, e) =>
        {
            /* The main window asks for both. Answered No, this goes on: so nothing is stopped before it really closes. */
            if (e.CloseReason == CloseReason.FormOwnerClosing) return;
            /* Windows signing out or shutting down is never held up: the work is told to stop and the window goes. */
            if (e.CloseReason != CloseReason.UserClosing) { _cts?.Cancel(); return; }
            /* The window stays until the work has ended: installs already running finish, and their results,
               rollback data and report must still have somewhere to go. */
            if (_rollingBack)
            {
                e.Cancel = true;
                MessageBox.Show(this, "A rollback is running. The window closes when it has finished.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (_cts == null) return;
            e.Cancel = true;
            if (_closeWhenDone) return;
            if (MessageBox.Show(this, "A deployment is running. Stop it? Devices already done stay done; an install already running finishes first. The window closes when it has stopped.",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            _closeWhenDone = true;
            _cts.Cancel();
        };
    }

    /// <summary>Devices are being worked on right now.</summary>
    public bool Busy => _cts != null || _rollingBack;

    /// <summary>Another file to deploy. False while devices are being worked on: the file on screen is the one they get.</summary>
    public bool Take(string file)
    {
        if (Busy) return false;
        _file.Text = file;
        return true;
    }

    private sealed record DeviceItem(DestinationProfile Profile)
    {
        public override string ToString() => $"{Profile.Name}   {Profile.Host}";
    }

    private static (CheckBox, ComboBox) Step(string name, string command, bool on, params string[] presets)
    {
        var box = new CheckBox { Text = name, Checked = on, AutoSize = true, Font = Theme.BodyStrong, BackColor = Theme.Surface };
        var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown, Text = command, AccessibleName = name + " command" };
        foreach (var p in presets.Distinct()) combo.Items.Add(p);
        combo.Text = command;
        /* Windows selects the whole text each time such a box gets another size: highlighted, and unreadable when it is off. */
        void Plain() { if (!combo.IsDisposed && !combo.Focused) combo.Select(0, 0); }
        combo.HandleCreated += (_, _) => combo.BeginInvoke(new Action(Plain));
        combo.SizeChanged += (_, _) => { if (combo.IsHandleCreated) combo.BeginInvoke(new Action(Plain)); };
        return (box, combo);
    }

    // ---- layout -----------------------------------------------------------------------------------

    private Control BuildPlan()
    {
        var card = new BorderPanel { Dock = DockStyle.Left, Width = LogicalToDeviceUnits(390), Padding = new Padding(4) };
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Surface, Padding = new Padding(14, 10, 14, 10) };
        var stack = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, BackColor = Theme.Surface };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Add(Control c, int top = 0) { c.Margin = new Padding(0, top, 0, 4); c.Dock = DockStyle.Top; stack.Controls.Add(c); }
        Label Head(string text) => new() { Text = text, Font = Theme.Tiny, ForeColor = Theme.Muted, AutoSize = true, BackColor = Theme.Surface };

        var browse = new PillButton { Text = "Choose file", IconGlyph = Glyph.Folder, Height = 34, Compact = true, BackColor = Theme.Surface };
        browse.Width = 38;
        browse.Click += (_, _) =>
        {
            using var pick = new OpenFileDialog { Title = "File to deploy" };
            if (pick.ShowDialog(this) == DialogResult.OK) _file.Text = pick.FileName;
        };
        var fromTransfers = new PillButton { Text = "From a finished download", IconGlyph = Glyph.Download, Height = 34, Compact = true, BackColor = Theme.Surface };
        fromTransfers.Width = 38;
        fromTransfers.Click += (_, _) => DownloadsMenu().Show(fromTransfers, new Point(0, fromTransfers.Height));

        Add(Head("FILE"));
        Add(Row(new RoundedInput(_file), browse, fromTransfers));
        Add(new RoundedInput(_expected));
        Add(_signature);
        Add(Head("DEVICES"), 10);
        Add(_group);
        var listBox = new BorderPanel { Height = LogicalToDeviceUnits(130), Padding = new Padding(6) };
        _devices.Dock = DockStyle.Fill;
        listBox.Controls.Add(_devices);
        Add(listBox);
        Add(Head("STEPS"), 10);
        foreach (var (on, cmd) in _steps)
        {
            Add(on, 4);
            Add(cmd);
        }
        Add(new Label { Text = "Roll back with", Font = Theme.BodyStrong, AutoSize = true, BackColor = Theme.Surface }, 6);
        Add(new RoundedInput(_rollback));
        Add(new Label { Text = "{path}, {name} and {folder} are filled in. Each command must exit with 0 to pass.", Font = Theme.Small, ForeColor = Theme.Muted, AutoSize = true, MaximumSize = new Size(LogicalToDeviceUnits(330), 0), BackColor = Theme.Surface });
        Add(Head("ROLLOUT"), 10);
        Add(Row(new Label { Text = "Canary", AutoSize = true, Padding = new Padding(0, 6, 0, 0), BackColor = Theme.Surface }, _canary,
            new Label { Text = "then", AutoSize = true, Padding = new Padding(8, 6, 0, 0), BackColor = Theme.Surface }, _atOnce,
            new Label { Text = "at once", AutoSize = true, Padding = new Padding(0, 6, 0, 0), BackColor = Theme.Surface }));
        Add(Row(new Label { Text = "Each command may take up to", AutoSize = true, Padding = new Padding(0, 6, 0, 0), BackColor = Theme.Surface }, _limit,
            new Label { Text = "min", AutoSize = true, Padding = new Padding(0, 6, 0, 0), BackColor = Theme.Surface }));
        Add(_stopOnFailure);
        Add(_askAfterCanary);
        foreach (var c in new Control[] { _stopOnFailure, _askAfterCanary }) c.BackColor = Theme.Surface;
        scroll.Controls.Add(stack);
        scroll.Resize += (_, _) => stack.Width = scroll.ClientSize.Width - scroll.Padding.Horizontal;
        card.Controls.Add(scroll);
        return card;
    }

    private FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Theme.Surface, Margin = new Padding(0) };
        foreach (var c in controls) c.Margin = new Padding(0, 0, 6, 0);
        row.Controls.AddRange(controls);
        if (controls[0] is RoundedInput input) { input.Width = LogicalToDeviceUnits(330) - controls.Skip(1).Sum(c => c.Width + 6) - 6; }
        return row;
    }

    private Control BuildRight()
    {
        var right = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Background };
        var stripCard = new BorderPanel { Dock = DockStyle.Top, Height = LogicalToDeviceUnits(92), Padding = new Padding(4) };
        _strip.Dock = DockStyle.Fill;
        stripCard.Controls.Add(_strip);

        var tableCard = new BorderPanel { Dock = DockStyle.Fill, Padding = new Padding(4) };
        _table.Dock = DockStyle.Fill;
        _table.Resize += (_, _) => { var w = _table.ClientSize.Width - _table.Columns[0].Width - _table.Columns[1].Width - _table.Columns[2].Width - 4; if (w > 120) _table.Columns[3].Width = w; };
        tableCard.Controls.Add(_table);

        var logCard = new BorderPanel { Dock = DockStyle.Bottom, Height = LogicalToDeviceUnits(190), Padding = new Padding(4) };
        var logHead = new Label { Dock = DockStyle.Top, Height = 26, Text = "  LOG · select a device", Font = Theme.Tiny, ForeColor = Theme.Muted, TextAlign = ContentAlignment.MiddleLeft, BackColor = Theme.Surface };
        logCard.Controls.Add(_log);
        logCard.Controls.Add(logHead);
        _table.SelectedIndexChanged += (_, _) => logHead.Text = Selected() is { } dd ? $"  LOG · {dd.Device.Name.ToUpperInvariant()}" : "  LOG · select a device";

        int P(int v) => LogicalToDeviceUnits(v);
        /* The result has a line of its own: beside five buttons there was only room for its first letter. */
        var bar = new Panel { Dock = DockStyle.Bottom, Height = P(80), BackColor = Theme.Background };
        var preview = new PillButton { Text = "Preview", IconGlyph = Glyph.Eye };
        preview.Click += (_, _) => ShowPreview();
        foreach (var b in new[] { preview, _deploy, _stop, _rollbackBtn, _report }) { b.Height = P(38); b.Width = b.PreferredWidthFor(); bar.Controls.Add(b); }
        bar.Controls.Add(_summary);
        bar.Resize += (_, _) =>
        {
            var x = bar.Width;
            foreach (var b in new[] { _deploy, _stop, preview })
            {
                x -= b.Width;
                b.Location = new Point(x, P(38));
                x -= P(8);
            }
            _rollbackBtn.Location = new Point(0, P(38));
            _report.Location = new Point(_rollbackBtn.Right + P(8), P(38));
            _summary.SetBounds(0, P(8), bar.Width, P(26));
        };

        right.Controls.Add(tableCard);
        right.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 10, BackColor = Theme.Background });
        right.Controls.Add(stripCard);
        right.Controls.Add(new Panel { Dock = DockStyle.Bottom, Height = 10, BackColor = Theme.Background });
        right.Controls.Add(logCard);
        right.Controls.Add(bar);
        return right;
    }

    private ContextMenuStrip DownloadsMenu()
    {
        var menu = Ui.OneShot();
        foreach (var r in _manager.History.All.Where(r => r.LocalPath is { } p && File.Exists(p)).Take(15))
        {
            var record = r;
            menu.Items.Add($"{record.FileName}    {TransferRow.Format(record.Size)}", null, (_, _) =>
            {
                _file.Text = record.LocalPath!;
                /* The hash recorded when it was downloaded comes along, so a file changed since then is caught. */
                if (record.Sha256 is { Length: 64 } sha) _expected.Text = sha;
            });
        }
        if (menu.Items.Count == 0) menu.Items.Add(new ToolStripMenuItem("No finished downloads yet") { Enabled = false });
        return menu;
    }

    private readonly System.Windows.Forms.Timer _sigDelay = new() { Interval = 400 };
    /* The last signature read, for this exact file (path, size, time): asked again only when the file changes. */
    private (string Stamp, SignatureInfo? Info)? _sig;

    private static bool CanBeSigned(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".msi" or ".dll" or ".sys" or ".msix" or ".cab";

    private static string Stamp(string path)
    {
        try { var f = new FileInfo(path); return f.Exists ? $"{f.FullName}|{f.Length}|{f.LastWriteTimeUtc.Ticks}" : ""; }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException) { return ""; }
    }

    private async Task ShowSignatureAsync()
    {
        var path = _file.Text.Trim();
        var stamp = Stamp(path);
        if (stamp.Length == 0) { _signature.Text = ""; return; }
        SignatureInfo? info = null;
        if (CanBeSigned(path))
        {
            if (_sig is { } known && known.Stamp == stamp) info = known.Info;
            else
            {
                _signature.Text = "Reading its signature…";
                var read = _manager.ReadSignature;
                info = read == null ? null : await Task.Run(() => read(path));
                if (IsDisposed || _file.Text.Trim() != path) return;
                _sig = (stamp, info);
            }
        }
        long size = 0;
        try { size = new FileInfo(path).Length; } catch (IOException) { }
        _signature.Text = info != null ? info.ToString() : $"{TransferRow.Format(size)} · SHA-256 is worked out when you deploy";
        _signature.ForeColor = info?.Status == "Invalid" ? Theme.Failure : Theme.Muted;
    }

    // ---- the plan ---------------------------------------------------------------------------------

    private List<DestinationProfile> Chosen() => _devices.CheckedItems.Cast<DeviceItem>().Select(i => i.Profile).ToList();

    /// <summary>The plan as the form shows it. The signature is the one already read (Deploy reads it first if needed).</summary>
    private DeploymentPlan Plan()
    {
        string? Cmd(int i) => _steps[i].On.Checked && _steps[i].Command.Text.Trim() is { Length: > 0 } c ? c : null;
        var file = _file.Text.Trim();
        var signed = _sig is { } known && known.Stamp == Stamp(file) ? known.Info?.ToString() : null;
        return new DeploymentPlan
        {
            File = file, ExpectedSha256 = _expected.Text.Trim() is { Length: > 0 } e ? e.ToLowerInvariant() : null, Signature = signed,
            HealthCommand = Cmd(0), BackupCommand = Cmd(1), InstallCommand = Cmd(2), TestCommand = Cmd(3),
            RollbackCommand = _rollback.Text.Trim() is { Length: > 0 } r ? r : null,
            Canary = (int)_canary.Value, AtOnce = (int)_atOnce.Value, StopOnFailure = _stopOnFailure.Checked,
            CommandTimeoutSeconds = (int)_limit.Value * 60,
        };
    }

    private void UpdateStrip()
    {
        var plan = Plan();
        _strip.SetSteps(new (string, bool)[]
        {
            ("Verify", true), ("Health", plan.HealthCommand != null), ("Back up", plan.BackupCommand != null),
            (plan.Canary > 0 ? $"Canary {plan.Canary}" : "Send", true), ("Install", plan.InstallCommand != null), ("Test", plan.TestCommand != null),
            ("The rest", plan.Canary > 0), ("Report", true),
        });
    }

    private void ShowPreview()
    {
        var devices = Chosen();
        var plan = Plan();
        try { plan.Check(devices.Count); Deployment.Rehearse(plan, devices); }
        catch (ArgumentException ex) { MessageBox.Show(this, ex.Message, Text); return; }
        var first = devices[0];
        var lines = Deployment.Preview(plan, first).Select((s, i) => $"{i + 1}. {s}");
        var rollout = plan.Canary > 0
            ? $"{Math.Min(plan.Canary, devices.Count)} canary device{(plan.Canary == 1 ? "" : "s")} first; the other {Math.Max(0, devices.Count - plan.Canary)} only if they pass, {plan.AtOnce} at a time."
            : $"All {devices.Count} devices, {plan.AtOnce} at a time.";
        MessageBox.Show(this, $"On {first.Name} (and the same on each device):\n\n{string.Join("\n", lines)}\n\n{rollout}" +
                              (plan.StopOnFailure ? "\nA failure stops new devices from starting." : ""), "Preview");
    }

    // ---- running ----------------------------------------------------------------------------------

    private async Task DeployAsync()
    {
        var devices = Chosen();
        /* The report records the signer: read it now if typing never paused long enough to. */
        if (CanBeSigned(_file.Text.Trim()) && !(_sig is { } k && k.Stamp == Stamp(_file.Text.Trim()))) await ShowSignatureAsync();
        if (IsDisposed) return;
        var plan = Plan();
        try { plan.Check(devices.Count); Deployment.Rehearse(plan, devices); }
        catch (ArgumentException ex) { MessageBox.Show(this, ex.Message, Text); return; }
        if (_rollingBack || _manager.TargetFactory is not { } connect) return;
        var commands = new[] { plan.InstallCommand, plan.TestCommand }.Where(c => c != null).ToList();
        if (MessageBox.Show(this, $"Deploy {Path.GetFileName(plan.File)} to {devices.Count} device{(devices.Count == 1 ? "" : "s")}?" +
                                  (commands.Count > 0 ? $"\n\nThese run on each device:\n{string.Join("\n", commands.Select(c => "• " + c))}" : ""),
                Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;

        _manager.Settings.LastDeployment = new DeploymentPlan
        {
            HealthCommand = plan.HealthCommand, BackupCommand = plan.BackupCommand, InstallCommand = plan.InstallCommand,
            TestCommand = plan.TestCommand, RollbackCommand = plan.RollbackCommand, Canary = plan.Canary, AtOnce = plan.AtOnce, StopOnFailure = plan.StopOnFailure,
            CommandTimeoutSeconds = plan.CommandTimeoutSeconds,
        };
        _manager.SaveSettings();

        _plan = plan;
        /* A new run starts clean: no old summary, report or sizes from the previous one. */
        _run = null;
        _summary.ForeColor = Theme.Text;
        _strip.Failed = false;
        _at.Clear();
        _rows.Clear();
        _table.Items.Clear();
        _log.Clear();
        _cts = new CancellationTokenSource();
        SetRunning(true);
        _strip.Active = 0;
        _summary.Text = "Checking the file's SHA-256…";
        var progress = new Steps(dd => { if (StripStep(dd.Stage, dd.Canary || plan.Canary == 0) is { } at) _at[dd] = at; }, new Progress<DeviceDeployment>(UpdateRow));
        var ask = _askAfterCanary.Checked;
        try
        {
            _size = new FileInfo(plan.File).Length;
            _run = await Deployment.RunAsync(plan, devices, connect, progress, ask ? AskToContinue : null, _cts.Token);
            foreach (var dd in _run.Devices) UpdateRow(dd);
        }
        catch (InvalidDataException ex) { _summary.Text = ex.Message; _summary.ForeColor = Theme.Failure; }
        catch (OperationCanceledException) { _summary.Text = "Stopped."; }
        catch (Exception ex)
        {
            /* Whatever went wrong is shown here; this runs from a button, so nothing may escape and close the app. */
            _summary.Text = ex.Message;
            _summary.ForeColor = Theme.Failure;
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            if (!IsDisposed) SetRunning(false);
        }
        if (IsDisposed) return;
        if (_run != null) Summarise();
        if (_closeWhenDone) Close();
    }

    private bool _closeWhenDone;
    /// <summary>The file's size, read once: progress comes several times a second for each device.</summary>
    private long _size;
    /// <summary>The step each device got to, for the strip when one failed.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<DeviceDeployment, int> _at = new();

    /// <summary>Notes the step at once, on the device's own thread: by the time the window hears of it, the device may have moved on or failed.</summary>
    private sealed class Steps(Action<DeviceDeployment> note, IProgress<DeviceDeployment> show) : IProgress<DeviceDeployment>
    {
        public void Report(DeviceDeployment value)
        {
            note(value);
            show.Report(value);
        }
    }

    /// <summary>Where on the strip a device at work is; null: it isn't working.</summary>
    private static int? StripStep(DeployStage stage, bool first) => stage switch
    {
        DeployStage.Checking => first ? 1 : 6, DeployStage.BackingUp => first ? 2 : 6, DeployStage.Sending => first ? 3 : 6,
        DeployStage.Installing => first ? 4 : 6, DeployStage.Testing => first ? 5 : 6, _ => null,
    };

    /// <summary>The canary passed: ask before the rest. Closing the window or Stop counts as No; it never hangs.</summary>
    private Task<bool> AskToContinue(DeploymentRun run)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (IsDisposed || !IsHandleCreated) { tcs.TrySetResult(false); return tcs.Task; }
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed || _cts == null || _cts.IsCancellationRequested) { tcs.TrySetResult(false); return; }
                var rest = run.Devices.Count(d => !d.Canary);
                tcs.TrySetResult(MessageBox.Show(this, $"The canary passed. Go on with the other {rest} device{(rest == 1 ? "" : "s")}?", Text,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes);
            }));
        }
        catch (InvalidOperationException) { tcs.TrySetResult(false); }
        return tcs.Task;
    }

    private bool _rollingBack;

    private void SetRunning(bool running)
    {
        _deploy.Enabled = !running && !_rollingBack;
        _stop.Enabled = running;
        _rollbackBtn.Enabled = !running && !_rollingBack && Selected() is { Changed: true };
        _report.Enabled = !running && !_rollingBack && _run != null;
    }

    private void UpdateRow(DeviceDeployment dd)
    {
        if (IsDisposed) return;
        if (!_rows.TryGetValue(dd, out var item))
        {
            item = new ListViewItem(new[] { dd.Device.Name + (dd.Canary ? "  · canary" : ""), "", "", "" }) { Tag = dd };
            _rows[dd] = item;
            _table.Items.Add(item);
        }
        var size = _run?.Size ?? _size;
        item.SubItems[1].Text = StageText(dd.Stage);
        item.SubItems[2].Text = dd.Stage == DeployStage.Sending && size > 0 ? $"{Math.Min(100, dd.Sent * 100 / size)}%" : dd.Passed ? "100%" : "";
        item.SubItems[3].Text = dd.Note;
        item.ForeColor = dd.Stage switch
        {
            DeployStage.Failed or DeployStage.RollbackFailed => Theme.Failure,
            DeployStage.Done or DeployStage.RolledBack => Theme.Success,
            DeployStage.Held => Theme.Muted,
            _ => Theme.Text,
        };
        _strip.Active = StripStep(dd.Stage, dd.Canary || _plan?.Canary == 0) ?? _strip.Active;
        if (Selected() == dd) ShowLog();
        var done = _rows.Keys.Count(d => d.Passed);
        _summary.Text = $"{done} of {_rows.Count} done";
        _summary.ForeColor = Theme.Text;
    }

    private static string StageText(DeployStage s) => s switch
    {
        DeployStage.Waiting => "Waiting", DeployStage.Checking => "Checking", DeployStage.BackingUp => "Backing up",
        DeployStage.Sending => "Sending", DeployStage.Installing => "Installing", DeployStage.Testing => "Testing",
        DeployStage.Done => "Done", DeployStage.Failed => "Failed", DeployStage.Held => "Held",
        DeployStage.RolledBack => "Rolled back", DeployStage.RollbackFailed => "Rollback failed", _ => s.ToString(),
    };

    private void Summarise()
    {
        if (_run == null) return;
        var done = _run.Devices.Count(d => d.Passed);
        var failed = _run.Devices.Count(d => d.Stage == DeployStage.Failed);
        _summary.Text = $"{done} of {_run.Devices.Count} done" + (failed > 0 ? $" · {failed} failed" : "") + (_run.StoppedBecause != null ? $" · {_run.StoppedBecause}" : "");
        _summary.ForeColor = failed > 0 ? Theme.Failure : Theme.Success;
        /* A tick only for what was really done: the strip ends at the step where a device failed, or where the rest never started. */
        _strip.Active = failed > 0 ? _run.Devices.Where(d => d.Stage == DeployStage.Failed).Min(d => _at.GetValueOrDefault(d, 1))
            : _run.StoppedBecause != null ? (_run.Plan.Canary > 0 && done > 0 ? 6 : 1) : 7;
        _strip.Failed = failed > 0;
    }

    private DeviceDeployment? Selected() => _table.SelectedItems.Count == 1 ? _table.SelectedItems[0].Tag as DeviceDeployment : null;

    private void ShowLog()
    {
        var dd = Selected();
        _log.Text = dd == null ? "" : string.Join(Environment.NewLine, dd.LogSnapshot().SelectMany(l => l.Split('\n')));
        _log.SelectionStart = _log.TextLength;
        _log.ScrollToCaret();
    }

    private async Task RollBackAsync()
    {
        if (_rollingBack || _cts != null || Selected() is not { Changed: true } dd || _plan == null || _manager.TargetFactory is not { } connect) return;
        var what = (_plan.RollbackCommand != null ? $"run: {_plan.RollbackCommand}\nthen " : "")
                   + (dd.RemotePath == null ? "leave the file as it is (it was already there before)"
                       : dd.PreviousCopy != null ? "put the previous file back in place" : "remove the new file (there was no previous one)");
        if (MessageBox.Show(this, $"Roll back {dd.Device.Name}? VeraXfer will {what}.\n\nThe configuration backup is not pushed back; it stays on this PC.",
                Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        /* One rollback at a time, and no new deployment while it runs: a rollback command must never run twice. */
        _rollingBack = true;
        SetRunning(false);
        try { await Deployment.RollBackAsync(_plan, dd, connect, new Progress<DeviceDeployment>(UpdateRow), CancellationToken.None); }
        finally
        {
            _rollingBack = false;
            if (!IsDisposed) SetRunning(false);
        }
    }

    private void SaveReport()
    {
        if (_run == null) return;
        using var save = new SaveFileDialog
        {
            FileName = $"{Path.GetFileNameWithoutExtension(_run.Plan.File)}.deployment",
            Filter = "Readable page, signed (*.html)|*.html|Signed data only (*.json)|*.json",
        };
        if (save.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var signed = Receipts.SignPayload(Deployment.ReportJson(_run), SigningKey.Get());
            var html = save.FilterIndex == 1;
            File.WriteAllText(save.FileName, html ? Deployment.ReportHtml(_run, signed) : signed);
            File.WriteAllText(Path.ChangeExtension(save.FileName, ".log.txt"), Deployment.LogText(_run));
            if (html) Shell.Open(save.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            MessageBox.Show(this, "The report couldn't be saved: " + ex.Message, Text);
        }
    }
}

/// <summary>The workflow as a row of steps: done ones filled, the current one ringed, skipped ones faint.</summary>
internal sealed class PipelineStrip : Control
{
    private (string Name, bool On)[] _steps = Array.Empty<(string, bool)>();
    private int _active = -1;
    private bool _failed;

    public int Active { get => _active; set { if (_active == value) return; _active = value; Invalidate(); } }
    public bool Failed { get => _failed; set { _failed = value; Invalidate(); } }

    public PipelineStrip()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Surface;
        AccessibleRole = AccessibleRole.Diagram;
        AccessibleName = "Deployment steps";
    }

    public void SetSteps((string Name, bool On)[] steps)
    {
        _steps = steps;
        AccessibleDescription = string.Join(", ", steps.Where(s => s.On).Select(s => s.Name));
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (_steps.Length == 0) return;
        var pad = 28f;
        var gap = (Width - pad * 2) / Math.Max(1, _steps.Length - 1);
        var y = Height / 2f - 8;
        using (var line = new Pen(Theme.Border, 2f)) g.DrawLine(line, pad, y, Width - pad, y);
        for (var i = 0; i < _steps.Length; i++)
        {
            var (name, on) = _steps[i];
            var x = pad + i * gap;
            var done = _active > i || (_active == _steps.Length - 1 && i == _active);
            var current = _active == i && !done;
            var colour = !on ? Theme.CellEmpty : _failed && i == _active ? Theme.Failure : done ? Theme.Accent : Theme.Surface;
            var dot = new RectangleF(x - 9, y - 9, 18, 18);
            using (var b = new SolidBrush(colour)) g.FillEllipse(b, dot);
            using (var p = new Pen(on ? (current ? Theme.Accent : done ? Theme.Accent : Color.FromArgb(148, 163, 184)) : Theme.Border, current ? 2.4f : 1.4f))
                g.DrawEllipse(p, dot);
            if (done && on) TextRenderer.DrawText(g, Glyph.Check, Theme.IconSmall, Rectangle.Round(dot), Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            var w = TextRenderer.MeasureText(name, Theme.Small).Width + 4;
            TextRenderer.DrawText(g, name, on ? Theme.BodyStrong : Theme.Small, new Rectangle((int)(x - w / 2f - 10), (int)y + 14, w + 20, TextRenderer.MeasureText(name, Theme.BodyStrong).Height),
                on ? (current ? Theme.Accent : Theme.Text) : Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
        }
    }
}
