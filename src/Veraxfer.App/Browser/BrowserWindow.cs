using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
using Veraxfer.Engine.Verify;
using Veraxfer.Engine.Web;

namespace Veraxfer.App.Browser;

/// <summary>
/// A website inside VeraXfer: open it, sign in if it asks, press its download button, and VeraXfer takes the file. For any
/// site, with nothing written for one site in particular. Sign-ins stay in a profile of its own until you press Sign out.
/// </summary>
internal sealed class BrowserWindow : Form
{
    private const string Hint = "Files you download here go to VeraXfer.";
    private static BrowserWindow? _main;
    private static readonly List<BrowserWindow> All = new();

    private readonly JobManager _manager;
    private readonly Action<BrowserFile, Action<TransferJob>> _take;
    private readonly BrowserView _view;
    private readonly Panel _page = new() { Dock = DockStyle.Fill, BackColor = Theme.Surface };
    private readonly TextField _address = new() { Dock = DockStyle.Fill, PlaceholderText = "Website address", AccessibleName = "Website address" };
    private readonly Button _back = Ui.Button("Back", width: 84, icon: "\uE72B"), _forward = Ui.Button("Forward", width: 100, icon: "\uE72A"), _reload = Ui.Button("Reload", width: 94, icon: Glyph.Refresh);
    private readonly Label _status = new() { Dock = DockStyle.Fill, Text = Hint, ForeColor = Theme.Muted, Font = Theme.Small, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly Button _act = Ui.Button("Let the browser save it", width: 180);
    private Action? _doAct;
    /* A page may offer many files without a click. The first few come in; the rest wait until you say so. */
    private const int AtOnce = 10;
    private static readonly TimeSpan Within = TimeSpan.FromSeconds(10);
    private readonly Queue<DateTime> _recent = new();
    private readonly List<BrowserFile> _held = new();
    private readonly System.Windows.Forms.Timer _look = new() { Interval = 700 };
    private readonly bool _popup;
    private bool _opened;
    private Uri? _first;
    private TransferJob? _handed;

    /// <summary>Whether a window here is saving a file that ends with it.</summary>
    public static bool Saving => All.Any(w => w._view.BeingSaved > 0);

    public static void Open(JobManager manager, Uri? address, Action<BrowserFile, Action<TransferJob>> take)
    {
        if (_main is { IsDisposed: false } open)
        {
            if (open.WindowState == FormWindowState.Minimized) open.WindowState = FormWindowState.Normal;
            open.Activate();
            if (address != null) open.Go(address);
            return;
        }
        _main = new BrowserWindow(manager, take, popup: false) { _first = address };
        _main.Show();
        _main._view.Start(ProfileFolder());
    }

    public static string ProfileFolder()
    {
        var folder = Path.Combine(AppPaths.Root, "browser");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private BrowserWindow(JobManager manager, Action<BrowserFile, Action<TransferJob>> take, bool popup)
    {
        (_manager, _take, _popup) = (manager, take, popup);
        Text = "Website";
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterScreen;
        Ui.SizeTo(this, popup ? 720 : 1100, popup ? 640 : 760);
        MinimumSize = new Size(LogicalToDeviceUnits(560), LogicalToDeviceUnits(360));
        Theme.ApplyChrome(this, Theme.Surface);

        var go = Ui.Button("Open", primary: true, width: 80);
        var signOut = Ui.Button("Sign out", width: 100, icon: Glyph.Lock);
        var bar = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 6, RowCount = 1, AutoSize = true, Padding = new Padding(10, 8, 2, 8), BackColor = Theme.Surface };
        for (var i = 0; i < 6; i++) bar.ColumnStyles.Add(i == 3 ? new ColumnStyle(SizeType.Percent, 100) : new ColumnStyle(SizeType.AutoSize));
        _address.Margin = new Padding(0, 5, 8, 0);
        var row = 0;
        foreach (var c in new Control[] { _back, _forward, _reload, _address, go, signOut }) bar.Controls.Add(c, row++, 0);
        var foot = new TableLayoutPanel { Dock = DockStyle.Bottom, ColumnCount = 2, RowCount = 1, Height = LogicalToDeviceUnits(44), Padding = new Padding(12, 4, 4, 4), BackColor = Theme.Surface };
        foot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foot.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        foot.Controls.Add(_status, 0, 0);
        foot.Controls.Add(_act, 1, 0);
        _act.Visible = false;
        Controls.Add(_page);
        Controls.Add(bar);
        Controls.Add(foot);
        /* a window the page opened shows where it is, but goes only where the page takes it */
        if (popup) { _address.ReadOnly = true; go.Visible = signOut.Visible = _back.Visible = _forward.Visible = false; }

        go.Click += (_, _) => Typed();
        _address.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Typed(); } };
        _view = new BrowserView(_page.Handle);
        _back.Click += (_, _) => _view.Back();
        _forward.Click += (_, _) => _view.Forward();
        _reload.Click += (_, _) => _view.Reload();
        signOut.Click += (_, _) => SignOut();
        _act.Click += (_, _) => { var go = _doAct; Ask(null, null); go?.Invoke(); };
        _page.Resize += (_, _) => _view.Resize();
        _page.GotFocus += (_, _) => _view.Focus();
        _look.Tick += (_, _) => Look();

        _view.Ready = () => { _opened = true; Refreshed(); if (_first != null) _view.Open(_first); else if (!_popup) _address.Focus(); };
        _view.Failed = why => { Say(why, bad: true); _back.Enabled = _forward.Enabled = _reload.Enabled = false; };
        _view.Changed = Refreshed;
        _view.Said = s => Say(s);
        _view.Offered = Take;
        _view.SaveTo = Place;
        _view.Saving = (path, n) => Say($"The browser saves {Path.GetFileName(path)}: {TransferRow.Format(n)}");
        _view.Saved = OnSaved;
        _view.WindowWanted = OpenBeside;
        _view.CloseWanted = () => { if (_popup) Later(Close); };
        All.Add(this);
        Refreshed();
    }

    /// <summary>After the browser's own call is over: closing a view inside it would end the browser under its feet.</summary>
    private void Later(Action a) { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); }

    private void Say(string text, bool bad = false)
    {
        _status.Text = text;
        _status.ForeColor = bad ? Theme.Failure : Theme.Muted;
    }

    /// <summary>One button beside the text, for what can be done about it; null takes it away.</summary>
    private void Ask(string? label, Action? go)
    {
        _doAct = go;
        if (label != null) { _act.Text = label; _act.Width = Math.Max(LogicalToDeviceUnits(120), ((PillButton)_act).PreferredWidthFor()); }
        _act.Visible = label != null;
    }

    private bool TooMany()
    {
        var now = DateTime.UtcNow;
        while (_recent.Count > 0 && now - _recent.Peek() > Within) _recent.Dequeue();
        if (_recent.Count >= AtOnce) return true;
        _recent.Enqueue(now);
        return false;
    }

    private void Typed()
    {
        if (BrowserAddress.Read(_address.Text) is { } u) Go(u);
        else Say("Type a website address, such as example.org.", bad: true);
    }

    private void Go(Uri address)
    {
        Say(Hint);
        Ask(null, null);
        _held.Clear();
        if (_opened) _view.Open(address); else { _first = address; _address.Text = address.ToString(); }
    }

    private void Refreshed()
    {
        _back.Enabled = _view.CanGoBack;
        _forward.Enabled = _view.CanGoForward;
        _reload.Enabled = _opened;
        if (!_opened) return;
        var at = _view.Address;
        /* what is being typed is never overwritten by a page that is still loading */
        if (!_address.Focused || !_address.Modified) { _address.Text = at == "about:blank" ? "" : at; _address.Modified = false; }
        var title = _view.Title;
        Text = _view.Loading ? "Opening…" : title.Length > 0 && at != "about:blank" ? title : "Website";
    }

    private void Take(BrowserFile file)
    {
        if (_held.Count > 0 || TooMany())
        {
            if (_held.Count < 1000) _held.Add(file);
            Say($"This page offers many files: {_held.Count} more wait.");
            Ask("Take them", () => { var all = _held.ToList(); _held.Clear(); foreach (var f in all) Hand(f); });
            return;
        }
        Hand(file);
    }

    private void Hand(BrowserFile file)
    {
        Ask(null, null);
        Say($"VeraXfer has it: {(file.Name.Length > 0 ? file.Name : file.Url.Host)}");
        _take(file, job => { _handed = job; _look.Start(); });
        CloseEmptyPopup();
    }

    /// <summary>A window that a download link opened, with no page in it, has done its work.</summary>
    private void CloseEmptyPopup()
    {
        if (_popup && _view.BeingSaved == 0 && _view.Address is "" or "about:blank") Later(Close);
    }

    /// <summary>Follows the file just handed over until it runs. Refused before its first byte: some sites give a file only to the browser that asked.</summary>
    private void Look()
    {
        if (_handed is not { } job) { _look.Stop(); return; }
        if (job.State == JobState.Failed && (job.Downloader?.BytesDone ?? 0) == 0)
        {
            Say("The site didn't give this file to VeraXfer.", bad: true);
            Ask("Let the browser save it", () => { _view.KeepNext = true; Say("Press the site's download button again. The browser saves it this time."); });
        }
        else if (!job.Removed && job.State is JobState.Queued or JobState.Running && (job.Downloader?.BytesDone ?? 0) == 0) return;
        _handed = null;
        _look.Stop();
    }

    private string? Place(string name)
    {
        if (TooMany()) { Say("This page offers many files at once. Press its button again in a moment for the next one.", bad: true); return null; }
        try
        {
            Directory.CreateDirectory(_manager.Settings.DefaultFolder);
            return SegmentedDownloader.UniquePath(LocalNames.Inside(_manager.Settings.DefaultFolder, LocalNames.Problem(name) == null ? name : "download"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Say("That file couldn't be saved. Check the download folder in Settings.", bad: true);
            return null;
        }
    }

    private async void OnSaved(string? path, Uri from, string why)
    {
        if (path == null) { Say($"Not saved: {why}.", bad: true); return; }
        /* A file the page made has no address of its own: the page it came from is its source. */
        var source = BrowserAddress.MayOpen(from) ? from : Uri.TryCreate(_view.Address, UriKind.Absolute, out var page) && BrowserAddress.MayOpen(page) ? page : null;
        try
        {
            var began = DateTime.Now;
            var sha = (await HashVerifier.VerifyAsync(path, null, CancellationToken.None)).ActualSha256;
            if (sha == null) throw new IOException("no SHA-256");
            var origin = source == null ? "A website" : TransferRecord.Redact(source);
            /* Reads the file's code signature, which can take seconds: off the window's thread. */
            await Task.Run(() => _manager.RecordExternal(origin, path, sha,
                "Saved by VeraXfer's browser. SHA-256 calculated here only: shows the file has not changed since, not who made it.", began, "Website → This PC"));
            if (IsDisposed) return;
            Say($"Saved: {Path.GetFileName(path)}. It is in History.");
            CloseEmptyPopup();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!IsDisposed) Say($"Saved: {Path.GetFileName(path)}, but it couldn't be added to History.", bad: true);
        }
    }

    private void OpenBeside(Action<BrowserView> made, Action failed)
    {
        if (All.Count >= 8) { failed(); Say("Close a window first: 8 are open."); return; }
        var w = new BrowserWindow(_manager, _take, popup: true);
        var answered = false;
        var ready = w._view.Ready;
        w._view.Ready = () => { answered = true; ready!(); made(w._view); };
        w._view.Failed = _ => Later(w.Close);
        w.FormClosed += (_, _) => { if (!answered) { answered = true; failed(); } };
        w.Show(this);
        w._view.StartBeside(_view);
    }

    private void SignOut()
    {
        if (!_opened) return;
        if (MessageBox.Show(this, "Sign out of every website in this window?\n\nYour other browsers are not touched.", "VeraXfer", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        Say("Signing out…");
        _view.Forget(ok =>
        {
            Say(ok ? "Signed out everywhere." : "Signing out didn't work. Close this window and try again.", bad: !ok);
            if (ok) _view.Reload();
        });
    }

    protected override void OnMove(EventArgs e) { base.OnMove(e); _view?.Moved(); }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && (_view.BeingSaved > 0 || OwnedForms.OfType<BrowserWindow>().Any(w => w._view.BeingSaved > 0))
            && MessageBox.Show(this, "A file is still being saved here. Close and lose it?", "VeraXfer", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            e.Cancel = true;
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        All.Remove(this);
        if (_main == this) _main = null;
        _look.Dispose();
        _view.Dispose();
    }
}
