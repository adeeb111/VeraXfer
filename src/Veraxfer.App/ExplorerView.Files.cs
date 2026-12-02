using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;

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

    private void SetUpFileManager(FlowLayoutPanel remoteTop)
    {
        _local.ColumnClick += (_, e) => { _localSort = Toggle(_localSort, e.Column); RenderLocal(); };
        _remote.ColumnClick += (_, e) => { _remoteSort = Toggle(_remoteSort, e.Column); RenderRemote(); };
        _local.KeyDown += (_, e) => LocalKey(e);
        _remote.KeyDown += async (_, e) => await RemoteKeyAsync(e);
        _local.ContextMenuStrip = new ContextMenuStrip();
        _local.ContextMenuStrip.Opening += (_, _) => BuildLocalMenu(_local.ContextMenuStrip);
        _remote.ContextMenuStrip = new ContextMenuStrip();
        _remote.ContextMenuStrip.Opening += (_, _) => BuildRemoteMenu(_remote.ContextMenuStrip);

        var star = Ui.Button("", width: 40, icon: Glyph.Star);
        new ToolTip().SetToolTip(star, "Bookmarks on this server");
        star.Click += (_, _) => ShowBookmarks(star);
        remoteTop.Controls.Add(star);
        SetUpTabsAndFilters(remoteTop);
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
            _local.Items.Add(new ListViewItem(new[] { i is DirectoryInfo ? i.Name + "\\" : i.Name, i is FileInfo f ? TransferRow.Format(f.Length) : "", i.LastWriteTime.ToString("yyyy-MM-dd HH:mm") }) { Tag = i });
        _local.EndUpdate();
    }

    private List<FileSystemInfo> LocalSelection() => _local.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<FileSystemInfo>().ToList();

    private void LocalKey(KeyEventArgs e)
    {
        var handled = true;
        switch (e.KeyCode)
        {
            case Keys.F2: RenameLocal(); break;
            case Keys.Delete: DeleteLocal(); break;
            case Keys.F5: LoadLocal(_localPath.Text); break;
            case Keys.F7: NewLocalFolder(); break;
            case Keys.Back: if (Directory.GetParent(_localPath.Text) is { } parent) LoadLocal(parent.FullName); break;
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
        if (sel.Count > 0) menu.Items.Add(Item("Delete (Recycle Bin)", "Del", DeleteLocal));
        menu.Items.Add(Item("New folder", "F7", NewLocalFolder));
        if (sel.Count > 0) menu.Items.Add("Copy path", null, (_, _) => Ui.TrySetClipboard(string.Join(Environment.NewLine, sel.Select(s => s.FullName))));
        if (sel is [FileInfo file]) menu.Items.Add("Show in File Explorer", null, (_, _) => Shell.Reveal(file.FullName));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item("Refresh", "F5", () => LoadLocal(_localPath.Text)));
        menu.Items.Add(HiddenToggle());
    }

    private void RenameLocal()
    {
        if (LocalSelection() is not [var item]) return;
        using var dlg = new NameDialog("Rename", "New name", item.Name);
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Value == item.Name) return;
        var to = Path.Combine(Path.GetDirectoryName(item.FullName)!, dlg.Value);
        try
        {
            if (LocalFiles.IsLink(item.FullName)) throw new IOException($"{item.Name} is a link; rename it in File Explorer.");
            if (File.Exists(to) || Directory.Exists(to)) throw new IOException($"{dlg.Value} already exists here.");
            if (item is DirectoryInfo) Directory.Move(item.FullName, to); else File.Move(item.FullName, to);
            LoadLocal(_localPath.Text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _status.Text = ex.Message; }
    }

    private void DeleteLocal()
    {
        var sel = LocalSelection();
        if (sel.Count == 0) return;
        var what = sel.Count == 1 ? sel[0].Name : $"{sel.Count} items";
        if (MessageBox.Show(this, $"Move {what} to the Recycle Bin?", "Delete", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        try
        {
            foreach (var i in sel)
            {
                /* The Recycle Bin, so it can be restored; a link is removed as a link, never what it points to. */
                if (i is DirectoryInfo && !LocalFiles.IsLink(i.FullName))
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(i.FullName, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                else
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(i.FullName, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException) { _status.Text = ex.Message; }
        LoadLocal(_localPath.Text);
    }

    private void NewLocalFolder()
    {
        using var dlg = new NameDialog("New folder", "Name", "New folder");
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var path = Path.Combine(_localPath.Text, dlg.Value);
        try
        {
            if (Directory.Exists(path) || File.Exists(path)) throw new IOException($"{dlg.Value} already exists here.");
            Directory.CreateDirectory(path);
            LoadLocal(_localPath.Text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _status.Text = ex.Message; }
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
                (e.IsDirectory ? e.Name + "/" : e.Name) + (e.IsLink ? "  →" : ""),
                e.IsDirectory ? "" : TransferRow.Format(e.Size),
                e.Modified == default ? "" : e.Modified.ToString("yyyy-MM-dd HH:mm"),
                e.Mode is { } m ? RemoteFiles.FormatMode(m) : "",
            }) { Tag = e });
        _remote.EndUpdate();
    }

    private List<RemoteEntry> RemoteSelection() => _remote.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<RemoteEntry>().ToList();

    private async Task RemoteKeyAsync(KeyEventArgs e)
    {
        var handled = true;
        switch (e.KeyCode)
        {
            case Keys.F2: e.SuppressKeyPress = true; await RenameRemoteAsync(); break;
            case Keys.Delete: e.SuppressKeyPress = true; await DeleteRemoteAsync(); break;
            case Keys.F5: e.SuppressKeyPress = true; await LoadRemoteAsync(_remotePath.Text); break;
            case Keys.F7: e.SuppressKeyPress = true; await NewRemoteFolderAsync(); break;
            case Keys.Back: e.SuppressKeyPress = true; await LoadRemoteAsync(RemotePath.Folder(_remotePath.Text)); break;
            case Keys.Enter:
                e.SuppressKeyPress = true;
                if (RemoteSelection() is [{ IsDirectory: true } d]) await LoadRemoteAsync(d.FullPath);
                break;
            default: handled = false; break;
        }
        e.Handled = handled;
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
        if (sel.Count > 0) menu.Items.Add("Copy path", null, (_, _) => Ui.TrySetClipboard(string.Join(Environment.NewLine, sel.Select(s => s.FullPath))));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item("Refresh", "F5", async () => await LoadRemoteAsync(_remotePath.Text)));
        menu.Items.Add(HiddenToggle());
        menu.Items.Add("Clean up backups here…", null, (_, _) => { using var dlg = new CleanupDialog(_target, _remotePath.Text); dlg.ShowDialog(this); });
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
                "Delete on server", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        var folder = _remotePath.Text;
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
        var folder = _remotePath.Text;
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
        try { _status.Text = await action(); }
        /* Any server error (SSH, FTP, network) or a refused name is shown, like the folder listing does. */
        catch (Exception ex) { _status.Text = ex.Message; }
        await LoadRemoteAsync(_remotePath.Text);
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
        var menu = new ContextMenuStrip();
        if (_server.SelectedItem is not DestinationProfile p) { menu.Items.Add(new ToolStripMenuItem("Choose a server first") { Enabled = false }); menu.Show(anchor, 0, anchor.Height); return; }
        var here = _remotePath.Text;
        if (_target != null && here.Length > 0 && !p.Bookmarks.Contains(here))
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
}
