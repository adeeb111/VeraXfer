using System.Diagnostics;
using System.Net.Http.Headers;

namespace Veraxfer.Engine.Links;

public sealed record LinkComparison(LinkInfo Link, double BytesPerSecond, TimeSpan? FirstByte, string? Error);

/// <summary>
/// "Compare links": fetches the same source over each allowed link for a few seconds and
/// reports which path is actually faster. Manual only, because it uses data.
/// </summary>
public static class LinkComparer
{
    public static async Task<IReadOnlyList<LinkComparison>> CompareAsync(Uri url, IEnumerable<LinkInfo> links,
        TimeSpan perLink, CancellationToken ct)
    {
        var results = new List<LinkComparison>();
        foreach (var link in links)
        {
            using var factory = new LinkHttpClientFactory();
            var client = factory.For(link);
            var sw = Stopwatch.StartNew();
            var readClock = new Stopwatch();
            long total = 0;
            try
            {
                using var msg = new HttpRequestMessage(HttpMethod.Get, url);
                msg.Headers.Range = new RangeHeaderValue(0, 256L * 1024 * 1024);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(perLink + TimeSpan.FromSeconds(10));
                using var resp = await client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var firstByte = sw.Elapsed;
                await using var body = await resp.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                var buffer = new byte[128 * 1024];
                readClock.Start();
                while (readClock.Elapsed < perLink)
                {
                    var n = await body.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    total += n;
                }
                results.Add(new LinkComparison(link, total / Math.Max(0.001, readClock.Elapsed.TotalSeconds), firstByte, null));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                /* One link's failure is one row: the others are still measured. Bytes that arrived
                   before a timeout still count; the time shown is how long the attempt took, not a
                   first-byte time (FirstByte is null). */
                var speed = readClock.Elapsed.TotalSeconds > 0 ? total / readClock.Elapsed.TotalSeconds : 0;
                results.Add(new LinkComparison(link, speed, null, ex.Message));
            }
        }
        return results.OrderByDescending(r => r.BytesPerSecond).ToList();
    }
}
