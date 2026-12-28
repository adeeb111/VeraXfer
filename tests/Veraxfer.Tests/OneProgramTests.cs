using Veraxfer.Cli;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>VeraXfer.exe is the one program: which first words run as a command in the terminal, and which open the window.</summary>
public class OneProgramTests
{
    [Theory]
    [InlineData("get")]
    [InlineData("queue")]
    [InlineData("deliver")]
    [InlineData("status")]
    [InlineData("sums")]
    [InlineData("web")]
    [InlineData("verify-receipt")]
    [InlineData("--help")]
    [InlineData("--version")]
    [InlineData("QUEUE")]
    public void Commands_run_in_the_terminal(string first) => Assert.True(CommandLine.Handles(first));

    [Fact]
    public async Task A_mistyped_command_is_an_error()
    {
        Assert.True(CommandLine.Handles("gte"));
        Assert.Equal(2, await CommandLine.RunAsync(new[] { "gte", "https://example.com/a.bin" }));
    }

    [Theory]
    [InlineData("https://example.com/a.zip")]
    [InlineData("veraxfer://links")]
    [InlineData("chrome-extension://abc/")]
    [InlineData("--mcp")]
    [InlineData("--remote")]
    [InlineData("C:\\Users\\me\\a.zip")]
    public void Links_and_the_other_modes_are_not_commands(string first) => Assert.False(CommandLine.Handles(first));

    [Fact]
    public void Remote_control_code_still_cannot_reach_the_engine()
    {
        var used = typeof(Veraxfer.Remote.RemoteMain).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToList();
        Assert.DoesNotContain("Veraxfer.Engine", used);
        Assert.DoesNotContain("Veraxfer.Delivery", used);
    }
}
