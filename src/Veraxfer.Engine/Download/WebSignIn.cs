using System.Net;

namespace Veraxfer.Engine.Download;

/// <summary>The site asked for a user name and password (HTTP 401 with WWW-Authenticate).</summary>
public sealed class SignInRequiredException : HttpRequestException
{
    public SignInRequiredException(Uri origin, IReadOnlyList<string> schemes, string? realm, bool rejected)
        : base(rejected ? $"{origin.Host} refused that user name or password." : $"{origin.Host} asks you to sign in.", null, HttpStatusCode.Unauthorized)
    {
        Origin = origin;
        Schemes = schemes;
        Realm = realm;
        Rejected = rejected;
    }

    /// <summary>scheme://host:port the sign-in is for; it is never sent anywhere else.</summary>
    public Uri Origin { get; }
    /// <summary>What the site accepts: Basic, Digest, NTLM, Negotiate.</summary>
    public IReadOnlyList<string> Schemes { get; }
    public string? Realm { get; }
    /// <summary>A sign-in was sent and refused (wrong user name or password).</summary>
    public bool Rejected { get; }

    /// <summary>Windows sign-in (your work account) can answer this site.</summary>
    public bool OffersWindowsSignIn => Schemes.Any(s => s.Equals("Negotiate", StringComparison.OrdinalIgnoreCase) || s.Equals("NTLM", StringComparison.OrdinalIgnoreCase));

    /// <summary>Only Basic over plain http: the password would cross the network readable, so VeraXfer won't send it.</summary>
    public bool OnlyUnencryptedPassword => Origin.Scheme == Uri.UriSchemeHttp
        && Schemes.All(s => s.Equals("Basic", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Credentials for one site, kept to that site's origin: a redirect or a mirror elsewhere never
/// receives them. Basic (password readable) is only offered over https; Digest, NTLM and Negotiate
/// never send the password itself.
/// </summary>
public static class WebSignIn
{
    public static Uri OriginOf(Uri url) => new(url.GetLeftPart(UriPartial.Authority) + "/");

    public static SignInRequiredException FromResponse(HttpResponseMessage resp, Uri url, bool hadCredentials)
    {
        var schemes = resp.Headers.WwwAuthenticate.Select(h => h.Scheme).Where(s => s.Length is > 0 and < 30).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string? realm = null;
        foreach (var h in resp.Headers.WwwAuthenticate)
        {
            var p = h.Parameter ?? "";
            var i = p.IndexOf("realm=", StringComparison.OrdinalIgnoreCase);
            if (i < 0) continue;
            var rest = p[(i + 6)..].TrimStart('"');
            var end = rest.IndexOfAny(new[] { '"', ',' });
            realm = (end < 0 ? rest : rest[..end]);
            if (realm.Length > 100 || realm.Any(char.IsControl)) realm = null;
            break;
        }
        return new SignInRequiredException(OriginOf(url), schemes, realm, hadCredentials);
    }

    /// <summary>A user name and password for this site only, offered for the schemes it asked for.</summary>
    public static ICredentials Password(Uri origin, IEnumerable<string> schemes, string user, string password)
    {
        var cache = new CredentialCache();
        var credential = new NetworkCredential(user, password);
        foreach (var s in Usable(origin, schemes)) cache.Add(origin, s, credential);
        return cache;
    }

    /// <summary>Your Windows sign-in for this site only (NTLM / Negotiate never send your password).</summary>
    public static ICredentials Windows(Uri origin)
    {
        var cache = new CredentialCache();
        cache.Add(origin, "Negotiate", CredentialCache.DefaultNetworkCredentials);
        cache.Add(origin, "NTLM", CredentialCache.DefaultNetworkCredentials);
        return cache;
    }

    private static IEnumerable<string> Usable(Uri origin, IEnumerable<string> schemes)
    {
        foreach (var s in schemes)
        {
            if (s.Equals("Basic", StringComparison.OrdinalIgnoreCase) && origin.Scheme != Uri.UriSchemeHttps) continue;
            if (s is "Basic" or "Digest" or "NTLM" or "Negotiate") yield return s;
            else if (s.Equals("basic", StringComparison.OrdinalIgnoreCase)) yield return "Basic";
            else if (s.Equals("digest", StringComparison.OrdinalIgnoreCase)) yield return "Digest";
        }
    }

    /// <summary>The key a remembered sign-in is kept under in the encrypted store.</summary>
    public static string SecretKey(Uri origin) => "web:" + origin.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
}
