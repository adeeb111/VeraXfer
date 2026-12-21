using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Agents;

namespace Veraxfer.App;

/// <summary>AI apps and agents (VeraXfer.exe --mcp) and Ask: the actions they may use, and your yes before one starts.</summary>
internal sealed partial class MainForm
{
    private AgentDesk? _desk;
    /// <summary>One question at a time: several agents asking at once see their turn come, never a pile of windows.</summary>
    private readonly SemaphoreSlim _approving = new(1);
    /// <summary>How long a question waits for you before it counts as no.</summary>
    private static readonly TimeSpan ApprovalWait = TimeSpan.FromMinutes(1);

    internal AgentDesk Desk => _desk ??= new AgentDesk(_manager, OnWindowAsync, ApproveAgentAsync);

    private void StartAgents() =>
        _ = Task.Run(() => AgentPipe.ServeAsync(AgentPipe.Name(System.Diagnostics.Process.GetCurrentProcess().SessionId), Desk, _pipeCts.Token));

    /// <summary>Runs a step on the window's thread, where the engine is used, and gives back its result or its error.</summary>
    private Task<object?> OnWindowAsync(Func<object?> step)
    {
        var done = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Run()
        {
            try { done.SetResult(step()); }
            catch (Exception ex) { done.SetException(ex); }
        }
        if (IsDisposed || Disposing) done.SetException(new AgentRefusedException("VeraXfer is closing."));
        else if (InvokeRequired)
        {
            try { BeginInvoke(Run); }
            catch (InvalidOperationException) { done.TrySetException(new AgentRefusedException("VeraXfer is closing.")); }
        }
        else Run();
        return done.Task;
    }

    private async Task<bool> ApproveAgentAsync(AgentAction action, CancellationToken ct)
    {
        await _approving.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            AgentApproval? shown = null;
            await OnWindowAsync(() =>
            {
                if (ct.IsCancellationRequested) return null;
                var ask = shown = new AgentApproval(action, ApprovalWait);
                ask.FormClosed += (_, _) => answer.TrySetResult(ask.Allowed);
                /* Shown without taking the keyboard: keys meant for the window you are typing in never answer it. Not owned by
                   this window, which may be minimized (veraxfer --start opens it so), and a minimized owner hides what it owns. */
                ask.Show();
                ask.Flash();
                return null;
            }).ConfigureAwait(false);
            /* The caller gave up (it closed, or Ctrl+C): the question closes, so a late Allow can't start anything. */
            using (ct.Register(() =>
                   {
                       answer.TrySetResult(false);
                       if (shown is { } ask) CloseOnWindow(ask);
                   }))
                return await answer.Task.ConfigureAwait(false);
        }
        catch (AgentRefusedException) { return false; }
        finally { _approving.Release(); }
    }

    private static void CloseOnWindow(Form f)
    {
        try { if (!f.IsDisposed) f.BeginInvoke(() => { if (!f.IsDisposed) f.Close(); }); }
        catch (InvalidOperationException) { }
    }
}

/// <summary>
/// "An AI app wants to…": Allow or Not now. Closing it, or not answering in time, is no. It opens without taking the
/// keyboard, and Allow works only once the window has been yours for <see cref="ArmDelay"/>: a key or click meant for
/// something else, as it appears, can never say yes.
/// </summary>
internal sealed class AgentApproval : Form
{
    public bool Allowed { get; private set; }
    /// <summary>How long the window must have been active before Allow works.</summary>
    public static readonly TimeSpan ArmDelay = TimeSpan.FromSeconds(1.5);
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _arm = new() { Interval = 250 };
    private DateTime? _frontSince;
    private readonly Button _yes;

    protected override bool ShowWithoutActivation => true;

    /// <summary>On top from the start: setting TopMost afterwards would bring it to the front and take the keyboard.</summary>
    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= 0x8;
            return p;
        }
    }

    /// <summary>True once it has been the window in front for ArmDelay; only then does Allow count.</summary>
    private bool _armed;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct FlashInfo { public uint Size; public IntPtr Hwnd; public uint Flags; public uint Count; public uint Timeout; }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashInfo info);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>Flashes in the taskbar until you come to it.</summary>
    public void Flash()
    {
        var info = new FlashInfo { Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<FlashInfo>(), Hwnd = Handle, Flags = 3 | 12 };
        FlashWindowEx(ref info);
    }

    public AgentApproval(AgentAction action, TimeSpan wait)
    {
        Text = "VeraXfer: an AI app asks";
        Font = Theme.Body;
        BackColor = Theme.Surface;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Theme.ApplyChrome(this, Theme.Surface);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20, 16, 20, 12), ColumnCount = 1, AutoSize = true, BackColor = Theme.Surface };
        layout.Controls.Add(new Label { Text = "An AI app on this PC wants to:", AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(0, 0, 0, 6) });
        layout.Controls.Add(new Label { Text = action.What, AutoSize = true, MaximumSize = new Size(LogicalToDeviceUnits(440), 0), Font = Theme.Body, Margin = new Padding(0, 0, 0, 10) });
        var left = (int)wait.TotalSeconds;
        var note = new Label { AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, MaximumSize = new Size(LogicalToDeviceUnits(440), 0) };
        void Count() => note.Text = $"It shows in Transfers like your own. No answer in {left} s counts as no.";
        Count();
        layout.Controls.Add(note);
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, Margin = new Padding(0, 12, 0, 0), BackColor = Theme.Surface };
        var no = Ui.Button("Not now", width: 100);
        var yes = _yes = Ui.Button("Allow", width: 100);
        yes.Enabled = false;
        no.Click += (_, _) => Close();
        /* Checked here, not only by the button's look: a disabled button can still be pressed through Windows' automation. */
        yes.Click += (_, _) => { if (!_armed) return; Allowed = true; Close(); };
        buttons.Controls.AddRange(new Control[] { no, yes });
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        /* No default button: a key pressed in another window by chance never says yes. */
        CancelButton = no;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _timer.Tick += (_, _) => { if (--left <= 0) Close(); else Count(); };
        _timer.Start();
        /* Armed only once it has been the window in front (the one that gets keys and clicks) for ArmDelay without a break.
           Windows can call a window "activated" while another program stays in front, so that event alone isn't trusted. */
        _arm.Tick += (_, _) =>
        {
            var front = IsHandleCreated && GetForegroundWindow() == Handle;
            _frontSince = front ? _frontSince ?? DateTime.UtcNow : null;
            _armed = _frontSince is { } since && DateTime.UtcNow - since >= ArmDelay;
            if (_yes.Enabled != _armed) _yes.Enabled = _armed;
        };
        _arm.Start();
        Shown += (_, _) => no.Focus();
        FormClosed += (_, _) => { _timer.Dispose(); _arm.Dispose(); };
    }
}
