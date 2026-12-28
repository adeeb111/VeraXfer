using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;

namespace Veraxfer.App;

/// <summary>
/// The backup folders sync left in .veraxfer-removed on the server. Ones older than 30 days are ticked;
/// nothing is deleted until Delete is pressed and confirmed.
/// </summary>
internal sealed class CleanupDialog : Form
{
    private readonly ListView _list = Ui.List(("Moved aside", 170), ("Files", 80), ("Size", 110), ("Folder", 300));
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Top, Height = 26, ForeColor = Theme.Muted, BackColor = Theme.Surface, AutoEllipsis = true };
    private readonly Button _delete = Ui.Button("Delete ticked", width: 140, icon: Glyph.Delete);

    public CleanupDialog(IDeliveryTarget target, string remoteRoot)
    {
        Text = "Clean up sync backups";
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        Ui.SizeTo(this, 700, 420);
        MinimizeBox = false;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Surface);
        _list.CheckBoxes = true;
        _delete.Enabled = false;
        _status.Height = LogicalToDeviceUnits(26);
        var busy = false;
        _list.ItemChecked += (_, _) => _delete.Enabled = !busy && _list.CheckedItems.Count > 0;

        Shown += async (_, _) =>
        {
            _status.Text = "Reading the server…";
            try
            {
                var batches = await FolderSync.ListRemovedAsync(target, remoteRoot, CancellationToken.None);
                var old = FolderSync.OlderThan(batches, DateTime.UtcNow, TimeSpan.FromDays(30)).ToHashSet();
                _list.BeginUpdate();
                foreach (var b in batches)
                    _list.Items.Add(new ListViewItem(new[] { b.TakenUtc.ToLocalTime().ToString("g"), b.Files.ToString(), TransferRow.Format(b.Bytes), b.Path })
                    { Tag = b, Checked = old.Contains(b) });
                _list.EndUpdate();
                _status.Text = batches.Count == 0 ? "No sync backups here." : $"{batches.Count} backup{(batches.Count == 1 ? "" : "s")}; ones older than 30 days are ticked.";
            }
            /* Any server error (SSH, FTP, network) is shown; nothing was changed. */
            catch (Exception ex) { _status.Text = "Couldn't read the backups: " + ex.Message; }
        };

        _delete.Click += async (_, _) =>
        {
            var chosen = _list.CheckedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<FolderSync.RemovedBatch>().ToList();
            var files = chosen.Sum(b => b.Files);
            if (MessageBox.Show(this, $"Permanently delete {chosen.Count} backup folder{(chosen.Count == 1 ? "" : "s")} ({files} file{(files == 1 ? "" : "s")}) from the server?\n\nThis can't be undone.",
                    Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            /* What is being deleted is what was asked about: the ticks hold still until it is done. */
            busy = true;
            _delete.Enabled = _list.Enabled = false;
            var done = 0;
            try
            {
                foreach (var b in chosen)
                {
                    _status.Text = "Deleting " + b.Path;
                    done += await FolderSync.DeleteBatchAsync(target, remoteRoot, b, CancellationToken.None);
                    _list.Items.Remove(_list.Items.Cast<ListViewItem>().First(i => Equals(i.Tag, b)));
                }
                _status.Text = $"Deleted {done} file{(done == 1 ? "" : "s")}.";
            }
            /* Stopped part-way: what was deleted is gone, the rest stays and is still listed. */
            catch (Exception ex) { _status.Text = $"Stopped after {done} file{(done == 1 ? "" : "s")}: {ex.Message}"; }
            finally
            {
                busy = false;
                if (!IsDisposed) { _list.Enabled = true; _delete.Enabled = _list.CheckedItems.Count > 0; }
            }
        };

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 50, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 10, 0, 0), BackColor = Theme.Surface };
        bottom.FitsButtons();
        bottom.Controls.Add(_delete);
        Controls.Add(Ui.Card(_list));
        Controls.Add(_status);
        Controls.Add(bottom);
    }
}
