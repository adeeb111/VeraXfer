using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>
/// Explorer as a file manager: right-click menus, keyboard (F2, Del, F5, F7, Enter, Backspace), sorting by
/// column, hidden files, permissions and bookmarks. Deleting on a server moves items aside into
/// .veraxfer-removed; deleting on this PC uses the Recycle Bin. Nothing is overwritten by a rename.
/// </summary>
internal sealed partial class ExplorerView
{
    private List<FileSystemInfo> _localItems = new();
    private IReadOnlyList<RemoteEntry> _remoteItems = Array.Empty<RemoteEntry>();
    private (SortColumn By, bool Desc) _localSort = (SortColumn.Name, false);
    private (SortColumn By, bool Desc) _remoteSort = (SortColumn.Name, false);

    private bool ShowHidden => _manager.Settings.ShowHiddenFiles;

    private void SetUpFileManager()
    {
        _local.ColumnClick += (_, e) => { _localSort = Toggle(_localSort, e.Column); RenderLocal(); };
        _remote.ColumnClick += (_, e) => { _remoteSort = Toggle(_remoteSort, e.Column); RenderRemote(); };
        _local.KeyDown += (_, e) => LocalKey(e);
        /* Select all on 5,000 files fires 5,000 changes: the footer is worked out once, after they stop. */
        _local.SelectedIndexChanged += (_, _) => Soon(ref _localFooterQueued, () => { _localFooterQueued = false; LocalFooter(); });
        _remote.SelectedIndexChanged += (_, _) => Soon(ref _remoteFooterQueued, () => { _remoteFooterQueued = false; RemoteFooter(); });
        _local.ShowItemToolTips = _remote.ShowItemToolTips = true;
        _remote.KeyDown += async (_, e) => await RemoteKeyAsync(e);
        /* Windows gives up on a menu that was empty when it was asked for: these are filled just then, so it is told. */
        _local.ContextMenuStrip = new ContextMenuStrip();
        _local.ContextMenuStrip.Opening += (_, e) => { BuildLocalMenu(_local.ContextMenuStrip); e.Cancel = _local.ContextMenuStrip.Items.Count == 0; };
        _remote.ContextMenuStrip = new ContextMenuStrip();
        _remote.ContextMenuStrip.Opening += (_, e) => { BuildRemoteMenu(_remote.ContextMenuStrip); e.Cancel = _remote.ContextMenuStrip.Items.Count == 0; };
        SetUpTabsAndFilters();
    }

    private bool _localFooterQueued, _remoteFooterQueued;
    private string _localFree = "";

    private void Soon(ref bool queued, Action action)
    {
        if (queued || !IsHandleCreated) return;
        queued = true;
        BeginInvoke(action);
    }

    /// <summary>Free space is read off the window's thread: a sleeping network drive can take seconds to answer.</summary>
    private void RefreshFreeSpace()
    {
        var folder = _localPath.Text;
        _ = Task.Run(() =>
        {
            try
            {
                var root = Path.GetPathRoot(folder);
                return !string.IsNullOrEmpty(root) && new DriveInfo(root) is { IsReady: true } drive
                    ? $" · {root.TrimEnd('\\')} {TransferRow.Format(drive.AvailableFreeSpace)} free" : "";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return ""; }
        }).ContinueWith(t =>
        {
            if (IsDisposed || !IsHandleCreated || _localPath.Text != folder) return;
            _localFree = t.Result;
            LocalFooter();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private static (SortColumn, bool) Toggle((SortColumn By, bool Desc) now, int column)
    {
        var by = column switch { 1 => SortColumn.Size, 2 => SortColumn.Modified, 3 => SortColumn.Type, _ => SortColumn.Name };
        return (by, by == now.By && !now.Desc);
    }

    // ---- this PC ---------------------------------------------------------------------------

    private void RenderLocal()
    {
        var items = _localItems.Where(i => (ShowHidden || !i.Attributes.HasFlag(FileAttributes.Hidden))
                                          && NameFilter.Shows(i.Name, i is DirectoryInfo, _localFilter.Text));
        var sorted = FileSort.Sort(items, _localSort.By, _localSort.Desc, i => i is DirectoryInfo, i => i.Name,
            i => i is FileInfo f ? f.Length : 0, i => i.LastWriteTime);
        _local.BeginUpdate();
        _local.Items.Clear();
        foreach (var i in sorted)
            _local.Items.Add(new ListViewItem(new[] { i.Name, i is FileInfo f ? TransferRow.Format(f.Length) : "", ShortDate(i.LastWriteTime) }) { Tag = i, ToolTipText = i.LastWriteTime.ToString("yyyy-MM-dd HH:mm") });
        _local.EndUpdate();
        LocalFooter();
        RefreshFreeSpace();
    }

    /// <summary>Today's time, this year's day, or the full date: short enough that the column never cuts it off.</summary>
    private static string ShortDate(DateTime t) =>
        t == default ? "" : t.Date == DateTime.Today ? t.ToString("HH:mm") : t.Year == DateTime.Today.Year ? t.ToString("MMM d") : t.ToString("yyyy-MM-dd");

    /// <summary>"24 items · 1 selected (1.9 GB) · C: 214 GB free".</summary>
    private void LocalFooter()
    {
        var sel = LocalSelection();
        var text = $"{_local.Items.Count} item{(_local.Items.Count == 1 ? "" : "s")}";
        if (sel.Count > 0) text += $" · {sel.Count} selected" + (sel.OfType<FileInfo>().Sum(f => f.Length) is > 0 and var bytes ? $" ({TransferRow.Format(bytes)})" : "");
        _localFooter.Text = text + _localFree;
    }

    private void RemoteFooter()
    {
        var sel = RemoteSelection();
        var text = _target == null ? "Not connected" : $"{_remote.Items.Count} item{(_remote.Items.Count == 1 ? "" : "s")}";
        if (sel.Count > 0) text += $" · {sel.Count} selected" + (sel.Where(e => !e.IsDirectory).Sum(e => e.Size) is > 0 and var bytes ? $" ({TransferRow.Format(bytes)})" : "");
        if (_target != null && _tabs[_tab].Caps?.FreeBytes is { } free) text += $" · {TransferRow.Format(free)} free";
        _remoteFooter.Text = text;
        /* In the empty list itself, where people look: what to do, what it is doing, or why it didn't work. */
        var problem = _tabs[_tab].Problem;
        _remoteHint.Text = problem ?? (_profile == null ? "Type a server above and press Connect, or pick one from Saved." : $"Connecting to {_profile.Name}…");
        _remoteHint.ForeColor = problem == null ? Theme.Muted : Theme.Failure;
        _remoteHint.Visible = _target == null;
    }

    private List<FileSystemInfo> LocalSelection() => _local.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<FileSystemInfo>().ToList();

    private void LocalKey(KeyEventArgs e)
    {
        var handled = true;
        switch (e.KeyCode)
        {
            case Keys.F2: RenameLocal(); break;
            case Keys.Delete: DeleteLocal(); break;
            case Keys.F5: LoadLocal(LocalFolder); break;
            case Keys.F7: NewLocalFolder(); break;
            case Keys.Back: LocalUp(); break;
            case Keys.Enter: if (LocalSelection() is [DirectoryInfo d]) LoadLocal(d.FullName); break;
            default: handled = false; break;
        }
        e.Handled = e.SuppressKeyPress = handled;
    }

    private void BuildLocalMenu(ContextMenuStrip menu)
    {
        menu.Items.Clear();
        var sel = LocalSelection();
        if (sel is [DirectoryInfo d])
        {
            menu.Items.Add("Open", null, (_, _) => LoadLocal(d.FullName));
            menu.Items.Add("Folder size", null, async (_, _) => await LocalFolderSizeAsync(d));
        }
        if (sel.Count > 0) menu.Items.Add("Upload →", null, async (_, _) => await UploadAsync(sel));
        if (sel.Count == 1) menu.Items.Add(Item("Rename", "F2", RenameLocal));
        if (sel.Count > 0) menu.Items.Add(Item(sel.All(HasRecycleBin) ? "Delete (Recycle Bin)" : "Delete permanently…", "Del", DeleteLocal));
        menu.Items.Add(Item("New folder", "F7", NewLocalFolder));
        if (sel.Count > 0) menu.Items.Add("Copy path", null, (_, _) => CopyPaths(sel.Select(s => s.FullName)));
        if (sel is [FileInfo file]) menu.Items.Add("Show in File Explorer", null, (_, _) => Shell.Reveal(file.FullName));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item("Refresh", "F5", () => LoadLocal(LocalFolder)));
        menu.Items.Add(HiddenToggle());
    }

    private void RenameLocal()
    {
        if (LocalSelection() is not [var item]) return;
        using var dlg = new NameDialog("Rename", "New name", item.Name, local: true);
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Value == item.Name) return;
        try
        {
            /* Only ever a name in the same folder: never a drive, a folder elsewhere or through a link. */
            var to = LocalNames.Inside(Path.GetDirectoryName(item.FullName)!, dlg.Value);
            if (LocalFiles.IsLink(item.FullName)) throw new IOException($"{item.Name} is a link; rename it in File Explorer.");
            /* readme.txt to README.txt is the same name to Windows: a change of case only, never "already exists". */
            var caseOnly = string.Equals(to, item.FullName, StringComparison.OrdinalIgnoreCase);
            if (!caseOnly && (File.Exists(to) || Directory.Exists(to))) throw new IOException($"{dlg.Value} already exists here.");
            if (caseOnly)
            {
                /* Through a temporary name, which Windows needs for a case-only rename of a folder. */
                var temp = item.FullName + ".vx-rename-" + Guid.NewGuid().ToString("N")[..6];
                if (item is DirectoryInfo) { Directory.Move(item.FullName, temp); Directory.Move(temp, to); }
                else File.Move(item.FullName, to);
            }
            else if (item is DirectoryInfo) Directory.Move(item.FullName, to); else File.Move(item.FullName, to);
            LoadLocal(LocalFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { _status.Text = ex.Message; }
    }

    private void CopyPaths(IEnumerable<string> paths) =>
        _status.Text = Ui.TrySetClipboard(string.Join(Environment.NewLine, paths)) ? "Path copied." : Ui.ClipboardBusy;

    /// <summary>Windows has a Recycle Bin for this PC's own drives only: on a network folder or a USB stick a delete is final.</summary>
    private static bool HasRecycleBin(FileSystemInfo item)
    {
        var root = Path.GetPathRoot(item.FullName);
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        try { return new DriveInfo(root).DriveType == DriveType.Fixed; }
        catch (ArgumentException) { return false; }
    }

    private bool _deleting;

    private async void DeleteLocal()
    {
        var sel = LocalSelection();
        if (sel.Count == 0 || _deleting) return;
        var what = sel.Count == 1 ? sel[0].Name : $"{sel.Count} items";
        var recycle = sel.All(HasRecycleBin);
        var answer = recycle
            ? MessageBox.Show(this, $"Move {what} to the Recycle Bin?", "Delete", MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2)
            : MessageBox.Show(this, $"Delete {what} permanently?\n\nThis drive has no Recycle Bin, so this can't be undone.", "Delete", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.OK) return;
        _deleting = true;
        _status.Text = $"Deleting {what}…";
        try
        {
            await OnShellThread(() =>
            {
                /* A folder with files in it goes only where it can come back. Looked at before anything is deleted. */
                if (!recycle && sel.OfType<DirectoryInfo>().FirstOrDefault(d => !LocalFiles.IsLink(d.FullName) && d.EnumerateFileSystemInfos().Any()) is { } full)
                    throw new IOException($"{full.Name} isn't empty and this drive has no Recycle Bin. Delete what is in it first. Nothing was deleted.");
                foreach (var i in sel)
                {
                    /* The Recycle Bin, so it can be restored; a link is removed as a link, never what it points to. */
                    if (i is DirectoryInfo && (!recycle || LocalFiles.IsLink(i.FullName))) Directory.Delete(i.FullName);
                    else if (!recycle) File.Delete(i.FullName);
                    else if (i is DirectoryInfo)
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(i.FullName, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    else
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(i.FullName, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                }
            });
            if (!IsDisposed) _status.Text = recycle ? $"Moved {what} to the Recycle Bin." : $"Deleted {what}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException) { if (!IsDisposed) _status.Text = ex.Message; }
        finally { _deleting = false; }
        if (!IsDisposed) LoadLocal(LocalFolder);
    }

    /// <summary>Runs work on a thread of its own, so a big folder never freezes the window. Windows' Recycle Bin needs the STA kind.</summary>
    private static Task OnShellThread(Action work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            /* Whatever went wrong is given to the caller, which says it. */
            try { work(); done.SetResult(); }
            catch (Exception ex) { done.SetException(ex); }
        }) { IsBackground = true, Name = "Delete" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private void NewLocalFolder()
    {
        using var dlg = new NameDialog("New folder", "Name", "New folder", local: true);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var path = LocalNames.Inside(LocalFolder, dlg.Value);
            if (Directory.Exists(path) || File.Exists(path)) throw new IOException($"{dlg.Value} already exists here.");
            Directory.CreateDirectory(path);
            LoadLocal(LocalFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { _status.Text = ex.Message; }
    }

    // ---- server ----------------------------------------------------------------------------

    private void RenderRemote()
    {
        var items = _remoteItems.Where(e => (ShowHidden || !RemoteFiles.IsHidden(e.Name))
                                            && NameFilter.Shows(e.Name, e.IsDirectory, _remoteFilter.Text));
        var sorted = FileSort.Sort(items, _remoteSort.By, _remoteSort.Desc, e => e.IsDirectory, e => e.Name, e => e.Size, e => e.Modified);
        _remote.BeginUpdate();
        _remote.Items.Clear();
        foreach (var e in sorted)
            _remote.Items.Add(new ListViewItem(new[]
            {
                e.Name + (e.IsLink ? "  →" : ""),
                e.IsDirectory ? "" : TransferRow.Format(e.Size),
                ShortDate(e.Modified),
                e.Mode is { } m ? RemoteFiles.FormatMode(m) : "",
            }) { Tag = e, ToolTipText = e.Modified == default ? "" : e.Modified.ToString("yyyy-MM-dd HH:mm") });
        _remote.EndUpdate();
        RemoteFooter();
    }

    private List<RemoteEntry> RemoteSelection() => _remote.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<RemoteEntry>().ToList();

    private async Task RemoteKeyAsync(KeyEventArgs e)
    {
        /* Decided before anything is awaited: Windows reads Handled as soon as the key handler returns. */
        Func<Task>? work = e.KeyCode switch
        {
            Keys.F2 => RenameRemoteAsync,
            Keys.Delete => DeleteRemoteAsync,
            Keys.F5 => () => LoadRemoteAsync(RemoteFolder),
            Keys.F7 => NewRemoteFolderAsync,
            Keys.Back => () => LoadRemoteAsync(RemotePath.Folder(RemoteFolder)),
            Keys.Enter => () => RemoteSelection() is [{ IsDirectory: true } d] ? LoadRemoteAsync(d.FullPath) : Task.CompletedTask,
            _ => null,
        };
        if (work == null) return;
        e.Handled = e.SuppressKeyPress = true;
        await work();
    }

    private void BuildRemoteMenu(ContextMenuStrip menu)
    {
        menu.Items.Clear();
        if (_target == null) { menu.Items.Add(new ToolStripMenuItem("Open a server first") { Enabled = false }); return; }
        var sel = RemoteSelection();
        if (sel is [{ IsDirectory: true } d])
        {
            menu.Items.Add("Open", null, async (_, _) => await LoadRemoteAsync(d.FullPath));
            menu.Items.Add("Folder size", null, async (_, _) => await RemoteFolderSizeAsync(d));
        }
        if (sel.Count > 0) menu.Items.Add("← Download", null, async (_, _) => await DownloadAsync(sel));
        if (sel is [{ IsDirectory: false }]) menu.Items.Add("Edit", null, async (_, _) => await EditAsync());
        if (sel.Count == 1) menu.Items.Add(Item("Rename", "F2", async () => await RenameRemoteAsync()));
        if (sel.Count > 0) menu.Items.Add(Item("Delete (moved aside)", "Del", async () => await DeleteRemoteAsync()));
        menu.Items.Add(Item("New folder", "F7", async () => await NewRemoteFolderAsync()));
        if (sel is [var one] && _target is IRemotePermissions) menu.Items.Add("Permissions…", null, async (_, _) => await PermissionsAsync(one));
        if (sel.Count > 0) menu.Items.Add("Copy path", null, (_, _) => CopyPaths(sel.Select(s => s.FullPath)));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item("Refresh", "F5", async () => await LoadRemoteAsync(RemoteFolder)));
        menu.Items.Add(HiddenToggle());
        menu.Items.Add("Clean up backups here…", null, (_, _) => { using var dlg = new CleanupDialog(_target, RemoteFolder); dlg.ShowDialog(this); });
        var abandoned = StagedUploads.Abandoned(_remoteItems, DateTime.Now, TimeSpan.FromDays(1));
        if (abandoned.Count > 0)
            menu.Items.Add($"Remove {abandoned.Count} unfinished upload{(abandoned.Count == 1 ? "" : "s")} here…", null, async (_, _) => await RemoveAbandonedAsync(abandoned));
    }

    private async Task RemoveAbandonedAsync(List<RemoteEntry> abandoned)
    {
        if (_target == null) return;
        var bytes = abandoned.Sum(e => e.Size);
        if (MessageBox.Show(this, $"Delete {abandoned.Count} unfinished upload{(abandoned.Count == 1 ? "" : "s")} ({TransferRow.Format(bytes)}) left by VeraXfer in this folder?\n\n" +
                "They are temporary files from uploads that never finished. Sending those files again starts from the beginning.",
                "Unfinished uploads", MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        var target = _target;
        await RunRemoteAsync(async () =>
        {
            foreach (var e in abandoned)
            {
                await target.DeleteAsync(e.FullPath, CancellationToken.None);
                StagedUploads.Forget(e.Name);
            }
            return $"Removed {abandoned.Count} unfinished upload{(abandoned.Count == 1 ? "" : "s")}.";
        });
    }

    private async Task RenameRemoteAsync()
    {
        if (_target == null || RemoteSelection() is not [var item]) return;
        using var dlg = new NameDialog("Rename", "New name", item.Name);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        await RunRemoteAsync(async () => { await RemoteFiles.RenameAsync(_target, item, dlg.Value, CancellationToken.None); return $"Renamed to {dlg.Value}."; });
    }

    private async Task DeleteRemoteAsync()
    {
        if (_target == null) return;
        var sel = RemoteSelection();
        if (sel.Count == 0) return;
        var what = sel.Count == 1 ? sel[0].Name : $"{sel.Count} items";
        if (MessageBox.Show(this, $"Delete {what}?\n\nThey're moved into {FolderSync.RemovedFolder} in this folder, so you can move them back. Clean up backups empties it for good.",
                "Delete on server", MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        var folder = RemoteFolder;
        await RunRemoteAsync(async () =>
        {
            var batch = await RemoteFiles.MoveAsideAsync(_target, folder, sel, DateTime.UtcNow, CancellationToken.None);
            return $"Moved {what} to {batch}.";
        });
    }

    private async Task NewRemoteFolderAsync()
    {
        if (_target == null) return;
        using var dlg = new NameDialog("New folder", "Name", "New folder");
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var folder = RemoteFolder;
        await RunRemoteAsync(async () => { await RemoteFiles.NewFolderAsync(_target, folder, dlg.Value, CancellationToken.None); return $"Made {dlg.Value}."; });
    }

    private async Task PermissionsAsync(RemoteEntry entry)
    {
        if (_target == null) return;
        using var dlg = new PermissionsDialog(entry);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        await RunRemoteAsync(async () =>
        {
            var n = await RemoteFiles.SetModeAsync(_target, entry, dlg.Mode, dlg.Inside, CancellationToken.None);
            return n == 1 ? $"{entry.Name} is now {RemoteFiles.FormatMode(dlg.Mode)}." : $"Permissions set on {n} items.";
        });
    }

    /// <summary>Runs one server action, shows its result or error, then refreshes the folder.</summary>
    private async Task RunRemoteAsync(Func<Task<string>> action)
    {
        var target = _target;
        /* Rename, delete and new folder: the connection stays open until the change is done. */
        using (target != null ? InUse(target) : null)
        {
            try { _status.Text = await action(); }
            /* Any server error (SSH, FTP, network) or a refused name is shown, like the folder listing does. */
            catch (Exception ex) { _status.Text = ex.Message; }
        }
        /* Refreshed only if the same server is still open (not after a tab switch). */
        if (_target == target) await LoadRemoteAsync(_remoteShown ?? _remotePath.Text);
    }

    // ---- shared ----------------------------------------------------------------------------

    private ToolStripMenuItem HiddenToggle()
    {
        var item = new ToolStripMenuItem("Show hidden files") { Checked = ShowHidden, CheckOnClick = true };
        item.Click += (_, _) =>
        {
            _manager.Settings.ShowHiddenFiles = item.Checked;
            _manager.SaveSettings();
            RenderLocal();
            RenderRemote();
        };
        return item;
    }

    private static ToolStripMenuItem Item(string text, string keys, Action run) =>
        new(text, null, (_, _) => run()) { ShortcutKeyDisplayString = keys };

    private void ShowBookmarks(Control anchor)
    {
        var menu = Ui.OneShot();
        if (_profile is not { } p) { menu.Items.Add(new ToolStripMenuItem("Open a server first") { Enabled = false }); menu.Show(anchor, 0, anchor.Height); return; }
        var here = RemoteFolder;
        if (p.OneOffId != null)
            menu.Items.Add(new ToolStripMenuItem("Bookmarks are for saved servers (add it under Servers)") { Enabled = false });
        else if (_target != null && here.Length > 0 && !p.Bookmarks.Contains(here))
            menu.Items.Add("Bookmark this folder", null, (_, _) => { p.Bookmarks.Add(here); _manager.SaveSettings(); _status.Text = $"Bookmarked {here}."; });
        if (p.Bookmarks.Contains(here))
            menu.Items.Add("Remove this bookmark", null, (_, _) => { p.Bookmarks.Remove(here); _manager.SaveSettings(); });
        if (p.Bookmarks.Count > 0) menu.Items.Add(new ToolStripSeparator());
        foreach (var b in p.Bookmarks.OrderBy(b => b, NaturalComparer.Instance))
            menu.Items.Add(b, null, async (_, _) =>
            {
                if (_target == null) await ConnectAsync();
                await LoadRemoteAsync(b);
            });
        if (menu.Items.Count == 0) menu.Items.Add(new ToolStripMenuItem("Open a folder, then bookmark it") { Enabled = false });
        menu.Show(anchor, 0, anchor.Height);
    }

    /// <summary>Up one folder from what the box shows; a blank or malformed box goes to this PC's Downloads instead of failing.</summary>
    private void LocalUp()
    {
        DirectoryInfo? parent = null;
        try { if (!string.IsNullOrWhiteSpace(LocalFolder)) parent = Directory.GetParent(LocalFolder.Trim()); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or System.Security.SecurityException) { }
        if (parent != null) LoadLocal(parent.FullName);
        else if (string.IsNullOrWhiteSpace(LocalFolder) || !Directory.Exists(LocalFolder)) LoadLocal(AppPaths.DefaultDownloads);
    }
}
