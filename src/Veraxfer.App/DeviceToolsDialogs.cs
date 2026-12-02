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
        f.ClientSize = new Size(w, h);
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
    private readonly TextBox _local = new() { Width = 360, PlaceholderText = "Your copy of the file" };
    private readonly TextBox _remote = new() { Width = 360, PlaceholderText = "Name or full path on the devices" };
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
        var add = Ui.Button("New…", width: 90, icon: Glyph.Add);
        var remove = Ui.Button("Remove", width: 100, icon: Glyph.Delete);
        var now = Ui.Button("Back up now", primary: true, width: 140, icon: Glyph.Download);
        var compare = Ui.Button("Compare with previous", width: 190, icon: Glyph.List);
        var open = Ui.Button("Open folder", width: 120, icon: Glyph.Folder);
        add.Click += (_, _) => NewPlan();
        remove.Click += (_, _) =>
        {
            if (_plans.SelectedItems.Count == 0 || _plans.SelectedItems[0].Tag is not BackupPlan p) return;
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
            Shell.Reveal(folder);
        };
        _plans.SelectedIndexChanged += (_, _) => LoadCopies();
        _copies.DoubleClick += (_, _) => Compare();

        var lower = new SplitContainer { Dock = DockStyle.Fill, BackColor = Theme.Surface };
        lower.Panel1.Controls.Add(Ui.Card(_results));
        lower.Panel2.Controls.Add(Ui.Card(_copies));
        var plansCard = Ui.Card(_plans);
        plansCard.Dock = DockStyle.Top;
        plansCard.Height = 170;
        Controls.Add(lower);
        Controls.Add(DevicePicker.Row(compare, open));
        Controls.Add(_status);
        Controls.Add(plansCard);
        Controls.Add(DevicePicker.Row(add, remove, now));
        LoadPlans();
        _status.Text = "Copies stay on this PC. Backups run while VeraXfer is open.";
    }

    private void LoadPlans()
    {
        _plans.Items.Clear();
        foreach (var p in _manager.Settings.Backups)
            _plans.Items.Add(new ListViewItem(new[] { p.Name, p.Group, $"{p.EveryHours} h", p.LastRun?.ToString("g") ?? "never", p.Command }) { Tag = p });
        if (_plans.Items.Count > 0) _plans.Items[0].Selected = true;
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
        var group = manager.Settings.DeviceGroups.FirstOrDefault(g => g.Name == p.Group);
        var devices = DevicePicker.Members(manager, group);
        var results = new List<BackupResult>();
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
        _name = Field("Name", new TextBox { Text = "Lab configs" });
        _group = Field("Group", DevicePicker.Groups(manager));
        _preset = Field("Device type", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList });
        foreach (var p in ConfigBackup.Presets) _preset.Items.Add(p.Name);
        _command = Field("Command", new TextBox { Text = ConfigBackup.Presets[0].Command });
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
        var box = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, Font = new Font("Consolas", 10f), BorderStyle = BorderStyle.None, BackColor = Theme.Surface, WordWrap = false };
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
    private readonly TextBox _group = new() { Width = 240, Text = "Lab" };
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Top, Height = 26, ForeColor = Theme.Muted, BackColor = Theme.Surface };
    public int Added { get; private set; }

    public DeviceImportDialog(JobManager manager)
    {
        _manager = manager;
        DevicePicker.Window(this, "Import lab devices", 820, 520);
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
