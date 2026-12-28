using System.Drawing;
using System.Security.Cryptography;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App;

/// <summary>Shared bits for the device tools: the group or server picker.</summary>
internal static class DevicePicker
{
    public static ComboBox Groups(JobManager manager)
    {
        var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
        foreach (var g in manager.Settings.DeviceGroups) box.Items.Add(g);
        if (box.Items.Count > 0) box.SelectedIndex = 0;
        return box;
    }

    public static List<DestinationProfile> Members(JobManager manager, DeviceGroup? g) =>
        g == null ? new() : manager.Settings.Destinations.Where(d => g.Servers.Contains(d.Name, StringComparer.OrdinalIgnoreCase)).ToList();

    public static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(0, 4, 0, 4), BackColor = Theme.Surface };
        row.Controls.AddRange(controls);
        return row;
    }

    public static Label Caption(string text) => new() { Text = text, AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(0, 7, 6, 0) };

    public static Form Window(Form f, string title, int w, int h)
    {
        f.Text = title;
        f.Font = Theme.Body;
        f.BackColor = Theme.Surface;
        f.StartPosition = FormStartPosition.CenterParent;
        Ui.SizeTo(f, w, h);
        f.MinimizeBox = false;
        f.Padding = new Padding(16);
        Theme.ApplyChrome(f, Theme.Surface);
        return f;
    }
}

/// <summary>Which devices in a group have your file: same SHA-256, different, or missing. Read-only.</summary>
internal sealed class FleetCheckDialog : Form
{
    private readonly JobManager _manager;
    private readonly ComboBox _group;
    private readonly TextField _local = new() { Width = 360, PlaceholderText = "Your copy of the file" };
    private readonly TextField _remote = new() { Width = 360, PlaceholderText = "Name or full path on the devices" };
    private readonly NumericUpDown _atOnce = new() { Minimum = 1, Maximum = 16, Value = 4, Width = 60 };
    private readonly ListView _list = Ui.List(("Device", 180), ("Result", 110), ("Note", 260), ("Path", 220));
    private readonly Label _summary = new() { AutoSize = false, Dock = DockStyle.Top, Height = 26, ForeColor = Theme.Muted, BackColor = Theme.Surface };
    private readonly Button _start = Ui.Button("Check", primary: true, width: 100, icon: Glyph.Shield);
    private readonly Button _save = Ui.Button("Save report", width: 130);
    private List<FleetCheckResult> _results = new();
    private string _sha256 = "";

    public FleetCheckDialog(JobManager manager)
    {
        _manager = manager;
        DevicePicker.Window(this, "Check devices", 820, 560);
        _summary.Height = LogicalToDeviceUnits(26);
        _group = DevicePicker.Groups(manager);
        var browse = Ui.Button("Choose…", width: 100, icon: Glyph.Folder);
        browse.Click += (_, _) =>
        {
            using var pick = new OpenFileDialog { Title = "Your copy of the file" };
            if (pick.ShowDialog(this) != DialogResult.OK) return;
            _local.Text = pick.FileName;
            if (_remote.Text.Length == 0) _remote.Text = Path.GetFileName(pick.FileName);
        };
        _start.Click += async (_, _) => await RunAsync();
        _save.Enabled = false;
        _save.Click += (_, _) => Save();
        Controls.Add(Ui.Card(_list));
        Controls.Add(_summary);
        Controls.Add(DevicePicker.Row(DevicePicker.Caption("At once"), _atOnce, _start, _save));
        Controls.Add(DevicePicker.Row(DevicePicker.Caption("On devices"), _remote));
        Controls.Add(DevicePicker.Row(DevicePicker.Caption("Your file"), _local, browse));
        Controls.Add(DevicePicker.Row(DevicePicker.Caption("Group"), _group));
        _summary.Text = _group.Items.Count == 0 ? "Make a group first (Send to many › Save as group, or Import lab devices)." : "Nothing is sent or changed: it only reads.";
    }

    private async Task RunAsync()
    {
        var devices = DevicePicker.Members(_manager, _group.SelectedItem as DeviceGroup);
        if (devices.Count == 0) { _summary.Text = "That group has no servers."; return; }
        if (!File.Exists(_local.Text)) { _summary.Text = "Choose your copy of the file."; return; }
        if (string.IsNullOrWhiteSpace(_remote.Text) || _remote.Text.Any(char.IsControl)) { _summary.Text = "Type the name or path on the devices."; return; }
        if (_manager.TargetFactory is not { } connect) return;
        _start.Enabled = _save.Enabled = false;
        _list.Items.Clear();
        _summary.Text = "Reading your file…";
        try
        {
            var (sha256, sha512) = await Task.Run(() =>
            {
                using var f = File.OpenRead(_local.Text);
                var a = Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant();
                f.Position = 0;
                return (a, Convert.ToHexString(SHA512.HashData(f)).ToLowerInvariant());
            });
            _sha256 = sha256;
            var items = devices.ToDictionary(d => d.Name, d =>
            {
                var item = new ListViewItem(new[] { d.Name, "Checking…", "", "" }) { ForeColor = Theme.Muted };
                _list.Items.Add(item);
                return item;
            });
            var progress = new Progress<FleetCheckResult>(r =>
            {
                if (!items.TryGetValue(r.Device, out var item)) return;
                item.SubItems[1].Text = Word(r.State);
                item.SubItems[2].Text = r.Note;
                item.SubItems[3].Text = r.Path;
                item.ForeColor = r.State switch { FleetState.Same => Theme.Text, FleetState.Error or FleetState.Different => Theme.Failure, _ => Theme.Muted };
            });
            _summary.Text = $"Checking {devices.Count} devices…";
            _results = await FleetCheck.RunAsync(devices, connect, _remote.Text.Trim(), sha256, sha512, (int)_atOnce.Value, progress, CancellationToken.None);
            var same = _results.Count(r => r.State == FleetState.Same);
            _summary.Text = $"{same} of {_results.Count} have the same file · {_results.Count(r => r.State == FleetState.Different)} different · " +
                            $"{_results.Count(r => r.State == FleetState.Missing)} missing · {_results.Count(r => r.State is FleetState.Error or FleetState.NotChecked)} couldn't check";
            _save.Enabled = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _summary.Text = ex.Message; }
        finally { _start.Enabled = true; }
    }

    private static string Word(FleetState s) => s switch
    {
        FleetState.Same => "✓ Same",
        FleetState.Different => "Different",
        FleetState.Missing => "Missing",
        FleetState.NotChecked => "Not checked",
        _ => "Error",
    };

    private void Save()
    {
        using var save = new SaveFileDialog { FileName = $"device check {DateTime.Now:yyyy-MM-dd HHmm}.csv", Filter = "CSV (*.csv)|*.csv" };
        if (save.ShowDialog(this) != DialogResult.OK) return;
        try { File.WriteAllText(save.FileName, FleetCheck.Csv(_results, _remote.Text.Trim(), _sha256)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _summary.Text = ex.Message; }
    }
}

/// <summary>
/// Config backups: per group, the command that prints the config and how often. A copy is kept on this PC only
/// when it changed; any two copies can be compared.
/// </summary>
internal sealed class BackupsDialog : Form
{
    private readonly JobManager _manager;
    private readonly ListView _plans = Ui.List(("Backup", 160), ("Group", 150), ("Every", 70), ("Last run", 140), ("Command", 220));
    private readonly ListView _results = Ui.List(("Device", 180), ("Result", 100), ("Note", 300));
    private readonly ListView _copies = Ui.List(("Device", 180), ("Copy", 160), ("Size", 90));
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Top, Height = 26, ForeColor = Theme.Muted, BackColor = Theme.Surface };

    public BackupsDialog(JobManager manager)
    {
        _manager = manager;
        DevicePicker.Window(this, "Config backups", 860, 640);
        _status.Height = LogicalToDeviceUnits(46);
        var add = Ui.Button("New…", width: 90, icon: Glyph.Add);
        var remove = Ui.Button("Remove", width: 100, icon: Glyph.Delete);
        var now = Ui.Button("Back up now", primary: true, width: 140, icon: Glyph.Download);
        var compare = Ui.Button("Compare with previous", width: 190, icon: Glyph.List);
        var open = Ui.Button("Open folder", width: 120, icon: Glyph.Folder);
        add.Click += (_, _) => NewPlan();
        remove.Click += (_, _) =>
        {
            if (_plans.SelectedItems.Count == 0 || _plans.SelectedItems[0].Tag is not BackupPlan p) { _status.Text = "Choose a backup first."; return; }
            if (MessageBox.Show(this, $"Stop the backup {p.Name}? The copies already made stay.", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            _manager.Settings.Backups.Remove(p);
            _manager.SaveSettings();
            LoadPlans();
        };
        now.Click += async (_, _) =>
        {
            if (_plans.SelectedItems.Count == 0 || _plans.SelectedItems[0].Tag is not BackupPlan p) { _status.Text = "Choose a backup first."; return; }
            now.Enabled = false;
            try { await RunAsync(p); }
            finally { now.Enabled = true; }
        };
        compare.Click += (_, _) => Compare();
        open.Click += (_, _) =>
        {
            var folder = Path.Combine(Engine.Store.AppPaths.Root, "backups");
            Directory.CreateDirectory(folder);
            Shell.OpenFolder(folder);
        };
        _plans.SelectedIndexChanged += (_, _) => LoadCopies();
        _copies.DoubleClick += (_, _) => Compare();

        var lower = new SplitContainer { Dock = DockStyle.Fill, BackColor = Theme.Surface };
        lower.Panel1.Controls.Add(Ui.Card(_results));
        lower.Panel2.Controls.Add(Ui.Card(_copies));
        Load += (_, _) => lower.SplitterDistance = lower.Width * 2 / 5;
        var plansCard = Ui.Card(_plans);
        plansCard.Dock = DockStyle.Top;
        plansCard.Height = LogicalToDeviceUnits(170);
        Controls.Add(lower);
        Controls.Add(DevicePicker.Row(compare, open));
        Controls.Add(_status);
        Controls.Add(plansCard);
        Controls.Add(DevicePicker.Row(add, remove, now));
        LoadPlans();
        /* Said up front: configs often hold passwords and community strings. */
        _status.Text = "Backups run while VeraXfer is open. Copies stay on this PC in your Windows profile, readable by your account and the PC's administrators. Configs can hold passwords: keep the PC locked.";
    }

    private void LoadPlans()
    {
        /* The one you were on stays chosen, also after it has run. */
        var chosen = _plans.SelectedItems.Count > 0 ? _plans.SelectedItems[0].Tag : null;
        _plans.Items.Clear();
        foreach (var p in _manager.Settings.Backups)
            _plans.Items.Add(new ListViewItem(new[] { p.Name, p.Group, $"{p.EveryHours} h", p.LastRun?.ToString("g") ?? "never", p.Command }) { Tag = p });
        if (_plans.Items.Count > 0) (_plans.Items.Cast<ListViewItem>().FirstOrDefault(i => ReferenceEquals(i.Tag, chosen)) ?? _plans.Items[0]).Selected = true;
        else _copies.Items.Clear();
    }

    private void LoadCopies()
    {
        _copies.Items.Clear();
        if (_plans.SelectedItems.Count == 0 || _plans.SelectedItems[0].Tag is not BackupPlan p) return;
        var group = _manager.Settings.DeviceGroups.FirstOrDefault(g => g.Name == p.Group);
        foreach (var d in DevicePicker.Members(_manager, group))
            foreach (var f in ConfigBackup.List(d.Name).Take(10))
                _copies.Items.Add(new ListViewItem(new[] { d.Name, f.Taken.ToString("g"), TransferRow.Format(f.Size) }) { Tag = (d.Name, f) });
    }

    private void NewPlan()
    {
        if (_manager.Settings.DeviceGroups.Count == 0) { _status.Text = "Make a group first (Send to many › Save as group, or Import lab devices)."; return; }
        using var dlg = new BackupPlanDialog(_manager);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _manager.Settings.Backups.Add(dlg.Plan);
        _manager.SaveSettings();
        LoadPlans();
    }

    public async Task RunAsync(BackupPlan p)
    {
        _results.Items.Clear();
        _status.Text = $"Backing up {p.Group}…";
        var results = await BackupRunner.RunAsync(_manager, p, r =>
            _results.Items.Add(new ListViewItem(new[] { r.Device, r.Outcome.ToString(), r.Note }) { ForeColor = r.Outcome == BackupOutcome.Failed ? Theme.Failure : Theme.Text }));
        _status.Text = $"{results.Count(r => r.Outcome == BackupOutcome.Saved)} changed · {results.Count(r => r.Outcome == BackupOutcome.Unchanged)} unchanged · {results.Count(r => r.Outcome == BackupOutcome.Failed)} failed";
        LoadPlans();
        LoadCopies();
    }

    private void Compare()
    {
        if (_copies.SelectedItems.Count == 0 || _copies.SelectedItems[0].Tag is not ValueTuple<string, BackupFile> pick) { _status.Text = "Choose a copy to compare."; return; }
        var (device, file) = pick;
        var all = ConfigBackup.List(device);
        var at = all.FindIndex(f => f.Path == file.Path);
        if (at < 0 || at + 1 >= all.Count) { _status.Text = "That's the oldest copy: nothing to compare it with."; return; }
        try
        {
            var diff = LineDiff.Compare(File.ReadAllText(all[at + 1].Path), File.ReadAllText(file.Path));
            using var view = new DiffDialog($"{device}: {all[at + 1].Taken:g} → {file.Taken:g}", diff);
            view.ShowDialog(this);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _status.Text = ex.Message; }
    }
}

/// <summary>Runs one backup plan over its group, a few devices at a time.</summary>
internal static class BackupRunner
{
    public static async Task<List<BackupResult>> RunAsync(JobManager manager, BackupPlan p, Action<BackupResult>? each = null)
    {
        var group = manager.Settings.DeviceGroups.FirstOrDefault(g => string.Equals(g.Name, p.Group, StringComparison.OrdinalIgnoreCase));
        var devices = DevicePicker.Members(manager, group);
        var results = new List<BackupResult>();
        /* A renamed or deleted group, or one with no servers left, is a failure to report, never a quiet "0 failed". */
        if (group == null || devices.Count == 0)
        {
            var why = group == null ? $"The group \"{p.Group}\" no longer exists; pick another in the backup plan." : $"The group \"{p.Group}\" has no servers.";
            var r = new BackupResult(p.Group ?? "(no group)", BackupOutcome.Failed, why);
            results.Add(r);
            each?.Invoke(r);
            /* Said once per run of the plan, not every few minutes. */
            p.LastRun = DateTime.Now;
            manager.SaveSettings();
            return results;
        }
        if (manager.TargetFactory is not { } connect) return results;
        using var gate = new SemaphoreSlim(4);
        var ui = SynchronizationContext.Current;
        await Task.WhenAll(devices.Select(async d =>
        {
            await gate.WaitAsync();
            try
            {
                var r = await ConfigBackup.TakeAsync(d, connect, p.Command, p.Keep, CancellationToken.None);
                lock (results) results.Add(r);
                if (each != null) { if (ui != null) ui.Post(_ => each(r), null); else each(r); }
            }
            finally { gate.Release(); }
        }));
        p.LastRun = DateTime.Now;
        manager.SaveSettings();
        return results;
    }
}

internal sealed class BackupPlanDialog : FormDialog
{
    private readonly TextBox _name;
    private readonly ComboBox _group;
    private readonly ComboBox _preset;
    private readonly TextBox _command;
    private readonly NumericUpDown _every;
    private readonly NumericUpDown _keep;

    public BackupPlan Plan { get; private set; } = new();

    public BackupPlanDialog(JobManager manager) : base("New config backup", 560, 360)
    {
        _name = Field("Name", new TextField { Text = "Lab configs" });
        _group = Field("Group", DevicePicker.Groups(manager));
        _preset = Field("Device type", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList });
        foreach (var p in ConfigBackup.Presets) _preset.Items.Add(p.Name);
        _command = Field("Command", new TextField { Text = ConfigBackup.Presets[0].Command });
        _preset.SelectedIndexChanged += (_, _) => _command.Text = ConfigBackup.Presets[_preset.SelectedIndex].Command;
        _preset.SelectedIndex = 0;
        _every = Field("Every (hours)", new NumericUpDown { Minimum = 0, Maximum = 720, Value = 24, Width = 90 });
        _keep = Field("Keep copies", new NumericUpDown { Minimum = 1, Maximum = 1000, Value = 30, Width = 90 });
        Ok.Text = "Add";
    }

    protected override bool Validate(out string message)
    {
        message = "";
        if (string.IsNullOrWhiteSpace(_name.Text)) { message = "Give it a name."; return false; }
        if (_group.SelectedItem is not DeviceGroup g) { message = "Choose a group."; return false; }
        try { ConfigBackup.CheckCommand(_command.Text); }
        catch (ArgumentException ex) { message = ex.Message; return false; }
        Plan = new BackupPlan { Name = _name.Text.Trim(), Group = g.Name, Command = _command.Text.Trim(), EveryHours = (int)_every.Value, Keep = (int)_keep.Value };
        return true;
    }
}

/// <summary>Two config copies side by side as one list: added lines in indigo, removed lines in red, the rest muted.</summary>
internal sealed class DiffDialog : Form
{
    public DiffDialog(string title, List<(LineDiff.Kind Kind, string Text)> diff)
    {
        DevicePicker.Window(this, title, 900, 640);
        MinimizeBox = true;
        var added = diff.Count(d => d.Kind == LineDiff.Kind.Added);
        var removed = diff.Count(d => d.Kind == LineDiff.Kind.Removed);
        var box = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, Font = Theme.Mono, BorderStyle = BorderStyle.None, BackColor = Theme.Surface, WordWrap = false };
        var onlyChanges = new CheckBox { Text = "Only changes (with 3 lines around)", Checked = true, AutoSize = true, Margin = new Padding(12, 6, 0, 0) };
        void Fill()
        {
            box.SuspendLayout();
            box.Clear();
            var show = new bool[diff.Count];
            for (var i = 0; i < diff.Count; i++)
                if (!onlyChanges.Checked || diff[i].Kind != LineDiff.Kind.Same)
                    for (var k = Math.Max(0, i - (onlyChanges.Checked ? 3 : 0)); k <= Math.Min(diff.Count - 1, i + (onlyChanges.Checked ? 3 : 0)); k++) show[k] = true;
            var gap = false;
            for (var i = 0; i < diff.Count && box.TextLength < 4_000_000; i++)
            {
                if (!show[i]) { gap = true; continue; }
                if (gap) { Append(box, "  ⋯\n", Theme.Muted); gap = false; }
                var (kind, text) = diff[i];
                Append(box, (kind switch { LineDiff.Kind.Added => "+ ", LineDiff.Kind.Removed => "- ", _ => "  " }) + text + "\n",
                    kind switch { LineDiff.Kind.Added => Theme.Accent, LineDiff.Kind.Removed => Theme.Failure, _ => Theme.Muted });
            }
            if (added + removed == 0) Append(box, "No differences.\n", Theme.Muted);
            box.ResumeLayout();
        }
        onlyChanges.CheckedChanged += (_, _) => Fill();
        Controls.Add(Ui.Card(box));
        Controls.Add(DevicePicker.Row(DevicePicker.Caption($"+{added} added · −{removed} removed"), onlyChanges));
        Fill();
    }

    private static void Append(RichTextBox box, string text, Color color)
    {
        box.SelectionStart = box.TextLength;
        box.SelectionLength = 0;
        box.SelectionColor = color;
        box.AppendText(text);
    }
}

/// <summary>Devices from a containerlab lab or a CSV, added as servers and as one group. No passwords are read.</summary>
internal sealed class DeviceImportDialog : Form
{
    private readonly JobManager _manager;
    private readonly ListView _list = Ui.List(("Device", 200), ("Address", 160), ("User", 80), ("Folder", 120), ("Check", 200));
    private readonly TextField _group = new() { Width = 240, Text = "Lab" };
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Top, Height = 26, ForeColor = Theme.Muted, BackColor = Theme.Surface };
    public int Added { get; private set; }

    public DeviceImportDialog(JobManager manager)
    {
        _manager = manager;
        DevicePicker.Window(this, "Import lab devices", 820, 520);
        _status.Height = LogicalToDeviceUnits(26);
        _list.CheckBoxes = true;
        var choose = Ui.Button("Choose file…", width: 140, icon: Glyph.Folder);
        var import = Ui.Button("Add ticked", primary: true, width: 130, icon: Glyph.Add);
        choose.Click += (_, _) => Choose();
        import.Click += (_, _) => Import();
        Controls.Add(Ui.Card(_list));
        Controls.Add(_status);
        Controls.Add(DevicePicker.Row(DevicePicker.Caption("Group"), _group, import));
        Controls.Add(DevicePicker.Row(choose));
        _status.Text = "containerlab: topology-data.json (in the clab-<lab> folder) or the .clab.yml. Or a CSV: name,host,port,user,kind,folder.";
    }

    private void Choose()
    {
        using var pick = new OpenFileDialog { Filter = "Lab files (*.json;*.yml;*.yaml;*.csv)|*.json;*.yml;*.yaml;*.csv|All files|*.*", Title = "Lab devices" };
        if (pick.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            if (new FileInfo(pick.FileName).Length > 10 * 1024 * 1024) throw new IOException("That file is too big for a lab list.");
            var text = File.ReadAllText(pick.FileName);
            var ext = Path.GetExtension(pick.FileName).ToLowerInvariant();
            var devices = ext == ".json" ? DeviceImport.FromTopologyData(text)
                : ext == ".csv" ? DeviceImport.FromCsv(text)
                : DeviceImport.FromClabYaml(text);
            _list.Items.Clear();
            foreach (var d in devices)
                _list.Items.Add(new ListViewItem(new[] { d.Name, d.Host, d.Username, d.RemoteFolder, d.DeviceCheckCommand ?? (d.AllowRemoteHashCommand ? "sha256sum" : "read back") }) { Tag = d, Checked = true });
            var lab = Path.GetFileNameWithoutExtension(pick.FileName).Replace(".clab", "", StringComparison.OrdinalIgnoreCase);
            _group.Text = lab.Equals("topology-data", StringComparison.OrdinalIgnoreCase) ? new DirectoryInfo(Path.GetDirectoryName(pick.FileName)!).Name : lab;
            _status.Text = devices.Count == 0
                ? "No devices with an address found. For a .clab.yml without fixed addresses, use topology-data.json after deploying."
                : $"{devices.Count} devices. Untick any you don't want. Passwords are asked when first used.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _status.Text = "Couldn't read that file: " + ex.Message;
        }
    }

    private void Import()
    {
        var chosen = _list.CheckedItems.Cast<ListViewItem>().Select(i => (DestinationProfile)i.Tag!).ToList();
        if (chosen.Count == 0 || string.IsNullOrWhiteSpace(_group.Text)) { _status.Text = "Tick devices and name the group."; return; }
        var added = SiteImport.Merge(_manager.Settings.Destinations, chosen);
        _manager.Settings.Destinations.AddRange(added);
        var groups = _manager.Settings.DeviceGroups;
        var name = _group.Text.Trim();
        var group = groups.FirstOrDefault(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (group == null) groups.Add(group = new DeviceGroup { Name = name });
        /* Devices already saved (same address, port and user) join the group under their existing name. */
        foreach (var c in chosen)
        {
            var saved = _manager.Settings.Destinations.FirstOrDefault(d => d.Host.Equals(c.Host, StringComparison.OrdinalIgnoreCase) && d.Port == c.Port
                                                                         && d.Username.Equals(c.Username, StringComparison.OrdinalIgnoreCase));
            if (saved != null && !group.Servers.Contains(saved.Name, StringComparer.OrdinalIgnoreCase)) group.Servers.Add(saved.Name);
        }
        _manager.SaveSettings();
        Added = added.Count;
        DialogResult = DialogResult.OK;
    }
}

/// <summary>
/// Run a script on every device of a group: send it and run it there, or run a program on this PC once per
/// device (gNMIc, Python …). The exact command for each device is shown before anything runs.
/// </summary>
internal sealed class ScriptRunDialog : Form
{
    private static readonly (string Name, string Command)[] DevicePresets =
    {
        ("Shell script", "sh {path}"),
        ("Python", "python3 {path}"),
        ("Nokia SR OS Python", "pyexec {path}"),
        ("Own command", "{path}"),
    };

    private static readonly (string Name, string Program, string Args, string? Variable)[] LocalPresets =
    {
        ("gNMIc", "gnmic.exe", "-a {host}:57400 -u {user} capabilities", "GNMIC_PASSWORD"),
        ("Python script", "python.exe", "my_script.py --host {host} --user {user}", null),
        ("Own program", "", "{host}", null),
    };

    private readonly JobManager _manager;
    private readonly ComboBox _group;
    private readonly RadioButton _onDevice = new() { Text = "Send it and run it on the devices", AutoSize = true, Checked = true };
    private readonly RadioButton _onPc = new() { Text = "Run a program on this PC for each device", AutoSize = true, Margin = new Padding(16, 3, 0, 0) };
    private readonly ComboBox _preset = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly TextField _file = new() { Width = 380 };
    private readonly TextField _command = new() { Width = 520 };
    private readonly TextField _variable = new() { Width = 180, PlaceholderText = "e.g. GNMIC_PASSWORD" };
    private readonly NumericUpDown _atOnce = new() { Minimum = 1, Maximum = 32, Value = 4, Width = 60 };
    private readonly NumericUpDown _first = new() { Minimum = 0, Maximum = 32, Value = 1, Width = 60 };
    private readonly NumericUpDown _timeout = new() { Minimum = 5, Maximum = 3600, Value = 120, Width = 80 };
    private readonly ListView _list = Ui.List(("Device", 170), ("Result", 90), ("Exit", 50), ("Time", 60), ("Command / note", 480));
    private readonly Label _fileLabel = DevicePicker.Caption("Script");
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Top, Height = 26, ForeColor = Theme.Muted, BackColor = Theme.Surface };
    private readonly Button _run = Ui.Button("Run", primary: true, width: 90, icon: Glyph.Play);
    private readonly Button _preview = Ui.Button("Preview", width: 100, icon: Glyph.Eye);
    private readonly Button _open = Ui.Button("Open results", width: 130, icon: Glyph.Folder);
    private readonly FlowLayoutPanel _variableRow;
    private string? _lastFolder;

    public ScriptRunDialog(JobManager manager)
    {
        _manager = manager;
        DevicePicker.Window(this, "Run script", 900, 640);
        _status.Height = LogicalToDeviceUnits(26);
        MinimizeBox = true;
        _group = DevicePicker.Groups(manager);
        var browse = Ui.Button("Choose…", width: 100, icon: Glyph.Folder);
        browse.Click += (_, _) =>
        {
            using var pick = new OpenFileDialog { Title = _onDevice.Checked ? "Script to send" : "Program to run", Filter = _onDevice.Checked ? "All files|*.*" : "Programs (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|All files|*.*" };
            if (pick.ShowDialog(this) != DialogResult.OK) return;
            _file.Text = pick.FileName;
            if (_onDevice.Checked) PickByExtension(pick.FileName);
        };
        _onDevice.CheckedChanged += (_, _) => ModeChanged();
        _preset.SelectedIndexChanged += (_, _) => ApplyPreset();
        _preview.Click += (_, _) => ShowPreview();
        /* While it runs, Run is Stop: devices not started yet are held; one already running finishes. */
        _run.Click += async (_, _) => { if (_running != null) _running.Cancel(); else await RunAsync(); };
        FormClosing += (_, e) =>
        {
            if (_running == null) return;
            /* Signing out, shutting down or the main window closing is never held up: the run is told to stop and the window goes. */
            if (e.CloseReason != CloseReason.UserClosing) { _running.Cancel(); return; }
            e.Cancel = true;
            _closeWhenDone = true;
            _running.Cancel();
            _status.Text = "Stopping… the window closes when the devices already running have finished.";
        };
        _open.Enabled = false;
        _open.Click += (_, _) => { if (_lastFolder != null) Shell.Reveal(Path.Combine(_lastFolder, "summary.csv")); };
        _list.DoubleClick += (_, _) => ShowOutput();
        _variableRow = DevicePicker.Row(DevicePicker.Caption("Password in variable"), _variable,
            DevicePicker.Caption("  only for this program, never saved"));

        Controls.Add(Ui.Card(_list));
        Controls.Add(_status);
        Controls.Add(DevicePicker.Row(DevicePicker.Caption("At once"), _atOnce, DevicePicker.Caption("  First, alone"), _first,
            DevicePicker.Caption("  Time limit (s)"), _timeout, _preview, _run, _open));
        Controls.Add(_variableRow);
        Controls.Add(DevicePicker.Row(DevicePicker.Caption("Command"), _command));
        Controls.Add(DevicePicker.Row(_fileLabel, _file, browse));
        Controls.Add(DevicePicker.Row(DevicePicker.Caption("Type"), _preset));
        Controls.Add(DevicePicker.Row(_onDevice, _onPc));
        Controls.Add(DevicePicker.Row(DevicePicker.Caption("Group"), _group));
        ModeChanged();
    }

    private void ModeChanged()
    {
        _preset.Items.Clear();
        if (_onDevice.Checked) foreach (var p in DevicePresets) _preset.Items.Add(p.Name);
        else foreach (var p in LocalPresets) _preset.Items.Add(p.Name);
        _fileLabel.Text = _onDevice.Checked ? "Script" : "Program";
        _variableRow.Visible = !_onDevice.Checked;
        _file.Text = "";
        _preset.SelectedIndex = 0;
        _status.Text = _onDevice.Checked
            ? "{path} is the script on the device; {name} and {folder} work too."
            : "{host} {port} {user} {name} are filled in for each device, one argument each. No shell is used.";
    }

    private void ApplyPreset()
    {
        if (_preset.SelectedIndex < 0) return;
        if (_onDevice.Checked) _command.Text = DevicePresets[_preset.SelectedIndex].Command;
        else
        {
            var p = LocalPresets[_preset.SelectedIndex];
            _command.Text = p.Args;
            _variable.Text = p.Variable ?? "";
            if (_file.Text.Length == 0 && p.Program.Length > 0) _file.PlaceholderText = p.Program;
        }
    }

    private void PickByExtension(string file)
    {
        var i = Path.GetExtension(file).ToLowerInvariant() switch { ".sh" => 0, ".py" => 1, _ => -1 };
        if (i >= 0 && _preset.SelectedIndex != 2) _preset.SelectedIndex = i;
    }

    private ScriptPlan Plan() => new()
    {
        Where = _onDevice.Checked ? ScriptWhere.OnDevice : ScriptWhere.OnThisPc,
        ScriptFile = _onDevice.Checked ? _file.Text : null,
        Program = _onDevice.Checked ? null : _file.Text,
        Command = _command.Text.Trim(),
        PasswordVariable = _onDevice.Checked || _variable.Text.Trim().Length == 0 ? null : _variable.Text.Trim(),
        AtOnce = (int)_atOnce.Value,
        TryFirst = (int)_first.Value,
        TimeoutSeconds = (int)_timeout.Value,
    };

    private List<DestinationProfile> Devices() => DevicePicker.Members(_manager, _group.SelectedItem as DeviceGroup);

    private void ShowPreview()
    {
        _list.Items.Clear();
        var plan = Plan();
        foreach (var d in Devices())
            _list.Items.Add(new ListViewItem(new[] { d.Name, "Will run", "", "", ScriptRun.Preview(d, plan) }) { ForeColor = Theme.Muted });
        _status.Text = _list.Items.Count == 0 ? "That group has no servers." : "Nothing has run yet. Check each line, then Run.";
    }

    private async Task RunAsync()
    {
        var plan = Plan();
        var devices = Devices();
        try { ScriptRun.CheckPlan(plan); }
        catch (ArgumentException ex) { _status.Text = ex.Message; return; }
        if (devices.Count == 0) { _status.Text = "That group has no servers."; return; }
        if (_manager.TargetFactory is not { } connect) return;
        var where = plan.Where == ScriptWhere.OnDevice ? "on" : "for";
        if (MessageBox.Show(this, $"Run {where} {devices.Count} device{(devices.Count == 1 ? "" : "s")}" +
                (plan.TryFirst > 0 ? $", {plan.TryFirst} first and the rest only if they all succeed" : "") + "?\n\n" + ScriptRun.Preview(devices[0], plan),
                Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        _running = new CancellationTokenSource();
        _run.Text = "Stop";
        /* Preview would clear the list the results are coming into. */
        _preview.Enabled = false;
        _list.Items.Clear();
        var rows = devices.ToDictionary(d => d.Name, d =>
        {
            var item = new ListViewItem(new[] { d.Name, "Waiting", "", "", ScriptRun.Preview(d, plan) }) { ForeColor = Theme.Muted };
            _list.Items.Add(item);
            return item;
        });
        var done = new List<ScriptResult>();
        var progress = new Progress<ScriptResult>(r =>
        {
            lock (done) done.Add(r);
            if (IsDisposed || !rows.TryGetValue(r.Device, out var item)) return;
            item.Tag = r;
            item.SubItems[1].Text = r.Outcome switch { ScriptOutcome.Ok => "✓ Done", ScriptOutcome.Held => "Held", ScriptOutcome.Failed => "Failed", _ => "Error" };
            item.SubItems[2].Text = r.ExitCode?.ToString() ?? "";
            item.SubItems[3].Text = $"{r.Took.TotalSeconds:0.0}s";
            item.SubItems[4].Text = r.Outcome == ScriptOutcome.Ok ? r.Command : r.Note;
            item.ForeColor = r.Outcome switch { ScriptOutcome.Ok => Theme.Text, ScriptOutcome.Held => Theme.Muted, _ => Theme.Failure };
        });
        _status.Text = $"Running on {devices.Count} devices…";
        try
        {
            IReadOnlyList<ScriptResult> results;
            try { results = await ScriptRun.RunAsync(devices, plan, connect, _manager.Secrets, progress, _running.Token); }
            catch (OperationCanceledException)
            {
                /* Stopped: what finished is still saved. */
                lock (done) results = done.ToList();
            }
            _lastFolder = ScriptRun.Save(results.ToList(), DateTime.Now);
            if (!IsDisposed)
                _status.Text = $"{results.Count(r => r.Outcome == ScriptOutcome.Ok)} done · {results.Count(r => r.Outcome is ScriptOutcome.Failed or ScriptOutcome.Error)} failed · " +
                               $"{results.Count(r => r.Outcome == ScriptOutcome.Held)} held{(_running.IsCancellationRequested ? " · stopped" : "")}. Double-click a device for its output.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { if (!IsDisposed) _status.Text = ex.Message; }
        finally
        {
            _running.Dispose();
            _running = null;
            if (!IsDisposed) { _run.Text = "Run"; _preview.Enabled = true; _open.Enabled = _lastFolder != null; }
        }
        if (_closeWhenDone && !IsDisposed) Close();
    }

    private CancellationTokenSource? _running;
    private bool _closeWhenDone;

    private void ShowOutput()
    {
        if (_list.SelectedItems.Count == 0 || _list.SelectedItems[0].Tag is not ScriptResult r) return;
        using var view = new Form();
        DevicePicker.Window(view, $"{r.Device} · {r.Note}", 820, 560);
        view.MinimizeBox = true;
        var box = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, Font = Theme.Mono, BorderStyle = BorderStyle.None, BackColor = Theme.Surface, WordWrap = false };
        box.Text = $"$ {r.Command}\n\n{(r.Output.Length > 0 ? r.Output : "(no output)")}";
        view.Controls.Add(Ui.Card(box));
        view.ShowDialog(this);
    }
}
