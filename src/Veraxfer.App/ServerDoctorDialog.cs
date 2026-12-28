using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App;

/// <summary>Server Doctor's report, line by line as each check finishes: a tick, a note or a cross, and one sentence.</summary>
internal sealed class ServerDoctorDialog : Form
{
    private readonly ListView _list = Ui.List(("", 30), ("Check", 170), ("Result", 520)).MakesRoom(fill: true);
    private readonly CancellationTokenSource _stop = new();

    public ServerDoctorDialog(JobManager manager, DestinationProfile p)
    {
        Text = "Server Doctor · " + p.Name;
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        Ui.SizeTo(this, 760, 440);
        MinimizeBox = false;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Surface);
        var status = Ui.Note($"Checking {p.Place}{(string.IsNullOrEmpty(p.JumpHost) ? "" : $" through {p.JumpHost}")}…");
        status.Dock = DockStyle.Top;
        _list.ShowItemToolTips = true;
        /* The whole sentence of the chosen line: the list has one line for each. */
        var whole = new Label { Dock = DockStyle.Bottom, Height = LogicalToDeviceUnits(66), Font = Theme.Small, ForeColor = Theme.Text, BackColor = Theme.Surface, Padding = new Padding(12, 6, 12, 0), UseMnemonic = false };
        _list.SelectedIndexChanged += (_, _) => { if (_list.SelectedItems.Count > 0) whole.Text = _list.SelectedItems[0].SubItems[2].Text; };
        Controls.Add(Ui.Card(_list));
        Controls.Add(whole);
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
                var item = new ListViewItem(new[] { mark, line.Check, line.Detail }) { Tag = line.State, ToolTipText = line.Detail, UseItemStyleForSubItems = false };
                item.SubItems[0].ForeColor = colour;
                _list.Items.Add(item);
                /* The first thing wrong is the line people came for: chosen as it arrives, unless one was chosen already. */
                if (line.State == DoctorState.Fail && _list.SelectedItems.Count == 0) item.Selected = true;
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
