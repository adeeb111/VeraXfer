using System.Diagnostics;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
using Veraxfer.Engine.Verify;

namespace Veraxfer.App;

/// <summary>
/// Edit a server file in a local editor: a copy is opened from VeraXfer's own folder, and each save is
/// uploaded through the normal delivery (verified, backed up if the server is set to, put in place atomically
/// where it can be). If the server copy changed since it was opened, you are asked before it is replaced.
/// The local copy is removed when VeraXfer closes.
/// </summary>
internal static class RemoteEdit
{
    public const long MaxBytes = 50L * 1024 * 1024;
    private static readonly List<Session> Sessions = new();

    static RemoteEdit()
    {
        Application.ApplicationExit += (_, _) => { lock (Sessions) { foreach (var s in Sessions) s.Dispose(); Sessions.Clear(); } };
    }

    public static async Task<string> OpenAsync(Control owner, JobManager manager, DestinationProfile server, IDeliveryTarget target, RemoteEntry entry)
    {
        if (entry.IsDirectory) return "Choose a file to edit.";
        if (entry.Size > MaxBytes) return "That file is over 50 MB; download it instead.";
        var folder = RemotePath.Folder(entry.FullPath);
        lock (Sessions)
        {
            if (Sessions.FirstOrDefault(s => s.Server.Name == server.Name && s.RemotePath == entry.FullPath) is { } open)
            {
                open.LaunchEditor();
                return $"{entry.Name} is already open for editing.";
            }
        }

        var dir = Path.Combine(AppPaths.Root, "edit", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var local = SegmentedDownloader.PathInside(dir, entry.Name);
        await target.DownloadAsync(entry.FullPath, local, null, CancellationToken.None);
        var sha = (await HashVerifier.VerifyAsync(local, null, CancellationToken.None)).ActualSha256!;
        var session = new Session(owner, manager, JobManager.WithFolder(server, folder), entry.FullPath, entry.Name, dir, local, sha, entry.Size);
        lock (Sessions) Sessions.Add(session);
        session.LaunchEditor();
        return $"Editing {entry.Name}: each save is uploaded and verified.";
    }

    private sealed class Session : IDisposable
    {
        public DestinationProfile Server { get; }
        public string RemotePath { get; }
        private readonly Control _owner;
        private readonly JobManager _manager;
        private readonly string _name, _dir, _local;
        private readonly FileSystemWatcher _watch;
        private readonly System.Threading.Timer _settle;
        private readonly SemaphoreSlim _one = new(1, 1);
        /* What the server should hold now: the copy we opened, then each copy we sent. */
        private string _serverSha;
        private long _serverSize;
        /* Every version we opened or sent: an upload still in the queue leaves the older one on the server for a while. */
        private readonly HashSet<string> _ours = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<long> _ourSizes = new();

        public Session(Control owner, JobManager manager, DestinationProfile server, string remotePath, string name, string dir, string local, string sha, long size)
        {
            _owner = owner;
            _manager = manager;
            Server = server;
            RemotePath = remotePath;
            _name = name;
            _dir = dir;
            _local = local;
            _serverSha = sha;
            _serverSize = size;
            _ours.Add(sha);
            _ourSizes.Add(size);
            _settle = new System.Threading.Timer(_ => _ = SaveAsync(), null, Timeout.Infinite, Timeout.Infinite);
            /* Editors often save to a temp file and rename it over ours, so renames count as saves too. */
            _watch = new FileSystemWatcher(dir, Path.GetFileName(local)) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName };
            _watch.Changed += (_, _) => Soon();
            _watch.Created += (_, _) => Soon();
            _watch.Renamed += (_, _) => Soon();
            _watch.EnableRaisingEvents = true;
        }

        private void Soon() => _settle.Change(1500, Timeout.Infinite);

        /// <summary>The "edit" verb where the file type has one (it never runs the file); Notepad otherwise.</summary>
        public void LaunchEditor()
        {
            try { Process.Start(new ProcessStartInfo(_local) { Verb = "edit", UseShellExecute = true }); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                var psi = new ProcessStartInfo("notepad.exe") { UseShellExecute = false };
                psi.ArgumentList.Add(_local);
                Process.Start(psi);
            }
        }

        private async Task SaveAsync()
        {
            if (!await _one.WaitAsync(0)) { Soon(); return; }
            try
            {
                string sha;
                try { sha = (await HashVerifier.VerifyAsync(_local, null, CancellationToken.None)).ActualSha256!; }
                /* The editor is still writing: try again shortly. */
                catch (IOException) { Soon(); return; }
                if (string.Equals(sha, _serverSha, StringComparison.OrdinalIgnoreCase)) return;

                if (await ServerChangedAsync() && !Ask($"{_name} changed on the server since you opened it.\n\nReplace the server copy with yours?")) return;
                _manager.AddUpload(_local, new[] { Server }, remoteName: _name);
                _serverSha = sha;
                _serverSize = new FileInfo(_local).Length;
                _ours.Add(sha);
                _ourSizes.Add(_serverSize);
            }
            /* A server error is shown; the next save tries again. */
            catch (Exception ex) { Tell($"{_name} wasn't sent: {ex.Message}"); }
            finally { _one.Release(); }
        }

        /// <summary>By SHA-256 where the server can say, else by size. Unknown is treated as unchanged.</summary>
        private async Task<bool> ServerChangedAsync()
        {
            if (_manager.TargetFactory == null) return false;
            await using var target = _manager.TargetFactory(Server);
            var remote = await target.RemoteSha256Async(RemotePath, CancellationToken.None);
            if (remote != null) return !_ours.Contains(remote);
            var size = await target.RemoteSizeAsync(RemotePath, CancellationToken.None);
            return size is { } n && !_ourSizes.Contains(n);
        }

        private bool Ask(string text)
        {
            if (_owner.IsDisposed) return false;
            return (bool)_owner.Invoke(() => MessageBox.Show(_owner, text, "Edit on server", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes);
        }

        private void Tell(string text)
        {
            if (!_owner.IsDisposed) _owner.BeginInvoke(() => MessageBox.Show(_owner, text, "Edit on server", MessageBoxButtons.OK, MessageBoxIcon.Information));
        }

        /// <summary>Stops watching and removes the local copy, file by file (never a recursive delete).</summary>
        public void Dispose()
        {
            _watch.Dispose();
            _settle.Dispose();
            try
            {
                foreach (var f in Directory.EnumerateFiles(_dir)) File.Delete(f);
                Directory.Delete(_dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
