using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
using Veraxfer.Engine.Verify;

namespace Veraxfer.App;

/// <summary>
/// Certificate calendar: every certificate and CRL VeraXfer knows about (downloaded files, folders
/// you add, sites you watch), soonest expiry first, with a one-click re-download for files that came
/// from a web address. Reading only: nothing is installed or trusted.
/// </summary>
internal sealed class CertificatesView : Panel
{
    private readonly JobManager _manager;
    private readonly ListView _list = Ui.List(("Name", 230), ("Kind", 120), ("Expires", 110), ("Left", 90), ("Issued by", 180), ("Where", 300));
    private readonly Label _status = Ui.Note("");
    private const string WatchedFolder = "Watched folder";
    private readonly Action _enable;
    private bool _loading, _again;

    public CertificatesView(JobManager manager)
    {
        _manager = manager;
        BackColor = Theme.Background;
        var addFolder = Ui.Button("Watch a folder", width: 140, icon: Glyph.Folder);
        var addSite = Ui.Button("Watch a site", width: 130, icon: Glyph.Globe);
        var redownload = Ui.Button("Download again", width: 150, icon: Glyph.Download);
        var reveal = Ui.Button("Show file", width: 100);
        var remove = Ui.Button("Stop watching", width: 130);
        var refresh = Ui.Button("Refresh", width: 90);
        addFolder.Click += (_, _) =>
        {
            using var pick = new FolderBrowserDialog { UseDescriptionForTitle = true, Description = "Folder with certificates or CRLs to watch" };
            if (pick.ShowDialog(this) != DialogResult.OK) return;
            if (!_manager.Settings.Certificates.Folders.Contains(pick.SelectedPath, StringComparer.OrdinalIgnoreCase)) _manager.Settings.Certificates.Folders.Add(pick.SelectedPath);
            _manager.SaveSettings();
            _ = ReloadAsync();
        };
        addSite.Click += (_, _) =>
        {
            using var ask = new SecretPrompt("Site to watch (host or host:port, for example portal.example.com or 10.0.0.5:8443)", "Watch a site's certificate",
                "VeraXfer connects to it when this list refreshes and reads its certificate's dates. Nothing is sent.", "Watch", hidden: false);
            if (ask.ShowDialog(this) != DialogResult.OK) return;
            if (CertificateCalendar.SplitSite(ask.Secret).Host == null) { _status.Text = "That isn't a host name or address."; return; }
            if (!_manager.Settings.Certificates.Sites.Contains(ask.Secret.Trim(), StringComparer.OrdinalIgnoreCase)) _manager.Settings.Certificates.Sites.Add(ask.Secret.Trim());
            _manager.SaveSettings();
            _ = ReloadAsync();
        };
        redownload.Click += (_, _) =>
        {
            if (Selected() is not { FromUrl: { } url } e || !Uri.TryCreate(url, UriKind.Absolute, out var u)) { _status.Text = "Only files that came from a web address can be downloaded again."; return; }
            var folder = Path.GetDirectoryName(e.Source) is { } d && Directory.Exists(d) ? d : _manager.Settings.DefaultFolder;
            _manager.AddDownload(new DownloadRequest { Url = u, OutputFolder = folder, AutoFindHash = _manager.Settings.AutoFindHashes });
            _status.Text = $"Added to Transfers: {Path.GetFileName(e.Source)} again from {u.Host}. The new copy keeps the old one (it gets a (1) name).";
        };
        reveal.Click += (_, _) => { if (Selected() is { } e && File.Exists(e.Source)) Shell.Reveal(e.Source); };
        remove.Click += (_, _) =>
        {
            if (Selected() is not { } e) return;
            var w = _manager.Settings.Certificates;
            /* An unreachable site is listed with the text as typed (no port), so that counts too. */
            var gone = w.Sites.RemoveAll(s => s.Trim() == e.Source || (CertificateCalendar.SplitSite(s) is var (h, p) && $"{h}:{p}" == e.Source));
            var folders = w.Folders.Where(f => (e.Source.TrimEnd('\\') + "\\").StartsWith(f.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)).ToList();
            if (gone == 0 && folders.Count == 0) { MessageBox.Show(this, "This one comes from your downloads, not from a folder or site you watch.", "Stop watching"); return; }
            if (folders.Count > 0 && MessageBox.Show(this, $"Stop watching this whole folder?\n\n{string.Join("\n", folders)}", "Stop watching", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            w.Folders.RemoveAll(folders.Contains);
            _manager.SaveSettings();
            _ = ReloadAsync();
        };
        refresh.Click += (_, _) => _ = ReloadAsync();
        var buttons = Ui.Row();
        buttons.Controls.AddRange(new Control[] { addFolder, addSite, redownload, reveal, remove, refresh });
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        top.Controls.Add(Ui.Note("Certificates and revocation lists from your downloads, folders you watch and sites you watch, soonest expiry first. You're reminded 30, 7 and 1 days before."));
        top.Controls.Add(buttons);
        top.Controls.Add(_status);
        Controls.Add(Ui.Card(_list));
        Controls.Add(top);
        /* Each button only where it can do something. */
        _enable = () =>
        {
            var e = Selected();
            remove.Enabled = e != null;
            reveal.Enabled = e != null && e.Kind != WatchedFolder && Path.IsPathRooted(e.Source);
            redownload.Enabled = e?.FromUrl != null;
        };
        _list.SelectedIndexChanged += (_, _) => _enable();
        _enable();
        VisibleChanged += (_, _) => { if (Visible) _ = ReloadAsync(); };
    }

    private CertEntry? Selected() => _list.SelectedItems.Count == 0 ? null : _list.SelectedItems[0].Tag as CertEntry;

    /// <summary>Everything to show: downloaded certificate files, watched folders (two levels, 2,000 files at most), watched sites.</summary>
    public static async Task<List<CertEntry>> CollectAsync(JobManager manager, CancellationToken ct)
    {
        var entries = new List<CertEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await Task.Run(() =>
        {
            foreach (var r in manager.History.All.Where(r => r.LocalPath != null && CertificateCalendar.LooksLikeCertificate(r.LocalPath)).Take(2000))
                if (File.Exists(r.LocalPath) && seen.Add(r.LocalPath!))
                    entries.AddRange(CertificateCalendar.ReadFile(r.LocalPath!, r.Source.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? r.Source : null));
            foreach (var folder in manager.Settings.Certificates.Folders)
            {
                /* A folder with nothing in it, or that isn't there now, has a line of its own: you see it is watched and can stop it. */
                void Alone() => entries.Add(new CertEntry(folder, Path.GetFileName(folder.TrimEnd('\\')) is { Length: > 0 } name ? name : folder, WatchedFolder, DateTime.MaxValue, null, null, null));
                if (!Directory.Exists(folder)) { Alone(); continue; }
                var before = entries.Count;
                var known = false;
                var files = Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true })
                    .Where(CertificateCalendar.LooksLikeCertificate).Take(2000);
                foreach (var f in files)
                    if (seen.Add(f)) entries.AddRange(CertificateCalendar.ReadFile(f));
                    else known = true;
                if (entries.Count == before && !known) Alone();
            }
        }, ct);
        foreach (var site in manager.Settings.Certificates.Sites.Take(100))
        {
            var e = await CertificateCalendar.ReadSiteAsync(site, ct);
            entries.Add(e ?? new CertEntry(site, site, "Site certificate", DateTime.MaxValue, null, null, null));
        }
        return entries.OrderBy(e => e.Expires).ToList();
    }

    public async Task ReloadAsync()
    {
        /* Something added while it reads: it reads once more afterwards, or the new one wouldn't show. */
        if (_loading) { _again = true; return; }
        _loading = true;
        _status.Text = "Reading certificates…";
        try
        {
            var entries = await CollectAsync(_manager, CancellationToken.None);
            if (IsDisposed) return;
            var now = DateTime.Now;
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var e in entries)
            {
                var unknown = e.Expires == DateTime.MaxValue;
                var left = unknown ? 0 : e.DaysLeft(now);
                var item = new ListViewItem(new[]
                {
                    e.Name, e.Kind, unknown ? "" : e.Expires.ToString("yyyy-MM-dd"),
                    e.Kind == WatchedFolder ? (Directory.Exists(e.Source) ? "none found" : "not there") : unknown ? "unreachable" : left < 0 ? $"expired {-left} d ago" : $"{left} days",
                    e.Issuer ?? "", e.Source,
                }) { Tag = e, UseItemStyleForSubItems = false, ToolTipText = e.Source };
                item.SubItems[3].ForeColor = unknown ? Theme.Muted : left <= 7 ? Theme.Failure : left <= 30 ? Theme.Warning : Theme.Success;
                _list.Items.Add(item);
            }
            _list.EndUpdate();
            _enable();
            var soon = entries.Count(e => e.Expires != DateTime.MaxValue && e.DaysLeft(now) <= 30);
            _status.Text = entries.Count == 0 ? "Nothing yet: download a certificate, or watch a folder or a site."
                : soon > 0 ? $"{soon} expire within 30 days (or already have)." : $"{entries.Count} watched; none expire within 30 days.";
        }
        /* Whatever fails is said here, never left as "Reading certificates…". */
        catch (Exception ex) { if (!IsDisposed) _status.Text = "Couldn't read the certificates: " + ex.Message; }
        finally { _loading = false; }
        if (_again && !IsDisposed) { _again = false; await ReloadAsync(); }
    }
}
