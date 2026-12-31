using Veraxfer.Delivery;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Links;

namespace Veraxfer.Pi;

/// <summary>The other side of a job, opened: signed in once, used, closed.</summary>
internal sealed class There : IAsyncDisposable
{
    public required IDeliveryTarget Target { get; init; }
    public required DestinationProfile Profile { get; init; }
    public required Line Line { get; init; }
    public required string Who { get; init; }
    public DestinationCapabilities? Caps { get; private set; }
    /// <summary>The server's key was seen for the first time, and is remembered from now on.</summary>
    public bool NewKey { get; private set; }
    public string PlaceKey => State.Key(Profile.Protocol.ToString(), Profile.Host.ToLowerInvariant(), Profile.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), Profile.Username, Profile.RemoteFolder);

    public static There At(Place p, double? limitMbps, Meter meter, Out o)
    {
        var profile = Job.Profile(p);
        if (p.KeyFile != null) LocalFile.PrivateText(p.KeyFile, "key");
        var secret = Secret.Read(p.Password, p.PasswordFile, o, "password");
        if (limitMbps is <= 0 or > 100_000) throw new Fail("bad-job", "\"limitMbps\" must be more than 0.");
        /* Straight to the place in the job, never through a proxy somebody set for the whole system. */
        NetworkProxy.Mode = ProxyMode.None;
        RateLimiter up = new() { LimitMbps = limitMbps }, down = new() { LimitMbps = limitMbps };
        There? me = null;
        KeysAreWhole();
        var keys = new HostKeyStore { ApproveNewHost = (_, _) => me!.NewKey = true };
        var secrets = new OneSecret(secret);
        IDeliveryTarget t = p.Type switch
        {
            "sftp" => new SftpTarget(profile, secrets, keys) { UploadLimiter = up, DownloadLimiter = down, ReadBack = meter.ReadBack },
            "webdav" => new WebDavTarget(profile, secrets) { UploadLimiter = up, DownloadLimiter = down, ReadBack = meter.ReadBack },
            "s3" => new S3Target(profile, secrets) { UploadLimiter = up, DownloadLimiter = down, ReadBack = meter.ReadBack },
            _ => new SmbTarget(profile, p.Domain, secret!) { UploadLimiter = up, DownloadLimiter = down, ReadBack = meter.ReadBack },
        };
        me = new There { Target = t, Profile = profile, Who = p.Who, Line = new Line(p.Who, p.Host, p.PortOrUsual, meter) { Knocks = p.Type != "sftp" } };
        /* Only a server that works out the SHA-256 itself, or puts a big file in place, has a reason to be silent for long. */
        me.Line.Thinking = () => meter.AllSent || meter.Phase == "checking" && me.Caps?.HashMethod == RemoteHashMethod.SshExecSha256;
        return me;
    }

    /// <summary>A damaged list of servers' keys would start empty, and then any server would count as new and be trusted.</summary>
    internal static void KeysAreWhole()
    {
        var list = Veraxfer.Engine.Store.AppPaths.KnownHosts;
        if (File.Exists(list) && State.Read<Dictionary<string, string>>(list) == null)
            throw new Fail("server-key-changed", $"The list of remembered server keys is damaged, so no server can be recognised. If you trust your network, delete {list}.");
    }

    /// <summary>For the self-test: a folder on this disk instead of a server.</summary>
    internal static There Local(string folder, Meter meter) => new()
    {
        Target = new FolderTarget(new DestinationProfile { Name = "here", Protocol = DeliveryProtocol.Share, RemoteFolder = folder }),
        Profile = new DestinationProfile { Name = "here", Protocol = DeliveryProtocol.Share, RemoteFolder = folder }, Who = "here", Line = new Line("here", "127.0.0.1", 9, meter),
    };

    /// <summary>Connects, signs in, and tries whether a file can be written in the folder.</summary>
    public async Task<DestinationCapabilities> OpenAsync(long needed, CancellationToken ct)
    {
        try { Caps = await Target.PreflightAsync(needed, ct).ConfigureAwait(false); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var f = Fail.From(ex, Who, connected: false);
            throw f.Code == "not-found" ? new Fail("no-folder", $"The folder isn't there at {Who}.", ex) : f;
        }
        if (NewKey && State.Read<Dictionary<string, string>>(Veraxfer.Engine.Store.AppPaths.KnownHosts)?.ContainsKey($"{Profile.Host}:{Profile.Port}") != true)
            throw new Fail("failed", $"The key of {Who} couldn't be written down, so a change of it would go unnoticed. Nothing was sent. Is the disk full?");
        return Caps;
    }

    public async ValueTask DisposeAsync()
    {
        if (Target is SmbTarget smb) smb.Close();
        /* Saying goodbye over a dead line can take minutes. The program ends without it. */
        try { await Task.Run(async () => await Target.DisposeAsync().ConfigureAwait(false)).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (Exception) { }
    }
}
