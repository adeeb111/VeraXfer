using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text;
using Veraxfer.Engine.Store;

// Native Windows calls load their DLLs from System32 only: a DLL dropped next to VeraXfer.exe is never used (CA5392).
[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]

namespace Veraxfer.App;

internal static class Program
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>Per Windows session, like the single-instance lock: a link is never handed to your VeraXfer in another session (RDP).</summary>
    public static readonly string PipeName = "VeraXfer.Handoff.v1." + (OperatingSystem.IsWindows() ? System.Diagnostics.Process.GetCurrentProcess().SessionId.ToString(System.Globalization.CultureInfo.InvariantCulture) : Environment.UserName);

    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleProcessList([Out] uint[] processes, uint count);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeConsole();

    [STAThread]
    private static int Main(string[] args)
    {
        /* Remote control: this same program in a process of its own, started by the window below (RemoteLink). */
        if (args.Length > 0 && args[0] == "--remote") return Veraxfer.Remote.RemoteMain.RunAsync(args[1..]).GetAwaiter().GetResult();
        /* A command typed in a terminal or run by a script or agent: VeraXfer get, queue, deliver and the rest. */
        if (args.Length > 0 && Veraxfer.Cli.CommandLine.Handles(args[0])) return Veraxfer.Cli.CommandLine.RunAsync(args).GetAwaiter().GetResult();
        // Chrome/Edge start the native host with the caller origin; Firefox with the manifest path and the extension ID.
        if (args.Length > 0 && (args[0].StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
                                || (args.Length > 1 && args[1] == NativeHost.FirefoxId)))
            return NativeHost.Run(args);
        /* Started by an AI app: AppDoor's helper, which passes its messages to AppDoor in the open VeraXfer. No window of its own. */
        if (args.Length > 0 && args[0] == "--mcp") return AppDoorHost.Helper();

        if (LeaveTheConsole(args)) return 0;

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Crash(e.Exception, fatal: false);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Crash(e.ExceptionObject as Exception, fatal: true);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log(e.Exception); e.SetObserved(); };

        using var mutex = SingleInstance.Take(out var outOfReach);
        /* veraxfer://links (the "Download all links" bookmark): only ever opens the list to tick from. */
        var links = args.Any(a => a.StartsWith("veraxfer:", StringComparison.OrdinalIgnoreCase));
        /* Such a link comes from a web page: an address beside it is not something the person asked for. */
        var url = links ? null : args.FirstOrDefault(a => a.StartsWith("http", StringComparison.OrdinalIgnoreCase));
        if (mutex == null)
        {
            /* Nothing can be handed to a VeraXfer that runs as administrator: said, instead of a click that does nothing. */
            if (outOfReach)
            {
                ApplicationConfiguration.Initialize();
                MessageBox.Show("VeraXfer is already open as administrator.\n\nClose that one, then open VeraXfer again." + (url != null ? $"\n\nYour link:\n{url}" : ""),
                    "VeraXfer", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 1;
            }
            // Already running: hand over the URL (or just bring it forward) and exit.
            /* The first copy may still be starting: keep trying for about 10 seconds, and say so
               if the link could not be handed over, instead of losing it silently. */
            var message = links ? "links" : url != null ? $"url\n{url}" : "show";
            /* Lets the running window come to the front (Windows only allows that when the starting program agrees). */
            if (OperatingSystem.IsWindows()) AllowSetForegroundWindow(-1);
            var sent = false;
            for (var attempt = 0; attempt < 6 && !(sent = TrySend(message, 1500)); attempt++) Thread.Sleep(250);
            if (!sent && url != null)
            {
                ApplicationConfiguration.Initialize();
                MessageBox.Show($"VeraXfer is open but didn't take this link:\n\n{url}\n\nCopy it and paste it into VeraXfer.", "VeraXfer",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 1;
            }
            return 0;
        }

        ApplicationConfiguration.Initialize();
        /* Records of uploads untouched for a month are of no more use: their staged files are long gone or stale. */
        try { Veraxfer.Engine.Delivery.StagedUploads.CleanLocalRecords(TimeSpan.FromDays(30)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var form = new MainForm();
        if (url != null) form.QueueUrl(url, null, null, null);
        if (links) form.Shown += (_, _) => form.ShowLinksFromClipboard();
        Application.Run(form);
        return 0;
    }

    /// <summary>The window never holds a console. Started from a terminal (it shares that console): start again on its own
    /// and give the terminal back at once. Given a console of its own (older Windows): let it go, so it closes.</summary>
    private static bool LeaveTheConsole(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var others = new uint[4];
        var count = GetConsoleProcessList(others, (uint)others.Length);
        if (count == 0) return false;
        if (count > 1 && Environment.ProcessPath is { } self)
        {
            try
            {
                var start = new ProcessStartInfo(self) { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory };
                foreach (var a in args) start.ArgumentList.Add(a);
                Process.Start(start)?.Dispose();
                return true;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
        FreeConsole();
        return false;
    }

    /// <summary>Whether VeraXfer's window runs in this Windows session.</summary>
    public static bool IsRunning() => SingleInstance.IsHeld();

    /// <summary>
    /// Opens VeraXfer's window from this same program, as if from the Start menu: no console, no inherited handles. An AI app
    /// or script run as administrator doesn't pass that on: Explorer starts it, with the rights you signed in with.
    /// </summary>
    public static bool OpenWindow(bool minimized)
    {
        if (Environment.ProcessPath is not { } self) return false;
        try
        {
            if (OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess)
            {
                var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                var start = new ProcessStartInfo(explorer) { UseShellExecute = false };
                start.ArgumentList.Add(self);
                Process.Start(start)?.Dispose();
                return true;
            }
            Process.Start(new ProcessStartInfo(self) { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory, WindowStyle = minimized ? ProcessWindowStyle.Minimized : ProcessWindowStyle.Normal })?.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    public static bool TrySend(string message, int timeoutMs = 1500)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, OperatingSystem.IsWindows() ? PipeOptions.None : PipeOptions.CurrentUserOnly);
            pipe.Connect(timeoutMs);
            /* The pipe name is fixed, so another program could create it first. Only hand
               the URL (and its cookies) to VeraXfer itself, started from this same file. */
            if (!IsServerThisApp(pipe)) return false;
            var bytes = Encoding.UTF8.GetBytes(message);
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>How many hand-offs the app accepts at the same time.</summary>
    public const int PipeInstances = 4;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    private static bool IsServerThisApp(NamedPipeClientStream pipe)
    {
        if (!OperatingSystem.IsWindows()) return true;
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid)) return false;
        try
        {
            using var server = Process.GetProcessById((int)pid);
            var path = server.MainModule?.FileName;
            return path != null && Environment.ProcessPath != null
                && string.Equals(Path.GetFullPath(path), Path.GetFullPath(Environment.ProcessPath),
                    StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                                   or System.ComponentModel.Win32Exception) { return false; }
    }

    public static void Log(Exception? ex)
    {
        if (ex == null) return;
        try { File.AppendAllText(AppPaths.CrashLog, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\r\n\r\n"); }
        catch (Exception) { }
    }

    private static void Crash(Exception? ex, bool fatal)
    {
        Log(ex);
        try
        {
            MessageBox.Show(
                $"VeraXfer hit a problem{(fatal ? " and has to close" : "")}:\n\n{ex?.Message}\n\nDetails were saved to:\n{AppPaths.CrashLog}",
                "VeraXfer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception) { }
    }
}
