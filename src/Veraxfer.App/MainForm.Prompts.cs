using System.Drawing;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Veraxfer.App.Controls;
using Veraxfer.Delivery;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
namespace Veraxfer.App;

/// <summary>Questions the transfers ask the person: passwords, the master password, new host keys.</summary>
internal sealed partial class MainForm
{
    // ---- secrets -----------------------------------------------------------------------

    /// <summary>Asked on the UI thread when a transfer needs a password nobody saved. Kept in memory for this session only.</summary>
    private readonly DpapiSecretStore _store;

    private string? AskMasterPassword()
    {
        string? Ask()
        {
            using var dlg = new SecretPrompt("Master password", "Unlock saved passwords",
                "Unlocks your saved passwords until 15 minutes unused, sleep or Lock.", "Unlock");
            return dlg.ShowDialog(this) == DialogResult.OK ? dlg.Secret : null;
        }
        if (IsDisposed) return null;
        return InvokeRequired ? (string?)Invoke(new Func<string?>(Ask)) : Ask();
    }

    private string? AskSecret(string key, string prompt)
    {
        string? Ask()
        {
            using var dlg = new SecretPrompt(prompt);
            return dlg.ShowDialog(this) == DialogResult.OK ? dlg.Secret : null;
        }
        if (IsDisposed) return null;
        return InvokeRequired ? (string?)Invoke(new Func<string?>(Ask)) : Ask();
    }

    // ---- host keys ---------------------------------------------------------------------

    private bool ApproveHost(string host, string fingerprint)
    {
        bool Ask() => MessageBox.Show(this,
            $"First connection to {host}.\n\nServer key fingerprint:\n{fingerprint}\n\nTrust this server? If you are not sure, check the fingerprint with the server's administrator.",
            "VeraXfer — new server key", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        return InvokeRequired ? (bool)Invoke(new Func<bool>(Ask)) : Ask();
    }

}
