using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Veraxfer.Engine.Store;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>The lock that keeps VeraXfer to one window, also against one that runs as administrator.</summary>
public sealed class SingleInstanceTests
{
    private readonly string _name = "Local\\VeraXfer.Test." + Guid.NewGuid().ToString("N");

    [Fact]
    public void One_takes_it_and_the_next_is_told()
    {
        Assert.False(SingleInstance.IsHeld(_name));
        using (var first = SingleInstance.Take(out var reach, _name))
        {
            Assert.NotNull(first);
            Assert.False(reach);
            Assert.True(SingleInstance.IsHeld(_name));
            Assert.Null(SingleInstance.Take(out reach, _name));
            Assert.False(reach);
        }
        Assert.False(SingleInstance.IsHeld(_name));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void One_that_runs_as_administrator_is_there_and_not_a_crash()
    {
        /* What an ordinary program sees of a lock an administrator made: it may not open it. */
        var rules = new MutexSecurity();
        rules.AddAccessRule(new MutexAccessRule(WindowsIdentity.GetCurrent().User!, MutexRights.ReadPermissions, AccessControlType.Allow));
        using var theirs = MutexAcl.Create(true, _name, out var made, rules);
        Assert.True(made);
        Assert.True(SingleInstance.IsHeld(_name));
        Assert.Null(SingleInstance.Take(out var reach, _name));
        Assert.True(reach);
    }
}
