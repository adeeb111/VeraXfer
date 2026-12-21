using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Veraxfer.Engine.Delivery;

namespace Veraxfer.Engine.Agents;

/// <summary>
/// Ask's calls to a language model (MindBot's mindbot/models), made here so a key never enters the page: it is typed in
/// VeraXfer, kept with the server passwords (encrypted for this Windows account, and behind the master password when there
/// is one), and added to the request here. Only these providers' own addresses, or a server on this PC, and only their three
/// paths; redirects are not followed, so a key goes to its own host and nowhere else. The same rules as MindBot's desktop
/// app (desktop/src-tauri/src/models.rs).
/// </summary>
public sealed class ModelWire
{
    public static readonly IReadOnlyDictionary<string, string> Cloud = new Dictionary<string, string>
    {
        ["anthropic"] = "https://api.anthropic.com/v1/",
        ["openai"] = "https://api.openai.com/v1/",
        ["google"] = "https://generativelanguage.googleapis.com/v1beta/openai/",
        ["openrouter"] = "https://openrouter.ai/api/v1/",
    };
    public static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>
    {
        ["anthropic"] = "Anthropic", ["openai"] = "OpenAI", ["google"] = "Google", ["openrouter"] = "OpenRouter",
    };
    private const int Most = 16 * 1024 * 1024;
    private const int MostSent = 2 * 1024 * 1024;

    private readonly ISecretStore _secrets;
    private readonly HttpMessageHandler _handler;

    public ModelWire(ISecretStore secrets, HttpMessageHandler? handler = null)
    {
        _secrets = secrets;
        _handler = handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15) };
    }

    public static string KeyName(string provider) => "model-key:" + provider;

    /// <summary>Where a request goes, and whether it takes a key. Null for anything that is not one of ours.</summary>
    public static (Uri Url, bool Keyed)? Address(string provider, string? @base, string path)
    {
        if (path is not ("messages" or "chat/completions" or "models") || (path == "messages" && provider != "anthropic")) return null;
        if (Cloud.TryGetValue(provider, out var u)) return (new Uri(u + path), true);
        if (provider is not ("ollama" or "lmstudio") || @base == null || !@base.StartsWith("http://", StringComparison.Ordinal)) return null;
        var rest = @base["http://".Length..];
        string? port = null;
        foreach (var h in new[] { "127.0.0.1:", "localhost:", "[::1]:" })
            if (rest.StartsWith(h, StringComparison.Ordinal)) { port = rest[h.Length..]; break; }
        if (port == null || port.Length is 0 or > 5 || !port.All(char.IsAsciiDigit) || !int.TryParse(port, out var n) || n is <= 0 or > 65535) return null;
        return (new Uri($"http://{rest}/v1/{path}"), false);
    }

    /// <summary>Whether a provider's key is saved on this PC (not only for this session).</summary>
    public bool Saved(string provider) => _secrets is SecretBroker b && b.IsSaved(KeyName(provider));

    /// <summary>Keeps the provider's key it has on this PC, or for this session only.</summary>
    public void Remember(string provider, bool remember) { if (_secrets.Get(KeyName(provider)) is { Length: > 0 } k) Keep(_secrets, KeyName(provider), k, remember); }

    /// <summary>Keeps a secret for this session, or on this PC too when the person ticked Remember (never otherwise).</summary>
    internal static void Keep(ISecretStore secrets, string key, string? value, bool remember)
    {
        if (secrets is SecretBroker b) b.Keep(key, value, remember);
        else secrets.Set(key, value);
    }

    /// <summary>Keeps a provider's key, or lets it go when empty. It is never given back to the page.</summary>
    public string? SetKey(string provider, string key, bool remember = false)
    {
        if (!Cloud.ContainsKey(provider)) return "That provider has no key.";
        key = key.Trim();
        if (key.Length > 0 && (key.Length > 400 || !key.All(c => c is > ' ' and <= '~'))) return "That doesn't look like a key.";
        Keep(_secrets, KeyName(provider), key.Length == 0 ? null : key, remember);
        return null;
    }

    /// <summary>The providers a key is kept for.</summary>
    public IEnumerable<string> Keys() => Cloud.Keys.Where(p => !string.IsNullOrEmpty(_secrets.Get(KeyName(p))));

    /// <summary>One call. The answer's text when it is 200; otherwise an error whose message says what is wrong, never the request.</summary>
    public async Task<string> CallAsync(string provider, string? @base, string path, string? body, CancellationToken ct)
    {
        var at = Address(provider, @base, path) ?? throw new ModelWireException("not reached: that is not a provider's address");
        string? key = null;
        if (at.Keyed)
        {
            key = _secrets.Get(KeyName(provider));
            if (string.IsNullOrEmpty(key)) throw new ModelWireException("no key: add this provider's key first");
        }
        if (body != null && body.Length > MostSent) throw new ModelWireException("that is too long to send");
        var local = !at.Keyed;
        using var http = new HttpClient(_handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using var req = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, at.Url);
        if (provider == "anthropic") req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        if (key != null)
        {
            if (provider == "anthropic") req.Headers.TryAddWithoutValidation("x-api-key", key);
            else req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        if (body != null) req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        /* the whole call, the answer's body too, has its time: a server that stops halfway never holds the page */
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(local ? LocalTime : CloudTime);
        try
        {
            using var r = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            string text;
            try { text = await ReadAsync(r, limit.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or HttpRequestException) { throw new ModelWireException("the answer broke off"); }
            var code = (int)r.StatusCode;
            if (r.StatusCode == HttpStatusCode.OK) return text;
            throw new ModelWireException($"{code} " + (code is 401 or 403 ? "the key was not accepted" : code == 429 ? "too many requests, or no credit left" : code is >= 300 and < 400 ? "it answered with a redirect, which isn't followed" : Why(text)));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ModelWireException("it took too long"); }
        catch (HttpRequestException) { throw new ModelWireException("not reached: " + (local ? "nothing answers at that address. Is it running?" : "check the internet connection")); }
    }

    /// <summary>How long a call may take, its answer included: a model on this PC may be slow to load.</summary>
    private static readonly TimeSpan LocalTime = TimeSpan.FromSeconds(300), CloudTime = TimeSpan.FromSeconds(120);

    private static async Task<string> ReadAsync(HttpResponseMessage r, CancellationToken ct)
    {
        await using var s = await r.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buf = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = await s.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buf.Length + n > Most) throw new ModelWireException("the answer is too long");
            buf.Write(chunk, 0, n);
        }
        return Encoding.UTF8.GetString(buf.GetBuffer(), 0, (int)buf.Length);
    }

    /* what it says is wrong, never the request with it */
    private static string Why(string text)
    {
        try
        {
            using var d = JsonDocument.Parse(text);
            if (d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty("error", out var e))
            {
                var m = e.ValueKind == JsonValueKind.String ? e.GetString()
                    : e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out var mm) && mm.ValueKind == JsonValueKind.String ? mm.GetString() : null;
                if (m != null) return new string(m.Where(c => !char.IsControl(c)).Take(200).ToArray());
            }
        }
        catch (JsonException) { }
        return "";
    }
}

public sealed class ModelWireException(string message) : Exception(message);
