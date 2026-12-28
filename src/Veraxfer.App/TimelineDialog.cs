using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>Time Machine for one finished transfer: its speed over time with what happened marked on it, then the list of events.</summary>
internal sealed class TimelineDialog : Form
{
    public TimelineDialog(TransferRecord r)
    {
        Text = "Time Machine · " + r.FileName;
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        Ui.SizeTo(this, 760, 560);
        MinimizeBox = false;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Surface);

        var graph = new SpeedGraph(r.Speeds ?? new(), r.Timeline ?? new()) { Dock = DockStyle.Top, Height = 190 };
        var list = Ui.List(("Time", 80), ("Kind", 70), ("What happened", 560)).MakesRoom(fill: true);
        /* The whole sentence of the chosen line: the list has one line for each. */
        var whole = new Label { Dock = DockStyle.Bottom, Height = LogicalToDeviceUnits(48), Font = Theme.Small, ForeColor = Theme.Text, BackColor = Theme.Surface, Padding = new Padding(12, 6, 12, 0), UseMnemonic = false };
        list.SelectedIndexChanged += (_, _) => { if (list.SelectedItems.Count > 0) whole.Text = list.SelectedItems[0].SubItems[2].Text; };
        foreach (var e in r.Timeline ?? new())
            list.Items.Add(new ListViewItem(new[] { e.At.ToString("HH:mm:ss"), Mark(e.Kind), e.Text })
            {
                ForeColor = e.Kind == "Problem" ? Theme.Failure : Theme.Text,
                ToolTipText = e.Text,
            });
        if (list.Items.Count == 0) list.Items.Add(new ListViewItem(new[] { "", "", "No timeline was kept for this transfer (only the newest 200 keep one)." }));

        (list.Items.Cast<ListViewItem>().FirstOrDefault(i => i.ForeColor == Theme.Failure) ?? list.Items[0]).Selected = true;
        whole.Text = list.Items.Cast<ListViewItem>().First(i => i.Selected).SubItems[2].Text;

        var report = Ui.Button("Diagnostic report…", width: 170, icon: Glyph.Info);
        Ui.Tip(report, "A text file to send to whoever helps. Private details are removed.");
        report.Click += (_, _) =>
        {
            using var save = new SaveFileDialog { FileName = $"{r.FileName}.diagnostic.txt", Filter = "Text (*.txt)|*.txt" };
            if (save.ShowDialog(this) != DialogResult.OK) return;
            var version = typeof(TimelineDialog).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";
            try { File.WriteAllText(save.FileName, Diagnostics.Report(r, version)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, $"Could not save: {ex.Message}", "VeraXfer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 8, 0, 0), BackColor = Theme.Surface };
        bottom.FitsButtons();
        bottom.Controls.Add(report);

        Controls.Add(Ui.Card(list));
        Controls.Add(new Panel { Dock = DockStyle.Top, Height = 12, BackColor = Theme.Surface });
        Controls.Add(graph);
        Controls.Add(whole);
        Controls.Add(bottom);
    }

    /// <summary>A short word, so the list reads without colour too.</summary>
    private static string Mark(string kind) => kind switch { "Problem" => "problem", "Link" => "link", "Pause" => "pause", "Done" => "done", _ => "" };

    /// <summary>Speed (Mbps) over time as one line with a soft fill; events are ticks on the time axis, problems in red.</summary>
    private sealed class SpeedGraph : Control
    {
        private readonly IReadOnlyList<SpeedPoint> _speeds;
        private readonly IReadOnlyList<TimelineEvent> _events;
        private readonly ToolTip _tip = new() { InitialDelay = 300, ReshowDelay = 0 };
        private readonly List<(RectangleF Area, string Text)> _hits = new();
        private string? _shown;

        public SpeedGraph(IReadOnlyList<SpeedPoint> speeds, IReadOnlyList<TimelineEvent> events)
        {
            _speeds = speeds;
            _events = events;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Surface;
            Disposed += (_, _) => _tip.Dispose();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            _hits.Clear();
            var plot = new RectangleF(48, 10, Width - 60, Height - 46);
            using (var axis = new Pen(Theme.Border)) g.DrawLine(axis, plot.Left, plot.Bottom, plot.Right, plot.Bottom);
            var times = _speeds.Select(s => s.At).Concat(_events.Select(ev => ev.At)).ToList();
            if (times.Count < 2)
            {
                TextRenderer.DrawText(g, "No speed samples for this transfer.", Theme.Small, Rectangle.Round(plot), Theme.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            var start = times.Min();
            var span = Math.Max(1, (times.Max() - start).TotalSeconds);
            var peak = Math.Max(1, _speeds.Count > 0 ? _speeds.Max(s => s.Bps) : 1);
            float X(DateTime t) => plot.Left + (float)((t - start).TotalSeconds / span) * plot.Width;
            float Y(double bps) => plot.Bottom - (float)(bps / peak) * plot.Height;

            TextRenderer.DrawText(g, $"{peak * 8 / 1e6:0} Mbps", Theme.Small, new Point(0, (int)plot.Top - 4), Theme.Muted);
            TextRenderer.DrawText(g, "0", Theme.Small, new Point(30, (int)plot.Bottom - 8), Theme.Muted);
            TextRenderer.DrawText(g, start.ToString("HH:mm:ss"), Theme.Small, new Point((int)plot.Left, (int)plot.Bottom + 18), Theme.Muted);
            TextRenderer.DrawText(g, start.AddSeconds(span).ToString("HH:mm:ss"), Theme.Small,
                new Rectangle((int)plot.Right - 80, (int)plot.Bottom + 18, 80, 18), Theme.Muted, TextFormatFlags.Right);

            if (_speeds.Count >= 2)
            {
                var points = _speeds.Select(s => new PointF(X(s.At), Y(s.Bps))).ToArray();
                using (var fillPath = new GraphicsPath())
                {
                    fillPath.AddLines(points);
                    fillPath.AddLine(points[^1], new PointF(points[^1].X, plot.Bottom));
                    fillPath.AddLine(new PointF(points[^1].X, plot.Bottom), new PointF(points[0].X, plot.Bottom));
                    fillPath.CloseFigure();
                    using var fill = new SolidBrush(Theme.AccentTint);
                    g.FillPath(fill, fillPath);
                }
                using var line = new Pen(Theme.Accent, 1.8f) { LineJoin = LineJoin.Round };
                g.DrawLines(line, points);
            }

            /* Events as short ticks under the axis: red for problems, grey otherwise. */
            foreach (var ev in _events.Where(ev => ev.Kind != "Info"))
            {
                var x = X(ev.At);
                var colour = ev.Kind == "Problem" ? Theme.Failure : ev.Kind == "Done" ? Theme.Success : Theme.Muted;
                using var pen = new Pen(colour, 2f);
                g.DrawLine(pen, x, plot.Bottom + 3, x, plot.Bottom + 12);
                if (ev.Kind == "Problem")
                {
                    using var faint = new Pen(Color.FromArgb(60, Theme.Failure)) { DashStyle = DashStyle.Dot };
                    g.DrawLine(faint, x, plot.Top, x, plot.Bottom);
                }
                _hits.Add((new RectangleF(x - 4, plot.Top, 8, plot.Height + 14), $"{ev.At:HH:mm:ss}  {ev.Text}"));
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var hit = _hits.LastOrDefault(h => h.Area.Contains(e.Location)).Text;
            if (hit == _shown) return;
            _shown = hit;
            if (hit == null) _tip.Hide(this); else _tip.Show(hit, this, e.X + 12, e.Y + 12);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _shown = null;
            _tip.Hide(this);
        }
    }
}
