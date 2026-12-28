using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Verify;

namespace Veraxfer.App;

/// <summary>Makes a SHA256SUMS list for a folder, or checks one: progress, then a summary bar and the files that did not match.</summary>
internal sealed class ChecksumDialog : Form
{
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Top, Height = 28, ForeColor = Theme.Muted, BackColor = Theme.Surface, AutoEllipsis = true };
    private readonly SummaryBar _bar = new() { Dock = DockStyle.Top, Height = 34 };
    private readonly ListView _list = Ui.List(("File", 380), ("Result", 120), ("SHA-256 found", 260)).MakesRoom();
    private readonly CancellationTokenSource _stop = new();

    private ChecksumDialog(string title)
    {
        Text = title;
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        Ui.SizeTo(this, 800, 460);
        _status.Height = LogicalToDeviceUnits(28);
        _bar.Height = LogicalToDeviceUnits(34);
        MinimizeBox = false;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Surface);
        Controls.Add(Ui.Card(_list));
        Controls.Add(_bar);
        Controls.Add(_status);
        /* Closing stops the hashing; the token is released with the form. */
        FormClosed += (_, _) => _stop.Cancel();
        Disposed += (_, _) => _stop.Dispose();
    }

    private void Progress(string file) { if (!IsDisposed) _status.Text = "Hashing " + file; }

    /// <summary>Asks for a folder, writes SHA256SUMS into it, then shows what it wrote.</summary>
    public static async Task MakeAsync(IWin32Window owner)
    {
        using var pick = new FolderBrowserDialog { UseDescriptionForTitle = true, Description = "Folder to make a SHA256SUMS list for" };
        if (pick.ShowDialog(owner) != DialogResult.OK) return;
        var target = Path.Combine(pick.SelectedPath, ChecksumList.DefaultName);
        if (File.Exists(target) && MessageBox.Show(owner, $"{ChecksumList.DefaultName} already exists in that folder. Replace it?", "Checksum list",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        using var dlg = new ChecksumDialog("Make checksum list");
        dlg.Show(owner);
        try
        {
            var text = await ChecksumList.MakeAsync(pick.SelectedPath, new Progress<string>(dlg.Progress), dlg._stop.Token, skip: target);
            Veraxfer.Engine.Store.SafeFile.WriteAllBytesAtomic(target, System.Text.Encoding.UTF8.GetBytes(text));
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines.Take(2000)) dlg._list.Items.Add(new ListViewItem(new[] { line[66..], "Listed", line[..64] }));
            dlg._status.Text = $"Wrote {target}";
            dlg._bar.Set(lines.Length, 0, 0);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (!dlg.IsDisposed) { dlg._status.Text = "Stopped: " + ex.Message; dlg._status.ForeColor = Theme.Failure; }
        }
        if (!dlg.IsDisposed) { dlg.Hide(); dlg.ShowDialog(owner); }
    }

    /// <summary>Asks for a list and checks every file it names against the files next to it.</summary>
    public static async Task CheckAsync(IWin32Window owner, string? listPath = null)
    {
        if (listPath == null)
        {
            using var open = new OpenFileDialog { Title = "Choose a checksum list", Filter = "Checksum list (SHA256SUMS, *.sha256, *.txt)|SHA256SUMS*;*.sha256;*.txt;*.sums|All files|*.*" };
            if (open.ShowDialog(owner) != DialogResult.OK) return;
            listPath = open.FileName;
        }
        using var dlg = new ChecksumDialog("Check checksum list");
        dlg.Show(owner);
        try
        {
            var problems = new List<string>();
            var results = await ChecksumList.CheckAsync(listPath, new Progress<string>(dlg.Progress), dlg._stop.Token, problems);
            if (dlg.IsDisposed) return;
            /* Problems first: the files that need attention are at the top. */
            foreach (var r in results.OrderBy(r => r.State == SumState.Match).ThenBy(r => r.Path, StringComparer.Ordinal).Take(5000))
                dlg._list.Items.Add(new ListViewItem(new[]
                {
                    r.Path,
                    r.State switch { SumState.Match => "Matches", SumState.Mismatch => "Different", SumState.Missing => "Missing", _ => "Not readable" },
                    r.Actual ?? "",
                }) { ForeColor = r.State == SumState.Match ? Theme.Text : Theme.Failure });
            var bad = results.Count(r => r.State != SumState.Match);
            dlg._status.Text = (bad == 0 ? $"All {results.Count} files match." : $"{bad} of {results.Count} files do not match.")
                               + (problems.Count > 0 ? $" {problems.Count} lines skipped ({problems[0]})." : "");
            dlg._status.ForeColor = bad == 0 && problems.Count == 0 ? Theme.Muted : Theme.Failure;
            dlg._bar.Set(results.Count(r => r.State == SumState.Match), results.Count(r => r.State == SumState.Mismatch), results.Count(r => r.State is SumState.Missing or SumState.Unreadable));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (!dlg.IsDisposed) { dlg._status.Text = "Could not check: " + ex.Message; dlg._status.ForeColor = Theme.Failure; }
        }
        if (!dlg.IsDisposed) { dlg.Hide(); dlg.ShowDialog(owner); }
    }

    /// <summary>One thin bar: matched (green), different (red), missing (grey), with the counts beside it.</summary>
    private sealed class SummaryBar : Control
    {
        private int _ok, _bad, _missing;

        public SummaryBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Surface;
        }

        public void Set(int ok, int bad, int missing) { _ok = ok; _bad = bad; _missing = missing; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var total = _ok + _bad + _missing;
            if (total == 0) return;
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int P(int v) => LogicalToDeviceUnits(v);
            /* The counts beside the bar get the room their text needs at this scale. */
            var text = $"{_ok} match · {_bad} different · {_missing} missing";
            var textW = TextRenderer.MeasureText(text, Theme.Small).Width + P(14);
            var bar = new RectangleF(0, P(6), Math.Max(P(40), Width - textW), P(8));
            using (var empty = new SolidBrush(Theme.CellEmpty)) using (var p = Theme.Rounded(bar, P(4))) g.FillPath(empty, p);
            using var clip = Theme.Rounded(bar, P(4));
            g.SetClip(clip);
            var x = bar.X;
            foreach (var (n, colour) in new[] { (_ok, Theme.Success), (_bad, Theme.Failure), (_missing, Theme.Muted) })
            {
                if (n == 0) continue;
                var w = bar.Width * n / total;
                using var b = new SolidBrush(colour);
                g.FillRectangle(b, x, bar.Y, w, bar.Height);
                x += w;
            }
            g.ResetClip();
            TextRenderer.DrawText(g, text, Theme.Small, new Point((int)bar.Right + P(14), P(2)), Theme.Muted);
        }
    }
}
