using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Download;

namespace Veraxfer.App;

/// <summary>Pick files from a GitHub release; each one shows whether a SHA-256 was found for it.</summary>
internal sealed class ReleaseDialog : Form
{
    private readonly ListView _list = Ui.List(("File", 330), ("Size", 100), ("SHA-256", 170));
    private readonly Label _title = new() { AutoSize = false, Dock = DockStyle.Top, Height = 30, Font = Theme.Title, ForeColor = Theme.Text, BackColor = Theme.Surface };
    private readonly Label _note = new() { AutoSize = false, Dock = DockStyle.Top, Height = 24, ForeColor = Theme.Muted, BackColor = Theme.Surface, AutoEllipsis = true };
    private readonly Button _ok = Ui.Button("Download", primary: true, width: 110, icon: Glyph.Download);

    public List<ReleaseAsset> Chosen { get; } = new();

    public ReleaseDialog(string owner, string repo, string? tag)
    {
        Text = "GitHub release";
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        Ui.SizeTo(this, 680, 460);
        MinimizeBox = false;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Surface);
        _title.Height = LogicalToDeviceUnits(30);
        _note.Height = LogicalToDeviceUnits(26);
        _list.CheckBoxes = true;
        _title.Text = $"{owner}/{repo}";
        _note.Text = "Reading the release…";
        _ok.Enabled = false;
        var cancel = Ui.Button("Cancel", width: 90);
        cancel.DialogResult = DialogResult.Cancel;
        _ok.Click += (_, _) =>
        {
            Chosen.AddRange(_list.CheckedItems.Cast<ListViewItem>().Select(i => (ReleaseAsset)i.Tag!));
            if (Chosen.Count > 0) DialogResult = DialogResult.OK;
        };
        _list.ItemChecked += (_, _) => _ok.Enabled = _list.CheckedItems.Count > 0;
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 50, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 10, 0, 0), BackColor = Theme.Surface };
        bottom.FitsButtons();
        bottom.Controls.AddRange(new Control[] { cancel, _ok });
        AcceptButton = _ok;
        CancelButton = cancel;
        Controls.Add(Ui.Card(_list));
        Controls.Add(_note);
        Controls.Add(_title);
        Controls.Add(bottom);
        Shown += async (_, _) => await LoadAsync(owner, repo, tag);
    }

    private async Task LoadAsync(string owner, string repo, string? tag)
    {
        try
        {
            using var http = GitHubReleases.CreateClient();
            var release = await GitHubReleases.GetAsync(http, owner, repo, tag, CancellationToken.None);
            if (IsDisposed) return;
            _title.Text = $"{owner}/{repo} · {release.Name}";
            var found = release.Assets.Count(a => a.Sha256 != null && !GitHubReleases.IsSumsFile(a));
            var files = release.Assets.Count(a => !GitHubReleases.IsSumsFile(a));
            _note.Text = $"{release.Tag}{(release.Published is { } p ? " · " + p.LocalDateTime.ToString("yyyy-MM-dd") : "")} · SHA-256 found for {found} of {files} files";
            foreach (var a in release.Assets.OrderBy(GitHubReleases.IsSumsFile).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
                _list.Items.Add(new ListViewItem(new[]
                {
                    a.Name, TransferRow.Format(a.Size),
                    GitHubReleases.IsSumsFile(a) ? "checksum file" : a.Sha256 != null ? (a.HashFrom == "GitHub" ? "listed by GitHub" : "from checksum file") : "none found",
                }) { Tag = a, ForeColor = GitHubReleases.IsSumsFile(a) ? Theme.Muted : Theme.Text });
            if (_list.Items.Count == 0) _note.Text = "This release has no files attached.";
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException or TaskCanceledException)
        {
            if (!IsDisposed) { _note.Text = "Couldn't read the release: " + ex.Message; _note.ForeColor = Theme.Failure; }
        }
    }
}
