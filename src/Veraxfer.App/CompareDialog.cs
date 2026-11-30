using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App;

/// <summary>This PC's folder against the server's: what is missing or different, and the two safe actions. Nothing is ever deleted.</summary>
internal sealed class CompareDialog : Form
{
    private readonly ListView _list = Ui.List(("File", 300), ("Result", 150), ("This PC", 100), ("Server", 100));
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Top, Height = 26, ForeColor = Theme.Muted, BackColor = Theme.Surface, AutoEllipsis = true };
    private readonly Button _upload = Ui.Button("Upload missing and changed", primary: true, width: 230, icon: Glyph.Upload);
    private readonly Button _fetch = Ui.Button("Get server-only files", width: 180, icon: Glyph.Download);
    private readonly Button _contents = Ui.Button("Check contents (SHA-256)", width: 200, icon: Glyph.Shield);
    private List<CompareRow> _rows;

    public CompareDialog(JobManager manager, IDeliveryTarget target, DestinationProfile here, string localFolder, IReadOnlyList<RemoteEntry> remote)
    {
        Text = $"Compare · {Path.GetFileName(localFolder.TrimEnd('\\'))} ↔ {here.Name}:{here.RemoteFolder}";
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(760, 500);
        MinimizeBox = false;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Surface);

        _rows = FolderCompare.BySize(new DirectoryInfo(localFolder).GetFiles(), remote);
        Show(_rows);
        _contents.Click += async (_, _) =>
        {
            _contents.Enabled = false;
            try
            {
                var progress = new Progress<string>(n => { if (!IsDisposed) _status.Text = "Checking " + n; });
                _rows = await FolderCompare.CheckContentsAsync(_rows, target, progress, CancellationToken.None);
                if (!IsDisposed) Show(_rows);
            }
            /* Any server error (SSH, FTP, network) stops the check and is shown. */
            catch (Exception ex)
            {
                if (!IsDisposed) _status.Text = "Check stopped: " + ex.Message;
            }
        };
        _upload.Click += (_, _) =>
        {
            var files = _rows.Where(r => r.State is CompareState.OnlyHere or CompareState.Different).Select(r => r.LocalPath!).ToList();
            foreach (var f in files) manager.AddUpload(f, new[] { here });
            _status.Text = $"{files.Count} upload{(files.Count == 1 ? "" : "s")} added to Transfers. Changed files are replaced safely (backed up first if the server is set to).";
            _upload.Enabled = false;
        };
        _fetch.Click += (_, _) =>
        {
            var files = _rows.Where(r => r.State == CompareState.OnlyThere).ToList();
            foreach (var r in files) manager.AddRemoteFetch(here, r.RemotePath!, localFolder);
            _status.Text = $"{files.Count} download{(files.Count == 1 ? "" : "s")} added to Transfers.";
            _fetch.Enabled = false;
        };

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 50, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 10, 0, 0), BackColor = Theme.Surface };
        bottom.Controls.AddRange(new Control[] { _upload, _fetch, _contents });
        Controls.Add(Ui.Card(_list));
        Controls.Add(_status);
        Controls.Add(bottom);
    }

    private void Show(IReadOnlyList<CompareRow> rows)
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var r in rows)
            _list.Items.Add(new ListViewItem(new[]
            {
                r.Name,
                r.State switch
                {
                    CompareState.Same => "same (SHA-256)",
                    CompareState.SameSize => "same size",
                    CompareState.Different => "different",
                    CompareState.OnlyHere => "only on this PC",
                    _ => "only on server",
                },
                r.LocalSize is { } l ? TransferRow.Format(l) : "",
                r.RemoteSize is { } s ? TransferRow.Format(s) : "",
            }) { ForeColor = r.State is CompareState.Same or CompareState.SameSize ? Theme.Muted : Theme.Text });
        _list.EndUpdate();
        int Count(params CompareState[] s) => rows.Count(r => s.Contains(r.State));
        var toUpload = Count(CompareState.OnlyHere, CompareState.Different);
        var toFetch = Count(CompareState.OnlyThere);
        _status.Text = $"{Count(CompareState.Same, CompareState.SameSize)} same · {Count(CompareState.Different)} different · " +
                       $"{Count(CompareState.OnlyHere)} only here · {toFetch} only on server (files only; subfolders aren't compared)";
        _upload.Text = $"Upload missing and changed ({toUpload})";
        _upload.Enabled = toUpload > 0;
        _fetch.Text = $"Get server-only files ({toFetch})";
        _fetch.Enabled = toFetch > 0;
        _contents.Enabled = Count(CompareState.SameSize) > 0;
    }
}
