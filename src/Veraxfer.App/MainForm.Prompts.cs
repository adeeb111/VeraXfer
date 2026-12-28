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
        return OnWindow(Ask, null);
    }

    private string? AskSecret(string key, string prompt)
    {
        string? Ask()
        {
            using var dlg = new SecretPrompt(prompt);
            return dlg.ShowDialog(this) == DialogResult.OK ? dlg.Secret : null;
        }
        return OnWindow(Ask, null);
    }

    /// <summary>Set as the window closes: a transfer waiting for an answer gets "no answer" instead of holding the close up.</summary>
    private readonly ManualResetEventSlim _windowGone = new();

    /// <summary>
    /// Asks on the window's thread and waits for the answer, or gives <paramref name="none"/> when the window is gone
    /// or goes while waiting. Never throws for a closed window and never keeps the app from closing.
    /// </summary>
    private T OnWindow<T>(Func<T> ask, T none)
    {
        if (IsDisposed || Disposing || !IsHandleCreated || _windowGone.IsSet) return none;
        if (!InvokeRequired) return ask();
        try
        {
            var pending = BeginInvoke(ask);
            WaitHandle.WaitAny(new[] { pending.AsyncWaitHandle, _windowGone.WaitHandle });
            return pending.IsCompleted ? (T)EndInvoke(pending)! : none;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { return none; }
    }

    // ---- host keys ---------------------------------------------------------------------

    private bool ApproveHost(string host, string fingerprint)
    {
        bool Ask() => MessageBox.Show(this,
            $"First connection to {host}.\n\nServer key fingerprint:\n{fingerprint}\n\nTrust this server? If you are not sure, check the fingerprint with the server's administrator.",
            /* No is the default: Enter pressed without reading never trusts an unknown server. */
            "VeraXfer — new server key", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        return OnWindow(Ask, false);
    }

}
