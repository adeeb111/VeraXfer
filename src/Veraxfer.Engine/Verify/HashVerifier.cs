using System.Security.Cryptography;

namespace Veraxfer.Engine.Verify;

/// <summary>What the check proved. WeakMatch is a pasted MD5/SHA-1. Never saved: History keeps its label as text.</summary>
public enum VerificationState { Verified, VerificationFailed, WeakMatch, NotChecked }

/// <summary>
/// Where an expected hash came from. Saved only as text (queue.json, History); an older save's "PageSuggestion"
/// no longer parses and is read back as Sidecar, from the same server, which is what it was.
/// </summary>
public enum HashSource { None, Sidecar, UserPasted, Manifest, Release }

public sealed record VerificationResult(VerificationState State, string? ActualSha256, string? Expected, HashSource Source)
{
    /// <summary>
    /// True when the hash came from the same server as the file (a .sha256 next to it, or the
    /// page). A match then proves the copy is intact, not that the server is honest: a tampered
    /// server can serve a matching hash too. Only a hash you supplied earns "Verified".
    /// </summary>
    public bool FromSameServer => Source is HashSource.Sidecar or HashSource.Release;

    public string Label => State switch
    {
        VerificationState.Verified when FromSameServer => "Matches server's hash",
        VerificationState.Verified => "Verified",
        VerificationState.VerificationFailed => "Verification failed",
        VerificationState.WeakMatch => "Weaker match (MD5/SHA-1)",
        _ => "Not checked",
    };
}

public static class HashVerifier
{
    private const int MaxSidecarBytes = 1_000_000;

    /// <summary>
    /// Hashes the file once, on one thread of its own, so a 10 GB hash leaves the other processor cores free. Not at low
    /// priority: on a busy PC Windows then gives it almost no time, and 64 MB took over a minute instead of two seconds. With no trusted expected hash the result is NotChecked
    /// (the hash is still recorded for History and receipts).
    /// </summary>
    public static Task<VerificationResult> VerifyAsync(string path, string? expectedSha256, CancellationToken ct,
        HashSource source = HashSource.UserPasted)
    {
        return Task.Factory.StartNew(() =>
        {
            var previous = Thread.CurrentThread.Priority;
            /* With one or two cores it does step back a little. */
            if (Environment.ProcessorCount <= 2) Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            try
            {
                var expected = expectedSha256?.Trim().ToLowerInvariant();
                /* A pasted MD5 (32 hex) or SHA-1 (40 hex) is checked too, in the same single pass,
                   and reported as the weaker match it is rather than as a failure. */
                var weak = expected is { Length: 32 or 40 } && expected.All(Uri.IsHexDigit)
                    ? IncrementalHash.CreateHash(expected.Length == 32 ? HashAlgorithmName.MD5 : HashAlgorithmName.SHA1)
                    : null;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using (weak)
                {
                    /* A megabyte for a big file, no more than the file for a small one: a website is thousands of those. */
                    var buffer = new byte[(int)Math.Clamp(fs.Length + 1, 4096, 1 << 20)];
                    int read;
                    while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        sha.AppendData(buffer, 0, read);
                        weak?.AppendData(buffer, 0, read);
                    }
                    var actual = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();

                    if (string.IsNullOrEmpty(expected))
                        return new VerificationResult(VerificationState.NotChecked, actual, null, HashSource.None);
                    if (weak != null)
                        return string.Equals(Convert.ToHexString(weak.GetHashAndReset()), expected, StringComparison.OrdinalIgnoreCase)
                            ? new VerificationResult(VerificationState.WeakMatch, actual, expected, source)
                            : new VerificationResult(VerificationState.VerificationFailed, actual, expected, source);
                    return string.Equals(actual, expected, StringComparison.Ordinal)
                        ? new VerificationResult(VerificationState.Verified, actual, expected, source)
                        : new VerificationResult(VerificationState.VerificationFailed, actual, expected, source);
                }
            }
            finally
            {
                Thread.CurrentThread.Priority = previous;
            }
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>
    /// Looks for "file.sha256" next to the download, then SHA256SUMS in the same folder.
    /// These are trusted sources. A hash scraped from a web page is only ever a suggestion.
    /// </summary>
    /// <param name="prepare">Adds the same headers the download used (cookies and sign-in, same origin only).</param>
    public static async Task<string?> TryFindSidecarAsync(HttpClient client, Uri fileUri, CancellationToken ct,
        Action<HttpRequestMessage>? prepare = null)
    {
        var fileName = Uri.UnescapeDataString(fileUri.Segments.LastOrDefault() ?? "");
        if (string.IsNullOrEmpty(fileName)) return null;

        foreach (var candidate in new[] { new Uri(fileUri.GetLeftPart(UriPartial.Path) + ".sha256"), new Uri(fileUri, "SHA256SUMS") })
        {
            try
            {
                /* 30 seconds at most: a server that stalls on its hash file cannot hold a finished download. */
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                using var request = new HttpRequestMessage(HttpMethod.Get, candidate);
                prepare?.Invoke(request);
                using var resp = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode || resp.Content.Headers.ContentLength > MaxSidecarBytes) continue;
                // read at most 1 MB however much the server sends
                await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var buffer = new byte[MaxSidecarBytes + 1];
                var read = 0;
                int n;
                while (read < buffer.Length && (n = await body.ReadAsync(buffer.AsMemory(read), timeout.Token).ConfigureAwait(false)) > 0) read += n;
                if (read > MaxSidecarBytes) continue;
                var text = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
                foreach (var line in text.Split('\n'))
                {
                    var parts = line.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0 || parts[0].Length != 64 || !parts[0].All(Uri.IsHexDigit)) continue;
                    /* A bare hash names no file: it counts only in this file's own .sha256, never in a folder-wide SHA256SUMS. */
                    if (parts.Length == 1) { if (candidate.AbsolutePath.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase)) return parts[0].ToLowerInvariant(); continue; }
                    /* "hash *name", "hash  name" and "hash  ./name" all name the same file. */
                    var listed = parts[1].TrimStart('*').Trim();
                    if (listed.StartsWith("./", StringComparison.Ordinal)) listed = listed[2..];
                    if (listed == fileName) return parts[0].ToLowerInvariant();
                }
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        return null;
    }
}
