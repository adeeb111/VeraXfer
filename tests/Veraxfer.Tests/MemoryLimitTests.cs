using System.Diagnostics;
using Veraxfer.Engine;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>The hard limit on Ask's memory, tried on a real process.</summary>
public class MemoryLimitTests
{
    /* Takes 20 MB at a time, at most 400 MB, says how far it is after each, and keeps it until told to go. At the limit */
    /* PowerShell itself may end without another word: what it said before that still counts. */
    private const string Eat = "$null=[Console]::In.ReadLine();$k=@();$n=0;try{while($n -lt 400){$b=New-Object byte[] 20971520;for($i=0;$i -lt $b.Length;$i+=4096){$b[$i]=1};$k+=,$b;$n+=20;[Console]::Out.WriteLine($n)}}catch{};[Console]::Out.WriteLine('end');$null=[Console]::In.ReadLine()";

    private static async Task<(int Got, long? Held)> EatAsync(long? limit)
    {
        var psi = new ProcessStartInfo("powershell.exe") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", Eat }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        try
        {
            using var on = limit is { } l && OperatingSystem.IsWindows() ? MemoryLimit.On(p.Id, l) : null;
            _ = p.StandardError.ReadToEndAsync();
            await p.StandardInput.WriteLineAsync("go");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var got = 0;
            while (await p.StandardOutput.ReadLineAsync(cts.Token) is { } said && int.TryParse(said, out var n)) got = n;
            /* what it holds now: Windows' peak figures also count the request it refused */
            long? held = null;
            try { p.Refresh(); held = p.PrivateMemorySize64; } catch (InvalidOperationException) { }
            if (on != null && OperatingSystem.IsWindows()) Assert.True(on.Peak > 0);
            return (got, held);
        }
        finally { if (!p.HasExited) p.Kill(); }
    }

    [Fact]
    public async Task A_process_gets_no_more_memory_than_its_limit()
    {
        if (!OperatingSystem.IsWindows()) return;
        const long limit = 250L * 1024 * 1024;
        var (got, held) = await EatAsync(limit);
        Assert.InRange(got, 20, 249);
        if (held is > 0) Assert.InRange(held.Value, 1, limit);
    }

    [Fact]
    public async Task Without_a_limit_the_same_process_gets_it_all()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(400, (await EatAsync(null)).Got);
    }

    [Fact]
    public void A_process_that_is_not_there_is_an_error_not_a_silent_no()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Throws<System.ComponentModel.Win32Exception>(() => { using var _ = MemoryLimit.On(int.MaxValue, 1024 * 1024); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { using var _ = MemoryLimit.On(Environment.ProcessId, 0); });
    }
}
