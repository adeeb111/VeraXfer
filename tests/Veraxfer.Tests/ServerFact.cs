using Xunit;

namespace Veraxfer.Tests;

/// <summary>
/// A test that needs a real server: reported as skipped (not passed) when the variable naming that server isn't
/// set, so a run without servers never looks like it proved something it didn't.
/// </summary>
public sealed class ServerFactAttribute : FactAttribute
{
    public ServerFactAttribute(string variable)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable))) Skip = $"Needs a test server ({variable} isn't set).";
    }
}

/// <summary>The same for a test with several cases.</summary>
public sealed class ServerTheoryAttribute : TheoryAttribute
{
    public ServerTheoryAttribute(string variable)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable))) Skip = $"Needs a test server ({variable} isn't set).";
    }
}

/// <summary>
/// A test of something only Windows does (what a busy pipe answers, names that ignore case). Elsewhere it is reported as
/// skipped, not passed; the Windows job of quick-check runs it on every push.
/// </summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Only Windows does this.";
    }
}
