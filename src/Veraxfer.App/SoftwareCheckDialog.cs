using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>Newer version and known security issues for one finished download, checked only when you click.</summary>
internal sealed class SoftwareCheckDialog : Form
{
    private readonly Label _update = new() { AutoSize = false, Dock = DockStyle.Top, Height = 48, BackColor = Theme.Surface, ForeColor = Theme.Text };
    private readonly Label _issuesTitle = new() { AutoSize = false, Dock = DockStyle.Top, Height = 30, Font = Theme.Title, BackColor = Theme.Surface, ForeColor = Theme.Text, Text = "Known security issues" };
    private readonly ListView _issues = Ui.List(("ID", 160), ("Summary", 470));
    private readonly Button _get = Ui.Button("Download the new version", primary: true, width: 220, icon: Glyph.Download);

    public SoftwareCheckDialog(JobManager manager, TransferRecord r)
    {
        Text = "Check · " + r.FileName;
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(700, 420);
        MinimizeBox = false;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Surface);
        _update.Text = "Checking for a newer version…";
        _get.Visible = false;
        _issues.DoubleClick += (_, _) => { if (_issues.SelectedItems.Count == 1 && _issues.SelectedItems[0].Tag is KnownIssue k) Shell.OpenUrl(k.Link); };

        var isGitHub = SoftwareCheck.FromGitHub(r, out var owner, out var repo, out var tag, out _);
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 50, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 10, 0, 0), BackColor = Theme.Surface };
        bottom.Controls.Add(_get);
        var signer = Ui.Note(r.Signature switch
        {
            { Status: "Valid" } s => $"Yours: {s}. An update is only accepted from the same publisher.",
            { } s => $"Yours: {s}. VeraXfer can't compare the update's signer with it.",
            _ => "Yours has no code signature to compare (not a Windows program, or not checked).",
        });
        signer.Dock = DockStyle.Top;
        /* Build attestation: proof the file was built by the repository's own workflow, not uploaded by hand.
           Checked by the GitHub CLI when it is installed (and signed in); VeraXfer doesn't half-check it itself. */
        var gh = FindGh();
        if (isGitHub && r.LocalPath is { } localFile && File.Exists(localFile))
        {
            var attest = Ui.Button(gh != null ? "Verify build attestation" : "Build attestation: needs GitHub CLI", width: 260, icon: Glyph.Shield);
            attest.Enabled = gh != null;
            new ToolTip().SetToolTip(attest, "Runs: gh attestation verify <file> --repo " + owner + "/" + repo);
            attest.Click += async (_, _) =>
            {
                attest.Enabled = false;
                attest.Text = "Checking…";
                var (ok, text) = await VerifyAttestationAsync(gh!, localFile, owner, repo);
                if (IsDisposed) return;
                attest.Text = ok ? "Built by " + owner + "/" + repo + "'s workflow" : "No valid attestation";
                attest.ForeColor = ok ? Theme.Success : Theme.Failure;
                new ToolTip().SetToolTip(attest, text);
            };
            bottom.Controls.Add(attest);
        }
        var note = Ui.Note(isGitHub
            ? $"Sent: the repository ({owner}/{repo}) and tag to GitHub and OSV.dev. Double-click an issue to open it."
            : "Sent: the download address (without its query) to that server.");
        note.Dock = DockStyle.Bottom;
        if (isGitHub) Controls.Add(Ui.Card(_issues));
        if (isGitHub) Controls.Add(_issuesTitle);
        Controls.Add(signer);
        Controls.Add(_update);
        Controls.Add(bottom);
        Controls.Add(note);

        Shown += async (_, _) =>
        {
            using var http = SoftwareCheck.CreateClient();
            try
            {
                var result = await SoftwareCheck.CheckUpdateAsync(http, r, CancellationToken.None);
                if (IsDisposed) return;
                _update.Text = result.Text;
                _update.ForeColor = result.Kind == UpdateKind.Older ? Theme.Failure : result.Kind is UpdateKind.Newer or UpdateKind.Changed ? Theme.Accent : Theme.Text;
                if (result.NewFile is { } file)
                {
                    _get.Visible = true;
                    _get.Click += (_, _) =>
                    {
                        var folder = r.LocalPath is { } lp && Path.GetDirectoryName(lp) is { } d && Directory.Exists(d) ? d : manager.Settings.DefaultFolder;
                        manager.AddDownload(new DownloadRequest
                        {
                            Url = file.Url, FileName = file.Name, OutputFolder = folder, ExpectedSha256 = file.Sha256,
                            ExpectedSha256Source = file.Sha256 != null ? Engine.Verify.HashSource.Release : Engine.Verify.HashSource.None,
                            AutoFindHash = manager.Settings.AutoFindHashes, Recipe = r.Recipe,
                            /* Held back unless the new version is signed by the same publisher as yours. */
                            ExpectSigner = r.Signature is { Status: "Valid" } ? r.Signature : null,
                        });
                        _get.Enabled = false;
                        _get.Text = "Added to Transfers";
                    };
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException or TaskCanceledException)
            {
                if (!IsDisposed) _update.Text = "Couldn't check for a newer version: " + ex.Message;
            }
            if (!isGitHub || IsDisposed) return;
            _issues.Items.Add(new ListViewItem(new[] { "", "Checking OSV.dev…" }));
            try
            {
                var issues = await SoftwareCheck.KnownIssuesAsync(http, owner, repo, tag, CancellationToken.None);
                if (IsDisposed) return;
                _issues.Items.Clear();
                _issuesTitle.Text = issues.Count == 0 ? $"Known security issues · none listed for {tag}" : $"Known security issues · {issues.Count} for {tag}";
                _issuesTitle.ForeColor = issues.Count == 0 ? Theme.Text : Theme.Failure;
                foreach (var k in issues) _issues.Items.Add(new ListViewItem(new[] { k.Id, k.Summary }) { Tag = k });
                if (issues.Count == 0)
                    _issues.Items.Add(new ListViewItem(new[] { "", "None listed. That is not a guarantee: only issues someone has reported and recorded appear here." }));
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or System.Text.Json.JsonException or TaskCanceledException)
            {
                if (!IsDisposed) { _issues.Items.Clear(); _issues.Items.Add(new ListViewItem(new[] { "", "Couldn't reach OSV.dev: " + ex.Message })); }
            }
        };
    }

    /// <summary>gh.exe on PATH, or null.</summary>
    private static string? FindGh() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => { try { return Path.Combine(d.Trim(), "gh.exe"); } catch (ArgumentException) { return null; } })
            .FirstOrDefault(p => p != null && Path.IsPathFullyQualified(p) && File.Exists(p));

    private static async Task<(bool Ok, string Text)> VerifyAttestationAsync(string gh, string file, string owner, string repo)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(gh) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in new[] { "attestation", "verify", file, "--repo", $"{owner}/{repo}" }) psi.ArgumentList.Add(a);
        try
        {
            using var p = System.Diagnostics.Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await p.WaitForExitAsync(limit.Token);
            var text = ((await output) + "\n" + (await error)).Trim();
            return (p.ExitCode == 0, text.Length > 600 ? text[..600] + "…" : text);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or OperationCanceledException or InvalidOperationException)
        {
            return (false, "The GitHub CLI could not run: " + ex.Message);
        }
    }
}
