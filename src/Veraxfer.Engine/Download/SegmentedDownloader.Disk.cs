using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Adeebo.NetCore;
using Veraxfer.Engine.Doctor;
using Veraxfer.Engine.Links;
using Veraxfer.Engine.Verify;

namespace Veraxfer.Engine.Download;

/// <summary>Disk space: what running downloads hold until it is written.</summary>
public sealed partial class SegmentedDownloader
{
    /// <summary>Space promised to running downloads per drive, not yet taken on disk.</summary>
    private static readonly Dictionary<string, long> Reserved = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Checks there is room for this much more, counting space other running downloads hold.</summary>
    internal static void EnsureDiskSpace(string folder, long needed) => ReserveDiskSpace(folder, needed).Dispose();

    /// <summary>
    /// Holds disk space for a download until it is written (or the download ends), so downloads
    /// started together cannot each pass the free-space check and then fill the disk between them.
    /// </summary>
    internal static DiskReservation ReserveDiskSpace(string folder, long needed)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(folder));
        if (string.IsNullOrEmpty(root) || needed <= 0) return DiskReservation.None;
        lock (Reserved)
        {
            long free;
            /* Network shares (\\server\share) have no drive to ask: skip the check there. */
            try { free = new DriveInfo(root).AvailableFreeSpace; }
            catch (ArgumentException) { return DiskReservation.None; }
            var held = Reserved.GetValueOrDefault(root);
            if (free - held < needed)
                throw new IOException($"Not enough disk space: need {needed / 1_000_000:N0} MB, {Math.Max(0, free - held) / 1_000_000:N0} MB free" +
                                      (held > 0 ? $" ({held / 1_000_000:N0} MB held by other running downloads)." : "."));
            Reserved[root] = held + needed;
            return new DiskReservation(root, needed);
        }
    }

    /// <summary>A hold on disk space; shrinks as the file is written, released when disposed.</summary>
    internal sealed class DiskReservation : IDisposable
    {
        public static readonly DiskReservation None = new("", 0);
        private readonly string _root;
        private readonly long _needed;
        private long _held;

        public DiskReservation(string root, long needed) { _root = root; _needed = needed; _held = needed; }

        /// <summary>This many bytes are now really on disk, so the hold drops by that much.</summary>
        public void Written(long bytes)
        {
            if (_root.Length == 0) return;
            lock (Reserved)
            {
                var keep = Math.Max(0, _needed - bytes);
                Reserved[_root] = Math.Max(0, Reserved.GetValueOrDefault(_root) - (_held - keep));
                _held = keep;
            }
        }

        public void Dispose() => Written(_needed);
    }

}
