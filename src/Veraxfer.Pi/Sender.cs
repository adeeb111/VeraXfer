using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using Veraxfer.Engine.Delivery;

namespace Veraxfer.Pi;

internal enum How { Checked, Unchecked, WasThere }

/// <summary>Sends under a temporary name, checks the copy at the other end, and only then gives it its name.</summary>
internal sealed class Sender(There there, Meter meter, Out o, SentLog log, string set, bool overwrite = false)
{
    private readonly IDeliveryTarget _t = there.Target;
    public string? UncheckedAs { get; private set; }
    private long _savedAt, _used;

    public static async Task<string> HashAsync(string path, Meter meter, string phase, string name, CancellationToken ct)
    {
        await using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan | FileOptions.Asynchronous);
        meter.Begin(phase, name, f.Length);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var b = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            var at = 0L;
            for (int n; (n = await f.ReadAsync(b, ct).ConfigureAwait(false)) > 0; meter.At(at += n)) sha.AppendData(b, 0, n);
        }
        finally { ArrayPool<byte>.Shared.Return(b); }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    /// <param name="final">Its path at the other end.</param>
    /// <param name="shown">Its name in the lines.</param>
    public async Task<(How How, string Sha256)> SendAsync(LocalFile file, string final, string shown, CancellationToken ct)
    {
        var (local, size, made) = (file.Path, file.Size, file.Modified);
        var sha = await HashAsync(local, meter, "reading", shown, ct).ConfigureAwait(false);

        /* The same name every time for the same file to the same place: that is how it goes on where it stopped. */
        var key = UploadRecord.KeyFor(sha, there.PlaceKey, final);
        var staged = RemotePath.Combine(RemotePath.Folder(final), $".vx-{key}.part");
        var note = State.File_("unfinished", key);
        if (await AlreadyThereAsync(final, size, sha, shown, ct).ConfigureAwait(false))
        {
            /* Only the last step was cut off, after the file got its name: it is this program's own all the same. */
            if (File.Exists(note) && log.Of(final)?.Sha256 != sha) await SentAsync(final, shown, set, size, sha, made, ct).ConfigureAwait(false);
            File.Delete(note);
            return (How.WasThere, sha);
        }
        await MayTakeAsync(final, shown, ct).ConfigureAwait(false);
        if (there.Caps?.FreeBytes is { } free && size - (await _t.RemoteSizeAsync(staged, ct).ConfigureAwait(false) ?? 0) is var need && need > free - _used)
            throw new Fail("no-space-there", $"There isn't enough free space at {there.Who}: {Words.Size(Math.Max(0, free - _used))} is free, {Words.Size(need)} is needed.");
        var about = new Unfinished(there.PlaceKey, staged, DateTime.UtcNow);
        if (log.Many && size < 8 << 20) State.Jot(note, about); else State.Write(note, about);
        UploadRecord? pieces = null;
        try
        {
        if (_t is IParallelUpload p && p.WantsParallel(size)) pieces = await PiecesAsync(p, local, staged, key, size, sha, shown, ct).ConfigureAwait(false);
        else
        {
            if (await _t.ExistsAsync(staged, ct).ConfigureAwait(false)) await _t.DeleteAsync(staged, ct).ConfigureAwait(false);
            meter.Begin("sending", shown, size);
            await _t.UploadAsync(local, staged, new Told(meter.At), ct).ConfigureAwait(false);
        }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not Fail { Code: "changed" })
        {
            if (file.Size != size) throw new Fail("changed", "The file changed while it was being sent. Start the job again.", ex);
            if (!await FullAsync(ex, staged, size, ct).ConfigureAwait(false)) throw;
            /* What is there already would keep the disk full, for everybody. */
            try { if (_t is not Delivery.S3Target) { await _t.DeleteAsync(staged, ct).ConfigureAwait(false); UploadRecord.LoadOrNew(key, size, 1).Delete(); File.Delete(note); } }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            throw new Fail("no-space-there", $"There isn't enough free space at {there.Who}. What had been sent was deleted there again.", ex);
        }

        meter.Begin("checking", shown, size);
        string? there_ = null;
        try { there_ = await _t.RemoteSha256Async(staged, ct).ConfigureAwait(false); }
        catch (Exception ex) when (!ct.IsCancellationRequested && Fail.From(ex, there.Who, true).Code is "no-permission") { }
        catch (Fail f) when (f.Code == "damaged") { there_ = "too long"; }
        if (there_ == null)
        {
            /* It may be fine, but nobody knows: it never takes the name of a good copy, nor the place of the one before. */
            var aside = final + ".unchecked";
            try
            {
                await MayTakeAsync(aside, shown, ct).ConfigureAwait(false);
                await _t.PublishAsync(staged, aside, ct).ConfigureAwait(false);
                await SentAsync(aside, shown + ".unchecked", "", size, sha, made, ct).ConfigureAwait(false);
                UncheckedAs = aside;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { UncheckedAs = staged; }
            Forget(key, pieces);
            return (How.Unchecked, sha);
        }
        if (!there_.Equals(sha, StringComparison.OrdinalIgnoreCase))
        {
            await _t.DeleteAsync(staged, ct).ConfigureAwait(false);
            Forget(key, pieces);
            if (await HashAsync(local, meter, "reading", shown, ct).ConfigureAwait(false) != sha) throw new Fail("changed", "The file changed while it was being sent. Start the job again.");
            throw new Fail("damaged", $"The copy at {there.Who} wasn't the same as the file here, so it was deleted there. Start the job again.");
        }
        await MayTakeAsync(final, shown, ct).ConfigureAwait(false);
        meter.Begin("naming", shown, -1);
        await _t.PublishAsync(staged, final, ct).ConfigureAwait(false);
        await SentAsync(final, shown, set, size, sha, made, ct).ConfigureAwait(false);
        Forget(key, pieces);
        _used += size;
        return (How.Checked, sha);
    }

    private async Task<bool> FullAsync(Exception ex, string staged, long size, CancellationToken ct)
    {
        var code = Fail.From(ex, there.Who, true).Code;
        if (code == "no-space-there") return true;
        if (code != "failed" || _t is not Delivery.SftpTarget s) return false;
        try { return await s.FreeAsync(ct).ConfigureAwait(false) is { } free && free < Math.Max(1 << 20, size - (await _t.RemoteSizeAsync(staged, ct).ConfigureAwait(false) ?? 0)); }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    private async Task SentAsync(string path, string shown, string of, long size, string sha, DateTime made, CancellationToken ct) =>
        log.Add(new Sent(path, shown, of, size, sha, made, await _t.RemoteModifiedAsync(path, ct).ConfigureAwait(false)));

    /// <summary>A file that somebody else put there, or changed since, is only replaced when the job says so.</summary>
    private async Task MayTakeAsync(string path, string shown, CancellationToken ct)
    {
        if (overwrite || !await _t.ExistsAsync(path, ct).ConfigureAwait(false)) return;
        if (log.Of(path) is { } s && await _t.RemoteSizeAsync(path, ct).ConfigureAwait(false) == s.Size && Same(s.Modified, await _t.RemoteModifiedAsync(path, ct).ConfigureAwait(false))) return;
        throw new Fail("exists", $"There is already another file called {shown} at {there.Who}, not from this program or changed since. It was left alone.");
    }

    private sealed record Unfinished(string Place, string Staged, DateTime At);

    private static void Forget(string key, UploadRecord? pieces)
    {
        pieces?.Delete();
        File.Delete(State.File_("unfinished", key));
    }

    private async Task<bool> AlreadyThereAsync(string final, long size, string sha, string shown, CancellationToken ct)
    {
        if (await _t.RemoteSizeAsync(final, ct).ConfigureAwait(false) != size) return false;
        /* Sent and checked by this program, and untouched since. */
        if (log.Of(final) is { } s && s.Sha256 == sha && s.Modified != null && Same(s.Modified, await _t.RemoteModifiedAsync(final, ct).ConfigureAwait(false))) return true;
        meter.Begin("checking", shown, size);
        /* The same as here, but not written down as sent: it may be somebody else's, so it is never one to delete. */
        try { return await _t.RemoteSha256Async(final, ct).ConfigureAwait(false) is { } h && h.Equals(sha, StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (!ct.IsCancellationRequested && Fail.From(ex, there.Who, true).Code is "no-permission" or "damaged") { return false; }
    }

    private static bool Same(DateTime? a, DateTime? b) => a is { } x && b is { } y && Math.Abs((x.ToUniversalTime() - y.ToUniversalTime()).TotalSeconds) < 2;

    /// <summary>A big file, one piece after another over one connection. After a cut, only the missing ones go.</summary>
    private async Task<UploadRecord> PiecesAsync(IParallelUpload p, string local, string staged, string key, long size, string sha, string shown, CancellationToken ct)
    {
        var pieceSize = _t is Delivery.S3Target ? p.PieceSize(size) : Math.Max(2L << 20, (size + 4095) / 4096);
        var r = UploadRecord.LoadOrNew(key, size, pieceSize);
        r.FileSha256 = sha;
        var resume = r.Done.Count > 0 && (r.Token != null || await _t.ExistsAsync(staged, ct).ConfigureAwait(false));
        if (!resume)
        {
            if (r.Token != null) await p.AbortAsync(staged, r, ct).ConfigureAwait(false);
            (r.Token, r.Done, r.PieceSha256) = (null, new(), new());
        }
        await p.BeginAsync(staged, size, r, resume, ct).ConfigureAwait(false);
        void Save() { lock (r) try { r.Save(); } catch (IOException) { } }
        r.Save();
        /* At once when told to stop: over a dead line the library may not let go before the program ends. */
        there.Line.Stopping = Save;
        long Length(int i) => Math.Min(r.PieceSize, size - i * r.PieceSize);
        var sent = r.Done.Keys.Sum(Length);
        if (sent > 0) o.Line(new { @event = "resumed", name = shown, bytes = sent, total = size });
        meter.Begin("sending", shown, size, sent);
        var b = ArrayPool<byte>.Shared.Rent((int)r.PieceSize);
        using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            await using var file = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
            var w = await p.OpenWriterAsync(ct).ConfigureAwait(false);
            try
            {
                for (var i = 0; i < r.PieceCount; i++)
                {
                    var n = (int)Length(i);
                    await file.ReadExactlyAsync(b.AsMemory(0, n), ct).ConfigureAwait(false);
                    whole.AppendData(b, 0, n);
                    var piece = Convert.ToBase64String(SHA256.HashData(b.AsSpan(0, n)));
                    if (r.Done.ContainsKey(i) && r.PieceSha256.GetValueOrDefault(i) == piece) { meter.Alive(); continue; }
                    if (p.UploadLimiter is { } limit)
                        for (var at = 0; at < n; at += 1 << 16) { await limit.WaitAsync(Math.Min(1 << 16, n - at), ct).ConfigureAwait(false); meter.Alive(); }
                    var again = r.Done.ContainsKey(i);
                    var kept = await w.WriteAsync(staged, i, i * r.PieceSize, b.AsMemory(0, n), piece, ct).ConfigureAwait(false);
                    lock (r) (r.Done[i], r.PieceSha256[i]) = (kept, piece);
                    if (!again) meter.At(sent += n);
                    /* Every few seconds, not for each piece: the card wears out. What is lost is sent again. */
                    if (Stopwatch.GetElapsedTime(_savedAt).TotalSeconds > 5) { _savedAt = Stopwatch.GetTimestamp(); Save(); }
                }
            }
            finally { if (!ReferenceEquals(w, _t)) await w.DisposeAsync().ConfigureAwait(false); }
            if (Convert.ToHexString(whole.GetHashAndReset()).ToLowerInvariant() != sha) throw new Fail("changed", "The file changed while it was being sent. Start the job again.");
        }
        catch (EndOfStreamException) { throw new Fail("changed", "The file changed while it was being sent. Start the job again."); }
        finally
        {
            ArrayPool<byte>.Shared.Return(b);
            there.Line.Stopping = null;
            Save();
        }
        await p.FinishAsync(staged, r, ct).ConfigureAwait(false);
        return r;
    }

    /// <summary>Deletes old copies, once the new one is checked: only files in this program's own list, and only while they are as it left them.</summary>
    public async Task<(List<string> Deleted, List<string> LeftAlone)> CleanAsync(Keep keep, string final, CancellationToken ct)
    {
        List<string> deleted = new(), left = new();
        foreach (var s in OldCopies.ToDelete(log.All.Where(s => s.Set == set && !s.Name.Contains('/') && s.Path == RemotePath.Combine(there.Profile.RemoteFolder, s.Name)), keep, final))
        {
            var size = await _t.RemoteSizeAsync(s.Path, ct).ConfigureAwait(false);
            if (size == null)
            {
                /* Gone, or a server that doesn't tell the size: then nobody knows whether it is still the same file. */
                if (await _t.ExistsAsync(s.Path, ct).ConfigureAwait(false)) left.Add(s.Name); else log.Add(s with { Gone = true });
                continue;
            }
            if (size != s.Size || !Same(s.Modified, await _t.RemoteModifiedAsync(s.Path, ct).ConfigureAwait(false))) { left.Add(s.Name); continue; }
            await _t.DeleteAsync(s.Path, ct).ConfigureAwait(false);
            log.Add(s with { Gone = true });
            deleted.Add(s.Name);
        }
        return (deleted, left);
    }

    /// <summary>Pieces of its own that were never finished, from two days back or more: nobody starts that job again.</summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        foreach (var f in Directory.EnumerateFiles(Path.GetDirectoryName(State.File_("unfinished", "x"))!).ToList())
        {
            if (State.Read<Unfinished>(f) is not { } u || u.Place != there.PlaceKey || u.At > DateTime.UtcNow.AddDays(-2)) continue;
            var key = Path.GetFileName(f);
            var r = State.Read<UploadRecord>(Path.Combine(State.Folder, "uploads", key + ".json"));
            try
            {
                if (r?.Token != null && _t is IParallelUpload p) await p.AbortAsync(u.Staged, r, ct).ConfigureAwait(false);
                if (await _t.ExistsAsync(u.Staged, ct).ConfigureAwait(false)) await _t.DeleteAsync(u.Staged, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { continue; }
            Forget(key, r);
        }
    }
}
