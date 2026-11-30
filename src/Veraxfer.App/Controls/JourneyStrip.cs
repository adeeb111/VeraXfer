using System.Drawing;
using System.Drawing.Drawing2D;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Links;

namespace Veraxfer.App.Controls;

/// <summary>
/// Transfer journey: the path a transfer takes, left to right. This PC → the link(s) → a proxy
/// (if any) → the source server, and for deliveries → a jump host (if any) → each server. A solid line
/// is measured (a connection was made, with its round trip); a dashed one is configured or inferred
/// (a proxy from Windows settings, a jump host from the server's settings) and says so on hover.
/// </summary>
internal sealed class JourneyStrip : Control
{
    private readonly TransferJob _job;
    private readonly ToolTip _tip = new() { InitialDelay = 400, ReshowDelay = 0 };
    private readonly List<(RectangleF Area, string Text)> _hits = new();
    private string? _shown;

    private sealed record Stop(string Glyph, string Title, string Detail, bool Measured, string? Label, string Tip);

    public JourneyStrip(TransferJob job)
    {
        _job = job;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Background;
        Height = 84;
        Disposed += (_, _) => _tip.Dispose();
    }

    public void Sync() => Invalidate();

    private List<Stop> Stops()
    {
        var stops = new List<Stop> { new(Glyph.Download, "This PC", "", true, null, "Where the transfer runs.") };
        var d = _job.Downloader;
        if (d != null)
        {
            var links = d.LinkNames.Where(l => !d.DroppedLinks.Contains(l.Key)).ToList();
            var rtt = links.Select(l => d.LinkLatencyMs.TryGetValue(l.Key, out var ms) ? ms : (double?)null).Where(x => x != null).Select(x => x!.Value).DefaultIfEmpty().Min();
            stops.Add(new(Glyph.Globe, links.Count > 1 ? $"{links.Count} links" : links.FirstOrDefault().Value ?? "Network",
                string.Join(" + ", links.Select(l => l.Value)), true, null, "Measured: the links carrying this download right now."));
            var url = _job.Request?.Url;
            /* A proxy is configuration, not measurement: dashed, and labelled where it came from. */
            if (url != null && ProxyFor(url) is { } proxy)
                stops.Add(new("", "Proxy", proxy.Host, false, null,
                    $"Configured: {(NetworkProxy.Mode == ProxyMode.Manual ? "the proxy set in VeraXfer's Settings" : "Windows' proxy setting")} ({proxy.Authority}). Not measured separately."));
            var server = d.FirstConnection?.RemoteAddress;
            stops.Add(new(Glyph.Cloud, url?.Host ?? "Server", server ?? "", server != null, rtt > 0 ? $"{rtt:0} ms" : null,
                server != null ? $"Measured: connected to {server}{(rtt > 0 ? $", round trip {rtt:0} ms" : "")}." : "Not connected yet."));
        }
        else if (_job.Kind == JobKind.RemoteFetch && _job.RemoteSourceProfile is { } src)
            AddServer(stops, src, "source");
        foreach (var run in _job.Deliveries.Take(3)) AddServer(stops, run.Destination, "destination", run);
        return stops;
    }

    private static void AddServer(List<Stop> stops, DestinationProfile p, string role, DeliveryRun? run = null)
    {
        if (!string.IsNullOrWhiteSpace(p.JumpHost))
            stops.Add(new("", "Jump host", p.JumpHost!, false, null,
                $"Configured in the server's settings: {p.JumpUser ?? p.Username}@{p.JumpHost}:{p.JumpPort}. The connection to {p.Host} goes through it."));
        var connected = run != null && !string.IsNullOrEmpty(run.HostKey);
        stops.Add(new("", p.Name, $"{p.Protocol.ToString().ToUpperInvariant()} {p.Host}:{p.Port}", connected, null,
            connected ? $"Measured: connected, server key {run!.HostKey}." : $"The {role}: not connected yet."));
    }

    private static Uri? ProxyFor(Uri url)
    {
        if (NetworkProxy.Mode == ProxyMode.None) return null;
        if (NetworkProxy.Mode == ProxyMode.Manual) return NetworkProxy.Address;
        try
        {
            var p = HttpClient.DefaultProxy.GetProxy(url);
            return p == null || p == url || HttpClient.DefaultProxy.IsBypassed(url) ? null : p;
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException) { return null; }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);
        _hits.Clear();
        var stops = Stops();
        if (stops.Count < 2) return;
        const float boxH = 54, gap = 34;
        var boxW = Math.Min(170f, (Width - gap * (stops.Count - 1)) / stops.Count);
        var y = 14f;
        for (var i = 0; i < stops.Count; i++)
        {
            var s = stops[i];
            var box = new RectangleF(i * (boxW + gap), y, boxW, boxH);
            if (i > 0)
            {
                /* Solid = measured, dashed = configured or inferred. */
                var from = new PointF(box.Left - gap + 2, y + boxH / 2);
                var to = new PointF(box.Left - 2, y + boxH / 2);
                using var pen = new Pen(s.Measured ? Theme.Accent : Theme.Muted, 1.6f) { DashStyle = s.Measured ? DashStyle.Solid : DashStyle.Dash };
                g.DrawLine(pen, from, to);
                if (s.Label != null)
                    TextRenderer.DrawText(g, s.Label, Theme.Small, new Rectangle((int)from.X - 4, (int)y - 12, (int)gap + 8, 14), Theme.Muted, TextFormatFlags.HorizontalCenter);
            }
            using (var path = Theme.Rounded(box, 10))
            {
                using var fill = new SolidBrush(Theme.Surface);
                g.FillPath(fill, path);
                using var border = new Pen(Theme.Border) { DashStyle = s.Measured ? DashStyle.Solid : DashStyle.Dash };
                g.DrawPath(border, path);
            }
            TextRenderer.DrawText(g, s.Glyph, Theme.IconSmall, new Point((int)box.X + 10, (int)y + 10), Theme.Muted);
            TextRenderer.DrawText(g, s.Title, Theme.BodyStrong, new Rectangle((int)box.X + 30, (int)y + 7, (int)box.Width - 36, 20), Theme.Text,
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, s.Detail, Theme.Small, new Rectangle((int)box.X + 10, (int)y + 30, (int)box.Width - 16, 18), Theme.Muted,
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            _hits.Add((box, s.Tip));
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hit = _hits.LastOrDefault(h => h.Area.Contains(e.Location)).Text;
        if (hit == _shown) return;
        _shown = hit;
        if (hit == null) _tip.Hide(this); else _tip.Show(hit, this, e.X + 12, e.Y + 16);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _shown = null;
        _tip.Hide(this);
    }
}
