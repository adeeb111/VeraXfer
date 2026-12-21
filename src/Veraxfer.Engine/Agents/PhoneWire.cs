using System.Text;
using System.Text.RegularExpressions;
using Veraxfer.Engine.Delivery;

namespace Veraxfer.Engine.Agents;

/// <summary>Why a request to the phone's service did not get an answer. The message never holds the token.</summary>
public sealed class PhoneWireException(string message) : Exception(message);

/// <summary>
/// Ask on the phone (MindBot's mindbot/channels): Telegram, through a bot the person made and owns. Ask's page can't reach the
/// network, so its requests come here, and only three of them pass: who the bot is, new messages, and sending an answer. The
/// bot's token is kept like a password (DPAPI), is put only in the address of Telegram's own server, and never goes back to
/// the page or into a log or an error. Nothing listens on this PC: it asks Telegram for new messages.
/// </summary>
public sealed partial class PhoneWire
{
    public const string KeyName = "phone:telegram";
    private const string Telegram = "https://api.telegram.org/bot";
    /* tests only: a stand-in Telegram on this PC (loopback, nowhere else), so the token can't be sent elsewhere this way */
    private static string Base => Environment.GetEnvironmentVariable("VX_PHONE_TEST") is { } t
        && Uri.TryCreate(t, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttp && u.IsLoopback && u.AbsolutePath == "/" && u.Query.Length == 0
        ? $"http://{u.Authority}/bot" : Telegram;
    private const int MostSent = 64 * 1024;
    private const int MostAnswer = 4 * 1024 * 1024;
    private static readonly HashSet<string> Methods = new(StringComparer.Ordinal) { "getMe", "getUpdates", "sendMessage" };

    [GeneratedRegex(@"^\d{5,20}:[A-Za-z0-9_-]{30,64}$")]
    private static partial Regex TokenShape();

    private readonly ISecretStore _secrets;
    private readonly HttpMessageHandler _handler;

    public PhoneWire(ISecretStore secrets, HttpMessageHandler? handler = null)
    {
        _secrets = secrets;
        _handler = handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15) };
    }

    /// <summary>Whether the token is saved on this PC (not only for this session).</summary>
    public bool Saved => _secrets is SecretBroker b && b.IsSaved(KeyName);

    /// <summary>Keeps the token it has on this PC, or for this session only.</summary>
    public void Remember(bool remember) { if (_secrets.Get(KeyName) is { Length: > 0 } t) ModelWire.Keep(_secrets, KeyName, t, remember); }

    /// <summary>Whether a token is kept (the page is told only that).</summary>
    public bool Set => !string.IsNullOrEmpty(_secrets.Get(KeyName));

    /// <summary>Keeps the bot's token, or forgets it when empty. Null when kept; otherwise why not.</summary>
    public string? SetToken(string token, bool remember = false)
    {
        token = token.Trim();
        if (token.Length == 0) { _secrets.Set(KeyName, null); return null; }
        if (!TokenShape().IsMatch(token)) return "That isn't a Telegram bot token. It looks like 123456789:AA… and comes from @BotFather.";
        ModelWire.Keep(_secrets, KeyName, token, remember);
        return null;
    }

    /// <summary>One request to Telegram for Ask's page: its HTTP status and body.</summary>
    public async Task<(int Status, string Body)> CallAsync(string method, string body, CancellationToken ct)
    {
        if (!Methods.Contains(method)) throw new PhoneWireException("VeraXfer doesn't pass that to Telegram.");
        if (Encoding.UTF8.GetByteCount(body) > MostSent) throw new PhoneWireException("That is too long to send.");
        var token = _secrets.Get(KeyName);
        if (string.IsNullOrEmpty(token) || !TokenShape().IsMatch(token)) throw new PhoneWireException("No Telegram bot is set up.");
        using var http = new HttpClient(_handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using var req = new HttpRequestMessage(HttpMethod.Post, Base + token + "/" + method) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        /* the whole request, the answer's body too, has its time: a reply that stops halfway never holds Ask */
        var outer = ct;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(method == "getUpdates" ? 65 : 25));
        ct = limit.Token;
        try
        {
            using var r = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)r.StatusCode is >= 300 and < 400) throw new PhoneWireException("Telegram sent it somewhere else, which VeraXfer doesn't follow.");
            if (r.Content.Headers.ContentLength > MostAnswer) throw new PhoneWireException("Telegram's answer was too large.");
            await using var s = await r.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buf = new MemoryStream();
            var chunk = new byte[16384];
            int n;
            while ((n = await s.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                if (buf.Length + n > MostAnswer) throw new PhoneWireException("Telegram's answer was too large.");
                buf.Write(chunk, 0, n);
            }
            return ((int)r.StatusCode, Encoding.UTF8.GetString(buf.GetBuffer(), 0, (int)buf.Length));
        }
        catch (HttpRequestException ex) { throw new PhoneWireException(Clean(ex.Message, token)); }
        catch (IOException) { throw new PhoneWireException("Telegram's answer broke off."); }
        catch (OperationCanceledException) when (!outer.IsCancellationRequested) { throw new PhoneWireException("Telegram didn't answer in time."); }
    }

    /* an error's text, without the token and without control characters */
    private static string Clean(string s, string token) =>
        new string(s.Replace(token, "…", StringComparison.Ordinal).Where(c => !char.IsControl(c)).Take(200).ToArray());
}
