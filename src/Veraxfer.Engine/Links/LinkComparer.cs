using System.Diagnostics;
using System.Net.Http.Headers;

namespace Veraxfer.Engine.Links;

public sealed record LinkComparison(LinkInfo Link, double BytesPerSecond, TimeSpan FirstByte, string? Error);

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
                long total = 0;
                var readClock = Stopwatch.StartNew();
                while (readClock.Elapsed < perLink)
                {
                    var n = await body.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    total += n;
                }
                results.Add(new LinkComparison(link, total / Math.Max(0.001, readClock.Elapsed.TotalSeconds), firstByte, null));
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                results.Add(new LinkComparison(link, 0, sw.Elapsed, ex.Message));
            }
        }
        return results.OrderByDescending(r => r.BytesPerSecond).ToList();
    }
}
