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

    /// <summary>
    /// Files whose last save hasn't reached the server: not handed over yet, or handed over to an upload that hasn't
    /// finished (still queued, running or failed).
    /// </summary>
    public static IReadOnlyList<string> Unsent()
    {
        lock (Sessions) return Sessions.Where(s => s.HasUnsent || s.UploadPending).Select(s => s.Name).ToList();
    }

    private static bool SameServer(DestinationProfile a, DestinationProfile b) =>
        a.Protocol == b.Protocol && a.ViaPc == b.ViaPc && a.Port == b.Port && string.Equals(a.Host.Trim(), b.Host.Trim(), StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.Username, b.Username, StringComparison.Ordinal);

    /// <summary>
    /// At start: removes edit copies left from an earlier run, except those a restored upload still
    /// needs (its file is sent from there, then removed the next time VeraXfer starts).
    /// </summary>
    public static void CleanLeftovers(IEnumerable<string?> inUse)
    {
        var root = Path.Combine(AppPaths.Root, "edit");
        if (!Directory.Exists(root)) return;
        var keep = inUse.OfType<string>().Select(p => Path.GetDirectoryName(Path.GetFullPath(p)) ?? "")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            if (keep.Contains(Path.GetFullPath(dir))) continue;
            lock (Sessions) if (Sessions.Any(s => s.Folder.Equals(Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase))) continue;
            Session.RemoveFolder(dir);
        }
    }

    public static async Task<string> OpenAsync(Control owner, JobManager manager, DestinationProfile server, IDeliveryTarget target, RemoteEntry entry, Action<TransferJob>? sent = null)
    {
        if (entry.IsDirectory) return "Choose a file to edit.";
        if (entry.Size > MaxBytes) return "That file is over 50 MB; download it instead.";
        var folder = RemotePath.Folder(entry.FullPath);
        lock (Sessions)
        {
            /* The same machine and file, not just the same name: two quick-connect servers can share a name but differ in port. */
            if (Sessions.FirstOrDefault(s => SameServer(s.Server, server) && s.RemotePath == entry.FullPath) is { } open)
            {
                open.LaunchEditor();
                return $"{entry.Name} is already open for editing.";
            }
        }

        var dir = Path.Combine(AppPaths.Root, "edit", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string local, sha;
        try
        {
            local = SegmentedDownloader.PathInside(dir, entry.Name);
            await target.DownloadAsync(entry.FullPath, local, null, CancellationToken.None);
            sha = (await HashVerifier.VerifyAsync(local, null, CancellationToken.None)).ActualSha256!;
        }
        catch
        {
            /* Nothing to edit: the empty or half-written copy goes with its folder. */
            Session.RemoveFolder(dir);
            throw;
        }
        var session = new Session(owner, manager, JobManager.WithFolder(server, folder), entry.FullPath, entry.Name, dir, local, sha, entry.Size) { Sent = sent };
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
        /// <summary>Told of each upload of a saved copy.</summary>
        public Action<TransferJob>? Sent { get; init; }
        private readonly FileSystemWatcher _watch;
        private readonly System.Threading.Timer _settle;
        private readonly SemaphoreSlim _one = new(1, 1);
        private volatile bool _disposed;
        /* A save was seen and has not been handed to the transfer list yet. */
        private volatile bool _dirty;
        public bool HasUnsent => _dirty;
        public bool UploadPending => _manager.Jobs.Any(j => j.State != JobState.Completed && !j.Removed
            && string.Equals(j.LocalPath, _local, StringComparison.OrdinalIgnoreCase));
        public string Name => _name;
        public string Folder => Path.GetFullPath(_dir);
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

        private void Soon()
        {
            if (_disposed) return;
            _dirty = true;
            try { _settle.Change(1500, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }

        /// <summary>
        /// Notepad, unless the name says plain text: then the "edit" action of that kind of file (your own editor). The
        /// extension comes from the server, so an unknown kind never reaches Windows' file actions.
        /// </summary>
        public void LaunchEditor()
        {
            if (LocalNames.IsTextLike(_local))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(_local) { Verb = "edit", UseShellExecute = true })?.Dispose();
                    return;
                }
                /* No editor registered for it: Notepad below. */
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe")) { UseShellExecute = false };
            psi.ArgumentList.Add(_local);
            Process.Start(psi)?.Dispose();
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
                if (_disposed) return;
                if (string.Equals(sha, _serverSha, StringComparison.OrdinalIgnoreCase)) { _dirty = false; return; }

                if (await ServerChangedAsync() && !Ask($"{_name} changed on the server since you opened it.\n\nReplace the server copy with yours?")) { _dirty = false; return; }
                var job = _manager.AddUpload(_local, new[] { Server }, remoteName: _name);
                Sent?.Invoke(job);
                _serverSha = sha;
                _serverSize = new FileInfo(_local).Length;
                _ours.Add(sha);
                _ourSizes.Add(_serverSize);
                _dirty = false;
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
            target.Browsing = true;
            /* This is what opens the connection. */
            await target.PreflightAsync(0, CancellationToken.None);
            var remote = await target.RemoteSha256Async(RemotePath, CancellationToken.None);
            if (remote != null) return !_ours.Contains(remote);
            var size = await target.RemoteSizeAsync(RemotePath, CancellationToken.None);
            return size is { } n && !_ourSizes.Contains(n);
        }

        private bool Ask(string text)
        {
            if (_owner.IsDisposed) return false;
            return (bool)_owner.Invoke(() => MessageBox.Show(_owner, text, "Edit on server", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes);
        }

        private void Tell(string text)
        {
            if (!_owner.IsDisposed) _owner.BeginInvoke(() => MessageBox.Show(_owner, text, "Edit on server", MessageBoxButtons.OK, MessageBoxIcon.Information));
        }

        /// <summary>
        /// Stops watching and removes the local copy, file by file (never a recursive delete). A copy an
        /// unfinished upload still needs, or one with a save not yet sent, is kept: the upload comes back
        /// after a restart and sends it.
        /// </summary>
        public void Dispose()
        {
            _disposed = true;
            _watch.Dispose();
            _settle.Dispose();
            var needed = _dirty || _manager.Jobs.Any(j => j.State != JobState.Completed && !j.Removed
                && string.Equals(j.LocalPath, _local, StringComparison.OrdinalIgnoreCase));
            if (!needed) RemoveFolder(_dir);
        }

        public static void RemoveFolder(string dir)
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir)) File.Delete(f);
                Directory.Delete(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
