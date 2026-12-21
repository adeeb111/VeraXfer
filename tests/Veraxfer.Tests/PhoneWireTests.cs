using System.Net;
using System.Text;
using Veraxfer.Engine.Agents;
using Veraxfer.Engine.Delivery;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>Ask on the phone: only three Telegram requests pass, the token stays here, no redirect is followed.</summary>
public sealed class PhoneWireTests
{
    /* Made up, and built here so it never looks like a real token in the file: the shape is all the tests need. */
    private static readonly string Token = "123456789" + ":" + new string('x', 35);

    private sealed class Secrets : ISecretStore
    {
        public readonly Dictionary<string, string> Kept = new();
        public string? Get(string key) => Kept.TryGetValue(key, out var v) ? v : null;
        public void Set(string key, string? value) { if (value == null) Kept.Remove(key); else Kept[key] = value; }
    }

    private sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public readonly List<string> Asked = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.ToString());
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task The_token_goes_only_into_Telegrams_address()
    {
        var s = new Secrets();
        var fake = new Fake(_ => Ok("""{"ok":true,"result":{"username":"vx_bot"}}"""));
        var w = new PhoneWire(s, fake);
        Assert.Null(w.SetToken(Token));
        var (status, body) = await w.CallAsync("getMe", "{}", CancellationToken.None);
        Assert.Equal(200, status);
        Assert.Contains("vx_bot", body);
        Assert.Equal("https://api.telegram.org/bot" + Token + "/getMe", Assert.Single(fake.Asked));
    }

    [Theory]
    [InlineData("deleteWebhook")]
    [InlineData("setWebhook")]
    [InlineData("getFile")]
    [InlineData("sendDocument")]
    [InlineData("../getMe")]
    public async Task Nothing_but_who_new_messages_and_sending_passes(string method)
    {
        var s = new Secrets();
        var fake = new Fake(_ => Ok("{}"));
        var w = new PhoneWire(s, fake);
        w.SetToken(Token);
        await Assert.ThrowsAsync<PhoneWireException>(() => w.CallAsync(method, "{}", CancellationToken.None));
        Assert.Empty(fake.Asked);
    }

    [Fact]
    public async Task A_redirect_is_refused_and_an_error_never_shows_the_token()
    {
        var s = new Secrets();
        var w = new PhoneWire(s, new Fake(_ => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://example.invalid/") } }));
        w.SetToken(Token);
        var ex = await Assert.ThrowsAsync<PhoneWireException>(() => w.CallAsync("getUpdates", "{}", CancellationToken.None));
        Assert.DoesNotContain(Token, ex.Message);
        var w2 = new PhoneWire(s, new Fake(_ => throw new HttpRequestException("failed for https://api.telegram.org/bot" + Token + "/getMe")));
        var ex2 = await Assert.ThrowsAsync<PhoneWireException>(() => w2.CallAsync("getMe", "{}", CancellationToken.None));
        Assert.DoesNotContain(Token, ex2.Message);
    }

    [Fact]
    public void Only_a_bot_token_is_kept_and_empty_forgets_it()
    {
        var s = new Secrets();
        var w = new PhoneWire(s);
        Assert.NotNull(w.SetToken("not a token"));
        Assert.NotNull(w.SetToken("123:short"));
        Assert.False(w.Set);
        Assert.Null(w.SetToken(Token));
        Assert.True(w.Set);
        Assert.Null(w.SetToken(""));
        Assert.False(w.Set);
    }

    [Fact]
    public void The_token_is_written_to_disk_only_with_Remember()
    {
        var disk = new Secrets();
        var w = new PhoneWire(new SecretBroker(disk));
        Assert.Null(w.SetToken(Token));
        Assert.True(w.Set);
        Assert.Empty(disk.Kept);
        w.Remember(true);
        Assert.Equal(Token, disk.Kept[PhoneWire.KeyName]);
        Assert.True(w.Saved);
        w.Remember(false);
        Assert.Empty(disk.Kept);
        Assert.True(w.Set);
        Assert.Null(w.SetToken(Token, remember: true));
        Assert.True(w.Saved);
        Assert.Null(w.SetToken(""));
        Assert.Empty(disk.Kept);
    }

    [Fact]
    public async Task Without_a_token_nothing_is_sent()
    {
        var fake = new Fake(_ => Ok("{}"));
        await Assert.ThrowsAsync<PhoneWireException>(() => new PhoneWire(new Secrets(), fake).CallAsync("getMe", "{}", CancellationToken.None));
        Assert.Empty(fake.Asked);
    }
}
