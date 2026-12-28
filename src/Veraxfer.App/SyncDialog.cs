using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App;

/// <summary>
/// Sync this PC's folder to the server, whole tree, one way. Preview first; Run only acts on the previewed plan.
/// Removing is off by default; when on, files go into .veraxfer-removed/&lt;time&gt;/ on the server instead of being deleted.
/// </summary>
internal sealed class SyncDialog : Form
{
    private readonly ListView _list = Ui.List(("File", 360), ("Action", 150), ("Size", 100));
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Top, Height = 26, ForeColor = Theme.Muted, BackColor = Theme.Surface, AutoEllipsis = true };
    private readonly CheckBox _remove = new() { Text = "Also remove server files that aren't on this PC (moved to a backup folder, never deleted)", AutoSize = true, ForeColor = Theme.Text };
    /* On by default: a same-size edit (1.2.3 to 1.2.4) is a different file, and size alone would leave the old one on the server. */
    private readonly CheckBox _contents = new() { Text = "Compare same-size files by SHA-256 (slower)", AutoSize = true, ForeColor = Theme.Text, Checked = true };
    private readonly CheckBox _showSame = new() { Text = "Show unchanged", AutoSize = true, ForeColor = Theme.Muted };
    private readonly Button _preview = Ui.Button("Preview", primary: true, width: 110, icon: Glyph.Eye);
    private readonly Button _run = Ui.Button("Run", width: 110, icon: Glyph.Sync);
    private readonly SyncBar _bar = new() { Dock = DockStyle.Top, Height = 30 };
    private SyncPlan? _plan;
    private CancellationTokenSource? _busy;

    public SyncDialog(JobManager manager, IDeliveryTarget target, DestinationProfile server, string localFolder, string remoteFolder)
    {
        Text = $"Sync · {Path.GetFileName(localFolder.TrimEnd('\\'))} → {server.Name}:{remoteFolder}";
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        Ui.SizeTo(this, 760, 560);
        MinimizeBox = false;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Surface);
        _run.Enabled = false;
        _status.Height = LogicalToDeviceUnits(26);
        _bar.Height = LogicalToDeviceUnits(30);

        /* Any option change makes the preview stale: Run waits for a new one. */
        void Stale(object? s, EventArgs e) { _plan = null; _run.Enabled = false; _status.Text = "Click Preview to see what will happen."; }
        /* Closing stops a preview or run that is still going, so nothing keeps using the server's connection. */
        FormClosing += (_, _) => _busy?.Cancel();
        _remove.CheckedChanged += Stale;
        _contents.CheckedChanged += Stale;
        _showSame.CheckedChanged += (_, _) => { if (_plan != null) Show(_plan); };

        _preview.Click += async (_, _) =>
        {
            if (_busy != null) { _busy.Cancel(); return; }
            _busy = new CancellationTokenSource();
            _preview.Text = "Stop";
            /* The plan is made for these options: they hold still until it is there. */
            _run.Enabled = _remove.Enabled = _contents.Enabled = false;
            try
            {
                var progress = new Progress<string>(m => { if (!IsDisposed) _status.Text = m; });
                var plan = await FolderSync.PlanAsync(localFolder, remoteFolder, target, _remove.Checked, progress, _busy.Token);
                if (_contents.Checked) plan = await FolderSync.CheckContentsAsync(plan, target, progress, _busy.Token);
                _plan = plan;
                if (!IsDisposed) Show(plan);
            }
            catch (OperationCanceledException) { _status.Text = "Preview stopped."; }
            /* Any server error (SSH, FTP, network) or an odd name stops the preview and is shown. */
            catch (Exception ex) { if (!IsDisposed) _status.Text = "Preview stopped: " + ex.Message; }
            finally { _busy.Dispose(); _busy = null; if (!IsDisposed) { _preview.Text = "Preview"; _remove.Enabled = _contents.Enabled = true; } }
        };

        _run.Click += async (_, _) =>
        {
            if (_plan is not { } plan) return;
            var removes = plan.Count(SyncAction.Remove);
            if (removes > 0 && MessageBox.Show(this,
                    $"{removes} server file{(removes == 1 ? "" : "s")} will be moved into {FolderSync.RemovedFolder} on the server.\n\nNothing is deleted; you can move them back.",
                    "Sync", MessageBoxButtons.OKCancel, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            _run.Enabled = _preview.Enabled = _remove.Enabled = _contents.Enabled = false;
            try
            {
                _status.Text = "Making folders on the server…";
                await FolderSync.CreateFoldersAsync(plan, target, CancellationToken.None);
                var sends = plan.Steps.Where(s => s.Action is SyncAction.Upload or SyncAction.Replace).ToList();
                foreach (var s in sends) manager.AddUpload(s.LocalPath!, new[] { JobManager.WithFolder(server, s.RemoteDir) });
                var note = "";
                if (removes > 0)
                {
                    _status.Text = "Moving removed files aside…";
                    var (folder, moved) = await FolderSync.MoveAsideAsync(plan, remoteFolder, target, DateTime.UtcNow, CancellationToken.None);
                    note = $" · {moved} moved to {folder}";
                }
                _status.Text = $"{sends.Count} upload{(sends.Count == 1 ? "" : "s")} added to Transfers{note}.";
                _plan = null;
            }
            /* A server error part-way is shown; what was done stays done and a new preview shows the rest. */
            catch (Exception ex) { _status.Text = "Sync stopped: " + ex.Message; }
            finally { _preview.Enabled = _remove.Enabled = _contents.Enabled = true; }
        };

        var options = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Theme.Surface };
        options.Controls.AddRange(new Control[] { _remove, _contents, _showSame });
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 50, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 10, 0, 0), BackColor = Theme.Surface };
        bottom.FitsButtons();
        var cleanup = Ui.Button("Clean up backups…", width: 160, icon: Glyph.Delete);
        Ui.Tip(cleanup, "Delete old backup folders that sync left in .veraxfer-removed on the server.");
        cleanup.Click += (_, _) => { using var dlg = new CleanupDialog(target, remoteFolder); dlg.ShowDialog(this); };
        bottom.Controls.AddRange(new Control[] { _run, _preview, cleanup });
        Controls.Add(Ui.Card(_list));
        Controls.Add(_bar);
        Controls.Add(_status);
        Controls.Add(options);
        Controls.Add(bottom);
        _status.Text = "Nothing changes until you Preview and then Run.";
    }

    private void Show(SyncPlan plan)
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var s in plan.Steps.Where(s => _showSame.Checked || s.Action != SyncAction.Same).Take(5000))
            _list.Items.Add(new ListViewItem(new[]
            {
                s.Action == SyncAction.CreateFolder ? s.Relative + "/" : s.Relative,
                s.Action switch
                {
                    SyncAction.Upload => "new",
                    SyncAction.Replace => "replace",
                    SyncAction.CreateFolder => "new folder",
                    SyncAction.Remove => "move aside",
                    _ => "unchanged",
                },
                s.Size is { } n ? TransferRow.Format(n) : "",
            })
            {
                ForeColor = s.Action switch
                {
                    SyncAction.Same => Theme.Muted,
                    SyncAction.Remove => Theme.Warning,
                    _ => Theme.Text,
                },
            });
        _list.EndUpdate();
        _bar.Set(plan.Count(SyncAction.Upload), plan.Count(SyncAction.Replace), plan.Count(SyncAction.Same), plan.Count(SyncAction.Remove));
        var work = plan.Count(SyncAction.Upload) + plan.Count(SyncAction.Replace) + plan.Count(SyncAction.CreateFolder) + plan.Count(SyncAction.Remove);
        var notes = new List<string>();
        if (plan.Truncated) notes.Add("very large tree: cut short, nothing is moved aside");
        if (plan.SkippedNames > 0) notes.Add($"{plan.SkippedNames} odd server name{(plan.SkippedNames == 1 ? "" : "s")} skipped");
        _status.Text = work == 0 ? "Already in sync." : $"{work} change{(work == 1 ? "" : "s")} ready." + (notes.Count > 0 ? " (" + string.Join("; ", notes) + ")" : "");
        _run.Enabled = work > 0;
    }

    /// <summary>One thin bar: new · replace · unchanged · move aside, each its share of the files.</summary>
    private sealed class SyncBar : Control
    {
        private (int New, int Replace, int Same, int Remove) _n;

        public SyncBar() { DoubleBuffered = true; BackColor = Theme.Surface; }

        public void Set(int @new, int replace, int same, int remove) { _n = (@new, replace, same, remove); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var total = _n.New + _n.Replace + _n.Same + _n.Remove;
            var track = new Rectangle(0, 4, Width - 1, 6);
            using (var empty = new SolidBrush(Theme.CellEmpty)) g.FillRectangle(empty, track);
            if (total == 0) return;
            var x = 0f;
            void Part(int n, Color c)
            {
                if (n == 0) return;
                var w = track.Width * (float)n / total;
                using var b = new SolidBrush(c);
                g.FillRectangle(b, x, track.Y, Math.Max(w, 2f), track.Height);
                x += w;
            }
            Part(_n.New, Theme.Accent);
            Part(_n.Replace, Theme.AccentPressed);
            Part(_n.Same, Theme.Border);
            Part(_n.Remove, Theme.Warning);
            var text = $"{_n.New} new · {_n.Replace} replace · {_n.Same} unchanged" + (_n.Remove > 0 ? $" · {_n.Remove} move aside" : "");
            TextRenderer.DrawText(g, text, Theme.Small, new Point(0, 13), Theme.Muted, TextFormatFlags.NoPrefix);
        }
    }
}
