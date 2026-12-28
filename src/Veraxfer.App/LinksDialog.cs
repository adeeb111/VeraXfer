using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Download;

namespace Veraxfer.App;

/// <summary>
/// A list of links to tick: from the "Download all links" bookmark, or from a number range typed in Add
/// download. Nothing downloads until you press Download. Sizes are looked up only when you ask.
/// </summary>
internal sealed class LinksDialog : Form
{
    private readonly List<Uri> _all;
    private readonly Dictionary<Uri, long?> _sizes = new();
    /* Links you unticked stay unticked when the filter changes. */
    private readonly HashSet<Uri> _unticked = new();
    private bool _filling;
    private readonly ListView _list = Ui.List(("File", 260), ("Size", 90), ("Link", 360)).MakesRoom();
    private readonly TextField _filter = new() { Width = 220, PlaceholderText = "pdf zip, or any text" };
    private readonly CheckBox _filesOnly = new() { Text = "Files only", Checked = true, AutoSize = true, Margin = new Padding(10, 6, 0, 0) };
    private readonly NumericUpDown _minMb = new() { Minimum = 0, Maximum = 100_000, Width = 70 };
    private readonly Label _count = new() { AutoSize = true, ForeColor = Theme.Muted, Padding = new Padding(8, 8, 0, 0) };
    private readonly Button _sizesBtn = Ui.Button("Check sizes", width: 120);
    private readonly Button _go = Ui.Button("Download", primary: true, width: 120, icon: Glyph.Download);

    public List<Uri> Chosen { get; } = new();

    public LinksDialog(IEnumerable<Uri> links, string title)
    {
        _all = links.ToList();
        Text = title;
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        Ui.SizeTo(this, 760, 540);
        MinimizeBox = false;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Surface);
        _list.CheckBoxes = true;
        /* "Files only" goes by the name's ending; when no link has one it would open on an empty list. */
        if (!_all.Any(LinkList.LooksLikeFile)) _filesOnly.Checked = false;

        _filter.TextChanged += (_, _) => Fill();
        _filesOnly.CheckedChanged += (_, _) => Fill();
        _minMb.ValueChanged += (_, _) => Fill();
        _list.ItemChecked += (_, e) =>
        {
            if (_filling) return;
            if (e.Item.Tag is Uri u) { if (e.Item.Checked) _unticked.Remove(u); else _unticked.Add(u); }
            SayTicked();
        };
        _sizesBtn.Click += async (_, _) => await CheckSizesAsync();
        var all = Ui.Button("Tick all", width: 90);
        all.Click += (_, _) => { foreach (ListViewItem i in _list.Items) i.Checked = true; };
        var none = Ui.Button("None", width: 70);
        none.Click += (_, _) => { foreach (ListViewItem i in _list.Items) i.Checked = false; };
        _go.Click += (_, _) =>
        {
            Chosen.AddRange(_list.CheckedItems.Cast<ListViewItem>().Select(i => (Uri)i.Tag!));
            if (Chosen.Count > 0) DialogResult = DialogResult.OK;
        };

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, BackColor = Theme.Surface };
        top.Controls.AddRange(new Control[]
        {
            new Label { Text = "Show", AutoSize = true, ForeColor = Theme.Muted, Padding = new Padding(0, 8, 6, 0) }, _filter, _filesOnly,
            new Label { Text = "at least", AutoSize = true, ForeColor = Theme.Muted, Padding = new Padding(10, 8, 6, 0) }, _minMb,
            new Label { Text = "MB", AutoSize = true, ForeColor = Theme.Muted, Padding = new Padding(4, 8, 0, 0) },
        });
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, BackColor = Theme.Surface, Padding = new Padding(0, 10, 0, 0) };
        bottom.Controls.AddRange(new Control[] { _go, all, none, _sizesBtn, _count });
        Controls.Add(Ui.Card(_list));
        Controls.Add(top);
        Controls.Add(bottom);
        Fill();
    }

    private void SayTicked(string more = "")
    {
        _count.Text = $"{_list.CheckedItems.Count} of {_list.Items.Count} ticked" + more;
        _go.Enabled = _list.CheckedItems.Count > 0;
    }

    private void Fill()
    {
        var min = (long)_minMb.Value * 1_000_000;
        var keep = _all.Where(u => (!_filesOnly.Checked || LinkList.LooksLikeFile(u)) && LinkList.Matches(u, _filter.Text)
                                   && (min == 0 || (_sizes.TryGetValue(u, out var sz) && sz >= min))).ToList();
        _filling = true;
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var u in keep)
        {
            var size = _sizes.TryGetValue(u, out var s) ? s is { } n ? TransferRow.Format(n) : "?" : "";
            _list.Items.Add(new ListViewItem(new[] { LinkList.NameOf(u), size, u.ToString() }) { Tag = u, Checked = !_unticked.Contains(u) });
        }
        _list.EndUpdate();
        _filling = false;
        SayTicked(min > 0 && _sizes.Count == 0 ? " · check sizes to filter by size" : "");
    }

    /// <summary>Asks each server for the size (HEAD), four at a time, at most 500 links. No cookies are sent.</summary>
    private async Task CheckSizesAsync()
    {
        _sizesBtn.Enabled = false;
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(15) };
        using var gate = new SemaphoreSlim(4);
        var shown = _list.Items.Cast<ListViewItem>().Select(i => (Uri)i.Tag!).Where(u => !_sizes.ContainsKey(u)).Take(500).ToList();
        var done = 0;
        await Task.WhenAll(shown.Select(async u =>
        {
            await gate.WaitAsync();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, u);
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                _sizes[u] = resp.IsSuccessStatusCode ? resp.Content.Headers.ContentLength : null;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { _sizes[u] = null; }
            finally
            {
                gate.Release();
                var n = Interlocked.Increment(ref done);
                if (!IsDisposed) BeginInvoke(new Action(() => _count.Text = $"Checked {n} of {shown.Count}…"));
            }
        }));
        if (IsDisposed) return;
        _sizesBtn.Enabled = true;
        Fill();
    }
}
