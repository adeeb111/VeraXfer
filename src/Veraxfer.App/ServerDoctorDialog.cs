using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App;

/// <summary>Server Doctor's report, line by line as each check finishes: a tick, a note or a cross, and one sentence.</summary>
internal sealed class ServerDoctorDialog : Form
{
    private readonly ListView _list = Ui.List(("", 30), ("Check", 170), ("Result", 520));
    private readonly CancellationTokenSource _stop = new();

    public ServerDoctorDialog(JobManager manager, DestinationProfile p)
    {
        Text = "Server Doctor · " + p.Name;
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(760, 380);
        MinimizeBox = false;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Surface);
        var status = Ui.Note($"Checking {p.Username}@{p.Host}:{p.Port}{(string.IsNullOrEmpty(p.JumpHost) ? "" : $" through {p.JumpHost}")}…");
        status.Dock = DockStyle.Top;
        _list.ShowItemToolTips = true;
        Controls.Add(Ui.Card(_list));
        Controls.Add(status);
        FormClosed += (_, _) => _stop.Cancel();
        Disposed += (_, _) => _stop.Dispose();
        Shown += async (_, _) =>
        {
            if (manager.TargetFactory == null) return;
            var progress = new Progress<DoctorLine>(line =>
            {
                if (IsDisposed) return;
                var (mark, colour) = line.State switch
                {
                    DoctorState.Ok => ("✓", Theme.Success),
                    DoctorState.Warn => ("!", Theme.Warning),
                    DoctorState.Fail => ("✗", Theme.Failure),
                    _ => ("i", Theme.Muted),
                };
                var item = new ListViewItem(new[] { mark, line.Check, line.Detail }) { ToolTipText = line.Detail, UseItemStyleForSubItems = false };
                item.SubItems[0].ForeColor = colour;
                _list.Items.Add(item);
            });
            try
            {
                var lines = await ServerDoctor.RunAsync(manager.TargetFactory, p, progress, _stop.Token);
                if (IsDisposed) return;
                var fails = lines.Count(l => l.State == DoctorState.Fail);
                var warns = lines.Count(l => l.State == DoctorState.Warn);
                status.Text = fails > 0 ? "A transfer to this server would fail now: see the cross above."
                    : warns > 0 ? $"Ready, with {warns} thing{(warns == 1 ? "" : "s")} to know." : "Ready: everything a transfer needs is in place.";
                status.ForeColor = fails > 0 ? Theme.Failure : Theme.Muted;
            }
            catch (OperationCanceledException) { }
        };
    }
}
