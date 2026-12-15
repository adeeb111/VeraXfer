using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Veraxfer.Engine.Web;

/// <summary>
/// Runs a page's scripts in the Edge or Chrome already on this PC, in a separate empty profile, and gives the finished
/// page. The browser is told the exact address of each website the page names and that every other name does not exist, so
/// a script can reach neither the local network nor a website the page doesn't mention.
/// </summary>
internal sealed partial class PageRenderer(string workFolder, Func<string, bool> mayBeLocal) : IDisposable
{
    public void Dispose() => _one.Dispose();

    private readonly SemaphoreSlim _one = new(1);
    private readonly string? _browser = FindBrowser();
    /// <summary>Tests run as root in a container, where the browser's own sandbox can't start. Never set by the apps.</summary>
    internal static string[] ExtraArguments { get; set; } = Array.Empty<string>();

    public bool Available => _browser != null && Links.NetworkProxy.Mode != Links.ProxyMode.Manual;

    private static readonly string[] Always =
    {
        "--headless=new", "--dump-dom", "--disable-gpu", "--no-first-run", "--no-default-browser-check", "--disable-extensions", "--disable-sync",
        "--disable-background-networking", "--disable-component-update", "--mute-audio", "--no-proxy-server", "--disable-quic", "--deny-permission-prompts",
        "--disable-features=DnsOverHttps,OptimizationHints,MediaRouter", "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
        "--window-size=1366,900", "--virtual-time-budget=8000", "--timeout=20000",
    };

    internal static string? FindBrowser()
    {
        var places = new List<string>();
        if (OperatingSystem.IsWindows())
            foreach (var root in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData })
            {
                var r = Environment.GetFolderPath(root);
                if (r.Length == 0) continue;
                places.Add(Path.Combine(r, "Microsoft", "Edge", "Application", "msedge.exe"));
                places.Add(Path.Combine(r, "Google", "Chrome", "Application", "chrome.exe"));
            }
        else places.AddRange(["/usr/bin/google-chrome", "/usr/bin/chromium", "/usr/bin/microsoft-edge"]);
        return places.Find(File.Exists);
    }

    [GeneratedRegex(@"(?:https?:)?//([a-z0-9](?:[a-z0-9.-]{0,250}[a-z0-9])?)", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex Hosts();

    /// <summary>The page after its scripts ran, or null when the browser couldn't give one.</summary>
    public async Task<string?> RenderAsync(Uri url, string html, CancellationToken ct)
    {
        if (!Available) return null;
        var rules = new List<string>();
        foreach (var host in Hosts().Matches(html).Select(m => m.Groups[1].Value.ToLowerInvariant()).Prepend(url.IdnHost).Distinct().Take(60))
        {
            if (AddressGuard.IsLocalName(host) && !mayBeLocal(host)) continue;
            try
            {
                var all = await Dns.GetHostAddressesAsync(host, ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                if (all.Where(a => mayBeLocal(host) || AddressGuard.IsPublic(a)).OrderBy(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 0 : 1).FirstOrDefault() is { } ip)
                    rules.Add($"MAP {host} {(ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip)}");
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or TimeoutException or ArgumentException) { }
        }
        /* Without the page's own website there is nothing to open (behind a company proxy names may not resolve here). */
        if (!rules.Any(r => r.StartsWith($"MAP {url.IdnHost} ", StringComparison.OrdinalIgnoreCase))) return null;
        rules.Add("MAP * ~NOTFOUND");

        await _one.WaitAsync(ct).ConfigureAwait(false);
        var profile = Path.Combine(workFolder, "browser");
        try
        {
            var start = new ProcessStartInfo(_browser!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
            foreach (var a in Always.Append("--user-data-dir=" + profile).Append("--host-resolver-rules=" + string.Join(" , ", rules)).Concat(ExtraArguments)) start.ArgumentList.Add(a);
            start.ArgumentList.Add(url.AbsoluteUri);

            using var p = Process.Start(start);
            if (p == null) return null;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(40));
            try
            {
                var errors = p.StandardError.ReadToEndAsync(limit.Token);
                var text = await ReadAsync(p.StandardOutput, limit.Token).ConfigureAwait(false);
                await p.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                await errors.ConfigureAwait(false);
                return text is { Length: > 100 } && text.Contains("</html>", StringComparison.OrdinalIgnoreCase) && !text.Contains("id=\"main-frame-error\"", StringComparison.Ordinal) ? text : null;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
            finally
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { return null; }
        finally
        {
            /* Its cookies and cache go with each page. */
            for (var i = 0; i < 5 && Directory.Exists(profile); i++)
                try { Directory.Delete(profile, true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Task.Delay(200, CancellationToken.None).ConfigureAwait(false); }
            _one.Release();
        }
    }

    /// <summary>At most 32 MB: a page that writes itself without end is given up.</summary>
    private static async Task<string?> ReadAsync(StreamReader from, CancellationToken ct)
    {
        var b = new StringBuilder();
        var buffer = new char[1 << 15];
        int n;
        while ((n = await from.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            b.Append(buffer, 0, n);
            if (b.Length > 32 << 20) return null;
        }
        return b.ToString();
    }
}
