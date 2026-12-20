using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
using Veraxfer.Engine.Verify;

namespace Veraxfer.App;

/// <summary>
/// Look downloaded files up online, only after Start. It reports; it never blocks, moves or deletes.
/// The list above Start says exactly what will be sent; files themselves are never uploaded.
/// </summary>
internal sealed class OnlineCheckDialog : Form
{
    private readonly ListView _list = Ui.List(("File", 170), ("Service", 140), ("Result", 110), ("Details", 420));
    private readonly Button _start = Ui.Button("Start", primary: true, width: 100, icon: Glyph.Shield);
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Top, Height = 48, ForeColor = Theme.Muted, BackColor = Theme.Surface };

    public OnlineCheckDialog(JobManager manager, IReadOnlyList<TransferRecord> records)
    {
        Text = records.Count == 1 ? "Check online · " + records[0].FileName : $"Check online · {records.Count} files";
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(860, 480);
        MinimizeBox = false;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Surface);

        var s = manager.Settings.OnlineChecks;
        var services = new List<string>();
        if (s.KnownFiles) services.Add("CIRCL (SHA-256)");
        if (s.Cve) services.Add("NVD (product name and version)");
        if (s.Osv) services.Add("OSV.dev (GitHub repository and tag)");
        if (s.MalwareBazaar) services.Add("MalwareBazaar (SHA-256)");
        if (s.VirusTotal) services.Add("VirusTotal (SHA-256)");
        _status.Text = (services.Count == 0 ? "No services are turned on (Settings › Online checks)." : "Sends: " + string.Join(" · ", services) + ".")
                       + " Files are never uploaded. Nothing is blocked or deleted: results only.";
        _list.DoubleClick += (_, _) => { if (_list.SelectedItems.Count == 1 && _list.SelectedItems[0].Tag is Uri link) Shell.OpenUrl(link); };

        _start.Click += async (_, _) =>
        {
            _start.Enabled = false;
            _list.Items.Clear();
            using var http = Engine.Download.SoftwareCheck.CreateClient();
            string? Key(string name) => manager.Secrets.Get(name);
            foreach (var r in records)
            {
                var facts = FileFacts.From(r);
                if (facts.Sha256.Length != 64) Add(new CheckFinding(r.FileName, "VeraXfer", CheckVerdict.NotSetUp, "No SHA-256 was recorded for this file, so only the CVE check can run."));
                List<CheckFinding> found;
                try { found = await OnlineChecks.RunAsync(http, facts, s, Key, CancellationToken.None); }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
                {
                    found = new() { new CheckFinding(r.FileName, "VeraXfer", CheckVerdict.Error, ex.Message) };
                }
                if (IsDisposed) return;
                foreach (var f in found) Add(f);
            }
            var bad = _list.Items.Cast<ListViewItem>().Count(i => i.SubItems[2].Text == "Known bad");
            _status.Text = bad > 0 ? $"{bad} result{(bad == 1 ? "" : "s")} need attention. The files are untouched; decide yourself what to do."
                                   : "Done. Nothing flagged — which is not a guarantee: only reported problems can be found.";
            _status.ForeColor = bad > 0 ? Theme.Failure : Theme.Muted;
            _start.Text = "Again";
            _start.Enabled = true;
        };

        var settings = Ui.Button("Services…", width: 110, icon: Glyph.Settings);
        settings.Click += (_, _) => { using var dlg = new OnlineChecksSettingsDialog(manager); dlg.ShowDialog(this); };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 50, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 10, 0, 0), BackColor = Theme.Surface };
        bottom.Controls.AddRange(new Control[] { _start, settings });
        Controls.Add(Ui.Card(_list));
        Controls.Add(_status);
        Controls.Add(bottom);
    }

    private void Add(CheckFinding f)
    {
        var (word, colour) = f.Verdict switch
        {
            CheckVerdict.KnownBad => ("Known bad", Theme.Failure),
            CheckVerdict.Possible => ("Possible", Theme.Warning),
            CheckVerdict.KnownGood => ("Known file", Theme.Success),
            CheckVerdict.NotFound => ("Not found", Theme.Muted),
            CheckVerdict.NotSetUp => ("Not set up", Theme.Muted),
            CheckVerdict.OpenInBrowser => ("Open", Theme.Accent),
            _ => ("Couldn't check", Theme.Muted),
        };
        var item = new ListViewItem(new[] { f.File, f.Service, word, f.Text }) { Tag = f.Link, ToolTipText = f.Text, UseItemStyleForSubItems = false };
        item.SubItems[2].ForeColor = colour;
        _list.Items.Add(item);
    }
}

/// <summary>Which services run, the optional keys (kept encrypted, only if you choose), and your own sites.</summary>
internal sealed class OnlineChecksSettingsDialog : FormDialog
{
    private readonly JobManager _manager;
    private readonly CheckBox _circl, _cve, _osv, _mb, _vt, _rememberKeys;
    private readonly TextBox _mbKey, _vtKey, _sites;

    public OnlineChecksSettingsDialog(JobManager manager) : base("Online checks", 640, 560)
    {
        _manager = manager;
        var s = manager.Settings.OnlineChecks;
        _circl = Field("Free, no key", new CheckBox { AutoSize = true, Checked = s.KnownFiles, Text = "CIRCL hashlookup: is it a known file (vendor releases, NSRL)?" });
        _cve = Field("", new CheckBox { AutoSize = true, Checked = s.Cve, Text = "CVE (NVD): issues mentioning the program's name and version" });
        _osv = Field("", new CheckBox { AutoSize = true, Checked = s.Osv, Text = "OSV.dev: known issues for GitHub release files" });
        _mb = Field("With your key", new CheckBox { AutoSize = true, Checked = s.MalwareBazaar, Text = "MalwareBazaar: is it known malware? (free key at bazaar.abuse.ch)" });
        _mbKey = Field("MalwareBazaar key", new TextField { UseSystemPasswordChar = true, PlaceholderText = KeySaved(OnlineCheckSettings.MalwareBazaarKey) ? "saved (type to replace)" : "Auth-Key" });
        _vt = Field("", new CheckBox { AutoSize = true, Checked = s.VirusTotal, Text = "VirusTotal: what antivirus engines say (hash only; check its terms for work use)" });
        _vtKey = Field("VirusTotal key", new TextField { UseSystemPasswordChar = true, PlaceholderText = KeySaved(OnlineCheckSettings.VirusTotalKey) ? "saved (type to replace)" : "API key" });
        _rememberKeys = Field("", new CheckBox { AutoSize = true, Checked = true, Text = "Remember keys on this PC (encrypted); otherwise for this session only" });
        _sites = Field("Your own sites", new TextField
        {
            Multiline = true, Height = 90, ScrollBars = ScrollBars.Vertical,
            Text = string.Join(Environment.NewLine, s.Sites.Select(x => $"{x.Name} | {x.Template}")),
            PlaceholderText = "One per line:  Name | https://site.example/lookup?hash={sha256}",
        });
        Field("", Ui.Note("Your sites open in the browser with {sha256}, {name}, {product} or {version} filled in. Only https addresses."));
    }

    private bool KeySaved(string key) => _manager.Secrets is SecretBroker b && b.IsSaved(key);

    protected override bool Validate(out string message)
    {
        message = "";
        var sites = new List<CheckSite>();
        foreach (var line in _sites.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(20))
        {
            var bar = line.IndexOf('|');
            var site = bar > 0 ? new CheckSite { Name = line[..bar].Trim(), Template = line[(bar + 1)..].Trim() } : null;
            if (site == null || site.Name.Length is 0 or > 40 || !CheckSite.Valid(site.Template))
            {
                message = $"\"{line}\" isn't Name | https://address";
                return false;
            }
            sites.Add(site);
        }
        var s = _manager.Settings.OnlineChecks;
        s.KnownFiles = _circl.Checked;
        s.Cve = _cve.Checked;
        s.Osv = _osv.Checked;
        s.MalwareBazaar = _mb.Checked;
        s.VirusTotal = _vt.Checked;
        s.Sites = sites;
        if (_manager.Secrets is SecretBroker broker)
        {
            if (_mbKey.Text.Trim().Length > 0) broker.Keep(OnlineCheckSettings.MalwareBazaarKey, _mbKey.Text.Trim(), _rememberKeys.Checked);
            if (_vtKey.Text.Trim().Length > 0) broker.Keep(OnlineCheckSettings.VirusTotalKey, _vtKey.Text.Trim(), _rememberKeys.Checked);
        }
        _manager.SaveSettings();
        return true;
    }
}
