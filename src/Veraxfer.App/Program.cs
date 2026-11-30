using System.IO.Pipes;
using System.Text;
using Veraxfer.Engine.Store;

// Native Windows calls load their DLLs from System32 only: a DLL dropped next to VeraXfer.exe is never used (CA5392).
[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]

namespace Veraxfer.App;

internal static class Program
{
    public const string PipeName = "VeraXfer.Handoff.v1";
    private const string MutexName = "Local\\VeraXfer.SingleInstance";

    [STAThread]
    private static int Main(string[] args)
    {
        // Chrome/Edge start the native host with the caller origin as the first argument.
        if (args.Length > 0 && args[0].StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
            return NativeHost.Run(args[0]);

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Crash(e.Exception, fatal: false);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Crash(e.ExceptionObject as Exception, fatal: true);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log(e.Exception); e.SetObserved(); };

        using var mutex = new Mutex(true, MutexName, out var first);
        var url = args.FirstOrDefault(a => a.StartsWith("http", StringComparison.OrdinalIgnoreCase));
        if (!first)
        {
            // Already running: hand over the URL (or just bring it forward) and exit.
            TrySend(url != null ? $"url\n{url}" : "show");
            return 0;
        }

        ApplicationConfiguration.Initialize();
        var form = new MainForm();
        if (url != null) form.QueueUrl(url, null, null, null);
        Application.Run(form);
        return 0;
    }

    public static bool TrySend(string message, int timeoutMs = 1500)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            pipe.Connect(timeoutMs);
            var bytes = Encoding.UTF8.GetBytes(message);
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException) { return false; }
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
