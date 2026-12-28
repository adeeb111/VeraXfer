using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App;

/// <summary>Explorer: files and whole folders both ways, drag and drop between the panes, and what to do when a name is taken.</summary>
internal sealed partial class ExplorerView
{
    /// <summary>Most files one folder transfer may add, and how deep it goes.</summary>
    private const int MaxFiles = 10_000, MaxDepth = 32;

    private const string LocalFormat = "VeraXfer.LocalItems", RemoteFormat = "VeraXfer.RemoteItems";

    private void SetUpDragAndDrop()
    {
        _local.ItemDrag += (_, _) =>
        {
            var items = _local.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<FileSystemInfo>().Select(f => f.FullName).ToArray();
            if (items.Length > 0) DoDragDrop(new DataObject(LocalFormat, items), DragDropEffects.Copy);
        };
        _remote.ItemDrag += (_, _) =>
        {
            var items = _remote.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<RemoteEntry>().ToArray();
            if (items.Length > 0) DoDragDrop(new DataObject(RemoteFormat, items), DragDropEffects.Copy);
        };
        /* Onto the server: from the left pane, or files and folders from Windows Explorer. */
        _remote.AllowDrop = true;
        _remote.DragEnter += (_, e) => e.Effect = e.Data?.GetDataPresent(LocalFormat) == true || e.Data?.GetDataPresent(DataFormats.FileDrop) == true
            ? DragDropEffects.Copy : DragDropEffects.None;
        /* The drop only copies the list out; the work (and any question it asks) starts after the drop has returned,
           so Windows Explorer, which waits for the drop, is never frozen behind a message box. */
        _remote.DragDrop += (_, e) =>
        {
            var paths = (e.Data?.GetData(LocalFormat) as string[] ?? e.Data?.GetData(DataFormats.FileDrop) as string[] ?? Array.Empty<string>()).ToArray();
            BeginInvoke(new Action(async () =>
                await UploadAsync(paths.Select(p => Directory.Exists(p) ? (FileSystemInfo)new DirectoryInfo(p) : new FileInfo(p)).Where(f => f.Exists).ToList())));
        };
        /* Onto this PC: from the right pane. */
        _local.AllowDrop = true;
        _local.DragEnter += (_, e) => e.Effect = e.Data?.GetDataPresent(RemoteFormat) == true ? DragDropEffects.Copy : DragDropEffects.None;
        _local.DragDrop += (_, e) =>
        {
            if (e.Data?.GetData(RemoteFormat) is RemoteEntry[] entries) BeginInvoke(new Action(async () => await DownloadAsync(entries.ToArray())));
        };
    }

    private enum Conflict { Replace, Skip, KeepBoth, Cancel }

    // ---- upload: files and folders to the open server folder ----------------------------------

    private async Task UploadAsync(IReadOnlyList<FileSystemInfo> items)
    {
        if (_profile is not { } p) { _status.Text = "Open a server first: type it above and press Enter."; return; }
        /* This server, for the whole operation: switching tabs part-way never sends anything to another server. */
        if (_target is not { } target) { _status.Text = "Connect to the server first (Enter in quick connect)."; return; }
        using var use = InUse(target);
        if (items.Count == 0) { _status.Text = "Select files or folders on the left, or drag them onto the server."; return; }
        var folder = RemoteFolder;
        /* Asked before anything happens on the server: Cancel leaves it exactly as it was, with no empty folders. */
        if (AfterCommands.Ask(this, new[] { p }) is not { } runAfter) return;
        try
        {
            /* What goes where: each file with the server folder it belongs in. Links are never followed.
               Walked off the window's thread: up to 10,000 files on a slow disk would freeze it. */
            _status.Text = "Reading the folders…";
            var (plan, folders) = await Task.Run(() =>
            {
                var found = new List<(FileInfo File, string RemoteDir)>();
                var made = new List<string>();
                void Walk(DirectoryInfo dir, string remoteDir, int depth)
                {
                    if (depth > MaxDepth || found.Count >= MaxFiles) return;
                    made.Add(remoteDir);
                    foreach (var f in dir.EnumerateFiles().Where(f => !LocalFiles.IsLink(f.FullName))) if (found.Count < MaxFiles) found.Add((f, remoteDir));
                    foreach (var d in dir.EnumerateDirectories().Where(d => d.LinkTarget == null && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                        Walk(d, RemotePath.Combine(remoteDir, d.Name), depth + 1);
                }
                foreach (var item in items)
                {
                    if (item is FileInfo f) found.Add((f, folder));
                    else if (item is DirectoryInfo d && d.LinkTarget == null) Walk(d, RemotePath.Combine(folder, d.Name), 1);
                }
                return (found, made);
            });

            /* Every folder, also one with only folders in it: a server makes one level at a time. Parents come before children. */
            _status.Text = "Preparing folders on the server…";
            foreach (var dir in folders)
                await target.CreateFolderAsync(dir, CancellationToken.None);

            /* Names already on the server, per folder, for the conflict question; read before asking, so it can say how many there are. */
            var existing = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var dir in plan.Select(x => x.RemoteDir).Distinct())
                existing[dir] = (await target.ListAsync(dir, CancellationToken.None)).Where(e => !e.IsDirectory).Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
            var conflicts = plan.Select(x => existing[x.RemoteDir].Contains(x.File.Name)).ToArray();
            if (plan.Count >= MaxFiles) _status.Text = $"Only the first {MaxFiles:N0} files are sent in one go.";

            /* Several files sent in one go show as one grid in the live view. */
            Guid? batch = plan.Count > 1 ? Guid.NewGuid() : null;
            var batchName = items.Count == 1 ? items[0].Name : $"{plan.Count} files";
            Conflict? forAll = null;
            var added = 0;
            var skipped = 0;
            var stopped = false;
            for (var i = 0; i < plan.Count; i++)
            {
                var (file, dir) = plan[i];
                var names = existing[dir];
                string? remoteName = null;
                if (names.Contains(file.Name))
                {
                    var choice = forAll ?? AskConflict(file.Name, upload: true, Later(conflicts, i), out forAll);
                    if (choice == Conflict.Cancel) { stopped = true; break; }
                    if (choice == Conflict.Skip) { skipped++; continue; }
                    if (choice == Conflict.KeepBoth) remoteName = FreeName(file.Name, names);
                }
                names.Add(remoteName ?? file.Name);
                _manager.AddUpload(file.FullName, new[] { JobManager.WithFolder(p, dir) }, remoteName: remoteName, runAfterCommands: runAfter, batch: batch, batchName: batchName);
                added++;
            }
            _status.Text = stopped ? Stopped(added, "upload")
                : plan.Count == 0 && folders.Count > 0 ? $"{folders.Count} empty folder{(folders.Count == 1 ? "" : "s")} made on the server."
                : $"{added} upload{(added == 1 ? "" : "s")} added to Transfers{(skipped > 0 ? $", {skipped} skipped" : "")}.";
            RefreshWhenDone(folder, target);
        }
        /* Any server error (SSH, FTP, network) or a refused name is shown, like the folder listing does. */
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    // ---- download: files and folders from the server to the open local folder -------------------

    private async Task DownloadAsync(IReadOnlyList<RemoteEntry> entries)
    {
        if (_profile is not { } p) { _status.Text = "Open a server first: type it above and press Enter."; return; }
        /* This server, for the whole operation: switching tabs part-way never sends anything to another server. */
        if (_target is not { } target) { _status.Text = "Connect to the server first (Enter in quick connect)."; return; }
        using var use2 = InUse(target);
        if (entries.Count == 0) { _status.Text = "Select files or folders on the right, or drag them here."; return; }
        var root = LocalFolder;
        try
        {
            /* Server names are untrusted: every folder is made through the same check as file names (inside the chosen folder, no links). */
            var plan = new List<(RemoteEntry File, string LocalDir)>();
            async Task Walk(RemoteEntry dir, string localDir, int depth)
            {
                if (depth > MaxDepth || plan.Count >= MaxFiles) return;
                var here = SegmentedDownloader.PathInside(localDir, dir.Name);
                Directory.CreateDirectory(here);
                foreach (var e in await target.ListAsync(dir.FullPath, CancellationToken.None))
                {
                    if (plan.Count >= MaxFiles) return;
                    if (e.IsDirectory) await Walk(e, here, depth + 1);
                    else plan.Add((e, here));
                }
            }
            _status.Text = "Reading the server's folders…";
            foreach (var e in entries)
            {
                if (e.IsDirectory) await Walk(e, root, 1);
                else plan.Add((e, root));
            }
            if (plan.Count >= MaxFiles) _status.Text = $"Only the first {MaxFiles:N0} files are fetched in one go.";

            var conflicts = plan.Select(x => File.Exists(SegmentedDownloader.PathInside(x.LocalDir, x.File.Name))).ToArray();
            Conflict? forAll = null;
            var added = 0;
            var skipped = 0;
            var stopped = false;
            for (var i = 0; i < plan.Count; i++)
            {
                var (file, dir) = plan[i];
                if (conflicts[i])
                {
                    /* A file here is never overwritten: skip it, or keep both (the new one gets a (1) name). */
                    var choice = forAll ?? AskConflict(file.Name, upload: false, Later(conflicts, i), out forAll);
                    if (choice == Conflict.Cancel) { stopped = true; break; }
                    if (choice == Conflict.Skip) { skipped++; continue; }
                }
                _manager.AddRemoteFetch(p, file.FullPath, dir);
                added++;
            }
            _status.Text = stopped ? Stopped(added, "download") : $"{added} download{(added == 1 ? "" : "s")} added to Transfers{(skipped > 0 ? $", {skipped} skipped" : "")}.";
            LoadLocal(root);
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    /// <summary>After Cancel: what had been added before it goes on, and the rest is left out.</summary>
    private static string Stopped(int added, string kind) =>
        added == 0 ? "Cancelled. Nothing was added to Transfers." : $"Cancelled. {added} {kind}{(added == 1 ? " was" : "s were")} already added to Transfers.";

    /// <summary>"name (1).ext", "name (2).ext"… the first one not on the server.</summary>
    private static string FreeName(string name, HashSet<string> taken)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var n = 1; ; n++)
        {
            var candidate = $"{stem} ({n}){ext}";
            if (!taken.Contains(candidate)) return candidate;
        }
    }

    /// <summary>How many names after this one are taken too: what "Do this for the other …" counts.</summary>
    private static int Later(bool[] conflicts, int index) => conflicts.Skip(index + 1).Count(c => c);

    /// <summary>
    /// Lists the folder again once these uploads finish, only if the same server is still the open tab. Woken by the
    /// transfers themselves (JobChanged), never by a timer.
    /// </summary>
    private void RefreshWhenDone(string folder, IDeliveryTarget target, IReadOnlyCollection<TransferJob>? only = null)
    {
        static bool Busy(TransferJob j) => j.State is JobState.Queued or JobState.Running or JobState.Delivering;
        var jobs = (only ?? _manager.Jobs.Where(j => j.Kind == JobKind.Upload && Busy(j)).ToList()).ToHashSet();
        var fired = 0;
        EventHandler<TransferJob>? changed = null;
        void Check()
        {
            if (jobs.Any(j => Busy(j) && !j.Removed) || Interlocked.Exchange(ref fired, 1) == 1) return;
            _manager.JobChanged -= changed;
            Ui.Post(this, async () =>
            {
                if (_target == target && _remoteShown == folder) await LoadRemoteAsync(folder);
            });
        }
        changed = (_, j) => { if (jobs.Contains(j)) Check(); };
        _manager.JobChanged += changed;
        Check();
    }

    /// <summary>The name is taken: replace (uploads only; the old file is backed up if the server is set to), skip, keep both, or stop there.</summary>
    private Conflict AskConflict(string name, bool upload, int remaining, out Conflict? forAll)
    {
        using var dlg = new Form
        {
            Text = "Already there", Font = Theme.Body, BackColor = Theme.Surface, FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false, StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false,
        };
        Ui.SizeTo(dlg, 540, 170);
        int P(int v) => LogicalToDeviceUnits(v);
        Theme.ApplyChrome(dlg, Theme.Surface);
        var text = new Label
        {
            AutoSize = false, Location = new Point(P(20), P(18)), Size = new Size(P(500), P(48)), Font = Theme.BodyStrong,
            Text = upload ? $"{name} is already on the server." : $"{name} is already in this folder.",
        };
        var all = new CheckBox { AutoSize = true, Location = new Point(P(20), P(72)), Text = remaining == 1 ? "Do this for the other conflict" : $"Do this for the other {remaining} conflicts", Visible = remaining > 0 };
        /* Esc and the X are Cancel: closing the question never decides for the files after it. */
        var result = Conflict.Cancel;
        var x = P(540 - 20);
        Button Add(string label, Conflict c, bool primary = false)
        {
            var b = Ui.Button(label, primary: primary, width: 110);
            x -= b.Width;
            b.Location = new Point(x, P(118));
            x -= P(8);
            b.Click += (_, _) => { result = c; dlg.DialogResult = DialogResult.OK; };
            dlg.Controls.Add(b);
            return b;
        }
        Add("Keep both", Conflict.KeepBoth, primary: true);
        Add("Skip", Conflict.Skip);
        if (upload) Add("Replace", Conflict.Replace);
        dlg.CancelButton = Add("Cancel", Conflict.Cancel);
        dlg.Controls.AddRange(new Control[] { text, all });
        dlg.ShowDialog(this);
        forAll = all.Checked && result != Conflict.Cancel ? result : null;
        return result;
    }
}
