using System.Net;
using Veraxfer.Engine.Agents;
using Veraxfer.Engine.Delivery;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>Ask's model calls: a key goes to its own provider and nowhere else, and is never given back.</summary>
public sealed class ModelWireTests
{
    private sealed class Seen : HttpMessageHandler
    {
        public HttpRequestMessage? Last;
        public string? Body;
        public Func<HttpRequestMessage, HttpResponseMessage> Answer = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Last = request;
            Body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
            return Answer(request);
        }
    }

    [Fact]
    public void A_request_goes_to_a_provider_or_to_this_PC_and_nowhere_else()
    {
        Assert.Equal(("https://api.anthropic.com/v1/messages", true), Pair(ModelWire.Address("anthropic", null, "messages")));
        Assert.Equal(("https://api.anthropic.com/v1/messages", true), Pair(ModelWire.Address("anthropic", "http://evil.example", "messages")));
        Assert.Equal(("http://127.0.0.1:11434/v1/models", false), Pair(ModelWire.Address("ollama", "http://127.0.0.1:11434", "models")));
        Assert.Equal(("http://localhost:1234/v1/chat/completions", false), Pair(ModelWire.Address("lmstudio", "http://localhost:1234", "chat/completions")));
        foreach (var (p, b, w) in new (string, string?, string)[]
                 {
                     ("openai", null, "files"), ("openai", null, "../x"), ("openai", null, "messages"), ("evil", "http://127.0.0.1:1", "models"),
                     ("ollama", "http://127.0.0.1:80@evil.com", "models"), ("ollama", "http://127.0.0.1:80/../x", "models"), ("ollama", "https://127.0.0.1:80", "models"),
                     ("ollama", "http://10.0.0.5:11434", "models"), ("ollama", "http://127.0.0.1:0", "models"), ("ollama", "http://127.0.0.1:99999", "models"),
                     ("ollama", null, "models"), ("ollama", "http://127.0.0.1.evil.com:80", "models"),
                 })
            Assert.Null(ModelWire.Address(p, b, w));
    }

    private static (string, bool)? Pair((Uri Url, bool Keyed)? a) => a is { } x ? (x.Url.ToString(), x.Keyed) : null;

    [Fact]
    public async Task The_key_is_added_here_and_only_for_its_own_provider()
    {
        var secrets = new MemorySecretStore();
        var seen = new Seen();
        var wire = new ModelWire(secrets, seen);
        Assert.Null(wire.SetKey("anthropic", "sk-ant-123"));
        Assert.Null(wire.SetKey("openai", "sk-oa-456"));
        await wire.CallAsync("anthropic", null, "messages", "{\"model\":\"m\"}", CancellationToken.None);
        Assert.Equal("https://api.anthropic.com/v1/messages", seen.Last!.RequestUri!.ToString());
        Assert.Equal("sk-ant-123", seen.Last.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", seen.Last.Headers.GetValues("anthropic-version").Single());
        Assert.Null(seen.Last.Headers.Authorization);
        Assert.Equal("{\"model\":\"m\"}", seen.Body);
        await wire.CallAsync("openai", null, "models", null, CancellationToken.None);
        Assert.Equal(HttpMethod.Get, seen.Last!.Method);
        Assert.Equal("Bearer sk-oa-456", seen.Last.Headers.Authorization!.ToString());
        Assert.False(seen.Last.Headers.Contains("x-api-key"));
        /* a server on this PC never gets a key */
        await wire.CallAsync("ollama", "http://127.0.0.1:11434", "models", null, CancellationToken.None);
        Assert.Null(seen.Last!.Headers.Authorization);
        Assert.False(seen.Last.Headers.Contains("x-api-key"));
        Assert.Equal(new[] { "anthropic", "openai" }, wire.Keys().OrderBy(k => k));
    }

    [Fact]
    public async Task Without_a_key_nothing_is_sent()
    {
        var seen = new Seen();
        var e = await Assert.ThrowsAsync<ModelWireException>(() => new ModelWire(new MemorySecretStore(), seen).CallAsync("openai", null, "models", null, CancellationToken.None));
        Assert.StartsWith("no key", e.Message);
        Assert.Null(seen.Last);
    }

    [Fact]
    public async Task A_redirect_is_not_followed_and_errors_say_what_is_wrong_without_the_request()
    {
        var secrets = new MemorySecretStore();
        var seen = new Seen();
        var wire = new ModelWire(secrets, seen);
        wire.SetKey("openai", "sk-secret");
        seen.Answer = _ => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://evil.example/") } };
        var e = await Assert.ThrowsAsync<ModelWireException>(() => wire.CallAsync("openai", null, "models", null, CancellationToken.None));
        Assert.StartsWith("302", e.Message);
        seen.Answer = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"error\":{\"message\":\"bad key sk-secret\"}}") };
        e = await Assert.ThrowsAsync<ModelWireException>(() => wire.CallAsync("openai", null, "models", null, CancellationToken.None));
        Assert.Equal("401 the key was not accepted", e.Message);
        seen.Answer = _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":{\"message\":\"model not found\\u0007\"}}") };
        e = await Assert.ThrowsAsync<ModelWireException>(() => wire.CallAsync("openai", null, "chat/completions", "{}", CancellationToken.None));
        Assert.Equal("400 model not found", e.Message);
    }

    [Fact]
    public void A_key_must_look_like_one_and_only_cloud_providers_have_keys()
    {
        var wire = new ModelWire(new MemorySecretStore());
        Assert.NotNull(wire.SetKey("ollama", "x"));
        Assert.NotNull(wire.SetKey("openai", "has space"));
        Assert.NotNull(wire.SetKey("openai", "line\nbreak"));
        Assert.Null(wire.SetKey("openai", "  sk-ok  "));
        Assert.Equal(new[] { "openai" }, wire.Keys());
        Assert.Null(wire.SetKey("openai", ""));
        Assert.Empty(wire.Keys());
    }

    [Fact]
    public void The_real_handler_follows_no_redirects()
    {
        var wire = new ModelWire(new MemorySecretStore());
        var h = (SocketsHttpHandler)typeof(ModelWire).GetField("_handler", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(wire)!;
        Assert.False(h.AllowAutoRedirect);
    }
}
