namespace Veraxfer.Engine.Store;

/// <summary>
/// The lock the open VeraXfer holds, one per Windows session. A VeraXfer run as administrator makes one that an ordinary
/// program may not open: Windows then says "access denied", which means it is there, not that something went wrong.
/// </summary>
public static class SingleInstance
{
    /// <summary>One for each Windows session. On Linux a "session" is a terminal, so there it is one for each user.</summary>
    public static readonly string Name = OperatingSystem.IsWindows() ? "Local\\VeraXfer.SingleInstance" : "Global\\VeraXfer.SingleInstance." + Environment.UserName;

    /// <summary>Whether a VeraXfer window runs in this Windows session, also one this program may not talk to.</summary>
    public static bool IsHeld(string? name = null)
    {
        name ??= Name;
        try
        {
            if (!Mutex.TryOpenExisting(name, out var m)) return false;
            m.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }
    }

    /// <summary>Takes the lock. Null: another VeraXfer has it; <paramref name="outOfReach"/> says that one runs with more rights than this program.</summary>
    public static Mutex? Take(out bool outOfReach, string? name = null)
    {
        name ??= Name;
        outOfReach = false;
        try
        {
            var m = new Mutex(true, name, out var first);
            if (first) return m;
            m.Dispose();
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            outOfReach = true;
            return null;
        }
    }
}
