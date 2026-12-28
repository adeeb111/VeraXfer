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
    private readonly Button _settings = Ui.Button("Services…", width: 110, icon: Glyph.Settings);
    private readonly List<CheckVerdict> _verdicts = new();
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Top, Height = 48, ForeColor = Theme.Muted, BackColor = Theme.Surface };

    public OnlineCheckDialog(JobManager manager, IReadOnlyList<TransferRecord> records)
    {
        Text = records.Count == 1 ? "Check online · " + records[0].FileName : $"Check online · {records.Count} files";
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        Ui.SizeTo(this, 860, 480);
        MinimizeBox = false;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Surface);

        _status.Height = LogicalToDeviceUnits(48);
        /* Said again after Services… has changed them: what this line says is what Start sends. */
        void SaySends()
        {
            var on = manager.Settings.OnlineChecks;
            var services = new List<string>();
            if (on.KnownFiles) services.Add("CIRCL (SHA-256)");
            if (on.Cve) services.Add("NVD (product name and version)");
            if (on.Osv) services.Add("OSV.dev (GitHub repository and tag)");
            if (on.MalwareBazaar) services.Add("MalwareBazaar (SHA-256)");
            if (on.VirusTotal) services.Add("VirusTotal (SHA-256)");
            _status.ForeColor = Theme.Muted;
            _status.Text = (services.Count == 0 ? "No services are turned on: press Services…" : "Sends: " + string.Join(" · ", services) + ".")
                           + " Files are never uploaded. Nothing is blocked or deleted: results only.";
        }
        SaySends();
        _list.DoubleClick += (_, _) => { if (_list.SelectedItems.Count == 1 && _list.SelectedItems[0].Tag is Uri link) Shell.OpenUrl(link); };

        _start.Click += async (_, _) =>
        {
            _start.Enabled = _settings.Enabled = false;
            _list.Items.Clear();
            _verdicts.Clear();
            try
            {
                using var http = Engine.Download.SoftwareCheck.CreateClient();
                string? Key(string name) => manager.Secrets.Get(name);
                foreach (var r in records)
                {
                    var facts = FileFacts.From(r);
                    if (facts.Sha256.Length != 64) Add(new CheckFinding(r.FileName, "VeraXfer", CheckVerdict.NotSetUp, "No SHA-256 was recorded for this file, so only the CVE check can run."));
                    List<CheckFinding> found;
                    try { found = await OnlineChecks.RunAsync(http, facts, manager.Settings.OnlineChecks, Key, CancellationToken.None); }
                    catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
                    {
                        found = new() { new CheckFinding(r.FileName, "VeraXfer", CheckVerdict.Error, ex.Message) };
                    }
                    if (IsDisposed) return;
                    foreach (var f in found) Add(f);
                }
                SayResult();
                _start.Text = "Again";
            }
            /* Whatever happened, it can be tried again. */
            finally { if (!IsDisposed) _start.Enabled = _settings.Enabled = true; }
        };

        _settings.Click += (_, _) => { using var dlg = new OnlineChecksSettingsDialog(manager); if (dlg.ShowDialog(this) == DialogResult.OK) SaySends(); };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 50, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 10, 0, 0), BackColor = Theme.Surface };
        bottom.FitsButtons();
        bottom.Controls.AddRange(new Control[] { _start, _settings });
        Controls.Add(Ui.Card(_list));
        Controls.Add(_status);
        Controls.Add(bottom);
    }

    /// <summary>The answer in one line: what was found, what couldn't be asked, and never "nothing flagged" when nothing was checked.</summary>
    private void SayResult()
    {
        int Of(CheckVerdict v) => _verdicts.Count(x => x == v);
        int bad = Of(CheckVerdict.KnownBad), possible = Of(CheckVerdict.Possible), failed = Of(CheckVerdict.Error);
        var clear = Of(CheckVerdict.KnownGood) + Of(CheckVerdict.NotFound);
        var parts = new List<string>();
        if (bad > 0) parts.Add($"{bad} known bad");
        if (possible > 0) parts.Add($"{possible} possible issue{(possible == 1 ? "" : "s")}");
        var missed = failed > 0 ? $" {failed} check{(failed == 1 ? "" : "s")} couldn't be done." : "";
        _status.Text = parts.Count > 0 ? $"Needs attention: {string.Join(" · ", parts)}.{missed} The files are untouched; decide yourself what to do."
            : clear > 0 ? $"Nothing flagged.{missed} That is not a guarantee: only reported problems can be found."
            : failed > 0 ? $"Nothing was checked.{missed} See Details, then try again."
            : "Nothing was checked: turn on a service, or add its key, under Services…";
        _status.ForeColor = bad > 0 ? Theme.Failure : possible > 0 || clear == 0 ? Theme.Warning : Theme.Muted;
    }

    private void Add(CheckFinding f)
    {
        _verdicts.Add(f.Verdict);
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
