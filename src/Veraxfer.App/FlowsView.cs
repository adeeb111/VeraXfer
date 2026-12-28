using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Flows;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>
/// Flows: the list on the left, the steps in the middle, and one panel on the right that is the chosen step's settings, its
/// result, or the question that waits for you. Below: earlier runs. Nothing pops up; a dot on the rail says a flow waits.
/// </summary>
internal sealed class FlowsView : Panel
{
    private readonly JobManager _manager;
    private readonly FlowStore _store = new();
    private readonly FlowRunner _runner;
    private readonly ListView _flows = Ui.List(("Flow", 200));
    private readonly FlowCanvas _canvas = new() { Dock = DockStyle.Fill };
    private readonly Panel _side = new() { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Surface };
    private readonly ListView _runs = Ui.List(("Started", 160), ("Version", 90), ("Result", 150), ("What people get", 260));
    private readonly Panel _bottom = new() { Dock = DockStyle.Bottom, BackColor = Theme.Background, Visible = false };
    private readonly TextField _name = new() { AccessibleName = "Flow name", MaxLength = 80 };
    private readonly TextField _version = new() { AccessibleName = "Version", PlaceholderText = "Version, 1.2.0" };
    private readonly RoundedInput _nameBox, _versionBox;
    private readonly Button _run = Ui.Button("Run", primary: true, width: 84, icon: Glyph.Play);
    private readonly Button _stop = Ui.Button("Stop", width: 84, icon: Glyph.Stop);
    private readonly Button _try = Ui.Button("Try first", width: 100, icon: Glyph.Eye);
    private readonly Button _back = Ui.Button("Back to the flow", width: 140);
    private readonly Button _goOn = Ui.Button("Go on", width: 84, icon: Glyph.Play);
    private readonly Button _look = Ui.Button("Check again", width: 120, icon: Glyph.Eye);
    private readonly Button _undo = Ui.Button("Roll back", width: 110, icon: Glyph.Refresh);
    private readonly Button _passport = Ui.Button("Passport", width: 110, icon: Glyph.Shield);
    private readonly Label _status = new() { AutoSize = false, AutoEllipsis = true, Dock = DockStyle.Bottom, Font = Theme.Small, ForeColor = Theme.Muted, TextAlign = ContentAlignment.MiddleLeft };
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 150 };
    private readonly System.Windows.Forms.Timer _recheck = new() { Interval = 60_000 };
    private readonly System.Windows.Forms.Timer _save = new() { Interval = 600 };

    /// <summary>A flow at work: how to stop it, and the question it waits on.</summary>
    private sealed class Active
    {
        public required FlowRun Run { get; init; }
        public CancellationTokenSource Stop { get; } = new();
        public FlowQuestion? Question;
        public TaskCompletionSource<bool>? Answer;
        public int Dirty;
        /// <summary>Servers renamed while it ran. It goes by the new names from its end on: halfway, its own results would no longer be found.</summary>
        public List<(string From, string To)> Renamed { get; } = new();
    }

    private readonly Dictionary<Guid, Active> _active = new();
    private readonly List<(Guid Run, Guid Plan, DateTime At)> _due = new();
    private FlowPlan? _plan;
    private FlowRun? _shown;
    private bool _loading, _busy, _dueRead, _rechecking;
    private string _sideFor = "";

    public event EventHandler? WaitingChanged;
    public bool Waiting => _active.Values.Any(a => a.Question != null);
    /// <summary>Flows at work, a roll back included: closing the app in the middle of either has to be asked about.</summary>
    public int Running => _active.Count + (_undoing != null ? 1 : 0);
    private CancellationTokenSource? _undoing;

    public FlowsView(JobManager manager)
    {
        _manager = manager;
        BackColor = Theme.Background;
        manager.ServerRenamed += (from, to) =>
        {
            var changed = false;
            foreach (var p in _store.Plans) changed |= p.ServerRenamed(from, to);
            foreach (var a in _active.Values) a.Renamed.Add((from, to));
            try
            {
                if (changed) _store.Save();
                /* Its runs too, or an earlier one could no longer be rolled back or checked. */
                _store.ServerRenamed(from, to, _active.Values.Select(a => a.Run).Append(_shown).OfType<FlowRun>().ToList());
                if (_shown is { } shown && _active.Values.All(a => a.Run != shown) && shown.ServerRenamed(from, to)) _store.SaveRun(shown);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Status("Couldn't save the server's new name in every flow: " + ex.Message, bad: true);
                return;
            }
            if (changed) Reload(_plan); else LoadRuns();
        };
        _runner = new FlowRunner(_store, new FlowHost
        {
            Server = manager.Destination,
            Connect = p => (manager.TargetFactory ?? throw new InvalidOperationException("VeraXfer is still starting."))(p),
            Fetch = FlowFiles.Through(manager),
            Ask = AskAsync,
            Token = () => manager.Secrets.Get(GitHubApi.TokenKey),
            ReadSignature = p => manager.ReadSignature?.Invoke(p),
        });
        int P(int v) => LogicalToDeviceUnits(v);

        /* left: the flows */
        var add = Ui.Button("New flow", primary: true, width: 110, icon: Glyph.Add);
        var more = Ui.Button("More", width: 80, icon: Glyph.More);
        ((PillButton)more).Compact = true;
        add.Click += (_, _) => TemplateMenu().Show(add, new Point(0, add.Height));
        more.Click += (_, _) => MoreMenu().Show(more, new Point(0, more.Height));
        _flows.HeaderStyle = ColumnHeaderStyle.None;
        _flows.MultiSelect = false;
        _flows.AccessibleName = "Flows";
        _flows.Resize += (_, _) => _flows.Columns[0].Width = Math.Max(60, _flows.ClientSize.Width - 2);
        _flows.SelectedIndexChanged += (_, _) => { if (!_loading && _flows.SelectedItems.Count > 0 && _flows.SelectedItems[0].Tag is FlowPlan p) Open(p); };
        var addRow = Ui.WrapRow(this);
        addRow.Dock = DockStyle.Top;
        addRow.MaximumSize = Size.Empty;
        addRow.Controls.AddRange(new Control[] { add, more });
        var left = new Panel { Dock = DockStyle.Left, Width = P(226), BackColor = Theme.Background };
        left.Controls.Add(Ui.Card(_flows));
        left.Controls.Add(addRow);

        /* right: the step */
        var right = new Panel { Dock = DockStyle.Right, Width = P(330), BackColor = Theme.Background };
        right.Controls.Add(Ui.Card(_side));

        /* below: earlier runs */
        var runBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = P(46), WrapContents = false, BackColor = Theme.Background, Padding = new Padding(P(4), P(4), 0, 0) };
        runBar.Controls.AddRange(new Control[] { _goOn, _look, _undo, _passport });
        _bottom.Height = P(200);
        _runs.MultiSelect = false;
        _runs.AccessibleName = "Runs";
        /* Room for the upright scroll bar is always left: it comes with more runs, and must not bring a second one. */
        _runs.Resize += (_, _) => _runs.Columns[3].Width = Math.Max(P(60), _runs.Width - SystemInformation.VerticalScrollBarWidth - 4 - _runs.Columns[0].Width - _runs.Columns[1].Width - _runs.Columns[2].Width);
        _runs.SelectedIndexChanged += (_, _) => { if (!_loading && _runs.SelectedItems.Count > 0 && _runs.SelectedItems[0].Tag is FlowRun r) View(r); };
        _bottom.Controls.Add(Ui.Card(_runs));
        _bottom.Controls.Add(runBar);

        /* middle: name, buttons, steps */
        _nameBox = new RoundedInput(_name);
        _versionBox = new RoundedInput(_version);
        var bar = new Panel { Dock = DockStyle.Top, Height = P(50), BackColor = Theme.Background };
        bar.Controls.AddRange(new Control[] { _nameBox, _versionBox, _back, _try, _run, _stop });
        void LayBar()
        {
            var x = bar.Width - P(8);
            foreach (var b in new Control[] { _stop, _run, _try, _back }.Where(b => b.Visible))
            {
                x -= b.Width;
                b.Location = new Point(x, P(6));
                x -= P(8);
            }
            if (_versionBox.Visible) { x -= P(124); _versionBox.SetBounds(x, P(6), P(124), P(38)); x -= P(8); }
            _nameBox.SetBounds(P(4), P(6), Math.Max(P(60), x - P(4)), P(38));
        }
        bar.Resize += (_, _) => LayBar();
        bar.Layout += (_, _) => LayBar();
        _status.Height = P(24);
        var card = Ui.Card(_canvas);
        card.Controls.Add(_status);
        _status.BackColor = Theme.Surface;
        var middle = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Background };
        middle.Controls.Add(card);
        middle.Controls.Add(bar);

        Controls.Add(middle);
        Controls.Add(_bottom);
        Controls.Add(right);
        Controls.Add(left);
        /* A low window gives the steps the room first. */
        Resize += (_, _) =>
        {
            _bottom.Height = Math.Clamp(Height * 28 / 100, P(150), P(230));
            right.Width = Math.Clamp(Width * 30 / 100, P(270), P(380));
        };

        _name.TextChanged += (_, _) => { if (_loading || _plan == null) return; _plan.Name = _name.Text.Trim(); Touch(); if (_flows.SelectedItems.Count > 0) _flows.SelectedItems[0].Text = _plan.Name; };
        _run.Click += (_, _) => Start();
        _stop.Click += (_, _) => { if (_plan != null && _active.TryGetValue(_plan.Id, out var a)) { a.Stop.Cancel(); Status("Stopping…"); } };
        _try.Click += async (_, _) => await TryAsync();
        _back.Click += (_, _) => { if (_plan != null) Open(_plan); };
        _goOn.Click += (_, _) => { if (_shown != null) GoOn(_shown); };
        _look.Click += async (_, _) => await LookAsync();
        _undo.Click += async (_, _) => await UndoAsync();
        _passport.Click += (_, _) => SavePassport();
        _canvas.SelectionChanged += (_, _) => FillSide();
        _canvas.AddRequested += (_, a) => StepMenu(a.At).Show(_canvas, a.Where);
        _canvas.MoveRequested += (_, by) => MoveStep(by);
        _canvas.RemoveRequested += (_, _) => RemoveStep();
        _canvas.ToggleRequested += (_, _) => { if (Step() is { } s) { s.On = !s.On; Edited(); FillSide(force: true); } };
        _tick.Tick += (_, _) => Tick();
        _save.Tick += (_, _) => SaveNow();
        _recheck.Tick += async (_, _) => await RecheckAsync();
        _recheck.Start();
        Reload(_store.Plans.FirstOrDefault());
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _tick.Dispose(); _save.Dispose(); _recheck.Dispose(); }
        base.Dispose(disposing);
    }

    /// <summary>The app closes: runs stop where they are and can go on next time.</summary>
    public void StopAll()
    {
        if (_save.Enabled) SaveNow();
        foreach (var a in _active.Values) { a.Stop.Cancel(); a.Answer?.TrySetResult(false); }
        /* What is back is on record; the rest can be rolled back next time. */
        _undoing?.Cancel();
    }

    private void Status(string text, bool bad = false) { _status.Text = text; _status.ForeColor = bad ? Theme.Failure : Theme.Muted; }

    // ---- the list -----------------------------------------------------------------------------------

    private void Reload(FlowPlan? select)
    {
        _loading = true;
        _flows.BeginUpdate();
        _flows.Items.Clear();
        foreach (var p in _store.Plans) _flows.Items.Add(new ListViewItem(p.Name) { Tag = p, Selected = p == select });
        _flows.EndUpdate();
        _loading = false;
        Open(select);
    }

    private void Open(FlowPlan? plan)
    {
        _plan = plan;
        _shown = null;
        _loading = true;
        _name.Text = plan?.Name ?? "";
        _loading = false;
        if (plan != null && _active.TryGetValue(plan.Id, out var a)) _shown = a.Run;
        /* A flow at work opens on the step it is at: that is where its question is. */
        var at = _shown?.Steps.FindIndex(s => s.State == StepState.Running) ?? -1;
        _canvas.Show(plan, _shown, plan is { Steps.Count: > 0 } ? Math.Max(0, at) : -1);
        Status(plan == null ? "New flow, then pick one to start from." : "");
        LoadRuns();
        Buttons();
        FillSide(force: true);
    }

    private int _loads;

    /// <summary>Read away from the window's thread: records of large websites take a while, and VeraXfer opens with this.</summary>
    private async void LoadRuns()
    {
        var (plan, turn) = (_plan, ++_loads);
        var saved = new List<FlowRun>();
        try { if (plan != null) saved = await Task.Run(() => _store.Runs(plan.Id, most: 50)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Status("Couldn't read the earlier runs: " + ex.Message, bad: true); }
        /* Another flow was opened, or the list read again, meanwhile. */
        if (IsDisposed || turn != _loads) return;
        _loading = true;
        _runs.BeginUpdate();
        _runs.Items.Clear();
        foreach (var one in saved)
        {
            var at = _active.GetValueOrDefault(plan!.Id);
            /* The one at work, or on screen, is the one held here: the copy from disk would be a second, older one. */
            var r = at?.Run.Id == one.Id ? at.Run : _shown?.Id == one.Id ? _shown : one;
            var live = at?.Run == r;
            HealthCheck? h;
            lock (r) h = r.LatestHealth;
            var item = new ListViewItem(new[]
            {
                r.Started.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture), r.Tag, live ? "Running" : r.Summary,
                h == null ? "" : h.Good ? $"Good, {h.At:HH:mm}" : h.Lines.FirstOrDefault(l => l.Ok != true) is { } l ? $"{l.What}: {l.Note}" : "",
            }) { Tag = r, Selected = r.Id == _shown?.Id };
            item.UseItemStyleForSubItems = false;
            item.SubItems[2].ForeColor = r.Summary == "Done" ? Theme.Success : r.Failed ? Theme.Failure : Theme.Text;
            if (h != null) item.SubItems[3].ForeColor = h.Good ? Theme.Success : h.Lines.Any(x => x.Ok == false) ? Theme.Failure : Theme.Warning;
            _runs.Items.Add(item);
        }
        _runs.EndUpdate();
        _loading = false;
        /* Before the first run the steps get all the room. */
        _bottom.Visible = _runs.Items.Count > 0;
    }

    private void View(FlowRun run)
    {
        _shown = run;
        var at = run.Steps.FindIndex(s => s.State is StepState.Failed or StepState.Running);
        _canvas.Show(null, run, at < 0 ? 0 : at);
        Buttons();
        FillSide(force: true);
        Status($"Run of {run.Started:yyyy-MM-dd HH:mm}" + (run.Commit != null ? $", commit {run.Commit[..7]}" : "") + (run.FilesRemoved ? ", files cleaned up" : ""));
    }

    private bool Working => _plan != null && _active.ContainsKey(_plan.Id);

    private void Buttons()
    {
        var live = Working;
        var past = _shown != null && !live;
        _stop.Visible = live;
        _run.Visible = _try.Visible = !live && _shown == null;
        _back.Visible = past;
        _versionBox.Visible = _run.Visible && _plan is { NeedsVersion: true };
        _nameBox.Enabled = _name.Enabled = _plan != null && _shown == null;
        _run.Enabled = _try.Enabled = _plan is { Steps.Count: > 0 } && !_busy;
        _goOn.Enabled = past && !_shown!.Done && !_shown.FilesRemoved && !_busy;
        _look.Enabled = _passport.Enabled = past && !_busy && _shown!.Steps.Any(s => s.State == StepState.Done);
        _undo.Enabled = past && !_busy && _shown!.CanRollBack;
        _nameBox.Parent?.PerformLayout();
    }

    private ContextMenuStrip TemplateMenu()
    {
        var menu = Ui.OneShot();
        foreach (var (name, does, make) in FlowTemplates.All)
            menu.Items.Add(new ToolStripMenuItem(name, null, (_, _) => AddPlan(make())) { ShortcutKeyDisplayString = does });
        return menu;
    }

    private void AddPlan(FlowPlan plan)
    {
        var name = plan.Name;
        for (var n = 2; _store.Plans.Any(p => p.Name.Equals(plan.Name, StringComparison.OrdinalIgnoreCase)); n++) plan.Name = $"{name} {n}";
        _store.Plans.Add(plan);
        SaveNow();
        Reload(plan);
    }

    /// <summary>A finished transfer as a new flow; false when it can't be one.</summary>
    public bool AddFrom(TransferRecord record)
    {
        if (FlowTemplates.FromTransfer(record) is not { } plan) return false;
        AddPlan(plan);
        return true;
    }

    private ContextMenuStrip MoreMenu()
    {
        var menu = Ui.OneShot();
        ToolStripItem Item(string text, Action act, bool on = true) { var i = menu.Items.Add(text, null, (_, _) => act()); i.Enabled = on; return i; }
        Item("Import a flow…", Import);
        Item("Export this flow…", Export, _plan != null);
        Item("Make a copy", () => { var c = _plan!.Copy(); c.Id = Guid.NewGuid(); AddPlan(c); }, _plan != null);
        Item("Delete this flow…", DeletePlan, _plan != null && !Working);
        menu.Items.Add(new ToolStripSeparator());
        var again = new ToolStripMenuItem("Check again after 5 min, 1 h and 24 h") { Checked = _plan?.Recheck == true, Enabled = _plan != null };
        again.Click += (_, _) => { _plan!.Recheck = !_plan.Recheck; Touch(); };
        menu.Items.Add(again);
        menu.Items.Add(new ToolStripSeparator());
        var broker = _manager.Secrets as SecretBroker;
        Item("GitHub token, until VeraXfer closes…", () => Token(broker!, false), broker != null);
        Item("GitHub token, remembered on this PC…", () => Token(broker!, true), broker != null);
        Item("Forget the GitHub token", () => { broker!.Forget(GitHubApi.TokenKey); Status("The GitHub token is forgotten."); }, broker != null);
        return menu;
    }

    private void Token(SecretBroker broker, bool remember)
    {
        using var ask = new SecretPrompt("GitHub token (fine-grained, only the repositories you publish)", "GitHub token",
            "Permissions: Contents read and write, Actions read. It goes to GitHub only.", "Keep");
        if (ask.ShowDialog(this) != DialogResult.OK || ask.Secret.Trim().Length == 0) return;
        broker.Keep(GitHubApi.TokenKey, ask.Secret.Trim(), remember);
        Status(remember ? "GitHub token kept, encrypted, on this PC." : "GitHub token kept until VeraXfer closes.");
    }

    private void Import()
    {
        using var open = new OpenFileDialog { Filter = "VeraXfer flow (*.vxflow)|*.vxflow", Title = "Import a flow" };
        if (open.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            if (new FileInfo(open.FileName).Length > FlowStore.MaxBytes) throw new InvalidDataException("The file is too large to be a flow.");
            var notes = new List<string>();
            AddPlan(FlowStore.Import(File.ReadAllText(open.FileName), notes));
            Status(notes.Count == 0 ? "Imported. Look at each step before you run it." : $"Imported. {notes[0]}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { Status(ex.Message, bad: true); }
    }

    private void Export()
    {
        if (_plan == null) return;
        using var save = new SaveFileDialog { FileName = string.Concat(_plan.Name.Split(Path.GetInvalidFileNameChars())) + ".vxflow", Filter = "VeraXfer flow (*.vxflow)|*.vxflow" };
        if (save.ShowDialog(this) != DialogResult.OK) return;
        try { File.WriteAllText(save.FileName, FlowStore.Export(_plan)); Status("Exported, without servers' details, folders or passwords."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Status(ex.Message, bad: true); }
    }

    private void DeletePlan()
    {
        if (_plan == null || Working) return;
        if (MessageBox.Show(this, $"Delete the flow {_plan.Name} and its runs?\n\nWhat it delivered stays where it is, but can't be rolled back from here any more.", "Delete flow",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        try { foreach (var r in _store.Runs(_plan.Id)) _store.Delete(r); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Status(ex.Message, bad: true); return; }
        _due.RemoveAll(d => d.Plan == _plan.Id);
        _store.Plans.Remove(_plan);
        SaveNow();
        Reload(_store.Plans.FirstOrDefault());
    }

    // ---- editing --------------------------------------------------------------------------------------

    private FlowStep? Step() => _shown == null && _plan != null && _canvas.Selected >= 0 ? _plan.Steps[_canvas.Selected] : null;

    /// <summary>Saved a moment after the last change, not at every letter.</summary>
    private void Touch() { _save.Stop(); _save.Start(); }

    private void SaveNow()
    {
        _save.Stop();
        try { _store.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Status("Couldn't save: " + ex.Message, bad: true); }
    }

    private void Edited()
    {
        Touch();
        _canvas.Invalidate();
        Buttons();
    }

    private ContextMenuStrip StepMenu(int at)
    {
        var menu = Ui.OneShot();
        foreach (var group in FlowBlocks.All.GroupBy(b => b.Group))
        {
            if (menu.Items.Count > 0) menu.Items.Add(new ToolStripSeparator());
            foreach (var b in group)
                menu.Items.Add(new ToolStripMenuItem(b.Name, null, (_, _) =>
                {
                    var s = new FlowStep { Kind = b.Kind };
                    if (b.Kind == FlowKind.Checksums) s.With["name"] = Engine.Verify.ChecksumList.DefaultName;
                    _plan!.Steps.Insert(at, s);
                    Touch();
                    _canvas.Show(_plan, null, at);
                    Buttons();
                    FillSide(force: true);
                }) { ShortcutKeyDisplayString = b.Does });
        }
        return menu;
    }

    private void MoveStep(int by)
    {
        if (Step() is not { } s || _plan == null) return;
        var to = _canvas.Selected + by;
        if (to < 0 || to >= _plan.Steps.Count) return;
        _plan.Steps.Remove(s);
        _plan.Steps.Insert(to, s);
        Touch();
        _canvas.Show(_plan, null, to);
    }

    private void RemoveStep()
    {
        if (Step() is not { } s || _plan == null) return;
        var at = _canvas.Selected;
        /* One key press, and there is no way back: asked when it has something filled in. */
        if (s.With.Count > 0 && MessageBox.Show(this, $"Remove the step {s.Block.Name}? What you filled in goes with it.", "Remove a step", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        _plan.Steps.Remove(s);
        Touch();
        _canvas.Show(_plan, null, Math.Min(at, _plan.Steps.Count - 1));
        Buttons();
        FillSide(force: true);
    }

    // ---- the panel on the right ------------------------------------------------------------------------

    private void FillSide(bool force = false)
    {
        var asked = _shown != null && _plan != null && _active.TryGetValue(_plan.Id, out var a) && a.Run == _shown ? a : null;
        var step = _shown != null ? (_canvas.Selected >= 0 ? _shown.Plan.Steps[_canvas.Selected] : null) : Step();
        var record = _shown != null && step != null ? _shown.For(step) : null;
        var undone = 0;
        /* Transfers add to the list while this looks at it. */
        if (record != null) lock (_shown!) undone = record.Deliveries.Count(d => d.RolledBack);
        /* Built again only when it would show something else, so a running flow doesn't rebuild it ten times a second. */
        var key = $"{_shown?.Id}|{step?.Id}|{record?.State}|{(record?.State == StepState.Running ? "" : record?.Note)}|{asked?.Question?.GetHashCode()}|{undone}";
        if (!force && key == _sideFor) return;
        _sideFor = key;
        _side.SuspendLayout();
        var old = _side.Controls.Cast<Control>().ToList();
        _side.Controls.Clear();
        foreach (var c in old) c.Dispose();
        if (step != null)
        {
            var stack = new Stack(_side);
            stack.Head(step.Block.Name);
            if (record == null) Settings(stack, step);
            else if (record.State == StepState.Running && asked is { Question: { } q }) Question(stack, asked, q);
            else Result(stack, step, record);
        }
        _side.ResumeLayout(true);
    }

    /// <summary>Controls one under another, as wide as the panel.</summary>
    private sealed class Stack
    {
        private readonly TableLayoutPanel _t;
        public Stack(Panel host)
        {
            _t = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, BackColor = Theme.Surface };
            _t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            host.Controls.Add(_t);
        }
        public T Add<T>(T c, int top = 0) where T : Control
        {
            c.Margin = new Padding(0, _t.LogicalToDeviceUnits(top), 0, _t.LogicalToDeviceUnits(6));
            c.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            _t.Controls.Add(c);
            return c;
        }
        public void Head(string text) => Add(new Label { Text = text, Font = Theme.Title, ForeColor = Theme.Text, AutoSize = true });
        public void Label(string text, int top = 8) => Add(new Label { Text = text, Font = Theme.BodyStrong, ForeColor = Theme.Text, AutoSize = true }, top);
        public void Note(string text, Color? colour = null)
        {
            var l = Ui.Note(text);
            if (colour is { } c) l.ForeColor = c;
            l.UseMnemonic = false;
            Add(l);
        }
    }

    private void Settings(Stack stack, FlowStep step)
    {
        stack.Note(step.Block.Does);
        foreach (var f in step.Block.Fields)
        {
            void Set(string v) { if (v.Trim().Length == 0) step.With.Remove(f.Key); else step.With[f.Key] = v.Replace("\r", "", StringComparison.Ordinal); Edited(); }
            switch (f.Kind)
            {
                case FieldKind.YesNo:
                    var yes = stack.Add(new CheckBox { Text = f.Label, Checked = step.Yes(f.Key), AutoSize = true, BackColor = Theme.Surface }, 6);
                    yes.CheckedChanged += (_, _) => Set(yes.Checked ? "yes" : "");
                    break;
                case FieldKind.Servers or FieldKind.Server:
                    stack.Label(f.Label);
                    var chosen = FlowPlan.Split(step.Get(f.Key));
                    var names = _manager.Settings.Destinations.Select(d => d.Name).ToList();
                    /* Deleted under Servers since: said here, and still in the list so it can be unticked. */
                    var lost = chosen.Where(c => !names.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
                    if (lost.Count > 0) stack.Note($"No longer under Servers: {string.Join(", ", lost)}. Choose another.");
                    if (f.Kind != FieldKind.Server) names.AddRange(lost);
                    if (names.Count == 0) { stack.Note("Add a server under Servers first."); break; }
                    if (f.Kind == FieldKind.Server)
                    {
                        var one = stack.Add(new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = f.Label });
                        foreach (var n in names) one.Items.Add(n);
                        one.SelectedItem = names.FirstOrDefault(n => chosen.Contains(n, StringComparer.OrdinalIgnoreCase));
                        one.SelectedIndexChanged += (_, _) => Set(one.SelectedItem as string ?? "");
                        break;
                    }
                    var list = stack.Add(new CheckedListBox { CheckOnClick = true, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle, Height = LogicalToDeviceUnits(Math.Clamp(names.Count * 22 + 8, 52, 150)), AccessibleName = f.Label });
                    foreach (var n in names) list.Items.Add(n, chosen.Contains(n, StringComparer.OrdinalIgnoreCase));
                    list.ItemCheck += (_, e) =>
                    {
                        var on = list.CheckedItems.Cast<string>().ToHashSet();
                        if (e.NewValue == CheckState.Checked) on.Add((string)list.Items[e.Index]); else on.Remove((string)list.Items[e.Index]);
                        Set(string.Join("; ", names.Where(on.Contains)));
                    };
                    break;
                default:
                    stack.Label(f.Label);
                    var lines = f.Kind == FieldKind.Lines;
                    var box = new TextField { Text = step.Get(f.Key).Replace("\n", Environment.NewLine, StringComparison.Ordinal), PlaceholderText = f.Hint, AccessibleName = f.Label, Multiline = lines, AcceptsReturn = lines };
                    if (lines) { box.Height = LogicalToDeviceUnits(64); box.ScrollBars = ScrollBars.Vertical; }
                    var input = new RoundedInput(box);
                    if (lines) input.Height = LogicalToDeviceUnits(80);
                    stack.Add(input);
                    box.TextChanged += (_, _) => Set(box.Text);
                    if (f.Kind is FieldKind.Folder or FieldKind.PathOrFolder)
                    {
                        var row = Ui.Row();
                        row.BackColor = Theme.Surface;
                        if (f.Kind == FieldKind.PathOrFolder)
                        {
                            var file = Ui.Button("File", width: 80, icon: Glyph.Import);
                            file.Click += (_, _) => { using var d = new OpenFileDialog(); if (d.ShowDialog(this) == DialogResult.OK) box.Text = d.FileName; };
                            row.Controls.Add(file);
                        }
                        var folder = Ui.Button("Folder", width: 90, icon: Glyph.Folder);
                        folder.Click += (_, _) => { using var d = new FolderBrowserDialog(); if (d.ShowDialog(this) == DialogResult.OK) box.Text = d.SelectedPath; };
                        row.Controls.Add(folder);
                        stack.Add(row);
                    }
                    break;
            }
        }
        var use = stack.Add(new CheckBox { Text = "Use this step", Checked = step.On, AutoSize = true, BackColor = Theme.Surface }, 14);
        use.CheckedChanged += (_, _) => { step.On = use.Checked; Edited(); };
        var move = Ui.Row();
        move.BackColor = Theme.Surface;
        var up = Ui.Button("Up", width: 60, icon: Glyph.ChevronUp);
        var down = Ui.Button("Down", width: 70, icon: Glyph.ChevronDown);
        var remove = Ui.Button("Remove", width: 90, icon: Glyph.Delete);
        ((PillButton)up).Compact = ((PillButton)down).Compact = true;
        up.Click += (_, _) => MoveStep(-1);
        down.Click += (_, _) => MoveStep(1);
        remove.Click += (_, _) => RemoveStep();
        move.Controls.AddRange(new Control[] { up, down, remove });
        stack.Add(move);
    }

    private void Result(Stack stack, FlowStep step, FlowStepRun record)
    {
        bool undone, bare;
        lock (_shown!) (undone, bare) = (record.IsUndone, record.Added.Any(f => f.Unchecked));
        /* Green is for what is there and was checked: not for a step that was rolled back, nor a download nothing vouched for. */
        stack.Note(record.State switch { StepState.Waiting => "Not yet", StepState.Skipped => "Off", StepState.Running => "Running", _ => record.Note },
            undone || bare && record.State == StepState.Done ? Theme.Warning : record.State == StepState.Failed ? Theme.Failure : record.State == StepState.Done ? Theme.Success : null);
        if (record.Started is { } from && record.Finished is { } to && to >= from) stack.Note($"{from:HH:mm:ss}, took {Units.Duration((to - from).TotalSeconds)}");
        if (_shown != null && !Working && record.State is StepState.Done or StepState.Failed && !_shown!.FilesRemoved)
        {
            var again = Ui.Button("Run again from here", width: 170, icon: Glyph.Refresh);
            again.Click += (_, _) => { var run = _shown; if (run == null || _busy) return; FlowRunner.BackTo(run, step.Id); GoOn(run); };
            stack.Add(Wrap(again), 4);
        }
        List<FlowDelivery> sent;
        List<FlowFile> files;
        lock (_shown!) { sent = record.Deliveries.TakeLast(500).ToList(); files = record.Added.Take(500).ToList(); }
        if (sent.Count > 0)
        {
            stack.Label("Delivered");
            var list = Rows(stack, ("File", 110), ("Server", 104), ("Result", 100));
            foreach (var d in sent)
                list.Items.Add(new ListViewItem(new[] { d.File, d.Server, d.RolledBack ? "Rolled back" : d.MovedAway ? "Moved away" : d.AlreadyThere ? "Already there" : d.Ok ? (d.Check == "Verified" ? "Verified" : "Size only") : d.Note }) { ToolTipText = d.RemotePath });
        }
        if (files.Count > 0) FileRows(stack, "Files", files);
        if (step.Kind == FlowKind.PublicCheck && _shown.LatestHealth is { } h) Lines(stack, $"At {h.At:yyyy-MM-dd HH:mm}", h.Lines);
        if (record.ReleaseUrl is { } url && url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
        {
            var open = Ui.Button("Open on GitHub", width: 150, icon: Glyph.Globe);
            open.Click += (_, _) => Shell.Open(url);
            stack.Add(Wrap(open), 4);
        }
    }

    private static FlowLayoutPanel Wrap(params Control[] c)
    {
        var row = Ui.Row();
        row.BackColor = Theme.Surface;
        row.Controls.AddRange(c);
        return row;
    }

    private static ListView Rows(Stack stack, params (string, int)[] columns)
    {
        var list = Ui.List(columns);
        list.ShowItemToolTips = true;
        list.Height = list.LogicalToDeviceUnits(170);
        list.Resize += (_, _) => { var rest = columns.Skip(1).Select((_, i) => list.Columns[i + 1].Width).Sum(); list.Columns[0].Width = Math.Max(list.LogicalToDeviceUnits(80), list.ClientSize.Width - rest); };
        return stack.Add(list);
    }

    private static void FileRows(Stack stack, string title, IReadOnlyList<FlowFile> files)
    {
        stack.Label($"{title} ({files.Count})");
        var list = Rows(stack, ("Name", 130), ("SHA-256", 112), ("Size", 84));
        foreach (var f in files.Take(500)) list.Items.Add(new ListViewItem(new[] { f.Name, f.Sha256[..10], Units.Size(f.Size) }) { ToolTipText = $"{f.From}\n{f.Sha256}" });
    }

    private static void Lines(Stack stack, string title, IEnumerable<HealthLine> lines)
    {
        stack.Label(title);
        foreach (var l in lines)
        {
            stack.Add(new Label { Text = l.What, UseMnemonic = false, Font = Theme.Body, ForeColor = Theme.Text, AutoSize = false, AutoEllipsis = true, Height = TextRenderer.MeasureText("Ag", Theme.Body).Height });
            stack.Note((l.Ok switch { true => "Good: ", false => "Problem: ", _ => "Can't tell: " }) + l.Note, l.Ok switch { true => Theme.Success, false => Theme.Failure, _ => Theme.Warning });
        }
    }

    private void Question(Stack stack, Active a, FlowQuestion q)
    {
        if (q.Note.Length > 0) stack.Note(q.Note, Theme.Text);
        stack.Label("If you say yes");
        foreach (var n in q.Next.DefaultIfEmpty("The flow goes on. Nothing is sent yet.")) stack.Note(n, Theme.Text);
        if (q.Careful != null) stack.Note(q.Careful, Theme.Warning);
        if (q.Files.Count > 0) FileRows(stack, "Files", q.Files);
        var yes = Ui.Button("Yes, go on", primary: true, width: 120, icon: Glyph.Check);
        var no = Ui.Button("No", width: 70);
        void Say(bool answer)
        {
            var t = a.Answer;
            (a.Question, a.Answer) = (null, null);
            t?.TrySetResult(answer);
            WaitingChanged?.Invoke(this, EventArgs.Empty);
            FillSide();
        }
        yes.Click += (_, _) => Say(true);
        no.Click += (_, _) => Say(false);
        stack.Add(Wrap(yes, no), 6);
    }

    // ---- running ---------------------------------------------------------------------------------------

    private Task<bool> AskAsync(FlowRun run, FlowQuestion q, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        /* A window that is gone can't answer: that is a no. */
        if (IsDisposed || !IsHandleCreated) return Task.FromResult(false);
        Ui.Post(this, () =>
        {
            if (!_active.TryGetValue(run.Plan.Id, out var a) || a.Stop.IsCancellationRequested) { answer.TrySetResult(false); return; }
            (a.Question, a.Answer) = (q, answer);
            if (_shown == run) _canvas.Selected = run.Steps.FindIndex(s => s.State == StepState.Running);
            FillSide();
            WaitingChanged?.Invoke(this, EventArgs.Empty);
        });
        return answer.Task;
    }

    private void Start()
    {
        if (_plan == null || Working) return;
        if (_save.Enabled) SaveNow();
        FlowRun run;
        try { run = _runner.NewRun(_plan, _plan.NeedsVersion ? _version.Text : ""); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Problem(ex.Message);
            return;
        }
        GoOn(run);
    }

    /// <summary>The first problem, on the step it belongs to.</summary>
    private void Problem(string text)
    {
        var first = text.Split('\n')[0];
        Status(first, bad: true);
        if (_plan != null && _shown == null && first.IndexOf('.', StringComparison.Ordinal) is var dot and > 0 && int.TryParse(first[..dot], out var n) && n <= _plan.Steps.Count) _canvas.Selected = n - 1;
    }

    private async void GoOn(FlowRun run)
    {
        if (_active.ContainsKey(run.Plan.Id) || _busy) return;
        _due.RemoveAll(d => d.Run == run.Id);
        var a = new Active { Run = run };
        _active[run.Plan.Id] = a;
        _shown = run;
        _canvas.Show(null, run, Math.Max(0, run.Steps.FindIndex(s => s.State is not (StepState.Done or StepState.Skipped))));
        LoadRuns();
        Buttons();
        FillSide(force: true);
        Status("");
        _tick.Start();
        try
        {
            await Task.Run(async () =>
            {
                try { await _runner.RunAsync(run, () => Interlocked.Exchange(ref a.Dirty, 1), a.Stop.Token).ConfigureAwait(false); }
                finally { InHistory(run); }
            });
        }
        /* Started from a button: whatever goes wrong is said here and never closes the app. */
        catch (Exception ex) { if (!IsDisposed) Status(DeliveryCoordinator.Describe(ex), bad: true); }
        _active.Remove(run.Plan.Id);
        a.Stop.Dispose();
        try { foreach (var (from, to) in a.Renamed) if (run.ServerRenamed(from, to)) _store.SaveRun(run); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { if (!IsDisposed) Status(ex.Message, bad: true); }
        if (IsDisposed) return;
        if (_active.Count == 0) _tick.Stop();
        Remember(run);
        WaitingChanged?.Invoke(this, EventArgs.Empty);
        if (_plan?.Id != run.Plan.Id) return;
        _canvas.Changed();
        _canvas.Selected = run.Failed ? run.Steps.FindIndex(s => s.State == StepState.Failed) : run.Steps.Count - 1;
        LoadRuns();
        Buttons();
        FillSide(force: true);
        Status(run.Done ? "Done." : run.Steps.FirstOrDefault(s => s.State == StepState.Failed)?.Note ?? _status.Text, bad: !run.Done);
    }

    /// <summary>History says where it delivered too. A History that can't be written never fails the run: the run's own record has it all.</summary>
    private void InHistory(FlowRun run) =>
        EngineLog.Guard("recording a flow in History", () => FlowHistory.Write(run, _store.FilesOf(run), _manager.History, _manager.Destination));

    private void Tick()
    {
        if (_plan == null || !_active.TryGetValue(_plan.Id, out var a) || _shown != a.Run || Interlocked.Exchange(ref a.Dirty, 0) == 0) return;
        _canvas.Changed();
        /* The panel follows the step at work, unless you picked another one to read. */
        var at = a.Run.Steps.FindIndex(s => s.State == StepState.Running);
        if (at > 0 && _canvas.Selected == at - 1) _canvas.Selected = at;
        FillSide();
    }

    /// <summary>One thing at a time that talks to servers outside a run: trying, checking, rolling back.</summary>
    private async Task BusyAsync(Func<Action<string>, Task> work)
    {
        if (_busy) return;
        _busy = true;
        Buttons();
        try { await Task.Run(() => work(t => Ui.Post(this, () => Status(t)))); }
        catch (Exception ex) { if (!IsDisposed) Status(DeliveryCoordinator.Describe(ex), bad: true); }
        finally
        {
            _busy = false;
            if (!IsDisposed) Buttons();
        }
    }

    private void ShowLines(string title, IReadOnlyList<HealthLine> lines)
    {
        _sideFor = "lines";
        var old = _side.Controls.Cast<Control>().ToList();
        _side.Controls.Clear();
        foreach (var c in old) c.Dispose();
        Lines(new Stack(_side), title, lines);
        var bad = lines.Count(l => l.Ok == false);
        Status(bad > 0 ? $"{bad} problem{(bad == 1 ? "" : "s")}." : "No problems found.", bad > 0);
    }

    private async Task TryAsync()
    {
        if (_plan == null) return;
        var (plan, version) = (_plan.Copy(), _version.Text.Trim());
        List<HealthLine>? lines = null;
        await BusyAsync(async say => lines = await _runner.TryAsync(plan, version, say, CancellationToken.None));
        if (!IsDisposed && lines != null) ShowLines("Before you run it", lines);
    }

    private async Task LookAsync()
    {
        if (_shown is not { } run) return;
        HealthCheck? check = null;
        await BusyAsync(async say => check = await _runner.LookAgainAsync(run, true, say, CancellationToken.None));
        if (IsDisposed || check == null) return;
        LoadRuns();
        ShowLines("Now", check.Lines);
        if (check.Lines.Count == 0) Status("This flow delivered nothing that can be checked.");
    }

    private async Task UndoAsync()
    {
        if (_shown is not { } run) return;
        var servers = run.Steps.SelectMany(s => s.Deliveries).Where(d => d.CanRollBack).Select(d => d.Server).Distinct().ToList();
        if (run.Steps.Any(s => s.OnGitHub)) servers.Add("GitHub (the release becomes a draft)");
        if (MessageBox.Show(this, $"Put back what was there before this run?\n\n{string.Join("\n", servers.Select(s => "• " + s))}\n\nA file somebody changed since is left alone.", "Roll back",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        List<HealthLine>? lines = null;
        /* The question was open for a while: another look may have started meanwhile. */
        if (_busy || _undoing != null) return;
        using var stop = new CancellationTokenSource();
        _undoing = stop;
        try
        {
            await BusyAsync(async say =>
            {
                try { lines = await _runner.RollBackAsync(run, say, stop.Token); }
                finally { InHistory(run); }
            });
        }
        finally { _undoing = null; }
        if (IsDisposed || lines == null) return;
        Remember(run);
        LoadRuns();
        _canvas.Changed();
        ShowLines(run.Steps.Any(s => s.IsUndone) ? run.Summary : "Not rolled back", lines);
        Buttons();
    }

    private void SavePassport()
    {
        if (_shown is not { } run) return;
        using var save = new SaveFileDialog
        {
            FileName = string.Concat($"{run.Plan.Name} {run.Tag}".Trim().Split(Path.GetInvalidFileNameChars())) + ".passport",
            Filter = "Readable page, signed (*.html)|*.html|Signed data only (*.json)|*.json",
        };
        if (save.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var signed = Receipts.SignPayload(FlowReport.Json(run), SigningKey.Get());
            var html = save.FilterIndex == 1;
            File.WriteAllText(save.FileName, html ? FlowReport.Html(run, signed) : signed);
            if (html) Shell.Open(save.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { Status("Couldn't save: " + ex.Message, bad: true); }
    }

    /// <summary>The later looks at finished runs: public addresses only, so nothing ever asks for a password by itself.</summary>
    private async Task RecheckAsync()
    {
        if (_busy || _rechecking || _active.Count > 0) return;
        _rechecking = true;
        /* By a timer, while nobody asked: a full disk or a file in use is tried again next time, without a message. */
        try
        {
            /* From before the last restart: read once, off the window's thread. */
            if (!_dueRead)
            {
                _dueRead = true;
                foreach (var w in await Task.Run(() => _store.Runs().Where(r => r.RecheckAt.Count > 0).Select(r => (r.Id, r.Plan.Id, r.RecheckAt.Min())).ToList()))
                    if (_due.All(d => d.Run != w.Item1)) _due.Add(w);
            }
            var now = DateTime.Now;
            var at = _due.FindIndex(d => d.At <= now);
            if (at < 0) return;
            var (id, planId, _) = _due[at];
            _due.RemoveAt(at);
            /* The run as it is on disk now: it may have run again or been rolled back since. */
            var run = await Task.Run(async () =>
            {
                if (_store.Run(id) is not { RecheckAt.Count: > 0, Done: true } r) return null;
                /* A newer release of the same flow has taken its place: the old one is meant to be different now. */
                if (_store.Runs(planId, most: 20).Any(o => o.Done && o.Started > r.Started)) return null;
                await _runner.LookAgainAsync(r, false, _ => { }, CancellationToken.None).ConfigureAwait(false);
                return r;
            });
            if (run == null || IsDisposed) return;
            Remember(run);
            if (_shown?.Id == run.Id && _shown != run) lock (_shown) _shown.Health = run.Health.ToList();
            if (_plan?.Id == planId) LoadRuns();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        finally { _rechecking = false; }
    }

    /// <summary>Notes when to look at it next. Only the time is kept, never the run: another copy of it may be the newer one.</summary>
    private void Remember(FlowRun run)
    {
        _due.RemoveAll(d => d.Run == run.Id);
        lock (run) if (run.RecheckAt.Where(t => t > DateTime.Now).DefaultIfEmpty().Min() is var next && next != default) _due.Add((run.Id, run.Plan.Id, next));
    }
}
