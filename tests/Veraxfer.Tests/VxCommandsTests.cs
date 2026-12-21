using System.Net;
using System.Text.Json.Nodes;
using Veraxfer.Engine.Agents;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Terminal;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>vxcli's and the Terminal's shared rules (VxCommands), and the model and phone wires when an answer breaks off.</summary>
public sealed class VxCommandsTests
{
    [Theory]
    [InlineData("off", 0.0)]
    [InlineData("none", 0.0)]
    [InlineData("0", 0.0)]
    [InlineData("0.0", 0.0)]
    [InlineData("0MB/s", 0.0)]
    [InlineData("10MB/s", 80.0)]
    [InlineData("10 MB/s", 80.0)]
    [InlineData("80Mbps", 80.0)]
    [InlineData("80", 80.0)]
    [InlineData("1.5", 1.5)]
    [InlineData("500kb/s", 4.0)]
    [InlineData("1gbps", 1000.0)]
    public void A_speed_is_read_as_megabits(string text, double mbps) => Assert.Equal(mbps, VxCommands.ParseSpeed(text)!.Value, 6);

    [Theory]
    [InlineData("kb/s")]
    [InlineData("MB/s")]
    [InlineData("fast")]
    [InlineData("-5")]
    [InlineData("1,5")]
    [InlineData("1e3")]
    [InlineData("200gbps")]
    [InlineData("")]
    public void Anything_else_is_not_a_speed(string text) => Assert.Null(VxCommands.ParseSpeed(text));

    [Fact]
    public void An_age_is_minutes_hours_or_days()
    {
        Assert.Equal(TimeSpan.FromMinutes(30), VxCommands.ParseAge("30m"));
        Assert.Equal(TimeSpan.FromHours(24), VxCommands.ParseAge("24h"));
        Assert.Equal(TimeSpan.FromDays(7), VxCommands.ParseAge("7D"));
        foreach (var bad in new[] { "", "h", "0h", "-1h", "1.5h", "24", "1w", "x1h" })
            Assert.Null(VxCommands.ParseAge(bad));
    }

    [Fact]
    public void A_refusal_is_told_apart_by_its_exit_code()
    {
        Assert.Equal(VxCommands.NotAllowed, VxCommands.Refusal("AI apps are turned off in VeraXfer. The person can turn them on in Settings."));
        Assert.Equal(VxCommands.NotAllowed, VxCommands.Refusal("VeraXfer lets AI apps look only. To let them download, ..."));
        Assert.Equal(VxCommands.Declined, VxCommands.Refusal("The person didn't allow it (said no, or didn't answer within a minute)."));
        Assert.Equal(VxCommands.Failed, VxCommands.Refusal("VeraXfer has no server 'x'."));
    }

    [Fact]
    public void A_transfer_ends_with_the_exit_code_of_its_state()
    {
        Assert.Equal(VxCommands.Ok, VxCommands.ExitOf("Completed"));
        Assert.Equal(VxCommands.Mismatch, VxCommands.ExitOf("VerificationFailed"));
        Assert.Equal(VxCommands.Paused, VxCommands.ExitOf("Paused"));
        Assert.Equal(VxCommands.Partly, VxCommands.ExitOf("PartlyDelivered"));
        Assert.Equal(VxCommands.Failed, VxCommands.ExitOf("Failed"));
        Assert.Equal(VxCommands.Failed, VxCommands.ExitOf((string?)null));
        /* paused by a rule (battery, schedule) is 8, as vxcli get says */
        Assert.Equal(VxCommands.RulePaused, VxCommands.ExitOf(new JsonObject { ["state"] = "Paused", ["paused_for"] = "on battery" }));
        Assert.Equal(VxCommands.Paused, VxCommands.ExitOf(new JsonObject { ["state"] = "Paused" }));
        Assert.Equal(VxCommands.Ok, VxCommands.ExitOf(new JsonObject { ["state"] = "Completed" }));
        foreach (var going in new[] { "Queued", "Running", "Delivering" }) Assert.True(VxCommands.StillGoing(going));
        foreach (var done in new[] { "Completed", "Failed", "Paused", "VerificationFailed", "PartlyDelivered", "Verifying", "Waiting", null })
            Assert.False(VxCommands.StillGoing(done));
    }

    [Fact]
    public void A_limit_is_a_whole_number_above_zero()
    {
        Assert.Equal(5, VxCommands.TryLimit("5")!["limit"]!.GetValue<int>());
        Assert.Empty(VxCommands.TryLimit(null)!);
        foreach (var bad in new[] { "lots", "0", "-1", "2.5", "" }) Assert.Null(VxCommands.TryLimit(bad));
    }

    [Fact]
    public void Options_are_checked_against_the_command()
    {
        var ok = VxCommands.Parse("download", new[] { "download", "https://x/a", "--name", "a.zip", "--server", "s1", "--server", "s2", "--wait", "--json" }, 1, out _)!.Value;
        Assert.Equal(new[] { "https://x/a" }, ok.Pos);
        Assert.Equal(new[] { "s1", "s2" }, ok.Opts["--server"]);
        Assert.Contains("--wait", ok.Flags);
        /* a value is never the next option */
        Assert.Null(VxCommands.Parse("download", new[] { "download", "u", "--name", "--wait" }, 1, out var why));
        Assert.Contains("needs a value", why);
        Assert.Null(VxCommands.Parse("download", new[] { "download", "u", "--name" }, 1, out _));
        /* an option of another command is refused */
        Assert.Null(VxCommands.Parse("queue", new[] { "queue", "--wait" }, 1, out why));
        Assert.Contains("not an option of queue", why);
        Assert.Null(VxCommands.Parse("pause", new[] { "pause", "id", "--sha256", "ab" }, 1, out _));
        Assert.Null(VxCommands.Parse("history", new[] { "history", "--bogus" }, 1, out _));
        Assert.NotNull(VxCommands.Parse("history", new[] { "history", "--last", "7d", "--limit", "5", "--start" }, 1, out _));
    }

    // ---- an answer that breaks off is an error the page is told, never a hang -----------------------------------------------

    /// <summary>A body that breaks off after its first bytes.</summary>
    private sealed class Breaking : Stream
    {
        private bool _gave;
        public override int Read(byte[] buffer, int offset, int count) => _gave ? throw new IOException("reset") : Give(buffer, offset);
        private int Give(byte[] buffer, int offset) { _gave = true; buffer[offset] = (byte)'{'; return 1; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Answers(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(answer());
    }

    [Fact]
    public async Task A_model_answer_that_breaks_off_is_a_model_error()
    {
        var wire = new ModelWire(new MemorySecretStore(), new Answers(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Breaking()) }));
        var e = await Assert.ThrowsAsync<ModelWireException>(() => wire.CallAsync("ollama", "http://127.0.0.1:11434", "models", null, CancellationToken.None));
        Assert.Contains("broke off", e.Message);
    }

    [Fact]
    public async Task A_phone_answer_that_breaks_off_is_a_phone_error()
    {
        var secrets = new MemorySecretStore();
        var wire = new PhoneWire(secrets, new Answers(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Breaking()) }));
        Assert.Null(wire.SetToken("123456789" + ":" + new string('x', 35)));
        var e = await Assert.ThrowsAsync<PhoneWireException>(() => wire.CallAsync("getMe", "{}", CancellationToken.None));
        Assert.Contains("broke off", e.Message);
    }
}
