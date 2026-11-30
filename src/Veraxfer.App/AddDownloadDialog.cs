using System.Drawing;

namespace Veraxfer.App;

/// <summary>URL, save folder and an optional trusted SHA-256.</summary>
internal sealed class AddDownloadDialog : Form
{
    private readonly TextBox _url = new() { Width = 460 };
    private readonly TextBox _folder = new() { Width = 370 };
    private readonly TextBox _sha = new() { Width = 460, PlaceholderText = "Optional: paste the publisher's SHA-256" };
    private readonly Label _error = new() { AutoSize = true, ForeColor = Theme.Failure, Font = Theme.Small };

    public Uri? Url { get; private set; }
    public string Folder => _folder.Text;
    public string? Sha256 => string.IsNullOrWhiteSpace(_sha.Text) ? null : _sha.Text.Trim();

    public AddDownloadDialog()
    {
        Text = "Add download";
        Font = Theme.Body;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(500, 250);
        BackColor = Theme.Surface;

        _folder.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (Clipboard.ContainsText() && Uri.TryCreate(Clipboard.GetText().Trim(), UriKind.Absolute, out var clip)
            && (clip.Scheme == Uri.UriSchemeHttp || clip.Scheme == Uri.UriSchemeHttps))
            _url.Text = clip.ToString();

        var browse = new Button { Text = "Browse…", Width = 84, FlatStyle = FlatStyle.Flat };
        browse.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { SelectedPath = _folder.Text };
            if (dlg.ShowDialog(this) == DialogResult.OK) _folder.Text = dlg.SelectedPath;
        };
        var ok = new Button { Text = "Download", Width = 100, FlatStyle = FlatStyle.Flat, BackColor = Theme.Accent, ForeColor = Color.White };
        var cancel = new Button { Text = "Cancel", Width = 84, FlatStyle = FlatStyle.Flat, DialogResult = DialogResult.Cancel };
        ok.Click += (_, _) => Submit();
        AcceptButton = ok;
        CancelButton = cancel;

        var y = 16;
        Controls.Add(new Label { Text = "URL", Location = new Point(20, y), AutoSize = true, ForeColor = Theme.Muted });
        _url.Location = new Point(20, y += 20);
        Controls.Add(new Label { Text = "Save to", Location = new Point(20, y += 34), AutoSize = true, ForeColor = Theme.Muted });
        _folder.Location = new Point(20, y += 20);
        browse.Location = new Point(396, y - 2);
        Controls.Add(new Label { Text = "SHA-256", Location = new Point(20, y += 34), AutoSize = true, ForeColor = Theme.Muted });
        _sha.Location = new Point(20, y += 20);
        _error.Location = new Point(20, y + 34);
        ok.Location = new Point(300, 206);
        cancel.Location = new Point(406, 206);
        Controls.AddRange(new Control[] { _url, _folder, browse, _sha, _error, ok, cancel });
        _url.TextChanged += (_, _) => _error.Text = "";
        _sha.TextChanged += (_, _) => _error.Text = "";
    }

    private void Submit()
    {
        if (!Uri.TryCreate(_url.Text.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            _error.Text = "Enter an http or https address.";
            return;
        }
        if (Sha256 is { } s && (s.Length != 64 || !s.All(Uri.IsHexDigit)))
        {
            _error.Text = "A SHA-256 is 64 hexadecimal characters.";
            return;
        }
        Url = uri;
        DialogResult = DialogResult.OK;
    }
}
