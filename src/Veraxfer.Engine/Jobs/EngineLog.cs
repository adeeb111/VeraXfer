namespace Veraxfer.Engine.Jobs;

/// <summary>
/// Where the engine notes a failure it has to swallow: on a timer thread or in a listener, anything thrown would end
/// the app. Kept in memory (the newest 50) and passed to any trace listener.
/// </summary>
public static class EngineLog
{
    private static readonly Queue<string> Recent = new();

    /// <summary>The newest swallowed failures, oldest first.</summary>
    public static IReadOnlyList<string> Errors
    {
        get { lock (Recent) return Recent.ToList(); }
    }

    public static void Error(string where, Exception ex)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {where}: {ex.GetType().Name}: {ex.Message}";
        lock (Recent)
        {
            Recent.Enqueue(line);
            while (Recent.Count > 50) Recent.Dequeue();
        }
        System.Diagnostics.Trace.TraceError(line);
    }

    /// <summary>Runs it; whatever it throws is logged, never passed on.</summary>
    public static void Guard(string where, Action body)
    {
        try { body(); }
        catch (Exception ex) { Error(where, ex); }
    }
}
