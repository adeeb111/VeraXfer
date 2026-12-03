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
