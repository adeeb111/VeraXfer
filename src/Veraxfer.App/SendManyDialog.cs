using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App;

/// <summary>
/// One file to many servers or devices: pick a group or tick servers, how many at once, and optionally
/// send to the first few before the rest. Each one is verified on its own; History gets one report.
/// </summary>
internal sealed class SendManyDialog : Form
{
    private readonly JobManager _manager;
    private readonly TextField _file = new() { Width = 420, PlaceholderText = "File to send" };
    private readonly ComboBox _group = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
    private readonly ListView _servers = Ui.List(("Server", 220), ("Type", 70), ("Check", 200));
    private readonly NumericUpDown _atOnce = new() { Minimum = 1, Maximum = 32, Value = 4, Width = 64 };
    private readonly NumericUpDown _first = new() { Minimum = 0, Maximum = 32, Value = 0, Width = 64 };
    private readonly Label _count = new() { AutoSize = true, ForeColor = Theme.Muted, Padding = new Padding(8, 8, 0, 0) };

    public SendManyDialog(JobManager manager, string? file = null)
    {
        _manager = manager;
        Text = "Send to many";
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        Ui.SizeTo(this, 690, 560);
        MinimizeBox = false;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Surface);
        _file.Text = file ?? "";
        _servers.CheckBoxes = true;

        foreach (var p in manager.Settings.Destinations)
            _servers.Items.Add(new ListViewItem(new[]
            {
                p.Name, p.Protocol.ToString().ToUpperInvariant(),
                p.DeviceCheckCommand ?? (p.MinimumCheck == RemoteCheckLevel.Verified ? "SHA-256" : p.MinimumCheck.ToString()),
            }) { Tag = p });
        _servers.ItemChecked += (_, _) => Count();
        FillGroups();
        _group.SelectedIndexChanged += (_, _) =>
        {
            if (_group.SelectedItem is not DeviceGroup g) return;
            foreach (ListViewItem i in _servers.Items) i.Checked = g.Servers.Contains(((DestinationProfile)i.Tag!).Name, StringComparer.OrdinalIgnoreCase);
        };

        var browse = Ui.Button("Choose…", width: 100, icon: Glyph.Folder);
        browse.Click += (_, _) =>
        {
            using var pick = new OpenFileDialog { Title = "File to send" };
            if (pick.ShowDialog(this) == DialogResult.OK) _file.Text = pick.FileName;
        };
        var saveGroup = Ui.Button("Save as group…", width: 150);
        saveGroup.Click += (_, _) => SaveGroup();
        var deleteGroup = Ui.Button("Delete group", width: 120);
        deleteGroup.Click += (_, _) =>
        {
            if (_group.SelectedItem is not DeviceGroup g) return;
            if (MessageBox.Show(this, $"Delete the group {g.Name}? Its servers stay.", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            _manager.Settings.DeviceGroups.Remove(g);
            _manager.SaveSettings();
            FillGroups();
        };
        var send = Ui.Button("Send", primary: true, width: 110, icon: Glyph.Upload);
        send.Click += (_, _) => Send();

        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, BackColor = Theme.Surface };
        Row(top, "File", Flow(_file, browse));
        Row(top, "Group", Flow(_group, saveGroup, deleteGroup));
        var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 2, BackColor = Theme.Surface, Padding = new Padding(0, 10, 0, 0) };
        Row(bottom, "At once", Flow(_atOnce, Ui.Note("servers at the same time")));
        Row(bottom, "Try first", Flow(_first, Ui.Note("then the rest, only if all of these succeed (0 = all together)")));
        Row(bottom, "", Flow(send, _count));
        Controls.Add(Ui.Card(_servers));
        Controls.Add(top);
        Controls.Add(bottom);
        Count();
    }

    private static FlowLayoutPanel Flow(params Control[] c)
    {
        var f = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Theme.Surface, Margin = new Padding(0, 2, 0, 2) };
        f.Controls.AddRange(c);
        return f;
    }

    private static void Row(TableLayoutPanel t, string label, Control c)
    {
        t.Controls.Add(new Label { Text = label, AutoSize = true, ForeColor = Theme.Muted, Padding = new Padding(0, 10, 12, 0) });
        t.Controls.Add(c);
    }

    private List<DestinationProfile> Chosen() => _servers.CheckedItems.Cast<ListViewItem>().Select(i => (DestinationProfile)i.Tag!).ToList();

    private void Count() => _count.Text = $"{Chosen().Count} selected";

    private void FillGroups()
    {
        _group.Items.Clear();
        _group.Items.Add("(pick servers below)");
        foreach (var g in _manager.Settings.DeviceGroups) _group.Items.Add(g);
        _group.SelectedIndex = 0;
    }

    private void SaveGroup()
    {
        var chosen = Chosen();
        if (chosen.Count == 0) { MessageBox.Show(this, "Tick the servers for the group first.", Text); return; }
        using var dlg = new NameDialog("Save group", "Group name", _group.SelectedItem is DeviceGroup g ? g.Name : "Lab routers");
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var groups = _manager.Settings.DeviceGroups;
        var existing = groups.FirstOrDefault(x => x.Name.Equals(dlg.Value, StringComparison.OrdinalIgnoreCase));
        if (existing != null) existing.Servers = chosen.Select(c => c.Name).ToList();
        else groups.Add(new DeviceGroup { Name = dlg.Value, Servers = chosen.Select(c => c.Name).ToList() });
        _manager.SaveSettings();
        FillGroups();
        _group.SelectedItem = groups.First(x => x.Name.Equals(dlg.Value, StringComparison.OrdinalIgnoreCase));
    }

    private void Send()
    {
        var chosen = Chosen();
        if (!File.Exists(_file.Text)) { MessageBox.Show(this, "Choose a file that exists.", Text); return; }
        if (chosen.Count == 0) { MessageBox.Show(this, "Tick at least one server.", Text); return; }
        if (AfterCommands.Ask(this, chosen) is not { } run) return;
        _manager.AddUpload(_file.Text, chosen, maxAtOnce: (int)_atOnce.Value, tryFirst: (int)_first.Value, runAfterCommands: run);
        DialogResult = DialogResult.OK;
    }
}

/// <summary>Asks before servers that run a command after delivery do so (unless each was set to run without asking).</summary>
internal static class AfterCommands
{
    /// <summary>True: run them. False: send without running them. Null: don't send.</summary>
    public static bool? Ask(IWin32Window owner, IEnumerable<DestinationProfile> servers)
    {
        var asking = servers.Where(s => s.AfterCommand != null && !s.AfterCommandNoAsk).ToList();
        if (asking.Count == 0) return false;
        var list = string.Join("\n", asking.Take(8).Select(s => $"• {s.Name}: {s.AfterCommand}")) + (asking.Count > 8 ? "\n…" : "");
        return MessageBox.Show(owner, $"After the file is verified and in place, these servers will run:\n\n{list}\n\nYes: run them. No: send without running them.",
            "After delivery", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) switch
        {
            DialogResult.Yes => true,
            DialogResult.No => false,
            _ => null,
        };
    }
}
