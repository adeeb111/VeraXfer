using System.Drawing;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Download;

namespace Veraxfer.App;

/// <summary>
/// A site asked for a sign-in. User name and password (kept only if you tick Remember), or your
/// Windows sign-in when the site accepts it. Either way it is used for that site only.
/// </summary>
internal sealed class WebSignInDialog : Form
{
    private readonly TextField _user = new() { Width = 300 };
    private readonly TextField _password = new() { Width = 300, UseSystemPasswordChar = true };
    private readonly CheckBox _remember = new() { Text = "Remember on this PC (encrypted for your Windows account)", AutoSize = true };

    public bool UseWindows { get; private set; }
    public string User => _user.Text;
    private string _typed = "";
    public string Password => _typed;
    public bool Remember => _remember.Checked;

    public WebSignInDialog(SignInRequiredException challenge)
    {
        Text = "Sign in · " + challenge.Origin.Host;
        Font = Theme.Body;
        BackColor = Theme.Surface;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        Ui.SizeTo(this, 500, 300);
        Theme.ApplyChrome(this, Theme.Surface);

        var stack = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(22, 18, 22, 0), BackColor = Theme.Surface };
        stack.Controls.Add(new Label
        {
            AutoSize = true, MaximumSize = new Size(LogicalToDeviceUnits(410), 0), Font = Theme.BodyStrong, ForeColor = challenge.Rejected ? Theme.Failure : Theme.Text,
            Text = challenge.Rejected ? $"{challenge.Origin.Host} refused that sign-in. Try again."
                : $"{challenge.Origin.Host} asks you to sign in{(challenge.Realm != null ? $" ({challenge.Realm})" : "")}.",
        });
        var ok = Ui.Button("Sign in", primary: true, width: 100);
        if (challenge.OnlyUnencryptedPassword)
        {
            /* The password would cross the network readable: refuse, and say why. */
            stack.Controls.Add(Ui.Note("This site only takes a password over an unencrypted (http) connection, where anyone on the way could read it. VeraXfer won't send it. Use the https address if the site has one."));
            ok.Enabled = false;
        }
        else
        {
            stack.Controls.Add(new Label { Text = "User name", AutoSize = true, ForeColor = Theme.Muted, Padding = new Padding(0, 10, 0, 0) });
            stack.Controls.Add(new RoundedInput(_user) { Width = 328 });
            stack.Controls.Add(new Label { Text = "Password", AutoSize = true, ForeColor = Theme.Muted, Padding = new Padding(0, 6, 0, 0) });
            stack.Controls.Add(new RoundedInput(_password) { Width = 328 });
            stack.Controls.Add(_remember);
            stack.Controls.Add(Ui.Note($"Sent only to {challenge.Origin.GetLeftPart(UriPartial.Authority)}, never to other sites or mirrors."));
        }

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 54, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(16, 10, 16, 10), BackColor = Theme.Background };
        bottom.FitsButtons();
        var cancel = Ui.Button("Cancel", width: 90);
        cancel.DialogResult = DialogResult.Cancel;
        ok.Click += (_, _) => { if (_user.Text.Length > 0) DialogResult = DialogResult.OK; };
        bottom.Controls.AddRange(new Control[] { cancel, ok });
        if (challenge.OffersWindowsSignIn)
        {
            var windows = Ui.Button("Use my Windows sign-in", width: 190, icon: Glyph.Lock);
            Ui.Tip(windows, "Your work account signs in for you; your password itself is never sent. VeraXfer remembers that this site may use it.");
            windows.Click += (_, _) => { UseWindows = true; DialogResult = DialogResult.OK; };
            bottom.Controls.Add(windows);
        }
        AcceptButton = ok;
        CancelButton = cancel;
        Controls.Add(stack);
        Controls.Add(bottom);
        Shown += (_, _) => _user.Focus();
        /* Kept as the dialog closes (before ShowDialog returns), then the box is emptied. */
        FormClosing += (_, _) => { _typed = DialogResult == DialogResult.OK ? _password.Text : ""; _password.Clear(); };
    }
}
