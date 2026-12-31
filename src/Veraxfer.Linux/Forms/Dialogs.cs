// Messages, choosing files, and notices beside the clock.
#nullable disable
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace System.Windows.Forms;

public static class MessageBox
{
    public static DialogResult Show(string t) => Show(null, t);
    public static DialogResult Show(string t, string title) => Show(null, t, title);
    public static DialogResult Show(string t, string title, MessageBoxButtons b) => Show(null, t, title, b);
    public static DialogResult Show(string t, string title, MessageBoxButtons b, MessageBoxIcon i) => Show(null, t, title, b, i);
    public static DialogResult Show(string t, string title, MessageBoxButtons b, MessageBoxIcon i, MessageBoxDefaultButton d) => Show(null, t, title, b, i, d);
    public static DialogResult Show(IWin32Window w, string t, string title = "", MessageBoxButtons b = MessageBoxButtons.OK, MessageBoxIcon i = MessageBoxIcon.None, MessageBoxDefaultButton d = MessageBoxDefaultButton.Button1)
    {
        /* Asked from a transfer's own thread: the window's thread asks, this one waits. */
        if (!Host.OnWindowThread) { var done = new TaskCompletionSource<DialogResult>(); Host.Post(() => { try { done.SetResult(Show(w, t, title, b, i, d)); } catch (Exception ex) { done.SetException(ex); } }); return done.Task.GetAwaiter().GetResult(); }
        using var f = new Ask(t, title, b, i, d);
        var r = f.ShowDialog(w);
        return r == DialogResult.Cancel && b is MessageBoxButtons.OK ? DialogResult.OK : r == DialogResult.Cancel && b == MessageBoxButtons.YesNo ? DialogResult.No : r;
    }

    private sealed class Ask : Form
    {
        private readonly string _text;
        private readonly MessageBoxIcon _icon;
        private readonly Rectangle _at;
        public Ask(string t, string title, MessageBoxButtons b, MessageBoxIcon icon, MessageBoxDefaultButton d)
        {
            (_text, _icon) = (t ?? "", icon);
            Text = title;
            Font = ActiveForm?.Font ?? DefaultFont;
            BackColor = Color.White;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            var left = icon == MessageBoxIcon.None ? 24 : 70;
            var s = TextRenderer.MeasureText(_text, Font, new Size(440, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            (string, DialogResult)[] all = b switch
            {
                MessageBoxButtons.OKCancel => [("OK", DialogResult.OK), ("Cancel", DialogResult.Cancel)],
                MessageBoxButtons.YesNo => [("Yes", DialogResult.Yes), ("No", DialogResult.No)],
                MessageBoxButtons.YesNoCancel => [("Yes", DialogResult.Yes), ("No", DialogResult.No), ("Cancel", DialogResult.Cancel)],
                MessageBoxButtons.RetryCancel => [("Retry", DialogResult.Retry), ("Cancel", DialogResult.Cancel)],
                MessageBoxButtons.AbortRetryIgnore => [("Abort", DialogResult.Abort), ("Retry", DialogResult.Retry), ("Ignore", DialogResult.Ignore)],
                _ => [("OK", DialogResult.OK)],
            };
            var w = Math.Max(Math.Max(300, left + s.Width + 24), all.Length * 98 + 40);
            _at = new Rectangle(left, 24, w - left - 20, Math.Max(s.Height, 30));
            ClientSize = new Size(w, _at.Bottom + 24 + 54);
            var x = w - 18 - all.Length * 96 + 8;
            for (var n = 0; n < all.Length; n++)
            {
                var k = new Button { Text = all[n].Item1, DialogResult = all[n].Item2, Bounds = new Rectangle(x + n * 96, ClientSize.Height - 45, 88, 34) };
                Controls.Add(k);
                if (n == (int)d / 256) { AcceptButton = k; ActiveControl = k; }
                if (all[n].Item2 == DialogResult.Cancel || all.Length == 1) CancelButton = k;
            }
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var b = new SolidBrush(Color.FromArgb(248, 249, 252))) g.FillRectangle(b, 0, Height - 56, Width, 56);
            using (var p = new Pen(Color.FromArgb(232, 235, 242))) g.DrawLine(p, 0, Height - 57, Width, Height - 57);
            if (_icon != MessageBoxIcon.None)
            {
                var c = _icon switch { MessageBoxIcon.Error => Color.FromArgb(185, 28, 28), MessageBoxIcon.Warning => Color.FromArgb(200, 110, 10), _ => Color.FromArgb(91, 91, 247) };
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using var b = new SolidBrush(c);
                g.FillEllipse(b, 24, 24, 30, 30);
                using var f = new Font(Font.FontFamily, 20, FontStyle.Bold, GraphicsUnit.Pixel);
                TextRenderer.DrawText(g, _icon == MessageBoxIcon.Question ? "?" : _icon == MessageBoxIcon.Information ? "i" : _icon == MessageBoxIcon.Error ? "×" : "!", f, new Rectangle(24, 24, 30, 30), Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
            TextRenderer.DrawText(g, _text, Font, _at, Look.Ink, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoClipping);
        }
    }
}

public abstract class CommonDialog : Component { public DialogResult ShowDialog() => ShowDialog(null); public abstract DialogResult ShowDialog(IWin32Window w); public object Tag { get; set; } }
public abstract class FileDialog : CommonDialog
{
    public string FileName { get; set; } = "";
    public string[] FileNames { get; internal set; } = [];
    public string Filter { get; set; } = "";
    public int FilterIndex { get; set; } = 1;
    public string Title { get; set; } = "";
    public string InitialDirectory { get; set; } = "";
    public string DefaultExt { get; set; } = "";
    public bool AddExtension { get; set; } = true;
    public bool CheckFileExists { get; set; }
    public bool CheckPathExists { get; set; } = true;
    public bool RestoreDirectory { get; set; }
    internal abstract bool Saves { get; }
    internal virtual bool Many => false;
    public override DialogResult ShowDialog(IWin32Window w)
    {
        using var f = new Picker(Title.Length > 0 ? Title : Saves ? "Save as" : "Open", Saves ? Picker.What.Save : Picker.What.Open, Many, Filter, FilterIndex, InitialDirectory, FileName);
        if (f.ShowDialog(w) != DialogResult.OK) return DialogResult.Cancel;
        FileNames = f.Picked;
        FileName = f.Picked[0];
        FilterIndex = f.FilterAt;
        return DialogResult.OK;
    }
}
public class OpenFileDialog : FileDialog { public bool Multiselect { get; set; } internal override bool Many => Multiselect; internal override bool Saves => false; }
public class SaveFileDialog : FileDialog { public bool OverwritePrompt { get; set; } = true; internal override bool Saves => true; }
public class FolderBrowserDialog : CommonDialog
{
    public string SelectedPath { get; set; } = "";
    public string Description { get; set; } = "";
    public bool UseDescriptionForTitle { get; set; }
    public bool ShowNewFolderButton { get; set; } = true;
    public string InitialDirectory { get; set; } = "";
    public override DialogResult ShowDialog(IWin32Window w)
    {
        using var f = new Picker(Description.Length > 0 ? Description : "Choose a folder", Picker.What.Folder, false, "", 1, SelectedPath.Length > 0 ? SelectedPath : InitialDirectory, "");
        if (f.ShowDialog(w) != DialogResult.OK) return DialogResult.Cancel;
        SelectedPath = f.Picked[0];
        return DialogResult.OK;
    }
}

/// <summary>Files and folders of this machine to choose from. VeraXfer's own, so it works on every desktop, also a bare one.</summary>
internal sealed class Picker : Form
{
    internal enum What { Open, Save, Folder }
    private readonly What _what;
    private readonly TextBox _path = new(), _name = new();
    private readonly ListView _list = new() { View = View.Details, FullRowSelect = true, BorderStyle = BorderStyle.FixedSingle };
    private readonly ListBox _places = new() { BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 32, BackColor = Color.FromArgb(248, 249, 252) };
    private readonly ComboBox _filter = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _hidden = new() { Text = "Hidden files", AutoSize = true };
    private readonly List<(string Name, string[] Masks)> _filters = new();
    private readonly List<(string Name, string Path)> _spots = new();
    private readonly Button _ok = new(), _cancel = new() { Text = "Cancel", DialogResult = DialogResult.Cancel }, _up = new() { Text = "Up" }, _new = new() { Text = "New folder" };
    private string _at = "";
    public string[] Picked { get; private set; } = [];
    public int FilterAt => _filter.SelectedIndex + 1;

    public Picker(string title, What what, bool many, string filter, int at, string folder, string name)
    {
        _what = what;
        Text = title;
        Font = ActiveForm?.Font ?? DefaultFont;
        BackColor = Color.White;
        ClientSize = new Size(820, 540);
        MinimumSize = new Size(560, 380);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = MinimizeBox = false;
        _list.MultiSelect = many;
        _list.Columns.Add("Name", 330);
        _list.Columns.Add("Size", 90, HorizontalAlignment.Right);
        _list.Columns.Add("Changed", 140);
        _ok.Text = what == What.Save ? "Save" : what == What.Folder ? "Choose" : "Open";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var (n, p) in new[] { ("Home", home), ("Desktop", home + "/Desktop"), ("Downloads", home + "/Downloads"), ("Documents", home + "/Documents"), ("Pictures", home + "/Pictures"), ("Computer", "/") }) if (IO.Directory.Exists(p)) _spots.Add((n, p));
        foreach (var root in new[] { "/media/" + Environment.UserName, "/run/media/" + Environment.UserName, "/mnt" }) try { if (IO.Directory.Exists(root)) foreach (var d in IO.Directory.GetDirectories(root)) _spots.Add((IO.Path.GetFileName(d), d)); } catch (UnauthorizedAccessException) { }
        foreach (var s in _spots) _places.Items.Add(s.Name);
        _places.DrawItem += (_, e) =>
        {
            var here = _spots[e.Index].Path == _at;
            if (here) Look.Box(e.Graphics, new RectangleF(e.Bounds.X + 6, e.Bounds.Y + 1, e.Bounds.Width - 12, e.Bounds.Height - 2), 7, Look.Chosen, Color.Empty);
            TextRenderer.DrawText(e.Graphics, _spots[e.Index].Name, Font, new Rectangle(e.Bounds.X + 16, e.Bounds.Y, e.Bounds.Width - 20, e.Bounds.Height), Look.Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        };
        _places.SelectedIndexChanged += (_, _) => { if (_places.SelectedIndex >= 0) { var p = _spots[_places.SelectedIndex].Path; _places.ClearSelected(); Go(p); } };
        var parts = (filter ?? "").Split('|');
        for (var i = 0; i + 1 < parts.Length; i += 2) _filters.Add((parts[i], parts[i + 1].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
        foreach (var x in _filters) _filter.Items.Add(x.Name);
        if (_filters.Count > 0) _filter.SelectedIndex = Math.Clamp(at - 1, 0, _filters.Count - 1);
        _filter.Visible = _filters.Count > 1;
        _name.Visible = what != What.Folder;
        Controls.AddRange(_path, _up, _new, _places, _list, _name, _filter, _hidden, _ok, _cancel);
        AcceptButton = _ok;
        CancelButton = _cancel;
        _filter.SelectedIndexChanged += (_, _) => Fill();
        _hidden.CheckedChanged += (_, _) => Fill();
        _up.Click += (_, _) => { if (IO.Path.GetDirectoryName(_at) is { } p) Go(p); };
        _new.Click += (_, _) => NewFolder();
        _ok.Click += (_, _) => Take();
        _list.DoubleClick += (_, _) => { if (_list.SelectedItems.Count == 1) { if (_list.SelectedItems[0].Tag is string d && IO.Directory.Exists(d)) Go(d); else Take(); } };
        _list.SelectedIndexChanged += (_, _) => { var f = _list.SelectedItems.Cast<ListViewItem>().Where(i => !IO.Directory.Exists((string)i.Tag)).ToList(); if (f.Count > 0) _name.Text = f.Count == 1 ? f[0].Text : $"{f.Count} files"; };
        _path.KeyDown += (_, e) => { if (e.KeyCode != Keys.Enter) return; e.SuppressKeyPress = true; Go(Real(_path.Text)); };
        _path.PreviewKeyDown += (_, e) => e.IsInputKey = e.KeyCode == Keys.Enter;
        if (IO.Path.IsPathRooted(name ?? "")) { folder = IO.Path.GetDirectoryName(name); name = IO.Path.GetFileName(name); }
        _name.Text = name ?? "";
        ActiveControl = what == What.Save ? _name : _list;
        Go(IO.Directory.Exists(folder) ? folder : _last ?? home);
    }
    private static string _last;
    private static string Real(string p) => p.StartsWith('~') ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + p[1..] : p;

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_cancel == null) return;
        int w = ClientSize.Width, h = ClientSize.Height, side = 160;
        _places.SetBounds(0, 0, side, h);
        _up.SetBounds(side + 14, 14, 56, 32);
        _new.SetBounds(w - 122, 14, 108, 32);
        _path.SetBounds(side + 78, 16, w - side - 78 - 130, 28);
        var foot = h - 52;
        _cancel.SetBounds(w - 104, foot + 8, 90, 34);
        _ok.SetBounds(w - 200, foot + 8, 90, 34);
        _hidden.Location = new Point(side + 14, foot + 14);
        var row = _name.Visible || _filter.Visible ? 40 : 0;
        _name.SetBounds(side + 14, foot - 34, w - side - 28 - (_filter.Visible ? 230 : 0), 28);
        _filter.SetBounds(w - 234, foot - 34, 220, 28);
        _list.SetBounds(side + 14, 56, w - side - 28, foot - row - 62);
        if (_list.Columns.Count > 0) _list.Columns[0].Width = Math.Max(120, _list.Width - 250);
    }
    private void Go(string p)
    {
        if (!IO.Directory.Exists(p)) { MessageBox.Show(this, "That folder isn't there.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        _at = IO.Path.GetFullPath(p);
        if (_at.Length > 1) _at = _at.TrimEnd('/');
        _path.Text = _at;
        _places.Invalidate();
        Fill();
    }
    private void Fill()
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        try
        {
            var masks = _filters.Count > 0 && _filter.SelectedIndex >= 0 ? _filters[_filter.SelectedIndex].Masks : [];
            bool Fits(string n) => masks.Length == 0 || masks.Any(m => m is "*.*" or "*" || IO.Enumeration.FileSystemName.MatchesSimpleExpression(m, n));
            foreach (var d in new IO.DirectoryInfo(_at).EnumerateFileSystemInfos().Where(i => _hidden.Checked || !i.Name.StartsWith('.')).OrderBy(i => i is IO.DirectoryInfo ? 0 : 1).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).Take(20_000))
            {
                if (d is IO.FileInfo && (_what == What.Folder || !Fits(d.Name))) continue;
                var i = new ListViewItem(d is IO.DirectoryInfo ? d.Name + "/" : d.Name) { Tag = d.FullName };
                try { i.SubItems.Add(d is IO.FileInfo f ? Size_(f.Length) : ""); i.SubItems.Add(d.LastWriteTime.ToString("yyyy-MM-dd HH:mm", Globalization.CultureInfo.InvariantCulture)); } catch (IO.IOException) { }
                _list.Items.Add(i);
            }
        }
        catch (Exception ex) when (ex is IO.IOException or UnauthorizedAccessException) { _list.Items.Add(new ListViewItem("This folder can't be opened.") { ForeColor = Look.Soft, Tag = "" }); }
        _list.EndUpdate();
    }
    private static string Size_(long b) => b < 1000 ? $"{b} B" : b < 1_000_000 ? $"{b / 1e3:0} KB" : b < 1_000_000_000 ? $"{b / 1e6:0.0} MB" : $"{b / 1e9:0.00} GB";
    private void NewFolder()
    {
        var n = "New folder";
        for (var i = 2; IO.Directory.Exists(IO.Path.Combine(_at, n)); i++) n = $"New folder {i}";
        using var f = new Form { Text = "New folder", Font = Font, BackColor = Color.White, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(340, 110), MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false };
        var t = new TextBox { Text = n, Bounds = new Rectangle(18, 18, 304, 28) };
        var ok = new Button { Text = "Create", DialogResult = DialogResult.OK, Bounds = new Rectangle(232, 60, 90, 34) };
        f.Controls.AddRange(t, ok);
        f.AcceptButton = ok;
        t.SelectAll();
        if (f.ShowDialog(this) != DialogResult.OK || t.Text.Trim().Length == 0) return;
        try { Go(IO.Directory.CreateDirectory(IO.Path.Combine(_at, t.Text.Trim().Replace('/', '-'))).FullName); }
        catch (Exception ex) when (ex is IO.IOException or UnauthorizedAccessException) { MessageBox.Show(this, "The folder couldn't be made: " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }
    private void Take()
    {
        var on = _list.SelectedItems.Cast<ListViewItem>().Select(i => (string)i.Tag).Where(p => p.Length > 0).ToList();
        if (_what == What.Folder) { Done(on.Count == 1 ? on[0] : _at); return; }
        if (_what == What.Open)
        {
            var files = on.Where(IO.File.Exists).ToArray();
            if (files.Length > 1 || files.Length == 1 && _name.Text == IO.Path.GetFileName(files[0])) { Done(files); return; }
            if (on.Count == 1 && IO.Directory.Exists(on[0]) && _name.Text.Length == 0) { Go(on[0]); return; }
        }
        if (_name.Text.Trim().Length == 0) return;
        var p = IO.Path.GetFullPath(Real(_name.Text.Trim()), _at);
        if (IO.Directory.Exists(p)) { _name.Text = ""; Go(p); return; }
        if (_what == What.Open) { if (IO.File.Exists(p)) Done(p); else MessageBox.Show(this, "That file isn't there.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        /* The ending the chosen kind has, when none was typed. */
        if (!IO.Path.HasExtension(p) && _filters.Count > 0 && _filters[Math.Max(0, _filter.SelectedIndex)].Masks.FirstOrDefault() is { } m && m.StartsWith("*.", StringComparison.Ordinal) && !m[2..].Contains('*')) p += m[1..];
        if (!IO.Directory.Exists(IO.Path.GetDirectoryName(p))) { MessageBox.Show(this, "That folder isn't there.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        if (IO.File.Exists(p) && MessageBox.Show(this, $"{IO.Path.GetFileName(p)} is there already. Replace it?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        Done(p);
    }
    private void Done(params string[] p) { Picked = p; _last = _at; DialogResult = DialogResult.OK; }
}

/// <summary>A notice of the desktop's own (notify-send, which nearly every desktop has). Without it nothing is shown.</summary>
public class NotifyIcon : Component
{
    public NotifyIcon() { }
    public NotifyIcon(IContainer c) { }
    public Icon Icon { get; set; }
    public string Text { get; set; } = "";
    public bool Visible { get; set; }
    public ContextMenuStrip ContextMenuStrip { get; set; }
    public string BalloonTipTitle { get; set; } = "";
    public string BalloonTipText { get; set; } = "";
    public event EventHandler BalloonTipClicked, BalloonTipClosed, BalloonTipShown, Click, DoubleClick;
    public void ShowBalloonTip(int ms) => ShowBalloonTip(ms, BalloonTipTitle, BalloonTipText, ToolTipIcon.None);
    public void ShowBalloonTip(int ms, string title, string text, ToolTipIcon icon)
    {
        var p = new Diagnostics.ProcessStartInfo("notify-send") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "--app-name=VeraXfer", "--icon=veraxfer", "--urgency=" + (icon == ToolTipIcon.Error ? "critical" : "normal"), "--action=default=Open", "--", title, text }) p.ArgumentList.Add(a);
        BalloonTipShown?.Invoke(this, EventArgs.Empty);
        _ = Task.Run(async () =>
        {
            var said = "";
            try { using var x = Diagnostics.Process.Start(p); using var most = new CancellationTokenSource(TimeSpan.FromMinutes(2)); try { said = await x!.StandardOutput.ReadToEndAsync(most.Token); } catch (OperationCanceledException) { x!.Kill(); } }
            catch (Win32Exception) { }
            Host.Post(() => { if (said.Contains("default")) BalloonTipClicked?.Invoke(this, EventArgs.Empty); BalloonTipClosed?.Invoke(this, EventArgs.Empty); });
        });
    }
}
