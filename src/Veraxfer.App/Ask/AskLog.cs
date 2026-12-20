using Veraxfer.Engine.Store;

namespace Veraxfer.App.Ask;

/// <summary>Ask's own log (ask.log in VeraXfer's data folder): what the window did, never what was typed. Kept small.</summary>
internal static class AskLog
{
    private static readonly object Gate = new();
    public const long MaxBytes = 256 * 1024;

    public static void Write(string line)
    {
        try
        {
            lock (Gate)
            {
                var path = Path.Combine(AppPaths.Root, "ask.log");
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes) File.Move(path, path + ".old", overwrite: true);
                File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}\r\n");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
