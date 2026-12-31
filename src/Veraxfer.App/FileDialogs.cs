using System.Drawing;
using Microsoft.Win32;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App;

/// <summary>
/// Asks for one file or folder name (rename, new folder). Slashes and control characters are refused here; for a name
/// on this PC also everything Windows can't take in a name (':', '*', device names…), so it can't point anywhere else.
/// </summary>
internal sealed class NameDialog : FormDialog
{
    private readonly TextBox _name;
    private readonly bool _local;

    public string Value => _name.Text.Trim();

    public NameDialog(string title, string label, string initial, bool local = false) : base(title, 460, 120)
    {
        _local = local;
        Ok.Text = "OK";
        _name = Field(label, new TextField { Text = initial, Width = 260 });
        Shown += (_, _) =>
        {
            /* Select the name without its extension, like Explorer, so typing replaces just that. */
            var dot = initial.LastIndexOf('.');
            _name.Select(0, dot > 0 ? dot : initial.Length);
            _name.Focus();
        };
    }

    protected override bool Validate(out string message)
    {
        message = "";
        var v = Value;
        if (_local && LocalNames.Problem(v) is { } problem) { message = problem; return false; }
        if (v.Length == 0) { message = "Type a name."; return false; }
        if (v is "." or ".." || v.IndexOfAny(new[] { '/', '\\' }) >= 0 || v.Any(char.IsControl)) { message = "Use a name without / \\ or control characters."; return false; }
        if (v.Length > 255) { message = "That name is too long."; return false; }
        return true;
    }
}

/// <summary>Unix permissions for a server file or folder: nine boxes, the number, and "apply inside" for folders.</summary>
internal sealed class PermissionsDialog : FormDialog
{
    private readonly CheckBox[] _bits = new CheckBox[9];
    private readonly TextBox _octal;
    private readonly CheckBox _inside;
    private bool _syncing;

    public int Mode { get; private set; }
    public bool Inside => _inside.Checked;

    public PermissionsDialog(RemoteEntry entry) : base($"Permissions · {entry.Name}", 470, 280)
    {
        Ok.Text = "Apply";
        Mode = entry.Mode ?? (entry.IsDirectory ? 0x1ED : 0x1A4);
        var grid = new TableLayoutPanel { ColumnCount = 4, RowCount = 4, AutoSize = true, BackColor = Theme.Surface };
        string[] who = { "Owner", "Group", "Others" };
        string[] what = { "Read", "Write", "Run" };
        grid.Controls.Add(new Label { AutoSize = true }, 0, 0);
        for (var c = 0; c < 3; c++) grid.Controls.Add(new Label { Text = what[c], AutoSize = true, ForeColor = Theme.Muted, Padding = new Padding(0, 0, 10, 4) }, c + 1, 0);
        for (var r = 0; r < 3; r++)
        {
            grid.Controls.Add(new Label { Text = who[r], AutoSize = true, Padding = new Padding(0, 4, 14, 0) }, 0, r + 1);
            for (var c = 0; c < 3; c++)
            {
                var bit = r * 3 + c;
                var box = new CheckBox { AutoSize = true, Checked = (Mode & (0x100 >> bit)) != 0 };
                box.CheckedChanged += (_, _) => FromBoxes();
                _bits[bit] = box;
                grid.Controls.Add(box, c + 1, r + 1);
            }
        }
        Field("Who can", grid);
        _octal = Field("Number", new TextField { Width = 80, Text = Convert.ToString(Mode, 8).PadLeft(3, '0') });
        _octal.TextChanged += (_, _) => FromText();
        _inside = Field("", new CheckBox
        {
            Text = "Also everything inside (files keep Run only if they had it)",
            AutoSize = true,
            Visible = entry.IsDirectory && !entry.IsLink,
        });
    }

    private void FromBoxes()
    {
        if (_syncing) return;
        _syncing = true;
        Mode = 0;
        for (var i = 0; i < 9; i++) if (_bits[i].Checked) Mode |= 0x100 >> i;
        _octal.Text = Convert.ToString(Mode, 8).PadLeft(3, '0');
        _syncing = false;
    }

    private void FromText()
    {
        if (_syncing || RemoteFiles.ParseMode(_octal.Text) is not { } m) return;
        _syncing = true;
        Mode = m;
        for (var i = 0; i < 9; i++) _bits[i].Checked = (m & (0x100 >> i)) != 0;
        _syncing = false;
    }

    protected override bool Validate(out string message)
    {
        message = "";
        if (RemoteFiles.ParseMode(_octal.Text) is null) { message = "Use three digits 0-7, like 644."; return false; }
        return true;
    }
}

/// <summary>Finds saved sites in FileZilla, WinSCP and PuTTY on this PC and lets you tick which to add. Passwords are never read.</summary>
internal sealed class ImportSitesDialog : Form
{
    private readonly ListView _list = Ui.List(("Name", 220), ("From", 90), ("Type", 70), ("Server", 260));
    private readonly JobManager _manager;

    public int Added { get; private set; }

    public ImportSitesDialog(JobManager manager)
    {
        _manager = manager;
        Text = "Import servers";
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        Ui.SizeTo(this, 700, 440);
        MinimizeBox = false;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Surface);
        _list.CheckBoxes = true;

        var found = new List<(DestinationProfile Site, string From)>();
        void Take(string from, IEnumerable<DestinationProfile> sites) { foreach (var s in sites) found.Add((s, from)); }
        var problems = new List<string>();
        try
        {
            var fz = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileZilla", "sitemanager.xml");
            if (!OperatingSystem.IsWindows()) fz = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "filezilla", "sitemanager.xml");
            if (File.Exists(fz) && new FileInfo(fz).Length < 20_000_000) Take("FileZilla", SiteImport.FromFileZilla(File.ReadAllText(fz)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException) { problems.Add("FileZilla: " + ex.Message); }
        try
        {
            Take("WinSCP", ReadRegistry(@"Software\Martin Prikryl\WinSCP 2\Sessions", SiteImport.FromWinScp));
            var ini = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinSCP.ini");
            if (File.Exists(ini) && new FileInfo(ini).Length < 20_000_000) Take("WinSCP", SiteImport.FromWinScpIni(File.ReadAllText(ini)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { problems.Add("WinSCP: " + ex.Message); }
        try { Take("PuTTY", ReadRegistry(@"Software\SimonTatham\PuTTY\Sessions", SiteImport.FromPutty)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { problems.Add("PuTTY: " + ex.Message); }

        var fresh = SiteImport.Merge(_manager.Settings.Destinations, found.Select(f => f.Site)).ToHashSet();
        foreach (var (site, from) in found.Where(f => fresh.Contains(f.Site)))
            _list.Items.Add(new ListViewItem(new[] { site.Name, from, site.Protocol.ToString().ToUpperInvariant(), $"{site.Username}@{site.Host}:{site.Port}{(site.RemoteFolder != "/" ? " " + site.RemoteFolder : "")}" })
            { Tag = site, Checked = true });

        var note = Ui.Note(_list.Items.Count == 0
            ? "No new servers found in FileZilla, WinSCP or PuTTY." + (problems.Count > 0 ? " " + string.Join(" ", problems) : "")
            : $"{_list.Items.Count} server{(_list.Items.Count == 1 ? "" : "s")} found. Passwords aren't imported: VeraXfer asks the first time you connect.");
        note.Dock = DockStyle.Top;
        var add = Ui.Button("Add ticked", primary: true, width: 120);
        add.Enabled = _list.Items.Count > 0;
        add.Click += (_, _) =>
        {
            foreach (var p in _list.CheckedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<DestinationProfile>())
            {
                _manager.Settings.Destinations.Add(p);
                Added++;
            }
            _manager.SaveSettings();
            DialogResult = DialogResult.OK;
        };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 50, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 10, 0, 0), BackColor = Theme.Surface };
        bottom.FitsButtons();
        bottom.Controls.Add(add);
        Controls.Add(Ui.Card(_list));
        Controls.Add(note);
        Controls.Add(bottom);
    }

    /// <summary>Each subkey is one saved site; only string and number values are read.</summary>
    private static IEnumerable<DestinationProfile> ReadRegistry(string path, Func<string, IReadOnlyDictionary<string, string>, DestinationProfile?> make)
    {
        if (!OperatingSystem.IsWindows())
        {
            /* PuTTY for Linux keeps each session in a file of its own, "Name=value" on each line. */
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".putty", "sessions");
            if (!path.Contains("PuTTY", StringComparison.Ordinal) || !Directory.Exists(folder)) yield break;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles().Where(f => f.Length < 1_000_000).Take(SiteImport.MaxSites))
            {
                var lines = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in File.ReadLines(file.FullName))
                    if (line.IndexOf('=', StringComparison.Ordinal) is > 0 and var at && !line[..at].Contains("Password", StringComparison.OrdinalIgnoreCase)) lines[line[..at]] = line[(at + 1)..];
                if (make(file.Name, lines) is { } site) yield return site;
            }
            yield break;
        }
        using var root = Registry.CurrentUser.OpenSubKey(path);
        if (root == null) yield break;
        foreach (var name in root.GetSubKeyNames().Take(SiteImport.MaxSites))
        {
            using var key = root.OpenSubKey(name);
            if (key == null) continue;
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in key.GetValueNames())
            {
                /* Password values are skipped by name, so they never enter VeraXfer's memory. */
                if (v.Contains("Password", StringComparison.OrdinalIgnoreCase)) continue;
                if (key.GetValue(v) is string or int) values[v] = Convert.ToString(key.GetValue(v), System.Globalization.CultureInfo.InvariantCulture) ?? "";
            }
            if (make(name, values) is { } p) yield return p;
        }
    }
}
