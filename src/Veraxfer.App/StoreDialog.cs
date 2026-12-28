using System.Diagnostics;
using System.Drawing;
using System.Text;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>
/// Microsoft Store apps and winget packages, fetched by Windows' own package manager. For Store apps
/// winget shows Microsoft's sign-in window itself (a work or school account is required); VeraXfer
/// never sees that password. The files then get a SHA-256, a History entry and can be delivered.
/// </summary>
internal sealed class StoreDialog : FormDialog
{
    private readonly JobManager _manager;
    private readonly TextBox _what, _folder;
    private readonly CheckBox _license;
    private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Height = 150, Width = 410, Font = Theme.Small, BorderStyle = BorderStyle.FixedSingle };
    private Process? _running;
    public List<string> Files { get; } = new();

    public StoreDialog(JobManager manager) : base("Get from Microsoft Store or winget", 620, 470)
    {
        _manager = manager;
        Ok.Text = "Get";
        _what = Field("Store link or ID", new TextField { PlaceholderText = "apps.microsoft.com/detail/9N…  or  7zip.7zip", Width = 410 });
        _folder = FolderField("Save to", manager.Settings.DefaultFolder);
        _license = Field("", new CheckBox { AutoSize = true, Text = "Also get the offline licence (needs an admin role in your organisation)" });
        Field("", Ui.Note("Store apps need a work or school account: Windows shows Microsoft's own sign-in. A personal Microsoft account can't download Store apps this way."));
        Field("Progress", _log);
        FormClosing += (_, e) =>
        {
            /* Closing stops winget. */
            try { if (_running is { HasExited: false } p) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        };
    }

    private static string WingetPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");

    protected override bool Validate(out string message)
    {
        message = "";
        if (_running != null) { message = "Still working…"; return false; }
        if (!StorePackages.TryParse(_what.Text, out var id, out var fromStore))
        {
            message = "Paste a Microsoft Store link or product ID (9N…), or a winget ID like 7zip.7zip.";
            return false;
        }
        if (!Directory.Exists(_folder.Text.Trim())) { message = "That folder does not exist."; return false; }
        if (!File.Exists(WingetPath)) { message = "winget (Windows Package Manager, part of App Installer) isn't on this PC."; return false; }
        _ = RunAsync(id, fromStore, _folder.Text.Trim(), _license.Checked);
        /* The dialog stays open while winget works; it closes itself when the files are in. */
        return false;
    }

    /// <summary>
    /// Empties the fresh temporary folder VeraXfer made for winget, file by file, then removes the
    /// empty folders. No recursive delete anywhere in VeraXfer (a test enforces it).
    /// </summary>
    private static void CleanUp(string work)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(work, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
                File.Delete(f);
            foreach (var d in Directory.EnumerateDirectories(work, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
                Directory.Delete(d);
            Directory.Delete(work);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task RunAsync(string id, bool fromStore, string folder, bool withLicense)
    {
        Ok.Enabled = false;
        var work = Directory.CreateTempSubdirectory("vxwinget").FullName;
        var started = DateTime.Now;
        try
        {
            var psi = new ProcessStartInfo(WingetPath) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
            foreach (var a in StorePackages.DownloadArguments(id, fromStore, work, withLicense)) psi.ArgumentList.Add(a);
            _running = Process.Start(psi)!;
            void Show(string? line)
            {
                if (string.IsNullOrWhiteSpace(line) || IsDisposed) return;
                /* winget draws progress bars with \r; only the last state of a line is kept. */
                var text = line.Split('\r').Last().Trim();
                if (text.Length > 0) Ui.Post(this, () => { if (!IsDisposed) _log.AppendText(text + Environment.NewLine); });
            }
            _running.OutputDataReceived += (_, e) => Show(e.Data);
            _running.ErrorDataReceived += (_, e) => Show(e.Data);
            _running.BeginOutputReadLine();
            _running.BeginErrorReadLine();
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(60));
            await _running.WaitForExitAsync(limit.Token);
            if (_running.ExitCode != 0)
            {
                Error.Text = $"winget stopped (code {_running.ExitCode:X}). See the progress box.";
                return;
            }
            var source = fromStore ? $"Microsoft Store:{id}" : $"winget:{id}";
            foreach (var file in Directory.EnumerateFiles(work, "*", SearchOption.AllDirectories).Take(200))
            {
                var target = Path.Combine(folder, Path.GetFileName(file));
                for (var n = 1; File.Exists(target); n++)
                    target = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(file)} ({n}){Path.GetExtension(file)}");
                File.Move(file, target);
                var sha = (await Engine.Verify.HashVerifier.VerifyAsync(target, null, CancellationToken.None)).ActualSha256 ?? "";
                /* Reads the file's code signature, which can take seconds: off the window's thread. */
                await Task.Run(() => _manager.RecordExternal(source, target, sha,
                    fromStore ? "Downloaded by Windows Package Manager from the Microsoft Store; SHA-256 calculated here."
                              : "Downloaded by Windows Package Manager, which checks installers against its catalogue's SHA-256; SHA-256 calculated here.",
                    started));
                Files.Add(target);
            }
            if (!IsDisposed) DialogResult = DialogResult.OK;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            if (!IsDisposed) Error.Text = ex is OperationCanceledException ? "winget took over an hour and was stopped." : "Couldn't finish: " + ex.Message;
        }
        finally
        {
            _running?.Dispose();
            _running = null;
            if (!IsDisposed) Ok.Enabled = true;
            CleanUp(work);
        }
    }
}
