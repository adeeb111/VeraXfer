using Veraxfer.App.Controls;
using Veraxfer.Engine.Agents;

namespace Veraxfer.App.Ask;

/// <summary>
/// Ask on the phone: the Telegram bot's token, kept by VeraXfer like a password. The page is only told whether one is set.
/// </summary>
internal sealed class PhoneDialog : FormDialog
{
    private readonly PhoneWire _wire;
    private readonly TextBox _token;
    private readonly CheckBox _remember;

    /// <summary>The token was kept or forgotten.</summary>
    public bool Changed { get; private set; }

    public PhoneDialog(PhoneWire wire) : base("Ask from your phone", 600, 440)
    {
        _wire = wire;
        var intro = new Label
        {
            Text = "Ask can answer you on Telegram, through a bot you make and own: message @BotFather, send /newbot, and paste the token it gives you here.\n\n" +
                   "From the phone, Ask only looks: it can say what is downloading or why, never start, stop or change anything. " +
                   "What you write and its answers pass through Telegram's servers. It answers while Ask's window is open, and only the phone you pair.",
            AutoSize = true, MaximumSize = new Size(FieldWidth + LabelWidth, 0), ForeColor = Theme.Muted, BackColor = Theme.Surface, Margin = new Padding(0, 0, 0, 12),
        };
        Grid.Controls.Add(intro);
        Grid.SetColumnSpan(intro, 2);
        _token = Field("Bot token", new TextField
        {
            Width = 400, UseSystemPasswordChar = true,
            PlaceholderText = wire.Set ? "Kept. Paste a new one to change it" : "Paste the token from @BotFather",
        });
        _token.AccessibleName = "Telegram bot token";
        _remember = Field("", new CheckBox
        {
            Text = "Remember on this PC (encrypted for your Windows account)", Checked = wire.Saved, AutoSize = true, BackColor = Theme.Surface,
        });
        var forget = Ui.Button("Turn off and forget the token", width: 260);
        forget.Margin = new Padding(0, 6, 0, 4);
        forget.Enabled = wire.Set;
        Field("", forget);
        forget.Click += (_, _) =>
        {
            _wire.SetToken("");
            Changed = true;
            DialogResult = DialogResult.OK;
            Close();
        };
    }

    protected override bool Validate(out string message)
    {
        message = "";
        if (_token.Text.Trim().Length == 0)
        {
            /* the same token, kept or let go from this PC as the box now says */
            if (_wire.Set && _remember.Checked != _wire.Saved) { _wire.Remember(_remember.Checked); Changed = true; }
            return true;
        }
        var why = _wire.SetToken(_token.Text, _remember.Checked);
        if (why != null) { message = why; return false; }
        Changed = true;
        return true;
    }
}
