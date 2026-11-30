using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App;

/// <summary>
/// Five sections, no more: Transfers, Explorer, Network, Destinations, History.
/// One 10 Hz timer refreshes rows only while something is active and the window is visible.
/// </summary>
internal sealed class MainForm : Form
{
    private readonly JobManager _manager = new();
    private readonly Panel _nav = new() { Dock = DockStyle.Left, Width = 180, BackColor = Theme.Surface };
    private readonly Panel _content = new() { Dock = DockStyle.Fill, BackColor = Theme.Background, Padding = new Padding(20) };
    private readonly Panel _header = new() { Dock = DockStyle.Top, Height = 56, BackColor = Theme.Background };
    private readonly Label _title = new() { AutoSize = true, Font = new Font("Segoe UI Semibold", 14f), ForeColor = Theme.Text, Location = new Point(20, 14) };
    private readonly Label _totals = new() { AutoSize = true, Font = Theme.Numbers, ForeColor = Theme.Muted };
    private readonly Button _add = new() { Text = "Add download", FlatStyle = FlatStyle.Flat, BackColor = Theme.Accent, ForeColor = Color.White, Width = 120, Height = 30 };
    private readonly FlowLayoutPanel _transfers = new()
    {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = Theme.Background,
    };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };
    private readonly Dictionary<string, Button> _navButtons = new();
    private readonly Dictionary<string, Control> _sections = new();
    private int _tick;

    public MainForm()
    {
        Text = "VeraXfer";
        Font = Theme.Body;
        BackColor = Theme.Background;
        MinimumSize = new Size(820, 520);
        Size = new Size(1080, 680);
        StartPosition = FormStartPosition.CenterScreen;

        BuildNav();
        BuildSections();

        _add.FlatAppearance.BorderSize = 0;
        _add.Click += (_, _) => AddDownload();
        _header.Controls.AddRange(new Control[] { _title, _totals, _add });
        _header.Resize += (_, _) =>
        {
            _add.Location = new Point(_header.Width - _add.Width - 20, 13);
            _totals.Location = new Point(_add.Left - _totals.PreferredWidth - 16, 20);
        };

        var right = new Panel { Dock = DockStyle.Fill };
        right.Controls.Add(_content);
        right.Controls.Add(_header);
        Controls.Add(right);
        Controls.Add(new Panel { Dock = DockStyle.Left, Width = 1, BackColor = Theme.Border });
        Controls.Add(_nav);

        _manager.JobAdded += (_, job) => BeginInvoke(new Action(() => AddRow(job)));
        _transfers.Resize += (_, _) => { foreach (Control c in _transfers.Controls) c.Width = _transfers.ClientSize.Width - 8; };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();

        ShowSection("Transfers");
    }

    private void BuildNav()
    {
        var brand = new Label
        {
            Text = "VeraXfer", Font = new Font("Segoe UI Semibold", 13f), ForeColor = Theme.Text,
            Location = new Point(20, 18), AutoSize = true,
        };
        _nav.Controls.Add(brand);
        var y = 70;
        foreach (var name in new[] { "Transfers", "Explorer", "Network", "Destinations", "History" })
        {
            var b = new Button
            {
                Text = name, TextAlign = ContentAlignment.MiddleLeft, FlatStyle = FlatStyle.Flat, Font = Theme.Nav,
                ForeColor = Theme.Text, BackColor = Theme.Surface, Location = new Point(10, y), Size = new Size(160, 36),
                Padding = new Padding(10, 0, 0, 0),
            };
            b.FlatAppearance.BorderSize = 0;
            b.Click += (_, _) => ShowSection(name);
            _navButtons[name] = b;
            _nav.Controls.Add(b);
            y += 40;
        }
    }

    private void BuildSections()
    {
        _sections["Transfers"] = _transfers;
        _sections["Explorer"] = Placeholder("Local and remote file browser. Arrives with SFTP/SCP/FTP(S) in milestone M4.");
        _sections["Network"] = Placeholder("Your links, their speed lanes, pinning presets and the Doctor's live view. Milestone M2.");
        _sections["Destinations"] = Placeholder("Saved servers, SSH keys, jump hosts and the minimum verification level for each. Milestone M4.");
        _sections["History"] = Placeholder("Transfer records, verification results and receipts. Milestone M3.");
        foreach (var c in _sections.Values) { c.Dock = DockStyle.Fill; c.Visible = false; _content.Controls.Add(c); }
    }

    private static Control Placeholder(string text) => new Label
    {
        Text = text, ForeColor = Theme.Muted, Font = Theme.Body, TextAlign = ContentAlignment.TopLeft, Padding = new Padding(4),
    };

    private void ShowSection(string section)
    {
        _title.Text = section;
        foreach (var (name, b) in _navButtons) b.BackColor = name == section ? Theme.NavSelected : Theme.Surface;
        foreach (var (name, c) in _sections) c.Visible = name == section; // instant switch, no animation
        _add.Visible = section == "Transfers";
        _totals.Visible = section == "Transfers";
    }

    private void AddDownload()
    {
        using var dlg = new AddDownloadDialog();
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Url == null) return;
        _manager.Add(new DownloadRequest { Url = dlg.Url, OutputFolder = dlg.Folder, ExpectedSha256 = dlg.Sha256 });
    }

    private void AddRow(TransferJob job)
    {
        var row = new TransferRow(_manager, job) { Width = _transfers.ClientSize.Width - 8, Margin = new Padding(0, 0, 0, 8) };
        _transfers.Controls.Add(row);
        _transfers.Controls.SetChildIndex(row, 0); // newest first
    }

    private void OnTick()
    {
        // Nothing is painted while minimised; idle transfers are not refreshed.
        if (WindowState == FormWindowState.Minimized) return;
        _tick++;
        var jobs = _manager.Jobs;
        var anyActive = jobs.Any(j => j.Downloader.State is DownloadState.Probing or DownloadState.Downloading or DownloadState.Verifying);

        foreach (Control c in _transfers.Controls)
        {
            if (c is not TransferRow row) continue;
            var state = row.Job.Downloader.State;
            var active = state is DownloadState.Probing or DownloadState.Downloading or DownloadState.Verifying;
            if (active || _tick % 10 == 0) row.UpdateFromJob();
        }

        if (_tick % 5 == 0)
        {
            var total = jobs.Where(j => j.Downloader.State == DownloadState.Downloading).Sum(j => j.Downloader.Speed.Current);
            _totals.Text = anyActive ? $"Down {total / 1_048_576,6:0.0} MB/s" : "";
            _totals.Location = new Point(_add.Left - _totals.PreferredWidth - 16, 20);
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        // Pausing flushes and checkpoints, so everything resumes next time. Give it up to 3 s to finish.
        var jobs = _manager.Jobs;
        foreach (var j in jobs) j.Pause();
        var running = jobs.Select(j => j.Running).OfType<Task>().ToArray();
        try { Task.WaitAll(running, TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
        _manager.Dispose();
        base.OnFormClosed(e);
    }
}
