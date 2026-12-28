using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Veraxfer.Engine.Web;

/// <summary>
/// Runs a page's scripts in the Edge or Chrome already on this PC, in a separate empty profile, and gives the finished
/// page. The browser is told the exact address of each website the page names and that every other name does not exist, so
/// a script can reach neither the local network nor a website the page doesn't mention.
/// The profile is one folder in VeraXfer's own data, used privately (incognito: cookies and cache stay in memory), so
/// nothing of a website is left in it and it never has to be deleted.
/// </summary>
internal sealed partial class PageRenderer(Func<string, bool> mayBeLocal, Func<string, IPAddress?> answeredOn) : IDisposable
{
    public void Dispose() => _one.Dispose();

    private readonly SemaphoreSlim _one = new(1);
    private readonly string? _browser = FindBrowser();
    /// <summary>Tests run as root in a container, where the browser's own sandbox can't start. Never set by the apps.</summary>
    internal static string[] ExtraArguments { get; set; } = Array.Empty<string>();
    internal static string? ProfileFolder { get; set; }
    /// <summary>Why the last page could not be finished.</summary>
    public string Problem { get; private set; } = "";

    public bool Available => _browser != null && Links.NetworkProxy.Mode != Links.ProxyMode.Manual;

    private static readonly string[] Always =
    {
        "--headless=new", "--incognito", "--dump-dom", "--disable-gpu", "--no-first-run", "--no-default-browser-check", "--disable-extensions", "--disable-sync",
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
        if (!Available) return No(_browser == null ? "no Edge or Chrome on this PC" : "a proxy is set");
        var rules = new List<string>();
        foreach (var host in Hosts().Matches(html).Select(m => m.Groups[1].Value.ToLowerInvariant()).Prepend(url.IdnHost).Distinct().Take(60))
        {
            if (AddressGuard.IsLocalName(host) && !mayBeLocal(host)) continue;
            try
            {
                /* What was checked and worked a moment ago, before any other address of that name. */
                var all = answeredOn(host) is { } known ? new[] { known } : await Dns.GetHostAddressesAsync(host, ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                if (all.Where(a => mayBeLocal(host) || AddressGuard.IsPublic(a)).OrderBy(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 0 : 1).FirstOrDefault() is { } ip)
                    rules.Add($"MAP {host} {(ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip)}");
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or TimeoutException or ArgumentException) { }
        }
        /* Without the page's own website there is nothing to open (behind a company proxy names may not resolve here). */
        if (!rules.Any(r => r.StartsWith($"MAP {url.IdnHost} ", StringComparison.OrdinalIgnoreCase))) return No("its name has no address here");
        rules.Add("MAP * ~NOTFOUND");

        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var profile = ProfileFolder ?? Path.Combine(Store.AppPaths.Root, "browser");
            Download.LocalFiles.EnsureNotLink(profile);
            Directory.CreateDirectory(profile);
            await using var held = await HoldAsync(Path.Combine(profile, "veraxfer.lock"), ct).ConfigureAwait(false);
            if (held == null) return No("another capture is using the browser");
            var start = new ProcessStartInfo(_browser!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
            foreach (var a in Always.Append("--user-data-dir=" + profile).Append("--host-resolver-rules=" + string.Join(" , ", rules)).Concat(ExtraArguments)) start.ArgumentList.Add(a);
            start.ArgumentList.Add(url.AbsoluteUri);

            using var p = Process.Start(start);
            if (p == null) return No("the browser didn't start");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(40));
            try
            {
                var errors = p.StandardError.ReadToEndAsync(limit.Token);
                var text = await ReadAsync(p.StandardOutput, limit.Token).ConfigureAwait(false);
                if (text == null) return No("the page is too big");
                if (!Whole(text))
                {
                    await p.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                    var said = await errors.ConfigureAwait(false);
                    if (text.Length <= 30 || !text.Contains("</html>", StringComparison.OrdinalIgnoreCase)) return No($"the browser gave no page (exit {p.ExitCode}): {said[..Math.Min(said.Length, 600)]}");
                }
                return text.Contains("id=\"main-frame-error\"", StringComparison.Ordinal) ? No("the browser couldn't open the page") : text;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return No("the browser took too long"); }
            finally
            {
                /* Gone before the next page: the profile is one browser's at a time. */
                try { if (!p.HasExited) { p.Kill(entireProcessTree: true); p.WaitForExit(5000); } }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException) { return No(ex.Message); }
        finally { _one.Release(); }
    }

    private string? No(string why)
    {
        Problem = why;
        return null;
    }

    /// <summary>One browser at a time may use the profile, also when the window and veraxfer commands capture together. Null after two minutes.</summary>
    private static async Task<FileStream?> HoldAsync(string path, CancellationToken ct)
    {
        for (var i = 0; i < 480; i++)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { await Task.Delay(250, ct).ConfigureAwait(false); }
        }
        return null;
    }

    /// <summary>At most 32 MB: a page that writes itself without end is given up.</summary>
    private static bool Whole(string text) => text.Length > 30 && text.AsSpan().TrimEnd().EndsWith("</html>", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What the browser prints, null when it is too much. Edge 159 stays open for half a minute after it printed the page, so
    /// a page that ends, with nothing after it for a second, is taken as it is.
    /// </summary>
    internal static async Task<string?> ReadAsync(TextReader from, CancellationToken ct)
    {
        var b = new StringBuilder();
        var buffer = new char[1 << 15];
        while (true)
        {
            var next = from.ReadAsync(buffer.AsMemory(), ct).AsTask();
            if (b.Length > 30 && Whole(b.ToString(Math.Max(0, b.Length - 64), Math.Min(64, b.Length)))
                && await Task.WhenAny(next, Task.Delay(1000, ct)).ConfigureAwait(false) != next)
            {
                ct.ThrowIfCancellationRequested();
                return b.ToString();
            }
            var n = await next.ConfigureAwait(false);
            if (n == 0) return b.ToString();
            b.Append(buffer, 0, n);
            if (b.Length > 32 << 20) return null;
        }
    }
}
