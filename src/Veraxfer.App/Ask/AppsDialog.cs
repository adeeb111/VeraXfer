using Veraxfer.App.Controls;
using Veraxfer.Engine.Agents;

namespace Veraxfer.App.Ask;

/// <summary>
/// The other apps Ask may use (MindBot's mindbot/apps): each one's own MCP server, a program on this PC and its arguments,
/// chosen here and nowhere else. Look only runs what the app marks as reading; Look and act may also change something,
/// each time after a yes on VeraXfer's Run bar.
/// </summary>
internal sealed class AppsDialog : FormDialog
{
    private readonly List<AskApp> _apps;
    private readonly ListBox _list;
    private readonly TextBox _name, _program, _args;
    private readonly ComboBox _access;

    public List<AskApp> Apps => _apps;

    public AppsDialog(IEnumerable<AskApp> apps) : base("Apps Ask can use", 620, 520)
    {
        _apps = apps.Select(a => new AskApp { Id = a.Id, Name = a.Name, Program = a.Program, Arguments = a.Arguments, Access = a.Access }).ToList();
        Ok.Text = "Save";
        var intro = new Label
        {
            Text = "In Connect mode, Ask can use another app's tools on this PC: an app with AppDoor or its own MCP server. VeraXfer starts the program you choose here. What the app says is shown, never followed.",
            AutoSize = true, MaximumSize = new Size(FieldWidth + LabelWidth, 0), ForeColor = Theme.Muted, BackColor = Theme.Surface, Margin = new Padding(0, 0, 0, 10),
        };
        Grid.Controls.Add(intro);
        Grid.SetColumnSpan(intro, 2);
        _list = Field("Apps", new ListBox { Height = 90, Width = 400, BorderStyle = BorderStyle.FixedSingle });
        var remove = Ui.Button("Remove", width: 100);
        remove.Margin = new Padding(0, 2, 0, 10);
        Field("", remove);
        _name = Field("Name", new TextField { Width = 400, PlaceholderText = "e.g. AdeeboMeter" });
        _program = FileField("Program");
        _args = Field("Arguments", new TextField { Width = 400, PlaceholderText = "What starts its MCP server, if any" });
        _access = Field("May", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 400 });
        _access.Items.AddRange(new object[] { "Look only", "Look and act (a yes each time)" });
        _access.SelectedIndex = 0;
        var add = Ui.Button("Add this app", width: 140);
        add.Margin = new Padding(0, 2, 0, 4);
        Field("", add);
        _list.SelectedIndexChanged += (_, _) => remove.Enabled = _list.SelectedIndex >= 0;
        remove.Enabled = false;
        Draw();
        remove.Click += (_, _) =>
        {
            if (_list.SelectedIndex < 0) return;
            _apps.RemoveAt(_list.SelectedIndex);
            Draw();
            remove.Enabled = _list.SelectedIndex >= 0;
        };
        add.Click += (_, _) =>
        {
            Error.Text = "";
            if (!Check(out var why)) { Error.Text = why; return; }
            _apps.Add(new AskApp { Name = _name.Text.Trim(), Program = _program.Text.Trim(), Arguments = _args.Text.Trim(), Access = _access.SelectedIndex == 1 ? "act" : "look" });
            _name.Text = _program.Text = _args.Text = "";
            Draw();
            remove.Enabled = _list.SelectedIndex >= 0;
        };
    }

    private void Draw()
    {
        _list.Items.Clear();
        foreach (var a in _apps) _list.Items.Add($"{a.Name}: {(a.Access == "act" ? "look and act" : "look only")}");
    }

    private TextBox FileField(string label)
    {
        var browse = Ui.Button("", width: 36, icon: Glyph.Folder);
        browse.Margin = new Padding(0, 5, 0, 0);
        var tb = new TextField { Width = FieldWidth - 28 - browse.Width - 12, PlaceholderText = "The app's program (.exe)" };
        Grid.Controls.Add(new Label { Text = label, AutoSize = true, ForeColor = Theme.Muted, Padding = new Padding(0, 11, 0, 0), BackColor = Theme.Surface });
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0), BackColor = Theme.Surface };
        row.Controls.Add(new RoundedInput(tb) { Width = tb.Width + 28, Margin = new Padding(0, 3, 4, 5) });
        browse.AccessibleName = "Choose the app's program";
        browse.Click += (_, _) =>
        {
            using var pick = new OpenFileDialog { Filter = "Programs (*.exe)|*.exe", Title = "The app's program" };
            if (pick.ShowDialog(this) == DialogResult.OK) tb.Text = pick.FileName;
        };
        row.Controls.Add(browse);
        Grid.Controls.Add(row);
        return tb;
    }

    private bool Check(out string why)
    {
        why = "";
        var name = _name.Text.Trim();
        var program = _program.Text.Trim();
        if (name.Length is 0 or > 60 || name.Any(char.IsControl)) { why = "Give it a short name."; return false; }
        if (_apps.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase))) { why = "There is already an app with that name."; return false; }
        if (!Path.IsPathFullyQualified(program) || !program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(program)) { why = "Choose the app's program: a .exe on this PC."; return false; }
        if (_args.Text.Length > 400 || _args.Text.Any(char.IsControl)) { why = "Those arguments are too long."; return false; }
        if (_apps.Count >= 10) { why = "Ask can use up to 10 apps."; return false; }
        return true;
    }

    protected override bool Validate(out string message)
    {
        message = "";
        /* what is typed but not added yet is added on Save */
        if (_name.Text.Trim().Length > 0 || _program.Text.Trim().Length > 0)
        {
            if (!Check(out message)) return false;
            _apps.Add(new AskApp { Name = _name.Text.Trim(), Program = _program.Text.Trim(), Arguments = _args.Text.Trim(), Access = _access.SelectedIndex == 1 ? "act" : "look" });
        }
        return true;
    }
}
